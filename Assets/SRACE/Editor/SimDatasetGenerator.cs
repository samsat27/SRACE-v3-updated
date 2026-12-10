// SimDatasetGenerator.cs: synthetic YOLO training data (phase 5), one chunk
// per Unity launch. Driven by scripts/generate_sim_dataset.py (resumable).
//
// CLAUDE.md training rules:
//  - Strict separation: train/val use character set A, test uses the held-out
//    set B; each chunk runs its own procedurally generated "sim_<split>_NNNN"
//    scenario with split-specific seeds (train 100000+, val 200000+, test
//    300000+). The demo/evaluation scenarios are never loaded: the scheduler's
//    scenario list is replaced before the crowd starts. Test also uses
//    held-out lighting (sun azimuth 180-360 deg vs 0-180 for train/val).
//  - Domain randomisation per frame: clothing tint, sun intensity/colour/
//    direction, ceiling lights on/off, wall/floor/furniture tints, small
//    camera jitter (the scene's demo camera pose is restored afterwards),
//    occupancy from empty to full, seated and walking students.
//  - Labels: AMODAL person boxes from each student's solo (unoccluded)
//    render, so the box bottom is the real foot point even behind desks.
//    The ID-mask visible fraction is only used to SKIP students < 15 % visible.
//
// Output (datasets/srace_sim/):
//   images/<split>/<name>.jpg, labels/<split>/<name>.txt (YOLO: 0 cx cy w h),
//   meta/<split>/<name>.json, chunks/<split>_<chunk>.done
//
// Usage (Editor closed, WITH graphics):
//   Unity.exe -batchmode -projectPath <repo>
//     -executeMethod SRACE.EditorTools.SimDatasetGenerator.Run
//     -simSplit train -simChunk 0 -simFrames 50 [-simOut <dir>] -logFile <log>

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
    public static class SimDatasetGenerator
    {
        private const string ActiveKey = "SRACE_Sim_Active";
        private const string SplitKey = "SRACE_Sim_Split";
        private const string ChunkKey = "SRACE_Sim_Chunk";
        private const string FramesKey = "SRACE_Sim_Frames";
        private const string OutKey = "SRACE_Sim_Out";

        private const float FrameSeconds = 1f / 30f;
        private const int FramesPerStep = 30;
        private const int SoloLayer = 31;
        private const float MinVisible = 0.15f;
        private const int MinFullPx = 30;

        private static readonly string[] ForbiddenScenarios = { "regular_lecture", "sparse_lab", "break_and_return" };

        private static int frame, step, waitFrames, captured;
        private static bool started;
        private static int[] captureSteps;
        private static int[] captureOffsets;
        private static System.Random rng;
        private static string split, outRoot, scenarioName;
        private static int chunk, seed;

        static SimDatasetGenerator()
        {
            if (SessionState.GetBool(ActiveKey, false))
                EditorApplication.update += Tick;
        }

        public static void Run()
        {
            var args = System.Environment.GetCommandLineArgs();

            string s = Arg(args, "-simSplit", "train").ToLowerInvariant();
            if (s != "train" && s != "val" && s != "test")
            {
                Debug.LogError("[SRACE-v3] Sim: -simSplit must be train, val or test.");
                EditorApplication.Exit(1);
                return;
            }

            SessionState.SetString(SplitKey, s);
            SessionState.SetInt(ChunkKey, int.Parse(Arg(args, "-simChunk", "0")));
            SessionState.SetInt(FramesKey, int.Parse(Arg(args, "-simFrames", "50")));
            SessionState.SetString(OutKey, Path.GetFullPath(Arg(args, "-simOut",
                Path.Combine(Application.dataPath, "..", "datasets", "srace_sim"))));
            SessionState.SetBool(ActiveKey, true);

            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                Debug.LogError("[SRACE-v3] Sim: needs graphics (run without -nographics).");
                Finish(1);
                return;
            }

            EditorSceneManager.OpenScene(CrowdWorldBuilder.ScenePath, OpenSceneMode.Single);

            foreach (var client in UnityEngine.Object.FindObjectsByType<SRACEApiClient>(FindObjectsSortMode.None))
                client.enabled = false;

            var logger = UnityEngine.Object.FindFirstObjectByType<GroundTruthLogger>();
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

        // ------------------------------------------------------------
        // Scenario

        private static int SplitBase(string s) => s == "train" ? 100000 : s == "val" ? 200000 : 300000;

        [Serializable] private class Pref { public float[] row_weights_front_to_back; public float[] zone_weights_z1_to_z6; }
        [Serializable] private class Ev { public string type; public float t; public int count; public int count_jitter; public float fraction; public float spread_s; public float return_after_s; public float return_spread_s; public string label; }
        [Serializable] private class Sc { public string name; public string description; public int seed; public string character_set; public float duration_s; public Pref seat_preference; public List<Ev> events = new List<Ev>(); }

        private static string MakeScenario(System.Random r, out float duration)
        {
            duration = 900f;
            int target = r.Next(0, 49);                  // empty .. full (48 seats)

            var sc = new Sc
            {
                name = scenarioName,
                description = "Procedural synthetic training scenario (phase 5).",
                seed = seed,
                character_set = split == "test" ? "B" : "A",
                duration_s = duration,
                seat_preference = new Pref
                {
                    row_weights_front_to_back = Enumerable.Range(0, 6).Select(_ => 0.2f + (float)r.NextDouble() * 2f).ToArray(),
                    zone_weights_z1_to_z6 = Enumerable.Range(0, 6).Select(_ => 0.2f + (float)r.NextDouble() * 2f).ToArray()
                }
            };

            if (target > 0)
                sc.events.Add(new Ev { type = "arrive", t = 5f, count = target, count_jitter = 0, spread_s = 150f + (float)r.NextDouble() * 350f, label = "arrive" });

            if (r.NextDouble() < 0.6)
                sc.events.Add(new Ev { type = "break", t = 450f + (float)r.NextDouble() * 150f, fraction = 0.15f + (float)r.NextDouble() * 0.4f, spread_s = 60f, return_after_s = 90f, return_spread_s = 60f, label = "break" });

            if (r.NextDouble() < 0.5)
                sc.events.Add(new Ev { type = "leave", t = 650f + (float)r.NextDouble() * 100f, count = r.Next(1, 8), spread_s = 120f, label = "leave" });

            if (r.NextDouble() < 0.5)
                sc.events.Add(new Ev { type = "arrive", t = 600f, count = r.Next(1, 8), spread_s = 200f, label = "late" });

            return JsonUtility.ToJson(sc, true);
        }

        // ------------------------------------------------------------
        // Main loop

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
                    Debug.LogError("[SRACE-v3] Sim: scene not ready.");
                    Finish(1);
                }
                return;
            }

            if (!started)
            {
                started = true;

                split = SessionState.GetString(SplitKey, "train");
                chunk = SessionState.GetInt(ChunkKey, 0);
                outRoot = SessionState.GetString(OutKey, "");
                seed = SplitBase(split) + chunk;
                scenarioName = $"sim_{split}_{chunk:D4}";
                rng = new System.Random(seed);

                if (ForbiddenScenarios.Any(n => scenarioName.Contains(n)))
                {
                    Finish(1);
                    return;
                }

                // Replace the scenario list: the demo scenarios are never loaded.
                string json = MakeScenario(rng, out float duration);
                scheduler.scenarios = new[] { new TextAsset(json) { name = scenarioName } };
                scheduler.scenarioIndex = 0;
                scheduler.seedOverride = seed;

                var logger = scheduler.GetComponent<GroundTruthLogger>();
                if (logger != null)
                    logger.logGroundTruth = false;

                BaselineCapture.maskShader = AssetDatabase.LoadAssetAtPath<Shader>(BaselineCapture.MaskShaderPath);

                int frames = Mathf.Max(1, SessionState.GetInt(FramesKey, 50));
                int totalSteps = Mathf.FloorToInt(duration / BackendClock.SecondsPerStep);
                captureSteps = new int[frames];
                captureOffsets = new int[frames];
                for (int i = 0; i < frames; i++)
                {
                    captureSteps[i] = Mathf.Clamp(Mathf.RoundToInt((i + (float)rng.NextDouble()) * totalSteps / frames), 2, totalSteps);
                    captureOffsets[i] = 1 + rng.Next(FramesPerStep - 2);
                }
                Array.Sort(captureSteps);
                for (int i = 1; i < frames; i++)
                    if (captureSteps[i] <= captureSteps[i - 1])
                        captureSteps[i] = captureSteps[i - 1] + 1;

                PrepareOutput();

                Time.captureDeltaTime = FrameSeconds;
                BackendClock.ReportTime(0, 0);

                Debug.Log($"[SRACE-v3] Sim: {scenarioName} seed {seed}, set {(split == "test" ? "B" : "A")}, {frames} frames");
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

            if (scheduler.Current.name != scenarioName)
            {
                Debug.LogError("[SRACE-v3] Sim: scheduler is not running the synthetic scenario (" + scheduler.Current.name + ").");
                Finish(1);
                return;
            }

            if (captured < captureSteps.Length && step == captureSteps[captured] &&
                frame % FramesPerStep == captureOffsets[captured])
            {
                try
                {
                    CaptureFrame(scheduler, manager, cctv);
                }
                catch (Exception ex)
                {
                    Debug.LogError("[SRACE-v3] Sim capture failed: " + ex);
                    Finish(1);
                    return;
                }

                captured++;

                if (captured == captureSteps.Length)
                {
                    File.WriteAllText(Path.Combine(outRoot, "chunks", $"{split}_{chunk:D4}.done"),
                        $"{captured} frames, scenario {scenarioName}, seed {seed}\n");
                    Debug.Log($"[SRACE-v3] Sim: chunk {split} {chunk} done ({captured} frames).");
                    Finish(0);
                }
            }
        }

        private static void PrepareOutput()
        {
            foreach (var sub in new[] { "images", "labels", "meta" })
                Directory.CreateDirectory(Path.Combine(outRoot, sub, split));
            Directory.CreateDirectory(Path.Combine(outRoot, "chunks"));

            // Restarting a chunk: remove anything it wrote before.
            string prefix = $"{split}_{chunk:D4}_";
            foreach (var sub in new[] { "images", "labels", "meta" })
                foreach (var f in Directory.GetFiles(Path.Combine(outRoot, sub, split), prefix + "*"))
                    File.Delete(f);
        }

        // ------------------------------------------------------------
        // Randomisation

        private static float U(float a, float b) => a + (float)rng.NextDouble() * (b - a);

        private static Color Tint(float strength)
        {
            var c = Color.HSVToRGB((float)rng.NextDouble(), U(0.1f, 0.8f), U(0.4f, 1f));
            return Color.Lerp(Color.white, c, strength);
        }

        [Serializable]
        private class Randomisation
        {
            public float sun_intensity;
            public float[] sun_color;
            public float sun_elevation_deg;
            public float sun_azimuth_deg;
            public int ceiling_lights_on;
            public float ambient;
            public float[] camera_offset_m;
            public float[] camera_rot_jitter_deg;
            public float camera_fov_deg;
        }

        private struct Restore
        {
            public Vector3 camPos;
            public Quaternion camRot;
            public float camFov;
            public UnityEngine.Light sun;
            public float sunIntensity;
            public Color sunColor;
            public Quaternion sunRot;
            public Color ambient;
        }

        private static Randomisation Randomise(SRACEManager manager, VirtualCCTV cctv,
            List<StudentAgent> agents, out Restore restore)
        {
            var r = new Randomisation();
            var cam = cctv.Camera;
            var sun = UnityEngine.Object.FindObjectsByType<UnityEngine.Light>(FindObjectsSortMode.None)
                .FirstOrDefault(l => l.type == LightType.Directional);

            restore = new Restore
            {
                camPos = cctv.transform.position,
                camRot = cctv.transform.rotation,
                camFov = cam.fieldOfView,
                sun = sun,
                sunIntensity = sun != null ? sun.intensity : 0f,
                sunColor = sun != null ? sun.color : Color.white,
                sunRot = sun != null ? sun.transform.rotation : Quaternion.identity,
                ambient = RenderSettings.ambientLight
            };

            // Lighting (test uses held-out sun azimuths).
            bool test = split == "test";
            if (sun != null)
            {
                sun.intensity = r.sun_intensity = U(0.3f, 1.5f);
                var sc = Color.Lerp(Color.white, Color.HSVToRGB(U(0.05f, 0.65f), U(0.1f, 0.5f), 1f), U(0f, 0.7f));
                sun.color = sc;
                r.sun_color = new[] { sc.r, sc.g, sc.b };
                r.sun_elevation_deg = U(20f, 80f);
                r.sun_azimuth_deg = test ? U(180f, 360f) : U(0f, 180f);
                sun.transform.rotation = Quaternion.Euler(r.sun_elevation_deg, r.sun_azimuth_deg, 0f);
            }

            foreach (var light in manager.LightObjects)
            {
                bool on = rng.NextDouble() < 0.7;
                light.SetActive(on);
                if (on) r.ceiling_lights_on++;
            }

            r.ambient = U(0.5f, 1.3f);
            RenderSettings.ambientLight = restore.ambient * r.ambient;

            // Environment tints (walls, floor, ceiling, desks, chairs, ...).
            var block = new MaterialPropertyBlock();
            var agentRenderers = new HashSet<Renderer>(agents.SelectMany(a => a.GetComponentsInChildren<Renderer>(false)));
            int viewerOnly = ViewLayers.ViewerOnly;

            foreach (var rend in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (agentRenderers.Contains(rend) || rend.gameObject.layer == viewerOnly)
                    continue;
                if (!rend.sharedMaterial || !rend.sharedMaterial.HasProperty("_Color"))
                    continue;
                block.Clear();
                block.SetColor("_Color", rend.sharedMaterial.color * Tint(U(0f, 0.5f)));
                rend.SetPropertyBlock(block);
            }

            // Clothing tint per student.
            foreach (var a in agents)
            {
                var tint = Tint(U(0f, 0.6f));
                foreach (var rend in a.GetComponentsInChildren<Renderer>(false))
                {
                    if (!rend.sharedMaterial || !rend.sharedMaterial.HasProperty("_Color"))
                        continue;
                    block.Clear();
                    block.SetColor("_Color", rend.sharedMaterial.color * tint);
                    rend.SetPropertyBlock(block);
                }
            }

            // Small camera jitter around the fixed demo pose.
            var offset = new Vector3(U(-0.08f, 0.08f), U(-0.06f, 0.04f), U(-0.06f, 0.08f));
            var rot = new Vector3(U(-1.5f, 1.5f), U(-2f, 2f), U(-1f, 1f));
            cctv.transform.position = restore.camPos + offset;
            cctv.transform.rotation = restore.camRot * Quaternion.Euler(rot);
            cam.fieldOfView = restore.camFov + U(-2f, 2f);
            r.camera_offset_m = new[] { offset.x, offset.y, offset.z };
            r.camera_rot_jitter_deg = new[] { rot.x, rot.y, rot.z };
            r.camera_fov_deg = cam.fieldOfView;

            return r;
        }

        private static void Undo(VirtualCCTV cctv, Restore restore)
        {
            cctv.transform.SetPositionAndRotation(restore.camPos, restore.camRot);
            cctv.Camera.fieldOfView = restore.camFov;
            if (restore.sun != null)
            {
                restore.sun.intensity = restore.sunIntensity;
                restore.sun.color = restore.sunColor;
                restore.sun.transform.rotation = restore.sunRot;
            }
            RenderSettings.ambientLight = restore.ambient;
            foreach (var rend in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                rend.SetPropertyBlock(null);
        }

        // ------------------------------------------------------------
        // Capture

        [Serializable]
        private class Person
        {
            public string id;
            public bool seated;
            public string state;
            public bool labelled;
            public float visible_fraction;
            public int visible_px;
            public int full_px;
            public float[] bbox_amodal;   // x1, y1, x2, y2 (pixels, origin top-left)
            public float[] bbox_visible;
        }

        [Serializable]
        private class Meta
        {
            public string name;
            public string split;
            public string scenario;
            public int seed;
            public string character_set;
            public float crowd_t_s;
            public int image_width;
            public int image_height;
            public int students;
            public int labelled;
            public string label_rule = "amodal box from solo render; skipped if visible fraction < 0.15";
            public Randomisation randomisation;
            public Person[] people;
        }

        private static void CaptureFrame(CrowdScheduler scheduler, SRACEManager manager, VirtualCCTV cctv)
        {
            string name = $"{split}_{chunk:D4}_{captured:D3}";
            int w = cctv.width, h = cctv.height;
            var agents = scheduler.ActiveAgents.ToList();

            var rnd = Randomise(manager, cctv, agents, out var restore);

            try
            {
                File.WriteAllBytes(Path.Combine(outRoot, "images", split, name + ".jpg"), cctv.CaptureJpeg());

                var renderers = agents.Select(a => a.GetComponentsInChildren<Renderer>(false)).ToList();
                for (int i = 0; i < agents.Count; i++)
                    foreach (var rend in renderers[i])
                    {
                        var block = new MaterialPropertyBlock();
                        rend.GetPropertyBlock(block);
                        block.SetColor("_SraceId", new Color((i + 1) / 255f, 0f, 1f, 1f));
                        rend.SetPropertyBlock(block);
                    }

                var visible = BaselineCapture.Stats(BaselineCapture.RenderMask(cctv, cctv.Camera.cullingMask), agents.Count, w, h);

                var people = new List<Person>();
                var labels = new StringBuilder();
                var inv = CultureInfo.InvariantCulture;

                for (int i = 0; i < agents.Count; i++)
                {
                    var layers = renderers[i].Select(x => x.gameObject.layer).ToArray();
                    foreach (var rend in renderers[i])
                        rend.gameObject.layer = SoloLayer;

                    var full = BaselineCapture.Stats(BaselineCapture.RenderMask(cctv, 1 << SoloLayer), agents.Count, w, h)[i + 1];

                    for (int k = 0; k < renderers[i].Length; k++)
                        renderers[i][k].gameObject.layer = layers[k];

                    var v = visible[i + 1];
                    float frac = full.pixels > 0 ? Mathf.Min(1f, (float)v.pixels / full.pixels) : 0f;
                    bool label = full.pixels >= MinFullPx && frac >= MinVisible;

                    var amodal = BaselineCapture.Box(full, h);
                    people.Add(new Person
                    {
                        id = agents[i].Id,
                        seated = agents[i].IsSeatedOrSettling,
                        state = agents[i].Current.ToString(),
                        labelled = label,
                        visible_fraction = frac,
                        visible_px = v.pixels,
                        full_px = full.pixels,
                        bbox_amodal = amodal,
                        bbox_visible = BaselineCapture.Box(v, h)
                    });

                    if (label)
                    {
                        float cx = (amodal[0] + amodal[2]) / 2f / w, cy = (amodal[1] + amodal[3]) / 2f / h;
                        float bw = (amodal[2] - amodal[0]) / w, bh = (amodal[3] - amodal[1]) / h;
                        labels.Append("0 " + cx.ToString("F6", inv) + " " + cy.ToString("F6", inv) + " " +
                                      bw.ToString("F6", inv) + " " + bh.ToString("F6", inv) + "\n");
                    }
                }

                File.WriteAllText(Path.Combine(outRoot, "labels", split, name + ".txt"), labels.ToString());

                var meta = new Meta
                {
                    name = name,
                    split = split,
                    scenario = scenarioName,
                    seed = seed,
                    character_set = split == "test" ? "B" : "A",
                    crowd_t_s = scheduler.CrowdTime,
                    image_width = w,
                    image_height = h,
                    students = agents.Count,
                    labelled = people.Count(p => p.labelled),
                    randomisation = rnd,
                    people = people.ToArray()
                };
                File.WriteAllText(Path.Combine(outRoot, "meta", split, name + ".json"), JsonUtility.ToJson(meta, true));

                if (captured % 10 == 0)
                    Debug.Log($"[SRACE-v3] Sim: {name} t {scheduler.CrowdTime:F0} s, {agents.Count} students, {meta.labelled} labelled");
            }
            finally
            {
                Undo(cctv, restore);
            }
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
