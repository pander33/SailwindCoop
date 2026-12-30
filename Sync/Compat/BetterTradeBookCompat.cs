using System;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static class BetterTradeBookCompat
    {
        internal const string Guid = "DogEggz.BetterTradeBook";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;
        internal static bool Present => Chainloader.PluginInfos.ContainsKey(Guid);
        internal static AuthoritativeModTradeBook Book { get; private set; }
        internal static System.Reflection.MethodInfo NativeTrade { get; private set; }

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            var assembly = info.Instance.GetType().Assembly;
            var action = assembly.GetType("BetterTradeBook.TradeAction", true);
            var trade = AccessTools.DeclaredMethod(assembly.GetType("BetterTradeBook.BulkTrade", true),
                "Execute", new[] { typeof(EconomyUI), action, typeof(int) });
            var cycle = AccessTools.DeclaredMethod(typeof(IslandMarket), "EconCycle", Type.EmptyTypes);
            if (trade?.ReturnType != typeof(void) || cycle == null) throw new MissingMethodException("BetterTradeBook trade hooks");
            var bulkUi = assembly.GetType("BetterTradeBook.BulkTradeUI", false);
            var bulk = assembly.GetType("BetterTradeBook.BulkTrade", false);
            var labels = bulkUi == null ? null : AccessTools.DeclaredMethod(bulkUi, "Apply", new[] { typeof(EconomyUIButton), action, typeof(int) });
            var selector = AuthoritativeModTradeBook.Bind(bulk, bulkUi);
            if (selector != null && labels?.ReturnType == typeof(void))
            {
                harmony.Patch(labels, prefix: Hook(nameof(BeforeOfferLabel)));
                Book = selector;
            }
            CargoTradeCapture.Install(harmony);
            harmony.Patch(trade, prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(End)));
            harmony.Patch(cycle, prefix: Hook(nameof(BeforeMarketCycle)));
            NativeTrade = trade;
            _adapterReady = true;
            Plugin.Logger.LogInfo("[Better Trade Book] cargo and market sync enabled");
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(BetterTradeBookCompat), name);
        // The native label rejects against local cash/stock. It must not disable
        // asking the server for its actual price or display that local price as final.
        private static bool BeforeOfferLabel(EconomyUI ___ui, EconomyUIButton __0, object __1, int __2)
        {
            if (!Ready || !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo) return true;
            if (__0 == null || ___ui == null) return false;
            try
            {
                bool buy = string.Equals(__1?.ToString(), "Buy", StringComparison.Ordinal);
                bool allowed = SessionGateway.IsDedicatedPlaying && CoopBehaviour.Instance?.Dedicated?.SupportsAuthoritativeCargoTrade == true &&
                    !EconomyOverhaulCompat.Present && AuthoritativeModTradeBook.CanQuoteWarehouse(buy, Book.IsCartSelected(___ui), __2);
                __0.unclickable = !allowed;
                __0.SetButtonText((buy ? "Buy " : "Sell ") + __2 + (allowed ? " (quote)" : " (unavailable)"));
                __0.description = allowed ? "Request the server price for this order." : buy && __2 > 1 ? CargoTxWire.BulkPlacementRefusal : "Select the local warehouse for server trading.";
            }
            catch (Exception ex) { __0.unclickable = true; PatchGuard.Fail(CargoTradeCapture.Report, ex); }
            return false;
        }

        private static bool BeforeMarketCycle()
        {
            try { return !Ready || MarketSync.Instance?.MirrorsVanilla != true; }
            catch (Exception error) { PatchGuard.Fail(CargoTradeCapture.Report, error); return true; }
        }

        private struct TradeScope
        {
            public CargoTradeCapture Capture;
            public bool VanillaMarketTrade;
        }

        private static bool Begin(object[] __args, out TradeScope __state)
        {
            __state = default;
            try
            {
                if (AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo)
                {
                    if (__args?.Length == 3 && __args[0] is EconomyUI ui && __args[2] is int count &&
                        (__args[1]?.ToString() == "Buy" || __args[1]?.ToString() == "Sell"))
                        AuthoritativeCargoTradePatches.SelectModBook(ui, __args[1].ToString() == "Buy", count);
                    else AuthoritativeCargoTradePatches.Notify("This bulk order is not available.");
                    return false;
                }
                if (!Ready || InteractionContext.Suppressed) return true;
                if (SessionGateway.IsDedicatedPlaying) ItemOwnership.Refresh();
                if (ItemSync.Instance?.IsClientSession != true)
                {
                    if (!EconomyOverhaulCompat.MarketsOn && MarketSync.Instance != null)
                    {
                        MarketSync.Instance.BeginTrade();
                        __state.VanillaMarketTrade = true;
                    }
                    if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsBubbleLeader())
                        __state.Capture = CargoTradeCapture.Begin(
                            string.Equals(__args[1]?.ToString(), "Buy", StringComparison.Ordinal), true, hosting: true);
                    return true;
                }
                if (!ItemSync.Instance.CanQueueCargoTrade)
                {
                    NotificationUi.instance?.ShowNotification("Waiting for the trading session to sync.");
                    return false;
                }
                __state.Capture = CargoTradeCapture.Begin(string.Equals(__args[1]?.ToString(), "Buy", StringComparison.Ordinal), true);
            }
            catch (Exception error)
            {
                PatchGuard.Fail(CargoTradeCapture.Report, error);
                return !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo;
            }
            return true;
        }

        private static void End(TradeScope __state)
        {
            if (__state.Capture != null) PatchGuard.Run(() => __state.Capture.Finish(), CargoTradeCapture.Report);
            if (__state.VanillaMarketTrade)
            {
                PatchGuard.Run(() =>
                {
                    MarketSync.Instance?.EndTrade();
                }, CargoTradeCapture.Report);
            }
        }
    }
}
