using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class MissionCargo
    {
        /// <summary>Does the item count for a mission that is still open? A slot number alone does not say it:
        /// cargo of a closed mission keeps its number.</summary>
        internal static bool TryOpenMission(WorldDatabase db, ItemRecord item, out Guid crew, out byte slot)
        {
            crew = Guid.Empty;
            slot = 0;
            if (db == null || item == null) return false;
            Guid owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : Guid.Empty;
            if (item.AccessMode == ItemAccessMode.Personal && db.Players.TryGetValue(item.OwnerPlayerId, out PlayerRecord player)) owner = player.CrewId;
            if (owner != Guid.Empty && db.Crews.TryGetValue(owner, out CrewRecord own))
            {
                if (item.MissionIndex < 0) return false;
                foreach (MissionEntry mission in own.SavedMissions)
                {
                    if (mission.MissionIndex != item.MissionIndex || mission.GoodPrefabIndex != item.PrefabIndex) continue;
                    bool listed = EconomyEngine.FreightLists(db, owner, mission.MissionIndex, item.ItemId, out bool recorded);
                    if (recorded ? !listed : LegacyMissionCargoFence.Contains(db, item.ItemId)) return false;
                    crew = owner;
                    slot = mission.MissionIndex;
                    return true;
                }
                return false;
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
