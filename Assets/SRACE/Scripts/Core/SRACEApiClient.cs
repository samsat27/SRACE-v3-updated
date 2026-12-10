using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using SRACE.Environment;

namespace SRACE.Core
{
    public class SRACEApiClient : MonoBehaviour
    {
        [Header("Connection")]
        public string apiBaseUrl = "http://127.0.0.1:8000";
        public float pollInterval = 5f;

        [Header("References")]
        public SRACEManager manager;

        [Tooltip("Sends one VirtualCCTV frame to the vision service before every /step (added at runtime if missing).")]
        public VisionLink vision;

        [Header("Simulation")]
        public bool pollingEnabled = true;

        private readonly string[] modes =
        {
            "exact",
            "constrained_reward",
            "ppo",
            "hybrid_ppo",
            "stable_hybrid_ppo"
        };

        private readonly string[] zoneOrder = ZoneLayout.ZoneOrder;

        private int modeIndex = 4;

        private bool connected;
        private bool requestSucceeded;
        private bool stepRequested;
        private bool resetRequested;

        private int[] pendingOccupancy;
        private string pendingMode;

        private int successCount;
        private int errorCount;

        private float nextTick;

        private ApiRoomState latestState;

        // Occupancy mode as reported by the backend (/room_state).
        // Unity never sets it. Until the backend has said "preset",
        // the keyboard presets stay disabled.
        private string occupancyMode;

        private Vector2 statusScroll;

        public string OccupancyMode => occupancyMode;

        public bool PresetsAllowed => occupancyMode == "preset";

        // ==========================================
        // API DATA MODELS
        // ==========================================

        [Serializable]
        private class ApiRoomState
        {
            public string room_name;
            public ApiDimensions dimensions;
            public ApiZone[] zones;
            public ApiAppliance[] appliances;
            public string[] zone_order;

            public float total_power_watts;
            public float max_power_watts;
            public float power_saved_pct;

            public string solver;
            public string requested_mode;
            public float solve_time_ms;

            public int total_people;
            public int occupied_zone_count;

            public float avg_temp;
            public float avg_effective_temp;
            public float avg_co2;
            public float avg_lux;

            public bool feasible;
            public bool ventilation_warning;

            public string occupancy_source;
            public string occupancy_mode;
            public int outside_detections;
            public bool occupancy_pending;
            public bool out_of_training_range;

            public ApiMetrics metrics;
            public ApiDecision decision;

            public bool simulation_only;
        }

        [Serializable]
        private class ApiDimensions
        {
            public float width;
            public float depth;
            public float ceiling_height;
        }

        [Serializable]
        private class ApiZone
        {
            public int index;
            public string id;

            public int row;
            public int col;

            public float cx;
            public float cy;

            public int occupancy;
            public bool covered;

            public float airflow_ms;
            public float lux;

            public float temperature_c;
            public float effective_temperature_c;
            public float co2_ppm;
        }

        [Serializable]
        private class ApiAppliance
        {
            public string id;
            public string type;

            public float x;
            public float y;

            public float power_watts;
            public bool active;
        }

        [Serializable]
        private class ApiMetrics
        {
            public int steps;
            public int simulated_seconds;

            public float energy_wh;
            public float baseline_energy_wh;
            public float energy_saved_wh;

            public int total_switches;
            public int occupied_steps;

            public float total_reward;
        }

        [Serializable]
        private class ApiDecision
        {
            public string reason;
        }

        [Serializable]
        private class HudDumpRecord
        {
            public string dumped_at_utc;
            public int backend_step;
            public string occupancy_mode;
            public string occupancy_source;
            public string backend_solver;
            public float backend_total_power_watts;
            public AppliedHudState applied;
        }

        [Serializable]
        private class OccupancyRequest
        {
            public int[] zone_people;
        }

        [Serializable]
        private class ModeRequest
        {
            public string mode;
        }

        [Serializable]
        private class ResetRequest
        {
            public int seed = 42;
        }

        // ==========================================
        // STARTUP
        // ==========================================

        private IEnumerator Start()
        {
            if (manager == null)
                manager = GetComponent<SRACEManager>();

            if (manager == null)
                manager = FindFirstObjectByType<SRACEManager>();

            if (manager == null)
            {
                Debug.LogError("[SRACE-v3] Manager not found.");
                enabled = false;
                yield break;
            }

            yield return null;

            if (!manager.IsReady)
            {
                Debug.LogError("[SRACE-v3] Manager initialization failed.");
                enabled = false;
                yield break;
            }

            apiBaseUrl = apiBaseUrl.TrimEnd('/');

            if (vision == null)
                vision = GetComponent<VisionLink>();

            if (vision == null)
                vision = gameObject.AddComponent<VisionLink>();

            Debug.Log("[SRACE-v3] API client initialized.");
            Debug.Log("[SRACE-v3] Connecting to " + apiBaseUrl);

            yield return FetchRoomState();

            nextTick = Time.unscaledTime + pollInterval;

            yield return CommandLoop();
        }

        // ==========================================
        // KEYBOARD CONTROLS
        // ==========================================

        private void Update()
        {
            if (manager == null || !manager.IsReady)
                return;

            BackendClock.ReportTicking(
                connected && pollingEnabled,
                pollInterval
            );

            HandlePresetKeys();

            if (Input.GetKeyDown(KeyCode.H))
                DumpAppliedState();

            if (Input.GetKeyDown(KeyCode.M))
            {
                modeIndex = (modeIndex + 1) % modes.Length;
                pendingMode = modes[modeIndex];

                Debug.Log(
                    "[SRACE-v3] Requested mode: " + pendingMode
                );
            }

            if (Input.GetKeyDown(KeyCode.Space))
                stepRequested = true;

            if (Input.GetKeyDown(KeyCode.R))
            {
                pendingOccupancy = null;
                pendingMode = null;
                stepRequested = false;
                resetRequested = true;
            }

            if (Input.GetKeyDown(KeyCode.T))
            {
                pollingEnabled = !pollingEnabled;

                nextTick = Time.unscaledTime + pollInterval;

                Debug.Log(
                    "[SRACE-v3] Automatic ticks: " +
                    pollingEnabled
                );
            }
        }

        private static readonly int[][] Presets =
        {
            new int[] {0,0,0,0,0,0},   // 1 Empty
            new int[] {0,0,0,0,1,0},   // 2 Single
            new int[] {0,0,3,3,0,0},   // 3 Cluster
            new int[] {4,4,4,4,4,4},   // 4 Full
            new int[] {5,5,0,0,0,0}    // 5 Front row
        };

        private void HandlePresetKeys()
        {
            for (int k = 0; k < Presets.Length; k++)
            {
                if (!Input.GetKeyDown(KeyCode.Alpha1 + k))
                    continue;

                if (!PresetsAllowed)
                {
                    Debug.Log(
                        "[SRACE-v3] Key " + (k + 1) +
                        " ignored: occupancy mode is " +
                        (occupancyMode ?? "unknown") +
                        " (presets need a backend in preset mode)."
                    );
                    return;
                }

                SendOccupancy(Presets[k]);
                return;
            }
        }

        public void SendOccupancy(int[] zonePeople)
        {
            if (!PresetsAllowed)
            {
                Debug.LogWarning(
                    "[SRACE-v3] Manual occupancy refused: backend is not in preset mode."
                );
                return;
            }

            if (zonePeople == null || zonePeople.Length != 6)
            {
                Debug.LogError("[SRACE-v3] Expected six occupancy values.");
                return;
            }

            foreach (int count in zonePeople)
            {
                if (count < 0)
                {
                    Debug.LogError("[SRACE-v3] Negative occupancy rejected.");
                    return;
                }
            }

            pendingOccupancy = (int[])zonePeople.Clone();
        }

        // ==========================================
        // SERIALIZED COMMAND LOOP
        // ==========================================

        private IEnumerator CommandLoop()
        {
            while (true)
            {
                if (!connected)
                {
                    yield return new WaitForSecondsRealtime(2f);

                    yield return FetchRoomState();

                    nextTick = Time.unscaledTime + pollInterval;

                    continue;
                }

                if (resetRequested)
                {
                    resetRequested = false;

                    string body = JsonUtility.ToJson(
                        new ResetRequest()
                    );

                    yield return Request("POST", "reset", body, false);

                    if (requestSucceeded)
                    {
                        yield return FetchRoomState();

                        BackendClock.RaiseBackendReset();
                    }

                    nextTick = Time.unscaledTime + pollInterval;

                    continue;
                }

                if (pendingMode != null)
                {
                    string requested = pendingMode;
                    pendingMode = null;

                    string body = JsonUtility.ToJson(
                        new ModeRequest { mode = requested }
                    );

                    yield return Request(
                        "POST", "set_mode", body, false
                    );

                    if (requestSucceeded)
                        stepRequested = true;

                    continue;
                }

                if (pendingOccupancy != null)
                {
                    int[] occupancy = pendingOccupancy;
                    pendingOccupancy = null;

                    // The backend may have restarted in blind mode since the key press.
                    if (!PresetsAllowed)
                        continue;

                    string body = JsonUtility.ToJson(
                        new OccupancyRequest
                        {
                            zone_people = occupancy
                        }
                    );

                    yield return Request(
                        "POST", "set_occupancy", body, false
                    );

                    if (requestSucceeded)
                        stepRequested = true;

                    continue;
                }

                bool automaticTick =
                    pollingEnabled &&
                    Time.unscaledTime >= nextTick;

                if (stepRequested || automaticTick)
                {
                    stepRequested = false;

                    // Sensing first: one CCTV frame -> vision service ->
                    // (vision posts counts to the backend) -> ack. Then step,
                    // whether or not the vision service answered.
                    if (PresetsAllowed)
                        vision.MarkIdle();
                    else
                        yield return vision.SendFrame();

                    yield return Request(
                        "POST", "step", null, false
                    );

                    if (requestSucceeded)
                    {
                        yield return FetchRoomState();

                        // One-way clock broadcast: step index and simulated
                        // seconds as confirmed by the backend, nothing else.
                        if (requestSucceeded && latestState != null)
                            BackendClock.RaiseStepApplied(
                                latestState.metrics.steps,
                                latestState.metrics.simulated_seconds
                            );
                    }

                    nextTick = Time.unscaledTime +
                               Mathf.Max(0.1f, pollInterval);

                    continue;
                }

                yield return null;
            }
        }

        // ==========================================
        // HTTP TRANSPORT
        // ==========================================

        private IEnumerator FetchRoomState()
        {
            yield return Request(
                "GET", "room_state", null, true
            );
        }

        private IEnumerator Request(
            string method,
            string endpoint,
            string body,
            bool applyState
        )
        {
            requestSucceeded = false;

            string url = apiBaseUrl + "/" + endpoint;

            using (var request = new UnityWebRequest(url, method))
            {
                request.downloadHandler =
                    new DownloadHandlerBuffer();

                if (body != null)
                {
                    request.uploadHandler =
                        new UploadHandlerRaw(
                            Encoding.UTF8.GetBytes(body)
                        );

                    request.SetRequestHeader(
                        "Content-Type",
                        "application/json"
                    );
                }

                request.timeout = 5;

                yield return request.SendWebRequest();

                if (request.result ==
                    UnityWebRequest.Result.ProtocolError)
                {
                    // The backend answered (e.g. 403/422): still connected.
                    errorCount++;

                    Debug.LogWarning(
                        "[SRACE-v3] " + method + " /" +
                        endpoint + " rejected: HTTP " +
                        request.responseCode + " " +
                        request.downloadHandler.text
                    );

                    yield break;
                }

                if (request.result !=
                    UnityWebRequest.Result.Success)
                {
                    connected = false;
                    errorCount++;

                    Debug.LogWarning(
                        "[SRACE-v3] " + method + " /" +
                        endpoint + " failed: " +
                        request.error + " " +
                        request.downloadHandler.text
                    );

                    yield break;
                }

                if (applyState)
                {
                    try
                    {
                        ParseAndApply(
                            request.downloadHandler.text
                        );
                    }
                    catch (Exception ex)
                    {
                        connected = false;
                        errorCount++;

                        Debug.LogError(
                            "[SRACE-v3] State rejected: " +
                            ex.Message
                        );

                        yield break;
                    }
                }

                connected = true;
                requestSucceeded = true;
                successCount++;
            }
        }

        // ==========================================
        // VALIDATE AND APPLY BACKEND STATE
        // ==========================================

        private void ParseAndApply(string json)
        {
            var state =
                JsonUtility.FromJson<ApiRoomState>(json);

            if (state == null ||
                state.zones == null ||
                state.appliances == null ||
                state.metrics == null ||
                state.dimensions == null ||
                state.zone_order == null)
            {
                throw new Exception("Incomplete room state.");
            }

            var config = manager.Config;

            if (state.zones.Length != 6 ||
                state.appliances.Length != 12 ||
                state.zone_order.Length != 6 ||
                !state.simulation_only)
            {
                throw new Exception("Unexpected backend configuration.");
            }

            if (Mathf.Abs(state.max_power_watts - 690f) > 0.01f ||
                Mathf.Abs(state.dimensions.width - config.width) > 0.01f ||
                Mathf.Abs(state.dimensions.depth - config.depth) > 0.01f ||
                Mathf.Abs(state.dimensions.ceiling_height -
                          config.ceilingHeight) > 0.01f)
            {
                throw new Exception("Room configuration mismatch.");
            }

            int[] occupancy = new int[6];
            bool[] covered = new bool[6];
            bool[] seenZones = new bool[6];

            for (int i = 0; i < 6; i++)
            {
                if (state.zone_order[i] != zoneOrder[i])
                    throw new Exception("Zone order mismatch.");
            }

            foreach (var zone in state.zones)
            {
                int index = zone.index;

                if (index < 0 || index >= 6 ||
                    seenZones[index] ||
                    zone.id != zoneOrder[index] ||
                    zone.occupancy < 0)
                {
                    throw new Exception("Invalid zone mapping.");
                }

                seenZones[index] = true;

                occupancy[index] = zone.occupancy;
                covered[index] = zone.covered;
            }

            var appliances =
                new Dictionary<string, ApiAppliance>();

            foreach (var appliance in state.appliances)
            {
                if (string.IsNullOrEmpty(appliance.id) ||
                    appliances.ContainsKey(appliance.id))
                {
                    throw new Exception("Invalid appliance ID.");
                }

                appliances.Add(appliance.id, appliance);
            }

            bool[] fans = new bool[6];
            bool[] lights = new bool[6];

            float calculatedPower = 0f;

            for (int i = 0; i < 6; i++)
            {
                var fan = config.fans[i];
                var light = config.lights[i];

                if (!appliances.TryGetValue(
                        fan.id, out ApiAppliance fanState) ||
                    fanState.type != "fan")
                {
                    throw new Exception("Missing fan: " + fan.id);
                }

                if (!appliances.TryGetValue(
                        light.id, out ApiAppliance lightState) ||
                    lightState.type != "light")
                {
                    throw new Exception("Missing light: " + light.id);
                }

                ValidateAppliance(
                    fanState, fan.x, fan.y, fan.powerWatts
                );

                ValidateAppliance(
                    lightState, light.x, light.y, light.powerWatts
                );

                fans[i] = fanState.active;
                lights[i] = lightState.active;

                if (fans[i])
                    calculatedPower += fan.powerWatts;

                if (lights[i])
                    calculatedPower += light.powerWatts;
            }

            if (Mathf.Abs(
                    calculatedPower - state.total_power_watts
                ) > 0.01f)
            {
                throw new Exception("Appliance power mismatch.");
            }

            int people = 0;

            foreach (int count in occupancy)
                people += count;

            if (people != state.total_people)
                throw new Exception("Occupancy total mismatch.");

            manager.ApplyApiState(
                occupancy,
                fans,
                lights,
                new bool[0],
                covered,
                state.total_power_watts,
                state.power_saved_pct,
                state.avg_temp,
                state.avg_co2,
                state.solver
            );

            latestState = state;

            BackendClock.ReportTime(
                state.metrics.steps,
                state.metrics.simulated_seconds
            );

            string previousMode = occupancyMode;

            occupancyMode = string.IsNullOrEmpty(state.occupancy_mode)
                ? null
                : state.occupancy_mode;

            if (occupancyMode != previousMode)
            {
                Debug.Log(
                    "[SRACE-v3] Backend occupancy mode: " +
                    (occupancyMode ?? "unknown (presets disabled)")
                );

                if (!PresetsAllowed)
                    pendingOccupancy = null;
            }

            int confirmedMode = Array.IndexOf(
                modes, state.requested_mode
            );

            if (confirmedMode >= 0 && pendingMode == null)
                modeIndex = confirmedMode;

            Debug.Log(
                "[SRACE-v3] Step " + state.metrics.steps +
                " | " + state.solver +
                " | People: " + state.total_people +
                " | Power: " +
                state.total_power_watts.ToString("F0") + " W" +
                " | Feasible: " + state.feasible
            );
        }

        private void ValidateAppliance(
            ApiAppliance appliance,
            float x,
            float y,
            float watts
        )
        {
            if (Mathf.Abs(appliance.x - x) > 0.01f ||
                Mathf.Abs(appliance.y - y) > 0.01f ||
                Mathf.Abs(appliance.power_watts - watts) > 0.01f)
            {
                throw new Exception(
                    "Appliance configuration mismatch: " +
                    appliance.id
                );
            }
        }

        // ==========================================
        // PERFORMANCE OVERLAY
        // ==========================================

        public string GetStatusText()
        {
            if (!connected)
                return "DISCONNECTED / CONNECTING";

            return pollingEnabled
                ? "CONNECTED - AUTO"
                : "CONNECTED - PAUSED";
        }

        // ==========================================
        // HUD DUMP (key H)
        // ==========================================

        /// <summary>Folder for HUD dumps: <project>/Logs/srace_hud, kept apart from evaluation logs.</summary>
        public static string HudDumpDirectory =>
            Path.GetFullPath(
                Path.Combine(Application.dataPath, "..", "Logs", "srace_hud")
            );

        public void DumpAppliedState()
        {
            var applied = manager != null ? manager.LastApplied : null;

            if (applied == null || latestState == null)
            {
                Debug.LogWarning(
                    "[SRACE-v3] HUD dump: nothing applied yet."
                );
                return;
            }

            var record = new HudDumpRecord
            {
                dumped_at_utc = DateTime.UtcNow.ToString("o"),
                backend_step = latestState.metrics.steps,
                occupancy_mode = occupancyMode ?? "unknown",
                occupancy_source = latestState.occupancy_source,
                backend_solver = latestState.solver,
                backend_total_power_watts = latestState.total_power_watts,
                applied = applied
            };

            try
            {
                string dir = HudDumpDirectory;

                Directory.CreateDirectory(dir);

                File.AppendAllText(
                    Path.Combine(dir, "hud_applied.jsonl"),
                    JsonUtility.ToJson(record) + "\n"
                );

                string latest = Path.Combine(dir, "hud_applied_latest.json");

                File.WriteAllText(latest, JsonUtility.ToJson(record, true));

                Debug.Log(
                    "[SRACE-v3] HUD dump (step " + record.backend_step +
                    ", " + applied.total_people + " people, " +
                    applied.total_power_watts.ToString("F0") + " W) -> " +
                    latest
                );
            }
            catch (Exception ex)
            {
                Debug.LogError("[SRACE-v3] HUD dump failed: " + ex.Message);
            }
        }

        private void DrawModeBanner()
        {
            string text;
            Color color;

            if (occupancyMode == "blind")
            {
                text = "BLIND MODE \u2013 occupancy from camera";
                color = new Color(0.35f, 0.75f, 1f);
            }
            else if (occupancyMode == "preset")
            {
                text = "PRESET MODE";
                color = new Color(1f, 0.75f, 0.25f);
            }
            else
            {
                text = "MODE UNKNOWN \u2013 presets disabled";
                color = new Color(1f, 0.45f, 0.45f);
            }

            var style = new GUIStyle(GUI.skin.box)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true
            };

            style.normal.textColor = Color.black;

            Color oldBg = GUI.backgroundColor;
            Color oldColor = GUI.color;

            GUI.backgroundColor = color;
            GUI.color = Color.white;

            // Solid fill so the banner colour is unmistakable.
            Rect r = GUILayoutUtility.GetRect(
                new GUIContent(text), style, GUILayout.Height(30f)
            );

            GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, false, 0f, color, 0f, 0f);
            GUI.Label(r, text, style);

            GUI.backgroundColor = oldBg;
            GUI.color = oldColor;
        }

        private static string ZoneLine(Dictionary<string, int> values, int first, int last)
        {
            var parts = new List<string>();

            for (int n = first; n <= last; n++)
            {
                string id = "Z" + n;
                parts.Add(id + " " + (values.TryGetValue(id, out int v) ? v.ToString() : "-"));
            }

            return string.Join("  |  ", parts);
        }

        private void OnGUI()
        {
            // Drawn on top of PowerHUD's sidebar background.
            GUI.depth = 0;

            GUILayout.BeginArea(
                HudLayout.StatusPanelRect,
                GUI.skin.box
            );

            DrawModeBanner();

            statusScroll = GUILayout.BeginScrollView(statusScroll);

            GUILayout.Label("SRACE-v3 | SIMULATION");

            Color oldColor = GUI.color;

            GUI.color = connected
                ? new Color(0.5f, 1f, 0.6f)
                : new Color(1f, 0.45f, 0.45f);

            GUILayout.Label(GetStatusText());

            if (vision != null)
            {
                GUI.color = Color.white;
                string visionLine = vision.StatusLine(out Color visionColor);
                GUI.color = visionColor;
                GUILayout.Label(visionLine);

                if (!vision.CalibrationOk)
                {
                    GUI.color = new Color(1f, 0.45f, 0.45f);
                    GUILayout.Label("CCTV " + vision.CalibrationMessage);
                }
            }

            GUI.color = oldColor;

            if (latestState != null)
            {
                var s = latestState;
                var m = s.metrics;

                if (!connected)
                    GUILayout.Label("Showing last confirmed state");

                GUILayout.Space(5);

                GUILayout.Label("Controller: " + s.solver);

                GUILayout.Label(
                    "Simulated time: " +
                    m.simulated_seconds + " s"
                );

                GUILayout.Label(
                    "Occupancy: " + s.total_people +
                    " | Source: " + s.occupancy_source
                );

                GUILayout.Label(
                    "Power: " +
                    s.total_power_watts.ToString("F0") +
                    " / 690 W"
                );

                GUILayout.Label(
                    "Power saving: " +
                    s.power_saved_pct.ToString("F1") + "%"
                );

                GUILayout.Label(
                    "Energy: " +
                    m.energy_wh.ToString("F3") + " Wh"
                );

                GUILayout.Label(
                    "Baseline: " +
                    m.baseline_energy_wh.ToString("F3") + " Wh"
                );

                GUILayout.Label(
                    "Energy saved: " +
                    m.energy_saved_wh.ToString("F3") + " Wh"
                );

                string energySaving =
                    m.baseline_energy_wh > 0f
                    ? (
                        100f * m.energy_saved_wh /
                        m.baseline_energy_wh
                      ).ToString("F2") + "%"
                    : "N/A";

                GUILayout.Label(
                    "Cumulative saving: " + energySaving
                );

                GUILayout.Label(
                    "Appliance switches: " +
                    m.total_switches
                );

                GUILayout.Space(5);

                GUILayout.Label(
                    "Actual temperature: " +
                    s.avg_temp.ToString("F2") + " C"
                );

                GUILayout.Label(
                    "Effective temperature: " +
                    s.avg_effective_temp.ToString("F2") + " C"
                );

                GUILayout.Label(
                    "CO2: " +
                    s.avg_co2.ToString("F0") + " ppm"
                );

                GUILayout.Label(
                    "Illuminance: " +
                    s.avg_lux.ToString("F1") + " lux"
                );

                GUILayout.Label(
                    "Decision time: " +
                    s.solve_time_ms.ToString("F3") + " ms"
                );

                GUI.color = s.feasible
                    ? new Color(0.5f, 1f, 0.6f)
                    : new Color(1f, 0.45f, 0.45f);

                GUILayout.Label(
                    "Service: " +
                    (s.feasible ? "FEASIBLE" : "VIOLATION")
                );

                GUI.color = oldColor;

                if (s.ventilation_warning)
                    GUILayout.Label("WARNING: Ventilation required");

                if (s.out_of_training_range)
                    GUILayout.Label("WARNING: Outside training range");

                if (s.decision != null)
                    GUILayout.Label(
                        "Decision: " + s.decision.reason
                    );

                GUILayout.Space(5);

                // What the controller actually received: camera detections
                // as applied by the backend on the last /step.
                GUILayout.Label("Detected (camera → backend)");

                var detected = new Dictionary<string, int>();

                foreach (var z in s.zones)
                    detected[z.id] = z.occupancy;

                GUILayout.Label(ZoneLine(detected, 1, 3));
                GUILayout.Label(ZoneLine(detected, 4, 6));

                GUILayout.Space(5);

                GUILayout.Label("ZONE LIGHT / AIRFLOW");

                for (int i = 0; i < s.zones.Length; i++)
                {
                    var z = s.zones[i];

                    GUILayout.Label(
                        z.id + ": " +
                        z.lux.ToString("F0") + " lx | " +
                        z.airflow_ms.ToString("F2") + " m/s"
                    );
                }
            }

            GUILayout.Space(8);

            GUILayout.Label("KEYBOARD CONTROLS");

            if (PresetsAllowed)
            {
                GUILayout.Label("1 Empty | 2 Single | 3 Cluster");
                GUILayout.Label("4 Full | 5 Front row");
            }
            else
            {
                GUILayout.Label("1-5 presets: disabled (" +
                                (occupancyMode ?? "mode unknown") + ")");
            }

            GUILayout.Label("M Controller | R Reset");
            GUILayout.Label("Space Step | T Pause / Resume");
            GUILayout.Label("H Dump applied HUD state");

            GUILayout.EndScrollView();

            GUILayout.EndArea();
        }
    }
}
