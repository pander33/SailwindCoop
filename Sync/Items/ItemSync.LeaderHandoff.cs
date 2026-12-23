using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        /// <summary>
        /// Lost the lead with items the server has not heard of: they waited for their deck or for a retry.
        /// The server accepts new items from a former leader for a short time and holds them for the deck.
        /// </summary>
        private void SendUnpublishedItems()
        {
            if (_blockedDeckSpawns.Count == 0 && _authorSpawnRetries.Count == 0) return;
            var waiting = new HashSet<ItemEntry>(_authorSpawnRetries);
            foreach (var pair in _blockedDeckSpawns)
                if (_byInstanceId.TryGetValue(pair.Key, out var entry) && ReferenceEquals(entry.Item, pair.Value.Item))
                    waiting.Add(entry);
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
            foreach (var item in _pendingClientItems.TakeUnanswered(item => item != null &&
                !_pendingBeltWithdrawals.Contains(item) && !InPersonalInventory(item) &&
                _byItem.TryGetValue(item, out var known) && IsCurrentItemEntry(known) && !_tombstones.Contains(known.InstanceId)))
            {
                if (_pendingHeldItem == item) _pendingHeldItem = null;
                _droppedBeforeBind.Remove(item);
                TryPublishAuthor(_byItem[item]);
            }
        }
    }
}
