using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // A per-item witness, not a grant of authority: a missing/streamed-out hull is never shore.
        internal static bool TryGetSimulatedDeck(ShipItem item, out ushort boat)
        {
            boat = BoatLocator.NoBoat;
            var sync = Instance;
            if (sync == null || item == null || !SessionGateway.IsGameplayConnected() ||
                !GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                !sync._byItem.TryGetValue(item, out var entry) || entry.InstanceId <= 0 ||
                !sync._byInstanceId.TryGetValue(entry.InstanceId, out var registered) || !ReferenceEquals(entry, registered) ||
                !sync.IsCurrentItemEntry(entry) || !sync.HasResolvedSharedDeckPlacement(item, entry.InstanceId) ||
                sync._tombstones.Contains(entry.InstanceId) || !item.gameObject.activeInHierarchy)
                return false;

            var hull = sync.ItemSupportBoat(item);
            var walk = item.currentWalkCol;
            if (hull == null || !hull.gameObject.activeInHierarchy || walk == null || !walk.gameObject.activeInHierarchy ||
                !item.transform.IsChildOf(hull)) return false;
            ushort id = BoatLocator.IndexOf(hull);
            if (id == 0 || id == BoatLocator.NoBoat || !SessionGateway.SimulatesBoat(id) || sync.DeckAuthorityHeld(id))
                return false;
            var session = CoopBehaviour.Instance.Dedicated;
            if (session?.Bubbles == null || !session.Bubbles.TryGetKnownVesselState(id, out var v) ||
                v == null || v.Generation == 0 || v.VesselId == System.Guid.Empty)
                return false;
            var authority = CoopBehaviour.Instance.Authority;
            bool hasLease = authority.TryGetActiveScopedLease(id, out var lease);
            if ((!hasLease && session.SupportsScopedAuthorityV1) ||
                (hasLease && (lease.Vessel != v.VesselId || lease.Generation != v.Generation || lease.Transfer == 0)))
                return false;
            // Do not search the scene or run overlap queries; native embark or our accepted
            // wire placement linked this specific hull volume to the static walk space.
            var volume = CurrentEmbark.Get(item);
            if (volume == null || !volume.enabled || !volume.gameObject.activeInHierarchy ||
                !volume.transform.IsChildOf(hull)) return false;
            var embark = volume.GetComponent<BoatEmbarkCollider>();
            if (embark == null || embark.walkCollider != walk) return false;
            boat = id;
            return true;
        }
    }
}
