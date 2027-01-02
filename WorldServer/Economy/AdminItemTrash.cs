using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>Items that an admin threw away and can bring back. The world keeps a tombstone of each,
    /// the complete rows are in one private record of the server.</summary>
    internal static class AdminItemTrash
    {
        internal const string Key = "admin-item-trash:v1";
        internal const int MaxRows = 1000, MaxBatch = 50;
        private const byte Version = 1;
        internal const byte ItemVersion = 7;

        internal sealed class Entry
        {
            internal Guid Id;
            internal long UtcMs;
            internal string Note = "";
            internal ItemRecord[] Rows = Array.Empty<ItemRecord>(); // parent first
        }

        internal static bool IsReserved(string key) => string.Equals(key, Key, StringComparison.Ordinal);

        internal static List<Entry> Read(WorldDatabase db)
        {
            var result = new List<Entry>();
            if (!db.Sidecars.TryGetValue(Key, out byte[] bytes) || bytes == null) return result;
            using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
            {
                if (reader.ReadByte() != Version) throw new InvalidDataException("Unknown item trash version.");
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxRows) throw new InvalidDataException("Invalid item trash.");
                for (int i = 0; i < count; i++) result.Add(ReadEntry(reader));
                if (reader.BaseStream.Position != bytes.Length) throw new InvalidDataException("Invalid item trash length.");
            }
            return result;
        }

        internal static void Write(WorldDatabase db, IReadOnlyList<Entry> entries)
        {
            if (entries.Count == 0) { db.Sidecars.Remove(Key); return; }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Version);
                writer.Write(entries.Count);
                for (int i = 0; i < entries.Count; i++) WriteEntry(writer, entries[i]);
                writer.Flush();
                db.Sidecars[Key] = stream.ToArray();
            }
        }

        internal static int CountRows(IReadOnlyList<Entry> entries)
        {
            int rows = 0;
            for (int i = 0; i < entries.Count; i++) rows += entries[i].Rows.Length;
            return rows;
        }

        internal static void WriteEntry(BinaryWriter writer, Entry entry)
        {
            writer.Write(entry.Id.ToByteArray());
            writer.Write(entry.UtcMs);
            writer.Write(entry.Note ?? "");
            writer.Write(ItemVersion);
            writer.Write(entry.Rows.Length);
            foreach (ItemRecord row in entry.Rows) WorldDatabase.WriteItem(writer, row, ItemVersion);
        }

        internal static Entry ReadEntry(BinaryReader reader)
        {
            var entry = new Entry { Id = new Guid(reader.ReadBytes(16)), UtcMs = reader.ReadInt64(), Note = reader.ReadString() };
            entry.Rows = ReadRows(reader);
            return entry;
        }

        internal static ItemRecord[] ReadRows(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            int count = reader.ReadInt32();
            if (version != ItemVersion || count < 1 || count > MaxRows) throw new InvalidDataException("Invalid item trash rows.");
            var rows = new ItemRecord[count];
            for (int i = 0; i < count; i++) rows[i] = WorldDatabase.ReadItem(reader, version);
            return rows;
        }
    }

    public sealed partial class EconomyEngine
    {
        /// <summary>One record and one receipt, also for a batch.</summary>
        internal void CommitAdminItemTrash(string operationId, string fingerprint, long nowUtcMs, IReadOnlyList<AdminItemTrash.Entry> entries)
        {
            CommitAdminItemRecord(CrewMutationSubOp.AdminItemTrash, operationId, fingerprint, nowUtcMs, ApplyAdminItemTrash, w =>
            {
                w.Write(entries.Count);
                for (int i = 0; i < entries.Count; i++) AdminItemTrash.WriteEntry(w, entries[i]);
            });
        }

        private void ApplyAdminItemTrash(BinaryReader br)
        {
            ReadAdminItemHeader(br, out string operation, out string fingerprint, out long now);
            int count = br.ReadInt32();
            if (count < 1 || count > AdminItemTrash.MaxBatch) throw new InvalidDataException("Invalid AdminItemTrash count.");
            var added = new List<AdminItemTrash.Entry>(count);
            for (int i = 0; i < count; i++) added.Add(AdminItemTrash.ReadEntry(br));
            if (FindAdminReceipt(_db, operation) != null) return;

            var ids = new HashSet<uint>();
            foreach (AdminItemTrash.Entry entry in added)
                foreach (ItemRecord saved in entry.Rows)
                {
                    ids.Add(saved.ItemId);
                    ClearBeltReference(_db, saved.ItemId);
                    // The last checkpoint may be older than the item.
                    if (!_db.Items.TryGetValue(saved.ItemId, out ItemRecord item) || item == null)
                        _db.Items[saved.ItemId] = item = saved.Clone();
                    KeepNextItemIdAbove(saved.ItemId);
                    item.ItemRevision = Math.Max(item.ItemRevision, saved.ItemRevision);
                    item.LifecycleRevision = Math.Max(item.LifecycleRevision, saved.LifecycleRevision);
                    item.BeforeSale = null;
                    TombstoneItemRecord(item, "AdminTrashed", now);
                    _db.PrefabAuthority?.Hidden.Remove(saved.ItemId);
                }
            RemoveItemsFromContracts(_db, ids);
            var all = AdminItemTrash.Read(_db);
            all.AddRange(added);
            AdminItemTrash.Write(_db, all);
            if (_replayingWal) RecordReplayedEntityPrune(Guid.Empty, null, null, ids);
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        /// <summary>Returns the new item numbers, parent first. The old numbers stay tombstones:
        /// a client that was away must not take the restored item for the old one.</summary>
        internal uint[] CommitAdminItemRestore(string operationId, string fingerprint, long nowUtcMs, Guid entryId,
            ItemPlacementKind placement, Guid vesselId, Vector3 pos)
        {
            lock (_txLock)
            {
                AdminItemTrash.Entry entry = AdminItemTrash.Read(_db).Find(e => e.Id == entryId);
                if (entry == null) throw new InvalidOperationException("The trash entry is gone.");
                foreach (var row in entry.Rows)
                    if (!_db.AllowsPrefab(row.PrefabIndex))
                        throw new InvalidOperationException("Cannot restore item with unknown prefab #" + row.PrefabIndex + ". Require its mod first.");
                uint[] ids = PeekNextItemIds(entry.Rows.Length);
                var renamed = new Dictionary<uint, uint>();
                for (int i = 0; i < ids.Length; i++) renamed[entry.Rows[i].ItemId] = ids[i];
                var rows = new ItemRecord[ids.Length];
                for (int i = 0; i < ids.Length; i++)
                {
                    ItemRecord row = entry.Rows[i].Clone();
                    row.ItemId = ids[i];
                    row.VesselId = vesselId;
                    row.HolderPlayerId = Guid.Empty;
                    row.SlotKey = 0;
                    row.SceneKey = "";
                    row.TombstoneReason = "";
                    row.ItemRevision = row.LifecycleRevision = 1;
                    row.LastTickUtcMs = nowUtcMs;
                    row.LastConfirmedKind = vesselId != Guid.Empty ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
                    row.LastConfirmedVesselId = vesselId;
                    row.LastConfirmedSceneKey = "";
                    row.LastConfirmedPos = pos;
                    row.LastConfirmedRot = Quaternion.identity;
                    if (HasLostOwner(_db, row)) ItemAccessPolicyEngine.SetAccess(row, ItemAccessMode.Public, Guid.Empty);
                    if (i == 0)
                    {
                        row.Placement = placement;
                        row.ParentItemId = 0u;
                        row.LocalPos = pos;
                        row.LocalRot = Quaternion.identity;
                        row.Nailed = false;
                    }
                    else row.ParentItemId = renamed[row.ParentItemId];
                    rows[i] = row;
                }
                CommitAdminItemRecord(CrewMutationSubOp.AdminItemRestore, operationId, fingerprint, nowUtcMs, ApplyAdminItemRestore, w =>
                {
                    w.Write(entryId.ToByteArray());
                    w.Write(AdminItemTrash.ItemVersion);
                    w.Write(rows.Length);
                    foreach (ItemRecord row in rows) WorldDatabase.WriteItem(w, row, AdminItemTrash.ItemVersion);
                });
                return ids;
            }
        }

        private void ApplyAdminItemRestore(BinaryReader br)
        {
            ReadAdminItemHeader(br, out string operation, out string fingerprint, out _);
            var entryId = new Guid(br.ReadBytes(16));
            ItemRecord[] rows = AdminItemTrash.ReadRows(br);
            if (FindAdminReceipt(_db, operation) != null) return;

            var oldCargo = new List<uint>();
            foreach (ItemRecord row in rows)
            {
                _db.Items[row.ItemId] = row;
                KeepNextItemIdAbove(row.ItemId);
                // Its mission is closed. It must not count for the next one in the same slot, nor become goods for sale.
                if (row.MissionIndex >= 0) oldCargo.Add(row.ItemId);
            }
            LegacyMissionCargoFence.Record(_db, oldCargo.ToArray());
            var left = AdminItemTrash.Read(_db);
            left.RemoveAll(e => e.Id == entryId);
            AdminItemTrash.Write(_db, left);
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        /// <summary>The entries are gone for good. The tombstones of their items stay.</summary>
        internal void CommitAdminItemTrashEmpty(string operationId, string fingerprint, long nowUtcMs, Guid[] entryIds)
        {
            CommitAdminItemRecord(CrewMutationSubOp.AdminItemTrashEmpty, operationId, fingerprint, nowUtcMs, ApplyAdminItemTrashEmpty, w =>
            {
                w.Write(entryIds.Length);
                foreach (Guid id in entryIds) w.Write(id.ToByteArray());
            });
        }

        private void ApplyAdminItemTrashEmpty(BinaryReader br)
        {
            ReadAdminItemHeader(br, out string operation, out string fingerprint, out _);
            int count = br.ReadInt32();
            if (count < 1 || count > AdminItemTrash.MaxRows) throw new InvalidDataException("Invalid AdminItemTrashEmpty count.");
            var gone = new HashSet<Guid>();
            for (int i = 0; i < count; i++) gone.Add(new Guid(br.ReadBytes(16)));
            if (FindAdminReceipt(_db, operation) != null) return;
            var left = AdminItemTrash.Read(_db);
            left.RemoveAll(e => gone.Contains(e.Id));
            AdminItemTrash.Write(_db, left);
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        internal static bool HasLostOwner(WorldDatabase db, ItemRecord row) =>
            row.AccessMode == ItemAccessMode.Personal && !db.Players.ContainsKey(row.OwnerPlayerId) ||
            row.AccessMode == ItemAccessMode.Crew && !db.Crews.ContainsKey(row.OwnerCrewId);

        private void KeepNextItemIdAbove(uint id)
        {
            if (_db.NextItemId <= id && id < 0x80000000u) _db.NextItemId = id + 1u;
        }

        private void CommitAdminItemRecord(CrewMutationSubOp subOp, string operationId, string fingerprint, long nowUtcMs,
            Action<BinaryReader> apply, Action<BinaryWriter> body)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operationId ?? "");
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write((byte)1); // record version
                    body(w);
                });
                CommitCrewMutation(Guid.Empty, subOp, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        apply(reader);
                });
            }
        }

        private static void ReadAdminItemHeader(BinaryReader br, out string operation, out string fingerprint, out long now)
        {
            operation = br.ReadString();
            fingerprint = br.ReadString();
            now = br.ReadInt64();
            if (br.ReadByte() != 1) throw new InvalidDataException("Unknown admin item record version.");
        }
    }
}
