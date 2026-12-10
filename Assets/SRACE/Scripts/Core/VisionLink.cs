// VisionLink.cs: sends one VirtualCCTV frame to the vision service per
// backend step.
//
//   capture JPEG -> POST {visionBaseUrl}/frame?frame_id=ID -> wait for the
//   acknowledgement {frame_id, posted} (with timeout)
//
// The acknowledgement is all Unity ever gets back. Unity never calls the
// backend's camera endpoint, never holds the camera token and never sees
// what the vision service detected. If the service is down, the API client
// still steps the backend, which keeps its last camera input.

using System;
using System.Collections;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Networking;
using SRACE.Environment;
using Debug = UnityEngine.Debug;

namespace SRACE.Core
{
    public class VisionLink : MonoBehaviour
    {
        public enum LinkState
        {
            NotStarted,
            Online,
            Offline,     // service unreachable or timed out
            Error,       // service answered but did not post (e.g. backend refused)
            NoCamera,
            Idle         // backend in preset mode: no frames sent
        }

        [Header("Vision service")]
        public string visionBaseUrl = "http://127.0.0.1:8001";

        [Tooltip("Seconds to wait for the acknowledgement before stepping anyway.")]
        public int timeoutSeconds = 3;

        public VirtualCCTV cctv;

        public LinkState State { get; private set; } = LinkState.NotStarted;
        public string LastFrameId { get; private set; }
        public float LastRoundTripMs { get; private set; }
        public string LastProblem { get; private set; }
        public int FramesAcknowledged { get; private set; }
        public int FramesFailed { get; private set; }

        public bool CalibrationOk => cctv != null && cctv.CalibrationOk;
        public string CalibrationMessage => cctv != null ? cctv.CalibrationMessage : "no VirtualCCTV";

        // The whole reply Unity accepts from /frame.
        [Serializable]
        private class FrameAck
        {
            public string frame_id;
            public bool posted;
        }

        private string session;
        private int sequence;

        private void Awake()
        {
            session = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        }

        private VirtualCCTV FindCamera()
        {
            if (cctv == null)
                cctv = FindFirstObjectByType<VirtualCCTV>();

            return cctv;
        }

        /// <summary>Backend is in preset mode: frames are not sent.</summary>
        public void MarkIdle()
        {
            SetState(LinkState.Idle, null);
        }

        /// <summary>Capture one frame, send it, wait for the acknowledgement.</summary>
        public IEnumerator SendFrame()
        {
            if (FindCamera() == null)
            {
                SetState(LinkState.NoCamera, "no VirtualCCTV in the scene");
                yield break;
            }

            byte[] jpeg;

            try
            {
                jpeg = cctv.CaptureJpeg();
            }
            catch (Exception ex)
            {
                FramesFailed++;
                SetState(LinkState.Error, "capture failed: " + ex.Message);
                yield break;
            }

            sequence++;
            string frameId = session + "_" + sequence.ToString("D6");

            VisionFrameClock.RaiseFrameCaptured(frameId);

            string url = visionBaseUrl.TrimEnd('/') + "/frame?frame_id=" + UnityWebRequest.EscapeURL(frameId);

            var watch = Stopwatch.StartNew();

            using (var request = new UnityWebRequest(url, "POST"))
            {
                request.uploadHandler = new UploadHandlerRaw(jpeg);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "image/jpeg");
                request.timeout = Mathf.Max(1, timeoutSeconds);

                yield return request.SendWebRequest();

                LastRoundTripMs = (float)watch.Elapsed.TotalMilliseconds;
                LastFrameId = frameId;

                if (request.result == UnityWebRequest.Result.ConnectionError)
                {
                    FramesFailed++;
                    SetState(LinkState.Offline, request.error);
                    yield break;
                }

                FrameAck ack = null;

                try
                {
                    ack = JsonUtility.FromJson<FrameAck>(request.downloadHandler.text);
                }
                catch (Exception)
                {
                    // handled below
                }

                bool acknowledged =
                    request.result == UnityWebRequest.Result.Success &&
                    ack != null &&
                    ack.frame_id == frameId &&
                    ack.posted;

                if (acknowledged)
                {
                    FramesAcknowledged++;
                    SetState(LinkState.Online, null);
                }
                else
                {
                    FramesFailed++;
                    SetState(LinkState.Error,
                        "HTTP " + request.responseCode +
                        (ack != null && ack.frame_id == frameId ? ", not posted to backend" : ", no valid acknowledgement"));
                }
            }
        }

        private void SetState(LinkState state, string problem)
        {
            if (state != State)
            {
                if (state == LinkState.Online)
                    Debug.Log("[SRACE-v3] Vision service online (" + visionBaseUrl + ").");
                else if (state != LinkState.Idle)
                    Debug.LogWarning("[SRACE-v3] Vision " + state + ": " + problem +
                                     " - stepping continues, occupancy held at its last value.");
            }

            State = state;
            LastProblem = problem;
        }

        /// <summary>One sidebar line and its colour.</summary>
        public string StatusLine(out Color color)
        {
            switch (State)
            {
                case LinkState.Online:
                    color = new Color(0.5f, 1f, 0.6f);
                    return "Vision: ONLINE | frame " + sequence + " | " + LastRoundTripMs.ToString("F0") + " ms";
                case LinkState.Offline:
                    color = new Color(1f, 0.45f, 0.45f);
                    return "VISION OFFLINE (occupancy held at last value)";
                case LinkState.Error:
                    color = new Color(1f, 0.7f, 0.3f);
                    return "VISION ERROR: " + LastProblem + " (occupancy held)";
                case LinkState.NoCamera:
                    color = new Color(1f, 0.45f, 0.45f);
                    return "VISION: no VirtualCCTV in scene";
                case LinkState.Idle:
                    color = new Color(1f, 0.75f, 0.25f);
                    return "Vision: idle (preset mode)";
                default:
                    color = Color.white;
                    return "Vision: waiting for first step";
            }
        }
    }
}
