using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Finds the horizon that drives one hull. The game reads the hull's Rigidbody from the horizon's
    /// PARENT and its performance switcher turns that parent off. A modded ship can carry a stray second
    /// horizon on the body root itself (Veil Piercer 1.3.0 does), and the parent of that one is the whole world.
    /// </summary>
    internal static class HullHorizon
    {
        internal static BoatHorizon Of(Component body)
        {
            if (body == null) return null;
            // Every stock hull ends here. Scanning a whole ship each frame for a second horizon is not free.
            BoatHorizon first = body.GetComponentInChildren<BoatHorizon>(true);
            if (first == null || Drives(first)) return first;
            BoatHorizon[] all = body.GetComponentsInChildren<BoatHorizon>(true);
            for (int i = 0; i < all.Length; i++)
                if (Drives(all[i])) return all[i];
            return first;
        }

        /// <summary>True when the horizon sits under a hull body, so hiding its parent hides only that hull.</summary>
        internal static bool Drives(BoatHorizon horizon)
            => horizon != null && horizon.transform.parent != null &&
               horizon.transform.parent.GetComponent<Rigidbody>() != null;
    }
}
