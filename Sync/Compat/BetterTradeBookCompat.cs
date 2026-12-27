using System;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class BetterTradeBookCompat
    {
        internal const string Guid = "DogEggz.BetterTradeBook";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;
        internal static bool Present => Chainloader.PluginInfos.ContainsKey(Guid);

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            var assembly = info.Instance.GetType().Assembly;
            var action = assembly.GetType("BetterTradeBook.TradeAction", true);
            var trade = AccessTools.DeclaredMethod(assembly.GetType("BetterTradeBook.BulkTrade", true),
                "Execute", new[] { typeof(EconomyUI), action, typeof(int) });
            var cycle = AccessTools.DeclaredMethod(typeof(IslandMarket), "EconCycle", Type.EmptyTypes);
            if (trade?.ReturnType != typeof(void) || cycle == null) throw new MissingMethodException("BetterTradeBook trade hooks");
            CargoTradeCapture.Install(harmony);
            harmony.Patch(trade, prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(End)));
            harmony.Patch(cycle, prefix: Hook(nameof(BeforeMarketCycle)));
            _adapterReady = true;
            Plugin.Logger.LogInfo("[Better Trade Book] cargo and market sync enabled");
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(BetterTradeBookCompat), name);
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
                if (!Ready || InteractionContext.Suppressed) return true;
                if (AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo)
                {
                    AuthoritativeCargoTradePatches.Notify("Bulk trading is not supported on this server. Use the vanilla trade book.");
                    return false;
                }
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
            catch (Exception error) { PatchGuard.Fail(CargoTradeCapture.Report, error); }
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
