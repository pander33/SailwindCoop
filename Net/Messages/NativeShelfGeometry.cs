using System;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Same-prefab spawners on the 1.0.2 map are as close as 2.1 cm vertically.
    // Far islands need more horizontal tolerance due to float origin shifts.
    internal static class NativeShelfGeometry
    {
        // Scope of the legacy visual replay, not the stricter catalogue
        // witness for a quote or checkout.
        internal const float LegacyShelfPositionTolerance = 0.15f;

        // Include the strict catalogue witness's possible placement drift,
        // not just the replay radius around an exact live object.
        internal const float LegacyNoticeCatalogueReach = LegacyShelfPositionTolerance + 0.05f;

        internal static bool MayAffectLegacyShelf(Vector3 notice, Vector3 anchor) =>
            (notice - anchor).sqrMagnitude <= LegacyNoticeCatalogueReach * LegacyNoticeCatalogueReach;

        internal static bool Same(Vector3 a, Vector3 b)
        {
            var d = a - b;
            return Math.Abs(d.y) < 0.009f && d.x * d.x + d.z * d.z < 0.04f * 0.04f;
        }
    }
}
