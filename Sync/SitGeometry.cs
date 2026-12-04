using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# sitting posture and placement math shared by <see cref="PlayerSit"/>,
    /// <see cref="PlayerSync"/>, and <c>RuntimeSmoke</c>.
    /// </summary>
    public static class SitGeometry
    {
        public const float SeatedEyeDeck = 0.72f;
        public const float SeatedEyeLedge = 0.76f;
        public const float PelvisClearance = 0.11f;
        public const float LeanRailStandoff = 0.34f;
        public const float LeanBackStandoff = 0.28f;
        public const int SeatMask = -604165;
        public const int PhysicsSeatMask = SeatMask | (1 << 2);
        public const float CrossFrameOcclusionSlack = 0.08f;

        public enum LeanMode : byte
        {
            None = 0,
            Back = 1,
            Rail = 2,
        }

        /// <summary>
        /// Chooses rail lean (facing outward over a railing/bulwark) vs back lean (resting against a wall,
        /// cabin side, or mast), or <see cref="LeanMode.None"/> if no vertical support is suitable.
        /// </summary>
        public static LeanMode ChooseLeanMode(
            float hitRelY,
            float normalDotUp,
            bool dropBeyond,
            bool wallAboveRail,
            out bool flipToBack)
        {
            if (float.IsNaN(hitRelY) || float.IsInfinity(hitRelY) ||
                hitRelY < 0.35f || hitRelY > 2.20f || Math.Abs(normalDotUp) > 0.45f)
            {
                flipToBack = false;
                return LeanMode.None;
            }

            if (hitRelY <= 1.25f && dropBeyond && !wallAboveRail)
            {
                flipToBack = false;
                return LeanMode.Rail;
            }

            flipToBack = true;
            return LeanMode.Back;
        }

        /// <summary>Computes eye height offset while leaning (subtle posture dip below standing).</summary>
        public static float ComputeLeanHeadHeight(float initialHeight, LeanMode mode)
        {
            float drop = mode == LeanMode.Rail ? 0.09f : 0.05f;
            return Math.Max(-0.25f, initialHeight - drop);
        }

        /// <summary>Maps Sailwind <c>PlayerNeeds.alcohol</c> (0..100) into normalized sway factor 0..1.</summary>
        public static float NormalizeDrunkFactor(byte alcohol)
        {
            return alcohol <= 10 ? 0f : Math.Min(1f, (alcohol - 10f) / 80f);
        }

        /// <summary>
        /// Computes 0..1 intensity of cold breath vapor from night chill, latitude, storm rain, and
        /// recent ocean swim; returns 0 when standing near a lit stove.
        /// </summary>
        public static float ComputeColdBreathFactor(
            float nightFactor,
            float rainIntensity,
            float latitudeZ,
            float wetFactor,
            bool nearHeatSource)
        {
            if (nearHeatSource) return 0f;
            float n = Clamp01(nightFactor);
            float r = float.IsNaN(rainIntensity) || float.IsInfinity(rainIntensity) ? 0f : Math.Max(0f, rainIntensity);
            float w = Clamp01(wetFactor);

            float rainChill = InverseLerp(4.0f, 8.5f, r) * 0.85f;
            float nightChill = 0f;
            if (n > 0.45f)
            {
                float nightScale = (n - 0.45f) / 0.55f;
                float latChill = float.IsNaN(latitudeZ) || float.IsInfinity(latitudeZ)
                    ? 0f : InverseLerp(26f, 36f, latitudeZ);
                float wetChill = w * 0.65f;
                float drizzleChill = InverseLerp(1.0f, 4.5f, r) * 0.50f;
                nightChill = nightScale * Math.Max(latChill, Math.Max(wetChill, drizzleChill));
            }
            return Clamp01(Math.Max(rainChill, nightChill));
        }

        private static float Clamp01(float v)
            => float.IsNaN(v) ? 0f : (v < 0f ? 0f : (v > 1f ? 1f : v));

        private static float InverseLerp(float a, float b, float v)
            => b <= a ? 0f : Clamp01((v - a) / (b - a));

        /// <summary>
        /// Chooses whether the seated avatar faces the player's look direction or turns 180 degrees
        /// away from a ledge wall/backrest, and whether the seat is a raised bench/ledge vs flat deck.
        /// </summary>
        public static void ChooseSeatFacing(
            bool dropForward,
            bool dropBack,
            bool wallForward,
            bool wallBack,
            out bool flipToBack,
            out bool onLedge)
        {
            if (dropForward && !wallForward && !dropBack)
            {
                flipToBack = false;
                onLedge = true;
            }
            else if (dropBack && !wallBack && (!dropForward || wallForward))
            {
                flipToBack = true;
                onLedge = true;
            }
            else if (dropForward && dropBack)
            {
                onLedge = true;
                flipToBack = wallForward && !wallBack;
            }
            else
            {
                onLedge = false;
                flipToBack = wallForward && !wallBack;
            }
        }

        /// <summary>
        /// Computes <c>PlayerCrouching.currentHeadHeight</c> for full seated eye level relative
        /// to <c>Refs.charController</c>, always safely below standing <paramref name="initialHeight"/>.
        /// </summary>
        public static float ComputeSeatedHeadHeight(float initialHeight, float feetOffset, bool onLedge)
        {
            float eyeAboveSeat = onLedge ? SeatedEyeLedge : SeatedEyeDeck;
            float safeFeet = feetOffset > 0.25f && feetOffset < 1.5f ? feetOffset : 0.6f;
            float bySeat = eyeAboveSeat - safeFeet;
            float byStanding = initialHeight - 0.62f;
            float minHeight = -0.6f;
            float maxHeight = initialHeight - 0.45f;
            if (maxHeight < minHeight) maxHeight = minHeight;
            return Math.Max(minHeight, Math.Min(maxHeight, Math.Min(bySeat, byStanding)));
        }

        /// <summary>
        /// Evaluates whether a non-item physics collider can act as a seat, floor, wall, or headroom obstacle.
        /// <c>DockPushCol</c> (<c>GoPointerButton</c>) sits directly on dock colliders and flips their layer to
        /// <c>Ignore Raycast</c> (2) while the player is ashore, so dock surfaces and their static child colliders
        /// remain valid unless another <c>GoPointerButton</c> sits on the collider chain.
        /// </summary>
        public static bool IsValidNonItemSurface(
            int layer,
            bool hasNonDockButton,
            bool hasDockPushCol,
            bool onBoat,
            bool inBoatWalkCol,
            bool isBoatTagged)
        {
            if (hasNonDockButton) return false;
            if (layer == 2 && !hasDockPushCol) return false;
            if (onBoat) return inBoatWalkCol;
            return layer != 8 && !isBoatTagged;
        }

        /// <summary>
        /// Selects the closest valid gaze seat across candidate frames (index 0 = current frame) that is not
        /// occluded by a closer solid obstacle in another frame. Ties favor the lower index (current frame).
        /// Returns -1 when no unoccluded seat candidate exists.
        /// </summary>
        public static int ChooseBestCrossFrameCandidate(
            int count,
            bool[] hasSeat,
            float[] seatLookDist,
            float[] blockerDist)
        {
            if (count <= 0 || hasSeat == null || seatLookDist == null || blockerDist == null)
                return -1;
            int n = Math.Min(count, Math.Min(hasSeat.Length, Math.Min(seatLookDist.Length, blockerDist.Length)));
            int bestIdx = -1;
            float bestDist = float.PositiveInfinity;

            for (int i = 0; i < n; i++)
            {
                if (!hasSeat[i]) continue;
                float d = seatLookDist[i];
                if (float.IsNaN(d) || float.IsInfinity(d) || d <= 0f) continue;

                bool occluded = false;
                for (int j = 0; j < n; j++)
                {
                    if (j == i) continue;
                    float bd = blockerDist[j];
                    if (!float.IsNaN(bd) && !float.IsInfinity(bd) && bd > 0f && bd + CrossFrameOcclusionSlack < d)
                    {
                        occluded = true;
                        break;
                    }
                }
                if (occluded) continue;

                if (bestIdx < 0 || d < bestDist - 1e-4f)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        /// <summary>
        /// Ranks safe stand-up return spots: prefers broader flat floor support (wide deck/dock over narrow
        /// gunwale/railing) and breaks equal-support ties by smaller vertical step from the seat.
        /// </summary>
        public static bool IsBetterStandReturn(
            int supportCount,
            float absRelY,
            int bestSupportCount,
            float bestAbsRelY)
        {
            if (bestSupportCount < 0) return true;
            if (supportCount != bestSupportCount) return supportCount > bestSupportCount;
            return absRelY < bestAbsRelY - 1e-4f;
        }

        /// <summary>
        /// Computes vertical drop from standing pivot to seated pelvis resting on the seat surface.
        /// </summary>
        public static float ComputeSitDrop(float hipHeight)
        {
            if (float.IsNaN(hipHeight) || float.IsInfinity(hipHeight) || hipHeight <= 0.35f)
                return 0.78f;
            return Math.Max(0.35f, Math.Min(1.2f, hipHeight - PelvisClearance));
        }
    }
}
