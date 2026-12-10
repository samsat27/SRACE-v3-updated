// BaselineCapture.cs: offline evaluation capture (NOT part of the live loop).
//
// Plays one crowd scenario headlessly and, at evenly spaced moments, saves
// the VirtualCCTV frame (the same CaptureJpeg the live loop sends) together
// with the matching ground truth, for scripts/baseline_check.py:
//
//   runs/eval/baseline_check/<scenario>/frames/<frame_id>.jpg
//   runs/eval/baseline_check/<scenario>/gt/<frame_id>.json
//   runs/eval/baseline_check/<scenario>/index.csv
//
// Ground truth per frame: per-zone counts (GroundTruthCounter, the same rule
// as the ground-truth logger) and, per student, the visible bounding box and
// pixel count from a per-student ID mask (occluders included), the
// unoccluded pixel count from a solo render, the visible fraction, the
// seated flag and the projected foot point.
//
// Usage (Editor closed; WITH graphics, i.e. no -nographics; no -quit):
//   Unity.exe -batchmode -projectPath <repo>
//     -executeMethod SRACE.EditorTools.BaselineCapture.Run
//     -baselineScenario regular_lecture [-baselineFrames 24] [-baselineSeed -1]
//     -logFile <log>
//
// Nothing here talks to the network; the API client is disabled for the run
// (unsaved scene change) and this tool plays the backend clock itself.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using SRACE.Core;
using SRACE.Crowd;
using SRACE.Environment;

namespace SRACE.EditorTools
{
    [InitializeOnLoad]
    public static class BaselineCapture
    {
        private const string ActiveKey = "SRACE_Baseline_Active";
        private const string ScenarioKey = "SRACE_Baseline_Scenario";
        private const string FramesKey = "SRACE_Baseline_Frames";
        private const string SeedKey = "SRACE_Baseline_Seed";

        internal const string MaskShaderPath = "Assets/SRACE/Editor/Shaders/IdMask.shader";

        private const float FrameSeconds = 1f / 30f;
        private const int FramesPerStep = 30;
        private const int CaptureOffset = 20;       // frames into a step: crowd mid-way to the next boundary
        private const int SoloLayer = 31;

        private static int frame;
        private static int step;
        private static int waitFrames;
        private static bool started;
        private static int[] captureSteps;
        private static int captured;
        private static string outDir;
        private static StringBuilder index;

        private static RenderTexture maskTarget;
        private static Texture2D maskRead;
        internal static Shader maskShader;

        static BaselineCapture()
        {
            if (SessionState.GetBool(ActiveKey, false))
                EditorApplication.update += Tick;
        }

        public static string BaselineRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "runs", "eval", "baseline_check"));

        public static void Run()
        {
            var args = System.Environment.GetCommandLineArgs();

            SessionState.SetString(ScenarioKey, Arg(args, "-baselineScenario", "regular_lecture"));
            SessionState.SetInt(FramesKey, int.Parse(Arg(args, "-baselineFrames", "24")));
            SessionState.SetInt(SeedKey, int.Parse(Arg(args, "-baselineSeed", "-1")));
            SessionState.SetBool(ActiveKey, true);

            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                Debug.LogError("[SRACE-v3] Baseline capture needs graphics: run without -nographics.");
                Finish(1);
                return;
            }

            EditorSceneManager.OpenScene(CrowdWorldBuilder.ScenePath, OpenSceneMode.Single);

            foreach (var client in UnityEngine.Object.FindObjectsByType<SRACEApiClient>(FindObjectsSortMode.None))
                client.enabled = false;

            var scheduler = UnityEngine.Object.FindFirstObjectByType<CrowdScheduler>();
            var names = scheduler.scenarios.Select(s => s.name).ToList();
            int i = names.IndexOf(SessionState.GetString(ScenarioKey, ""));

            if (i < 0)
            {
                Debug.LogError("[SRACE-v3] Baseline: unknown scenario. Have: " + string.Join(", ", names));
                Finish(1);
                return;
            }

            scheduler.scenarioIndex = i;
            scheduler.seedOverride = SessionState.GetInt(SeedKey, -1);

            // runs/eval/baseline_check holds this tool's output only.
            var logger = scheduler.GetComponent<GroundTruthLogger>();
            if (logger != null)
                logger.logGroundTruth = false;

            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
            EditorApplication.isPlaying = true;
        }

        private static string Arg(string[] args, string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static void Tick()
        {
            if (!EditorApplication.isPlaying)
                return;

            var scheduler = UnityEngine.Object.FindFirstObjectByType<CrowdScheduler>();
            var manager = UnityEngine.Object.FindFirstObjectByType<SRACEManager>();
            var cctv = UnityEngine.Object.FindFirstObjectByType<VirtualCCTV>();

            if (scheduler == null || manager == null || !manager.IsReady || cctv == null)
            {
                if (++waitFrames > 600)
                {
                    Debug.LogError("[SRACE-v3] Baseline: scene not ready (scheduler, manager or VirtualCCTV missing).");
                    Finish(1);
                }
                return;
            }

            if (!started)
            {
                started = true;

                var logger = scheduler.GetComponent<GroundTruthLogger>();
                if (logger != null)
                    logger.logGroundTruth = false;

                if (!cctv.CheckCalibration(manager.Config.width, manager.Config.depth))
                {
                    Debug.LogError("[SRACE-v3] Baseline: " + cctv.CalibrationMessage);
                    Finish(1);
                    return;
                }

                // A lit, occupied classroom: all ceiling lights on.
                foreach (var light in manager.LightObjects)
                    light.SetActive(true);

                maskShader = AssetDatabase.LoadAssetAtPath<Shader>(MaskShaderPath);
                if (maskShader == null)
                {
                    Debug.LogError("[SRACE-v3] Baseline: mask shader missing at " + MaskShaderPath);
                    Finish(1);
                    return;
                }

                Time.captureDeltaTime = FrameSeconds;
                BackendClock.ReportTime(0, 0);
            }

            BackendClock.ReportTicking(true, FramesPerStep * FrameSeconds);

            frame++;

            if (frame % FramesPerStep == 0)
            {
                step++;
                BackendClock.RaiseStepApplied(step, step * BackendClock.SecondsPerStep);
            }

            if (scheduler.Current == null || !scheduler.Started)
                return;

            if (captureSteps == null)
                PlanCaptures(scheduler);

            if (captured < captureSteps.Length &&
                step == captureSteps[captured] &&
                frame % FramesPerStep == CaptureOffset)
            {
                try
                {
                    Capture(scheduler, cctv);
                }
                catch (Exception ex)
                {
                    Debug.LogError("[SRACE-v3] Baseline capture failed: " + ex);
                    Finish(1);
                    return;
                }

                captured++;

                if (captured == captureSteps.Length)
                {
                    File.WriteAllText(Path.Combine(outDir, "index.csv"), index.ToString(), new UTF8Encoding(false));
                    Debug.Log($"[SRACE-v3] Baseline: {captured} frames -> {outDir}");
                    Finish(0);
                }
            }
        }

        private static void PlanCaptures(CrowdScheduler scheduler)
        {
            int frames = Mathf.Max(1, SessionState.GetInt(FramesKey, 24));
            int totalSteps = Mathf.Max(frames, Mathf.FloorToInt(scheduler.Current.duration_s / BackendClock.SecondsPerStep));

            captureSteps = new int[frames];
            for (int i = 0; i < frames; i++)
                captureSteps[i] = Mathf.Clamp(Mathf.RoundToInt((i + 0.5f) * totalSteps / frames), 1, totalSteps);

            outDir = Path.Combine(BaselineRoot, scheduler.Current.name);
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, true);

            Directory.CreateDirectory(Path.Combine(outDir, "frames"));
            Directory.CreateDirectory(Path.Combine(outDir, "gt"));

            index = new StringBuilder("frame_id,scenario,seed,crowd_t_s,Z1,Z2,Z3,Z4,Z5,Z6,total,outside,students\n");

            Debug.Log($"[SRACE-v3] Baseline: {scheduler.Current.name} seed {scheduler.Seed}, " +
                      $"{frames} frames over {totalSteps} steps: {string.Join(" ", captureSteps)}");
        }

        // ------------------------------------------------------------
        // Ground-truth records

        [Serializable]
        private class StudentRecord
        {
            public string id;
            public string zone;              // Z1..Z6 or OUTSIDE (counting rule)
            public bool seated;
            public string state;
            public int visible_px;
            public int full_px;
            public float visible_fraction;
            public float[] bbox_visible;     // x1, y1, x2, y2 (pixels, origin top-left); empty if not visible
            public float[] bbox_full;
            public float[] foot_px;
        }

        [Serializable]
        private class FrameRecord
        {
            public string frame_id;
            public string scenario;
            public int seed;
            public float crowd_t_s;
            public int image_width;
            public int image_height;
            public string[] zone_labels = { "Z1", "Z2", "Z3", "Z4", "Z5", "Z6" };
            public int[] counts;
            public int outside;
            public StudentRecord[] students;
            public string note = "Ground truth for offline evaluation only.";
        }

        internal struct MaskStats
        {
            public int pixels, minX, minY, maxX, maxY;
        }

        private static void Capture(CrowdScheduler scheduler, VirtualCCTV cctv)
        {
            string frameId = $"{scheduler.Current.name}_{captured:D3}";
            int w = cctv.width, h = cctv.height;

            // 1. The RGB frame, exactly as the live loop would send it.
            File.WriteAllBytes(Path.Combine(outDir, "frames", frameId + ".jpg"), cctv.CaptureJpeg());

            // 2. ID mask: every student gets its own colour; everything else is
            //    black and occludes.
            var agents = scheduler.ActiveAgents.ToList();
            var renderers = new List<Renderer[]>();
            var originals = new Dictionary<Renderer, MaterialPropertyBlock>();

            for (int i = 0; i < agents.Count; i++)
            {
                var rs = agents[i].GetComponentsInChildren<Renderer>(false);
                renderers.Add(rs);

                foreach (var r in rs)
                {
                    if (r.HasPropertyBlock())
                    {
                        var original = new MaterialPropertyBlock();
                        r.GetPropertyBlock(original);
                        originals[r] = original;
                    }

                    var block = new MaterialPropertyBlock();
                    r.GetPropertyBlock(block);
                    block.SetColor("_SraceId", new Color((i + 1) / 255f, 0f, 1f, 1f));
                    r.SetPropertyBlock(block);
                }
            }

            var visible = Stats(RenderMask(cctv, cctv.Camera.cullingMask), agents.Count, w, h);

            // 3. Solo renders: each student alone, for its unoccluded area.
            var full = new MaskStats[agents.Count + 1];

            for (int i = 0; i < agents.Count; i++)
            {
                var layers = renderers[i].Select(r => r.gameObject.layer).ToArray();

                foreach (var r in renderers[i])
                    r.gameObject.layer = SoloLayer;

                full[i + 1] = Stats(RenderMask(cctv, 1 << SoloLayer), agents.Count, w, h)[i + 1];

                for (int k = 0; k < renderers[i].Length; k++)
                    renderers[i][k].gameObject.layer = layers[k];
            }

            foreach (var rs in renderers)
                foreach (var r in rs)
                    r.SetPropertyBlock(originals.TryGetValue(r, out var original) ? original : null);

            // 4. Records.
            float roomW = scheduler.Seats.width, roomD = scheduler.Seats.depth;
            var counts = GroundTruthCounter.Count(scheduler);
            var students = new List<StudentRecord>();

            for (int i = 0; i < agents.Count; i++)
            {
                var a = agents[i];
                int label = GroundTruthCounter.LabelIndexOf(a, roomW, roomD, out bool seated);
                var v = visible[i + 1];
                var f = full[i + 1];

                var p = a.transform.position;
                Vector2 foot = cctv.ProjectToImage(new Vector3(p.x, 0f, p.z), out _);

                students.Add(new StudentRecord
                {
                    id = a.Id,
                    zone = label >= 0 ? "Z" + (label + 1) : "OUTSIDE",
                    seated = seated,
                    state = a.Current.ToString(),
                    visible_px = v.pixels,
                    full_px = f.pixels,
                    visible_fraction = f.pixels > 0 ? Mathf.Min(1f, (float)v.pixels / f.pixels) : 0f,
                    bbox_visible = Box(v, h),
                    bbox_full = Box(f, h),
                    foot_px = new[] { foot.x, foot.y }
                });
            }

            var record = new FrameRecord
            {
                frame_id = frameId,
                scenario = scheduler.Current.name,
                seed = scheduler.Seed,
                crowd_t_s = scheduler.CrowdTime,
                image_width = w,
                image_height = h,
                counts = counts.byLabel,
                outside = counts.outside,
                students = students.ToArray()
            };

            File.WriteAllText(Path.Combine(outDir, "gt", frameId + ".json"),
                JsonUtility.ToJson(record, true), new UTF8Encoding(false));

            var inv = CultureInfo.InvariantCulture;
            index.Append(string.Join(",",
                frameId, record.scenario, record.seed.ToString(inv), record.crowd_t_s.ToString("F1", inv),
                string.Join(",", counts.byLabel), counts.Total, counts.outside, agents.Count) + "\n");

            Debug.Log($"[SRACE-v3] Baseline: {frameId} t {record.crowd_t_s:F0} s, " +
                      $"{counts.Total} in room, {agents.Count} students, " +
                      $"{students.Count(s => s.visible_px > 0)} visible");
        }

        internal static float[] Box(MaskStats s, int height)
        {
            if (s.pixels == 0)
                return new float[0];

            // Texture rows count from the bottom; image rows from the top.
            return new float[] { s.minX, height - 1 - s.maxY, s.maxX + 1, height - s.minY };
        }

        internal static Color32[] RenderMask(VirtualCCTV cctv, int cullingMask)
        {
            var cam = cctv.Camera;
            int w = cctv.width, h = cctv.height;

            if (maskTarget == null || maskTarget.width != w || maskTarget.height != h)
            {
                maskTarget = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    antiAliasing = 1,
                    filterMode = FilterMode.Point
                };
                maskRead = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            }

            var previousTarget = cam.targetTexture;
            var previousMask = cam.cullingMask;
            var previousColor = cam.backgroundColor;

            cam.targetTexture = maskTarget;
            cam.cullingMask = cullingMask;
            cam.backgroundColor = Color.clear;

            cam.RenderWithShader(maskShader, "RenderType");

            cam.targetTexture = previousTarget;
            cam.cullingMask = previousMask;
            cam.backgroundColor = previousColor;

            var active = RenderTexture.active;
            RenderTexture.active = maskTarget;
            maskRead.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            maskRead.Apply(false);
            RenderTexture.active = active;

            return maskRead.GetPixels32();
        }

        internal static MaskStats[] Stats(Color32[] pixels, int agents, int w, int h)
        {
            var stats = new MaskStats[agents + 1];

            for (int i = 0; i <= agents; i++)
                stats[i] = new MaskStats { minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1 };

            for (int y = 0; y < h; y++)
            {
                int row = y * w;

                for (int x = 0; x < w; x++)
                {
                    var c = pixels[row + x];

                    if (c.b < 128 || c.r == 0 || c.r > agents)
                        continue;

                    ref var s = ref stats[c.r];
                    s.pixels++;
                    if (x < s.minX) s.minX = x;
                    if (x > s.maxX) s.maxX = x;
                    if (y < s.minY) s.minY = y;
                    if (y > s.maxY) s.maxY = y;
                }
            }

            return stats;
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
