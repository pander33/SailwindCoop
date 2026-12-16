using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The boat the game has embarked the local player on, read from the state <c>PlayerEmbark</c>
    /// itself writes: <c>GameState.currentBoat</c> (hull) and the controller's parent (that hull's walk
    /// collider). <c>PlayerEmbarkerNew.currentBoat</c> / <c>debugOutCurrentBoat</c> are not used: the
    /// game overwrites them whenever the observer touches the embark trigger of any boat passing by,
    /// while the player stays on their own deck. Do not "repair" that field either: stepping from one
    /// boat onto another relies on it naming the next boat while the player is still on the first.
    /// </summary>
    internal static class LocalEmbark
    {
        private static int _frame = -1;
        private static Transform _world, _walk, _ctrlParent, _hull;
        private static bool _ok;

        /// <summary>Hull and walk collider of the boat the local player is embarked on.</summary>
        public static bool TryGetFrame(out Transform world, out Transform walk)
        {
            CharacterController cc = Refs.charController;
            return TryGetFrame(cc != null ? cc.transform : null, out world, out walk);
        }

        public static bool TryGetFrame(Transform ctrl, out Transform world, out Transform walk)
        {
            world = null;
            walk = null;
            Transform hull = GameState.currentBoat;
            Transform parent = ctrl != null ? ctrl.parent : null;
            if (hull == null || parent == null) return false;

            if (_frame == Time.frameCount && _hull == hull && _ctrlParent == parent)
            {
                if (_ok) { world = _world; walk = _walk; }
                return _ok;
            }

            _frame = Time.frameCount;
            _hull = hull;
            _ctrlParent = parent;
            _ok = WalkBelongsTo(hull, parent);
            _world = _ok ? hull : null;
            _walk = _ok ? parent : null;
            world = _world;
            walk = _walk;
            return _ok;
        }

        /// <summary>The embarked hull, or null.</summary>
        public static Transform Hull()
        {
            return TryGetFrame(out Transform world, out _) ? world : null;
        }

        private static bool WalkBelongsTo(Transform hull, Transform walk)
        {
            foreach (BoatEmbarkCollider col in hull.GetComponentsInChildren<BoatEmbarkCollider>(true))
                if (col != null && col.transform.parent == hull && col.walkCollider == walk)
                    return true;
            return false;
        }
    }
}
