using System;

namespace SailwindCoop.Sync
{
    internal static class HorizonVisualPolicy
    {
        public const int MaxVisible = 24;
        public const int MaxTracked = 64;
        public const int MaxFences = 128;
        public const float MaxPredictSeconds = 1.5f;
        public const float FadeAfterSeconds = 8f;
        public const float RetireAfterSeconds = 12f;
        public const float FenceLifetimeSeconds = 35f;

        public static bool IsNewer(uint generation, long tick, uint previousGeneration, long previousTick)
            => generation != previousGeneration
                ? unchecked((int)(generation - previousGeneration)) > 0
                : tick > previousTick;

        public static float Prediction(float age) => Math.Max(0f, Math.Min(MaxPredictSeconds, age));

        public static float Opacity(float age)
            => Math.Max(0f, Math.Min(1f, (RetireAfterSeconds - age) / (RetireAfterSeconds - FadeAfterSeconds)));

        public static bool Retired(float age) => age >= RetireAfterSeconds;
    }
}
