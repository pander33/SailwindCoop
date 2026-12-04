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
