using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // Only native accepts that explicitly negotiated this feature have a record.
        // Never reconstruct one from prefab/slot/position, especially on old saves.
        private static string FreightKey(Guid crew, int slot) => "freight:v1:" + crew.ToString("N") + ":" + slot;
        private sealed class Freight
        {
            public Guid Id;
            public MissionEntry Accepted;
            public readonly List<uint> Items = new List<uint>();

            public bool Matches(MissionEntry current)
            {
                current.DeliveredGoods = 0;
                return Accepted.Equals(current);
            }

            public void Write(BinaryWriter w)
            {
                w.Write(Id.ToByteArray());
                WorldDatabase.WriteSavedMission(w, Accepted);
                w.Write(Items.Count);
                foreach (uint item in Items) w.Write(item);
            }

            public static Freight Read(BinaryReader r)
            {
                var f = new Freight { Id = new Guid(r.ReadBytes(16)), Accepted = WorldDatabase.ReadSavedMission(r) };
                int n = r.ReadInt32();
                if (f.Id == Guid.Empty || f.Accepted.MissionIndex >= 5 || f.Accepted.GoodCount < 1 ||
                    f.Accepted.GoodCount > 256 || n < 0 || n > f.Accepted.GoodCount)
                    throw new InvalidDataException("Invalid freight binding.");
                for (int i = 0; i < n; i++)
                {
                    uint item = r.ReadUInt32();
                    if (item == 0 || f.Items.Contains(item)) throw new InvalidDataException("Invalid freight item.");
                    f.Items.Add(item);
                }
                return f;
            }
        }

        private static Freight ReadFreight(WorldDatabase db, Guid crew, int slot)
        {
            if (!db.Sidecars.TryGetValue(FreightKey(crew, slot), out var bytes)) return null;
            using var r = new BinaryReader(new MemoryStream(bytes, false));
            return Freight.Read(r);
        }

        internal static bool MatchesFreight(WorldDatabase db, Guid crew, MissionEntry entry, ItemRecord item)
        {
            var f = ReadFreight(db, crew, entry.MissionIndex);
            return f == null || (f.Matches(entry) && f.Items.Contains(item.ItemId) && item.AccessMode != ItemAccessMode.Public);
        }

        /// <summary>recorded: the mission knows its own crates by number.</summary>
        internal static bool FreightLists(WorldDatabase db, Guid crew, int slot, uint item, out bool recorded)
        {
            Freight freight = ReadFreight(db, crew, slot);
            recorded = freight != null;
            return recorded && freight.Items.Contains(item);
        }

        internal Guid FreightId(Guid crew, int slot) => ReadFreight(_db, crew, slot)?.Id ?? Guid.Empty;

        // Count all issued identities, not just live crates: delivered goods
        // still fill their original issue and cannot be minted again.
        internal int RemainingFreight(Guid crew, int slot, Guid generation, int prefab)
        {
            var f = ReadFreight(_db, crew, slot);
            return f != null && f.Id == generation && f.Accepted.GoodPrefabIndex == prefab &&
                _db.Crews.TryGetValue(crew, out var owner) && owner.SavedMissions.Any(f.Matches)
                ? f.Accepted.GoodCount - f.Items.Count : 0;
        }

        internal Guid ProjectFreight(Guid crew, MissionEntry entry, out uint[] liveItems)
        {
            liveItems = Array.Empty<uint>();
            var freight = ReadFreight(_db, crew, entry.MissionIndex);
            if (freight == null) return Guid.Empty;
            if (freight.Matches(entry))
            {
                liveItems = freight.Items.Where(id =>
                    _db.Items.TryGetValue(id, out var item) && item != null &&
                    item.Placement != ItemPlacementKind.Tombstone &&
                    item.PrefabIndex == entry.GoodPrefabIndex && item.MissionIndex == entry.MissionIndex &&
                    (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == crew ||
                     item.AccessMode == ItemAccessMode.Personal &&
                        _db.Players.TryGetValue(item.OwnerPlayerId, out var owner) && owner.CrewId == crew)).ToArray();
            }
            return freight.Id;
        }

        internal bool IsBoundFreightItem(ItemRecord item)
        {
            if (item.MissionIndex < 0) return false;
            Guid crew = item.OwnerCrewId;
            if (item.AccessMode == ItemAccessMode.Personal && _db.Players.TryGetValue(item.OwnerPlayerId, out var owner))
                crew = owner.CrewId;
            return crew != Guid.Empty && ReadFreight(_db, crew, item.MissionIndex)?.Items.Contains(item.ItemId) == true;
        }

        private uint[] CollectClosedLegacyFreight(CrewRecord crew, MissionEntry[] remaining)
        {
            // An occupied slot replaced by another legacy snapshot is not in
            // itself proof of cancellation; only close an explicitly removed slot.
            var closed = crew.SavedMissions.Where(m => m.ModFlags == 0 &&
                m.GoodCount > 0 && FreightId(crew.CrewId, m.MissionIndex) == Guid.Empty &&
                !remaining.Any(next => next.MissionIndex == m.MissionIndex)).ToArray();
            if (closed.Length == 0) return Array.Empty<uint>();
            return _db.Items.Values.Where(item => item.Placement != ItemPlacementKind.Tombstone &&
                    (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == crew.CrewId ||
                     item.AccessMode == ItemAccessMode.Personal &&
                        _db.Players.TryGetValue(item.OwnerPlayerId, out var owner) && owner.CrewId == crew.CrewId) &&
                    closed.Any(m => m.MissionIndex == item.MissionIndex && m.GoodPrefabIndex == item.PrefabIndex))
                .Select(item => item.ItemId).OrderBy(id => id).ToArray();
        }

        private void MoveFreight(CrewRecord oldCrew, CrewRecord target, MissionEntry original, byte newSlot, Guid playerId)
        {
            var f = ReadFreight(_db, oldCrew.CrewId, original.MissionIndex);
            if (f == null || !f.Matches(original)) return;
            f.Accepted.MissionIndex = newSlot;
            _db.Sidecars[FreightKey(target.CrewId, newSlot)] = EncodeFacts(f.Write);
            foreach (uint id in f.Items)
            {
                if (!_db.Items.TryGetValue(id, out var row) || row.MissionIndex != original.MissionIndex ||
                    row.PrefabIndex != original.GoodPrefabIndex || row.AccessMode == ItemAccessMode.Public ||
                    (row.AccessMode == ItemAccessMode.Crew && row.OwnerCrewId != oldCrew.CrewId) ||
                    (row.AccessMode == ItemAccessMode.Personal && row.OwnerPlayerId != playerId)) continue;
                row.MissionIndex = newSlot;
                SetAccess(row, ItemAccessMode.Crew, target.CrewId);
                if (!_replayingWal && row.Placement != ItemPlacementKind.Tombstone) ReassignedCargo.Add(row);
            }
        }

        // Record the offline set once. Replay cannot infer it from current connections.
        internal void ExtendOfflineMissions(int previousDay, List<Guid> offline)
        {
            lock (_txLock)
            {
                var facts = EncodeFacts(w =>
                {
                    w.Write(previousDay);
                    w.Write(_db.GameDay);
                    w.Write(_db.TimeOfDay);
                    w.Write(offline.Count);
                    foreach (var id in offline) w.Write(id.ToByteArray());
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.OfflineMissionDays,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), w => w.Write(facts), () =>
                    {
                        using var reader = new BinaryReader(new MemoryStream(facts, false));
                        ApplyOfflineMissionDays(reader);
                    });
            }
        }

        private void ApplyOfflineMissionDays(BinaryReader r)
        {
            int before = r.ReadInt32(), day = r.ReadInt32();
            float hour = r.ReadSingle();
            int count = r.ReadInt32();
            if (before < 0 || day <= before || !(hour >= 0 && hour < 24) ||
                count < 1 || count > _db.Crews.Count || r.BaseStream.Length - r.BaseStream.Position != 16L * count)
                throw new InvalidDataException("Invalid offline mission calendar.");
            // Recover the clock boundary with its extensions after a crash, so
            // the same midnight cannot grant extra days on the next boot.
            _db.GameDay = day;
            _db.TimeOfDay = hour;
            for (int i = 0; i < count; ++i)
            {
                var crew = _db.Crews[new Guid(r.ReadBytes(16))];
                for (int j = 0; j < crew.SavedMissions.Count; ++j)
                {
                    var entry = crew.SavedMissions[j];
                    if (entry.PostalKind != 0 || entry.GoodCount <= 0) continue;
                    var freight = ReadFreight(_db, crew.CrewId, entry.MissionIndex);
                    if (freight != null && !freight.Matches(entry))
                        throw new InvalidDataException("Mission and bound cargo disagree.");
                    entry.DueDay = (int)Math.Min(int.MaxValue, (long)entry.DueDay + day - before);
                    crew.SavedMissions[j] = entry;
                    if (freight == null) continue;
                    freight.Accepted.DueDay = entry.DueDay;
                    _db.Sidecars[FreightKey(crew.CrewId, entry.MissionIndex)] = EncodeFacts(freight.Write);
                }
            }
        }

        internal bool AcceptFreight(PlayerRecord actor, CrewRecord crew, MissionEntry mission, Guid id, long now)
        {
            lock (_txLock)
            {
                if (id == Guid.Empty || actor.CrewId != crew.CrewId || mission.GoodCount < 1 || mission.GoodCount > 256 ||
                    mission.DeliveredGoods != 0 || mission.ModFlags != 0 || mission.PostalKind != 0 ||
                    crew.SavedMissions.Any(m => m.MissionIndex == mission.MissionIndex || FreightId(crew.CrewId, m.MissionIndex) == id) ||
                    FreightId(crew.CrewId, mission.MissionIndex) != Guid.Empty) return false;
                CommitFreight(actor.PlayerId, crew.CrewId, new Freight { Id = id, Accepted = mission }, now, null, -1, 0);
                return true;
            }
        }

        // Port.DoSpawnGoods yields between individual creates. A gameplay spawn is
        // admitted only once, while its original acceptance is still current.
        internal bool RegisterFreight(PlayerRecord actor, ItemRecord item, Guid id, long now, out bool complete)
        {
            complete = false;
            lock (_txLock)
            {
                var f = ReadFreight(_db, actor.CrewId, item.MissionIndex);
                if (f == null || f.Id != id || !_db.Crews.TryGetValue(actor.CrewId, out var crew) ||
                    !crew.SavedMissions.Any(f.Matches) || item.PrefabIndex != f.Accepted.GoodPrefabIndex ||
                    _db.Items.ContainsKey(item.ItemId) || f.Items.Contains(item.ItemId) || f.Items.Count >= f.Accepted.GoodCount ||
                    item.AccessMode == ItemAccessMode.Public || !CanUse(actor, item)) return false;
                f.Items.Add(item.ItemId);
                CommitFreight(actor.PlayerId, crew.CrewId, f, now, new[] { item }, -1, 0);
                complete = f.Items.Count == f.Accepted.GoodCount;
                return true;
            }
        }

        internal bool CancelFreight(PlayerRecord actor, CrewRecord crew, MissionEntry mission, Guid id, int region,
            long now, Func<ItemRecord, bool> protectedItem, out ItemRecord[] retired)
        {
            retired = null;
            lock (_txLock)
            {
                var f = ReadFreight(_db, crew.CrewId, mission.MissionIndex);
                if (actor.CrewId != crew.CrewId || f == null || f.Id != id || !f.Matches(mission) ||
                    !crew.SavedMissions.Contains(mission) || region < 0 || region >= 4) return false;
                var removals = new List<ItemRecord>();
                foreach (uint item in f.Items)
                {
                    if (!_db.Items.TryGetValue(item, out var row) || row.PrefabIndex != mission.GoodPrefabIndex ||
                        row.MissionIndex != mission.MissionIndex || row.AccessMode == ItemAccessMode.Public || !CanUse(actor, row))
                        return false;
                    // A transient despawn may postdate the last durable checkpoint.
                    // Replay must not resurrect it after the binding is gone.
                    if (row.Placement == ItemPlacementKind.Tombstone)
                    {
                        removals.Add(row.Clone());
                        continue;
                    }
                    if (row.Placement != ItemPlacementKind.WorldShore && row.Placement != ItemPlacementKind.VesselDeck ||
                        row.Nailed || row.ParentItemId != 0 || row.HolderPlayerId != Guid.Empty || protectedItem(row) ||
                        _db.Contracts.Values.Any(c => !c.Completed && c.CargoItemIds.Contains(item))) return false;
                    var tombstone = row.Clone();
                    tombstone.Placement = ItemPlacementKind.Tombstone;
                    tombstone.TombstoneReason = "MissionAbandon";
                    tombstone.ItemRevision++;
                    tombstone.LifecycleRevision++;
                    tombstone.LastTickUtcMs = now;
                    removals.Add(tombstone);
                }
                if (_db.Items.Values.Any(i => i.Placement != ItemPlacementKind.Tombstone && i.ParentItemId != 0 &&
                    f.Items.Contains(i.ParentItemId))) return false;
                // Mission.EndMission subtracts 100 per missing crate in the origin region.
                // Its insurance calculation is logged, not debited from the wallet.
                int current = actor.Reputation != null && actor.Reputation.Length > region ? actor.Reputation[region] : 0;
                int reputation = Math.Max(0, current - 100 * (mission.GoodCount - mission.DeliveredGoods));
                retired = removals.ToArray();
                CommitFreight(actor.PlayerId, crew.CrewId, f, now, retired, region, reputation);
                return true;
            }
        }

        // One WAL fact for either accept, spawn+binding, or cancel+exact
        // tombstones+native reputation. Checkpoints include the same sidecar.
        private void CommitFreight(Guid actor, Guid crew, Freight freight, long now, ItemRecord[] items, int region, int reputation)
        {
            var facts = EncodeFacts(w =>
            {
                w.Write(actor.ToByteArray());
                w.Write(crew.ToByteArray());
                freight.Write(w);
                w.Write(region);
                w.Write(reputation);
                w.Write(items?.Length ?? 0);
                if (items != null) foreach (var item in items) WorldDatabase.WriteItem(w, item, 7);
            });
            CommitCrewMutation(actor, CrewMutationSubOp.BoundMissionCargo, now, w => w.Write(facts), () =>
            {
                using var r = new BinaryReader(new MemoryStream(facts, false));
                ApplyFreightChange(r);
            });
        }

        private void ApplyFreightChange(BinaryReader r)
        {
            Guid actor = new Guid(r.ReadBytes(16));
            Guid crewId = new Guid(r.ReadBytes(16));
            var f = Freight.Read(r);
            int region = r.ReadInt32(), rep = r.ReadInt32(), count = r.ReadInt32();
            if (region < -1 || region >= 4 || rep < 0 || count < 0 || count > f.Items.Count ||
                (region < 0 && count != (f.Items.Count == 0 ? 0 : 1)))
                throw new InvalidDataException("Invalid freight mutation.");
            var rows = new ItemRecord[count];
            for (int i = 0; i < count; i++)
            {
                var row = rows[i] = WorldDatabase.ReadItem(r, 7);
                if (!f.Items.Contains(row.ItemId) || row.PrefabIndex != f.Accepted.GoodPrefabIndex ||
                    row.MissionIndex != f.Accepted.MissionIndex || (row.Placement == ItemPlacementKind.Tombstone) != (region >= 0))
                    throw new InvalidDataException("Invalid freight item mutation.");
            }

            var crew = _db.Crews[crewId];
            string key = FreightKey(crewId, f.Accepted.MissionIndex);
            if (region >= 0)
            {
                crew.SavedMissions.RemoveAll(f.Matches);
                _db.Sidecars.Remove(key);
                var player = _db.Players[actor];
                if (player.Reputation == null || player.Reputation.Length < 8) Array.Resize(ref player.Reputation, 8);
                player.Reputation[region] = rep;
            }
            else
            {
                if (f.Items.Count == 0)
                {
                    crew.SavedMissions.Add(f.Accepted);
                    crew.SavedMissions.Sort((a, b) => a.MissionIndex.CompareTo(b.MissionIndex));
                }
                _db.Sidecars[key] = EncodeFacts(f.Write);
            }
            foreach (var row in rows)
            {
                _db.Items[row.ItemId] = row;
                if (_db.NextItemId <= row.ItemId) _db.NextItemId = row.ItemId + 1;
            }
        }
    }
}
