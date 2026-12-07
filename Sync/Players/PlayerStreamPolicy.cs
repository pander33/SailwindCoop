using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure scalar stream policy for <c>PlayerStateMsg</c> idle keepalives and host distant-peer relay throttling.
    /// Kept Unity-free so <c>Tools/RuntimeSmoke</c> tests it directly.
    /// </summary>
    internal static class PlayerStreamPolicy
    {
        internal const float IdleKeepaliveSec = 0.25f;
        internal const float ActiveTailSec = 0.40f;
        internal const float IdlePosEpsilon = 0.0015f;
        internal const float IdleRotEpsilonDeg = 0.15f;
        internal const float IdleHeadRotEpsilonDeg = 0.30f;
        internal const float IdleVelSqEpsilon = 0.0004f;
        internal const float IdleMoveSpeedEpsilon = 0.04f;
        internal const float IdleTurnRateEpsilon = 1.5f;
        internal const float IdleHandPosSqEpsilon = 0.0004f;
        internal const float DistantRelayRadius = 250f;
        internal const float DistantRelayIntervalSec = 0.25f;
        internal const long StationaryKeepaliveMinGapMs = 90L;
        internal const long StationaryKeepaliveMaxGapMs = 650L;

        internal static bool IsActiveScalar(
            float posDeltaSq,
            float rotDeltaDeg,
            float headRotDeltaDeg,
            float curVelSq,
            float prevVelSq,
            float prevMoveSpeed,
            float curMoveSpeed,
            float prevTurnRate,
            float curTurnRate,
            float maxHandDeltaSq)
        {
            if (posDeltaSq > IdlePosEpsilon * IdlePosEpsilon) return true;
            if (rotDeltaDeg > IdleRotEpsilonDeg) return true;
            if (headRotDeltaDeg > IdleHeadRotEpsilonDeg) return true;
            if (curVelSq > IdleVelSqEpsilon || prevVelSq > IdleVelSqEpsilon) return true;
            if (Math.Abs(curMoveSpeed - prevMoveSpeed) > IdleMoveSpeedEpsilon || Math.Abs(curMoveSpeed) > IdleMoveSpeedEpsilon) return true;
            if (Math.Abs(curTurnRate - prevTurnRate) > IdleTurnRateEpsilon || Math.Abs(curTurnRate) > IdleTurnRateEpsilon) return true;
            if (maxHandDeltaSq > IdleHandPosSqEpsilon) return true;
            return false;
        }

        internal static bool ShouldSendLocal(bool haveSent, bool activeDelta, float now, float lastSentAt, ref float activeUntil)
        {
            if (!haveSent || activeDelta)
            {
                activeUntil = now + ActiveTailSec;
                return true;
            }
            if (now <= activeUntil)
                return true;
            return now - lastSentAt >= IdleKeepaliveSec;
        }

        internal static bool IsStationaryKeepaliveScalar(
            long gapMs,
            float posDeltaSq,
            float rotDeltaDeg,
            float headRotDeltaDeg,
            float curVelSq,
            float prevVelSq,
            bool hasLocalAnim,
            float curMoveSpeed,
            float curTurnRate)
        {
            if (gapMs <= StationaryKeepaliveMinGapMs || gapMs > StationaryKeepaliveMaxGapMs) return false;
            if (posDeltaSq > IdlePosEpsilon * IdlePosEpsilon) return false;
            if (rotDeltaDeg > IdleRotEpsilonDeg) return false;
            if (headRotDeltaDeg > IdleHeadRotEpsilonDeg) return false;
            if (curVelSq > IdleVelSqEpsilon || prevVelSq > IdleVelSqEpsilon) return false;
            if (hasLocalAnim && (Math.Abs(curMoveSpeed) > IdleMoveSpeedEpsilon || Math.Abs(curTurnRate) > IdleTurnRateEpsilon)) return false;
            return true;
        }

        internal static bool ShouldRelayToPeer(bool forceImmediate, bool sameBoat, float distSq, float elapsedSinceLastSec)
        {
            if (forceImmediate || sameBoat || distSq <= DistantRelayRadius * DistantRelayRadius)
                return true;
            return elapsedSinceLastSec >= DistantRelayIntervalSec;
        }
    }
}
