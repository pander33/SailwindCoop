using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure, Unity-free slot allocation, generation, and showcase-conflict policy for
    /// dynamically cloned hulls (&gt;= 1000, stride 10). Tested directly in RuntimeSmoke
    /// without UnityEngine or scene objects.
    /// </summary>
    public static class BoatClonePolicy
    {
        public const int FirstClonedSceneIndex = 1000;
        public const int ClonedSceneStride = 10;
        public const int AnchorSlotOffset = 9;
        public const int OverflowChildSlotStart = 70000;
        public const float DefaultShowcaseConflictRadiusMeters = 7.0f;

        public static bool IsClonedSceneIndex(int sceneIndex)
            => sceneIndex >= FirstClonedSceneIndex;

        public static bool IsValidClonedSceneIndex(int sceneIndex)
            => sceneIndex >= FirstClonedSceneIndex &&
               sceneIndex <= ushort.MaxValue - AnchorSlotOffset &&
               ((sceneIndex - FirstClonedSceneIndex) % ClonedSceneStride) == 0;

        public static int ComputeAnchorSlotIndex(int cloneSceneIndex)
        {
            if (!IsClonedSceneIndex(cloneSceneIndex))
                throw new ArgumentOutOfRangeException(nameof(cloneSceneIndex), "Expected cloned scene index >= " + FirstClonedSceneIndex);
            return cloneSceneIndex + AnchorSlotOffset;
        }

        public static void ComputeChildSlotRange(int cloneSceneIndex, out int firstChildSlot, out int lastChildSlot)
        {
            if (!IsClonedSceneIndex(cloneSceneIndex))
                throw new ArgumentOutOfRangeException(nameof(cloneSceneIndex), "Expected cloned scene index >= " + FirstClonedSceneIndex);
            firstChildSlot = cloneSceneIndex + 1;
            lastChildSlot = cloneSceneIndex + AnchorSlotOffset - 1;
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
