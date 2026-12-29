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
        private static readonly SleepTimeOwnership _clock = new SleepTimeOwnership();

        internal static float Scale { get; private set; } = 1f;
        internal static bool Active => Scale > 1f;

        /// <summary>True when leader deck cargo must be explicitly frozen (covers AFK leaders not in bed).</summary>
        internal static bool FreezeCargoActive => Active && (Scale > 4.01f || Time.fixedDeltaTime > _clock.BaseFixedStep * 1.05f);

        /// <summary>This frame's real time in simulated seconds, for code that reads the Sun rate.</summary>
        internal static float SimulatedUnscaledDelta => Time.unscaledDeltaTime * CalendarEngineScale;

        // Needs and calendar normalization share the native positive engine rate, including
        // a pre-existing non-unit rate after our temporary sleep ownership is released.
        internal static float CalendarEngineScale => WorldClockRates.PositiveEngineScale(Time.timeScale, Scale);

        private static float _startedReal, _startedSimulated;

        internal static void Tick()
        {
            var env = CoopBehaviour.Instance?.Env;
            if (env == null)
            {
                if (Active || SleepFastForwardController.NeedWakeBarrier || SleepFastForwardController.RenderSheddingActive)
                    Release();
                return;
            }
            var sleep = SleepSync.Instance;
            bool needTick = env.DedicatedWarpActive || Active ||
                SleepFastForwardController.NeedWakeBarrier ||
                SleepFastForwardController.RenderSheddingActive ||
                (sleep != null && (sleep.ClientAsleep || GameState.inBed != null));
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

        private static void RestoreFixedDeltaTime()
        {
            float observed = Time.fixedDeltaTime;
            // Never claim an external change as our own write on a repeated Release while paused.
            if (observed != _clock.LastFixedStep) return;
            float restored = _clock.RestoredStep(observed);
            if (observed != restored) Time.fixedDeltaTime = restored;
            _clock.SetLastFixedStep(Time.fixedDeltaTime);
        }

        private static void Apply(float next, bool final = false)
        {
            // No lease was acquired: waking/rejoining/tearing down an ordinary session owns neither engine value.
            if (!_clock.Held && next <= 1f) return;

            float engine = Time.timeScale;
            bool joinPaused = CoopBehaviour.Instance?.Pause?.Active == true;
            if (!_clock.Held && (joinPaused || !(engine > 0f) || !_clock.TryAcquire(engine, Time.fixedDeltaTime)))
                return;

            var coop = CoopBehaviour.Instance;
            if (joinPaused)
            {
                // JoinPause has captured the sleep scale. Update its resume value without unpausing it.
                coop.Pause.SetResumeTimeScale(next > 1f ? next : _clock.BaseScale);
                RestoreFixedDeltaTime();
            }
            else if (engine > 0f)
            {
                if (next > 1f)
                {
                    _clock.ObserveExternal(engine, Time.fixedDeltaTime, Scale == 1f ? engine : Scale);
                    float desiredFixed = _clock.ActiveStep(next);
                    if (Time.fixedDeltaTime != desiredFixed) Time.fixedDeltaTime = desiredFixed;
                    _clock.SetLastFixedStep(Time.fixedDeltaTime);
                    if (engine != next) Time.timeScale = next;
                }
                else
                {
                    RestoreFixedDeltaTime();
                    float restored = _clock.RestoredScale(engine, Scale);
                    if (restored != engine) Time.timeScale = restored;
                }
            }
            // An unrelated pause owns zero timeScale. Never unpause it; until normal exit or a
            // non-final Release can observe the resumed clock, retain the previous ownership.
            else
            {
                if (next <= 1f) RestoreFixedDeltaTime();
                if (!final) return;
            }

            if (next <= 1f) _clock.Release();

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
