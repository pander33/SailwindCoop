using System;

namespace SailwindCoop.Net
{
    /// <summary>Distinguishes accelerated sea sleep (clock + leader physics) from a stationary timeskip (clock only).</summary>
    public enum SleepWarpMode : byte
    {
        None = 0,
        SeaPhysics = 1,
        Timeskip = 2,
    }

    /// <summary>How fast the shared clock runs. The server applies the rates and clients drive their Sun by them.</summary>
    public static class WorldClockRates
    {
        /// <summary>Real seconds in a game hour at 1x: the native Sun rate, 0.008 game hours per second.</summary>
        public const float SecondsPerGameHour = 125f;

        /// <summary>
        /// Baseline / safe floor rate for shared sleep at sea (fading out, heavy storm, or fallback without
        /// blackout render-shedding). Also used as the default <c>MinSeaSleepRate</c>.
        /// </summary>
        public const float SeaSleep = 4f;

        /// <summary>
        /// Default open-ocean cap for adaptive shared sleep at sea (verified at 16x / 130 FPS in Sailwind 1.0.7
        /// with blackout render-shedding, zero-latency CPU water and fixedDeltaTime x3).
        /// </summary>
        public const float DefaultMaxSeaSleep = 16f;

        /// <summary>Hard upper bound accepted in server config for sea sleep.</summary>
        public const float HardMaxSeaSleep = 24f;

        /// <summary>A time skip at a mooring, ashore or in a tavern moves only the clock (the game's 16 x 9).</summary>
        public const float TimeskipSleep = 144f;

        /// <summary>Discrete sea-sleep speed rungs to avoid per-frame fixedDeltaTime churn.</summary>
        public static readonly float[] SeaSteps = { 1f, 2f, 4f, 6f, 8f, 12f, 16f, 20f, 24f };

        // A pose measures native metres per simulated second independently of the world's calendar.
        internal static bool ValidMotionRate(float value) => value >= 0f && value <= HardMaxSeaSleep;

        // Calendar math uses the current positive Unity engine multiplier, including a foreign
        // non-unit baseline when Co-op owns no warp. At pause, use a positive planned resume basis.
        internal static float PositiveEngineScale(float engine, float fallback)
            => engine > 0f && !float.IsInfinity(engine) ? engine :
                fallback > 0f && !float.IsInfinity(fallback) ? fallback : 1f;

        internal static float CalendarPlaybackRate(float serverRate, float age, float timeout)
            => age >= 0f && age < timeout && serverRate >= 0f && !float.IsInfinity(serverRate) ? serverRate : 1f;

        internal static float CaptureMotionRate(float nominal, float simulatedDelta, float realDelta)
        {
            if (!ValidMotionRate(nominal)) nominal = 1f;
            if (nominal == 0f) return 0f;
            if (!(realDelta > 0f) || float.IsInfinity(realDelta) ||
                !(simulatedDelta >= 0f) || float.IsInfinity(simulatedDelta))
                return nominal;
            return Math.Min(nominal, simulatedDelta / realDelta);
        }

        /// <summary>Returns the highest rung in <see cref="SeaSteps"/> that does not exceed <paramref name="rate"/>.</summary>
        public static float QuantizeSeaStep(float rate)
        {
            if (float.IsNaN(rate) || float.IsInfinity(rate) || rate <= 1f)
                return 1f;
            float clamped = Math.Min(rate, HardMaxSeaSleep);
            float chosen = 1f;
            for (int i = 0; i < SeaSteps.Length; i++)
            {
                if (SeaSteps[i] <= clamped + 0.001f)
                    chosen = SeaSteps[i];
                else
                    break;
            }
            return chosen;
        }

        /// <summary>Returns the next rung above <paramref name="rate"/>, capped at <paramref name="maxRate"/>.</summary>
        public static float NextSeaStep(float rate, float maxRate)
        {
            float ceiling = QuantizeSeaStep(maxRate);
            float current = QuantizeSeaStep(rate);
            for (int i = 0; i < SeaSteps.Length; i++)
            {
                if (SeaSteps[i] > current + 0.001f)
                    return Math.Min(SeaSteps[i], ceiling);
            }
            return ceiling;
        }
    }
}
