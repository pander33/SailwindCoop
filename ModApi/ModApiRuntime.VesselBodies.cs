using System.Collections.Generic;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        private static readonly ModVesselBodyWatches<Transform> VesselBodyWatches = new ModVesselBodyWatches<Transform>();
        private static readonly Dictionary<ushort, ModVesselBodyWatches<Transform>.Body> VisibleVessels =
            new Dictionary<ushort, ModVesselBodyWatches<Transform>.Body>();
        private static int _observedBoatEpoch;
        private static float _nextBodyRefresh;
        private static bool _refreshingBodies;

        // A manifest can precede its local body. The horizon switch can also hide a hull
        // without changing BoatLocator.SetEpoch. Share one pass over local hulls across all mods.
        private static void TickVesselBodies(float now)
        {
            if (_refreshingBodies || !IsInSession) return;
            if (!VesselBodyWatches.NeedsSnapshot && _observedBoatEpoch == BoatLocator.SetEpoch &&
                now < _nextBodyRefresh) return;

            _refreshingBodies = true;
            try
            {
                _nextBodyRefresh = now + 0.5f;
                CollectActiveVesselBodies();
                VesselBodyWatches.Reconcile(VisibleVessels);
            }
            finally
            {
                VisibleVessels.Clear();
                _refreshingBodies = false;
            }
        }

        // Keep native Unity calls outside the SDK dispatch path when no game world is present.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void CollectActiveVesselBodies()
        {
            var hulls = BoatLocator.FindAllBoats();
            _observedBoatEpoch = BoatLocator.SetEpoch;
            for (int i = 0; i < hulls.Count; i++)
            {
                Transform hull = hulls[i];
                if (hull == null || !hull.gameObject.activeInHierarchy) continue;
                ushort slot = BoatLocator.IndexOf(hull);
                if (BoatLocator.FindByIndex(slot) != hull ||
                    !TryGetVesselInfo(slot, out var vessel, out int prefab, out bool clone)) continue;
                Transform body = ResolveManifestBody(slot, prefab, clone, hull);
                if (body == null) continue;
                VisibleVessels[slot] = new ModVesselBodyWatches<Transform>.Body(
                    vessel, prefab, clone, body);
            }
        }

        internal static Transform ResolveManifestBody(ushort slot, int prefab, bool clone, Transform hull)
        {
            if (hull == null) return null;
            // A reused slot can still contain the previous clone, even in the native scene range.
            if (clone && !DynamicBoatCloneManager.IsLoadedTemplate(slot, prefab, hull)) return null;
            if (!clone && slot >= Net.BoatSlots.LegacyStart &&
                DynamicBoatCloneManager.OwnsRoot(slot, DynamicBoatCloneManager.RegisteredObject(slot))) return null;
            var rb = BoatSync.FindBody(hull);
            return rb != null ? rb.transform : hull;
        }
    }
}
