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
            internal ItemAncestorIssue AncestorIssue;
            internal ShipItem Live;
        }

        private readonly DeferredBootstrapSpawns<DeferredBootstrapItem> _pendingDedicatedBootstrapSpawns =
            new DeferredBootstrapSpawns<DeferredBootstrapItem>(JoinBootstrapCodec.LegacyMaxItems);
        private float _nextBootstrapSpawnCheck;
        private bool _bootstrapOverflowPending;

        private void ClearDeferredBootstrapSpawns()
        {
            _pendingDedicatedBootstrapSpawns.Clear();
            _nextBootstrapSpawnCheck = 0f;
            _bootstrapOverflowPending = false;
        }

        private void ReportItemQueueOverflow(int id, string queue)
        {
            if (_bootstrapOverflowPending) return;
            _bootstrapOverflowPending = true;
            RequestBootstrapMembershipReconcile(id, queue + " queue overflow");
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
            var visited = new HashSet<uint>();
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
                ResolveDedicatedBootstrapItemFrame(row, boatsById, itemsById, visited, out var frame, out ushort boat,
                    out int spatialParent, out var issue);
                DeferBootstrapSpawn(row, frame, boat, spatialParent, issue);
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
            // The root crate may be stored in a cart. Its child is in the
            // crate, not independently in a second native container.
            if (BootstrapCrateId(row) > 0) return -1;
            ClientBootstrapSynthesizer.DecodeItemMetadataKey(row.SceneKey, out _, out int slot);
            return slot >= 100 ? slot - 100 : -1;
        }

        private static bool MatchesDeferredBootstrapPlacement(DeferredBootstrapItem pending, int prefab, uint revision,
            int crate, int carrier, CoordFrame frame, ushort boat, out ItemAncestorIssue issue)
        {
            issue = revision == pending.Record.ItemRevision ? pending.AncestorIssue : ItemAncestorIssue.None;
            if (pending.Record.PrefabIndex != prefab || crate < 0 || carrier < -1) return false;

            int savedCrate = BootstrapCrateId(pending.Record);
            bool anchorMatches;
            if (savedCrate > 0)
                anchorMatches = issue == ItemAncestorIssue.None || issue == ItemAncestorIssue.MissingParent;
            else
            {
                // A legacy pose does not carry a fixture link or a native
                // house parent. Let the original saved scene retry, never
                // substitute a same-revision loose world pose for that edge.
                bool house = pending.SpatialParent > 0 && pending.SpatialParent < ushort.MaxValue &&
                    WorldPortCatalog.IsHouseSceneIndex((ushort)pending.SpatialParent);
                anchorMatches = issue == ItemAncestorIssue.None && !house && pending.Record.ParentItemId == 0 &&
                    pending.Record.Placement != ItemPlacementKind.Container &&
                    frame == pending.Frame && (frame != CoordFrame.Boat || boat == pending.Boat);
            }
            return DedicatedItemPolicy.MatchesDeferredPlacement(pending.Record.ItemRevision, revision, savedCrate,
                BootstrapCarrierId(pending.Record), crate, savedCrate > 0 && crate > 0 ? -1 : carrier, anchorMatches);
        }

        private bool TryGetBootstrapCrateStage(int crateId, ItemAncestorIssue issue, out CoordFrame frame, out ushort boatIndex,
            out Vector3 pos, out Quaternion rot)
        {
            frame = CoordFrame.World;
            boatIndex = 0;
            pos = Vector3.zero;
            rot = Quaternion.identity;
            // A missing parent can materialize through catch-up. A contradictory
            // graph (retired ancestor, cycle, invalid edge) needs a newer record.
            if ((issue != ItemAncestorIssue.None && issue != ItemAncestorIssue.MissingParent) ||
                _tombstones.Contains(crateId) || _pendingDedicatedBootstrapSpawns.TryGet(crateId, out _) ||
                !_byInstanceId.TryGetValue(crateId, out var entry) || !IsCurrentItemEntry(entry) || DeckAuthorityHeld(entry) ||
                (!_hostIds.Contains(crateId) && !ItemDedicatedBridge.IsAuthoritativeLiveItem(crateId)) ||
                !BootstrapAttachmentReady(-1, crateId)) return false;

            var parent = entry.Item;
            var physicalHull = ParentBoat(parent.transform);
            var reportedHull = parent.currentActualBoat;
            bool house = RestingHouseOf(parent) != null;
            // A confirmed native house parent beats a stale deck trigger. If
            // two physical parents disagree, wait rather than pick one deck.
            if (physicalHull != null && (house || (reportedHull != null && reportedHull != physicalHull)))
                return false;
            var hull = house ? null : (physicalHull != null ? physicalHull : reportedHull);
            if (hull != null)
            {
                boatIndex = BoatLocator.IndexOf(hull);
                hull = BoatLocator.FindByIndex(boatIndex);
                if (boatIndex == 0 || hull == null)
                    return false;
                frame = CoordFrame.Boat;
                pos = hull.InverseTransformPoint(parent.transform.position);
                rot = Quaternion.Inverse(hull.rotation) * parent.transform.rotation;
            }
            else
            {
                if (!CoordSpace.Ready) return false;
                pos = CoordSpace.LocalToReal(parent.transform.position);
                rot = parent.transform.rotation;
            }
            return WorldServerHost.IsFinite(pos) && WorldServerHost.IsFinite(rot);
        }

        private bool DeferBootstrapSpawn(ItemRecord record, CoordFrame frame, ushort boat, int spatialParent,
            ItemAncestorIssue issue, ShipItem live = null)
        {
            // Save resolved ancestry, not the whole bootstrap: the retry may contain
            // only a nested item, with neither its parent nor the vessel manifest.
            int id = (int)record.ItemId;
            bool issueAlreadyReported = _pendingDedicatedBootstrapSpawns.TryGet(id, out var previous) &&
                previous.AncestorIssue == issue && previous.Record.ItemRevision == record.ItemRevision;
            if (_pendingDedicatedBootstrapSpawns.Enqueue(id, new DeferredBootstrapItem
                { Record = record, Frame = frame, Boat = boat, SpatialParent = spatialParent, AncestorIssue = issue, Live = live }))
            {
                if (!issueAlreadyReported && issue != ItemAncestorIssue.None && issue != ItemAncestorIssue.MissingParent)
                    RequestBootstrapMembershipReconcile(id, "unresolved ancestry (" + issue + ")");
                return true;
            }
            ReportItemQueueOverflow(id, "deferred bootstrap");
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
                !ReferenceEquals(pending.Live, null) ||
                !MatchesDeferredBootstrapPlacement(pending, msg.PrefabIndex, msg.Revision, msg.CrateId,
                    msg.CargoPort, msg.Frame, msg.BoatIndex, out var issue) ||
                !BootstrapAttachmentReady(msg.CargoPort, msg.CrateId)) return null;
            var frame = msg.Frame;
            ushort boat = msg.BoatIndex;
            var pos = msg.Pos;
            var rot = msg.Rot;
            if (msg.CrateId > 0)
            {
                if (msg.CrateId == msg.InstanceId || !TryGetBootstrapCrateStage(msg.CrateId, issue, out frame, out boat, out pos, out rot))
                    return null;
            }
            else if (issue != ItemAncestorIssue.None || !BootstrapSpatialReady(frame, boat, 0, out _)) return null;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (DedicatedItemPolicy.Superseded(ledger, (uint)msg.InstanceId, msg.Revision, GetTrackedRevision(msg.InstanceId)) ||
                (_restoringItems.TryGetValue(msg.InstanceId, out var restoring) && restoring.Revision > msg.Revision) ||
                (_pendingSpawns.TryGetValue(msg.InstanceId, out var spawning) && spawning.Revision > msg.Revision)) return null;

            // A newer authoritative loose/held state can resolve an omitted
            // object before its old cart ever loads. Do not retain both copies.
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                uint consumeRevision = pending.Record.NativeConsumeRevision;
                float amount = msg.Amount, health = msg.Health;
                bool maskedRecipe = NativeConsumptionWire.MaskReplicaScalars(consumeRevision, msg.Revision,
                    pending.Record.Amount, pending.Record.Health, ref amount, ref health) && NativeSoupSlice.IsPot(msg.PrefabIndex);
                var item = SpawnClientItem(msg.InstanceId, msg.PrefabIndex, frame, boat, pos, rot,
                    amount, health, msg.Sold, msg.Nailed);
                if (item == null) return null;
                var entry = BindClientSpawn(item, msg.InstanceId, msg.PrefabIndex);
                if (entry == null) return null;
                if (maskedRecipe && item is ShipItemSoup pot)
                {
                    NativeSoupSlice.CopyRecipe(msg.Details, amount, health, pending.Record.ExtraValues);
                    ApplyProjectedSoup(pot, msg.Details);
                }
                entry.NativeConsumeRevision = consumeRevision;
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
                int crateId = BootstrapCrateId(record);
                int carrier = BootstrapCarrierId(record);
                bool spatialReady = crateId > 0
                    ? TryGetBootstrapCrateStage(crateId, deferred.AncestorIssue, out _, out _, out _, out _)
                    : deferred.AncestorIssue == ItemAncestorIssue.None &&
                        BootstrapSpatialReady(deferred.Frame, deferred.Boat, deferred.SpatialParent, out _);
                if (!spatialReady || !BootstrapAttachmentReady(carrier, crateId) ||
                    !BootstrapSourceMembershipReady(deferred.Live, carrier, crateId)) continue;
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
