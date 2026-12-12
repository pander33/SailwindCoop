using System;
using System.Reflection;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Vanilla live economy hooks for <see cref="MarketSync"/>:
    /// suppresses background market/currency drift on mirroring clients and measures player
    /// market, shop-good and currency-exchange trades so all peers see live supply and prices.
    /// When Economy Overhaul's shared markets are active, EO's own hooks own trade capture.
    /// </summary>
    public static class MarketPatches
    {
        public static void Apply(Harmony harmony)
        {
            int ok = 0, total = 0;

            total++; if (TryPrefix(harmony, typeof(IslandMarket), "EconCycle", Type.EmptyTypes, nameof(BeforeVanillaMarketCycle))) ok++;
            total++; if (TryPrefix(harmony, typeof(CurrencyMarket), "MarketCycle", Type.EmptyTypes, nameof(BeforeVanillaMarketCycle))) ok++;
            total++; if (TryPrefix(harmony, typeof(IslandMarket), "PurchaseGood", new[] { typeof(int) }, nameof(BeforePurchaseGood))) ok++;
            total++; if (TryPrefix(harmony, typeof(IslandMarket), "SellGood", new[] { typeof(int) }, nameof(BeforeSellGood))) ok++;

            total++; if (TryTradeWrap(harmony, typeof(EconomyUI), "BuyGood", Type.EmptyTypes)) ok++;
            total++; if (TryTradeWrap(harmony, typeof(EconomyUI), "SellGood", Type.EmptyTypes)) ok++;
            total++; if (TryTradeWrap(harmony, typeof(CurrencyExchangeUI), "ConfirmExchange", Type.EmptyTypes)) ok++;
            total++; if (TryTradeWrap(harmony, typeof(Shopkeeper), "TryToSellItem", new[] { typeof(ShipItem) })) ok++;
            total++; if (TryPrefix(harmony, typeof(Shopkeeper), "TryToBuyItem", new[] { typeof(ShipItem) }, nameof(AllowItemSale))) ok++;
            total++; if (TryTradeWrap(harmony, typeof(Shopkeeper), "TryToBuyItem", new[] { typeof(ShipItem) })) ok++;

            Plugin.Logger.LogInfo("[MarketPatches] Vanilla live market hooks installed (" + ok + "/" + total + ")");
            Runtime.PatchHealth.Report("Markets", ok, total);
        }

        private static bool TryPrefix(Harmony harmony, Type type, string methodName, Type[] args, string prefixName)
        {
            try
            {
                MethodInfo mi = AccessTools.DeclaredMethod(type, methodName, args);
                if (mi == null)
                {
                    Plugin.Logger.LogWarning("[MarketPatches] Missing " + type.Name + "." + methodName);
                    return false;
                }
                harmony.Patch(mi, prefix: new HarmonyMethod(typeof(MarketPatches), prefixName));
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] " + type.Name + "." + methodName + ": " + e.Message);
                return false;
            }
        }

        private static bool TryTradeWrap(Harmony harmony, Type type, string methodName, Type[] args)
        {
            try
            {
                MethodInfo mi = AccessTools.DeclaredMethod(type, methodName, args);
                if (mi == null)
                {
                    Plugin.Logger.LogWarning("[MarketPatches] Missing " + type.Name + "." + methodName);
                    return false;
                }
                harmony.Patch(
                    mi,
                    prefix: new HarmonyMethod(typeof(MarketPatches), nameof(BeginVanillaTrade)),
                    finalizer: new HarmonyMethod(typeof(MarketPatches), nameof(EndVanillaTrade)));
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] " + type.Name + "." + methodName + ": " + e.Message);
                return false;
            }
        }

        private static bool AllowItemSale(ShipItem __0)
        {
            if (ItemOwnership.Allowed(__0)) return true;
            NotificationUi.instance?.ShowNotification("You cannot sell this cargo.");
            return false;
        }

        private static bool BeforeVanillaMarketCycle()
        {
            try { return MarketSync.Instance?.MirrorsVanilla != true; }
            catch (Exception e) { Plugin.Logger.LogWarning("[MarketPatches] BeforeVanillaMarketCycle: " + e.Message); return true; }
        }

        private static bool BeforePurchaseGood(IslandMarket __instance, int goodIndex, ref float __result)
        {
            try
            {
                var sync = MarketSync.Instance;
                if (sync == null || !sync.MirrorsVanilla || sync.TradeInProgress || CargoTradeCapture.Active)
                    return true;
                __result = __instance != null ? __instance.GetBuyPrice(goodIndex) : 0f;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] BeforePurchaseGood: " + e.Message);
                return true;
            }
        }

        private static bool BeforeSellGood(IslandMarket __instance, int goodIndex, ref float __result)
        {
            try
            {
                var sync = MarketSync.Instance;
                if (sync == null || !sync.MirrorsVanilla || sync.TradeInProgress || CargoTradeCapture.Active)
                    return true;
                __result = __instance != null ? __instance.GetSellPrice(goodIndex) : 0f;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] BeforeSellGood: " + e.Message);
                return true;
            }
        }

        private static void BeginVanillaTrade(out bool __state)
        {
            __state = false;
            try
            {
                if (EconomyOverhaulCompat.MarketsOn || InteractionContext.Suppressed) return;
                var sync = MarketSync.Instance;
                if (sync == null) return;
                sync.BeginTrade();
                __state = true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] BeginVanillaTrade: " + e.Message);
            }
        }

        private static Exception EndVanillaTrade(Exception __exception, bool __state)
        {
            try
            {
                if (!__state) return __exception;
                var sync = MarketSync.Instance;
                if (sync == null) return __exception;
                sync.EndTrade();
                sync.NotifyHostTradeCompleted();
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] EndVanillaTrade: " + e.Message);
            }
            return __exception;
        }
    }
}
