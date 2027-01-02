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

        internal static bool IsFood(Component item)
            => item is ShipItemFood || (item != null && item.GetComponent<ShipItemFood>() != null);

        internal static void MarkPurchase(ShipItem item, bool starter = false)
        {
            if (item != null && !IsFood(item) && SessionGateway.IsDedicatedPlaying)
                Origins.GetValue(item, _ => new Origin()).Starter = starter;
        }

        internal static bool Purchased(ShipItem item) => Origins.TryGetValue(item, out var source) && !source.Starter;
        internal static bool Starter(ShipItem item) => Origins.TryGetValue(item, out var source) && source.Starter;

        private static readonly Dictionary<uint, ItemOwnershipMsg> Records = new Dictionary<uint, ItemOwnershipMsg>();
        // Do not turn an explicit public/ordinary record into an unknown
        // attribution. Keep it separate from the sale/local ownership cache.
        private static readonly HashSet<uint> PublicOrdinary = new HashSet<uint>();
        private static readonly Dictionary<Guid, string> PlayerNames = new Dictionary<Guid, string>();
        private static readonly Dictionary<Guid, string> CrewNames = new Dictionary<Guid, string>();
        private static readonly Dictionary<IslandMarketWarehouseArea, HashSet<Collider>> Areas =
            new Dictionary<IslandMarketWarehouseArea, HashSet<Collider>>();
        private static readonly MethodInfo Enter = typeof(IslandMarketWarehouseArea).GetMethod("OnTriggerEnter",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo Exit = typeof(IslandMarketWarehouseArea).GetMethod("OnTriggerExit",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static bool _refreshing;

        internal static void Clear()
        {
            Records.Clear();
            PublicOrdinary.Clear();
            PlayerNames.Clear();
            CrewNames.Clear();
            Areas.Clear();
            _refreshing = false;
        }

        internal static void RememberRoster(CrewRosterStateMsg roster)
        {
            if (roster == null) return;
            if (roster.CrewId != Guid.Empty && !string.IsNullOrEmpty(roster.CrewName))
                CrewNames[roster.CrewId] = roster.CrewName;
            if (roster.Members != null)
            {
                for (int i = 0; i < roster.Members.Length; i++)
                {
                    var m = roster.Members[i];
                    if (m != null && m.PlayerId != Guid.Empty && !string.IsNullOrEmpty(m.Name))
                        PlayerNames[m.PlayerId] = m.Name;
                }
            }
            if (roster.OnlinePlayers != null)
            {
                for (int i = 0; i < roster.OnlinePlayers.Length; i++)
                {
                    var p = roster.OnlinePlayers[i];
                    if (p == null) continue;
                    if (p.PlayerId != Guid.Empty && !string.IsNullOrEmpty(p.Name))
                        PlayerNames[p.PlayerId] = p.Name;
                    if (p.CrewId != Guid.Empty && !string.IsNullOrEmpty(p.CrewName))
                        CrewNames[p.CrewId] = p.CrewName;
                }
            }
            if (roster.BoatOwners != null)
            {
                for (int i = 0; i < roster.BoatOwners.Length; i++)
                {
                    var b = roster.BoatOwners[i];
                    if (b != null && b.OwnerCrewId != Guid.Empty && !string.IsNullOrEmpty(b.OwnerName))
                        CrewNames[b.OwnerCrewId] = b.OwnerName;
                }
            }
            if (roster.Teams != null)
            {
                for (int i = 0; i < roster.Teams.Length; i++)
                {
                    var t = roster.Teams[i];
                    if (t != null && t.CrewId != Guid.Empty && !string.IsNullOrEmpty(t.Name))
                        CrewNames[t.CrewId] = t.Name;
                }
            }
            if (roster.PendingInvites != null)
            {
                for (int i = 0; i < roster.PendingInvites.Length; i++)
                {
                    var inv = roster.PendingInvites[i];
                    if (inv == null) continue;
                    if (inv.FromPlayerId != Guid.Empty && !string.IsNullOrEmpty(inv.FromPlayerName))
                        PlayerNames[inv.FromPlayerId] = inv.FromPlayerName;
                    if (inv.CrewId != Guid.Empty && !string.IsNullOrEmpty(inv.CrewName))
                        CrewNames[inv.CrewId] = inv.CrewName;
                }
            }
            if (roster.Applications != null)
            {
                for (int i = 0; i < roster.Applications.Length; i++)
                {
                    var a = roster.Applications[i];
                    if (a != null && a.PlayerId != Guid.Empty && !string.IsNullOrEmpty(a.Name))
                        PlayerNames[a.PlayerId] = a.Name;
                }
            }
        }

        internal static string FormatOwnerLabel(Component target)
        {
            if (!SessionGateway.IsDedicatedActive || target == null) return null;
            var ship = target as ShipItem ?? target.GetComponent<ShipItem>();
            if (ship == null || !ship.sold || IsFood(ship)) return null;
            var save = ship.Getsaveable() ?? ship.GetComponent<SaveablePrefab>();
            if (save == null || save.instanceId <= 0 || !Records.TryGetValue((uint)save.instanceId, out var ownership))
                return null;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            if (roster == null) return null;
            if (ownership.Mode == (byte)ItemAccessMode.Personal)
            {
                if (ownership.Owner == roster.LocalPlayerId) return null;
                string name = ResolvePlayerName(ownership.Owner, roster);
                return "owner: " + (string.IsNullOrEmpty(name) ? "another player" : name);
            }
            if (ownership.Mode == (byte)ItemAccessMode.Crew)
            {
                if (ownership.Owner == roster.CrewId) return null;
                string teamName = ResolveCrewName(ownership.Owner, roster);
                return "team: " + (string.IsNullOrEmpty(teamName) ? "another team" : teamName);
            }
            return null;
        }

        private static string ResolvePlayerName(Guid playerId, CrewRosterStateMsg roster)
        {
            if (playerId == Guid.Empty) return null;
            if (PlayerNames.TryGetValue(playerId, out string cached) && !string.IsNullOrEmpty(cached))
                return cached;
            if (roster != null)
            {
                RememberRoster(roster);
                if (PlayerNames.TryGetValue(playerId, out cached) && !string.IsNullOrEmpty(cached))
                    return cached;
            }
            return null;
        }

        private static string ResolveCrewName(Guid crewId, CrewRosterStateMsg roster)
        {
            if (crewId == Guid.Empty) return null;
            if (CrewNames.TryGetValue(crewId, out string cached) && !string.IsNullOrEmpty(cached))
                return cached;
            if (roster != null)
            {
                RememberRoster(roster);
                if (CrewNames.TryGetValue(crewId, out cached) && !string.IsNullOrEmpty(cached))
                    return cached;
            }
            return null;
        }

        internal static void Track(IslandMarketWarehouseArea area, Collider collider, bool inside)
        {
            if (_refreshing || !SessionGateway.IsDedicatedActive || area == null || collider == null || !collider.GetComponent<Good>()) return;
            if (!Areas.TryGetValue(area, out HashSet<Collider> goods))
            {
                if (!inside) return;
                Areas[area] = goods = new HashSet<Collider>();
            }
            if (inside) goods.Add(collider);
            else goods.Remove(collider);
        }

        // Server checkout does not execute the vanilla SellGood teardown.
        // Destroying a collider is not guaranteed to send OnTriggerExit; the
        // native handler checks list membership before decrementing the count.
        internal static void LeaveWarehouse(ShipItem item)
        {
            if (_refreshing || item == null || Exit == null || Areas.Count == 0) return;
            _refreshing = true;
            try
            {
                var good = item.GetComponent<Good>();
                if (good == null) return;
                foreach (var pair in Areas)
                {
                    if (pair.Key == null) continue;
                    Collider target = null;
                    foreach (var collider in pair.Value)
                        if (collider != null && collider.GetComponent<Good>() == good) { target = collider; break; }
                    if (target == null) continue;
                    pair.Value.RemoveWhere(c => c == null || c.GetComponent<Good>() == good);
                    Exit.Invoke(pair.Key, new object[] { target });
                }
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Ownership] Warehouse departure: " + ex.Message); }
            finally { _refreshing = false; }
        }

        internal static void Refresh()
        {
            if (_refreshing || !GameState.playing || GameState.currentlyLoading || EconomyUI.instance == null) return;
            _refreshing = true;
            try
            {
                var removed = new List<IslandMarketWarehouseArea>();
                foreach (var pair in Areas)
                {
                    if (pair.Key == null) { removed.Add(pair.Key); continue; }
                    pair.Key.ValidateList();
                    pair.Value.RemoveWhere(c => c == null || !c.gameObject.activeInHierarchy);
                    if (pair.Value.Count == 0) continue;
                    var snapshot = new Collider[pair.Value.Count];
                    pair.Value.CopyTo(snapshot);
                    for (int i = 0; i < snapshot.Length; i++)
                        if (snapshot[i] != null && snapshot[i].gameObject.activeInHierarchy)
                            Enter?.Invoke(pair.Key, new object[] { snapshot[i] });
                }
                foreach (var area in removed) Areas.Remove(area);
                if (EconomyUI.instance != null && EconomyUI.instance.gameObject.activeInHierarchy)
                    EconomyUI.instance.RefreshPage();
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[Ownership] Warehouse refresh: " + ex.Message); }
            finally { _refreshing = false; }
        }

        internal static void Seed(ItemRecord item)
        {
            Apply(new ItemOwnershipMsg
            {
                ItemId = item.ItemId, Mode = (byte)item.AccessMode, MissionIndex = item.MissionIndex,
                Owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId,
            }, false);
        }

        internal static void RefreshMissionBindings()
        {
            foreach (var record in Records.Values)
                if (record.MissionIndex >= 0) ItemSync.Instance?.RefreshMissionBinding((int)record.ItemId);
            ItemSync.Instance?.RefreshLegacyMissionBindings();
        }

        internal static void Forget(uint id)
        {
            Records.Remove(id);
            PublicOrdinary.Remove(id);
        }

        internal static bool HasMissionAttribution(int id) =>
            id > 0 && (Records.ContainsKey((uint)id) || PublicOrdinary.Contains((uint)id));

        internal static bool IsPublicOrdinary(int id) => id>0 && PublicOrdinary.Contains((uint)id);
        internal static bool HasRecord(int id) => id > 0 && Records.ContainsKey((uint)id);


        internal static void Apply(ItemOwnershipMsg update, bool refresh = true)
        {
            if (update.ItemId == 0) return;
            bool changed;
            if (update.Mode == (byte)ItemAccessMode.Public && update.MissionIndex == -1)
            {
                bool removed = Records.Remove(update.ItemId);
                bool added = PublicOrdinary.Add(update.ItemId);
                changed = removed || added;
            }
            else
            {
                bool removedPublic = PublicOrdinary.Remove(update.ItemId);
                changed = removedPublic || !Records.TryGetValue(update.ItemId, out var prev) ||
                    prev.Mode != update.Mode || prev.Owner != update.Owner || prev.MissionIndex != update.MissionIndex;
                Records[update.ItemId] = update;
            }
            if (refresh && changed)
            {
                ItemSync.Instance?.RefreshMissionBinding((int)update.ItemId);
                Refresh();
            }
        }

        // Native-save import can know the slot but not who originally took it.
        // Leave only this confirmed legacy case on the vanilla leader trigger;
        // a missing registry row is not evidence that the crate is public.
        internal static bool IsExplicitPublicMissionCargo(int id) =>
            SessionGateway.IsDedicatedPlaying && id > 0 && Records.TryGetValue((uint)id, out var item) &&
            item.MissionIndex >= 0 && item.Mode == (byte)ItemAccessMode.Public;

        internal static bool TryMissionSlot(int id, out int slot, out bool local) =>
            TryMissionAttribution(id, out slot, out local) && slot >= 0;

        internal static bool TryMissionAttribution(int id, out int slot, out bool local)
        {
            slot = -1;
            local = false;
            if (!SessionGateway.IsDedicatedActive || id <= 0) return false;
            if (!Records.TryGetValue((uint)id, out var record)) return PublicOrdinary.Contains((uint)id);
            slot = record.MissionIndex;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            local = roster != null && (record.Mode == 0 || record.Owner ==
                (record.Mode == (byte)ItemAccessMode.Crew ? roster.CrewId : roster.LocalPlayerId));
            return true;
        }

        internal static bool Allowed(Component item, bool delivery = false)
        {
            if (!AllowedSingle(item, delivery)) return false;
            if (!SessionGateway.IsDedicatedActive || delivery || item == null) return true;
            var inventory = item.GetComponent<CrateInventory>();
            if (inventory == null) return true;
            return CanSellContents(inventory, new HashSet<CrateInventory>());
        }

        internal static bool CanStoreInPersonalCart(Component item)
        {
            if (!CanStoreSingleInPersonalCart(item)) return false;
            if (!SessionGateway.IsDedicatedActive || item == null) return true;
            var inventory = item.GetComponent<CrateInventory>();
            if (inventory == null) return true;
            return CanStoreContentsInPersonalCart(inventory, new HashSet<CrateInventory>());
        }

        private static bool CanStoreContentsInPersonalCart(CrateInventory inventory, HashSet<CrateInventory> seen)
        {
            if (!seen.Add(inventory)) return false;
            if (inventory.containedItems == null) return true;
            foreach (var child in inventory.containedItems)
            {
                if (child == null) continue;
                if (!CanStoreSingleInPersonalCart(child)) return false;
                var nested = child.GetComponent<CrateInventory>();
                if (nested != null && !CanStoreContentsInPersonalCart(nested, seen)) return false;
            }
            return true;
        }

        private static bool CanStoreSingleInPersonalCart(Component item)
        {
            if (!SessionGateway.IsDedicatedActive || item == null) return true;
            if (IsFood(item)) return true;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || !Records.TryGetValue((uint)save.instanceId, out var ownership)) return true;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            if (roster == null) return false;
            if (roster.OwnershipPolicy == (byte)ItemOwnershipPolicy.Open) return true;
            return ownership.Mode == (byte)ItemAccessMode.Public || ownership.Owner ==
                (ownership.Mode == (byte)ItemAccessMode.Crew ? roster.CrewId : roster.LocalPlayerId);
        }

        private static bool CanSellContents(CrateInventory inventory, HashSet<CrateInventory> seen)
        {
            if (!seen.Add(inventory)) return false;
            if (inventory.containedItems == null) return true;
            foreach (var child in inventory.containedItems)
            {
                if (child == null) continue;
                if (!AllowedSingle(child, false)) return false;
                var nested = child.GetComponent<CrateInventory>();
                if (nested != null && !CanSellContents(nested, seen)) return false;
            }
            return true;
        }

        private static bool AllowedSingle(Component item, bool delivery)
        {
            if (!SessionGateway.IsDedicatedActive || item == null) return true;
            if (!delivery && IsFood(item)) return true;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || !Records.TryGetValue((uint)save.instanceId, out var ownership)) return true;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            if (roster == null) return false;
            if (!delivery && ownership.MissionIndex != -1) return false;
            if (!delivery && roster.OwnershipPolicy == (byte)ItemOwnershipPolicy.Open) return true;
            return ownership.Mode == 0 || ownership.Owner ==
                (ownership.Mode == (byte)ItemAccessMode.Crew ? roster.CrewId : roster.LocalPlayerId);
        }

        // Author GUIDs are resolved only by the bubble leader, after server routing.
        internal static bool CanSellFor(uint actor, int id)
        {
            if (!SessionGateway.IsDedicatedPlaying) return true;
            if (!CanSellSingleFor(actor, id)) return false;
            var live = ItemSync.Instance?.FindByInstanceId(id);
            var inventory = live != null ? live.GetComponent<CrateInventory>() : null;
            if (inventory == null) return true;
            return CanSellContentsFor(actor, inventory, new HashSet<CrateInventory>());
        }

        private static bool CanSellContentsFor(uint actor, CrateInventory inventory, HashSet<CrateInventory> seen)
        {
            if (!seen.Add(inventory)) return false;
            if (inventory.containedItems == null) return true;
            foreach (var child in inventory.containedItems)
            {
                if (child == null) continue;
                var save = child.GetComponent<SaveablePrefab>();
                if (save != null && !CanSellSingleFor(actor, save.instanceId)) return false;
                var nested = child.GetComponent<CrateInventory>();
                if (nested != null && !CanSellContentsFor(actor, nested, seen)) return false;
            }
            return true;
        }

        private static bool CanSellSingleFor(uint actor, int id)
        {
            if (!Records.TryGetValue((uint)id, out var item)) return true;
            var roster = CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster;
            if (item.MissionIndex != -1 || roster == null) return false;
            if (roster.OwnershipPolicy == (byte)ItemOwnershipPolicy.Open || item.Mode == 0) return true;
            var players = roster.OnlinePlayers;
            if (players == null) return false;
            foreach (var player in players)
                if (player != null && player.NetId == actor)
                    return item.Owner == (item.Mode == (byte)ItemAccessMode.Crew ? player.CrewId : player.PlayerId);
            return false;
        }

        internal static uint HeldForTransfer(CrewRosterStateMsg roster, out ItemAccessMode mode)
        {
            mode = ItemAccessMode.Public;
            if (roster == null) return 0;
            var held = ItemSync.Instance?.LocalHeldItem;
            if (held == null || IsFood(held)) return 0;
            var save = held.GetComponent<SaveablePrefab>();
            if (save == null || !Records.TryGetValue((uint)save.instanceId, out var item) || item.MissionIndex != -1) return 0;
            if (item.Mode == (byte)ItemAccessMode.Personal && item.Owner == roster.LocalPlayerId ||
                item.Mode == (byte)ItemAccessMode.Crew && item.Owner == roster.CrewId && roster.LeaderPlayerId == roster.LocalPlayerId)
            {
                mode = (ItemAccessMode)item.Mode;
                return item.ItemId;
            }
            return 0;
        }
    }
}
