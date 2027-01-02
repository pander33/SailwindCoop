using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Persists per-player port cart ownership independently of the item binary
    // codec so existing v7/v8 checkpoints stay readable and legacy cart items
    // migrate cleanly on load.
    internal static class CargoCarrierOwnership
    {
        internal const string SidecarKey = "item:cargo_carrier_owner.v1";
        private const uint Magic = 0x314F4343u; // CCO1
        private const int RowBytes = 4 + 16;

        internal static bool IsVisibleTo(ItemRecord item, Guid viewerPlayerId)
        {
            if (item == null || WorldServerHost.CargoCarrierIndex(item) < 0) return true;
            if (item.CargoCarrierOwnerPlayerId == Guid.Empty) return true;
            return viewerPlayerId != Guid.Empty && item.CargoCarrierOwnerPlayerId == viewerPlayerId;
        }

        internal static bool CanWithdraw(ItemRecord item, Guid actorPlayerId)
        {
            if (item == null) return false;
            if (WorldServerHost.CargoCarrierIndex(item) < 0) return true;
            if (item.CargoCarrierOwnerPlayerId == Guid.Empty) return true;
            return actorPlayerId != Guid.Empty && item.CargoCarrierOwnerPlayerId == actorPlayerId;
        }

        internal static bool CanStore(WorldDatabase db, ItemOwnershipPolicy policy, PlayerRecord actor, ItemRecord item)
        {
            if (db == null || actor == null || item == null) return false;
            if (policy == ItemOwnershipPolicy.Open) return true;
            var pending = new Queue<ItemRecord>();
            var seen = new HashSet<uint>();
            pending.Enqueue(item);
            while (pending.Count > 0)
            {
                ItemRecord next = pending.Dequeue();
                if (!seen.Add(next.ItemId)) continue;
                if (!ItemAccessPolicyEngine.CanUse(actor, next)) return false;
                foreach (var child in db.Items.Values)
                    if (child != null && child.ParentItemId == next.ItemId && child.Placement == ItemPlacementKind.Container)
                        pending.Enqueue(child);
            }
            return true;
        }

        internal static void SyncOwner(ItemRecord item, Guid depositorPlayerId)
        {
            if (item == null) return;
            if (WorldServerHost.CargoCarrierIndex(item) < 0)
            {
                item.CargoCarrierOwnerPlayerId = Guid.Empty;
                return;
            }
            if (depositorPlayerId != Guid.Empty)
                item.CargoCarrierOwnerPlayerId = depositorPlayerId;
        }

        private static bool RetainsRowForCheckpoint(ItemRecord item) =>
            item != null && item.CargoCarrierOwnerPlayerId != Guid.Empty &&
            WorldServerHost.CargoCarrierIndex(item) >= 0;

        internal static bool HasRowsForCheckpoint(WorldDatabase db)
        {
            foreach (var item in db.Items.Values)
                if (RetainsRowForCheckpoint(item)) return true;
            return false;
        }

        internal static void Save(WorldDatabase db)
        {
            var rows = new List<ItemRecord>();
            foreach (var item in db.Items.Values)
                if (RetainsRowForCheckpoint(item))
                    rows.Add(item);
            if (rows.Count == 0) { db.Sidecars.Remove(SidecarKey); return; }
            rows.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
            using var stream = new MemoryStream(4 + RowBytes * rows.Count);
            using var w = new BinaryWriter(stream);
            w.Write(Magic);
            foreach (var row in rows)
            {
                w.Write(row.ItemId);
                w.Write(row.CargoCarrierOwnerPlayerId.ToByteArray());
            }
            db.Sidecars[SidecarKey] = stream.ToArray();
        }

        internal static void Load(WorldDatabase db)
        {
            var loaded = new HashSet<uint>();
            if (db.Sidecars.TryGetValue(SidecarKey, out var bytes))
            {
                if (bytes == null || bytes.Length < 4 || (bytes.Length - 4) % RowBytes != 0 ||
                    (bytes.Length - 4) / RowBytes > WorldDatabase.MaxStoredItemRecords)
                    throw new InvalidDataException("Invalid cargo carrier ownership sidecar length.");
                using var r = new BinaryReader(new MemoryStream(bytes, false));
                if (r.ReadUInt32() != Magic)
                    throw new InvalidDataException("Invalid cargo carrier ownership sidecar header.");
                uint previous = 0;
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    uint id = r.ReadUInt32();
                    Guid owner = new Guid(r.ReadBytes(16));
                    if (id <= previous || owner == Guid.Empty)
                        throw new InvalidDataException("Invalid cargo carrier ownership row.");
                    previous = id;
                    if (db.Items.TryGetValue(id, out var item) && WorldServerHost.CargoCarrierIndex(item) >= 0)
                    {
                        item.CargoCarrierOwnerPlayerId = owner;
                        loaded.Add(id);
                    }
                }
            }

            foreach (var item in db.Items.Values)
            {
                if (item == null) continue;
                if (WorldServerHost.CargoCarrierIndex(item) < 0)
                {
                    item.CargoCarrierOwnerPlayerId = Guid.Empty;
                    continue;
                }
                if (!loaded.Contains(item.ItemId) && item.CargoCarrierOwnerPlayerId == Guid.Empty &&
                    item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId != Guid.Empty)
                {
                    // Migrate pre-existing personal items already stored in a port cart
                    // into their owner's individual cart; non-personal legacy items stay
                    // accessible until withdrawn.
                    item.CargoCarrierOwnerPlayerId = item.OwnerPlayerId;
                }
            }
        }
    }
}
