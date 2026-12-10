// VirtualCCTV.cs: the fixed ceiling-corner camera that films the classroom
// for the vision service.
//
// - Lives in room1 as its own GameObject (SRACE > Vision > Create or Reset
//   VirtualCCTV places it; you may move it, then rerun SRACE > Vision >
//   Calibrate VirtualCCTV).
// - Renders only on demand (CaptureJpeg) into its own RenderTexture, always
//   the full frame: it is never Camera.main, so HudLayout.ApplyViewport never
//   touches it, and OnGUI / gizmos only ever draw to the screen.
// - Never sees the ViewerOnly layer (zone grid, labels, heatmap).
// - Knows nothing about people: it renders pixels and projects geometry.

using System;
using System.IO;
using UnityEngine;

namespace SRACE.Environment
{
    [RequireComponent(typeof(Camera))]
    [DisallowMultipleComponent]
    public class VirtualCCTV : MonoBehaviour
    {
        public enum Mount
        {
            /// <summary>Front wall (z = 0), at the side opposite the doors (x = width).</summary>
            FrontCornerOppositeDoors,

            /// <summary>Front wall (z = 0), at the door side (x = 0).</summary>
            FrontCornerDoorSide
        }

        [Header("Output")]
        public int width = 1280;
        public int height = 720;

        [Range(10, 100)]
        public int jpegQuality = 90;

        [Header("Placement (used by SRACE > Vision > Create or Reset VirtualCCTV)")]
        public Mount mount = Mount.FrontCornerOppositeDoors;

        [Tooltip("Distance from the two walls and below the ceiling, in metres.")]
        public float wallOffset = 0.15f;

        public static readonly Color BackgroundColor = new Color(0.12f, 0.12f, 0.16f);

        public const string CalibrationFileName = "camera_calib_unity.json";

        /// <summary>config/camera_calib_unity.json in the repo (geometry only).</summary>
        public static string CalibrationPath =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "config", CalibrationFileName));

        private Camera cam;
        private RenderTexture target;
        private RenderTexture resolved;
        private Texture2D readback;

        public Camera Camera
        {
            get
            {
                Setup();
                return cam;
            }
        }

        /// <summary>Result of the last CheckCalibration call.</summary>
        public bool CalibrationOk { get; private set; }
        public string CalibrationMessage { get; private set; } = "not checked";

        public int FramesCaptured { get; private set; }

        private void Awake()
        {
            Setup();
        }

        private void OnDestroy()
        {
            Release();
        }

        /// <summary>Idempotent: configure the camera for manual, full-frame, overlay-free rendering.</summary>
        public void Setup()
        {
            if (cam == null)
                cam = GetComponent<Camera>();

            cam.enabled = false;               // rendered only by CaptureJpeg
            if (gameObject.CompareTag("MainCamera"))
                gameObject.tag = "Untagged";

            var listener = GetComponent<AudioListener>();
            if (listener != null)
                listener.enabled = false;

            cam.rect = new Rect(0f, 0f, 1f, 1f);
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = BackgroundColor;
            cam.allowHDR = false;
            cam.cullingMask = CullingMask;

            width = Mathf.Clamp(width, 64, 4096);
            height = Mathf.Clamp(height, 64, 4096);

            if (target == null || target.width != width || target.height != height)
            {
                Release();

                target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                {
                    name = "VirtualCCTV_Target",
                    antiAliasing = Mathf.Max(1, QualitySettings.antiAliasing),
                    hideFlags = HideFlags.DontSave
                };

                resolved = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                {
                    name = "VirtualCCTV_Resolved",
                    hideFlags = HideFlags.DontSave
                };

                readback = new Texture2D(width, height, TextureFormat.RGB24, false)
                {
                    name = "VirtualCCTV_Readback",
                    hideFlags = HideFlags.DontSave
                };
            }

            cam.targetTexture = target;
        }

        /// <summary>Everything except the ViewerOnly layer.</summary>
        public static int CullingMask
        {
            get
            {
                int layer = ViewLayers.ViewerOnly;
                return layer < 0 ? ~0 : ~(1 << layer);
            }
        }

        private void Release()
        {
            if (cam != null && cam.targetTexture == target)
                cam.targetTexture = null;

            DestroyObject(target);
            DestroyObject(resolved);
            DestroyObject(readback);

            target = null;
            resolved = null;
            readback = null;
        }

        private static void DestroyObject(UnityEngine.Object o)
        {
            if (o == null)
                return;

            if (Application.isPlaying)
                Destroy(o);
            else
                DestroyImmediate(o);
        }

        /// <summary>Renders one frame now and reads it back (RGB, top row first in the JPEG).</summary>
        public Texture2D CaptureTexture()
        {
            Setup();

            cam.Render();

            // Resolve MSAA before reading back.
            Graphics.Blit(target, resolved);

            var previous = RenderTexture.active;
            RenderTexture.active = resolved;
            readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
            readback.Apply(false);
            RenderTexture.active = previous;

            FramesCaptured++;
            return readback;
        }

        /// <summary>One JPEG of the full CCTV frame.</summary>
        public byte[] CaptureJpeg()
        {
            return CaptureTexture().EncodeToJPG(jpegQuality);
        }

        /// <summary>
        /// Image pixel (origin top-left, y down, continuous coordinates) of a
        /// world point. inFront is false for points behind the camera.
        /// </summary>
        public Vector2 ProjectToImage(Vector3 world, out bool inFront)
        {
            Setup();

            Vector3 s = cam.WorldToScreenPoint(world);
            inFront = s.z > 0f;
            return new Vector2(s.x, height - s.y);
        }

        // ------------------------------------------------------------------
        // Placement

        /// <summary>
        /// Default CCTV pose for a room (room root at the world origin, floor
        /// at y = 0, x in [0, width], z in [0, depth], front wall at z = 0):
        /// high in a front corner, aimed and zoomed so the floor (minus a strip
        /// along the two walls beside the camera) and head height in the far
        /// corners fit the frame.
        /// </summary>
        public static void ComputeDefaultPose(
            float roomWidth, float roomDepth, float ceilingHeight,
            Mount mount, float offset, float aspect,
            out Vector3 position, out Quaternion rotation, out float verticalFov)
        {
            bool doorSide = mount == Mount.FrontCornerDoorSide;

            float camX = doorSide ? offset : roomWidth - offset;
            position = new Vector3(camX, ceilingHeight - offset, offset);

            // Like a real ceiling-corner camera, it is not expected to see the
            // floor right under itself: a strip along its own two walls is left out.
            const float nearInset = 1.0f;
            const float farInset = 0.15f;
            const float headHeight = 1.75f;

            float nearX = doorSide ? nearInset : roomWidth - nearInset;
            float farX = doorSide ? roomWidth - farInset : farInset;
            float farZ = roomDepth - farInset;

            var points = new[]
            {
                new Vector3(nearX, 0f, nearInset),
                new Vector3(farX, 0f, nearInset),
                new Vector3(farX, 0f, farZ),
                new Vector3(nearX, 0f, farZ),
                new Vector3(farX, headHeight, nearInset),
                new Vector3(farX, headHeight, farZ),
                new Vector3(nearX, headHeight, farZ),
            };

            // Aim roughly along the room diagonal; search yaw and pitch (no
            // roll) for the narrowest field of view that holds every point
            // centred symmetrically.
            Vector3 diagonal = new Vector3(farX, 0f, farZ) - position;
            float diagonalYaw = Mathf.Atan2(diagonal.x, diagonal.z) * Mathf.Rad2Deg;

            float bestTan = float.MaxValue;
            rotation = Quaternion.LookRotation(diagonal, Vector3.up);

            for (float yaw = diagonalYaw - 25f; yaw <= diagonalYaw + 25f; yaw += 0.5f)
            {
                for (float pitch = 5f; pitch <= 80f; pitch += 0.5f)
                {
                    var r = Quaternion.Euler(pitch, yaw, 0f);
                    var inverse = Quaternion.Inverse(r);
                    float need = 0f;

                    foreach (var p in points)
                    {
                        Vector3 c = inverse * (p - position);

                        if (c.z <= 0.05f)
                        {
                            need = float.MaxValue;
                            break;
                        }

                        need = Mathf.Max(need,
                            Mathf.Abs(c.y / c.z),
                            Mathf.Abs(c.x / c.z) / Mathf.Max(0.1f, aspect));
                    }

                    if (need < bestTan)
                    {
                        bestTan = need;
                        rotation = r;
                    }
                }
            }

            verticalFov = Mathf.Clamp(2f * Mathf.Atan(bestTan * 1.04f) * Mathf.Rad2Deg, 30f, 110f);
        }

        // ------------------------------------------------------------------
        // Calibration check

        [Serializable]
        private class CalibrationCheckData
        {
            public int image_width;
            public int image_height;
            public float room_width;
            public float room_depth;
            public float[] corners_px_flat;
        }

        /// <summary>Room floor corners in the order the vision service expects: (0,0), (W,0), (W,D), (0,D).</summary>
        public static Vector3[] FloorCorners(float roomWidth, float roomDepth) =>
            new[]
            {
                new Vector3(0f, 0f, 0f),
                new Vector3(roomWidth, 0f, 0f),
                new Vector3(roomWidth, 0f, roomDepth),
                new Vector3(0f, 0f, roomDepth),
            };

        /// <summary>
        /// Verifies config/camera_calib_unity.json against the camera as it is
        /// now (image size, room size and the 4 projected floor corners within
        /// 0.5 px). Sets CalibrationOk / CalibrationMessage.
        /// </summary>
        public bool CheckCalibration(float roomWidth, float roomDepth)
        {
            CalibrationOk = false;

            string path = CalibrationPath;

            if (!File.Exists(path))
            {
                CalibrationMessage = "calibration missing: run SRACE > Vision > Calibrate VirtualCCTV";
                return false;
            }

            CalibrationCheckData data;

            try
            {
                data = JsonUtility.FromJson<CalibrationCheckData>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                CalibrationMessage = "calibration unreadable: " + ex.Message;
                return false;
            }

            if (data == null || data.corners_px_flat == null || data.corners_px_flat.Length != 8)
            {
                CalibrationMessage = "calibration file has no corners_px_flat";
                return false;
            }

            if (data.image_width != width || data.image_height != height)
            {
                CalibrationMessage = $"calibration STALE: file is {data.image_width}x{data.image_height}, " +
                                     $"camera renders {width}x{height}; rerun SRACE > Vision > Calibrate VirtualCCTV";
                return false;
            }

            if (Mathf.Abs(data.room_width - roomWidth) > 0.001f || Mathf.Abs(data.room_depth - roomDepth) > 0.001f)
            {
                CalibrationMessage = "calibration STALE: room size differs; rerun SRACE > Vision > Calibrate VirtualCCTV";
                return false;
            }

            var corners = FloorCorners(roomWidth, roomDepth);
            float worst = 0f;

            for (int i = 0; i < 4; i++)
            {
                Vector2 px = ProjectToImage(corners[i], out _);
                worst = Mathf.Max(worst, Vector2.Distance(px,
                    new Vector2(data.corners_px_flat[2 * i], data.corners_px_flat[2 * i + 1])));
            }

            if (worst > 0.5f)
            {
                CalibrationMessage = $"calibration STALE: camera moved ({worst:F1} px); " +
                                     "rerun SRACE > Vision > Calibrate VirtualCCTV";
                return false;
            }

            CalibrationOk = true;
            CalibrationMessage = $"calibration OK ({worst:F2} px)";
            return true;
        }
    }
}
