using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>Observes vanilla mutations only within a supported mod's completed trade.</summary>
    internal sealed class CargoTradeCapture
    {
        private readonly HashSet<ShipItem> _knownGoods;
        private readonly Dictionary<IslandMarket, Dictionary<int, float>> _supply = new Dictionary<IslandMarket, Dictionary<int, float>>();
        private readonly Dictionary<IslandMarket, float> _traded = new Dictionary<IslandMarket, float>();
        private readonly List<TradeSaleCapture> _destroyed = new List<TradeSaleCapture>();
        private readonly int[] _wallet;
        private readonly bool _betterTradeBook, _economyOverhaul, _hosting;
        private static CargoTradeCapture _active;
        private static bool _installed;

        internal static bool Active => _active != null;
        private VirtualCrewBookCut _crewBook;
        internal static void StageNativeBook(VirtualCrewBookCut cut)
        {
            if(_active!=null && _active._betterTradeBook && !_active._economyOverhaul && _active._crewBook==null)
                _active._crewBook=cut;
        }

        internal void RememberMarket(IslandMarket market, int good)
        {
            if (!_supply.TryGetValue(market, out var goods))
                _supply.Add(market, goods = new Dictionary<int, float>());
            if (!goods.ContainsKey(good)) goods.Add(good, market.currentSupply[good]);
            if (!_traded.ContainsKey(market)) _traded.Add(market, market.debugTotalGoodsTraded);
        }

        private CargoTradeCapture(bool buy, bool betterTradeBook, bool economyOverhaul, bool hosting)
        {
            _betterTradeBook = betterTradeBook;
            _economyOverhaul = economyOverhaul;
            _hosting = hosting;
            _wallet = PlayerGold.currency == null ? null : (int[])PlayerGold.currency.Clone();
            if (buy) _knownGoods = new HashSet<ShipItem>(ShipItemRegistry.Active());
        }

        internal static CargoTradeCapture Begin(bool buy, bool betterTradeBook, bool economyOverhaul = false, bool hosting = false)
        {
            if (Active || InteractionContext.Suppressed || (!hosting && ItemSync.Instance?.IsClientSession != true)) return null;
            var scope = new CargoTradeCapture(buy, betterTradeBook, economyOverhaul, hosting);
            if (economyOverhaul) MarketSync.Instance?.BeginTrade();
            _active = scope;
            return scope;
        }

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            var purchase = AccessTools.DeclaredMethod(typeof(IslandMarket), "PurchaseGood", new[] { typeof(int) });
            var sale = AccessTools.DeclaredMethod(typeof(IslandMarket), "SellGood", new[] { typeof(int) });
            var destroy = AccessTools.DeclaredMethod(typeof(ShipItem), "DestroyItem", Type.EmptyTypes);
            if (purchase == null || sale == null || destroy == null) throw new MissingMethodException("Cargo trade hooks");
            harmony.Patch(purchase, prefix: Hook(nameof(BeforeMarket)));
            harmony.Patch(sale, prefix: Hook(nameof(BeforeMarket)));
            harmony.Patch(destroy, prefix: Hook(nameof(BeforeDestroy)), postfix: Hook(nameof(AfterDestroy)));
            _installed = true;
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(CargoTradeCapture), name);
        internal static void Report(Exception error) => Plugin.Logger.LogWarning("[Cargo trade] " + error.Message);

        private static void BeforeMarket(IslandMarket __instance, int __0)
        {
            if (_active == null) return;
            PatchGuard.Run(() => _active.RememberMarket(__instance, __0), Report);
        }

        private static void BeforeDestroy(ShipItem __instance, out TradeSaleCapture __state)
        {
            __state = default;
            if (_active == null || __instance == null) return;
            try
            {
                var save = __instance.GetComponent<SaveablePrefab>();
                if (save != null) __state = new TradeSaleCapture { Item = __instance, Instance = save.instanceId, Prefab = save.prefabIndex };
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void AfterDestroy(bool __runOriginal, TradeSaleCapture __state)
        {
            if (!__runOriginal || _active == null || ReferenceEquals(__state.Item, null)) return;
            PatchGuard.Run(() => _active._destroyed.Add(__state), Report);
        }

        internal static void Reset() => _active = null;

        internal void Finish(bool revertedSale = false)
        {
            if (_active != this) return;
            _active = null;
            bool endedTrade = false;
            try
            {
                if (revertedSale && _destroyed.Count == 0)
                {
                    foreach (var pair in _supply)
                        foreach (var good in pair.Value) pair.Key.currentSupply[good.Key] = good.Value;
                    foreach (var pair in _traded) pair.Key.debugTotalGoodsTraded = pair.Value;
                    if (_wallet != null && PlayerGold.currency != null)
                        Array.Copy(_wallet, PlayerGold.currency, Math.Min(_wallet.Length, PlayerGold.currency.Length));
                }

                var overhaul = _economyOverhaul ? MarketSync.Instance?.FinishTrade() : null;
                endedTrade = true;

                var purchases = _knownGoods == null ? Array.Empty<ShipItem>() : ShipItemRegistry.Active()
                    .Where(item => item != null && !_knownGoods.Contains(item) && item.sold && item.GetComponent<Good>() != null &&
                        !_destroyed.Any(sale => ReferenceEquals(sale.Item, item)))
                    .ToArray();
                foreach (var purchase in purchases) ItemOwnership.MarkPurchase(purchase);
                var sales = _knownGoods == null ? _destroyed.ToArray() : Array.Empty<TradeSaleCapture>();
                if (purchases.Length == 0 && sales.Length == 0) return;
                var crew=_crewBook;
                if(crew!=null && !crew.Matches(sales.Length!=0?sales.Select(s=>s.Item).ToArray():purchases,sales.Length==0))crew=null;
                if (_hosting)
                {
                    if (sales.Length > 0)
                        WalletSync.PublishCargoSales(_wallet, sales.Select(s => s.Item).ToArray(),
                            sales.Select(s => s.Instance).ToArray(), sales.Select(s => s.Prefab).ToArray(), crewBook:crew);
                    else WalletSync.PublishCargoPurchases(_wallet, purchases, crew);
                    if (_betterTradeBook) return; // its existing EndTrade publishes the market
                }
                var effects = new List<TradeMarketEffect>();
                foreach (var pair in _supply)
                {
                    var market = pair.Key;
                    float traded = market.debugTotalGoodsTraded - _traded[market];
                    foreach (var good in pair.Value)
                    {
                        float supply = market.currentSupply[good.Key] - good.Value;
                        if (supply != 0f || traded != 0f)
                            effects.Add(new TradeMarketEffect
                            {
                                Port = (short)market.GetPortIndex(), Good = (short)good.Key, Supply = supply, Traded = traded,
                            });
                        traded = 0f;
                    }
                }
                if (_hosting) MarketSync.Instance?.SendCargoTradeMarkets(effects.ToArray());
                else ItemSync.Instance?.QueueCargoTrade(_betterTradeBook, purchases, sales, effects.ToArray(), _wallet, overhaul, crew);
            }
            catch (Exception error)
            {
                Report(error);
            }
            finally
            {
                if (_economyOverhaul && !endedTrade)
                    try { MarketSync.Instance?.FinishTrade(); } catch (Exception error) { Report(error); }
            }
        }
    }
}
