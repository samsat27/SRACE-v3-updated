using UnityEngine;
using SRACE.Environment;

namespace SRACE.Core
{
    /// <summary>
    /// Exactly what ApplyApiState last pushed into the scene, for the
    /// on-demand HUD dump (key H). Arrays are indexed by backend zone index
    /// (ZoneLayout.ZoneOrder); fan/light arrays follow config.fans/lights.
    /// </summary>
    [System.Serializable]
    public class AppliedHudState
    {
        public string applied_at_utc;
        public string[] zone_order;
        public int[] zone_occupancy;
        public bool[] zone_covered;
        public string[] fan_ids;
        public bool[] fans_applied;
        public bool[] fan_objects_active;
        public string[] light_ids;
        public bool[] lights_applied;
        public bool[] light_objects_active;
        public int fans_on;
        public int lights_on;
        public int total_people;
        public float total_power_watts;
        public float power_saved_pct;
        public float avg_temp;
        public float avg_co2;
        public string solver;
    }

    public class SRACEManager : MonoBehaviour
    {
        // The room is always loaded from Resources/classroom_real
        // (identical to config/classroom_real.json used by the backend).

        private RoomConfig config;
        private GameObject roomRoot;

        private FanObject[] fanObjects;
        private LightObject[] lightObjects;
        private ProjectorObject[] projectorObjects;

        private ZoneHeatmap heatmap;
        private PowerHUD powerHUD;

        public RoomConfig Config => config;
        public FanObject[] FanObjects => fanObjects;
        public LightObject[] LightObjects => lightObjects;
        public ProjectorObject[] ProjectorObjects => projectorObjects;
        public ZoneHeatmap Heatmap => heatmap;

        public bool IsReady { get; private set; }

        /// <summary>Snapshot of the last ApplyApiState call (null before the first).</summary>
        public AppliedHudState LastApplied { get; private set; }

        /// <summary>Result of the 6/6/6 self-check run at startup.</summary>
        public bool SelfCheckPassed { get; private set; }

        private void Start()
        {
            var asset = Resources.Load<TextAsset>("classroom_real");

            if (asset == null)
            {
                Debug.LogError("[SRACE-v3] Classroom configuration missing.");
                enabled = false;
                return;
            }

            config = RoomConfigLoader.LoadFromTextAsset(asset);

            if (config.NZones != 6 ||
                config.NFans != 6 ||
                config.NLights != 6 ||
                config.NProjectors != 0 ||
                Mathf.Abs(config.MaxPowerWatts - 690f) > 0.01f)
            {
                Debug.LogError("[SRACE-v3] Invalid classroom configuration.");
                enabled = false;
                return;
            }

            roomRoot = RoomBuilder.Build(config);

            SpawnFans();
            SpawnLights();
            SetupHeatmap();
            SetupCamera();
            SetupHUD();

            IsReady = true;

            config.PrintSummary();

            RunSelfCheck();

            Debug.Log("[SRACE-v3] Digital twin initialized.");
            Debug.Log("[SRACE-v3] Python is authoritative for all physics and decisions.");
        }

        private void RunSelfCheck()
        {
            var errors = TwinSelfCheck.CheckScene(
                config, fanObjects, lightObjects, heatmap
            );

            SelfCheckPassed = errors.Count == 0;

            Debug.Log(TwinSelfCheck.DescribeLayout(config));

            if (SelfCheckPassed)
            {
                Debug.Log(
                    "[SRACE-v3] Self-check PASS: 6 zones, 6 fans, 6 lights, " +
                    "6 heatmap cells, 1 manager, 1 API client, 1 VirtualCCTV (calibration current)."
                );
            }
            else
            {
                foreach (var error in errors)
                    Debug.LogError("[SRACE-v3] Self-check: " + error);

                Debug.LogError(
                    "[SRACE-v3] Self-check FAILED with " + errors.Count + " error(s)."
                );
            }
        }

#if UNITY_EDITOR
        // Scene-view only: zone outlines and labels. Gizmos are never
        // rendered into Game view captures or camera RenderTextures.
        private void OnDrawGizmos()
        {
            if (config == null || roomRoot == null)
                return;

            var origin = roomRoot.transform;

            Gizmos.color = Color.yellow;

            for (int i = 0; i < config.zones.Count && i < ZoneLayout.ZoneOrder.Length; i++)
            {
                var z = config.zones[i];

                Vector3 centre = origin.TransformPoint(
                    new Vector3(z.cx, 0.02f, z.cy)
                );

                Gizmos.DrawWireCube(
                    centre,
                    new Vector3(z.xMax - z.xMin, 0.01f, z.yMax - z.yMin)
                );

                UnityEditor.Handles.Label(
                    centre + Vector3.up * 0.1f,
                    ZoneLayout.ZoneOrder[i] + " (index " + i + ")"
                );
            }
        }
#endif

        private void SpawnFans()
        {
            fanObjects = new FanObject[config.NFans];

            var root = new GameObject("Fans");
            root.transform.SetParent(roomRoot.transform, false);

            for (int i = 0; i < config.NFans; i++)
            {
                var fan = config.fans[i];

                var go = new GameObject("Fan_" + fan.id);

                go.transform.SetParent(root.transform, false);

                go.transform.localPosition = new Vector3(
                    fan.x,
                    config.ceilingHeight,
                    fan.y
                );

                var obj = go.AddComponent<FanObject>();

                obj.BuildGeometry(fan.id, config.ceilingHeight);
                obj.SetActive(false);

                fanObjects[i] = obj;
            }
        }

        private void SpawnLights()
        {
            lightObjects = new LightObject[config.NLights];

            var root = new GameObject("Lights");
            root.transform.SetParent(roomRoot.transform, false);

            for (int i = 0; i < config.NLights; i++)
            {
                var light = config.lights[i];

                var go = new GameObject("Light_" + light.id);

                go.transform.SetParent(root.transform, false);

                go.transform.localPosition = new Vector3(
                    light.x,
                    config.ceilingHeight,
                    light.y
                );

                var obj = go.AddComponent<LightObject>();

                obj.BuildGeometry(light.id, light.lumens);
                obj.SetActive(false);

                lightObjects[i] = obj;
            }

            projectorObjects = new ProjectorObject[0];
        }

        private void SetupHeatmap()
        {
            var go = new GameObject("ZoneHeatmap");

            go.transform.SetParent(roomRoot.transform, false);

            heatmap = go.AddComponent<ZoneHeatmap>();

            heatmap.Initialize(config);
        }

        private void SetupCamera()
        {
            var cam = Camera.main;

            if (cam == null)
            {
                var go = new GameObject("MainCamera");

                go.tag = "MainCamera";

                cam = go.AddComponent<Camera>();
            }

            var orbit = cam.GetComponent<ClassroomCamera>();

            if (orbit == null)
                orbit = cam.gameObject.AddComponent<ClassroomCamera>();

            orbit.FrameRoom(
                config.width,
                config.depth,
                config.ceilingHeight
            );

            cam.clearFlags = CameraClearFlags.SolidColor;

            cam.backgroundColor = new Color(
                0.12f, 0.12f, 0.16f
            );
        }

        private void SetupHUD()
        {
            var go = new GameObject("PowerHUD");

            go.transform.SetParent(roomRoot.transform, false);

            powerHUD = go.AddComponent<PowerHUD>();

            powerHUD.UpdateStats(
                0f, 690f, 100f,
                0, 0, 0,
                6, 6, 0,
                0,
                config.ambientTemp,
                config.ambientCO2,
                "Waiting for backend"
            );
        }

        public void ApplyApiState(
            int[] occupancy,
            bool[] fanStates,
            bool[] lightStates,
            bool[] projectorStates,
            bool[] coveredZones,
            float totalPowerW,
            float powerSavedPct,
            float avgTemp,
            float avgCO2,
            string solver
        )
        {
            if (!IsReady)
                return;

            if (occupancy.Length != 6 ||
                coveredZones.Length != 6 ||
                fanStates.Length != 6 ||
                lightStates.Length != 6 ||
                projectorStates.Length != 0)
            {
                throw new System.ArgumentException(
                    "Invalid backend state dimensions."
                );
            }

            int fansOn = 0;
            int lightsOn = 0;
            int people = 0;

            for (int i = 0; i < 6; i++)
            {
                fanObjects[i].SetActive(fanStates[i]);
                lightObjects[i].SetActive(lightStates[i]);

                if (fanStates[i])
                    fansOn++;

                if (lightStates[i])
                    lightsOn++;

                people += occupancy[i];
            }

            heatmap.UpdateHeatmap(
                occupancy,
                coveredZones
            );

            powerHUD.UpdateStats(
                totalPowerW,
                config.MaxPowerWatts,
                powerSavedPct,
                fansOn,
                lightsOn,
                0,
                config.NFans,
                config.NLights,
                0,
                people,
                avgTemp,
                avgCO2,
                solver
            );

            var fanIds = new string[6];
            var lightIds = new string[6];
            var fanActive = new bool[6];
            var lightActive = new bool[6];

            for (int i = 0; i < 6; i++)
            {
                fanIds[i] = config.fans[i].id;
                lightIds[i] = config.lights[i].id;
                fanActive[i] = fanObjects[i].isActive;
                lightActive[i] = lightObjects[i].isActive;
            }

            LastApplied = new AppliedHudState
            {
                applied_at_utc = System.DateTime.UtcNow.ToString("o"),
                zone_order = (string[])ZoneLayout.ZoneOrder.Clone(),
                zone_occupancy = (int[])occupancy.Clone(),
                zone_covered = (bool[])coveredZones.Clone(),
                fan_ids = fanIds,
                fans_applied = (bool[])fanStates.Clone(),
                fan_objects_active = fanActive,
                light_ids = lightIds,
                lights_applied = (bool[])lightStates.Clone(),
                light_objects_active = lightActive,
                fans_on = fansOn,
                lights_on = lightsOn,
                total_people = people,
                total_power_watts = totalPowerW,
                power_saved_pct = powerSavedPct,
                avg_temp = avgTemp,
                avg_co2 = avgCO2,
                solver = solver
            };
        }
    }
}
