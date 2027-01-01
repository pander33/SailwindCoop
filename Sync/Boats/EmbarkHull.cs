using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Finds the hull frame of one ship, which is the parent of its embark collider. A modded hull can carry a
    /// second collider for the player (Veil Piercer and Sh'ba do). Colliders with different parents prove no frame.
    /// </summary>
    internal static class EmbarkHull
    {
        internal static Transform Of(Component body)
        {
            if (body == null) return null;
            BoatEmbarkCollider[] cols = body.GetComponentsInChildren<BoatEmbarkCollider>(true);
            Transform hull = null;
            for (int i = 0; i < cols.Length; i++)
            {
                Transform parent = cols[i].transform.parent;
                if (parent == null || (hull != null && parent != hull)) return null;
                hull = parent;
            }
            return hull;
        }
    }
}
