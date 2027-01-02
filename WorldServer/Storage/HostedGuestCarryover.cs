using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal sealed class HostedGuestCarryoverReport
    {
        internal int Players, Vessels, Items, MovedToDock;
        internal readonly List<Guid> Told = new List<Guid>(); // guests who got a boat, house or item
        internal readonly List<string> LeftOutSidecars = new List<string>();
    }

    /// <summary>
    /// Host this game makes a new world from the slot each time. This brings the guests of the previous hosted
    /// world and everything its export left behind (<see cref="HostLeftBehind"/>) into the genesis of the new one.
    /// </summary>
    internal static partial class HostedGuestCarryover
    {
        internal const string SidecarKey = "guest_carryover";
        private const uint Magic = 0x52434753u; // "SGCR"
        private const byte Version = 1;
        private const int MaxMarkIds = 65536;

        internal sealed class Mark
        {
            internal Guid SourceWorld;
            internal long SourceGeneration;
            internal Guid[] HostCrewMembers = Array.Empty<Guid>(), Told = Array.Empty<Guid>();
        }

        // One run over the two worlds. Old is a private settled copy, Fresh is changed in place.
        private sealed class Work
        {
            internal WorldDatabase Fresh, Old;
            internal Guid Owner, OldHostCrew, Escrow;
            internal PlayerRecord OldOwner;
            internal Guid[] LeftVessels;
            internal uint[] LeftItems;
            internal IReadOnlyList<MissionEntry> Pending; // the missions which the slot gives to the host crew
            internal readonly HostedGuestCarryoverReport Report = new HostedGuestCarryoverReport();
            internal readonly List<Guid> HostCrewMembers = new List<Guid>();
            internal readonly HashSet<Guid> Carried = new HashSet<Guid>(); // players
            internal readonly HashSet<Guid> CarriedCrews = new HashSet<Guid>(); // crews which kept their id
            // Every old boat that exists in Fresh: a carried one under its own id, one from the slot under its new id.
            internal readonly Dictionary<Guid, VesselRecord> Boats = new Dictionary<Guid, VesselRecord>();
            internal readonly Dictionary<ushort, ushort> BoatIndex = new Dictionary<ushort, ushort>();
            internal readonly HashSet<Guid> CarriedBoats = new HashSet<Guid>();
            internal readonly Dictionary<uint, uint> ItemIds = new Dictionary<uint, uint>();

            internal bool IsHostCrew(Guid crew) => crew != Guid.Empty && crew == OldHostCrew;
            internal Guid CrewOf(Guid player) => Carried.Contains(player) ? Fresh.Players[player].CrewId : Guid.Empty;
        }

        /// <summary>Genesis of an activated Solo import: no players, no operation, an import pending for this owner, no mark.</summary>
        internal static bool CanApplyTo(WorldDatabase fresh, Guid owner) =>
            fresh != null && fresh.LastOperationId == 0 && !fresh.Sidecars.ContainsKey(SidecarKey) &&
            VanillaOwnerImport.IsFreshBoundPrivateTransfer(fresh, owner) &&
            fresh.Crews.ContainsKey(VanillaOwnerImport.PendingAssetCrew(fresh));

        /// <summary>Changes fresh in place. On an exception the caller throws fresh away. previous is never changed.</summary>
        internal static HostedGuestCarryoverReport Apply(WorldDatabase fresh, WorldDatabase previous, long previousGeneration, Guid owner)
        {
            if (previous == null) throw new ArgumentNullException(nameof(previous));
            if (!CanApplyTo(fresh, owner))
                throw new InvalidDataException("Guests can only be added to a new hosted world before anyone has joined.");
            var work = Open(fresh, previous, owner);

            CarryPlayersAndCrews(work);
            CarryVessels(work);
            CarryHouses(work);
            PlacePlayers(work);
            CarryItems(work);
            CarryContracts(work);
            CarrySidecars(work);
            FinishCrews(work);

            fresh.PersistHousesSidecar();
            if (fresh.RequiresNativeLampSockets || fresh.RequiresNativeWalls)
                fresh.NativeLampSocketOwnership.Restore(fresh.Items.Values);
            RecordTold(work);
            WriteMark(fresh, new Mark
            {
                SourceWorld = Guid.Parse(previous.WorldId),
                SourceGeneration = previousGeneration,
                HostCrewMembers = work.HostCrewMembers.ToArray(),
                Told = work.Report.Told.ToArray(),
            });
            if (!CheckpointWriter.HasSidecarRoom(fresh, 0))
                throw new InvalidDataException("The new world has no room for the guests' saved data.");
            return work.Report;
        }

        private static Work Open(WorldDatabase fresh, WorldDatabase previous, Guid owner)
        {
            OwnerExportView.RequireCarryoverExportable(previous, fresh, owner);
            if (!Guid.TryParse(previous.WorldId, out Guid source) || source == Guid.Empty)
                throw new InvalidDataException("The previous hosted world has no valid id.");
            // Features which a world gains while it is played are not in a new import yet; none of their state is carried.
            if ((fresh.RequiredDurableFeatures & ~DurableWorldLayout.Promotable) !=
                (previous.RequiredDurableFeatures & ~DurableWorldLayout.Promotable))
                throw new InvalidDataException("The previous hosted world uses a different storage layout.");

            var old = previous.CloneSnapshot();
            var host = HostCrewRecord.Read(old);
            if (host == null || host.OwnerPlayerId != owner)
                throw new InvalidDataException("The previous hosted world belongs to another player.");
            old.Players.TryGetValue(owner, out var oldOwner);
            HostCrewMoney.Settle(old);
            Guid oldHostCrew = host.CrewId != Guid.Empty ? host.CrewId : oldOwner?.CrewId ?? Guid.Empty;
            if (!HostLeftBehind.TryReadAll(old, out Guid[] vessels, out uint[] items, out Guid[] savedVessels, out uint nextItem))
                throw new InvalidDataException("The previous hosted world has no readable list of what was left in it.");
            // The world can be played from the ordinary world list after its write-back. What was used up, sold or removed there
            // since then is no reason to leave everything else behind.
            vessels = Array.FindAll(vessels, id => old.Vessels.TryGetValue(id, out var vessel) && vessel != null);
            items = Array.FindAll(items, id => old.Items.TryGetValue(id, out var item) && item != null && item.Placement != ItemPlacementKind.Tombstone);
            if (savedVessels != null) AddLater(old, owner, oldHostCrew, savedVessels, nextItem, ref vessels, ref items);
            foreach (var crew in old.Crews.Values)
                if (crew.IsGlobalSingleCrew)
                    throw new InvalidDataException("The previous hosted world uses one crew for everyone.");
            RequireRoom(fresh, old);
            RequireSameContent(fresh, old, items);

            return new Work
            {
                Fresh = fresh, Old = old, Owner = owner, OldOwner = oldOwner,
                OldHostCrew = oldHostCrew,
                Escrow = VanillaOwnerImport.PendingAssetCrew(fresh),
                LeftVessels = vessels, LeftItems = items, Pending = VanillaOwnerImport.PendingMissions(fresh),
            };
        }

        // What the guests got when the world was played again from the world list. The save has none of it, but their money comes as
        // it is now. The owner's own later boats, things and missions stay behind: for the owner the save counts. Goods of the host
        // crew come whoever paid, because an item does not record its buyer.
        private static void AddLater(WorldDatabase old, Guid owner, Guid hostCrew, Guid[] savedVessels, uint nextItem,
            ref Guid[] vessels, ref uint[] items)
        {
            var known = new HashSet<Guid>(savedVessels);
            known.UnionWith(vessels);
            var coming = new HashSet<Guid>(vessels);
            var boats = new List<Guid>();
            foreach (var boat in old.Vessels.Values)
            {
                if (boat == null || known.Contains(boat.VesselId) || boat.OriginalOwnerPlayerId == owner) continue;
                if (!old.Players.ContainsKey(boat.OriginalOwnerPlayerId) &&
                    (boat.OwnerCrewId == hostCrew || !old.Crews.ContainsKey(boat.OwnerCrewId))) continue;
                boats.Add(boat.VesselId);
                coming.Add(boat.VesselId);
            }

            Guid CrewOf(ItemRecord item) => item.OwnerPlayerId != Guid.Empty && old.Players.TryGetValue(item.OwnerPlayerId, out var person)
                ? person.CrewId : item.OwnerCrewId;
            bool OfHostCrew(ItemRecord item) => CrewOf(item) == Guid.Empty || CrewOf(item) == hostCrew;
            bool OfGuest(ItemRecord item) => item.OwnerPlayerId != Guid.Empty ? item.OwnerPlayerId != owner : !OfHostCrew(item);
            bool Comes(ItemRecord item)
            {
                if (item.OwnerPlayerId == owner || item.MissionIndex >= 0 && OfHostCrew(item)) return false;
                var root = RootOf(old, item);
                // A personal cart takes precedence over crew goods. Guest property in the host's
                // cart still comes separately, just as it would from a crate left in the slot.
                if (WorldServerHost.CargoCarrierIndex(root) >= 0 && root.CargoCarrierOwnerPlayerId != Guid.Empty)
                    return root.CargoCarrierOwnerPlayerId != owner || OfGuest(item);
                if (OfGuest(item) || OfGuest(root)) return true;
                if (root.Placement == ItemPlacementKind.PlayerBelt || root.Placement == ItemPlacementKind.PlayerHand)
                    return root.HolderPlayerId != owner;
                if (coming.Contains(root.VesselId)) return true;
                // Goods of the host crew: on a boat from the save or ashore, but not the gear of a boat that stays behind.
                return CrewOf(item) == hostCrew && hostCrew != Guid.Empty && (root.VesselId == Guid.Empty || known.Contains(root.VesselId));
            }
            var things = new List<uint>();
            var selected = new HashSet<uint>(items);
            foreach (var item in old.Items.Values)
                if (item != null && item.ItemId >= nextItem && item.ItemId <= int.MaxValue &&
                    item.Placement != ItemPlacementKind.Tombstone && Comes(item) && selected.Add(item.ItemId)) things.Add(item.ItemId);
            vessels = Joined(vessels, boats);
            items = Joined(items, things);
        }

        private static T[] Joined<T>(T[] first, List<T> second)
        {
            var all = new T[first.Length + second.Count];
            first.CopyTo(all, 0);
            second.CopyTo(all, first.Length);
            return all;
        }

        private static void RequireRoom(WorldDatabase fresh, WorldDatabase old)
        {
            int added = old.Sidecars.Count + 1; // each old record becomes at most one new record, plus the mark
            if (fresh.Sidecars.Count + added > WorldDatabase.MaxInlineSidecarEntries || !CheckpointWriter.HasSidecarRoom(fresh, added))
                throw new InvalidDataException("The new world has no room for the guests' saved data.");
        }

        // Rules 2 and 3. The old host crew itself is not carried: the slot already holds the owner's side of it.
        private static void CarryPlayersAndCrews(Work w)
        {
            var ids = new List<Guid>(w.Old.Players.Keys);
            ids.Sort();
            foreach (Guid id in ids)
            {
                if (id == w.Owner) continue;
                var player = w.Old.Players[id].Clone();
                // Both belong to the DomainRevision of the old world and would refuse every new mission here.
                player.CanonicalAcceptRevision = null;
                player.PreparedFreightHistory = null;
                player.IsOnline = false;
                player.CurrentNetId = player.CurrentBubbleId = 0u;
                player.PingMs = 0;
                player.IsSleeping = false;
                player.SleepTargetRate = 1f;
                w.Fresh.Players.Add(id, player);
                w.Carried.Add(id);
                w.Report.Players++;
            }

            if (w.Old.Crews.TryGetValue(w.OldHostCrew, out var hostCrew))
                foreach (Guid member in hostCrew.MemberPlayerIds)
                    if (w.Carried.Contains(member) && w.Fresh.Players[member].CrewId == w.OldHostCrew && !w.HostCrewMembers.Contains(member))
                        w.HostCrewMembers.Add(member);

            var crews = new List<Guid>(w.Old.Crews.Keys);
            crews.Sort();
            foreach (Guid id in crews)
            {
                if (w.IsHostCrew(id)) continue;
                var crew = w.Old.Crews[id].Clone();
                crew.MemberPlayerIds.RemoveAll(m => !w.Carried.Contains(m) || w.Fresh.Players[m].CrewId != id);
                crew.PendingJoinRequests.RemoveAll(m => !w.Carried.Contains(m));
                if (crew.MemberPlayerIds.Count == 0)
                {
                    RequireEmptyCrew(w, crew);
                    continue;
                }
                if (!crew.MemberPlayerIds.Contains(crew.LeaderPlayerId)) crew.LeaderPlayerId = crew.MemberPlayerIds[0];
                crew.OwnedVesselIds.Clear();
                if (w.Fresh.Crews.ContainsKey(id)) throw new InvalidDataException("A crew of the previous hosted world already exists in the new one.");
                w.Fresh.Crews.Add(id, crew);
                w.CarriedCrews.Add(id);
            }

            foreach (Guid id in ids)
            {
                if (!w.Carried.Contains(id)) continue;
                var player = w.Fresh.Players[id];
                if (w.CarriedCrews.Contains(player.CrewId) && w.Fresh.Crews[player.CrewId].MemberPlayerIds.Contains(id)) continue;
                var solo = new CrewRecord
                {
                    CrewId = SoloCrewId(w.Old.WorldId, id),
                    Name = (string.IsNullOrEmpty(player.Name) ? "Sailor" : player.Name) + "'s Crew",
                    LeaderPlayerId = id,
                };
                solo.MemberPlayerIds.Add(id);
                w.Fresh.Crews.Add(solo.CrewId, solo);
                player.CrewId = solo.CrewId;
            }
        }

        private static Guid SoloCrewId(string world, Guid player)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes("guest-carryover" + world + player.ToString("N")));
                var id = new byte[16];
                Array.Copy(hash, id, id.Length);
                return new Guid(id);
            }
        }

        private static void RequireEmptyCrew(Work w, CrewRecord crew)
        {
            bool owns = Array.Exists(crew.Treasury, amount => amount != 0);
            foreach (var vessel in w.Old.Vessels.Values) owns |= vessel.OwnerCrewId == crew.CrewId;
            foreach (Guid house in w.Old.OwnedHouses.Values) owns |= house == crew.CrewId;
            foreach (uint id in w.LeftItems) owns |= w.Old.Items[id].OwnerCrewId == crew.CrewId;
            if (owns)
                throw new InvalidDataException("The crew \"" + crew.Name + "\" of the previous hosted world has property but no members.");
        }

        // Rule 8. A house that the slot already gives to somebody stays as the slot says.
        private static void CarryHouses(Work w)
        {
            var houses = new List<ushort>(w.Old.OwnedHouses.Keys);
            houses.Sort();
            foreach (ushort house in houses)
            {
                if (w.Fresh.OwnedHouses.ContainsKey(house)) continue;
                Guid crew = w.Old.OwnedHouses[house];
                w.Old.OwnedHouseOriginalBuyers.TryGetValue(house, out Guid buyer);
                if (buyer == w.Owner) continue; // sold in the slot since then
                if (w.Carried.Contains(buyer))
                {
                    w.Fresh.OwnedHouses[house] = w.CrewOf(buyer);
                    w.Fresh.OwnedHouseOriginalBuyers[house] = buyer;
                    Tell(w, buyer);
                }
                else if (w.CarriedCrews.Contains(crew)) w.Fresh.OwnedHouses[house] = crew;
                else if (w.IsHostCrew(crew)) w.Fresh.OwnedHouses[house] = w.Escrow;
            }
        }

        // Rule 9, second half. The host crew's own contracts come from the slot.
        private static void CarryContracts(Work w)
        {
            var ids = new List<Guid>(w.Old.Contracts.Keys);
            ids.Sort();
            foreach (Guid id in ids)
            {
                var old = w.Old.Contracts[id];
                bool byCrew = w.CarriedCrews.Contains(old.CrewId);
                if (!byCrew && !(old.CrewId == Guid.Empty && w.Carried.Contains(old.OwnerPlayerId))) continue;
                var contract = old.Clone();
                if (!w.Carried.Contains(contract.OwnerPlayerId))
                    contract.OwnerPlayerId = byCrew ? w.Fresh.Crews[old.CrewId].LeaderPlayerId : Guid.Empty;
                contract.CargoItemIds.Clear();
                foreach (uint item in old.CargoItemIds)
                    if (w.ItemIds.TryGetValue(item, out uint next)) contract.CargoItemIds.Add(next);
                w.Fresh.Contracts.Add(id, contract);
            }
        }

        private static void FinishCrews(Work w)
        {
            foreach (var crew in w.Fresh.Crews.Values)
                crew.ActiveContracts.RemoveAll(id => !w.Fresh.Contracts.ContainsKey(id));
        }

        private static void Tell(Work w, Guid player)
        {
            if (w.Carried.Contains(player) && !w.Report.Told.Contains(player)) w.Report.Told.Add(player);
        }

        private static void RecordTold(Work w) => w.Report.Told.Sort();

        private static void WriteMark(WorldDatabase db, Mark mark)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(mark.SourceWorld.ToByteArray());
                writer.Write(mark.SourceGeneration);
                foreach (var ids in new[] { mark.HostCrewMembers, mark.Told })
                {
                    if (ids.Length > MaxMarkIds) throw new InvalidDataException("Too many guests to carry over.");
                    writer.Write(ids.Length);
                    foreach (Guid id in ids) writer.Write(id.ToByteArray());
                }
                writer.Write(Crc32.Compute(stream.ToArray()));
                db.Sidecars[SidecarKey] = stream.ToArray();
            }
        }

        /// <summary>False only without a mark. A damaged mark is an error: it says who belongs to the host crew.</summary>
        internal static bool TryReadMark(WorldDatabase db, out Mark mark)
        {
            mark = null;
            if (db == null || !db.Sidecars.TryGetValue(SidecarKey, out byte[] bytes)) return false;
            const int fixedBytes = 4 + 1 + 16 + 8 + 4 + 4 + 4;
            int body = (bytes?.Length ?? 0) - 4;
            if (bytes == null || bytes.Length < fixedBytes || Crc32.Compute(bytes, 0, body) != ReadUInt(bytes, body)) throw DamagedMark();
            using (var stream = new MemoryStream(bytes, 0, body, writable: false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadUInt32() != Magic || reader.ReadByte() != Version) throw DamagedMark();
                var result = new Mark { SourceWorld = new Guid(reader.ReadBytes(16)), SourceGeneration = reader.ReadInt64() };
                result.HostCrewMembers = ReadIds(reader, body);
                result.Told = ReadIds(reader, body);
                if (result.SourceWorld == Guid.Empty || stream.Position != body) throw DamagedMark();
                mark = result;
                return true;
            }
        }

        private static Guid[] ReadIds(BinaryReader reader, int body)
        {
            if (reader.BaseStream.Position + 4 > body) throw DamagedMark();
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxMarkIds || (long)count * 16 > body - reader.BaseStream.Position) throw DamagedMark();
            var ids = new Guid[count];
            for (int i = 0; i < count; i++) ids[i] = new Guid(reader.ReadBytes(16));
            return ids;
        }

        private static uint ReadUInt(byte[] bytes, int at) =>
            (uint)(bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16 | bytes[at + 3] << 24);

        private static InvalidDataException DamagedMark() =>
            new InvalidDataException("The record of guests from the previous hosted world is damaged.");
    }
}
