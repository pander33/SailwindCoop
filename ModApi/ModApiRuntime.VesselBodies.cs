using System;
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
        private static readonly Dictionary<ushort, ModVesselBodyWatches<Transform>.Body> BindingVesselBodies =
            new Dictionary<ushort, ModVesselBodyWatches<Transform>.Body>();
        private static readonly HashSet<Guid> SeenBindingVesselBodies = new HashSet<Guid>();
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
                // BindState must not depend on a mod subscribing to body-watch events.
                List<ushort> missing = null;
                foreach (var pair in BindingVesselBodies)
                    if (!VisibleVessels.ContainsKey(pair.Key))
                        (missing ?? (missing = new List<ushort>())).Add(pair.Key);
                if (missing != null)
                    foreach (ushort slot in missing) ForgetBindingVesselBody(slot);
                foreach (var pair in VisibleVessels) ObserveBindingVesselBody(pair.Key, pair.Value);
                VesselBodyWatches.Reconcile(VisibleVessels);
            }
            finally
            {
                VisibleVessels.Clear();
                _refreshingBodies = false;
            }
        }

        private static void ForgetBindingVesselBody(ushort slot)
        {
            if (!BindingVesselBodies.TryGetValue(slot, out var previous)) return;
            BindingVesselBodies.Remove(slot);
            ForEachBinding(bindings => bindings.OnVesselBodyUnloaded(ModStateKeyRef.Vessel(slot), previous.Vessel));
        }

        private static void ObserveBindingVesselBody(ushort slot, ModVesselBodyWatches<Transform>.Body body)
        {
            if (BindingVesselBodies.TryGetValue(slot, out var previous) && previous.Same(body)) return;
            ForgetBindingVesselBody(slot);
            BindingVesselBodies[slot] = body;
            bool replacement = !SeenBindingVesselBodies.Add(body.Vessel);
            ForEachBinding(bindings => bindings.OnVesselBodyLoaded(ModStateKeyRef.Vessel(slot), replacement));
        }

        // A body can change between half-second polls. Check just this vessel before
        // capturing a dirty binding, not the entire world or each mod's body watches.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void RefreshBindingVesselBody(ushort slot)
        {
            if (!IsInSession) return;
            Transform hull = BoatLocator.FindByIndex(slot);
            if (hull == null || !hull.gameObject.activeInHierarchy ||
                !TryGetVesselInfo(slot, out Guid vessel, out int prefab, out bool clone))
            {
                ForgetBindingVesselBody(slot);
                return;
            }
            Transform body = ResolveManifestBody(slot, prefab, clone, hull);
            if (body == null) { ForgetBindingVesselBody(slot); return; }
            ObserveBindingVesselBody(slot, new ModVesselBodyWatches<Transform>.Body(vessel, prefab, clone, body));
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
