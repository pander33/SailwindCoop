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

        private void DeferBootstrapSpawn(ItemRecord record, CoordFrame frame, ushort boat, int spatialParent)
        {
            // Save resolved ancestry, not the whole bootstrap: the retry may contain
            // only a nested item, with neither its parent nor the vessel manifest.
            if (_pendingDedicatedBootstrapSpawns.Enqueue((int)record.ItemId, new DeferredBootstrapItem
                { Record = record, Frame = frame, Boat = boat, SpatialParent = spatialParent }) ||
                _bootstrapOverflowReported) return;
            _bootstrapOverflowReported = true;
            Plugin.Logger.LogWarning("[ItemSync] Deferred bootstrap queue full; additional items need a fresh manifest.");
        }

        private bool SupersededBootstrapSpawn(int id, ItemRecord record)
        {
            if (_tombstones.Contains(id) || _localClaimed.Contains(id) || _serverBeltIds.Contains(id) ||
                _restoringItems.ContainsKey(id) || _pendingSpawns.ContainsKey(id) ||
                (_byInstanceId.TryGetValue(id, out var live) && live?.Item != null))
                return true;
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
                if (SupersededBootstrapSpawn(id, record))
                {
                    queue.Remove(id);
                    continue;
                }
                // Restore the container first, even when it and its contents were
                // split across two scan windows. Do not spend a spawn attempt here.
                if (record.ParentItemId != 0 && queue.TryGet((int)record.ParentItemId, out _)) continue;
                if (!BootstrapSpatialReady(deferred.Frame, deferred.Boat, deferred.SpatialParent, out _)) continue;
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
