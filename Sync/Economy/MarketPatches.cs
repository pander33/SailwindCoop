using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;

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
        internal static bool ExchangeReady { get; private set; }
        internal static bool MissionPriceReportsBound { get; private set; }

        public static void Apply(Harmony harmony)
        {
            int ok = 0, total = 0;

            total++; if (TryPrefix(harmony, typeof(IslandMarket), "EconCycle", Type.EmptyTypes, nameof(BeforeVanillaMarketCycle))) ok++;
            total++; if (TryPrefix(harmony, typeof(CurrencyMarket), "MarketCycle", Type.EmptyTypes, nameof(BeforeVanillaMarketCycle))) ok++;
            total++; if (TryPrefix(harmony, typeof(IslandMarket), "PurchaseGood", new[] { typeof(int) }, nameof(BeforePurchaseGood))) ok++;
            total++; if (TryPrefix(harmony, typeof(IslandMarket), "SellGood", new[] { typeof(int) }, nameof(BeforeSellGood))) ok++;

            total++; bool originPrice = TryPrefix(harmony, typeof(IslandMarket), "GetGoodPrice", new[] { typeof(int) }, nameof(MissionOriginPrice)); if (originPrice) ok++;
            total++; bool reportScope = TryMissionReportScope(harmony); if (reportScope) ok++;
            MissionPriceReportsBound = originPrice && reportScope;
            total++; if (TryPrefix(harmony, typeof(IslandMissionOffice), "MarketCycle", Type.EmptyTypes, nameof(BeforeOfficeCycle))) ok++;
            total++; if (TryPrefix(harmony, typeof(IslandMissionOffice), "AcceptMission", new[] { typeof(Mission) }, nameof(BeforeContractTaken))) ok++;
            total++;
            if (MarketSync.OfficesBound) ok++;
            else Plugin.Logger.LogWarning("[MarketPatches] Missing IslandMissionOffice.slot: each player keeps their own mission offices");

            total++; if (TryTradeWrap(harmony, typeof(EconomyUI), "BuyGood", Type.EmptyTypes)) ok++;
            total++; if (TryTradeWrap(harmony, typeof(EconomyUI), "SellGood", Type.EmptyTypes)) ok++;
            total++;
            ExchangeReady = TryPrefix(harmony, typeof(CurrencyExchangeUI), "ConfirmExchange", Type.EmptyTypes, nameof(ConfirmVanillaExchange));
            if (ExchangeReady) ok++;
            else TryPrefix(harmony, typeof(CurrencyExchangeUI), "ConfirmExchange", Type.EmptyTypes, nameof(BlockUnsupportedExchange));
            total++; if (TryTradeWrap(harmony, typeof(CurrencyExchangeUI), "ConfirmExchange", Type.EmptyTypes)) ok++;
            total++; if (TryTradeWrap(harmony, typeof(Shopkeeper), "TryToSellItem", new[] { typeof(ShipItem) })) ok++;
            total++; if (TryPrefix(harmony, typeof(Shopkeeper), "TryToBuyItem", new[] { typeof(ShipItem) }, nameof(AllowItemSale))) ok++;
            total++; if (TryTradeWrap(harmony, typeof(Shopkeeper), "TryToBuyItem", new[] { typeof(ShipItem) })) ok++;

            Plugin.Logger.LogInfo("[MarketPatches] Vanilla live market hooks installed (" + ok + "/" + total + ")");
            Runtime.PatchHealth.Report("Markets", ok, total);
        }

        private static bool MissionOriginPrice(IslandMarket __instance, int __0, ref int __result)
        {
            if (!MissionPriceReportScope<PriceReport>.TryOriginSupply(__instance.knownPrices, __0, out float supply)) return true;
            __result = __instance.GetGoodPriceAtSupply(__0, supply);
            return false;
        }

        private static bool TryMissionReportScope(Harmony harmony)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(IslandMissionOffice), "GenerateMissions", new[] { typeof(int), typeof(bool) });
                if (target == null || target.ReturnType != typeof(Mission[])) return false;
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(MarketPatches), nameof(BeginMissionPriceScope)),
                    finalizer: new HarmonyMethod(typeof(MarketPatches), nameof(EndMissionPriceScope)));
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] mission report scope: " + e.Message); return false; }
        }

        private static void BeginMissionPriceScope(IslandMissionOffice __instance, out IDisposable __state)
        {
            __state = null;
            try { __state = MarketSync.Instance?.BeginMissionPriceReports(__instance.GetPort()); }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] mission report scope: " + e.Message); }
        }

        private static Exception EndMissionPriceScope(IDisposable __state, Exception __exception)
        {
            try { __state?.Dispose(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] mission report restore: " + e.Message); }
            return __exception;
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

        // A game update may rename one of the private fields injected below.
        // Never allow that to silently fall back to two independent wallet deltas.
        private static bool BlockUnsupportedExchange()
        {
            if (Runtime.CoopBehaviour.Instance?.IsDedicatedWorldContext != true || EconomyOverhaulCompat.Present)
                return true;
            NotificationUi.instance?.ShowNotification("Currency exchange is unavailable for this game build.");
            return false;
        }

        private static bool ConfirmVanillaExchange(CurrencyExchangeUI __instance,
            int ___transactionLimit, int ___currentSellCurrency, int ___currentBuyCurrency,
            ref int ___currentSellAmount, ref int ___currentBuyAmount, float ___currentExchangeRate)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop == null || !coop.IsDedicatedWorldContext) return true;
            try
            {
                // EO replaces ConfirmExchange with its own FxBooth. Never submit its quotes as vanilla.
                if (EconomyOverhaulCompat.Present) return true;
                if (InteractionContext.Suppressed || !__instance.uiActive || __instance != CurrencyExchangeUI.instance ||
                    ___currentSellCurrency == ___currentBuyCurrency) return false;
                var session = coop.Dedicated;
                if (!coop.IsDedicatedPlaying || !session.SupportsVanillaExchange)
                {
                    NotificationUi.instance?.ShowNotification("Currency exchange needs an updated, connected server.");
                    return false;
                }
                var wallet = WalletSync.Instance;
                var markets = MarketSync.Instance;
                var fx = CurrencyMarket.instance;
                if (wallet == null || markets == null || fx == null || ___transactionLimit != VanillaExchange.Limit ||
                    fx.changeFactor != VanillaExchange.ChangeFactor || fx.GetExchangeFee() != VanillaExchange.Fee ||
                    ___currentSellCurrency < 0 || ___currentSellCurrency > 3 || ___currentBuyCurrency < 0 ||
                    ___currentBuyCurrency > 3 || wallet.Shared && (session.LatestCrewRoster?.CrewId ?? Guid.Empty) == Guid.Empty)
                {
                    NotificationUi.instance?.ShowNotification("Currency exchange waiting for a matching wallet and market.");
                    return false;
                }
                var trade = new VanillaExchange
                {
                    Id = Guid.NewGuid(), Treasury = wallet.Shared ? session.LatestCrewRoster.CrewId : Guid.Empty,
                    Revision = markets.ExchangeRevision, Rate = ___currentExchangeRate,
                    Sell = (byte)___currentSellCurrency, Buy = (byte)___currentBuyCurrency,
                    Cost = ___currentSellAmount, Amount = ___currentBuyAmount
                };
                if (!trade.Valid || trade.Rate != fx.GetExchangeRate(trade.Sell, trade.Buy, true))
                {
                    NotificationUi.instance?.ShowNotification("Select positive amounts at the current exchange rate.");
                    return false;
                }
                if (session.SubmitExchange(trade))
                {
                    ___currentSellAmount = ___currentBuyAmount = 0;
                    __instance.RefreshUI();
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[Exchange] Confirmation: " + ex.Message);
                NotificationUi.instance?.ShowNotification("Currency exchange unavailable. Check your balance.");
            }
            return false;
        }

        private static bool AllowItemSale(ShipItem __0)
        {
            try
            {
                if (ItemOwnership.Allowed(__0)) return true;
                NotificationUi.instance?.ShowNotification("You cannot sell this cargo.");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[MarketPatches] AllowItemSale: " + ex.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static bool BeforeVanillaMarketCycle()
        {
            try { return MarketSync.Instance?.MirrorsVanilla != true; }
            catch (Exception e) { Plugin.Logger.LogWarning("[MarketPatches] BeforeVanillaMarketCycle: " + e.Message); return true; }
        }

        private static bool BeforeOfficeCycle(IslandMissionOffice __instance)
        {
            try { return MarketSync.Instance?.CanAdvanceOffice(__instance) != false; }
            catch (Exception e) { Plugin.Logger.LogWarning("[MarketPatches] BeforeOfficeCycle: " + e.Message); return true; }
        }

        private static void BeforeContractTaken(Mission mission)
        {
            try { MarketSync.Instance?.ReportContractTaken(mission); }
            catch (Exception e) { Plugin.Logger.LogWarning("[MarketPatches] BeforeContractTaken: " + e.Message); }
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

        private sealed class VanillaTrade
        {
            internal VanillaTrade Previous;
            internal int[] Wallet;
            internal bool Sale;
            internal readonly List<ShipItem> Items = new List<ShipItem>();
            internal readonly List<int> Ids = new List<int>();
            internal readonly List<int> Prefabs = new List<int>();
        }

        [ThreadStatic] private static VanillaTrade _active;

        // SpawnGood and DestroyItem may run before EconomyUI writes the price. Wait for
        // the final balance before publishing a lifecycle that requires a wallet receipt.
        internal static bool TryRecordWarehouseItem(ShipItem item, int id, bool sale, int prefab = 0)
        {
            var trade = _active;
            if (trade?.Wallet == null || trade.Sale != sale || CargoTradeCapture.Active) return false;
            if (trade.Items.Exists(other => ReferenceEquals(other, item))) return true;
            trade.Items.Add(item);
            trade.Ids.Add(id);
            trade.Prefabs.Add(prefab);
            return true;
        }

        private static void BeginVanillaTrade(MethodBase __originalMethod, out VanillaTrade __state)
        {
            __state = null;
            try
            {
                if (EconomyOverhaulCompat.MarketsOn || InteractionContext.Suppressed) return;
                var sync = MarketSync.Instance;
                if (sync == null) return;
                var trade = new VanillaTrade { Previous = _active };
                if (__originalMethod.DeclaringType == typeof(EconomyUI) && SessionGateway.IsDedicatedPlaying &&
                    !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo && !CargoTradeCapture.Active)
                {
                    trade.Wallet = (int[])PlayerGold.currency?.Clone();
                    trade.Sale = __originalMethod.Name == nameof(EconomyUI.SellGood);
                }
                sync.BeginTrade();
                _active = __state = trade;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] BeginVanillaTrade: " + e.Message);
            }
        }

        private static Exception EndVanillaTrade(Exception __exception, VanillaTrade __state)
        {
            try
            {
                if (__state == null || _active != __state) return __exception;
                _active = __state.Previous;
                try
                {
                    if (__state.Items.Count == 0) return __exception;
                    var items = __state.Items.ToArray();
                    if (__state.Sale)
                        WalletSync.PublishCargoSales(__state.Wallet, items, __state.Ids.ToArray(), __state.Prefabs.ToArray());
                    else WalletSync.PublishCargoPurchases(__state.Wallet, items);
                }
                finally { MarketSync.Instance?.EndTrade(); }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MarketPatches] EndVanillaTrade: " + e.Message);
            }
            return __exception;
        }
    }
}
