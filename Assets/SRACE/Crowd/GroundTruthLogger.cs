// GroundTruthLogger.cs: true per-zone counts of the hidden crowd, for
// offline evaluation only.
//
// On every backend step the crowd has synced to, appends one row to
//   <repo>/runs/eval/ground_truth_<scenario>_<seed>_<yyyyMMdd_HHmmss>.csv
// plus a sidecar .json describing the run. Written to disk only: this class
// uses System.IO and nothing else, never the network, and SRACE.Runtime (the
// API client) cannot reference it. Nothing in backend/, core/, ml/ or
// vision/ reads runs/eval (checked by test_crowd_isolation.py).
//
// Counting: a seated (or settling) student counts in their seat's zone tag;
// any other student counts in the zone containing their position. Students
// in the corridor are "outside" and are not in any zone (GroundTruthCounter).
//
// Also, for every VirtualCCTV frame (VisionFrameClock), one row keyed by
// frame id in runs/eval/ground_truth_frames_<scenario>_<seed>_<stamp>.csv.

using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using SRACE.Core;

namespace SRACE.Crowd
{
    [RequireComponent(typeof(CrowdScheduler))]
    public class GroundTruthLogger : MonoBehaviour
    {
        public static string EvalDirectory =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "runs", "eval"));

        [Tooltip("Turn off to run the crowd without writing ground truth.")]
        public bool logGroundTruth = true;

        public string CurrentFile { get; private set; }
        public int RowsWritten { get; private set; }

        /// <summary>runs/eval/ground_truth_frames_*.csv of the current run (null until the first frame).</summary>
        public string FramesFile { get; private set; }

        private static readonly Encoding NoBom = new UTF8Encoding(false);

        private CrowdScheduler scheduler;
        private bool fileStarted;

        private void Awake()
        {
            scheduler = GetComponent<CrowdScheduler>();
        }

        private void OnEnable()
        {
            if (scheduler == null)
                scheduler = GetComponent<CrowdScheduler>();

            scheduler.Restarted += OnRestarted;
            scheduler.Synced += OnSynced;
            VisionFrameClock.FrameCaptured += OnFrameCaptured;
        }

        private void OnDisable()
        {
            scheduler.Restarted -= OnRestarted;
            scheduler.Synced -= OnSynced;
            VisionFrameClock.FrameCaptured -= OnFrameCaptured;
        }

        private void OnRestarted()
        {
            CurrentFile = null;
            FramesFile = null;
            fileStarted = false;
            RowsWritten = 0;

            scheduler.GroundTruthStatus = !logGroundTruth
                ? "off"
                : scheduler.FreeRunning ? "off (free run)" : "waiting for first step";
        }

        private void OnSynced(int backendStep, int backendSimSeconds, float crowdTime)
        {
            if (!logGroundTruth || scheduler.FreeRunning || scheduler.Current == null)
                return;

            try
            {
                if (!fileStarted)
                    StartFile();

                File.AppendAllText(CurrentFile, Row(backendStep, backendSimSeconds, crowdTime), NoBom);
                RowsWritten++;
                scheduler.GroundTruthStatus = $"{RowsWritten} rows -> {Path.GetFileName(CurrentFile)}";
            }
            catch (Exception ex)
            {
                scheduler.GroundTruthStatus = "ERROR";
                Debug.LogError("[SRACE-v3] Ground truth write failed: " + ex.Message);
            }
        }

        private void StartFile()
        {
            Directory.CreateDirectory(EvalDirectory);

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string stem = $"ground_truth_{scheduler.Current.name}_{scheduler.Seed}_{stamp}";
            string path = Path.Combine(EvalDirectory, stem + ".csv");

            for (int i = 2; File.Exists(path); i++)
                path = Path.Combine(EvalDirectory, $"{stem}_{i}.csv");

            File.WriteAllText(path,
                "backend_step,backend_sim_s,crowd_t_s,utc,Z1,Z2,Z3,Z4,Z5,Z6,total,seated,walking,outside\n",
                NoBom);

            var meta = new RunInfo
            {
                scenario = scheduler.Current.name,
                seed = scheduler.Seed,
                started_utc = DateTime.UtcNow.ToString("o"),
                room_width = scheduler.Seats.width,
                room_depth = scheduler.Seats.depth,
                zone_order_backend_index = ZoneLayout.ZoneOrder,
                counting = "seated/settling -> seat zone tag; others -> zone containing (x, z); corridor -> outside",
                reproducibility = "event timeline, seat and character choices are exact per (scenario, seed); " +
                                  "walking positions depend on NavMesh avoidance and are approximate",
                note = "Ground truth for offline evaluation only. Never sent to the backend or controller."
            };

            File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonUtility.ToJson(meta, true), NoBom);

            CurrentFile = path;
            fileStarted = true;

            Debug.Log("[SRACE-v3] Ground truth -> " + path);
        }

        [Serializable]
        private class RunInfo
        {
            public string scenario;
            public int seed;
            public string started_utc;
            public float room_width;
            public float room_depth;
            public string[] zone_order_backend_index;
            public string counting;
            public string reproducibility;
            public string note;
        }

        private string Row(int backendStep, int backendSimSeconds, float crowdTime)
        {
            var c = GroundTruthCounter.Count(scheduler);
            var inv = CultureInfo.InvariantCulture;

            return string.Join(",",
                backendStep.ToString(inv),
                backendSimSeconds.ToString(inv),
                crowdTime.ToString("F1", inv),
                DateTime.UtcNow.ToString("o", inv),
                c.byLabel[0], c.byLabel[1], c.byLabel[2], c.byLabel[3], c.byLabel[4], c.byLabel[5],
                c.Total, c.seated, c.walking, c.outside) + "\n";
        }

        // ------------------------------------------------------------
        // Per-frame ground truth: one row at the instant each VirtualCCTV
        // frame is captured, keyed by frame id, for offline evaluation of the
        // vision service's detections (Logs/vision_frames) against the truth.

        private void OnFrameCaptured(string frameId)
        {
            if (!logGroundTruth || scheduler.FreeRunning || scheduler.Current == null || !scheduler.Started)
                return;

            try
            {
                if (FramesFile == null)
                {
                    Directory.CreateDirectory(EvalDirectory);

                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    string path = Path.Combine(EvalDirectory,
                        $"ground_truth_frames_{scheduler.Current.name}_{scheduler.Seed}_{stamp}.csv");

                    for (int i = 2; File.Exists(path); i++)
                        path = Path.Combine(EvalDirectory,
                            $"ground_truth_frames_{scheduler.Current.name}_{scheduler.Seed}_{stamp}_{i}.csv");

                    File.WriteAllText(path,
                        "frame_id,backend_step,crowd_t_s,utc,Z1,Z2,Z3,Z4,Z5,Z6,total,seated,walking,outside\n",
                        NoBom);

                    FramesFile = path;
                }

                var c = GroundTruthCounter.Count(scheduler);
                var inv = CultureInfo.InvariantCulture;

                File.AppendAllText(FramesFile, string.Join(",",
                    frameId,
                    BackendClock.Steps.ToString(inv),
                    scheduler.CrowdTime.ToString("F1", inv),
                    DateTime.UtcNow.ToString("o", inv),
                    c.byLabel[0], c.byLabel[1], c.byLabel[2], c.byLabel[3], c.byLabel[4], c.byLabel[5],
                    c.Total, c.seated, c.walking, c.outside) + "\n", NoBom);
            }
            catch (Exception ex)
            {
                Debug.LogError("[SRACE-v3] Per-frame ground truth write failed: " + ex.Message);
            }
        }

        /// <summary>Backend zone index for a point, or -1 outside the room (see GroundTruthCounter).</summary>
        public static int ZoneIndexAt(Vector3 p, float width, float depth) =>
            GroundTruthCounter.ZoneIndexAt(p, width, depth);
    }
}
