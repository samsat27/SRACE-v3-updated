using System;

namespace SRACE.Core
{
    /// <summary>
    /// One-way broadcast of the backend's simulated clock.
    ///
    /// SRACEApiClient raises these events after the backend confirms a step
    /// or a reset. The client never knows who listens, and nothing here
    /// carries occupancy: only the step index and simulated seconds that the
    /// backend itself reported. Information flows backend -> listeners only.
    /// </summary>
    public static class BackendClock
    {
        /// <summary>Simulated seconds the backend advances per POST /step.</summary>
        public const int SecondsPerStep = 5;

        /// <summary>Raised after a successful /step + /room_state: (steps, simulated_seconds).</summary>
        public static event Action<int, int> StepApplied;

        /// <summary>Raised after a successful /reset.</summary>
        public static event Action BackendReset;

        /// <summary>True once /room_state has been read at least once.</summary>
        public static bool HasTime { get; private set; }

        /// <summary>Last step count reported by the backend.</summary>
        public static int Steps { get; private set; }

        /// <summary>Last simulated_seconds reported by the backend.</summary>
        public static int SimulatedSeconds { get; private set; }

        /// <summary>True while the API client is connected and auto-ticking.</summary>
        public static bool AutoTicking { get; private set; }

        /// <summary>Real seconds between automatic steps (the client's poll interval).</summary>
        public static float RealSecondsPerStep { get; private set; } = 5f;

        // Clear subscribers and state when entering Play mode, so a disabled
        // domain reload cannot leak listeners between sessions.
        [UnityEngine.RuntimeInitializeOnLoadMethod(
            UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            StepApplied = null;
            BackendReset = null;
            HasTime = false;
            Steps = 0;
            SimulatedSeconds = 0;
            AutoTicking = false;
            RealSecondsPerStep = 5f;
        }

        public static void ReportTime(int steps, int simulatedSeconds)
        {
            Steps = steps;
            SimulatedSeconds = simulatedSeconds;
            HasTime = true;
        }

        public static void ReportTicking(bool autoTicking, float realSecondsPerStep)
        {
            AutoTicking = autoTicking;
            RealSecondsPerStep = Math.Max(0.1f, realSecondsPerStep);
        }

        public static void RaiseStepApplied(int steps, int simulatedSeconds)
        {
            ReportTime(steps, simulatedSeconds);
            StepApplied?.Invoke(steps, simulatedSeconds);
        }

        public static void RaiseBackendReset()
        {
            BackendReset?.Invoke();
        }

        public static void ReportDisconnected()
        {
            AutoTicking = false;
        }
    }
}
