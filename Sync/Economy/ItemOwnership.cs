using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ItemOwnership
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShipItem, Origin> Origins =
            new System.Runtime.CompilerServices.ConditionalWeakTable<ShipItem, Origin>();
        internal sealed class Origin { internal bool Starter; }

        internal static void MarkPurchase(ShipItem item, bool starter = false)
        {
            if (item != null && SessionGateway.IsDedicatedPlaying)
                Origins.GetValue(item, _ => new Origin()).Starter = starter;
        }

        internal static bool Purchased(ShipItem item) => Origins.TryGetValue(item, out var source) && !source.Starter;
        internal static bool Starter(ShipItem item) => Origins.TryGetValue(item, out var source) && source.Starter;

        private static readonly Dictionary<uint, ItemOwnershipMsg> Records = new Dictionary<uint, ItemOwnershipMsg>();
        private static readonly Dictionary<IslandMarketWarehouseArea, HashSet<Collider>> Areas =
            new Dictionary<IslandMarketWarehouseArea, HashSet<Collider>>();
        private static readonly MethodInfo Enter = typeof(IslandMarketWarehouseArea).GetMethod("OnTriggerEnter",
            BindingFlags.Instance | BindingFlags.NonPublic);

        internal static void Clear()
        {
            Records.Clear();
            Areas.Clear();
        }

        internal static void Track(IslandMarketWarehouseArea area, Collider collider, bool inside)
        {
            if (!SessionGateway.IsDedicatedActive || area == null || collider == null || !collider.GetComponent<Good>()) return;
            if (!Areas.TryGetValue(area, out HashSet<Collider> goods))
            {
                if (!inside) return;
                Areas[area] = goods = new HashSet<Collider>();
            }
            if (inside) goods.Add(collider);
            else goods.Remove(collider);
        }

        internal static void Refresh()
        {
            try
            {
                var removed = new List<IslandMarketWarehouseArea>();
                foreach (var pair in Areas)
                {
                    if (pair.Key == null) { removed.Add(pair.Key); continue; }
                    pair.Key.ValidateList();
                    pair.Value.RemoveWhere(c => c == null || !c.gameObject.activeInHierarchy);
                    foreach (var collider in pair.Value) Enter?.Invoke(pair.Key, new object[] { collider });
                }
                foreach (var area in removed) Areas.Remove(area);
                if (EconomyUI.instance != null && EconomyUI.instance.gameObject.activeInHierarchy)
                    EconomyUI.instance.RefreshPage();
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[Ownership] Warehouse refresh: " + ex.Message); }
        }

        internal static void Seed(ItemRecord item)
        {
            Apply(new ItemOwnershipMsg
            {
                ItemId = item.ItemId, Mode = (byte)item.AccessMode, MissionIndex = item.MissionIndex,
                Owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId,
            }, false);
        }

        internal static void Forget(uint id) => Records.Remove(id);

        internal static void Apply(ItemOwnershipMsg update, bool refresh = true)
        {
            if (update.Mode == 0 && update.MissionIndex < 0) Records.Remove(update.ItemId);
            else Records[update.ItemId] = update;
            if (refresh) Refresh();
        }

        internal static bool Allowed(Component item, bool pickup = false, bool delivery = false)
        {
            if (!SessionGateway.IsDedicatedActive || item == null) return true;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || !Records.TryGetValue((uint)save.instanceId, out var ownership)) return true;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            if (roster == null) return false;
            if (pickup && roster.OwnershipPolicy != (byte)ItemOwnershipPolicy.StrictPersonal) return true;
            if (!pickup && !delivery && ownership.MissionIndex >= 0) return false;
            if (!delivery && roster.OwnershipPolicy == (byte)ItemOwnershipPolicy.Open) return true;
            return ownership.Mode == 0 || ownership.Owner ==
                (ownership.Mode == (byte)ItemAccessMode.Crew ? roster.CrewId : roster.LocalPlayerId);
        }

        // Author GUIDs are resolved only by the bubble leader, after server routing.
        internal static bool CanSellFor(uint actor, int id)
        {
            if (!SessionGateway.IsDedicatedPlaying || !Records.TryGetValue((uint)id, out var item)) return true;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            if (item.MissionIndex >= 0 || roster == null) return false;
            if (roster.OwnershipPolicy == (byte)ItemOwnershipPolicy.Open) return true;
            foreach (var player in roster.OnlinePlayers)
                if (player.NetId == actor)
                    return item.Owner == (item.Mode == (byte)ItemAccessMode.Crew ? player.CrewId : player.PlayerId);
            return false;
        }

        internal static uint HeldForTransfer(CrewRosterStateMsg roster)
        {
            var held = ItemSync.Instance?.LocalHeldItem;
            if (held == null) return 0;
            var save = held.GetComponent<SaveablePrefab>();
            if (save == null || !Records.TryGetValue((uint)save.instanceId, out var item) || item.MissionIndex >= 0) return 0;
            if (item.Mode == (byte)ItemAccessMode.Personal && item.Owner == roster.LocalPlayerId ||
                item.Mode == (byte)ItemAccessMode.Crew && item.Owner == roster.CrewId && roster.LeaderPlayerId == roster.LocalPlayerId)
                return item.ItemId;
            return 0;
        }
    }
}
