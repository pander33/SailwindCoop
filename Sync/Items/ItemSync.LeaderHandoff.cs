using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        /// <summary>
        /// Lost the lead with items the server has not heard of: they waited for their deck or for a retry,
        /// or appeared since the last scan of the scene, which only a leader publishes.
        /// The server accepts new items from a former leader for a short time and holds them for the deck.
        /// </summary>
        private void SendUnpublishedItems()
        {
            if (!SessionGateway.IsBubbleMember()) return;
            var waiting = new HashSet<ItemEntry>(_authorSpawnRetries);
            foreach (var pair in _blockedDeckSpawns)
                if (_byInstanceId.TryGetValue(pair.Key, out var entry) && ReferenceEquals(entry.Item, pair.Value.Item))
                    waiting.Add(entry);
            if (_baselineReady)
            {
                var seen = new HashSet<int>(_byInstanceId.Keys);
                try { RefreshItems(force: true); }
                catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Scan after losing the lead failed: " + e.Message); }
                foreach (var entry in _items)
                    if (!seen.Contains(entry.InstanceId) && CanPublishPassiveSpawn(entry) && !_restoringItems.ContainsKey(entry.InstanceId))
                        waiting.Add(entry);
            }
            foreach (var entry in waiting)
                if (IsCurrentItemEntry(entry) && !_tombstones.Contains(entry.InstanceId) && !KnownServerItem(entry.InstanceId) &&
                    !InPersonalInventory(entry.Item))
                    TryPublishAuthor(entry);
        }

        /// <summary>
        /// Took the lead while the previous leader still owed an answer for items made here. The server
        /// withdraws a copy made too late, so this player publishes the original under its own id.
        /// </summary>
        private void PublishUnansweredItems()
        {
            if (_pendingClientItems.Count == 0) return;
            // This scan already publishes, as a leader, whatever it sees for the first time.
            var seen = new HashSet<int>(_byInstanceId.Keys);
            try { RefreshItems(force: true); }
            catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Scan after taking the lead failed: " + e.Message); }
            foreach (var item in _pendingClientItems.TakeUnanswered(item => item != null &&
                !_pendingBeltWithdrawals.Contains(item) && !InPersonalInventory(item) &&
                _byItem.TryGetValue(item, out var known) && IsCurrentItemEntry(known) && !_tombstones.Contains(known.InstanceId)))
            {
                if (_pendingHeldItem == item) _pendingHeldItem = null;
                _droppedBeforeBind.Remove(item);
                if (seen.Contains(_byItem[item].InstanceId)) TryPublishAuthor(_byItem[item]);
                // This request no longer receives a binding reply after promotion.
                WalletSync.Instance?.BindTradeItem(item, _byItem[item].InstanceId);
            }
        }
    }
}
