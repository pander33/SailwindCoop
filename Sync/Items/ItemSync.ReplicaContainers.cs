using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private bool ApplyNativeContainerReplica(ItemEntry entry, int crateId, int cargoPort, bool membershipChanged)
        {
            if (crateId == 0 && cargoPort < 0) return false;
            var item = entry.Item;
            if (entry.NativeContainerReplica && !membershipChanged) return true;
            if (!entry.NativeContainerReplica)
            {
                entry.NativeContainerReplica = true;
                entry.Net.Clear();
                entry.ClearHeldPose();
                entry.RemotePose = null;
                entry.FreePlayback = null;
                entry.PendingDrop = entry.PendingDropHandover = false;
                entry.DropBlendRemaining = 0f;
                entry.ClientFloatingOnCrest = entry.PuppetSettled = entry.PuppetSettledWorld = false;
                InvalidateLooseCache();
            }
            // The native cart hides the item at zero scale; a crate gives it inventory scale
            // and its own UI layer. Undo the belt renderer overlay only, never its cached scale.
            RestoreHiddenVisualsOnly(item, restoreScale: false);
            SyncInstrumentHiddenState(item, hidden: true);
            SetRootCollider(item, false);
            _solidCargo.Remove(item);
            _puppetAwaitingStart.Remove(item);
            entry.PuppetApplied = false;
            var proxy = item.GetItemRigidbody();
            if (proxy == null) return true;
            if (crateId != 0)
            {
                proxy.attached = true;
                proxy.inStove = true; // Vanilla CrateInventory.InsertItem uses these same flags.
                proxy.disableCol = true;
            }
            // CargoCarrier.WithdrawItem does not clear disableCol offline. Do not set that
            // crate-specific flag on cart items; the current native slot owns suppression.
            if (!proxy.enabled) proxy.enabled = true; // Let vanilla move its stored item, not the pose buffer.
            var body = proxy.GetBody();
            if (body != null)
            {
                SetKinematic(body, true);
                body.detectCollisions = false;
                proxy.ToggleCollider(false);
            }
            return true;
        }

        // An already-inserted native item can match its crate/cart before the proxy's Start
        // creates a Rigidbody. The ordinary unchanged-membership fast path will not run
        // this setup again. Finish it once, only for this still-stored tracked item.
        private static void FinishStoredReplicaStart(ItemRigidbody proxy)
        {
            var sync = Instance;
            if (sync == null) return;
            var item = proxy.GetShipItem();
            if (item == null || !sync._byItem.TryGetValue(item, out var entry) ||
                !entry.NativeContainerReplica || item.itemRigidbodyC != proxy) return;
            sync.ApplyNativeContainerReplica(entry, CrateIdOf(item), CargoPortOf(item), membershipChanged: true);
        }

        // Undo the collider and proxy-collision suppression applied while an item rested
        // inside a crate or cart replica. Vanilla CrateInventory.WithdrawItem only resets
        // layer/flags and never re-enables a root collider or Rigidbody.detectCollisions.
        private void ReleaseNativeContainerReplica(ItemEntry entry)
        {
            if (entry == null || !entry.NativeContainerReplica || entry.Item == null) return;
            var item = entry.Item;
            if (CrateIdOf(item) != 0 || CargoPortOf(item) >= 0 || InStove(entry)) return;
            entry.NativeContainerReplica = false;
            InvalidateLooseCache();
            uint myNetId = SessionGateway.LocalNetId();
            bool remoteHeld = entry.HolderNetId != 0 && entry.HolderNetId != myNetId;
            bool inBelt = entry.InventorySlot >= 0 || InPersonalInventory(item);
            if (!remoteHeld && !inBelt)
            {
                SyncInstrumentHiddenState(item, hidden: false);
                SetRootCollider(item, true);
                var proxy = item.GetItemRigidbody();
                if (proxy != null && !entry.PuppetApplied && proxy.enabled && !SessionGateway.IsBubbleMember())
                {
                    var body = proxy.GetBody();
                    if (body != null && !body.detectCollisions)
                        body.detectCollisions = true;
                }
            }
        }

        private bool PreserveStoredItemOnPromotion(ItemEntry entry)
        {
            var item = entry.Item;
            if (entry.ParkedRemoteHand)
            {
                FreezePendingStoredReplica(item);
                return true;
            }
            if (_pendingBootstrapMemberships.TryGet(entry.InstanceId, out var pending) &&
                ReferenceEquals(pending.Item, item))
            {
                FreezePendingStoredReplica(item);
                return true;
            }
            if (InStove(entry) ||
                ApplyNativeContainerReplica(entry, CrateIdOf(entry), CargoPortOf(item), membershipChanged: true))
                return true;
            // A saturated bootstrap queue can still hold a hidden placeholder.
            if (!_hiddenVisuals.ContainsKey(item)) return false;
            FreezePendingStoredReplica(item);
            return true;
        }

        private void FreezePendingStoredReplica(ShipItem item)
        {
            _solidCargo.Remove(item);
            if (_byItem.TryGetValue(item, out var entry))
            {
                // A delayed membership can resolve as a loose item on a different
                // simulator. Discard its old playback clock and drop blend as well.
                ResetItemPose(entry);
                entry.RemotePose = null;
            }
            var proxy = item.itemRigidbodyC;
            bool nativeDisableCol = proxy != null && proxy.disableCol;
            SetRemoteInventoryVisual(item, hidden: true);
            // The overlay also writes disableCol; keep it separate from native
            // carrier state, since WithdrawItem does not clear a crate-only flag.
            if (proxy != null) proxy.disableCol = nativeDisableCol;
            // SetPuppet allows ItemRigidbody.Start to run, then disables the ordinary
            // simulation until the actual crate or cart takes over.
            SetPuppet(item, true);
            MoveProxyToItem(item, kinematic: true, Vector3.zero);
            InvalidateLooseCache();
        }

        private bool PreserveNativeContainerPose(ItemEntry entry)
        {
            if (entry.Item == null) return false;
            if (InStove(entry)) return true;
            return ApplyNativeContainerReplica(entry, CrateIdOf(entry), CargoPortOf(entry.Item), membershipChanged: false);
        }
    }
}
