// CrowdDryRun.cs: headless Play-mode run of a crowd scenario, for testing.
//
// Usage (Editor closed; note: no -quit, the method exits by itself):
//   Unity.exe -batchmode -nographics -projectPath <repo>
//     -executeMethod SRACE.EditorTools.CrowdDryRun.Run
//     -dryRunScenario regular_lecture [-dryRunSteps 400] [-dryRunSeed 1001]
//     -logFile <log>
//
// The real SRACEApiClient is disabled (unsaved scene change), so nothing is
// sent to any backend. Instead this tool plays the backend clock: it raises
// BackendClock.StepApplied(k, 5k) every FramesPerStep frames with a fixed
// frame time. The ground-truth CSV it produces is moved to
// Logs/crowd_dryrun/ so runs/eval only ever holds real runs.

using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using SRACE.Core;
using SRACE.Crowd;

namespace SRACE.EditorTools
{
    [InitializeOnLoad]
    public static class CrowdDryRun
    {
        private const string ActiveKey = "SRACE_DryRun_Active";
        private const string ScenarioKey = "SRACE_DryRun_Scenario";
        private const string StepsKey = "SRACE_DryRun_Steps";
        private const string SeedKey = "SRACE_DryRun_Seed";

        private const float FrameSeconds = 1f / 30f;
        private const int FramesPerStep = 30;        // 1 real s per backend step -> 5x playback

        private static int frame;
        private static int waitFrames;
        private static int step;
        private static int maxTotal;
        private static bool started;

        static CrowdDryRun()
        {
            if (SessionState.GetBool(ActiveKey, false))
                EditorApplication.update += Tick;
        }

        public static void Run()
        {
            var args = System.Environment.GetCommandLineArgs();

            SessionState.SetString(ScenarioKey, Arg(args, "-dryRunScenario", "regular_lecture"));
            SessionState.SetInt(StepsKey, int.Parse(Arg(args, "-dryRunSteps", "400")));
            SessionState.SetInt(SeedKey, int.Parse(Arg(args, "-dryRunSeed", "-1")));
            SessionState.SetBool(ActiveKey, true);

            EditorSceneManager.OpenScene(CrowdWorldBuilder.ScenePath, OpenSceneMode.Single);

            // Never talk to a backend during the dry run (not saved to the scene).
            foreach (var client in Object.FindObjectsByType<SRACEApiClient>(FindObjectsSortMode.None))
                client.enabled = false;

            var scheduler = Object.FindFirstObjectByType<CrowdScheduler>();
            var names = scheduler.scenarios.Select(s => s.name).ToList();
            int index = names.IndexOf(SessionState.GetString(ScenarioKey, ""));

            if (index < 0)
            {
                Debug.LogError("[SRACE-v3] Dry run: unknown scenario. Have: " + string.Join(", ", names));
                Finish(1);
                return;
            }

            scheduler.scenarioIndex = index;
            scheduler.seedOverride = SessionState.GetInt(SeedKey, -1);

            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
            EditorApplication.isPlaying = true;
        }

        private static string Arg(string[] args, string name, string fallback)
        {
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static void Tick()
        {
            if (!EditorApplication.isPlaying)
                return;

            var scheduler = Object.FindFirstObjectByType<CrowdScheduler>();
            var logger = scheduler != null ? scheduler.GetComponent<GroundTruthLogger>() : null;

            if (scheduler == null || logger == null)
            {
                if (++waitFrames > 600)
                {
                    Debug.LogError("[SRACE-v3] Dry run: no CrowdScheduler with GroundTruthLogger in Play mode " +
                                   "(run SRACE > Build Crowd World).");
                    Finish(1);
                }
                return;
            }

            if (!started)
            {
                started = true;
                Time.captureDeltaTime = FrameSeconds;
                BackendClock.ReportTime(0, 0);
                Debug.Log("[SRACE-v3] Dry run: playing " + SessionState.GetString(ScenarioKey, "") +
                          " for " + SessionState.GetInt(StepsKey, 400) + " steps.");
            }

            BackendClock.ReportTicking(true, FramesPerStep * FrameSeconds);

            if (++frame % FramesPerStep != 0)
                return;

            step++;
            BackendClock.RaiseStepApplied(step, step * BackendClock.SecondsPerStep);

            int present = scheduler.ActiveAgents.Count();
            int seated = scheduler.ActiveAgents.Count(a => a.IsSeatedOrSettling);
            maxTotal = Mathf.Max(maxTotal, seated);

            if (step % 20 == 0)
                Debug.Log($"[SRACE-v3] Dry run: step {step} t {scheduler.CrowdTime:F0} s, " +
                          $"agents {present}, seated {seated} | {scheduler.GroundTruthStatus}");

            if (step < SessionState.GetInt(StepsKey, 400))
                return;

            string csv = logger.CurrentFile;
            int code = 0;

            if (string.IsNullOrEmpty(csv) || !File.Exists(csv))
            {
                Debug.LogError("[SRACE-v3] Dry run: no ground-truth file was written.");
                code = 1;
            }
            else
            {
                string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "crowd_dryrun"));
                Directory.CreateDirectory(outDir);

                string dest = Path.Combine(outDir, Path.GetFileName(csv));
                File.Move(csv, dest);

                string json = Path.ChangeExtension(csv, ".json");
                if (File.Exists(json))
                    File.Move(json, Path.ChangeExtension(dest, ".json"));

                Debug.Log($"[SRACE-v3] Dry run done: {logger.RowsWritten} rows, peak seated {maxTotal} -> {dest}");
            }

            Finish(code);
        }

        private static void Finish(int code)
        {
            SessionState.EraseBool(ActiveKey);
            EditorApplication.update -= Tick;
            Time.captureDeltaTime = 0f;
            EditorApplication.Exit(code);
        }
    }
}
