using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Pure domain policy evaluating item ownership, crew access, mission cargo delivery eligibility,
    /// and container-recursive sale rules against <see cref="WorldDatabase"/>.
    /// </summary>
    public static class ItemAccessPolicyEngine
    {
        public static void SetAccess(ItemRecord item, ItemAccessMode mode, Guid owner)
        {
            if (item == null) return;
            item.AccessMode = mode;
            item.OwnerPlayerId = mode == ItemAccessMode.Personal ? owner : Guid.Empty;
            item.OwnerCrewId = mode == ItemAccessMode.Crew ? owner : Guid.Empty;
        }

        public static bool CanUse(PlayerRecord player, ItemRecord item)
        {
            if (player == null || item == null) return false;
            return item.AccessMode == ItemAccessMode.Public ||
                (item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == player.PlayerId) ||
                (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == player.CrewId);
        }

        public static bool CanDeliverCargo(WorldDatabase db, PlayerRecord actor, ItemRecord item, int prefab, int port)
        {
            if (db == null || actor == null || item == null) return false;
            if (item.Placement == ItemPlacementKind.Tombstone || item.PrefabIndex != prefab ||
                !CanUse(actor, item) || !db.Crews.TryGetValue(actor.CrewId, out var crew) ||
                item.MissionIndex >= 0 && LegacyMissionCargoFence.Contains(db, item.ItemId))
                return false;
            // Imported worlds without a binding still rely on vanilla's journal checks.
            if (item.MissionIndex < 0) return item.AccessMode == ItemAccessMode.Public;
            foreach (var mission in crew.SavedMissions)
                if (mission.MissionIndex == item.MissionIndex)
                    return EconomyEngine.MatchesFreight(db, crew.CrewId, mission, item) &&
                           mission.GoodPrefabIndex == prefab && mission.DestinationPort == port &&
                           mission.DeliveredGoods < mission.GoodCount;
            return false;
        }

        public static bool CanSellCargo(WorldDatabase db, ItemOwnershipPolicy policy, PlayerRecord seller, ItemRecord item)
            => CanSellCargo(db, policy, seller, item, null);

        internal static bool CanSellCargo(WorldDatabase db, ItemOwnershipPolicy policy, PlayerRecord seller, ItemRecord item,
            Func<uint, bool> collateralLocked, bool requireSettledTrade = false)
        {
            if (db == null || seller == null || item == null) return false;
            var pending = new Queue<ItemRecord>();
            var seen = new HashSet<uint>();
            pending.Enqueue(item);
            while (pending.Count > 0)
            {
                ItemRecord next = pending.Dequeue();
                if (!seen.Add(next.ItemId) || next.MissionIndex >= 0 || collateralLocked?.Invoke(next.ItemId) == true ||
                    (requireSettledTrade && next.HasPendingWalletTrade) ||
                    db.IsNativeLampSocketEndpoint(next.ItemId) ||
                    (policy != ItemOwnershipPolicy.Open && !CanUse(seller, next)))
                    return false;
                foreach (var contract in db.Contracts.Values)
                    if (!contract.Completed && contract.CargoItemIds.Contains(next.ItemId)) return false;
                foreach (var child in db.Items.Values)
                    if (child.ParentItemId == next.ItemId && child.Placement == ItemPlacementKind.Container)
                        pending.Enqueue(child);
            }
            return true;
        }
    }
}
