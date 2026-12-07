using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# geometry and acoustic curves for <c>WorldAudioOcclusion</c>, shared with <c>RuntimeSmoke</c>.
    /// Models muffling through buildings, walls, decks, and closed hatches/doors without ever muting sound to zero.
    /// </summary>
    public static class AudioOcclusionMath
    {
        public const float MinCutoffHz = 750f;
        public const float MaxCutoffHz = 22000f;
        public const float MinVolumeGain = 0.45f;
        public const float MidOcclusion = 0.80f;
        public const float MidVolumeGain = 0.58f;
        public const float BypassThreshold = 0.02f;

        public const float MinStructuralExtent = 0.45f;
        public const float MinDoorExtent = 0.24f;
        public const float BarrierClusterDistance = 0.60f;
        public const float EndpointInsetMeters = 0.14f;
        public const float OffsetStepStartInsetMeters = 0.06f;
        public const float MinCheckDistance = 0.65f;
        public const float LateralOffsetMeters = 0.55f;
        public const float UpperOffsetMeters = 0.50f;

        public const float SmoothResponseSec = 0.18f;
        public const float PollIntervalSec = 0.10f;
        public const float ShoutOcclusionScale = 0.85f;

        public static float Clamp01(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f) return 0f;
            return value >= 1f ? 1f : value;
        }

        /// <summary>
        /// Distinguishes broad structural surfaces (walls, floors, decks, roofs, doors, hatch covers)
        /// from narrow posts, beams, stanchions, railings, and steps by sorting dimensions <c>d1 &lt;= d2 &lt;= d3</c>
        /// and requiring at least two dimensions to reach <see cref="MinStructuralExtent"/>.
        /// </summary>
        public static bool IsLargeEnoughStructure(float sizeX, float sizeY, float sizeZ, float minExtent = MinStructuralExtent)
        {
            if (float.IsNaN(sizeX) || float.IsInfinity(sizeX) ||
                float.IsNaN(sizeY) || float.IsInfinity(sizeY) ||
                float.IsNaN(sizeZ) || float.IsInfinity(sizeZ) ||
                float.IsNaN(minExtent) || float.IsInfinity(minExtent))
                return false;

            float threshold = minExtent > 0.01f ? minExtent : MinStructuralExtent;
            float a = Math.Abs(sizeX);
            float b = Math.Abs(sizeY);
            float c = Math.Abs(sizeZ);

            if (a > b) { float t = a; a = b; b = t; }
            if (b > c) { float t = b; b = c; c = t; }
            if (a > b) { float t = a; a = b; b = t; }

            return b >= threshold;
        }

        public static bool IsDoorOrHatchName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("frame", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("post", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("jamb", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("handle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("knob", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("hinge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("trim", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            if (name.IndexOf("trapdoor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("gunport", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            int hatchFrom = 0;
            while (hatchFrom < name.Length)
            {
                int hIdx = name.IndexOf("hatch", hatchFrom, StringComparison.OrdinalIgnoreCase);
                if (hIdx < 0) break;
                if (hIdx == 0 || (name[hIdx - 1] != 't' && name[hIdx - 1] != 'T'))
                    return true;
                hatchFrom = hIdx + 5;
            }

            int searchFrom = 0;
            while (searchFrom < name.Length)
            {
                int idx = name.IndexOf("door", searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) break;
                if (!IsIndoorOrOutdoorPrefix(name, idx))
                    return true;
                searchFrom = idx + 4;
            }
            return false;
        }

        private static bool IsIndoorOrOutdoorPrefix(string name, int doorIdx)
        {
            if (doorIdx > 0 && char.IsUpper(name[doorIdx]) && char.IsLower(name[doorIdx - 1]))
                return false;

            if (doorIdx >= 2 &&
                (name[doorIdx - 2] == 'i' || name[doorIdx - 2] == 'I') &&
                (name[doorIdx - 1] == 'n' || name[doorIdx - 1] == 'N'))
            {
                int start = doorIdx - 2;
                if (start == 0 || !char.IsLetter(name[start - 1]) ||
                    (char.IsUpper(name[start]) && char.IsLower(name[start - 1])))
                    return true;
            }

            if (doorIdx >= 3 &&
                (name[doorIdx - 3] == 'o' || name[doorIdx - 3] == 'O') &&
                (name[doorIdx - 2] == 'u' || name[doorIdx - 2] == 'U') &&
                (name[doorIdx - 1] == 't' || name[doorIdx - 1] == 'T'))
            {
                int start = doorIdx - 3;
                if (start == 0 || !char.IsLetter(name[start - 1]) ||
                    (char.IsUpper(name[start]) && char.IsLower(name[start - 1])))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Sorts hit distances along a segment in-place and merges front/back faces within
        /// <paramref name="clusterDistance"/> metres into a single structural barrier.
        /// </summary>
        public static int CountDistinctBarriers(float[] distances, int count, float clusterDistance = BarrierClusterDistance)
            => CountDistinctBarriers(null, distances, null, count, clusterDistance);

        /// <summary>
        /// Collapses entry/exit hits on the same convex collider (<c>convexIds[i] != 0</c>) so shallow grazing rays
        /// through a single slab never double-count, then sorts intervals in-place and merges faces within
        /// <paramref name="clusterDistance"/> metres without unbounded point chaining.
        /// </summary>
        public static int CountDistinctBarriers(
            int[] convexIds,
            float[] distances,
            float[] endDistances,
            int count,
            float clusterDistance = BarrierClusterDistance)
        {
            if (distances == null || count <= 0) return 0;
            int n = Math.Min(count, distances.Length);
            bool hasEnds = endDistances != null && endDistances.Length >= n;
            if (clusterDistance < 0.01f || float.IsNaN(clusterDistance) || float.IsInfinity(clusterDistance))
                clusterDistance = BarrierClusterDistance;

            int intervals = 0;
            for (int i = 0; i < n; i++)
            {
                float d = distances[i];
                if (float.IsNaN(d) || float.IsInfinity(d) || d < 0f) continue;
                int id = (convexIds != null && i < convexIds.Length) ? convexIds[i] : 0;

                if (id != 0 && hasEnds)
                {
                    int existing = -1;
                    for (int k = 0; k < intervals; k++)
                    {
                        if (convexIds[k] == id)
                        {
                            existing = k;
                            break;
                        }
                    }
                    if (existing >= 0)
                    {
                        if (d < distances[existing]) distances[existing] = d;
                        if (d > endDistances[existing]) endDistances[existing] = d;
                        continue;
                    }
                }

                if (convexIds != null && intervals < convexIds.Length)
                    convexIds[intervals] = id;
                distances[intervals] = d;
                if (hasEnds)
                    endDistances[intervals] = d;
                intervals++;
            }

            if (intervals == 0) return 0;

            bool hasIds = convexIds != null && convexIds.Length >= intervals;
            for (int i = 1; i < intervals; i++)
            {
                float s = distances[i];
                float e = hasEnds ? endDistances[i] : s;
                int cid = hasIds ? convexIds[i] : 0;
                int j = i - 1;
                while (j >= 0 && distances[j] > s)
                {
                    distances[j + 1] = distances[j];
                    if (hasEnds)
                        endDistances[j + 1] = endDistances[j];
                    if (hasIds)
                        convexIds[j + 1] = convexIds[j];
                    j--;
                }
                distances[j + 1] = s;
                if (hasEnds)
                    endDistances[j + 1] = e;
                if (hasIds)
                    convexIds[j + 1] = cid;
            }

            int barriers = 1;
            float solidEnd = hasEnds ? endDistances[0] : distances[0];
            float airBudget = clusterDistance;
            for (int i = 1; i < intervals; i++)
            {
                float s = distances[i];
                float e = hasEnds ? endDistances[i] : s;
                if (s <= solidEnd)
                {
                    if (e > solidEnd) solidEnd = e;
                }
                else
                {
                    float gap = s - solidEnd;
                    if (gap <= airBudget)
                    {
                        airBudget -= gap;
                        if (e > solidEnd) solidEnd = e;
                    }
                    else
                    {
                        barriers++;
                        solidEnd = e;
                        airBudget = clusterDistance;
                    }
                }
            }
            return barriers;
        }

        /// <summary>
        /// Evaluates target occlusion factor in <c>[0..1]</c> from the center ray and three aperture bypass probes.
        /// </summary>
        public static float EvaluateCascadeTarget(
            bool centerBlocked,
            bool leftBlocked,
            bool rightBlocked,
            bool upBlocked,
            int centerDistinctBarriers)
        {
            if (!centerBlocked) return 0f;
            if (!leftBlocked && !rightBlocked) return 0f;
            if (!upBlocked) return 0.20f;
            if (!leftBlocked || !rightBlocked) return 0.45f;
            return centerDistinctBarriers >= 2 ? 1.00f : MidOcclusion;
        }

        public static float AdvanceSmoothed(float current, float target, float dt, float responseSec = SmoothResponseSec)
        {
            float cur = Clamp01(current);
            float tgt = Clamp01(target);
            if (float.IsNaN(dt) || float.IsInfinity(dt) || dt <= 0f) return cur;
            if (float.IsNaN(responseSec) || float.IsInfinity(responseSec) || responseSec <= 0.001f) return tgt;

            float step = dt / responseSec;
            float diff = tgt - cur;
            if (Math.Abs(diff) <= step)
                return tgt < 0.0005f ? 0f : tgt;

            float next = cur + (diff > 0f ? step : -step);
            return next < 0.0005f && tgt == 0f ? 0f : Clamp01(next);
        }

        /// <summary>Logarithmic low-pass cutoff mapping <c>[0..1]</c> onto <c>22000 Hz .. 750 Hz</c>.</summary>
        public static float ComputeCutoffHz(float occlusion)
        {
            float occ = Clamp01(occlusion);
            if (occ <= 0f) return MaxCutoffHz;
            if (occ >= 1f) return MinCutoffHz;
            return (float)(MaxCutoffHz * Math.Pow(MinCutoffHz / (double)MaxCutoffHz, occ));
        }

        /// <summary>
        /// Soft amplitude attenuation mapping <c>[0..1]</c> onto <c>1.00 .. 0.45</c> (never blocks sound completely).
        /// </summary>
        public static float ComputeVolumeGain(float occlusion)
        {
            float occ = Clamp01(occlusion);
            if (occ <= 0f) return 1f;
            if (occ >= 1f) return MinVolumeGain;

            float gain;
            if (occ <= MidOcclusion)
            {
                gain = 1f - ((1f - MidVolumeGain) / MidOcclusion) * occ;
            }
            else
            {
                gain = MidVolumeGain - ((MidVolumeGain - MinVolumeGain) / (1f - MidOcclusion)) * (occ - MidOcclusion);
            }

            if (gain < MinVolumeGain) return MinVolumeGain;
            return gain > 1f ? 1f : gain;
        }

        public static float AdjustForVoice(float occlusion, bool shout)
        {
            float occ = Clamp01(occlusion);
            return shout ? occ * ShoutOcclusionScale : occ;
        }

        public static float StaggeredDelay(uint seed, float interval = PollIntervalSec)
        {
            if (float.IsNaN(interval) || float.IsInfinity(interval) || interval <= 0f) return 0f;
            uint hash = unchecked(seed * 2654435761u);
            return ((hash & 0xFFFFu) / 65536f) * interval;
        }
    }
}
