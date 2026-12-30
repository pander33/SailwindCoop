using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    // Adapter for the installed game's native trade book. Capture only the player's
    // current selection. Never simulate a purchase, destroy cargo or change balances.
    internal static class AuthoritativeCargoTradePatches
    {
        private static FieldInfo _market, _currency, _warehouseGoods;
        private static MethodInfo _validGood, _buyPrice, _sellPrice;
        internal static bool Installed { get; private set; }

        internal static void Install(Harmony harmony)
        {
            _market = AccessTools.DeclaredField(typeof(EconomyUI), "currentIsland");
            _currency = AccessTools.DeclaredField(typeof(EconomyUI), "currentPlayerCurrency");
            _warehouseGoods = AccessTools.DeclaredField(typeof(IslandMarketWarehouseArea), "goodsInArea");
            _validGood = AccessTools.DeclaredMethod(typeof(IslandMarketWarehouseArea), "IsGoodValid", new[] { typeof(Good) });
            var indices = new[] { typeof(int), typeof(int) };
            _buyPrice = AccessTools.DeclaredMethod(typeof(EconomyUI), "GetBuyPrice", indices);
            _sellPrice = AccessTools.DeclaredMethod(typeof(EconomyUI), "GetSellPrice", indices);
            if (_market == null || _currency == null || _warehouseGoods == null ||
                _validGood == null || _buyPrice == null || _sellPrice == null)
                throw new MissingMemberException("Native cargo trade selection");
            Patch(harmony, nameof(EconomyUI.BuyGood), nameof(BeforeBuy));
            Patch(harmony, nameof(EconomyUI.SellGood), nameof(BeforeSell));
            Installed = true;
        }

        private static void Patch(Harmony harmony, string method, string prefix) =>
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EconomyUI), method, Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(AuthoritativeCargoTradePatches), prefix) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(AuthoritativeCargoTradePatches), nameof(ReleaseBlockedTradeBook)));

        internal static bool RequiresAuthoritativeCargo
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                return coop != null && coop.IsDedicatedWorldContext &&
                    (!coop.IsDedicatedPlaying || coop.Dedicated?.SupportsAuthoritativeCargoTrade == true ||
                     coop.Dedicated?.SupportsVanillaWarehouseCheckout == true);
            }
        }

        internal static bool CanUseVanillaCheckout()
        {
            return Installed && !EconomyOverhaulCompat.Present && !BetterTradeBookCompat.Present &&
                !BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(VirtualCrewCompat.PluginGuid) &&
                NativeSailwindBuild.Supports(SailwindBuildCapability.VanillaWarehouse);
        }

        private static bool BeforeBuy(EconomyUI __instance, out IDisposable __state)
            => KeepBlockedTradeBook(BeforeTrade(__instance, true), out __state);
        private static bool BeforeSell(EconomyUI __instance, out IDisposable __state)
            => KeepBlockedTradeBook(BeforeTrade(__instance, false), out __state);

        // A non-authoritative warehouse may still refuse the click (stale stock / EO
        // market baseline). HarmonyX runs void vendor prefixes and postfixes even when
        // this prefix returns false. Claim the book at the actual cancellation decision,
        // before any such prefix, rather than evaluating the live market a second time.
        private static bool KeepBlockedTradeBook(bool allowed, out IDisposable __state)
        {
            __state = allowed ? null : VirtualCrewCompat.EnterBlockedWarehouseTrade();
            return allowed;
        }
        private static void ReleaseBlockedTradeBook(IDisposable __state) => __state?.Dispose();

        private static bool BeforeTrade(EconomyUI ui, bool buy)
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop == null || !coop.IsDedicatedWorldContext) return true; // Classic and solo are unchanged.
                if (!coop.IsDedicatedPlaying)
                {
                    Notify("Waiting for the server trading session to sync.");
                    return false;
                }
                if (coop.Dedicated?.SupportsVanillaWarehouseCheckout == true)
                {
                    // Never fall back to a post-debit native effect on a protected server.
                    if (!Installed || !MarketSync.UsesVanillaWarehouseStockFence)
                    {
                        Notify("Vanilla warehouse checkout is unavailable on this client.");
                        return false;
                    }
                }
                else if (!RequiresAuthoritativeCargo) return AllowFallbackTrade(ui);
                if (SelectModBook(ui, buy)) return false;
                coop.Dedicated.CargoTrade.Select(ui, buy);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Cargo trade] Could not read the trade selection: " + e.Message);
                Notify("This cargo selection is not available for server trading.");
                return false;
            }
        }

        // Handles both our Priority.First vanilla hook and direct third-party
        // BulkTrade.Execute calls. Neither may run the native mutation afterwards.
        internal static bool SelectModBook(EconomyUI ui, bool buy, int? explicitQuantity = null)
        {
            bool eo = EconomyOverhaulCompat.Present;
            if (!eo && !BetterTradeBookCompat.Present) return false;
            var session = CoopBehaviour.Instance?.Dedicated;
            var book = eo ? EconomyOverhaulCompat.Book : BetterTradeBookCompat.Book;
            if (book == null || (!eo && !BetterTradeBookCompat.Ready) || ui == null || !ui.uiActive ||
                session?.SupportsAuthoritativeCargoTrade != true || (eo && !session.SupportsCargoPriceGrid))
            {
                Notify("This server does not have a matching cargo market for this trade book.");
                return true;
            }
            int quantity = explicitQuantity ?? book.Quantity(ui, buy);
            if (buy && quantity > 1) { Notify(CargoTxWire.BulkPlacementRefusal); return true; }
            if (!AuthoritativeModTradeBook.CanQuoteWarehouse(buy, book.IsCartSelected(ui), quantity) ||
                (eo && quantity != 1 && !session.SupportsNativeCargoQuotes))
            {
                Notify("Select a supported order size and the local warehouse for server trading.");
                return true;
            }
            session.CargoTrade.Select(ui, buy, economyOverhaul: eo, quantity: quantity, betterTradeBook: !eo);
            return true;
        }

        private static bool AllowFallbackTrade(EconomyUI ui)
        {
            if (MarketSync.UsesVanillaWarehouseStockFence &&
                MarketSync.Instance?.HasPaintedVanillaWarehouseStock(ReadSelectedMarket(ui), ui?.currentSelectedGood ?? -1) != true)
            {
                Notify("Wait for this warehouse's shared stock to load before trading.");
                return false;
            }
            return EconomyOverhaulCompat.AllowLiveMarketTrade(ui);
        }

        internal static int ReadCurrency(EconomyUI ui) => Convert.ToInt32(_currency.GetValue(ui));
        internal static IslandMarket ReadSelectedMarket(EconomyUI ui) => ui == null ? null : _market?.GetValue(ui) as IslandMarket;

        internal static bool TryRead(EconomyUI ui, bool buy, out CargoTradeQuoteRequestMsg request,
            out int displayedPrice, out string error, bool readDisplayedPrice = true, System.Func<ShipItem, bool> saleFilter = null, int quantity = 1, bool liveWarehouse = false)
        {
            request = null;
            displayedPrice = 0;
            error = "This cargo selection is not available for server trading.";
            if (ui == null || !ui.uiActive || quantity < 1 || quantity > CargoTxWire.NativeLimit) return false;
            var market = ReadSelectedMarket(ui);
            if (market == null) return false;
            int local = market.GetPortRegion();
            int currency = ReadCurrency(ui);
            if (local < 0 || local > 2 || currency < 0 || currency > 3 ||
                (currency != local && (!liveWarehouse || !market.allowCurrencyConversion)))
            {
                error = "Select the port's local currency for server trading.";
                return false;
            }

            int good = ui.currentSelectedGood;
            int port = market.GetPortIndex();
            if (port < 0 || good <= 0 || (readDisplayedPrice && (market.currentSupply == null || good >= market.currentSupply.Length)) ||
                PrefabsDirectory.instance == null || PrefabsDirectory.instance.GetGood(good) == null)
                return false;

            if (liveWarehouse && (MarketSync.Instance?.HasPaintedVanillaWarehouseStock(market, good) != true ||
                (buy && !market.HasGood(good))))
            {
                error = "Wait for shared stock or select available cargo.";
                return false;
            }
            var input = new CargoTradeQuoteRequestMsg { PortId = port, Currency = (byte)currency };
            if (buy)
            {
                input.Buys = new[] { new CargoBuyLine { Good = good, Quantity = (ushort)quantity } };
            }
            else
            {
                var warehouse = market.GetWarehouseArea();
                if (warehouse == null || !(_warehouseGoods.GetValue(warehouse) is List<Good> candidates)) return false;
                var sales = new List<CargoSellLine>(quantity);
                foreach (var offered in candidates)
                {
                    if (offered == null) continue;
                    var save = offered.GetComponent<SaveablePrefab>();
                    if (save == null || PrefabsDirectory.ItemToGoodIndex(save.prefabIndex) != good ||
                        !((bool)_validGood.Invoke(warehouse, new object[] { offered }))) continue;
                    var item = offered.GetComponent<ShipItem>();
                    if (item == null || !item.sold || offered.GetMissionIndex() != -1 ||
                        !ItemSync.IsLooseWarehouseCargo(item) ||
                        (saleFilter != null && !saleFilter(item)))
                    {
                        // Never silently sell a later crate in place of the first native candidate.
                        if (liveWarehouse) return false;
                        continue;
                    }
                    if (ItemSync.Instance == null || !ItemSync.Instance.TryGetAuthoritativeCargoIdentity(item, out uint id, out uint rev))
                    {
                        error = "Waiting for this cargo to sync before selling.";
                        return false;
                    }
                    sales.Add(new CargoSellLine { ItemId = id, Revision = rev });
                    if (sales.Count == quantity) break;
                }
                if (sales.Count != quantity)
                {
                    error = "Place eligible full cargo loose on the warehouse floor before selling.";
                    return false;
                }
                input.Sales = sales.ToArray();
            }

            if (readDisplayedPrice)
            {
                // Vanilla keeps the exact read-only displayed price for its fast confirmation path.
                int price = (int)(buy ? _buyPrice : _sellPrice).Invoke(ui, new object[] { port, good });
                if (price < 0) return false;
                displayedPrice = buy ? price : -price;
            }
            request = input;
            return true;
        }

        internal static void Notify(string msg) => NotificationUi.instance?.ShowNotification(msg);
    }
}
