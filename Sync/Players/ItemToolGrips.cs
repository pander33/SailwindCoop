using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Presentation only. These points are evaluated on the native meshes/markers
    // after their last local/replicated motion, without driving any item transform.
    internal static class ItemToolGrips
    {
        private static readonly AccessTools.FieldRef<ShipItemFishingRod, Transform> RodSpinner = FindSpinner();

        private static AccessTools.FieldRef<ShipItemFishingRod, Transform> FindSpinner()
        {
            try { return AccessTools.FieldRefAccess<ShipItemFishingRod, Transform>("spinner"); }
            catch { return null; }
        }

        public static bool TryOar(ShipItemOar oar, out Vector3 right, out Vector3 left)
        {
            right = left = Vector3.zero;
            if (oar == null || oar.waterPos == null) return false;
            // Prefab 168: stock oar mesh runs from local Y -1.467 (blade) to +.816
            // (handle); waterPos is the rendered mesh's carrier during the stroke.
            Transform shaft = oar.waterPos;
            right = shaft.TransformPoint(new Vector3(0f, .46f, 0f));
            left = shaft.TransformPoint(new Vector3(0f, .16f, 0f));
            return true;
        }

        public static bool TryRodHandle(ShipItemFishingRod rod, out Vector3 hand)
        {
            hand = Vector3.zero;
            Transform spinner = rod != null && RodSpinner != null ? RodSpinner(rod) : null;
            Transform rotator = spinner != null && spinner.parent != null ? spinner.parent.parent : null;
            if (rotator == null || rotator.parent != rod.transform || rotator.name != "rod rotator") return false;
            // Prefab 95: measured grip along the shaft near root (.304, -.45, -.67),
            // expressed in rodRotator space so the hand follows a fish pulling the rod.
            hand = rotator.TransformPoint(new Vector3(0f, -.46f, -.24f));
            return true;
        }

        public static bool TryRodCrank(ShipItemFishingRod rod, out Vector3 hand)
        {
            hand = Vector3.zero;
            Transform spinner = rod != null && RodSpinner != null ? RodSpinner(rod) : null;
            if (spinner == null) return false;
            // Off-axis point on the small reel handle, carried by native spinner rotation.
            hand = spinner.TransformPoint(new Vector3(-.06f, .023f, .057f));
            return true;
        }
    }
}
