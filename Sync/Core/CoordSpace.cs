using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Converts between Unity world positions and stable real-space coordinates. Each peer recenters its own
    /// floating origin, so the same world location can have different <c>Transform.position</c> values.
    /// Convert world-space network positions on send and receive. Floating-origin shifts only translate
    /// the world, so rotations require no adjustment.
    /// </summary>
    public static class CoordSpace
    {
        public static bool Ready => FloatingOriginManager.instance != null;

        /// <summary>Local (shifting) world position -> stable real position (wire space).</summary>
        public static Vector3 LocalToReal(Vector3 localPos)
        {
            var m = FloatingOriginManager.instance;
            return m != null ? m.ShiftingPosToRealPos(localPos) : localPos;
        }

        /// <summary>Stable real position (wire space) -> local (shifting) world position.</summary>
        public static Vector3 RealToLocal(Vector3 realPos)
        {
            var m = FloatingOriginManager.instance;
            return m != null ? m.RealPosToShiftingPos(realPos) : realPos;
        }

        /// <summary>True while the origin is mid-shift this frame; treat fresh samples with care.</summary>
        public static bool ShiftingThisFrame => FloatingOriginManager.ShiftingThisFrame;
    }
}
