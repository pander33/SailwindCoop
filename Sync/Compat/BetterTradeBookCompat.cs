using System;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class BetterTradeBookCompat
    {
        internal const string Guid = "DogEggz.BetterTradeBook";
        internal static bool Ready { get; private set; }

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
            Ready = true;
            Plugin.Logger.LogInfo("[Better Trade Book] cargo and market sync enabled");
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(BetterTradeBookCompat), name);
        private static bool BeforeMarketCycle()
        {
            try { return !Ready || MarketSync.Instance?.MirrorsVanilla != true; }
            catch (Exception error) { PatchGuard.Fail(CargoTradeCapture.Report, error); return true; }
        }

        private static bool Begin(object[] __args, out CargoTradeCapture __state)
        {
            __state = null;
            try
            {
                if (!Ready || ItemSync.Instance?.IsClientSession != true || InteractionContext.Suppressed) return true;
                if (!ItemSync.Instance.CanQueueCargoTrade)
                {
                    NotificationUi.instance?.ShowNotification("Waiting for the trading session to sync.");
                    return false;
                }
                __state = CargoTradeCapture.Begin(string.Equals(__args[1]?.ToString(), "Buy", StringComparison.Ordinal), true);
            }
            catch (Exception error) { PatchGuard.Fail(CargoTradeCapture.Report, error); }
            return true;
        }

        private static void End(CargoTradeCapture __state)
        {
            if (__state != null) PatchGuard.Run(() => __state.Finish(), CargoTradeCapture.Report);
        }
    }
}
