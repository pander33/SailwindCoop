using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private static readonly RaycastHit[] WallSupportHits = new RaycastHit[16];

        // A missing passive row is safe only for a server-ledger item which
        // PruneUnsharedItems protects. Do not filter interaction acknowledgements,
        // new purchases or a previously unknown first spawn.
        private bool CanPublishPassiveSpawn(ItemEntry entry)
            => entry.Item != null && !entry.ParkedRemoteHand && (CanPublishRestoredWallPose(entry.Item, entry.InstanceId) ||
                !ItemDedicatedBridge.IsAuthoritativeLiveItem(entry.InstanceId));

        // A final local Embedded cut may account for a bound static replica whose
        // passive wall publication is refused. This is observation only, never
        // permission to publish its pose or assume that a missing item exists.
        internal static bool TryObserveRetainedEmbeddedWall(ShipItem item, SaveablePrefab saveable, Transform boat,
            out uint revision)
        {
            revision = 0;
            if (item == null) return false;
            var sync = Instance;
            if (sync == null || !SessionGateway.IsDedicatedActive || boat == null ||
                !HasStableIdentity(item, saveable) || !item.wallAttachment || item.nailed || item.held != null ||
                item.currentActualBoat != boat || item.transform.parent != boat ||
                !item.gameObject.activeInHierarchy || LocalHand(item)) return false;

            int id = saveable.instanceId;
            var session = sync.NativeLampSession;
            if (session == null || session.GuardsNativeLampPlacement((uint)id) ||
                !sync.HasResolvedSharedDeckPlacement(item, id) || sync._tombstones.Contains(id) ||
                !sync._seededServerRevisions.TryGetValue(id, out uint confirmed) || confirmed == 0 ||
                confirmed != sync.GetTrackedRevision(id) ||
                !session.ItemLedger.TryGet((uint)id, out var known) || known.IsTombstone || known.Revision != confirmed ||
                known.BoatIndex != BoatLocator.IndexOf(boat) || known.ParentItemId != 0 ||
                !sync._byInstanceId.TryGetValue(id, out var entry) || !sync.IsCurrentItemEntry(entry) || entry.Item != item ||
                entry.HolderNetId != 0 || entry.InventorySlot >= 0 || entry.NativeContainerReplica ||
                entry.PendingDrop || entry.PendingDropHandover || entry.Gate.CaptureSnapshot().Pending != 0 ||
                entry.LastLocalRequest != entry.AppliedLocalRequest ||
                sync._localHeld.ContainsKey(item) || _hiddenVisuals.ContainsKey(item) ||
                sync.IsOperationCreated(item) || CrateIdOf(entry) != 0 || CargoPortOf(item) >= 0 ||
                ItemComponents.HasPendingBinding(item)) return false;

            var proxy = item.itemRigidbodyC;
            var walk = item.currentWalkCol;
            if (proxy == null || walk == null || !proxy.transform.IsChildOf(walk) || !proxy.attached || proxy.inStove ||
                proxy.GetCurrentInventorySlot() != null || proxy.GetCurrentBox() != null ||
                ItemComponents.InStove(item) || IsHanging(item) || HooksHangMoreCompat.IsAttached(item) ||
                sync.CanPublishRestoredWallPose(item, id, boat)) return false;

            revision = confirmed;
            return true;
        }

        // ShipItem.Start sets attached on every wallAttachment before OnLoad. It is not
        // evidence of an intentional mount. Never let a restored proxy alone re-author
        // the deck pose. This is a read-only publication gate, NOT a repair routine:
        // no raycast can tell us where an old unsupported holder used to be mounted.
        private bool CanPublishRestoredWallPose(ShipItem item, int id, Transform checkpointBoat = null)
        {
            if (!item.wallAttachment || !SessionGateway.IsDedicatedActive ||
                !_seededServerRevisions.ContainsKey(id)) return true;

            var boat = checkpointBoat != null ? checkpointBoat :
                (item.currentActualBoat != null ? item.currentActualBoat : ParentBoat(item.transform));
            if (boat == null || item.held != null || item.nailed || _localHeld.ContainsKey(item) ||
                (_byItem.TryGetValue(item, out var entry) &&
                    (entry.HolderNetId != 0 || entry.InventorySlot >= 0 || entry.NativeContainerReplica)))
                return true;

            // GetItemRigidbody() dereferences the transform even before Start
            // has bound it; a cold object without the cached proxy must wait.
            var proxy = item.itemRigidbodyC;
            if (proxy == null) return false;
            if (!proxy.attached || proxy.inStove || proxy.GetCurrentInventorySlot() != null ||
                proxy.GetCurrentBox() != null || CrateIdOf(item) != 0 || CargoPortOf(item) >= 0 ||
                ItemComponents.InStove(item) || IsHanging(item) || HooksHangMoreCompat.IsAttached(item))
                return true;

            // ShipItem.Update aims at the surface in proxy (walk collider) space.
            // Recheck the projected visual pose, not just the proxy: a late parent
            // change can leave one of them at the previous boat's support.
            Transform walk = item.currentWalkCol;
            if (item.currentActualBoat != boat || walk == null || !proxy.transform.IsChildOf(walk) ||
                !SessionGateway.IsDedicatedBubbleBoat(BoatLocator.IndexOf(boat)))
                return false;
            ComputeProxyPoseForItem(item, out var point, out var rotation);
            if (!DedicatedItemPolicy.WallProxyAligned((point - proxy.transform.position).sqrMagnitude,
                    Quaternion.Dot(rotation, proxy.transform.rotation))) return false;

            Vector3 intoWall = rotation * Vector3.forward;
            int count = Physics.RaycastNonAlloc(point - intoWall * 0.09f, intoWall, WallSupportHits,
                0.14f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; ++i)
            {
                RaycastHit hit = WallSupportHits[i];
                var collider = hit.collider;
                if (collider == null || !collider.transform.IsChildOf(walk) ||
                    collider.GetComponentInParent<ItemRigidbody>() != null ||
                    collider.GetComponentInParent<ShipItem>() != null ||
                    collider.GetComponentInParent<CharacterController>() != null) continue;
                if (DedicatedItemPolicy.WallContactMatches((hit.point - point).sqrMagnitude,
                        Vector3.Dot(-hit.normal, intoWall))) return true;
            }
            return false;
        }
    }
}
