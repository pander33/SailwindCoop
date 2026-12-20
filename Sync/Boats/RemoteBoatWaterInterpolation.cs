using System;

namespace SailwindCoop.Sync
{
    // Bounded float state for the real remote BoatDamage interpolation. Used
    // directly by its Unity tick and by headless staged materialization checks.
    internal static class RemoteBoatWaterInterpolation
    {
        internal static float ClampWater(float input) =>
            float.IsNaN(input) || float.IsInfinity(input) ? 0f : Clamp01(input);

        internal static void Seed(float water, float now, out float target, out float client,
            out float previous, out float holdUntil)
        {
            target = client = previous = ClampWater(water);
            holdUntil = now + .6f;
        }

        internal static float Advance(float live, float now, float dt, ref float target,
            ref float client, ref float previous, ref float holdUntil)
        {
            live = ClampWater(live);
            if (live < previous - 1e-5f)
            {
                client = live;
                holdUntil = now + .6f;
                if (target > client && target - client < .08f) target = client;
            }
            if (dt > 0f && !(now < holdUntil && target > client && target - client < .08f))
            {
                if (Math.Abs(target - client) > .25f) client = target;
                else client += (target - client) * Clamp01(1f - (float)Math.Exp(-10f * dt));
            }
            return previous = client;
        }

        private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;
    }
}
