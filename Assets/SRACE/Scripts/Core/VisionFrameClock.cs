using System;

namespace SRACE.Core
{
    /// <summary>
    /// One-way broadcast: "the VirtualCCTV just captured frame ID".
    ///
    /// VisionLink raises it right after capturing a frame and before sending
    /// it. It carries only the frame id, never pixels, people or counts, and
    /// the sender never knows who listens. Offline evaluation code may use it
    /// to log what was true at the capture instant.
    /// </summary>
    public static class VisionFrameClock
    {
        public static event Action<string> FrameCaptured;

        [UnityEngine.RuntimeInitializeOnLoadMethod(
            UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            FrameCaptured = null;
        }

        public static void RaiseFrameCaptured(string frameId)
        {
            FrameCaptured?.Invoke(frameId);
        }
    }
}
