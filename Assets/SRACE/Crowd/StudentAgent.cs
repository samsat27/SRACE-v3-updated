// StudentAgent.cs: one simulated student of the hidden crowd world.
//
// States: WalkingToSeat -> Settling -> Seated -> Rising -> Leaving -> Gone.
// All timing is in crowd (simulated) seconds: CrowdScheduler calls
// SimTick with the simulated time step and the playback rate (simulated
// seconds per real second), and CatchUp when the crowd has to jump forward
// to the backend's clock. Unity's NavMeshAgent moves in real time, so its
// speed is scaled by the playback rate.

using UnityEngine;
using UnityEngine.AI;

namespace SRACE.Crowd
{
    [RequireComponent(typeof(NavMeshAgent))]
    public class StudentAgent : MonoBehaviour
    {
        public enum State
        {
            WalkingToSeat,
            Settling,
            Seated,
            Rising,
            Leaving,
            Gone
        }

        public const float WalkSpeed = 1.2f;        // m per simulated s
        public const float SettleSeconds = 0.8f;    // aisle <-> chair, simulated s
        public const float ArriveDistance = 0.08f;
        public const float SeatedDrop = 0.4f;       // placeholder lowered when seated

        private static readonly int SittingHash = Animator.StringToHash("Sitting");
        private static readonly int SpeedHash = Animator.StringToHash("Speed");

        public string Id { get; private set; }
        public State Current { get; private set; } = State.WalkingToSeat;
        public Seat Seat { get; private set; }

        /// <summary>True when the student is leaving for a break and will come back.</summary>
        public bool OnBreak { get; private set; }

        public bool IsSeatedOrSettling => Current == State.Settling || Current == State.Seated;

        private NavMeshAgent nav;
        private Transform placeholder;
        private Animator animator;
        private Material placeholderMaterial;

        private Vector3 leaveTarget;
        private Vector3 goal;
        private float lerp;
        private float playbackRate = 1f;

        private void Awake()
        {
            nav = GetComponent<NavMeshAgent>();
            placeholder = transform.Find("Placeholder");
        }

        /// <summary>Set identity and look. model == null keeps the placeholder figure.</summary>
        public void Setup(string id, Color color, GameObject model, RuntimeAnimatorController controller)
        {
            Id = id;
            name = "Student_" + id;

            if (model != null && controller != null)
            {
                var instance = Instantiate(model, transform);
                instance.name = "Model";
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;

                NormaliseHeight(instance);

                animator = instance.GetComponent<Animator>();
                if (animator == null)
                    animator = instance.AddComponent<Animator>();

                animator.runtimeAnimatorController = controller;
                animator.applyRootMotion = false;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

                if (placeholder != null)
                    placeholder.gameObject.SetActive(false);
            }
            else if (placeholder != null)
            {
                placeholderMaterial = new Material(Shader.Find("Standard")) { color = color };

                foreach (var r in placeholder.GetComponentsInChildren<Renderer>())
                    r.sharedMaterial = placeholderMaterial;
            }
        }

        /// <summary>Scale a model whose bounds are implausible to 1.7 m tall.</summary>
        private static void NormaliseHeight(GameObject instance)
        {
            var renderers = instance.GetComponentsInChildren<Renderer>();

            if (renderers.Length == 0)
                return;

            var b = renderers[0].bounds;
            foreach (var r in renderers)
                b.Encapsulate(r.bounds);

            float h = b.size.y;

            if (h > 0.01f && (h < 1.4f || h > 2.1f))
                instance.transform.localScale *= 1.7f / h;
        }

        private void OnDestroy()
        {
            if (placeholderMaterial != null)
                Destroy(placeholderMaterial);
        }

        // ------------------------------------------------------------
        // Commands (from CrowdScheduler)

        public void SpawnAt(Vector3 position)
        {
            nav.enabled = true;
            nav.Warp(position);
        }

        public void GoToSeat(Seat seat)
        {
            Seat = seat;
            OnBreak = false;
            Current = State.WalkingToSeat;
            EnableNav();
            Go(seat.Approach);
        }

        public void Leave(Vector3 outsidePoint, bool forBreak)
        {
            leaveTarget = outsidePoint;
            OnBreak = forBreak;

            if (Current == State.Settling || Current == State.Seated)
            {
                // Stand up from wherever the settle got to.
                lerp = Current == State.Seated ? 0f : 1f - lerp;
                Current = State.Rising;
                return;
            }

            if (Current == State.Rising || Current == State.Leaving || Current == State.Gone)
                return;

            Current = State.Leaving;
            EnableNav();
            Go(leaveTarget);
        }

        // ------------------------------------------------------------
        // Simulated-time update

        /// <summary>Advance by simDt simulated seconds at the given playback rate.</summary>
        public void SimTick(float simDt, float rate)
        {
            playbackRate = Mathf.Max(0f, rate);

            switch (Current)
            {
                case State.WalkingToSeat:
                case State.Leaving:
                    ApplyNavRate();
                    CheckArrival();
                    break;

                case State.Settling:
                    lerp = Mathf.Min(1f, lerp + simDt / SettleSeconds);
                    PlaceBetweenAisleAndSeat(lerp);

                    if (lerp >= 1f)
                        Current = State.Seated;
                    break;

                case State.Rising:
                    lerp = Mathf.Min(1f, lerp + simDt / SettleSeconds);
                    PlaceBetweenAisleAndSeat(1f - lerp);

                    if (lerp >= 1f)
                    {
                        Current = State.Leaving;
                        EnableNav();
                        nav.Warp(Seat.Approach);
                        Go(leaveTarget);
                    }
                    break;
            }

            UpdatePose();
        }

        /// <summary>Jump forward by simSeconds (the crowd is catching up to the backend clock).</summary>
        public void CatchUp(float simSeconds)
        {
            if (simSeconds <= 0f)
                return;

            if (Current == State.WalkingToSeat || Current == State.Leaving)
            {
                AdvanceAlongPath(WalkSpeed * simSeconds);
                CheckArrival();
            }
            else
            {
                SimTick(simSeconds, playbackRate);
            }

            UpdatePose();
        }

        // ------------------------------------------------------------

        private void EnableNav()
        {
            if (!nav.enabled)
            {
                nav.enabled = true;
                nav.Warp(transform.position);
            }

            nav.isStopped = false;
            ApplyNavRate();
        }

        private void ApplyNavRate()
        {
            if (!nav.enabled)
                return;

            float r = playbackRate;
            nav.speed = WalkSpeed * Mathf.Max(r, 0.0001f);
            nav.acceleration = 8f * Mathf.Max(r, 0.0001f);
            nav.angularSpeed = 360f * Mathf.Max(r, 0.0001f);
            nav.isStopped = r <= 0f;
        }

        /// <summary>Path to target synchronously, so catch-up can use it in the same frame.</summary>
        private void Go(Vector3 target)
        {
            goal = target;

            if (!nav.enabled)
                return;

            var path = new NavMeshPath();

            if (NavMesh.CalculatePath(transform.position, target, NavMesh.AllAreas, path) &&
                path.status != NavMeshPathStatus.PathInvalid)
                nav.SetPath(path);
            else
                nav.SetDestination(target);
        }

        private void CheckArrival()
        {
            if (!nav.enabled || nav.pathPending)
                return;

            Vector3 d = transform.position - goal;
            d.y = 0f;

            bool arrived = d.magnitude <= ArriveDistance ||
                           (nav.hasPath && nav.remainingDistance <= ArriveDistance);

            if (!arrived)
                return;

            if (Current == State.WalkingToSeat)
            {
                nav.enabled = false;
                lerp = 0f;
                Current = State.Settling;
            }
            else if (Current == State.Leaving)
            {
                nav.enabled = false;
                Current = State.Gone;
            }
        }

        private void AdvanceAlongPath(float distance)
        {
            if (!nav.enabled || nav.pathPending || !nav.hasPath)
                return;

            var corners = nav.path.corners;
            Vector3 pos = transform.position;
            Vector3 destination = goal;

            for (int i = 1; i < corners.Length && distance > 0f; i++)
            {
                float seg = Vector3.Distance(pos, corners[i]);

                if (seg <= distance)
                {
                    distance -= seg;
                    pos = corners[i];
                }
                else
                {
                    pos = Vector3.MoveTowards(pos, corners[i], distance);
                    distance = 0f;
                }
            }

            nav.Warp(pos);

            if (Vector3.Distance(pos, destination) > ArriveDistance)
                Go(destination);
        }

        private void PlaceBetweenAisleAndSeat(float t)
        {
            Vector3 a = Seat.Approach;
            Vector3 b = Seat.Position;

            transform.position = Vector3.Lerp(a, b, t);

            var seated = Quaternion.Euler(0f, Seat.facing_deg, 0f);
            transform.rotation = Quaternion.Slerp(transform.rotation, seated, Mathf.Clamp01(t * 2f));
        }

        private void UpdatePose()
        {
            bool sitting = Current == State.Settling || Current == State.Seated;

            if (animator != null)
            {
                animator.speed = playbackRate;
                animator.SetBool(SittingHash, sitting);

                float v = nav.enabled ? nav.velocity.magnitude : 0f;
                float pace = playbackRate > 0f ? v / (WalkSpeed * playbackRate) : 0f;
                animator.SetFloat(SpeedHash, Mathf.Clamp(pace, 0f, 1.5f));
            }
            else if (placeholder != null)
            {
                float drop = 0f;

                if (Current == State.Settling)
                    drop = SeatedDrop * lerp;
                else if (Current == State.Seated)
                    drop = SeatedDrop;
                else if (Current == State.Rising)
                    drop = SeatedDrop * (1f - lerp);

                placeholder.localPosition = new Vector3(0f, -drop, 0f);
            }
        }
    }
}
