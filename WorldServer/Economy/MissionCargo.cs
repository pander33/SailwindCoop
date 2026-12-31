using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class MissionCargo
    {
        internal sealed class State
        {
            internal List<ItemRecord> Crates;
            internal int Live, Held, Hidden, Missing;
        }

        /// <summary>Items that carry the number of a mission. Read once for a list of many missions.</summary>
        internal static List<ItemRecord> Slotted(WorldDatabase db) =>
            db.Items.Values.Where(i => i != null && i.MissionIndex >= 0 && i.Placement != ItemPlacementKind.Tombstone).ToList();

        /// <summary>The crates of an open mission that still exist, by its record. An old mission without a record
        /// owns what carries its number and its goods, like in CollectClosedLegacyFreight.</summary>
        internal static List<ItemRecord> MissionCrates(WorldDatabase db, CrewRecord crew, MissionEntry entry, IReadOnlyList<ItemRecord> slotted = null)
        {
            if (EconomyEngine.TryFreight(db, crew.CrewId, entry, out _, out uint[] ids, out _))
                return ids.Select(id => db.Items.TryGetValue(id, out ItemRecord item) ? item : null)
                    .Where(i => i != null && i.Placement != ItemPlacementKind.Tombstone).ToList();
            return (slotted ?? Slotted(db)).Where(i => i.MissionIndex == entry.MissionIndex && i.PrefabIndex == entry.GoodPrefabIndex &&
                IsUsable(db, i, crew, entry.MissionIndex)).ToList();
        }

        internal static State Look(WorldDatabase db, CrewRecord crew, MissionEntry entry, IReadOnlyList<ItemRecord> slotted = null)
        {
            var state = new State { Crates = MissionCrates(db, crew, entry, slotted) };
            foreach (ItemRecord crate in state.Crates)
                if (IsHeld(db, crate, out _)) state.Held++;
                else if (db.IsItemAnchoredToStoredVessel(crate)) state.Hidden++;
                else state.Live++;
            state.Missing = Math.Max(0, entry.GoodCount - entry.DeliveredGoods - state.Crates.Count);
            return state;
        }

        internal static string[] Problems(WorldDatabase db, State state, MissionEntry entry, CrewRecord crew, bool native, bool arriving, bool deadlines)
        {
            var problems = new List<string>();
            if (native && !arriving && state.Missing > 0) problems.Add("crates_missing");
            if (native && state.Crates.Any(c => !IsUsable(db, c, crew, entry.MissionIndex))) problems.Add("crate_access");
            if (deadlines && db.GameDay > entry.DueDay) problems.Add("overdue");
            return problems.ToArray();
        }

        /// <summary>The crew can hand it in for this mission.</summary>
        internal static bool IsUsable(WorldDatabase db, ItemRecord crate, CrewRecord crew, int slot) => crate.MissionIndex == slot &&
            (crate.AccessMode == ItemAccessMode.Crew && crate.OwnerCrewId == crew.CrewId ||
             crate.AccessMode == ItemAccessMode.Personal && db.Players.TryGetValue(crate.OwnerPlayerId, out PlayerRecord owner) && owner.CrewId == crew.CrewId) &&
            !LegacyMissionCargoFence.Contains(db, crate.ItemId);

        internal static bool IsHeld(WorldDatabase db, ItemRecord item, out Guid holder)
        {
            holder = item.HolderPlayerId;
            return item.Placement == ItemPlacementKind.PlayerHand || item.Placement == ItemPlacementKind.PlayerBelt || holder != Guid.Empty;
        }

        internal static ItemRecord Outermost(WorldDatabase db, ItemRecord item)
        {
            for (int depth = 0; depth < 16 && item.ParentItemId != 0 && db.Items.TryGetValue(item.ParentItemId, out ItemRecord parent) && parent != null; depth++) item = parent;
            return item;
        }

        /// <summary>Crates that the record of another open mission or an open contract lists.</summary>
        internal static HashSet<uint> TakenByOthers(WorldDatabase db, Guid crew, int slot)
        {
            var taken = new HashSet<uint>();
            foreach (CrewRecord other in db.Crews.Values)
            {
                if (other == null) continue;
                foreach (MissionEntry mission in other.SavedMissions)
                    if ((other.CrewId != crew || mission.MissionIndex != slot) && EconomyEngine.TryFreight(db, other.CrewId, mission, out _, out uint[] ids, out _))
                        taken.UnionWith(ids);
            }
            foreach (ContractRecord contract in db.Contracts.Values)
                if (contract?.CargoItemIds != null && !contract.Completed && !contract.Abandoned) taken.UnionWith(contract.CargoItemIds);
            return taken;
        }

        /// <summary>Does the item count for a mission that is still open? A slot number alone does not say it:
        /// cargo of a closed mission keeps its number.</summary>
        internal static bool TryOpenMission(WorldDatabase db, ItemRecord item, out Guid crew, out byte slot)
        {
            crew = Guid.Empty;
            slot = 0;
            if (db == null || item == null) return false;
            Guid owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : Guid.Empty;
            if (item.AccessMode == ItemAccessMode.Personal && db.Players.TryGetValue(item.OwnerPlayerId, out PlayerRecord player)) owner = player.CrewId;
            if (owner != Guid.Empty && item.MissionIndex >= 0 && db.Crews.TryGetValue(owner, out CrewRecord own))
            {
                foreach (MissionEntry mission in own.SavedMissions)
                {
                    if (mission.MissionIndex != item.MissionIndex || mission.GoodPrefabIndex != item.PrefabIndex) continue;
                    bool listed = EconomyEngine.FreightLists(db, owner, mission.MissionIndex, item.ItemId, out bool recorded);
                    if (recorded ? !listed : LegacyMissionCargoFence.Contains(db, item.ItemId)) continue;
                    crew = owner;
                    slot = mission.MissionIndex;
                    return true;
                }
            }
            foreach (CrewRecord other in db.Crews.Values)
                foreach (MissionEntry mission in other.SavedMissions)
                    if (EconomyEngine.FreightLists(db, other.CrewId, mission.MissionIndex, item.ItemId, out _))
                    {
                        crew = other.CrewId;
                        slot = mission.MissionIndex;
                        return true;
                    }
            return false;
        }
    }
}
