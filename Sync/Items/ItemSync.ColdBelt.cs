using System.Collections;
using System.Collections.Generic;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // Native cold-load can leave an own-belt item loose on the clone after
        // belt slots or vessel parents are rebuilt. Fix only the existing exact
        // instance once the slot is available; never spawn a second copy.
        internal void QueueColdBootstrapBeltRepair(DedicatedClientSession session)
        {
            var bootstrap = session?.Bootstrap.LastBootstrap;
            var behaviour = CoopBehaviour.Instance;
            if (bootstrap == null || bootstrap.Items == null || behaviour == null)
                return;
            var pending = new List<ItemRecord>();
            foreach (var record in bootstrap.Items)
            {
                if (record != null && record.Placement == ItemPlacementKind.PlayerBelt &&
                    record.HolderPlayerId == session.PlayerId && record.ItemId > 0u &&
                    record.ItemId <= int.MaxValue && _serverBeltIds.Contains((int)record.ItemId))
                    pending.Add(record);
            }
            if (pending.Count != 0)
                behaviour.StartCoroutine(RepairColdBootstrapBelt(session, bootstrap, pending));
        }

        private IEnumerator RepairColdBootstrapBelt(DedicatedClientSession session,
            JoinBootstrapData bootstrap, List<ItemRecord> pending)
        {
            ulong sessionId = session.SessionId;
            for (int attempt = 0; attempt < 20 && pending.Count != 0; attempt++)
            {
                if (!ReferenceEquals(CoopBehaviour.Instance?.Dedicated, session) ||
                    session.State != DedicatedClientState.Playing ||
                    session.SessionId != sessionId || !session.IsConnected ||
                    !ReferenceEquals(session.Bootstrap.LastBootstrap, bootstrap))
                    yield break;

                var slots = GPButtonInventorySlot.inventorySlots;
                if (slots != null && !GameState.currentlyLoading)
                {
                    using (InteractionContext.Begin(InteractionSource.Baseline))
                    {
                        for (int i = pending.Count - 1; i >= 0; i--)
                            if (TryRepairColdBeltRecord(pending[i], session.ItemLedger, slots))
                                pending.RemoveAt(i);
                    }
                }
                if (pending.Count != 0)
                    yield return new WaitForSecondsRealtime(0.15f);
            }
            if (pending.Count != 0)
                Plugin.Logger?.LogWarning("[ItemSync] " + pending.Count +
                    " authoritative belt item(s) could not be restored to an available native slot.");
        }

        private bool TryRepairColdBeltRecord(ItemRecord record, ClientItemLedger ledger,
            GPButtonInventorySlot[] slots)
        {
            int id = (int)record.ItemId;
            if (!_serverBeltIds.Contains(id) ||
                !ledger.IsUnchangedColdBeltBaseline(record.ItemId, record.ItemRevision))
                return true; // Superseded, not a pending repair.
            if (record.SlotKey >= slots.Length)
                return false;
            var slot = slots[record.SlotKey];
            if (slot == null)
                return false;
            var item = FindLiveItem(id, record.PrefabIndex);
            if (item == null)
                return false;
            var rigidbody = item.GetItemRigidbody();
            var physicalSlot = rigidbody != null ? rigidbody.GetCurrentInventorySlot() : null;
            if (slot.currentItem == item && physicalSlot == slot.transform)
                return true;
            if (item.held != null || LocalHand(item) ||
                (physicalSlot != null && physicalSlot != slot.transform) ||
                CrateIdOf(item) != 0 || CargoPortOf(item) >= 0 ||
                (_byItem.TryGetValue(item, out var entry) && entry.Revision > record.ItemRevision))
                return true; // A later interaction wins even before its acknowledgement.
            if (slot.currentItem != null && slot.currentItem != item)
                return false; // Never replace an unrelated occupant.
            if (physicalSlot == slot.transform)
            {
                // Restore only the pickup pointer; the native rigidbody is already attached.
                slot.currentItem = item;
                return true;
            }
            if (rigidbody == null || rigidbody.GetBody() == null ||
                item.GetComponent<Collider>() == null || UISoundPlayer.instance == null)
                return false;
            slot.InsertItem(item);
            return slot.currentItem == item && rigidbody.GetCurrentInventorySlot() == slot.transform;
        }
    }
}
