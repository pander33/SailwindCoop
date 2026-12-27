using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Sync;
using UnityEngine;

internal static partial class Program
{
    private static int _legacyFixturePublishes;
    private static void LegacyFixturePrefix(IslandMarket __instance, GameObject __0, out bool __state) =>
        __state = !NativeCargoBuy.IsScopedSpawn(__instance, __0);
    private static void LegacyFixturePostfix(bool __state)
    {
        if (__state) _legacyFixturePublishes++;
    }

    private static void VerifyNativeCargoBuyEntry()
    {
        var harmony = new Harmony("sailwind.runtime-smoke.native-cargo-buy");
        try
        {
            NativeCargoBuy.Install(harmony);
            var original = typeof(IslandMarket).GetMethod(nameof(IslandMarket.SpawnGood));
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            harmony.Patch(original,
                prefix: new HarmonyMethod(typeof(Program).GetMethod(nameof(LegacyFixturePrefix), hidden)),
                postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(LegacyFixturePostfix), hidden)));
            _legacyFixturePublishes = 0;
            var market = new IslandMarket();
            var ui = new EconomyUI(market);
            ItemSync.Instance.IsConnectedSession = true;
            PlayerGold.currency = new[] { 70 };
            ItemSync.Instance.Published.Clear();
            MarketPatches.Purchases.Clear();
            market.Price = 20;
            ui.BuyGood();
            Assert(market.LastSpawn?.sold == true && market.Price == 24 && PlayerGold.currency[0] == 50 &&
                ItemSync.Instance.Published.Count == 1 && ItemSync.Instance.Published[0].Item1 == market.LastSpawn &&
                ItemSync.Instance.Published[0].Item2 == 50 && market.LastSpawn.Purchased && _legacyFixturePublishes == 0,
                "publish the actual crate once and only after the accepted price, not the next quote");

            market.Price = 0;
            ui.BuyGood();
            Assert(PlayerGold.currency[0] == 50 && ItemSync.Instance.Published.Count == 2 &&
                ItemSync.Instance.Published[1].Item1 == market.LastSpawn, "zero-price native purchase still reaches completion");

            market.Price = 51;
            ui.BuyGood();
            Assert(ItemSync.Instance.Published.Count == 2 && PlayerGold.currency[0] == 50,
                "insufficient funds early return does not publish");

            market.Price = 10;
            market.FailSpawn = true;
            bool failed = false;
            try { ui.BuyGood(); } catch (InvalidOperationException) { failed = true; }
            Assert(failed && !NativeCargoBuy.IsScopedSpawn(market, ui.Prefab) &&
                PlayerGold.currency[0] == 50 && ItemSync.Instance.Published.Count == 2,
                "native exception does not publish or leave a stale active capture");
            market.FailSpawn = false;
            ui.BuyGood();
            Assert(ItemSync.Instance.Published.Count == 3 && ItemSync.Instance.Published[2].Item1 == market.LastSpawn,
                "the next paid purchase captures only the new cargo");

            EconomyOverhaulCompat.Present = true;
            market.Price = 1;
            ui.BuyGood();
            Assert(ItemSync.Instance.Published.Count == 3, "EO uses its existing path");
            EconomyOverhaulCompat.Present = false;
            BetterTradeBookCompat.Present = true;
            market.Price = 1;
            ui.BuyGood();
            Assert(ItemSync.Instance.Published.Count == 3, "Better Trade Book uses its existing path");
            BetterTradeBookCompat.Present = false;
            ItemSync.Instance.IsConnectedSession = false;
            market.Price = 1;
            ui.BuyGood();
            Assert(ItemSync.Instance.Published.Count == 3 && _legacyFixturePublishes == 3,
                "EO, BTB and solo preserve the prior spawn route");
            Assert(MarketPatches.Purchases.Count == 3 &&
                MarketPatches.Purchases.TrueForAll(p => ItemSync.Instance.Published.Contains(p)),
                "only completed native spawns enter the wallet capture with the exact crate and post-debit balance");
        }
        finally
        {
            harmony.UnpatchSelf();
            EconomyOverhaulCompat.Present = false;
            BetterTradeBookCompat.Present = false;
            ItemSync.Instance.IsConnectedSession = false;
        }
    }
}

// Managed model for exercising the real Harmony transpilers without a game process or profile.
// The separate native IL test verifies that the installed game's full methods still match.
internal sealed class EconomyUI
{
    private readonly IslandMarket currentIsland;
    private readonly int currentPlayerCurrency;
    internal readonly GameObject Prefab = new GameObject();
    internal EconomyUI(IslandMarket market) { currentIsland = market; currentPlayerCurrency = 0; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void BuyGood()
    {
        int price = GetBuyPrice(0, 0);
        if (PlayerGold.currency[currentPlayerCurrency] < price) return;
        currentIsland.PurchaseGood(0);
        currentIsland.SpawnGood(Prefab);
        PlayerGold.currency[currentPlayerCurrency] -= price;
    }

    private int GetBuyPrice(int port, int good) => currentIsland.Price;
}

internal sealed class IslandMarket
{
    internal int Price;
    internal bool FailSpawn;
    internal ShipItem LastSpawn;

    public float PurchaseGood(int good)
    {
        Price += 4;
        return Price;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void SpawnGood(GameObject goodPrefab)
    {
        if (FailSpawn) throw new InvalidOperationException("Failed to spawn on the test stand.");
        var cargo = new GameObject();
        LastSpawn = cargo.GetComponent<ShipItem>();
        LastSpawn.sold = true;
        cargo.GetComponent<Good>().RegisterAsMissionless();
    }
}

internal static class PlayerGold { internal static int[] currency; }
internal sealed class Good
{
    internal ShipItem Item;
    private int _mission = 99;
    public void RegisterAsMissionless() => _mission = -1;
    public int GetMissionIndex() => _mission;
    internal T GetComponent<T>() where T : class => Item as T;
}
internal sealed class ShipItem
{
    internal bool sold, Purchased;
    internal GameObject GameObject;
    internal T GetComponent<T>() where T : class => GameObject.GetComponent<T>();
}
internal sealed class SaveablePrefab { internal int instanceId = 44; }

namespace UnityEngine
{
    internal sealed class GameObject
    {
        private readonly Good _good;
        private readonly ShipItem _item;
        private readonly SaveablePrefab _save = new SaveablePrefab();
        internal GameObject()
        {
            _item = new ShipItem { GameObject = this };
            _good = new Good { Item = _item };
        }
        internal T GetComponent<T>() where T : class => (_item as T) ?? (_good as T) ?? (_save as T);
    }
}

namespace SailwindCoop
{
    internal static class Plugin { internal static BepInEx.Logging.ManualLogSource Logger => null; }
}

namespace SailwindCoop.Sync
{
    internal static class MarketPatches
    {
        internal static readonly List<Tuple<ShipItem, int>> Purchases = new List<Tuple<ShipItem, int>>();
        internal static bool TryRecordWarehouseItem(ShipItem item, int id, bool sale)
        {
            if (!sale && id == item.GetComponent<SaveablePrefab>().instanceId)
                Purchases.Add(Tuple.Create(item, PlayerGold.currency[0]));
            return false;
        }
    }

    internal sealed class ItemSync
    {
        internal static ItemSync Instance { get; } = new ItemSync();
        internal bool IsConnectedSession;
        internal readonly List<Tuple<ShipItem, int>> Published = new List<Tuple<ShipItem, int>>();
        internal void NotifyClientAuthored(ShipItem item) => Published.Add(Tuple.Create(item, PlayerGold.currency[0]));
    }

    internal static class CargoTradeCapture { internal static bool Active => false; }
    internal static class AuthoritativeCargoTradePatches { internal static bool RequiresAuthoritativeCargo => false; }
    internal static class BetterTradeBookCompat { internal static bool Present; }
    internal static class EconomyOverhaulCompat { internal static bool Present; }
    internal static class ItemOwnership { internal static void MarkPurchase(ShipItem item) => item.Purchased = true; }
}
