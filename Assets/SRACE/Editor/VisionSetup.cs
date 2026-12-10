// VisionSetup.cs: places the VirtualCCTV and writes its calibration.
//
// Menu:
//   SRACE > Vision > Create or Reset VirtualCCTV   (default corner pose, saves room1)
//   SRACE > Vision > Calibrate VirtualCCTV         (writes config/camera_calib_unity.json)
//
// Rerun Calibrate whenever the camera moves, its FOV or resolution changes;
// the Play-mode self-check (and SelfCheckBatch) fail while the file is stale.
//
// Batch (Editor closed):
//   Unity.exe -batchmode -nographics -projectPath <repo>
//     -executeMethod SRACE.EditorTools.VisionSetup.CreateAndCalibrateBatch
//     [-resetCctv] -logFile <log>
//
// The calibration file is geometry only: image size, room size, and where
// floor points (corners and zone-grid intersections) land in the image.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using SRACE.Core;
using SRACE.Environment;

namespace SRACE.EditorTools
{
    public static class VisionSetup
    {
        public const string ObjectName = "VirtualCCTV";

        [MenuItem("SRACE/Vision/Create or Reset VirtualCCTV")]
        public static void CreateOrResetMenu()
        {
            var cctv = CreateOrReset(true);

            if (cctv != null)
            {
                Selection.activeGameObject = cctv.gameObject;
                EditorSceneManager.SaveScene(cctv.gameObject.scene);
                Debug.Log("[SRACE-v3] VirtualCCTV placed and room1 saved. Now run SRACE > Vision > Calibrate VirtualCCTV.");
            }
        }

        [MenuItem("SRACE/Vision/Calibrate VirtualCCTV")]
        public static void CalibrateMenu()
        {
            Calibrate();
        }

        public static void CreateAndCalibrateBatch()
        {
            int code = 0;

            try
            {
                bool reset = Array.IndexOf(System.Environment.GetCommandLineArgs(), "-resetCctv") >= 0;

                var scene = EditorSceneManager.OpenScene(CrowdWorldBuilder.ScenePath, OpenSceneMode.Single);
                var cctv = CreateOrReset(reset);

                if (cctv == null || !Calibrate())
                    code = 1;

                cctv.Camera.targetTexture = null;   // never serialize the runtime RenderTexture
                EditorSceneManager.SaveScene(scene);
            }
            catch (Exception ex)
            {
                Debug.LogError("[SRACE-v3] Vision setup failed: " + ex);
                code = 1;
            }

            EditorApplication.Exit(code);
        }

        private static RoomConfig LoadConfig()
        {
            var asset = Resources.Load<TextAsset>("classroom_real");

            if (asset == null)
            {
                Debug.LogError("[SRACE-v3] Resources/classroom_real not found.");
                return null;
            }

            return RoomConfigLoader.LoadFromTextAsset(asset);
        }

        /// <summary>Finds the scene's VirtualCCTV or creates one; resetPose (or a new camera) applies the default pose.</summary>
        public static VirtualCCTV CreateOrReset(bool resetPose)
        {
            var cfg = LoadConfig();

            if (cfg == null)
                return null;

            var all = UnityEngine.Object.FindObjectsByType<VirtualCCTV>(FindObjectsSortMode.None);

            for (int i = 1; i < all.Length; i++)
            {
                Debug.LogWarning("[SRACE-v3] Removing extra VirtualCCTV " + all[i].name);
                UnityEngine.Object.DestroyImmediate(all[i].gameObject);
            }

            VirtualCCTV cctv = all.Length > 0 ? all[0] : null;

            if (cctv == null)
            {
                var go = new GameObject(ObjectName, typeof(Camera), typeof(VirtualCCTV));
                Undo.RegisterCreatedObjectUndo(go, "Create VirtualCCTV");
                cctv = go.GetComponent<VirtualCCTV>();
                resetPose = true;
            }

            var cam = cctv.GetComponent<Camera>();
            Undo.RecordObjects(new UnityEngine.Object[] { cctv.transform, cam, cctv, cctv.gameObject }, "Reset VirtualCCTV");

            cctv.gameObject.name = ObjectName;
            cctv.gameObject.tag = "Untagged";
            cctv.transform.SetParent(null, false);

            cam.enabled = false;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 60f;
            cam.cullingMask = VirtualCCTV.CullingMask;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = VirtualCCTV.BackgroundColor;
            cam.rect = new Rect(0f, 0f, 1f, 1f);
            cam.targetTexture = null;

            if (resetPose)
            {
                VirtualCCTV.ComputeDefaultPose(
                    cfg.width, cfg.depth, cfg.ceilingHeight,
                    cctv.mount, cctv.wallOffset, (float)cctv.width / cctv.height,
                    out Vector3 position, out Quaternion rotation, out float fov);

                cctv.transform.SetPositionAndRotation(position, rotation);
                cam.fieldOfView = fov;

                Debug.Log($"[SRACE-v3] VirtualCCTV default pose: position {position:F2}, " +
                          $"rotation {rotation.eulerAngles:F1}, vertical FOV {fov:F1} deg, " +
                          $"{cctv.width}x{cctv.height}, mount {cctv.mount}");
            }

            EditorUtility.SetDirty(cctv);
            EditorUtility.SetDirty(cam);
            EditorSceneManager.MarkSceneDirty(cctv.gameObject.scene);

            return cctv;
        }

        /// <summary>Projects floor geometry through the scene's VirtualCCTV and writes the calibration file.</summary>
        public static bool Calibrate()
        {
            var cfg = LoadConfig();

            if (cfg == null)
                return false;

            var all = UnityEngine.Object.FindObjectsByType<VirtualCCTV>(FindObjectsSortMode.None);

            if (all.Length != 1)
            {
                Debug.LogError($"[SRACE-v3] Calibrate: found {all.Length} VirtualCCTV(s), expected 1 " +
                               "(SRACE > Vision > Create or Reset VirtualCCTV).");
                return false;
            }

            var cctv = all[0];
            cctv.Setup();

            float w = cfg.width, d = cfg.depth;

            var corners = VirtualCCTV.FloorCorners(w, d);
            var cornerPx = new List<Vector2>();

            foreach (var c in corners)
            {
                Vector2 px = cctv.ProjectToImage(c, out bool inFront);

                if (!inFront)
                {
                    Debug.LogError($"[SRACE-v3] Calibrate: floor corner {c} is behind the camera; " +
                                   "aim the VirtualCCTV further into the room.");
                    return false;
                }

                cornerPx.Add(px);
            }

            // Zone-grid intersections: column lines x = 0, W/2, W and row lines y = 0, D/3, 2D/3, D.
            var roomPts = new List<Vector2>();
            var pixelPts = new List<Vector2>();

            for (int c = 0; c <= cfg.nZoneCols; c++)
            {
                for (int r = 0; r <= cfg.nZoneRows; r++)
                {
                    float x = c * w / cfg.nZoneCols;
                    float y = r * d / cfg.nZoneRows;

                    Vector2 px = cctv.ProjectToImage(new Vector3(x, 0f, y), out bool inFront);

                    if (!inFront)
                        continue;

                    roomPts.Add(new Vector2(x, y));
                    pixelPts.Add(px);
                }
            }

            var inv = CultureInfo.InvariantCulture;
            string F(float v) => v.ToString("0.####", inv);
            string Pair(Vector2 v) => "[" + F(v.x) + ", " + F(v.y) + "]";

            string List(List<Vector2> pts)
            {
                var parts = new List<string>();
                foreach (var p in pts)
                    parts.Add(Pair(p));
                return "[" + string.Join(", ", parts) + "]";
            }

            var flat = new List<string>();
            foreach (var p in cornerPx)
            {
                flat.Add(F(p.x));
                flat.Add(F(p.y));
            }

            var cam = cctv.Camera;
            var pos = cctv.transform.position;
            var euler = cctv.transform.rotation.eulerAngles;

            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"generator\": \"Unity SRACE > Vision > Calibrate VirtualCCTV\",\n");
            sb.Append("  \"generated_utc\": \"" + DateTime.UtcNow.ToString("o", inv) + "\",\n");
            sb.Append("  \"note\": \"Geometry only. Pixel origin top-left, y down. Room (x, y) = Unity (x, z). " +
                      "calibration_points are the floor corners (0,0), (W,0), (W,D), (0,D).\",\n");
            sb.Append("  \"image_width\": " + cctv.width + ",\n");
            sb.Append("  \"image_height\": " + cctv.height + ",\n");
            sb.Append("  \"room_width\": " + F(w) + ",\n");
            sb.Append("  \"room_depth\": " + F(d) + ",\n");
            sb.Append("  \"n_zone_cols\": " + cfg.nZoneCols + ",\n");
            sb.Append("  \"n_zone_rows\": " + cfg.nZoneRows + ",\n");
            sb.Append("  \"calibration_points\": " + List(cornerPx) + ",\n");
            sb.Append("  \"corners_px_flat\": [" + string.Join(", ", flat) + "],\n");
            sb.Append("  \"floor_points_room\": " + List(roomPts) + ",\n");
            sb.Append("  \"floor_points_px\": " + List(pixelPts) + ",\n");
            sb.Append("  \"camera\": {\n");
            sb.Append("    \"position\": [" + F(pos.x) + ", " + F(pos.y) + ", " + F(pos.z) + "],\n");
            sb.Append("    \"rotation_euler\": [" + F(euler.x) + ", " + F(euler.y) + ", " + F(euler.z) + "],\n");
            sb.Append("    \"vertical_fov_deg\": " + F(cam.fieldOfView) + "\n");
            sb.Append("  }\n");
            sb.Append("}\n");

            string path = VirtualCCTV.CalibrationPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

            bool ok = cctv.CheckCalibration(w, d);

            if (!Application.isPlaying)
                cam.targetTexture = null;   // keep the scene free of runtime RenderTextures

            int inImage = 0;
            foreach (var p in pixelPts)
                if (p.x >= 0 && p.x <= cctv.width && p.y >= 0 && p.y <= cctv.height)
                    inImage++;

            Debug.Log($"[SRACE-v3] VirtualCCTV calibration -> {path} ({cctv.width}x{cctv.height}, " +
                      $"{pixelPts.Count} floor points, {inImage} inside the image); self-check: {cctv.CalibrationMessage}");

            return ok;
        }
    }
}
