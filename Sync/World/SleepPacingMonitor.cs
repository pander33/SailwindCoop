using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Client-side pacing monitor: feeds <see cref="SleepPacingEstimator"/> with live Unity frame deltas
    /// and exposes quantized telemetry for <see cref="SleepPresenceMsg"/>.
    /// </summary>
    internal sealed class SleepPacingMonitor
    {
        private readonly SleepPacingEstimator _estimator = new SleepPacingEstimator();
        private bool _wasActive;

        public byte MaxSupportedSeaRate { get; private set; } = 16;
        public byte SustainableSeaRate => _estimator.SustainableSeaRate;
        public float LastMeasuredScale => _estimator.LastMeasuredScale;
        public float LastAvgFrameMs => _estimator.LastAvgFrameMs;

        public void Reset()
        {
            _wasActive = false;
            MaxSupportedSeaRate = 16;
            _estimator.Reset(16);
        }

        public void Tick(bool seaPhysicsActive, bool paused, float currentScale, byte maxSupportedSeaRate)
        {
            MaxSupportedSeaRate = maxSupportedSeaRate;
            if (!seaPhysicsActive)
            {
                if (_wasActive)
                {
                    _wasActive = false;
                    _estimator.Reset(maxSupportedSeaRate);
                }
                return;
            }

            if (!_wasActive)
            {
                _wasActive = true;
                _estimator.Reset(maxSupportedSeaRate);
                return;
            }

            // Never sample Time.deltaTime == 0 during JoinPause / HostPause; it would misdiagnose CPU saturation.
            if (paused) return;

            _estimator.Sample(Time.unscaledDeltaTime, Time.deltaTime, currentScale, maxSupportedSeaRate);
        }
    }
}
