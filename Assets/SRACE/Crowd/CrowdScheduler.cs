// CrowdScheduler.cs: runs a crowd scenario in the hidden world.
//
// Clock: the backend is authoritative (5 simulated s per /step). Between
// steps the crowd plays forward smoothly at 5 / pollInterval simulated s per
// real s, but never past the next step boundary. When BackendClock reports
// a completed step, the crowd snaps to exactly the backend's simulated time
// (catching walking students up along their paths), raises Synced (the
// ground-truth logger writes its row) and the next boundary is 5 s later.
//
// Determinism: one System.Random(seed) drives every decision (arrival times,
// seat and model choice, who leaves), consumed in simulated-time order, so
// the timeline is identical for a given (scenario, seed). Walking paths
// depend on NavMesh avoidance and are only approximately reproducible.
//
// Blindness: nothing here talks to the network. SRACE.Runtime (the API
// client) cannot reference this assembly; information only flows in from
// BackendClock.

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using SRACE.Core;
using SRACE.Environment;

namespace SRACE.Crowd
{
    public class CrowdScheduler : MonoBehaviour
    {
        [Header("Scenario")]
        [Tooltip("Scenario JSON files from Assets/SRACE/Scenarios (filled by the builder / inspector).")]
        public TextAsset[] scenarios = new TextAsset[0];

        public int scenarioIndex;

        [Tooltip("-1 = use the scenario's own seed.")]
        public int seedOverride = -1;

        [Tooltip("Preview the crowd on its own clock when no backend is connected (no ground truth is logged).")]
        public bool freeRunWithoutBackend;

        [Header("World (set by SRACE > Build Crowd World)")]
        public TextAsset seatsAsset;
        public GameObject studentPrefab;

        [Tooltip("Optional. Left empty in the scene: in the Editor the generated registry is loaded from " +
                 CharacterRegistry.AssetPath + " (git-ignored, rebuilt from the downloaded FBX files).")]
        public CharacterRegistry registry;
        public Transform entranceOutside;
        public Transform exitOutside;

        // ------------------------------------------------------------

        /// <summary>(backend step, backend simulated s, crowd time s), after the crowd snapped to a step.</summary>
        public event Action<int, int, float> Synced;

        /// <summary>A scenario (re)started.</summary>
        public event Action Restarted;

        public Scenario Current { get; private set; }
        public int Seed { get; private set; }
        public float CrowdTime { get; private set; }
        public bool Started { get; private set; }
        public bool FreeRunning { get; private set; }
        public SeatMap Seats { get; private set; }

        public IEnumerable<StudentAgent> ActiveAgents =>
            roster.Where(s => s.agent != null).Select(s => s.agent);

        private enum Status { Pending, Present, Away, Departed }
        private enum Kind { Resolve, Arrive, Leave, BreakOut, Return }

        private class Student
        {
            public string id;
            public Status status;
            public Seat seat;
            public bool holdsSeat;
            public bool leaving;
            public StudentAgent agent;
            public GameObject model;
            public Color color;
        }

        private struct Act
        {
            public float t;
            public long seq;
            public Kind kind;
            public Student student;
            public ScenarioEvent ev;
        }

        private readonly List<Student> roster = new List<Student>();
        private readonly List<Act> queue = new List<Act>();

        private System.Random rng;
        private long seq;
        private int nextStudent;
        private float origin;          // backend simulated s at scenario start
        private float target;          // crowd time of the next step boundary
        private int appliedIndex = -1;
        private CharacterSet characterSet;
        private string characterNote;

        // ------------------------------------------------------------
        // Unity

        private void OnEnable()
        {
            BackendClock.StepApplied += OnStepApplied;
            BackendClock.BackendReset += OnBackendReset;
        }

        private void OnDisable()
        {
            BackendClock.StepApplied -= OnStepApplied;
            BackendClock.BackendReset -= OnBackendReset;
        }

        private void Start()
        {
            if (seatsAsset == null || studentPrefab == null || entranceOutside == null || exitOutside == null)
            {
                Debug.LogError("[SRACE-v3] Crowd: world references missing (run SRACE > Build Crowd World).");
                enabled = false;
                return;
            }

            Seats = SeatMap.FromJson(seatsAsset.text);

#if UNITY_EDITOR
            if (registry == null)
                registry = UnityEditor.AssetDatabase.LoadAssetAtPath<CharacterRegistry>(CharacterRegistry.AssetPath);
#endif
            if (registry == null)
                Debug.LogWarning("[SRACE-v3] Crowd: no character registry (characters not downloaded? see docs/CHARACTERS.md); " +
                                 "using placeholder figures.");
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.N))
                Restart("key N");

            if (Input.GetKeyDown(KeyCode.C) && scenarios.Length > 0)
            {
                scenarioIndex = (scenarioIndex + 1) % scenarios.Length;
                Restart("key C");
            }

            if (Started && scenarioIndex != appliedIndex)
                Restart("Inspector scenario change");

            if (!Started)
            {
                if (BackendClock.HasTime)
                    Restart("backend connected");
                else if (freeRunWithoutBackend)
                    Restart("free run");
                else
                    return;
            }

            if (FreeRunning && BackendClock.HasTime)
                Restart("backend connected");

            float rate;
            float advance;

            if (FreeRunning)
            {
                rate = 1f;
                advance = Time.deltaTime;
            }
            else
            {
                rate = BackendClock.AutoTicking
                    ? BackendClock.SecondsPerStep / BackendClock.RealSecondsPerStep
                    : 0f;

                advance = Mathf.Min(Time.deltaTime * rate, Mathf.Max(0f, target - CrowdTime));

                if (advance <= 0f)
                    rate = 0f; // waiting at the step boundary
            }

            AdvanceTo(CrowdTime + advance, rate, false);
        }

        // ------------------------------------------------------------
        // Clock

        private void OnStepApplied(int step, int simulatedSeconds)
        {
            if (!enabled || Seats == null)
                return;

            if (!Started || FreeRunning)
                StartScenario(simulatedSeconds, false);

            float backendT = simulatedSeconds - origin;

            if (backendT < CrowdTime - 0.001f)
            {
                // Backend time went backwards (restarted or reset elsewhere).
                StartScenario(simulatedSeconds, false);
                backendT = 0f;
            }

            AdvanceTo(backendT, 0f, true);
            CrowdTime = backendT;
            target = backendT + BackendClock.SecondsPerStep;

            Synced?.Invoke(step, simulatedSeconds, CrowdTime);
        }

        private void OnBackendReset()
        {
            if (enabled && Seats != null)
                StartScenario(BackendClock.SimulatedSeconds, false);
        }

        /// <summary>
        /// Move crowd time to t. Actions fire in time order; with catchUp the
        /// agents jump along their paths between actions instead of walking.
        /// </summary>
        private void AdvanceTo(float t, float rate, bool catchUp)
        {
            float cursor = CrowdTime;

            while (queue.Count > 0 && queue[0].t <= t)
            {
                var act = queue[0];
                queue.RemoveAt(0);

                if (catchUp)
                    CatchUpAll(act.t - cursor);

                cursor = Mathf.Max(cursor, act.t);
                CrowdTime = cursor;
                Fire(act);
            }

            if (catchUp)
                CatchUpAll(t - cursor);
            else
                TickAll(t - CrowdTime, rate);

            CrowdTime = t;
            ReapGone();
        }

        private void TickAll(float simDt, float rate)
        {
            foreach (var s in roster)
                if (s.agent != null)
                    s.agent.SimTick(simDt, rate);
        }

        private void CatchUpAll(float simSeconds)
        {
            if (simSeconds <= 0f)
                return;

            foreach (var s in roster)
                if (s.agent != null)
                    s.agent.CatchUp(simSeconds);

            ReapGone();
        }

        private void ReapGone()
        {
            foreach (var s in roster)
            {
                if (s.agent == null || s.agent.Current != StudentAgent.State.Gone)
                    continue;

                Destroy(s.agent.gameObject);
                s.agent = null;

                if (s.status == Status.Departed)
                    s.holdsSeat = false;
            }
        }

        // ------------------------------------------------------------
        // Scenario lifecycle

        public void Restart(string reason)
        {
            if (Seats == null)
                return;

            if (BackendClock.HasTime)
                StartScenario(BackendClock.SimulatedSeconds, false);
            else if (freeRunWithoutBackend)
                StartScenario(0f, true);
            else
                Debug.Log("[SRACE-v3] Crowd: waiting for the backend clock before starting (" + reason + ").");
        }

        private void StartScenario(float backendSeconds, bool freeRun)
        {
            foreach (var s in roster)
                if (s.agent != null)
                    Destroy(s.agent.gameObject);

            roster.Clear();
            queue.Clear();
            seq = 0;
            nextStudent = 1;

            scenarioIndex = scenarios.Length == 0 ? 0 : Mathf.Clamp(scenarioIndex, 0, scenarios.Length - 1);
            appliedIndex = scenarioIndex;

            Current = scenarios.Length > 0 && scenarios[scenarioIndex] != null
                ? Scenario.FromJson(scenarios[scenarioIndex].text)
                : null;

            if (Current == null)
            {
                Debug.LogError("[SRACE-v3] Crowd: no scenario selected.");
                Started = false;
                return;
            }

            Seed = seedOverride >= 0 ? seedOverride : Current.seed;
            rng = new System.Random(Seed);

            characterSet = Current.Characters;
            characterNote = registry != null ? registry.Unusable(characterSet) : "no character registry";

            if (characterNote != null && characterSet != CharacterSet.Placeholder)
                Debug.LogWarning("[SRACE-v3] Crowd: using placeholder figures (" + characterNote + ").");

            origin = backendSeconds;
            CrowdTime = 0f;
            target = BackendClock.SecondsPerStep;
            FreeRunning = freeRun;
            Started = true;

            foreach (var ev in Current.events.OrderBy(e => e.t))
                Enqueue(ev.t, Kind.Resolve, null, ev);

            Debug.Log(
                $"[SRACE-v3] Crowd: scenario {Current.name} seed {Seed} started at backend t {backendSeconds:F0} s " +
                $"({(freeRun ? "free run, no ground truth" : "synced to backend")}, characters " +
                $"{(characterNote == null ? characterSet.ToString() : "placeholder")}).");

            Restarted?.Invoke();
        }

        private void Enqueue(float t, Kind kind, Student student, ScenarioEvent ev)
        {
            var act = new Act { t = t, seq = seq++, kind = kind, student = student, ev = ev };

            int i = queue.Count;
            while (i > 0 && (queue[i - 1].t > t || (queue[i - 1].t == t && queue[i - 1].seq > act.seq)))
                i--;

            queue.Insert(i, act);
        }

        private float Spread(float s) => s > 0f ? (float)(rng.NextDouble() * s) : 0f;

        // ------------------------------------------------------------
        // Actions

        private void Fire(Act act)
        {
            switch (act.kind)
            {
                case Kind.Resolve: Resolve(act.ev, act.t); break;
                case Kind.Arrive: Arrive(act.student); break;
                case Kind.Leave: LeaveNow(act.student, false); break;
                case Kind.BreakOut: LeaveNow(act.student, true); break;
                case Kind.Return: Return(act.student); break;
            }
        }

        private void Resolve(ScenarioEvent ev, float t)
        {
            switch ((ev.type ?? "").Trim().ToLowerInvariant())
            {
                case "arrive":
                {
                    int n = ev.count + (ev.count_jitter > 0 ? rng.Next(-ev.count_jitter, ev.count_jitter + 1) : 0);

                    for (int i = 0; i < Mathf.Max(0, n); i++)
                    {
                        var s = NewStudent();
                        Enqueue(t + Spread(ev.spread_s), Kind.Arrive, s, null);
                    }
                    break;
                }

                case "leave":
                case "break":
                {
                    bool isBreak = ev.type.Trim().ToLowerInvariant() == "break";
                    var candidates = roster.Where(s => s.status == Status.Present && !s.leaving).ToList();
                    int n = ev.fraction > 0f
                        ? Mathf.RoundToInt(ev.fraction * candidates.Count)
                        : ev.count;

                    foreach (var s in Pick(candidates, n))
                    {
                        s.leaving = true;
                        float leaveAt = t + Spread(ev.spread_s);
                        Enqueue(leaveAt, isBreak ? Kind.BreakOut : Kind.Leave, s, null);

                        if (isBreak)
                            Enqueue(leaveAt + ev.return_after_s + Spread(ev.return_spread_s), Kind.Return, s, null);
                    }
                    break;
                }

                case "leave_all":
                {
                    // Cancel arrivals and break returns that have not happened yet.
                    queue.RemoveAll(a => a.kind == Kind.Arrive || a.kind == Kind.Return);

                    foreach (var s in roster)
                    {
                        if (s.status == Status.Pending)
                            s.status = Status.Departed;

                        if (s.status == Status.Away)
                        {
                            s.status = Status.Departed;
                            s.holdsSeat = false;
                        }
                    }

                    foreach (var s in roster.Where(s => s.status == Status.Present).ToList())
                    {
                        s.leaving = true;
                        queue.RemoveAll(a => a.student == s && (a.kind == Kind.Leave || a.kind == Kind.BreakOut));
                        Enqueue(t + Spread(ev.spread_s), Kind.Leave, s, null);
                    }
                    break;
                }

                default:
                    Debug.LogWarning("[SRACE-v3] Crowd: unknown event type '" + ev.type + "'.");
                    break;
            }
        }

        private Student NewStudent()
        {
            var s = new Student
            {
                id = "P" + (nextStudent++).ToString("000"),
                status = Status.Pending,
                color = Color.HSVToRGB((float)rng.NextDouble(), 0.45f + 0.4f * (float)rng.NextDouble(), 0.75f)
            };

            var models = characterNote == null ? registry.Models(characterSet) : null;

            if (models != null && models.Count > 0)
                s.model = models[rng.Next(models.Count)];

            roster.Add(s);
            return s;
        }

        private List<Student> Pick(List<Student> candidates, int n)
        {
            var pool = new List<Student>(candidates);
            var picked = new List<Student>();

            n = Mathf.Clamp(n, 0, pool.Count);

            for (int i = 0; i < n; i++)
            {
                int j = rng.Next(pool.Count);
                picked.Add(pool[j]);
                pool.RemoveAt(j);
            }

            return picked;
        }

        private Seat ChooseSeat()
        {
            var held = new HashSet<string>(roster.Where(s => s.holdsSeat).Select(s => s.seat.id));
            var free = Seats.seats.Where(s => !held.Contains(s.id)).ToList();

            if (free.Count == 0)
                return null;

            var pref = Current.seat_preference ?? new SeatPreference();
            float total = free.Sum(s => pref.Weight(s));

            if (total <= 0f)
                return free[rng.Next(free.Count)];

            double r = rng.NextDouble() * total;

            foreach (var s in free)
            {
                r -= pref.Weight(s);
                if (r <= 0)
                    return s;
            }

            return free[free.Count - 1];
        }

        private void Arrive(Student s)
        {
            if (s.status != Status.Pending)
                return;

            var seat = ChooseSeat();

            if (seat == null)
            {
                Debug.LogWarning("[SRACE-v3] Crowd: no free seat for " + s.id + "; arrival skipped.");
                s.status = Status.Departed;
                return;
            }

            s.seat = seat;
            s.holdsSeat = true;
            s.status = Status.Present;
            Spawn(s);
        }

        private void Return(Student s)
        {
            if (s.status != Status.Away)
                return;

            s.status = Status.Present;
            s.leaving = false;
            Spawn(s);
        }

        private void LeaveNow(Student s, bool forBreak)
        {
            if (s.status != Status.Present)
                return;

            s.status = forBreak ? Status.Away : Status.Departed;

            if (s.agent != null)
                s.agent.Leave(forBreak ? entranceOutside.position : exitOutside.position, forBreak);
            else if (!forBreak)
                s.holdsSeat = false;
        }

        private void Spawn(Student s)
        {
            if (s.agent != null)
            {
                // Still walking out from a break: turn around.
                s.agent.GoToSeat(s.seat);
                return;
            }

            var go = Instantiate(studentPrefab, entranceOutside.position, Quaternion.identity, transform);
            var agent = go.GetComponent<StudentAgent>();

            agent.Setup(s.id, s.color, s.model, registry != null ? registry.studentController : null);
            agent.SpawnAt(entranceOutside.position);
            agent.GoToSeat(s.seat);

            s.agent = agent;
        }

        // ------------------------------------------------------------
        // Sidebar label

        private void OnGUI()
        {
            GUI.depth = 0;

            GUILayout.BeginArea(HudLayout.WorldPanelRect, GUI.skin.box);

            string name = Current != null ? Current.name : (scenarios.Length > 0 && scenarios[Mathf.Clamp(scenarioIndex, 0, scenarios.Length - 1)] != null
                ? scenarios[Mathf.Clamp(scenarioIndex, 0, scenarios.Length - 1)].name
                : "none");

            GUILayout.Label("HIDDEN WORLD (not sent to controller)");
            GUILayout.Label($"Scenario: {name} | seed {(Started ? Seed : (seedOverride >= 0 ? seedOverride : Current?.seed ?? 0))}");

            string clock = !Started
                ? "waiting for backend clock"
                : FreeRunning
                    ? $"t {CrowdTime:F0} s (free run, no ground truth)"
                    : $"t {CrowdTime:F0} s / {Current.duration_s:F0} s";

            GUILayout.Label(clock + (GroundTruthStatus != null ? " | GT: " + GroundTruthStatus : ""));

            // True per-zone counts, for a viewer to compare with the
            // "Detected (camera -> backend)" lines above. Display only.
            Color old = GUI.color;
            GUI.color = new Color(1f, 0.85f, 0.4f);
            GUILayout.Label("Ground truth (evaluation only)");

            if (Started)
            {
                var truth = GroundTruthCounter.Count(this);
                GUILayout.Label(GroundTruthCounter.Line(truth.byLabel, 1, 3));
                GUILayout.Label(GroundTruthCounter.Line(truth.byLabel, 4, 6) +
                                $"   (outside {truth.outside})");
            }
            else
            {
                GUILayout.Label("-");
            }

            GUI.color = old;
            GUILayout.Label("N Restart scenario | C Next scenario");

            GUILayout.EndArea();
        }

        /// <summary>Set by the ground-truth logger for the sidebar label.</summary>
        public string GroundTruthStatus { get; set; }
    }
}
