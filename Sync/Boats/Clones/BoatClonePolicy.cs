using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure, Unity-free slot allocation, generation, and showcase-conflict policy for
    /// dynamically cloned hulls (&gt;= 10000, stride 10). Tested directly in RuntimeSmoke
    /// without UnityEngine or scene objects.
    /// </summary>
    public static class BoatClonePolicy
    {
        public const int FirstClonedSceneIndex = Net.BoatSlots.CloneStart;
        public const int ClonedSceneStride = Net.BoatSlots.Stride;
        public const int AnchorSlotOffset = 9;
        public const int OverflowChildSlotStart = 70000;
        public const float DefaultShowcaseConflictRadiusMeters = 7.0f;

        public static bool IsClonedSceneIndex(int sceneIndex)
            => sceneIndex >= FirstClonedSceneIndex;

        public static bool IsValidClonedSceneIndex(int sceneIndex)
            => sceneIndex >= FirstClonedSceneIndex &&
               sceneIndex <= ushort.MaxValue - AnchorSlotOffset &&
               ((sceneIndex - FirstClonedSceneIndex) % ClonedSceneStride) == 0;

        // Keep old decks on the opposite side of the template. Neither group can
        // overlap the original walk collider at ordinal zero.
        internal static int WalkColliderOrdinal(int scene) => scene >= FirstClonedSceneIndex
            ? 1 + (scene - FirstClonedSceneIndex) / ClonedSceneStride
            : -1 - (scene - Net.BoatSlots.LegacyStart) / ClonedSceneStride;

        public static int ComputeAnchorSlotIndex(int cloneSceneIndex)
        {
            if (cloneSceneIndex < Net.BoatSlots.LegacyStart)
                throw new ArgumentOutOfRangeException(nameof(cloneSceneIndex), "Expected a current or legacy clone slot");
            return cloneSceneIndex + AnchorSlotOffset;
        }

        public static void ComputeChildSlotRange(int cloneSceneIndex, out int firstChildSlot, out int lastChildSlot)
        {
            if (cloneSceneIndex < Net.BoatSlots.LegacyStart)
                throw new ArgumentOutOfRangeException(nameof(cloneSceneIndex), "Expected a current or legacy clone slot");
            firstChildSlot = cloneSceneIndex + 1;
            lastChildSlot = cloneSceneIndex + AnchorSlotOffset - 1;
        }

        // Index zero belongs to the inactive prototype. Only the anchor can claim +9.
        internal static int AttachmentSlot(int root, int offset, bool anchor, Func<int, bool> occupied, ref int overflow)
        {
            if (root == 0) return 0;
            if (anchor) offset = AnchorSlotOffset;
            if ((anchor || (offset > 0 && offset < AnchorSlotOffset)) && !occupied(root + offset))
                return root + offset;
            while (occupied(overflow)) overflow++;
            return overflow++;
        }

        public static bool ShouldReapplyGeneration(uint appliedGeneration, uint incomingGeneration)
            => incomingGeneration == 0u || incomingGeneration != appliedGeneration;

        public static bool IsShowcaseConflictHorizontal(
            float ax,
            float az,
            float bx,
            float bz,
            float conflictRadiusMeters = DefaultShowcaseConflictRadiusMeters)
        {
            if (float.IsNaN(ax) || float.IsNaN(az) || float.IsNaN(bx) || float.IsNaN(bz) ||
                float.IsInfinity(ax) || float.IsInfinity(az) || float.IsInfinity(bx) || float.IsInfinity(bz))
                return false;
            float r = conflictRadiusMeters > 0f ? conflictRadiusMeters : DefaultShowcaseConflictRadiusMeters;
            float dx = ax - bx;
            float dz = az - bz;
            return (dx * dx + dz * dz) <= (r * r);
        }
    }
}
