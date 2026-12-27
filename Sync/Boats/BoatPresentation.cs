using System;

namespace SailwindCoop.Sync
{
    internal static class BoatPresentation
    {
        internal static float OarTilt(float headingDot, float sideZ) =>
            (sideZ < 0f) == (headingDot > 0f) ? 20f : -20f;

        // Native sunkTime advances by 0.25 per second. Once the surface has gone,
        // its unbounded clock no longer represents any visible motion.
        internal static float Decay(bool sunk, float incoming, float current = 0f)
        {
            if (!sunk) return 0f;
            if (float.IsNaN(incoming) || float.IsInfinity(incoming)) incoming = 0f;
            if (float.IsNaN(current) || float.IsInfinity(current)) current = 0f;
            return Math.Min(1f, Math.Max(0f, Math.Max(current, incoming)));
        }

        // Measure the shortest arc between samples. atan2 remains accurate for small
        // changes for which a float quaternion dot product already rounds to one.
        internal static float AngularSpeed(float sinHalf, float cosHalf, float dt, float distanceSquared)
        {
            if (!(dt > 0f && dt <= .25f && distanceSquared >= 0f && distanceSquared < 25f && sinHalf >= 0f))
                return 0f;
            if (float.IsNaN(cosHalf) || float.IsInfinity(cosHalf) || float.IsInfinity(sinHalf)) return 0f;
            double radians = 2d * Math.Atan2(sinHalf, Math.Abs(cosHalf));
            double speed = radians / dt;
            return speed > 0d && speed <= 6d ? (float)speed : 0f;
        }

        internal static bool AllowSloshSample(bool paused, bool prevPaused, int prevFrame, int currentFrame)
            => !paused && !prevPaused && prevFrame >= 0 && prevFrame == currentFrame - 1;

        internal static bool AllowWaterIntake(
            bool multiplayerConnected,
            bool isLastBoat,
            bool drivesReplica,
            bool isBubbleLeader,
            bool bodyDynamic,
            bool canAuthorBody)
        {
            if (!multiplayerConnected) return isLastBoat;
            if (drivesReplica || !isBubbleLeader || !bodyDynamic) return false;
            return canAuthorBody;
        }

        internal static bool IsValidQuaternion(float x, float y, float z, float w)
        {
            if (float.IsNaN(x) || float.IsInfinity(x) ||
                float.IsNaN(y) || float.IsInfinity(y) ||
                float.IsNaN(z) || float.IsInfinity(z) ||
                float.IsNaN(w) || float.IsInfinity(w)) return false;
            double sq = (double)x * x + (double)y * y + (double)z * z + (double)w * w;
            return sq >= 0.01d && sq <= 100d;
        }

        // Vanilla BoatDamage.UpdateWaterAndDrag enters sunk at 0.66*baseBuoyancy and subtracts
        // 0.33*baseBuoyancy/s while BoatDamageWater adds 0.25/s to sunkTime (full loss at 0.5).
        internal static float BuoyancyMultiplier(float baseBuoyancy, float waterLevel, bool sunk, float sunkTime)
        {
            if (float.IsNaN(baseBuoyancy) || float.IsInfinity(baseBuoyancy) || baseBuoyancy <= 0f) return 0f;
            if (!sunk)
            {
                float level = float.IsNaN(waterLevel) || float.IsInfinity(waterLevel) ? 0f : waterLevel;
                float t = (level - 0.5f) * 2f;
                if (t < 0f) t = 0f;
                else if (t > 1f) t = 1f;
                return baseBuoyancy + (baseBuoyancy * 0.66f - baseBuoyancy) * t;
            }
            float decay = Decay(true, sunkTime);
            float mult = 0.66f - 1.32f * decay;
            return mult > 0f ? baseBuoyancy * mult : 0f;
        }

        // Send coarse SunkTime steps during the 4s decay and one final update at 1.0,
        // without continuous traffic on a settled wreck.
        internal static bool DecayNeedsSend(bool sunk, float sentDecay, float currentDecay)
        {
            if (!sunk) return false;
            float cur = Decay(true, currentDecay);
            float prev = Decay(true, sentDecay);
            return (cur >= 1f && prev < 1f) || cur - prev >= .25f;
        }
    }
}
