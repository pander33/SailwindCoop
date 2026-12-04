using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# mid-air item catch geometry shared by <see cref="ItemCatchSync"/> and <c>RuntimeSmoke</c>.
    /// </summary>
    public static class ItemCatchGeometry
    {
        public const float MinSpeedMps = 1.8f;
        public const float MaxSpeedMps = 40f;
        public const float CatchWindowSeconds = 0.28f;
        public const float OwnReleaseGraceSeconds = 0.35f;
        public const float SmallCatchRadius = 1.65f;
        public const float BigCatchRadius = 1.95f;
        public const float MaxEyeDistanceSmall = 2.45f;
        public const float MaxEyeDistanceBig = 2.85f;
        public const float ReachForwardOffset = 0.65f;
        public const float ReachDownOffset = 0.25f;
        public const float MinViewDot = 0.42f;
        public const float ApproachNotifyDistance = 3.8f;

        /// <summary>
        /// Evaluates whether a loose flying item can be caught in mid-air right now.
        /// Lower <paramref name="score"/> is better (closer to aim center, then closer to reach center).
        /// </summary>
        public static bool EvaluateCandidate(
            float ex, float ey, float ez,
            float fx, float fy, float fz,
            float ux, float uy, float uz,
            float ax, float ay, float az,
            float bx, float by, float bz,
            float vx, float vy, float vz,
            bool isBig,
            bool recentlyReleasedBySelf,
            float sinceReleaseSec,
            out float score)
        {
            score = float.PositiveInfinity;
            if (!Finite(ex) || !Finite(ey) || !Finite(ez) ||
                !Finite(fx) || !Finite(fy) || !Finite(fz) ||
                !Finite(ux) || !Finite(uy) || !Finite(uz) ||
                !Finite(ax) || !Finite(ay) || !Finite(az) ||
                !Finite(bx) || !Finite(by) || !Finite(bz) ||
                !Finite(vx) || !Finite(vy) || !Finite(vz) ||
                !Finite(sinceReleaseSec))
                return false;

            float fLenSq = fx * fx + fy * fy + fz * fz;
            if (fLenSq < 1e-6f) return false;
            float invF = 1f / (float)Math.Sqrt(fLenSq);
            fx *= invF; fy *= invF; fz *= invF;

            float uLenSq = ux * ux + uy * uy + uz * uz;
            if (uLenSq > 1e-6f)
            {
                float invU = 1f / (float)Math.Sqrt(uLenSq);
                ux *= invU; uy *= invU; uz *= invU;
            }
            else
            {
                ux = 0f; uy = 1f; uz = 0f;
            }

            float speedSq = vx * vx + vy * vy + vz * vz;
            if (speedSq < MinSpeedMps * MinSpeedMps || speedSq > MaxSpeedMps * MaxSpeedMps) return false;
            float speed = (float)Math.Sqrt(speedSq);

            float dxEye = bx - ex, dyEye = by - ey, dzEye = bz - ez;
            float distEye = (float)Math.Sqrt(dxEye * dxEye + dyEye * dyEye + dzEye * dzEye);
            float maxEyeDist = isBig ? MaxEyeDistanceBig : MaxEyeDistanceSmall;
            if (distEye > maxEyeDist) return false;

            if (recentlyReleasedBySelf)
            {
                if (sinceReleaseSec < OwnReleaseGraceSeconds) return false;
                if (sinceReleaseSec < 1.2f && distEye > 1e-4f)
                {
                    float awayDot = (vx * dxEye + vy * dyEye + vz * dzEye) / (speed * distEye);
                    if (awayDot > 0.5f) return false;
                }
            }

            float leadSec = 0.05f;
            if (speed * leadSec > 0.45f) leadSec = 0.45f / speed;
            float px = bx + vx * leadSec;
            float py = by + vy * leadSec;
            float pz = bz + vz * leadSec;

            float cx = ex - ux * ReachDownOffset + fx * ReachForwardOffset;
            float cy = ey - uy * ReachDownOffset + fy * ReachForwardOffset;
            float cz = ez - uz * ReachDownOffset + fz * ReachForwardOffset;

            float sx = px - ax, sy = py - ay, sz = pz - az;
            float ss = sx * sx + sy * sy + sz * sz;
            float t = ss > 1e-8f ? Clamp01(((cx - ax) * sx + (cy - ay) * sy + (cz - az) * sz) / ss) : 0f;
            float qx = ax + sx * t, qy = ay + sy * t, qz = az + sz * t;

            float rx = qx - cx, ry = qy - cy, rz = qz - cz;
            float reachDist = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz);
            float catchRadius = isBig ? BigCatchRadius : SmallCatchRadius;
            if (reachDist > catchRadius) return false;

            float viewDot = distEye > 1e-4f ? (fx * dxEye + fy * dyEye + fz * dzEye) / distEye : 1f;
            float qEx = qx - ex, qEy = qy - ey, qEz = qz - ez;
            float qEyeDist = (float)Math.Sqrt(qEx * qEx + qEy * qEy + qEz * qEz);
            float qViewDot = qEyeDist > 1e-4f ? (fx * qEx + fy * qEy + fz * qEz) / qEyeDist : 1f;
            float bestDot = Math.Max(viewDot, qViewDot);
            if (bestDot < MinViewDot && !(distEye < 0.75f && bestDot >= 0f)) return false;

            float cbx = bx - cx, cby = by - cy, cbz = bz - cz;
            float curReachDist = (float)Math.Sqrt(cbx * cbx + cby * cby + cbz * cbz);
            if (curReachDist > 1.05f)
            {
                float recedeDot = (vx * cbx + vy * cby + vz * cbz) / (speed * curReachDist);
                if (recedeDot > 0.65f) return false;
            }

            score = (1f - Math.Max(0f, bestDot)) * 2.0f + reachDist * 0.65f;
            return true;
        }

        /// <summary>
        /// Checks if a flying item is approaching within the forward reach-telegraph cone so the avatar
        /// can stretch a hand out before the item arrives in catch range.
        /// </summary>
        public static bool IsApproachingReach(
            float ex, float ey, float ez,
            float fx, float fy, float fz,
            float bx, float by, float bz,
            float vx, float vy, float vz,
            out float eyeDist)
        {
            eyeDist = float.PositiveInfinity;
            if (!Finite(ex) || !Finite(ey) || !Finite(ez) ||
                !Finite(fx) || !Finite(fy) || !Finite(fz) ||
                !Finite(bx) || !Finite(by) || !Finite(bz) ||
                !Finite(vx) || !Finite(vy) || !Finite(vz))
                return false;

            float fLenSq = fx * fx + fy * fy + fz * fz;
            if (fLenSq < 1e-6f) return false;
            float invF = 1f / (float)Math.Sqrt(fLenSq);
            fx *= invF; fy *= invF; fz *= invF;

            float speedSq = vx * vx + vy * vy + vz * vz;
            if (speedSq < MinSpeedMps * MinSpeedMps || speedSq > MaxSpeedMps * MaxSpeedMps) return false;
            float speed = (float)Math.Sqrt(speedSq);

            float dx = bx - ex, dy = by - ey, dz = bz - ez;
            eyeDist = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (eyeDist <= 0.1f || eyeDist > ApproachNotifyDistance) return false;

            float viewDot = (fx * dx + fy * dy + fz * dz) / eyeDist;
            if (viewDot < MinViewDot) return false;

            float approachDot = -(vx * dx + vy * dy + vz * dz) / (speed * eyeDist);
            return approachDot > 0.2f;
        }

        /// <summary>
        /// Clamps a caught <c>big</c> item's pointer-local coordinates into a comfortable carry range
        /// before <c>GoPointer.PickUpItem</c> records <c>bigItemLocalPos</c> and <c>decolLocalPos</c>.
        /// </summary>
        public static void ClampBigCatchLocalOffset(
            float lx, float ly, float lz, float holdDistance,
            out float cx, out float cy, out float cz)
        {
            float dist = Finite(holdDistance) && holdDistance > 0f ? holdDistance : 1.15f;
            float minZ = Math.Max(0.95f, dist * 0.85f);
            float maxZ = Math.Max(1.60f, dist * 1.15f);
            cx = Finite(lx) ? Clamp(lx, -0.35f, 0.35f) : 0f;
            cy = Finite(ly) ? Clamp(ly, -0.45f, 0.20f) : 0f;
            cz = Finite(lz) ? Clamp(lz, minZ, maxZ) : minZ;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

        private static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
    }
}
