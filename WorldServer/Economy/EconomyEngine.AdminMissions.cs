using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>What an admin did to one mission, as values after the change. A replay calculates nothing.</summary>
    internal sealed class AdminMissionChange
    {
        internal const byte Rebind = 1, Settle = 2, Cancel = 3;

        internal struct ReputationAfter
        {
            internal Guid Player;
            internal byte Region;
            internal int Value;
        }

        internal byte Kind;
        internal Guid Crew;
        internal byte Slot;
        internal MissionEntry[] Journal = Array.Empty<MissionEntry>();
        internal byte[] Freight; // null: the mission has no record of its crates (any more)
        internal ItemRecord[] Rows = Array.Empty<ItemRecord>();
        internal uint[] Release = Array.Empty<uint>(); // no longer cargo of a closed mission
        internal Guid Treasury, Player; // whose wallet
        internal int Currency = -1, Balance;
        internal ReputationAfter[] Reputation = Array.Empty<ReputationAfter>();

        internal void Write(BinaryWriter w)
        {
            w.Write(Kind);
            w.Write(Crew.ToByteArray());
            w.Write(Slot);
            w.Write((byte)Journal.Length);
            foreach (MissionEntry entry in Journal) WorldDatabase.WriteSavedMission(w, entry);
            w.Write(Freight?.Length ?? -1);
            if (Freight != null) w.Write(Freight);
            w.Write(AdminItemTrash.ItemVersion);
            w.Write(Rows.Length);
            foreach (ItemRecord row in Rows) WorldDatabase.WriteItem(w, row, AdminItemTrash.ItemVersion);
            w.Write(Release.Length);
            foreach (uint id in Release) w.Write(id);
            w.Write(Treasury.ToByteArray());
            w.Write(Player.ToByteArray());
            w.Write(Currency);
            w.Write(Balance);
            w.Write(Reputation.Length);
            foreach (ReputationAfter rep in Reputation)
            {
                w.Write(rep.Player.ToByteArray());
                w.Write(rep.Region);
                w.Write(rep.Value);
            }
        }

        internal static AdminMissionChange Read(BinaryReader r)
        {
            int Count(int max)
            {
                int n = r.ReadInt32();
                if (n < 0 || n > max) throw new InvalidDataException("Invalid admin mission record.");
                return n;
            }
            var change = new AdminMissionChange { Kind = r.ReadByte(), Crew = new Guid(r.ReadBytes(16)), Slot = r.ReadByte(), Journal = new MissionEntry[r.ReadByte()] };
            if (change.Kind < Rebind || change.Kind > Cancel || change.Journal.Length > CrewMissionStateMsg.MaxMissions)
                throw new InvalidDataException("Invalid admin mission record.");
            for (int i = 0; i < change.Journal.Length; i++) change.Journal[i] = WorldDatabase.ReadSavedMission(r);
            int length = r.ReadInt32();
            if (length > 65536) throw new InvalidDataException("Invalid admin mission freight.");
            if (length >= 0) change.Freight = r.ReadBytes(length);
            if (r.ReadByte() != AdminItemTrash.ItemVersion) throw new InvalidDataException("Invalid admin mission items.");
            change.Rows = new ItemRecord[Count(1000)];
            for (int i = 0; i < change.Rows.Length; i++) change.Rows[i] = WorldDatabase.ReadItem(r, AdminItemTrash.ItemVersion);
            change.Release = new uint[Count(1000)];
            for (int i = 0; i < change.Release.Length; i++) change.Release[i] = r.ReadUInt32();
            change.Treasury = new Guid(r.ReadBytes(16));
            change.Player = new Guid(r.ReadBytes(16));
            change.Currency = r.ReadInt32();
            change.Balance = r.ReadInt32();
            if (change.Currency < -1 || change.Currency > 3) throw new InvalidDataException("Invalid admin mission currency.");
            change.Reputation = new ReputationAfter[Count(100000)];
            for (int i = 0; i < change.Reputation.Length; i++)
                change.Reputation[i] = new ReputationAfter { Player = new Guid(r.ReadBytes(16)), Region = r.ReadByte(), Value = r.ReadInt32() };
            return change;
        }
    }

    public sealed partial class EconomyEngine
    {
        /// <summary>The crates a mission knows by number. False when it was accepted without a record.
        /// fits: the record still describes the mission in the journal.</summary>
        internal static bool TryFreight(WorldDatabase db, Guid crew, MissionEntry entry, out Guid id, out uint[] items, out bool fits)
        {
            Freight freight = ReadFreight(db, crew, entry.MissionIndex);
            id = freight?.Id ?? Guid.Empty;
            items = freight?.Items.ToArray() ?? Array.Empty<uint>();
            fits = freight == null || freight.Matches(entry);
            return freight != null;
        }

        /// <summary>The rows of a closed mission. What is gone already is written too: the last save may not know it.</summary>
        internal static ItemRecord[] CloseCrates(WorldDatabase db, IEnumerable<uint> listed, IEnumerable<ItemRecord> crates, string reason, long nowUtcMs)
        {
            var rows = new List<ItemRecord>();
            foreach (uint id in listed.Union(crates.Select(c => c.ItemId)))
            {
                if (!db.Items.TryGetValue(id, out ItemRecord item) || item == null) continue;
                ItemRecord row = item.Clone();
                if (row.Placement != ItemPlacementKind.Tombstone) TombstoneItemRecord(row, reason, nowUtcMs);
                rows.Add(row);
            }
            return rows.ToArray();
        }

        /// <summary>The reputation of everybody in the crew after a reward, as ApplyCrewReputationInternal gives it.</summary>
        internal static AdminMissionChange.ReputationAfter[] ReputationWith(WorldDatabase db, CrewRecord crew, int gain, IEnumerable<int> regions)
        {
            var after = new List<AdminMissionChange.ReputationAfter>();
            foreach (Guid id in crew.MemberPlayerIds)
                if (db.Players.TryGetValue(id, out PlayerRecord member) && member != null)
                    foreach (int region in regions)
                    {
                        int now = member.Reputation != null && region < member.Reputation.Length ? member.Reputation[region] : 0;
                        after.Add(new AdminMissionChange.ReputationAfter { Player = id, Region = (byte)region, Value = Math.Max(0, Math.Min(999999, SaturatingAdd(now, gain))) });
                    }
            return after.ToArray();
        }

        /// <summary>Places of the record that no crate fills: never issued, or lost on the way.</summary>
        internal static int FreeFreightPlaces(WorldDatabase db, MissionEntry entry, uint[] items) =>
            entry.GoodCount - items.Length + items.Count(id => LostFreight(db, id) != 0);

        // 2: gone, but not by a delivery. 1: the world forgot it, so a delivery is possible too. 0: here or delivered.
        private static int LostFreight(WorldDatabase db, uint id) =>
            !db.Items.TryGetValue(id, out ItemRecord item) || item == null ? 1 :
            item.Placement == ItemPlacementKind.Tombstone && item.TombstoneReason != "MissionDeliver" ? 2 : 0;

        /// <summary>The record with more crates in it, in the places of the lost ones first. Null without a record.</summary>
        internal static byte[] FreightWith(WorldDatabase db, Guid crew, int slot, IReadOnlyList<uint> added)
        {
            Freight freight = ReadFreight(db, crew, slot);
            if (freight == null) return null;
            foreach (uint id in added)
            {
                int place = freight.Items.FindIndex(old => LostFreight(db, old) == 2);
                if (place < 0 && freight.Items.Count >= freight.Accepted.GoodCount) place = freight.Items.FindIndex(old => LostFreight(db, old) == 1);
                if (place >= 0) freight.Items[place] = id;
                else freight.Items.Add(id);
            }
            return EncodeFacts(freight.Write);
        }

        internal void CommitAdminMissionChange(string operationId, string fingerprint, long nowUtcMs, AdminMissionChange change) =>
            CommitAdminItemRecord(CrewMutationSubOp.AdminMissionChange, operationId, fingerprint, nowUtcMs, ApplyAdminMissionChange, change.Write);

        private void ApplyAdminMissionChange(BinaryReader br)
        {
            ReadAdminItemHeader(br, out string operation, out string fingerprint, out _);
            AdminMissionChange change = AdminMissionChange.Read(br);
            if (FindAdminReceipt(_db, operation) != null) return;

            if (_db.Crews.TryGetValue(change.Crew, out CrewRecord crew))
            {
                crew.SavedMissions.Clear();
                crew.SavedMissions.AddRange(change.Journal);
            }
            string key = FreightKey(change.Crew, change.Slot);
            if (change.Freight != null) _db.Sidecars[key] = change.Freight;
            else _db.Sidecars.Remove(key);
            foreach (ItemRecord row in change.Rows)
            {
                _db.Items[row.ItemId] = row;
                if (_replayingWal && row.Placement == ItemPlacementKind.Tombstone) ReplayedItemMoves.Add(row.ItemId);
                if (row.Placement == ItemPlacementKind.Tombstone) ClearBeltReference(_db, row.ItemId);
                KeepNextItemIdAbove(row.ItemId);
            }
            LegacyMissionCargoFence.Release(_db, change.Release);
            if (change.Currency >= 0)
            {
                if (change.Treasury != Guid.Empty)
                {
                    if (_db.Crews.TryGetValue(change.Treasury, out CrewRecord treasury)) treasury.Treasury[change.Currency] = change.Balance;
                }
                else if (_db.Players.TryGetValue(change.Player, out PlayerRecord payee)) payee.Currencies[change.Currency] = change.Balance;
            }
            foreach (AdminMissionChange.ReputationAfter rep in change.Reputation)
            {
                if (!_db.Players.TryGetValue(rep.Player, out PlayerRecord member)) continue;
                if (member.Reputation == null || member.Reputation.Length < 8) Array.Resize(ref member.Reputation, 8);
                if (rep.Region < 8) member.Reputation[rep.Region] = rep.Value;
            }
            RecordAdminReceipt(_db, operation, fingerprint);
        }
    }
}
