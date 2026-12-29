using System;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>Phase of the client-side fast sea-sleep pipeline. Pure enum, no Unity dependencies.</summary>
    internal enum SleepFastForwardPhase : byte
    {
        Idle = 0,
        FadingOut = 1,
        BlackoutCruise = 2,
        CruiseRendered = 3,
        WakeBarrier = 4,
    }

    /// <summary>When a client runs its physics faster during shared sleep, step sizing, proximity caps and pacing. Pure, without Unity.</summary>
    internal static class SleepPhysicsPolicy
    {
        /// <summary>The server sends its clock every second. A silent one must not leave the ship racing.</summary>
        internal const float ClockTimeout = 5f;

        /// <summary>
        /// Calibrated Sailwind 1.0.7 storm thresholds (Wind.SetNewWindTarget / WavesInertia / WeatherStorms / BoatDamage).
        /// Clear open-ocean trade winds (>4 km from land) reach windMag/wavesMag ~26-30 with weather="clear" and zero rain,
        /// while storms (radius 3000 m, +20 storm wind bonus) push wavesMag to 36+ alongside rain > 0.25 and storm weather.
        /// </summary>
        internal const float HeavyStormWavesMagnitude = 36f;
        internal const float HeavyStormRainIntensity = 0.25f;
        internal const float HeavyStormDistance = 4000f;
        internal const float HeavyStormWaterLevel = 0.02f;

        /// <summary>Calmer Schmitt-trigger exit thresholds to prevent storm-boundary chatter.</summary>
        internal const float HeavyStormExitWavesMagnitude = 32f;
        internal const float HeavyStormExitRainIntensity = 0.15f;
        internal const float HeavyStormExitDistance = 4600f;
        internal const float HeavyStormExitWaterLevel = 0.01f;

        /// <summary>
        /// Only the bubble leader with at least one unmoored simulated hull speeds physics up, and only during
        /// <see cref="SleepWarpMode.SeaPhysics"/>. Valid sea rates are clamped to <paramref name="maxClientRate"/>
        /// so a local safety/storm/menu cap immediately slows physics to e.g. 4x instead of collapsing to 1x.
        /// </summary>
        internal static float Scale(
            SleepWarpMode mode,
            float rate,
            bool leader,
            bool ready,
            float clockAge,
            float maxClientRate = WorldClockRates.HardMaxSeaSleep,
            bool anyUnmooredSimulatedBoat = true)
        {
            if (mode != SleepWarpMode.SeaPhysics || !leader || !ready || !anyUnmooredSimulatedBoat ||
                !(clockAge < ClockTimeout) ||
                float.IsNaN(rate) || float.IsInfinity(rate) ||
                float.IsNaN(maxClientRate) || float.IsInfinity(maxClientRate) ||
                rate <= 1f || rate > WorldClockRates.HardMaxSeaSleep || maxClientRate <= 1f)
                return 1f;
            return Math.Min(rate, maxClientRate);
        }

        /// <summary>Backward-compatible overload when only the legacy warp bool is available.</summary>
        internal static float Scale(bool warp, float rate, bool leader, bool ready, float clockAge)
            => warp && rate <= WorldClockRates.SeaSleep
                ? Scale(SleepWarpMode.SeaPhysics, rate, leader, ready, clockAge, WorldClockRates.SeaSleep, anyUnmooredSimulatedBoat: true)
                : 1f;

        /// <summary>
        /// Moderate fixedDeltaTime multiplier for high sea-sleep rates (validated by Phase 0 profiling:
        /// 1x at <=4x = 22.2 ms; 2x at <=8x = 44.4 ms; 3x at >8x = 66.7 ms — 3.3x finer than vanilla's 222 ms).
        /// </summary>
        internal static float FixedStepMultiplier(float physicsScale)
        {
            if (float.IsNaN(physicsScale) || float.IsInfinity(physicsScale) || physicsScale <= 4.01f)
                return 1f;
            if (physicsScale <= 8.01f)
                return 2f;
            return 3f;
        }

        /// <summary>
        /// True when sea conditions risk deck overflow (BoatDamage.Overflow) and require real Crest waves + <= 4x.
        /// When <paramref name="currentlyInStorm"/> is true, calmer exit thresholds apply to prevent boundary chatter.
        /// </summary>
        internal static bool IsHeavyStorm(
            float wavesMagnitude,
            float rainIntensity,
            float stormDistance,
            float maxWaterLevel,
            bool currentlyInStorm,
            bool weatherReportsStorm = false)
        {
            if (weatherReportsStorm)
                return true;
            if (currentlyInStorm)
            {
                return wavesMagnitude >= HeavyStormExitWavesMagnitude ||
                       rainIntensity > HeavyStormExitRainIntensity ||
                       (stormDistance > 0f && stormDistance < HeavyStormExitDistance) ||
                       maxWaterLevel > HeavyStormExitWaterLevel;
            }
            return wavesMagnitude >= HeavyStormWavesMagnitude ||
                   rainIntensity > HeavyStormRainIntensity ||
                   (stormDistance > 0f && stormDistance < HeavyStormDistance) ||
                   maxWaterLevel > HeavyStormWaterLevel;
        }

        internal static bool IsHeavyStorm(float wavesMagnitude, float rainIntensity, float stormDistance, float maxWaterLevel)
            => IsHeavyStorm(wavesMagnitude, rainIntensity, stormDistance, maxWaterLevel, currentlyInStorm: false);

        /// <summary>
        /// Computes the safe sea-sleep speed ceiling from land/vessel proximity, storm severity and hull readiness.
        /// Tightening is always immediate; relaxing above <paramref name="previousCap"/> requires clearing a spatial
        /// hysteresis margin so cruising along a distance boundary does not oscillate between speed rungs.
        /// </summary>
        internal static byte ComputeProximityCap(
            float minDistanceToLand,
            float minDistanceToOtherVessel,
            bool heavyStorm,
            bool anyHullUnsettled,
            byte previousCap)
        {
            // Independent limits compose by their minimum; an unsettled hull may never relax a 2x proximity cap.
            bool validLand = !float.IsNaN(minDistanceToLand) && !float.IsInfinity(minDistanceToLand);
            bool validVessel = !float.IsNaN(minDistanceToOtherVessel) && !float.IsInfinity(minDistanceToOtherVessel);

            float land2 = previousCap <= 2 ? 380f : 300f;
            float vessel2 = previousCap <= 2 ? 110f : 80f;
            if ((validLand && minDistanceToLand < land2) || (validVessel && minDistanceToOtherVessel < vessel2))
                return 2;

            float land4 = previousCap <= 4 ? 700f : 600f;
            float vessel4 = previousCap <= 4 ? 240f : 200f;
            if (anyHullUnsettled || heavyStorm || (validLand && minDistanceToLand < land4) || (validVessel && minDistanceToOtherVessel < vessel4))
                return 4;

            float land8 = previousCap <= 8 ? 1150f : 1000f;
            float vessel8 = previousCap <= 8 ? 460f : 400f;
            if ((validLand && minDistanceToLand < land8) || (validVessel && minDistanceToOtherVessel < vessel8))
                return 8;

            return (byte)WorldClockRates.HardMaxSeaSleep;
        }

        internal static byte ComputeProximityCap(
            float minDistanceToLand,
            float minDistanceToOtherVessel,
            bool heavyStorm,
            bool anyHullUnsettled)
            => ComputeProximityCap(minDistanceToLand, minDistanceToOtherVessel, heavyStorm, anyHullUnsettled,
                previousCap: (byte)WorldClockRates.HardMaxSeaSleep);

        /// <summary>
        /// Follower-side divisor for streamed leader hull velocities. Retains <paramref name="recentCeiling"/>
        /// briefly after server rate drops (e.g. handover hold or wake) so in-flight high-rate leader packets
        /// are still normalized by the leader's reported <paramref name="hostTimeScale"/> instead of dividing
        /// 16x wire velocity by 1x, while failing closed to 1x once the leader goes silent or slows down.
        /// </summary>
        internal static float LeaderPhysicsRate(
            float hostTimeScale,
            float seaSleepRate,
            float recentCeiling,
            bool hasRecentHostState)
        {
            if (!hasRecentHostState || float.IsNaN(hostTimeScale) || float.IsInfinity(hostTimeScale) || hostTimeScale <= 1f)
                return 1f;
            float validSea = !float.IsNaN(seaSleepRate) && !float.IsInfinity(seaSleepRate) ? seaSleepRate : 1f;
            float validRecent = !float.IsNaN(recentCeiling) && !float.IsInfinity(recentCeiling) ? recentCeiling : 1f;
            float ceiling = Math.Max(validSea, validRecent);
            if (ceiling <= 1f)
                return 1f;
            if (ceiling > WorldClockRates.HardMaxSeaSleep)
                ceiling = WorldClockRates.HardMaxSeaSleep;
            return Math.Min(hostTimeScale, ceiling);
        }

        /// <summary>
        /// The game multiplies Time.deltaTime, already scaled by physics, by the Sun rate: for the day,
        /// needs, spoilage, fuel and leaks. Without the division a leader's hours would be accelerated twice.
        /// </summary>
        internal static float SunRate(float serverRate, float physicsScale)
            => serverRate / WorldClockRates.SecondsPerGameHour / physicsScale;
    }

    /// <summary>Tracks the engine values temporarily borrowed by shared sea sleep. Only an observed value
    /// which still equals the last sleep write can be restored; unrelated changes are left alone.</summary>
    internal sealed class SleepTimeOwnership
    {
        public bool Held { get; private set; }
        public float BaseScale { get; private set; } = 1f;
        public float BaseFixedStep { get; private set; } = 0.02222f;
        public float LastFixedStep { get; private set; }

        public bool TryAcquire(float scale, float fixedStep)
        {
            if (Held) return true;
            if (!PositiveFinite(scale) || !PositiveFinite(fixedStep)) return false;
            BaseScale = scale;
            LastFixedStep = BaseFixedStep = fixedStep;
            Held = true;
            return true;
        }

        public void ObserveExternal(float scale, float fixedStep, float appliedScale)
        {
            if (!Held) return;
            if (PositiveFinite(scale) && scale != appliedScale) BaseScale = scale;
            if (PositiveFinite(fixedStep) && fixedStep != LastFixedStep) BaseFixedStep = fixedStep;
        }

        public float ActiveStep(float scale)
        {
            // Preserve even a mod/native sleep's unusually large baseline on exit, but do not multiply
            // that value into an unsafe step. Faster-than-vanilla baselines need no such correction.
            float step = BaseFixedStep < 0.05f ? BaseFixedStep : 0.02222f;
            return step * SleepPhysicsPolicy.FixedStepMultiplier(scale);
        }
        public float RestoredStep(float observed) => Held && observed == LastFixedStep ? BaseFixedStep : observed;
        public float RestoredScale(float observed, float applied) => Held && observed == applied ? BaseScale : observed;
        public void SetLastFixedStep(float step) => LastFixedStep = step;
        public void Release() => Held = false;
        private static bool PositiveFinite(float value) => value > 0f && !float.IsInfinity(value);
    }

    /// <summary>
    /// Pure client-side pacing estimator: measures effective scale over 0.5 s windows and proposes
    /// <c>SustainableSeaRate</c> with conservative ramp-up and immediate back-off on CPU saturation.
    /// </summary>
    internal sealed class SleepPacingEstimator
    {
        internal const float WindowSeconds = 0.5f;
        internal const float SaturationRatio = 0.90f;
        internal const float HeadroomRatio = 0.97f;
        internal const float MaxFrameMsForStepUp = 18f;

        private float _accumReal;
        private float _accumSim;
        private float _windowScale;
        private int _frames;
        private bool _primed;

        public byte SustainableSeaRate { get; private set; } = 8;
        public float LastMeasuredScale { get; private set; } = 1f;
        public float LastAvgFrameMs { get; private set; }

        public void Reset(byte maxSupported)
        {
            _accumReal = 0f;
            _accumSim = 0f;
            _windowScale = 0f;
            _frames = 0;
            _primed = false;
            byte capped = maxSupported > 0 ? maxSupported : (byte)4;
            SustainableSeaRate = (byte)Math.Min((int)capped, 8);
            LastMeasuredScale = 1f;
            LastAvgFrameMs = 0f;
        }

        public void Sample(float realDt, float simDt, float currentScale, byte maxSupported)
        {
            if (realDt <= 0f || float.IsNaN(realDt) || float.IsInfinity(realDt) ||
                simDt < 0f || float.IsNaN(simDt) || float.IsInfinity(simDt))
                return;

            byte maxCap = maxSupported > 0 ? maxSupported : (byte)4;
            if (!_primed)
            {
                _primed = true;
                _windowScale = currentScale;
                SustainableSeaRate = (byte)Math.Min((int)maxCap, 8);
            }
            else if (Math.Abs(currentScale - _windowScale) > 0.01f)
            {
                // Discard partial window from previous speed rung so mixed rates never skew saturation detection.
                _accumReal = 0f;
                _accumSim = 0f;
                _frames = 0;
                // When physics drops down (e.g. storm or land proximity), pull SustainableSeaRate back to at most
                // one rung above the new scale so recovery ramps smoothly (4->8->12->16) instead of jumping 4->16.
                if (currentScale < _windowScale)
                {
                    float stepAbove = currentScale <= 4.01f
                        ? Math.Min(maxCap, 8f)
                        : WorldClockRates.NextSeaStep(currentScale, maxCap);
                    int capAfterDrop = Math.Max(4, (int)Math.Round(stepAbove));
                    if (SustainableSeaRate > capAfterDrop)
                        SustainableSeaRate = (byte)capAfterDrop;
                }
                _windowScale = currentScale;
            }

            _accumReal += realDt;
            _accumSim += simDt;
            _frames++;

            if (_accumReal < WindowSeconds)
                return;

            float measured = _accumSim / _accumReal;
            float avgFrameMs = _frames > 0 ? (_accumReal / _frames) * 1000f : 100f;
            LastMeasuredScale = measured;
            LastAvgFrameMs = avgFrameMs;
            _accumReal = 0f;
            _accumSim = 0f;
            _frames = 0;

            if (currentScale <= 1.01f)
            {
                SustainableSeaRate = (byte)Math.Min((int)maxCap, Math.Max(4, (int)SustainableSeaRate));
                return;
            }

            if (measured < currentScale * SaturationRatio)
            {
                float safe = WorldClockRates.QuantizeSeaStep(measured * 0.92f);
                SustainableSeaRate = (byte)Math.Max(2, Math.Min((int)maxCap, (int)Math.Round(safe)));
            }
            else if (measured >= currentScale * HeadroomRatio && avgFrameMs <= MaxFrameMsForStepUp)
            {
                // Propose at most one rung above the actually measured currentScale (and <= 8x while still at <= 4x),
                // preventing runaway pre-escalation during fade-out or 8x <-> 16x oscillation skipping 12x.
                float rungCap = currentScale <= 4.01f ? Math.Min(maxCap, 8f) : maxCap;
                float next = WorldClockRates.NextSeaStep(currentScale, rungCap);
                SustainableSeaRate = (byte)Math.Max(4, Math.Min((int)maxCap, Math.Max((int)SustainableSeaRate, (int)Math.Round(next))));
            }
            if (SustainableSeaRate > maxCap)
                SustainableSeaRate = maxCap;
        }
    }

    /// <summary>
    /// Pure storm hysteresis tracker: enters heavy storm immediately on any danger threshold, and requires
    /// all signals to remain below the calmer exit thresholds continuously for <see cref="ClearHoldSeconds"/>
    /// before clearing, preventing BlackoutCruise &lt;-&gt; CruiseRendered chatter along storm boundaries.
    /// </summary>
    internal sealed class SleepStormHysteresis
    {
        internal const float ClearHoldSeconds = 6f;

        // Awake leader telemetry is sampled every 0.25 s; active sleep samples every frame.
        // A load, suspension or sampling failure must not count as observed calm.
        internal const float MaxCalmSampleGapSeconds = 1f;
        private float _calmSince = float.NaN;
        private float _lastSample = float.NaN;

        public bool Active { get; private set; }

        // Missing/failed native readings break the continuous calm hold, not the last known storm.
        internal void InterruptCalm() => _calmSince = float.NaN;

        public void Reset()
        {
            Active = false;
            _calmSince = float.NaN;
            _lastSample = float.NaN;
        }

        public bool Update(
            float nowUnscaled,
            float wavesMagnitude,
            float rainIntensity,
            float stormDistance,
            float maxWaterLevel,
            bool weatherReportsStorm = false)
        {
            if (float.IsNaN(nowUnscaled) || float.IsInfinity(nowUnscaled))
            {
                _calmSince = _lastSample = float.NaN;
                return Active;
            }
            if (float.IsNaN(_lastSample) || nowUnscaled < _lastSample ||
                nowUnscaled - _lastSample > MaxCalmSampleGapSeconds)
                _calmSince = float.NaN;
            _lastSample = nowUnscaled;

            if (!Active)
            {
                if (SleepPhysicsPolicy.IsHeavyStorm(wavesMagnitude, rainIntensity, stormDistance, maxWaterLevel,
                    currentlyInStorm: false, weatherReportsStorm: weatherReportsStorm))
                {
                    Active = true;
                    _calmSince = float.NaN;
                }
                return Active;
            }

            if (float.IsNaN(wavesMagnitude) || float.IsNaN(rainIntensity) || float.IsNaN(stormDistance) ||
                float.IsNaN(maxWaterLevel) || SleepPhysicsPolicy.IsHeavyStorm(wavesMagnitude, rainIntensity, stormDistance, maxWaterLevel,
                currentlyInStorm: true, weatherReportsStorm: weatherReportsStorm))
            {
                _calmSince = float.NaN;
                return true;
            }

            if (float.IsNaN(_calmSince) || nowUnscaled < _calmSince)
            {
                _calmSince = nowUnscaled;
                return true;
            }

            if (nowUnscaled - _calmSince >= ClearHoldSeconds)
            {
                Active = false;
                _calmSince = float.NaN;
            }
            return Active;
        }
    }

    /// <summary>
    /// Pure phase transition machine for <c>SleepFastForwardController</c>. No Unity dependencies.
    /// </summary>
    internal sealed class SleepFastForwardStateMachine
    {
        internal const int WakeBarrierMinFrames = 2;
        internal const float WakeBarrierTimeoutSeconds = 0.30f;

        private int _barrierFrames;
        private float _barrierAge;
        private bool _hadBlackoutCruise;

        public SleepFastForwardPhase Phase { get; private set; } = SleepFastForwardPhase.Idle;
        public bool NeedWakeBarrier => Phase == SleepFastForwardPhase.WakeBarrier;
        public bool RenderSheddingDesired => Phase == SleepFastForwardPhase.BlackoutCruise;
        public bool UseInstantOriginShift => Phase == SleepFastForwardPhase.BlackoutCruise;

        public void Reset()
        {
            Phase = SleepFastForwardPhase.Idle;
            _barrierFrames = 0;
            _barrierAge = 0f;
            _hadBlackoutCruise = false;
        }

        public SleepFastForwardPhase Step(
            bool seaWarpActive,
            bool clientAsleep,
            bool blackoutFull,
            bool sheddingPermitted,
            bool heavyStorm,
            bool followerEnvSettled,
            bool isLeader,
            float unscaledDt)
        {
            if (Phase == SleepFastForwardPhase.WakeBarrier)
            {
                _barrierFrames++;
                _barrierAge += Math.Max(0f, unscaledDt);
                bool ready = isLeader
                    ? _barrierFrames >= WakeBarrierMinFrames
                    : (_barrierFrames >= WakeBarrierMinFrames && followerEnvSettled);
                if (ready || _barrierAge >= WakeBarrierTimeoutSeconds)
                {
                    Phase = SleepFastForwardPhase.Idle;
                    _barrierFrames = 0;
                    _barrierAge = 0f;
                    _hadBlackoutCruise = false;
                }
                return Phase;
            }

            bool active = seaWarpActive && clientAsleep;
            if (!active)
            {
                if (_hadBlackoutCruise)
                {
                    Phase = SleepFastForwardPhase.WakeBarrier;
                    _barrierFrames = 0;
                    _barrierAge = 0f;
                }
                else
                {
                    Phase = SleepFastForwardPhase.Idle;
                }
                return Phase;
            }

            if (!blackoutFull)
            {
                // If blackout faded away after we were shedding, restore through WakeBarrier cleanly.
                if (_hadBlackoutCruise)
                {
                    Phase = SleepFastForwardPhase.WakeBarrier;
                    _barrierFrames = 0;
                    _barrierAge = 0f;
                }
                else
                {
                    Phase = SleepFastForwardPhase.FadingOut;
                }
                return Phase;
            }

            if (sheddingPermitted && !heavyStorm)
            {
                Phase = SleepFastForwardPhase.BlackoutCruise;
                _hadBlackoutCruise = true;
            }
            else
            {
                Phase = SleepFastForwardPhase.CruiseRendered;
            }
            return Phase;
        }
    }
}
