using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# flight qualification for <see cref="PlayerKnockdown"/>, shared with <c>RuntimeSmoke</c>.
    /// Rejects stale steps, items stationary relative to the player's boat (e.g. world-parented
    /// objects riding a moving hull), single-frame snaps/jitter, and oscillating corrections.
    /// </summary>
    public static class KnockdownFlight
    {
        public const float MinSpeed = 4f;
        public const float MinAcross = 3f;
        public const float MaxSpeed = 40f;
        public const float MaxStepSeconds = 0.2f;
        public const float MinFlightDistance = 0.2f;
        public const float MinFlightAlignment = 0.3f;
        public const int MinFlightSteps = 2;

        public struct State
        {
            public int FastSteps;
            public float FastDistance;
            public float LastDirX, LastDirY, LastDirZ;

            public void Reset()
            {
                FastSteps = 0;
                FastDistance = 0f;
                LastDirX = LastDirY = LastDirZ = 0f;
            }
        }

        public static bool IsFastThrowVelocity(
            float vx, float vy, float vz,
            float ux, float uy, float uz)
        {
            if (!Finite(vx) || !Finite(vy) || !Finite(vz) ||
                !Finite(ux) || !Finite(uy) || !Finite(uz))
                return false;
            float speedSq = vx * vx + vy * vy + vz * vz;
            if (speedSq < MinSpeed * MinSpeed || speedSq > MaxSpeed * MaxSpeed)
                return false;

            float uLenSq = ux * ux + uy * uy + uz * uz;
            if (uLenSq <= 1e-8f) return false;
            float invULenSq = 1f / uLenSq;
            float dot = vx * ux + vy * uy + vz * uz;
            float hx = vx - ux * (dot * invULenSq);
            float hy = vy - uy * (dot * invULenSq);
            float hz = vz - uz * (dot * invULenSq);
            return hx * hx + hy * hy + hz * hz >= MinAcross * MinAcross;
        }

        public static bool EvaluateStep(
            ref State state,
            float ownDx, float ownDy, float ownDz,
            bool hasPlayerBoatRelative,
            float boatDx, float boatDy, float boatDz,
            float ux, float uy, float uz,
            float elapsed,
            out float velX, out float velY, out float velZ)
        {
            velX = velY = velZ = 0f;
            if (!Finite(elapsed) || elapsed <= 0f || elapsed > MaxStepSeconds)
            {
                state.Reset();
                return false;
            }

            float invElapsed = 1f / elapsed;
            float ownVx = ownDx * invElapsed;
            float ownVy = ownDy * invElapsed;
            float ownVz = ownDz * invElapsed;
            if (!IsFastThrowVelocity(ownVx, ownVy, ownVz, ux, uy, uz))
            {
                state.Reset();
                return false;
            }

            float impactDx = ownDx, impactDy = ownDy, impactDz = ownDz;
            float impactVx = ownVx, impactVy = ownVy, impactVz = ownVz;
            if (hasPlayerBoatRelative)
            {
                float boatVx = boatDx * invElapsed;
                float boatVy = boatDy * invElapsed;
                float boatVz = boatDz * invElapsed;
                if (!IsFastThrowVelocity(boatVx, boatVy, boatVz, ux, uy, uz))
                {
                    state.Reset();
                    return false;
                }
                impactDx = boatDx; impactDy = boatDy; impactDz = boatDz;
                impactVx = boatVx; impactVy = boatVy; impactVz = boatVz;
            }

            float distSq = impactDx * impactDx + impactDy * impactDy + impactDz * impactDz;
            if (!Finite(distSq) || distSq <= 1e-8f)
            {
                state.Reset();
                return false;
            }

            float dist = (float)Math.Sqrt(distSq);
            float invDist = 1f / dist;
            float dirX = impactDx * invDist;
            float dirY = impactDy * invDist;
            float dirZ = impactDz * invDist;

            float align = state.LastDirX * dirX + state.LastDirY * dirY + state.LastDirZ * dirZ;
            if (state.FastSteps > 0 && align >= MinFlightAlignment)
            {
                state.FastSteps++;
                state.FastDistance += dist;
            }
            else
            {
                state.FastSteps = 1;
                state.FastDistance = dist;
            }

            state.LastDirX = dirX;
            state.LastDirY = dirY;
            state.LastDirZ = dirZ;
            velX = impactVx;
            velY = impactVy;
            velZ = impactVz;
            return state.FastSteps >= MinFlightSteps && state.FastDistance >= MinFlightDistance;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
