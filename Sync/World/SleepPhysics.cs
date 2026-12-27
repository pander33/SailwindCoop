using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Lets the ship sail while the crew sleeps: the bubble leader's physics runs at the server's sea sleep
    /// rate. The only code that raises <c>Time.timeScale</c> for sleep. The physics step stays normal; the
    /// game's own frame limit (0.1 s, applied before the scale) bounds the catch-up, so below 10 FPS the ship
    /// falls behind the clock instead of stalling the game.
    /// </summary>
    internal static class SleepPhysics
    {
        internal static float Scale { get; private set; } = 1f;
        internal static bool Active => Scale > 1f;

        /// <summary>This frame's real time in simulated seconds, for code that reads the Sun rate.</summary>
        internal static float SimulatedUnscaledDelta => Time.unscaledDeltaTime * Scale;

        private static float _startedReal, _startedSimulated;

        internal static void Tick()
        {
            var env = CoopBehaviour.Instance?.Env;
            // Most frames are not a shared sleep.
            if (env == null || (!env.DedicatedWarpActive && !Active)) return;
            bool ready = GameState.playing && !GameState.currentlyLoading && !GameState.justStarted &&
                         !GameState.recovering && !RecoveryPatches.PassingOutInPlace && !VesselRelocationRunner.IsRelocating;
            Apply(SleepPhysicsPolicy.Scale(env.DedicatedWarpActive, env.DedicatedClockTimeScale,
                SessionGateway.IsHostOrBubbleLeader(), ready, env.SecondsSinceWorldClock));
        }

        /// <summary>The steps do not run while a client rejoins. Called every frame until they do.</summary>
        internal static void Release() => Apply(1f);

        /// <summary>The session ends: nothing would lower the rate afterwards.</summary>
        internal static void Clear() => Apply(1f, final: true);

        private static void Apply(float next, bool final = false)
        {
            float engine = Time.timeScale;
            // Also restores the rate if other code reset it during the sleep.
            if (next == Scale && (!Active || engine <= 0f || engine == next)) return;

            var coop = CoopBehaviour.Instance;
            if (coop?.Pause?.Active == true) coop.Pause.SetResumeTimeScale(next);
            else if (engine > 0f) Time.timeScale = next;
            // Somebody else stopped the clock and may bring back the rate it saved: change it when it runs again.
            else if (!final) return;

            if (next == Scale) return;
            if (Active)
            {
                float real = Time.unscaledTime - _startedReal;
                Plugin.Logger.LogInfo("[SleepPhysics] x" + Scale + " -> x" + next + " after " + real.ToString("F1") +
                    " s, measured x" + (real > 0f ? ((Time.time - _startedSimulated) / real).ToString("F2") : "?"));
            }
            else Plugin.Logger.LogInfo("[SleepPhysics] boats sail at x" + next);
            _startedReal = Time.unscaledTime;
            _startedSimulated = Time.time;
            Scale = next;
            coop?.Env?.ApplySunRate();
        }
    }
}
