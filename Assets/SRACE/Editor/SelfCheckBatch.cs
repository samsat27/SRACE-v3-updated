// SelfCheckBatch.cs: headless checks for CI / batchmode.
//
// Usage (Editor closed):
//   Unity.exe -batchmode -nographics -quit -projectPath <repo>
//     -executeMethod SRACE.EditorTools.SelfCheckBatch.Run -logFile <log>
//
// Runs the config-level 6/6/6 checks and verifies room1's serialized
// setup. The runtime object checks run in Play mode (SRACEManager).

using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using SRACE.Core;

namespace SRACE.EditorTools
{
    public static class SelfCheckBatch
    {
        private const string ScenePath = "Assets/room1.unity";
        private const string ExpectedApiUrl = "http://127.0.0.1:8000";

        public static void Run()
        {
            var errors = new List<string>();

            // 1. Config-level checks on the same asset SRACEManager loads.
            var asset = Resources.Load<TextAsset>("classroom_real");

            if (asset == null)
            {
                errors.Add("Resources/classroom_real not found.");
            }
            else
            {
                var cfg = RoomConfigLoader.LoadFromTextAsset(asset);
                errors.AddRange(TwinSelfCheck.CheckConfig(cfg));

                if (cfg != null && cfg.zones.Count == 6)
                    Debug.Log(TwinSelfCheck.DescribeLayout(cfg));
            }

            // 2. Build Settings contain room1.
            bool inBuild = EditorBuildSettings.scenes.Any(
                s => s.enabled && s.path == ScenePath
            );

            if (!inBuild)
                errors.Add(ScenePath + " is not an enabled scene in Build Settings.");

            // 3. Scene wiring: one manager, one API client on the same object, correct URL.
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

            var managers = Object.FindObjectsByType<SRACEManager>(FindObjectsSortMode.None);
            var clients = Object.FindObjectsByType<SRACEApiClient>(FindObjectsSortMode.None);

            if (managers.Length != 1)
                errors.Add($"room1 has {managers.Length} SRACEManager(s), expected 1.");

            if (clients.Length != 1)
                errors.Add($"room1 has {clients.Length} SRACEApiClient(s), expected 1.");

            if (clients.Length == 1)
            {
                if (clients[0].apiBaseUrl != ExpectedApiUrl)
                    errors.Add($"apiBaseUrl is '{clients[0].apiBaseUrl}', expected '{ExpectedApiUrl}'.");

                if (managers.Length == 1 &&
                    clients[0].gameObject != managers[0].gameObject)
                    errors.Add("SRACEApiClient is not on the SRACEManager GameObject.");
            }

            // 4. Hidden crowd world: seats, chairs, NavMesh, assembly isolation.
            var cfgForCrowd = asset != null ? RoomConfigLoader.LoadFromTextAsset(asset) : null;
            errors.AddRange(CrowdWorldCheck.Run(cfgForCrowd));

            // 5. VirtualCCTV: one, not the main camera, full frame, blind to
            //    ViewerOnly, calibration file matches its current pose.
            errors.AddRange(TwinSelfCheck.CheckCctv(cfgForCrowd));

            foreach (var error in errors)
                Debug.LogError("[SRACE-v3] Batch self-check: " + error);

            if (errors.Count == 0)
                Debug.Log("[SRACE-v3] Batch self-check PASS.");
            else
                Debug.LogError($"[SRACE-v3] Batch self-check FAILED with {errors.Count} error(s).");

            EditorApplication.Exit(errors.Count == 0 ? 0 : 1);
        }
    }
}
