using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal readonly struct SleepBubbleLeaderSample
    {
        public readonly byte MaxSupportedSeaRate;
        public readonly byte SustainableSeaRate;
        public readonly byte ProximityCapRate;
        public readonly bool BlackoutReady;
        public readonly bool TelemetryFresh;
        public readonly byte HazardFlags;

        public SleepBubbleLeaderSample(
            byte maxSupportedSeaRate,
            byte sustainableSeaRate,
            byte proximityCapRate,
            bool blackoutReady,
            bool telemetryFresh,
            byte hazardFlags)
        {
            MaxSupportedSeaRate = maxSupportedSeaRate;
            SustainableSeaRate = sustainableSeaRate;
            ProximityCapRate = proximityCapRate;
            BlackoutReady = blackoutReady;
            TelemetryFresh = telemetryFresh;
            HazardFlags = hazardFlags;
        }
    }

    /// <summary>
    /// Closed-loop server clock pacer for shared sleep at sea. Pure .NET, no Unity dependencies.
    /// Separates hard safety caps (proximity to land, heavy storm, fade-in, client cap, plugin cap)
    /// from CPU performance caps (which are floored at <c>MinSeaSleepRate</c>), quantizes onto
    /// <see cref="WorldClockRates.SeaSteps"/>, steps down immediately on safety limits and requires
    /// sustained headroom across <see cref="StepUpDwellMs"/> before stepping up.
    /// </summary>
    internal sealed class SleepClockPacer
    {
        internal const long TelemetryFreshMs = 3000L;
        internal const long StepUpDwellMs = 2000L;
        internal const long PerfStepDownDwellMs = 500L;

        private float _currentRate = 1f;
        private long _stepUpSinceMs = -1L;
        private float _stepUpMinTarget = 1f;
        private long _perfDownSinceMs = -1L;
        private bool _active;

        public float CurrentRate => _currentRate;
        public float LastSafetyCap { get; private set; } = WorldClockRates.SeaSleep;
        public float LastPerfCap { get; private set; } = WorldClockRates.SeaSleep;

        public void Reset()
        {
            _active = false;
            _currentRate = 1f;
            _stepUpSinceMs = -1L;
            _stepUpMinTarget = 1f;
            _perfDownSinceMs = -1L;
            LastSafetyCap = WorldClockRates.SeaSleep;
            LastPerfCap = WorldClockRates.SeaSleep;
        }

        public float Evaluate(
            long logicNowMs,
            bool adaptive,
            float configMax,
            float configMin,
            float pluginMaxAllowed,
            IReadOnlyList<SleepBubbleLeaderSample> activeSeaLeaders,
            bool allFollowersBlackoutReady = true)
        {
            float clampedMax = SanitizeBound(configMax, WorldClockRates.DefaultMaxSeaSleep, 1f, WorldClockRates.HardMaxSeaSleep);
            float clampedMin = SanitizeBound(configMin, WorldClockRates.SeaSleep, 1f, clampedMax);
            float pluginCap = SanitizeBound(pluginMaxAllowed, clampedMax, 1f, WorldClockRates.HardMaxSeaSleep);
            float hardCeiling = Math.Min(clampedMax, pluginCap);

            // When no sea-bubble leader reports telemetry, fall back safely to baseline SeaSleep (<= hardCeiling).
            if (activeSeaLeaders == null || activeSeaLeaders.Count == 0)
            {
                float fallback = WorldClockRates.QuantizeSeaStep(Math.Min(hardCeiling, WorldClockRates.SeaSleep));
                LastSafetyCap = fallback;
                LastPerfCap = fallback;
                _active = true;
                _currentRate = fallback;
                _stepUpSinceMs = -1L;
                _stepUpMinTarget = fallback;
                _perfDownSinceMs = -1L;
                return _currentRate;
            }

            float minClientMax = hardCeiling;
            float minProxCap = hardCeiling;
            float minCpuCap = hardCeiling;
            bool allBlackoutReady = allFollowersBlackoutReady;
            bool anyStale = false;

            for (int i = 0; i < activeSeaLeaders.Count; i++)
            {
                var sample = activeSeaLeaders[i];
                // Fail-closed on zero/missing rates: never treat 0 as unrestricted hardCeiling.
                float cMax = sample.MaxSupportedSeaRate > 0 ? sample.MaxSupportedSeaRate : WorldClockRates.SeaSleep;
                float cProx = sample.ProximityCapRate > 0 ? sample.ProximityCapRate : WorldClockRates.SeaSleep;
                float cCpu = sample.SustainableSeaRate > 0 ? sample.SustainableSeaRate : WorldClockRates.SeaSleep;

                if (!sample.TelemetryFresh)
                {
                    anyStale = true;
                    allBlackoutReady = false;
                    // Staleness can only tighten caps to <= SeaSleep; never relax a tighter last-known cap (e.g. 2x near land).
                    minClientMax = Math.Min(minClientMax, Math.Min(cMax, WorldClockRates.SeaSleep));
                    minProxCap = Math.Min(minProxCap, Math.Min(cProx, WorldClockRates.SeaSleep));
                    minCpuCap = Math.Min(minCpuCap, Math.Min(cCpu, WorldClockRates.SeaSleep));
                    continue;
                }

                if (!sample.BlackoutReady)
                    allBlackoutReady = false;

                if (cMax < minClientMax) minClientMax = cMax;
                if (cProx < minProxCap) minProxCap = cProx;
                if (cCpu < minCpuCap) minCpuCap = cCpu;
            }

            float fadeCap = allBlackoutReady ? hardCeiling : WorldClockRates.SeaSleep;
            float safetyCap = Math.Min(hardCeiling, Math.Min(minClientMax, Math.Min(minProxCap, fadeCap)));
            if (anyStale)
                safetyCap = Math.Min(safetyCap, WorldClockRates.SeaSleep);

            float perfFloor = Math.Min(clampedMin, safetyCap);
            float perfCap = adaptive ? Math.Max(perfFloor, minCpuCap) : safetyCap;

            float safetyStep = WorldClockRates.QuantizeSeaStep(safetyCap);
            float targetStep = WorldClockRates.QuantizeSeaStep(Math.Min(safetyCap, perfCap));

            LastSafetyCap = safetyStep;
            LastPerfCap = WorldClockRates.QuantizeSeaStep(perfCap);

            if (!_active)
            {
                _active = true;
                // Every new sea sleep or post-handover resume starts at <= SeaSleep (4x) and ramps via StepUpDwellMs,
                // preventing an instant 1x -> 16x jump before clients enter BlackoutCruise or re-sample post-merge hazards.
                _currentRate = Math.Min(targetStep, WorldClockRates.QuantizeSeaStep(WorldClockRates.SeaSleep));
                _stepUpSinceMs = -1L;
                _stepUpMinTarget = _currentRate;
                _perfDownSinceMs = -1L;
                return _currentRate;
            }

            // Hard safety reduction (land proximity, heavy storm, fade, client cap, stale telemetry, plugin cap): immediate.
            if (safetyStep < _currentRate - 0.001f)
            {
                _currentRate = Math.Min(safetyStep, targetStep);
                _stepUpSinceMs = -1L;
                _stepUpMinTarget = _currentRate;
                _perfDownSinceMs = -1L;
                return _currentRate;
            }

            // Pure CPU performance reduction: short debounce to avoid jitter on single-frame GC spikes.
            if (targetStep < _currentRate - 0.001f)
            {
                _stepUpSinceMs = -1L;
                _stepUpMinTarget = _currentRate;
                if (_perfDownSinceMs < 0L)
                {
                    _perfDownSinceMs = logicNowMs;
                }
                else if (logicNowMs - _perfDownSinceMs >= PerfStepDownDwellMs)
                {
                    _currentRate = targetStep;
                    _perfDownSinceMs = -1L;
                }
                return _currentRate;
            }

            _perfDownSinceMs = -1L;

            // Never step up while any leader's telemetry is stale.
            if (anyStale)
            {
                _stepUpSinceMs = -1L;
                _stepUpMinTarget = _currentRate;
                return _currentRate;
            }

            // Step-up requires sustained headroom for StepUpDwellMs; promote only to the minimum target sustained over the window.
            if (targetStep > _currentRate + 0.001f)
            {
                if (_stepUpSinceMs < 0L)
                {
                    _stepUpSinceMs = logicNowMs;
                    _stepUpMinTarget = targetStep;
                }
                else
                {
                    if (targetStep < _stepUpMinTarget)
                        _stepUpMinTarget = targetStep;
                    if (logicNowMs - _stepUpSinceMs >= StepUpDwellMs)
                    {
                        _currentRate = Math.Max(_currentRate, _stepUpMinTarget);
                        _stepUpSinceMs = -1L;
                        _stepUpMinTarget = _currentRate;
                    }
                }
                return _currentRate;
            }

            _stepUpSinceMs = -1L;
            _stepUpMinTarget = _currentRate;
            return _currentRate;
        }

        private static float SanitizeBound(float value, float fallback, float min, float max)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return fallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
