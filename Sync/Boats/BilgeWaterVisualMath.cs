using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# bilge water visual level, scale, visibility, and hinge-anchor alignment math
    /// matching <c>BoatDamageWater.UpdateLevel()</c>, shared with <c>RuntimeSmoke</c>.
    /// </summary>
    public static class BilgeWaterVisualMath
    {
        public const float VisibleThreshold = 0.02f;

        /// <summary>Computes the effective fill level used by <c>BoatDamageWater.UpdateLevel</c>.</summary>
        public static float EffectiveLevel(float waterLevel, bool sunk, float sunkTime)
        {
            float w = IsFinite(waterLevel) ? waterLevel : 0f;
            if (!sunk) return w;
            float s = IsFinite(sunkTime) ? sunkTime : 0f;
            float diff = w - s;
            return IsFinite(diff) ? diff : 0f;
        }

        /// <summary>Computes the local Y coordinate of <c>joint.connectedAnchor</c> from the cached initial anchor.</summary>
        public static float ConnectedAnchorY(float anchorY, float heightRange, float effectiveLevel)
        {
            float a = IsFinite(anchorY) ? anchorY : 0f;
            if (!IsFinite(heightRange)) return a;
            if (!IsFinite(effectiveLevel)) return a - heightRange;
            float y = a - heightRange + heightRange * effectiveLevel;
            return IsFinite(y) ? y : a - heightRange;
        }

        /// <summary>Computes the clamped quadratic interpolation factor <c>t = 1 - (1 - Clamp01(level))^2</c>.</summary>
        public static float ScaleFactor(float effectiveLevel)
        {
            float clamped = Clamp01(effectiveLevel);
            float inv = 1f - clamped;
            return Clamp01(1f - inv * inv);
        }

        /// <summary>Computes <c>BoatDamageWater.transform.localScale</c> matching <c>Mathf.Lerp</c> clamping.</summary>
        public static void ComputeLocalScale(
            float effectiveLevel,
            float minScale,
            float minScaleY,
            out float scaleX,
            out float scaleY,
            out float scaleZ)
        {
            float t = ScaleFactor(effectiveLevel);
            scaleX = minScale + (1f - minScale) * t;
            scaleY = minScaleY + (1f - minScaleY) * t;
            scaleZ = 1f;
        }

        /// <summary>Returns whether the bilge water mesh renderer should be enabled.</summary>
        public static bool IsRendererEnabled(float effectiveLevel)
            => effectiveLevel > VisibleThreshold;

        /// <summary>
        /// Computes the world position for <c>BoatDamageWater.transform</c> so its transformed
        /// <c>joint.anchor</c> meets <c>joint.connectedAnchor</c> in world space.
        /// </summary>
        public static void AlignedWorldPosition(
            float connectedWorldX,
            float connectedWorldY,
            float connectedWorldZ,
            float waterWorldX,
            float waterWorldY,
            float waterWorldZ,
            float jointAnchorWorldX,
            float jointAnchorWorldY,
            float jointAnchorWorldZ,
            out float desiredWorldX,
            out float desiredWorldY,
            out float desiredWorldZ)
        {
            desiredWorldX = connectedWorldX - (jointAnchorWorldX - waterWorldX);
            desiredWorldY = connectedWorldY - (jointAnchorWorldY - waterWorldY);
            desiredWorldZ = connectedWorldZ - (jointAnchorWorldZ - waterWorldZ);
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static float Clamp01(float v)
            => float.IsNaN(v) || v <= 0f ? 0f : (v >= 1f ? 1f : v);
    }
}
