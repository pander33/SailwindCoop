using System;
using System.Collections;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // Suppress passive world publication only for this join's exact, still
        // authoritative belt rows. Local actions explicitly cancel their own row.
        private readonly Dictionary<int, ItemRecord> _pendingBeltProjections = new Dictionary<int, ItemRecord>();
        private readonly HashSet<object> _activeBeltRepairRuns = new HashSet<object>();
        internal bool HasPendingBeltRepair => _activeBeltRepairRuns.Count > 0;

        private bool IsBeltProjectionPending(int id)
            => _pendingBeltProjections.TryGetValue(id, out var row) && _serverBeltIds.Contains(id) &&
               SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.ItemLedger
                   .IsUnchangedColdBeltBaseline((uint)id, row.ItemRevision) == true;

        // Only release stale membership synchronously: world projection below
        // needs to see these as world items. Never instantiate or insert here.
        private void ReconcileOwnServerBelt(IList<ItemRecord> items, Guid localPlayerId)
        {
            var slots = GPButtonInventorySlot.inventorySlots;
            if (items == null || localPlayerId == Guid.Empty || !SessionGateway.IsDedicatedActive)
                return;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                foreach (var record in items)
                {
                    if (record == null || record.ItemId == 0 || record.ItemId > int.MaxValue) continue;
                    int id = (int)record.ItemId;
                    if (!_byInstanceId.TryGetValue(id, out var entry) || entry.Item == null ||
                        entry.PrefabIndex != record.PrefabIndex || !ItemDedicatedBridge.IsAuthoritativeLiveItem(id))
                        continue;
                    try
                    {
                        var item = entry.Item;
                        if (!IsCurrentItemEntry(entry) || BeltItemClaimed(item, id)) continue;
                        if (record.Placement == ItemPlacementKind.PlayerBelt)
                        {
                            if (record.HolderPlayerId != localPlayerId || !IsBeltProjectionPending(id)) continue;
                            // As for world records, previous-session revisions and
                            // interpolation cannot supersede the new full baseline.
                            entry.Revision = record.ItemRevision;
                            entry.Gate.Clear();
                            ResetItemPose(entry);
                            entry.RemotePose = entry.AppliedRemoteState = null;
                            entry.HeldSample = null;
                            RecordHostSharedId(id);
                        }
                        else if (slots != null && !_serverBeltIds.Contains(id) &&
                            (record.Placement == ItemPlacementKind.WorldShore ||
                             record.Placement == ItemPlacementKind.VesselDeck ||
                             record.Placement == ItemPlacementKind.Container ||
                             record.Placement == ItemPlacementKind.Fixture ||
                             record.Placement == ItemPlacementKind.PlayerHand && record.HolderPlayerId == localPlayerId))
                        {
                            ReleaseStaleServerBelt(item, slots);
                        }
                    }
                    catch (Exception ex)
                    {
                        Plugin.Logger?.LogWarning("[ItemSync] Skipped stale belt binding id=" + id + ": " + ex);
                    }
                }
            }
        }

        private bool BeltItemClaimed(ShipItem item, int id)
            => item.held != null || LocalHand(item) || _pendingHeldItem == item ||
               _localClaimed.Contains(id) || _destroyingItems.Contains(item) ||
               _pendingClientItems.Contains(item) || IsOperationCreated(item) ||
               CrateIdOf(item) != 0 || CargoPortOf(item) >= 0;

        private static void ReleaseStaleServerBelt(ShipItem item, GPButtonInventorySlot[] slots)
        {
            var proxy = item.itemRigidbodyC;
            if (proxy == null) return;
            var physical = proxy.GetCurrentInventorySlot();
            foreach (var slot in slots)
            {
                if (slot == null || (physical != null && physical != slot.transform) ||
                    (physical == null && slot.currentItem != item)) continue;
                try
                {
                    // A previous failed InsertItem may not have set currentItem.
                    // Exit only *this* item's proxy, never withdraw another occupant.
                    if (physical != null) proxy.ExitInventorySlot();
                }
                finally
                {
                    // ExitInventorySlot clears the physical link before OnLeaveInventory.
                    if (proxy.GetCurrentInventorySlot() == null)
                    {
                        if (slot.currentItem == item) slot.currentItem = null;
                        RestoreLocalInventoryVisual(item, inInventory: false);
                        // OnLeaveInventory can throw after clearing the physical
                        // link, before the native UI-to-world layer transition.
                        if (item.gameObject.layer == 5)
                            foreach (var child in item.GetComponentsInChildren<Transform>(true))
                                if (child.gameObject.layer == 5) child.gameObject.layer = 2;
                        RestoreInteractableLayer(item);
                    }
                }
                return;
            }
        }

        private sealed class BeltProjection
        {
            internal ItemRecord Record;
            internal Action<string> Notify;
            internal ShipItem Observed;
            internal bool Staged;
            internal bool Reported;
        }

        // The authenticated receipt is a baseline for this one new ID only.
        // Leave the other four slots and any pending join repairs untouched.
        internal void QueueHeraldBeltGrant(uint id, int prefab, int slot, Action<string> notify)
        {
            var behaviour = CoopBehaviour.Instance;
            var session = behaviour?.Dedicated;
            if (session?.State != DedicatedClientState.Playing || !_baselineReady ||
                !session.ItemLedger.TryAcceptSnapshot(id, 1, 0, 0, isBaseline: true))
            {
                notify("Scroll issued. Rejoin to refresh your belt.");
                return;
            }
            var record = new ItemRecord
            {
                ItemId = id, PrefabIndex = prefab, SlotKey = (byte)slot, Health = 1f,
                Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = session.PlayerId,
                OwnerPlayerId = session.PlayerId, AccessMode = ItemAccessMode.Personal
            };
            _serverBeltIds.Add((int)id);
            _pendingBeltProjections[(int)id] = record;
            SeedBootstrapItemRevisions(new[] { record });
            behaviour.StartCoroutine(RepairColdBootstrapBelt(session, session.Bootstrap.LastBootstrap,
                new List<BeltProjection> { new BeltProjection { Record = record, Notify = notify } }));
        }

        internal void QueueColdBootstrapBeltRepair(DedicatedClientSession session)
        {
            var bootstrap = session?.Bootstrap.LastBootstrap;
            var behaviour = CoopBehaviour.Instance;
            if (bootstrap?.Items == null || behaviour == null || session.PlayerId == Guid.Empty)
                return;
            var pending = new List<BeltProjection>();
            foreach (var record in bootstrap.Items)
            {
                if (record != null && record.Placement == ItemPlacementKind.PlayerBelt &&
                    record.HolderPlayerId == session.PlayerId && record.ItemId > 0u &&
                    record.ItemId <= int.MaxValue && IsBeltProjectionPending((int)record.ItemId))
                    pending.Add(new BeltProjection { Record = record });
            }
            if (pending.Count != 0)
                behaviour.StartCoroutine(RepairColdBootstrapBelt(session, bootstrap, pending));
        }

        private IEnumerator RepairColdBootstrapBelt(DedicatedClientSession session,
            JoinBootstrapData bootstrap, List<BeltProjection> pending)
        {
            var runToken = new object();
            _activeBeltRepairRuns.Add(runToken);
            try
            {
                ulong sessionId = session.SessionId;
                for (int attempt = 0; attempt < 30 && pending.Count != 0; attempt++)
                {
                    if (!ReferenceEquals(CoopBehaviour.Instance?.Dedicated, session) ||
                        session.State != DedicatedClientState.Playing ||
                        session.SessionId != sessionId || !session.IsConnected ||
                        !ReferenceEquals(session.Bootstrap.LastBootstrap, bootstrap))
                        yield break;

                    bool waitForLoad = false;
                    var slots = GPButtonInventorySlot.inventorySlots;
                    if (slots != null && !GameState.currentlyLoading)
                    {
                        using (InteractionContext.Begin(InteractionSource.Baseline))
                        {
                            for (int i = pending.Count - 1; i >= 0; i--)
                            {
                                var row = pending[i];
                                try
                                {
                                    if (!TryRepairColdBeltRecord(row, session.ItemLedger, slots, ref waitForLoad)) continue;
                                    _pendingBeltProjections.Remove((int)row.Record.ItemId);
                                    pending.RemoveAt(i);
                                }
                                catch (Exception ex)
                                {
                                    if (!row.Reported)
                                        Plugin.Logger?.LogWarning("[ItemSync] Belt deferred id=" + row.Record.ItemId +
                                            " prefab=" + row.Record.PrefabIndex + " slot=" + row.Record.SlotKey + ": " + ex);
                                    row.Reported = true;
                                }
                            }
                        }
                    }
                    if (waitForLoad)
                    {
                        // Match SaveablePrefab.PutInInventory. Awake creates a proxy,
                        // Start creates its body and ShipItem calls OnLoad after EOF.
                        yield return new WaitForEndOfFrame();
                        yield return new WaitForEndOfFrame();
                    }
                    else if (pending.Count != 0)
                        yield return new WaitForSecondsRealtime(0.15f);
                }
                // A timeout is not a withdrawal. Keep the narrow publication fence
                // until the row changes, the user interacts, or the session ends.
                // A staged copy stays hidden and cannot be picked up as a loose item.
                foreach (var row in pending)
                {
                    row.Notify?.Invoke("Scroll issued. Rejoin to refresh your belt.");
                    Plugin.Logger?.LogWarning("[ItemSync] Belt slot unavailable id=" + row.Record.ItemId +
                        " prefab=" + row.Record.PrefabIndex + " slot=" + row.Record.SlotKey);
                }
            }
            finally
            {
                _activeBeltRepairRuns.Remove(runToken);
            }
        }

        private bool TryRepairColdBeltRecord(BeltProjection row, ClientItemLedger ledger,
            GPButtonInventorySlot[] slots, ref bool waitForLoad)
        {
            var record = row.Record;
            int id = (int)record.ItemId;
            if (!IsBeltProjectionPending(id) ||
                !ledger.IsUnchangedColdBeltBaseline(record.ItemId, record.ItemRevision) ||
                GetTrackedRevision(id) > record.ItemRevision || _localClaimed.Contains(id) || _tombstones.Contains(id))
                return true; // Superseded, not a pending repair.
            if (record.SlotKey >= slots.Length) return false;
            var slot = slots[record.SlotKey];
            if (slot == null) return false;
            var item = FindLiveItem(id, record.PrefabIndex);
            if (!ReferenceEquals(row.Observed, null) && !ReferenceEquals(row.Observed, item))
            {
                // A missing active object may only be dormant; never clone it.
                // A native load culled before the two-frame wait can be staged
                // once, but only after its old identity is completely unregistered.
                if (row.Observed != null) return false;
                if (item != null) return true; // An intervening replacement wins.
                if (row.Staged) return false; // No endless respawn on a broken prefab.
                row.Observed = null;
            }
            if (slot.currentItem != null && slot.currentItem != item) return false;
            if (item == null)
            {
                if (row.Staged) return false;
                item = StageMissingServerBelt(record, slot);
                if (item == null) return false;
                row.Staged = true;
            }
            if (BeltItemClaimed(item, id)) return true;
            if (row.Observed == null)
            {
                row.Observed = item;
                waitForLoad = true;
                return false;
            }

            var proxy = item.itemRigidbodyC;
            var collider = item.GetComponent<Collider>();
            if (proxy == null || proxy.GetBody() == null || collider == null || PlayerNeedsUI.instance == null ||
                (item is ShipItemSpyglass spy && ItemComponents.Read<CapsuleCollider>(spy, "col") == null))
                return false;
            var physical = proxy.GetCurrentInventorySlot();
            var action = DedicatedItemPolicy.BeltRepair(item, slot.currentItem == null ? null : slot.currentItem,
                slot.transform, physical == null ? null : physical,
                !collider.enabled && item.gameObject.layer == 5 && item.currentActualBoat == null);
            if (action == BeltRepairAction.Superseded) return true;
            if (action == BeltRepairAction.Wait) return false;
            if (action == BeltRepairAction.Insert)
            {
                if (UISoundPlayer.instance == null) return false;
                ApplyScalarState(item, record.Amount, record.Health, sold: true, record.Nailed);
                ApplyMissionIndex(item, id, record.MissionIndex);
                ItemComponents.RestoreSavedValues(item, record);
                slot.InsertItem(item);
            }
            else
            {
                // A failed OnEnterInventory can leave the proxy and collider
                // changed, but neither the UI layer nor slot.currentItem set.
                if (action == BeltRepairAction.FinishNative)
                    proxy.EnterInventorySlot(slot.transform);
                if (slot.currentItem == null && proxy.GetCurrentInventorySlot() == slot.transform)
                    slot.currentItem = item;
            }
            if (slot.currentItem != item || proxy.GetCurrentInventorySlot() != slot.transform) return false;

            RecordHostSharedId(id);
            if (!_byItem.TryGetValue(item, out var entry))
            {
                RefreshItems(force: true);
                if (!_byItem.TryGetValue(item, out entry)) return false;
            }
            if (entry.InstanceId != id || entry.Revision > record.ItemRevision) return true;
            if (action == BeltRepairAction.Insert) ObserveConfirmedRodWear(entry, record.ItemRevision, record.Health);
            entry.InventorySlot = record.SlotKey;
            SetHolder(entry, SessionGateway.LocalNetId());
            _localHeld.Remove(item);
            RestoreLocalInventoryVisual(item, inInventory: true);
            if (row.Staged && SaveLoadManager.instance != null &&
                SaveablePrefab.existingInstanceIds?.Contains(id) != true)
            {
                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable != null && saveable.instanceId == id && saveable.prefabIndex == record.PrefabIndex)
                    saveable.RegisterToSave();
            }
            row.Notify?.Invoke("Herald Scroll added to belt slot " + (record.SlotKey + 1) + ".");
            return true;
        }

        private ShipItem StageMissingServerBelt(ItemRecord record, GPButtonInventorySlot slot)
        {
            int id = (int)record.ItemId;
            // Do not let SpawnClientItem remap a dormant, mismatched or cached
            // object. Staging is only for a genuinely absent server identity.
            if (!_baselineReady || !CoordSpace.Ready ||
                _byInstanceId.ContainsKey(id) || SaveablePrefab.existingInstanceIds?.Contains(id) == true ||
                CachedLocalItemIds().Contains(id)) return null;
            foreach (var other in ShipItemRegistry.Active())
                if (other != null && InstanceIdOf(other) == id) return null;
            var item = SpawnClientItem(id, record.PrefabIndex, CoordFrame.World, BoatLocator.NoBoat,
                CoordSpace.LocalToReal(slot.transform.position), Quaternion.identity, record.Amount, record.Health,
                sold: true, nailed: false);
            if (item == null) return null;
            // Never expose the temporary copy as a loose, interactive item
            // between Awake and native insertion (also covers occupied slots).
            SetRemoteInventoryVisual(item, hidden: true);
            SetPuppet(item, true);
            item.GetComponent<HangableItem>()?.LoadInInventory();
            return item;
        }
    }
}
