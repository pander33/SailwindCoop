using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Lets the ship sail while the crew sleeps: the bubble leader's physics runs at the server's sea sleep
    /// rate with a bounded <c>Time.fixedDeltaTime</c> step multiplier (1x at <=4x, 2x at <=8x, 3x at >8x).
    /// The only code that raises <c>Time.timeScale</c> and <c>Time.fixedDeltaTime</c> for sleep, and
    /// coordinates <see cref="SleepFastForwardController"/> so every exit path restores both cleanly.
    /// </summary>
    internal static class SleepPhysics
    {
        private const float DefaultBaseFixedDeltaTime = 0.02222f;

        internal static float Scale { get; private set; } = 1f;
        internal static bool Active => Scale > 1f;

        /// <summary>True when leader deck cargo must be explicitly frozen (covers AFK leaders not in bed).</summary>
        internal static bool FreezeCargoActive => Active && (Scale > 4.01f || Time.fixedDeltaTime > _baseFixedDeltaTime * 1.05f);

        /// <summary>This frame's real time in simulated seconds, for code that reads the Sun rate.</summary>
        internal static float SimulatedUnscaledDelta => Time.unscaledDeltaTime * CalendarEngineScale;

        // Needs and calendar normalization share the native positive engine rate, including
        // a pre-existing non-unit rate after our temporary sleep ownership is released.
        internal static float CalendarEngineScale => WorldClockRates.PositiveEngineScale(Time.timeScale, Scale);

        private static float _baseFixedDeltaTime = DefaultBaseFixedDeltaTime;
        private static bool _baseFixedCaptured;
        private static float _startedReal, _startedSimulated;

        internal static void Tick()
        {
            CaptureBaseFixedDeltaTime();
            var env = CoopBehaviour.Instance?.Env;
            var sleep = SleepSync.Instance;
            bool needTick = env != null && (env.DedicatedWarpActive || Active ||
                SleepFastForwardController.NeedWakeBarrier ||
                SleepFastForwardController.RenderSheddingActive ||
                (sleep != null && (sleep.ClientAsleep || GameState.inBed != null)));
            if (!needTick) return;

            bool ready = GameState.playing && !GameState.currentlyLoading && !GameState.justStarted &&
                         !GameState.recovering && !RecoveryPatches.PassingOutInPlace && !VesselRelocationRunner.IsRelocating;
            bool leader = SessionGateway.IsHostOrBubbleLeader();

            SleepFastForwardController.Tick(env.DedicatedWarpMode, leader, ready, Scale);

            float localSafetyCap = System.Math.Min(
                SleepFastForwardController.MaxClientSeaRate(),
                SleepFastForwardController.ProximityCapRate);
            float nextScale = SleepPhysicsPolicy.Scale(
                env.DedicatedWarpMode,
                env.DedicatedClockTimeScale,
                leader,
                ready,
                env.SecondsSinceWorldClock,
                localSafetyCap,
                anyUnmooredSimulatedBoat: SleepFastForwardController.HasUnmooredSimulatedBoat);
            Apply(nextScale);
        }

        /// <summary>The steps do not run while a client rejoins. Called every frame until they do.</summary>
        internal static void Release()
        {
            SleepFastForwardController.Release();
            Apply(1f);
        }

        /// <summary>The session ends: nothing would lower the rate afterwards.</summary>
        internal static void Clear()
        {
            SleepFastForwardController.Clear();
            Apply(1f, final: true);
        }

        private static void CaptureBaseFixedDeltaTime()
        {
            if (_baseFixedCaptured || Active) return;
            float dt = Time.fixedDeltaTime;
            if (dt > 0.005f && dt < 0.05f)
            {
                _baseFixedDeltaTime = dt;
                _baseFixedCaptured = true;
            }
        }

        private static void RestoreFixedDeltaTime()
        {
            if (!Mathf.Approximately(Time.fixedDeltaTime, _baseFixedDeltaTime))
                Time.fixedDeltaTime = _baseFixedDeltaTime;
        }

        private static void Apply(float next, bool final = false)
        {
            CaptureBaseFixedDeltaTime();
            float desiredFixed = next > 1f
                ? _baseFixedDeltaTime * SleepPhysicsPolicy.FixedStepMultiplier(next)
                : _baseFixedDeltaTime;

            float engine = Time.timeScale;
            bool fixedMatches = Mathf.Approximately(Time.fixedDeltaTime, desiredFixed);
            // Also restores the rate/step if other code reset it during the sleep.
            if (next == Scale && fixedMatches && (!Active || engine <= 0f || engine == next)) return;

            var coop = CoopBehaviour.Instance;
            if (coop?.Pause?.Active == true)
            {
                coop.Pause.SetResumeTimeScale(next);
                RestoreFixedDeltaTime();
            }
            else if (engine > 0f)
            {
                Time.fixedDeltaTime = desiredFixed;
                Time.timeScale = next;
            }
            // Somebody else stopped the clock and may bring back the rate it saved: restore fixed step on final exit.
            else if (!final)
            {
                if (next <= 1f) RestoreFixedDeltaTime();
                return;
            }
            else
            {
                RestoreFixedDeltaTime();
            }

            if (next == Scale) return;
            if (Active)
            {
                float real = Time.unscaledTime - _startedReal;
                Plugin.Logger.LogInfo("[SleepPhysics] x" + Scale + " -> x" + next +
                    " (fixedDt=" + Time.fixedDeltaTime.ToString("F4") + ") after " + real.ToString("F1") +
                    " s, measured x" + (real > 0f ? ((Time.time - _startedSimulated) / real).ToString("F2") : "?"));
            }
            else Plugin.Logger.LogInfo("[SleepPhysics] boats sail at x" + next + " (fixedDt=" + Time.fixedDeltaTime.ToString("F4") + ")");
            _startedReal = Time.unscaledTime;
            _startedSimulated = Time.time;
            Scale = next;
            coop?.Env?.ApplySunRate();
            coop?.Env?.FlushPhysicsScaleChange();
        }
    }
}
