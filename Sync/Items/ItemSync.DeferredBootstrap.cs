using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class DeferredBootstrapItem
        {
            internal ItemRecord Record;
            internal CoordFrame Frame;
            internal ushort Boat;
            internal int SpatialParent;
            internal ShipItem Live;
        }

        private readonly DeferredBootstrapSpawns<DeferredBootstrapItem> _pendingDedicatedBootstrapSpawns =
            new DeferredBootstrapSpawns<DeferredBootstrapItem>();
        private float _nextBootstrapSpawnCheck;
        private bool _bootstrapOverflowReported;

        private void ClearDeferredBootstrapSpawns()
        {
            _pendingDedicatedBootstrapSpawns.Clear();
            _nextBootstrapSpawnCheck = 0f;
            _bootstrapOverflowReported = false;
        }

        private static bool BootstrapSpatialReady(CoordFrame frame, ushort boat, int parent, out SaveableObject house)
        {
            house = null;
            if (frame == CoordFrame.Boat) return boat != 0 && BoatLocator.FindByIndex(boat) != null;
            if (!CoordSpace.Ready) return false;
            if (parent <= 0 || parent > ushort.MaxValue || !WorldPortCatalog.IsHouseSceneIndex((ushort)parent))
                return true;
            var objects = SaveLoadManager.instance != null ? SaveLoadManager.instance.GetCurrentObjects() : null;
            if (objects != null && parent < objects.Length) house = objects[parent];
            return house != null;
        }

        internal void QueueColdBootstrapMemberships(JoinBootstrapData bootstrap, List<ItemRecord> omitted)
        {
            if (bootstrap == null || omitted == null || omitted.Count == 0) return;
            var itemsById = new Dictionary<uint, ItemRecord>(bootstrap.Items.Count);
            var boatsById = new Dictionary<Guid, ushort>(bootstrap.Vessels.Count);
            foreach (var row in bootstrap.Items)
                if (row != null) itemsById[row.ItemId] = row;
            foreach (var row in bootstrap.Vessels)
                if (row != null) boatsById[row.VesselId] = row.BoatIndex;
            foreach (var row in omitted)
            {
                if (row.ItemId == 0 || row.ItemId > int.MaxValue) continue;
                int id = (int)row.ItemId;
                _hostIds.Add(id);
                _lastKnownSharedIds.Add(id);
                ResolveDedicatedBootstrapItemFrame(row, boatsById, itemsById, out var frame, out ushort boat);
                ClientBootstrapSynthesizer.DecodeItemMetadataKey(row.SceneKey, out int spatialParent, out _);
                if (spatialParent <= 0 && frame == CoordFrame.World && row.ParentItemId != 0)
                    spatialParent = ResolveHouseAncestorParentObject(row, itemsById);
                DeferBootstrapSpawn(row, frame, boat, spatialParent);
            }
        }

        private static bool BootstrapCarrierReady(int carrier)
        {
            if (carrier < 0) return true;
            var carriers = CargoCarrier.carriers;
            return carriers != null && carrier < carriers.Length && carriers[carrier] != null &&
                carriers[carrier].gameObject.activeInHierarchy && carriers[carrier].cargo != null;
        }

        private bool BootstrapAttachmentReady(int carrier, int crateId)
        {
            if (!BootstrapCarrierReady(carrier)) return false;
            if (crateId <= 0) return true;
            // Do not bind a child while its parent's stored placement is unresolved.
            if (_pendingBootstrapMemberships.TryGet(crateId, out _)) return false;
            var crate = CrateInventoryFor(crateId);
            return crate != null && CrateBodyReady(crate);
        }

        private bool BootstrapSourceMembershipReady(ShipItem item, int carrier, int crateId)
        {
            if (item == null) return true; // no old native membership for a not-yet-created replica
            int source = CrateIdOf(item);
            int sourceCarrier = CargoPortOf(item);
            return ((source == 0 && crateId == 0) || CrateChangeReady(item, source, crateId, CrateInventoryFor(crateId))) &&
                (sourceCarrier == carrier || BootstrapCarrierReady(sourceCarrier));
        }

        private static int BootstrapCrateId(ItemRecord row) =>
            row.Placement == ItemPlacementKind.Container && row.ParentItemId <= int.MaxValue
                ? (int)row.ParentItemId : 0;

        private static int BootstrapCarrierId(ItemRecord row)
        {
            ClientBootstrapSynthesizer.DecodeItemMetadataKey(row.SceneKey, out _, out int slot);
            return slot >= 100 ? slot - 100 : -1;
        }

        private bool DeferBootstrapSpawn(ItemRecord record, CoordFrame frame, ushort boat, int spatialParent,
            ShipItem live = null)
        {
            // Save resolved ancestry, not the whole bootstrap: the retry may contain
            // only a nested item, with neither its parent nor the vessel manifest.
            if (_pendingDedicatedBootstrapSpawns.Enqueue((int)record.ItemId, new DeferredBootstrapItem
                { Record = record, Frame = frame, Boat = boat, SpatialParent = spatialParent, Live = live })) return true;
            if (!_bootstrapOverflowReported)
                Plugin.Logger.LogWarning("[ItemSync] Deferred bootstrap queue full; additional items need a fresh manifest.");
            _bootstrapOverflowReported = true;
            return false;
        }

        private bool PlacementPending(ItemEntry entry)
        {
            return entry != null && _pendingDedicatedBootstrapSpawns.Count != 0 &&
                _pendingDedicatedBootstrapSpawns.TryGet(entry.InstanceId, out var pending) &&
                !ReferenceEquals(pending.Live, null) && ReferenceEquals(pending.Live, entry.Item);
        }

        private void CancelDeferredPlacement(int id, DeferredBootstrapItem pending)
        {
            _pendingDedicatedBootstrapSpawns.Remove(id);
            if (pending.Live == null || !_byInstanceId.TryGetValue(id, out var entry) ||
                !ReferenceEquals(entry.Item, pending.Live) || _pendingBootstrapMemberships.TryGet(id, out _) ||
                !_hiddenVisuals.ContainsKey(pending.Live)) return;
            if (LocalHand(entry.Item) || entry.Item.held != null || InPersonalInventory(entry.Item))
                RestoreHiddenVisualsOnly(entry.Item, restoreScale: false);
            else if (!_tombstones.Contains(id) && !_serverBeltIds.Contains(id))
                FinishBootstrapMembershipVisual(entry.Item, CrateIdOf(entry), CargoPortOf(entry.Item));
        }

        private ItemEntry TryMaterializeDeferredState(ItemStateMsg msg)
        {
            if (!_pendingDedicatedBootstrapSpawns.TryGet(msg.InstanceId, out var pending) ||
                !ReferenceEquals(pending.Live, null) || pending.Record.PrefabIndex != msg.PrefabIndex || msg.Revision < pending.Record.ItemRevision ||
                !CanReceiveSharedPrefab(msg.PrefabIndex) || !BootstrapAttachmentReady(msg.CargoPort, msg.CrateId) ||
                !BootstrapSpatialReady(msg.Frame, msg.BoatIndex, 0, out _)) return null;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (DedicatedItemPolicy.Superseded(ledger, (uint)msg.InstanceId, msg.Revision, GetTrackedRevision(msg.InstanceId)) ||
                (_restoringItems.TryGetValue(msg.InstanceId, out var restoring) && restoring.Revision > msg.Revision) ||
                (_pendingSpawns.TryGetValue(msg.InstanceId, out var spawning) && spawning.Revision > msg.Revision)) return null;

            // A newer authoritative loose/held state can resolve an omitted
            // object before its old cart ever loads. Do not retain both copies.
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                var item = SpawnClientItem(msg.InstanceId, msg.PrefabIndex, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot,
                    msg.Amount, msg.Health, msg.Sold, msg.Nailed);
                if (item == null) return null;
                var entry = BindClientSpawn(item, msg.InstanceId, msg.PrefabIndex);
                if (entry == null) return null;
                ApplyMissionIndex(item, msg.InstanceId, pending.Record.MissionIndex);
                if (msg.CargoPort >= 0)
                    item.daysInStorage = Math.Max(0, pending.Record.DaysInStorage);
                SetRemoteInventoryVisual(item, hidden: true);
                _pendingDedicatedBootstrapSpawns.Remove(msg.InstanceId);
                return entry;
            }
        }

        private bool SupersededBootstrapSpawn(int id, DeferredBootstrapItem deferred)
        {
            var record = deferred.Record;
            if (_tombstones.Contains(id) || _localClaimed.Contains(id) || _serverBeltIds.Contains(id)) return true;
            _byInstanceId.TryGetValue(id, out var live);
            if (ReferenceEquals(deferred.Live, null))
            {
                if (live?.Item != null) return true;
            }
            else if (live?.Item == null ||
                !DedicatedItemPolicy.MayRetryPlacement(deferred.Live, live.Item, record.PrefabIndex, live.PrefabIndex,
                    LocalHand(live.Item) || live.Item.held != null || InPersonalInventory(live.Item) ||
                    live.Gate.Pending, live.Gate.HasState)) return true;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            return DedicatedItemPolicy.Superseded(ledger, record.ItemId, record.ItemRevision, GetTrackedRevision(id));
        }

        private void RetryDeferredBootstrapSpawns()
        {
            var queue = _pendingDedicatedBootstrapSpawns;
            if (queue.Count == 0 || !_baselineReady || !SessionGateway.IsDedicatedPlaying ||
                GameState.currentlyLoading || !GameState.playing || Time.unscaledTime < _nextBootstrapSpawnCheck)
                return;
            _nextBootstrapSpawnCheck = Time.unscaledTime + 0.25f;
            List<ItemRecord> ready = null;
            int scans = Math.Min(queue.Count, DeferredBootstrapSpawns<DeferredBootstrapItem>.ScanBudget);
            for (int i = 0; i < scans && queue.Count != 0; ++i)
            {
                int id = queue.Rotate(out var deferred);
                var record = deferred.Record;
                // Keep the omitted identity until the newer spawn binds a live object.
                // Otherwise ResolveClient may wait forever for a never-created save prefab.
                if ((_restoringItems.TryGetValue(id, out var restoring) && restoring.Revision >= record.ItemRevision) ||
                    (_pendingSpawns.TryGetValue(id, out var spawning) && spawning.Revision >= record.ItemRevision) ||
                    (_pendingStates.TryGetValue(id, out var state) && state.Revision > record.ItemRevision)) continue;
                if (SupersededBootstrapSpawn(id, deferred))
                {
                    CancelDeferredPlacement(id, deferred);
                    continue;
                }
                // Restore the container first, even when it and its contents were
                // split across two scan windows. Do not spend a spawn attempt here.
                if (record.ParentItemId != 0 && queue.TryGet((int)record.ParentItemId, out _)) continue;
                if (!BootstrapSpatialReady(deferred.Frame, deferred.Boat, deferred.SpatialParent, out _) ||
                    !BootstrapAttachmentReady(BootstrapCarrierId(record), BootstrapCrateId(record)) ||
                    !BootstrapSourceMembershipReady(deferred.Live, BootstrapCarrierId(record), BootstrapCrateId(record))) continue;
                if (!queue.BeginAttempt(id))
                {
                    Plugin.Logger.LogWarning("[ItemSync] Deferred bootstrap spawn failed repeatedly: " + id);
                    continue;
                }
                (ready ??= new List<ItemRecord>()).Add(record);
                if (ready.Count == DeferredBootstrapSpawns<DeferredBootstrapItem>.SpawnBudget) break;
            }
            if (ready == null) return;
            ReconcileDedicatedBootstrapItemsInPlace(ready, incremental: true, retryDeferred: true);
            ItemOwnership.Refresh();
        }
    }
}
