using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static MethodInfo _batchCurrency, _batchQuote, _batchSpread, _batchOrigin, _batchTrack,
            _batchFactor, _batchQueue, _batchSale, _batchPressure, _batchCartFee, _batchEligible, _batchWharfGoods;
        private static MethodInfo _batchOfficePortOf, _batchOfficeSlot, _batchOfficeWorking,
            _batchOfficeAbsent, _batchOfficeOffered, _batchOfficeLeft, _batchOfficeBuyRaw, _batchOfficeCount;
        private static ConstructorInfo _batchFxStateCtor;
        private static FieldInfo _batchFxStateCargo;
        private static object _batchSource, _batchOfficeCooperation;
        private static MethodInfo _fxReputation, _reputationLevelAt;
        private static FieldInfo _classicFxState;
        [ThreadStatic] private static int _classicFeeScope;
        [ThreadStatic] private static byte[] _classicHostQuoteLevels;
        internal static int ClassicFeeAccounts { get; private set; }
        private static bool _classicBatchInstalled;
        internal static bool ClassicBatchReady => ClassicP2PReady && _classicBatchInstalled &&
            SavePatches.CargoSaveReady && SavePatches.StagedLoadReady;

        private static void InstallClassicBatch(Harmony harmony)
        {
            try
            {
                MethodInfo Method(string type, string name) =>
                    AccessTools.Method(T(type), name) ?? throw new MissingMethodException(type, name);
                _batchCurrency = Method("Fx", "Currency");
                _classicFxState = AccessTools.Field(Field("World", "State").FieldType, "fx") ??
                    throw new MissingFieldException("WorldState", "fx");
                _fxReputation = Method("Fx", "Reputation");
                _reputationLevelAt = Method("Reputations", "LevelAt");
                var content = T("Content") ?? throw new MissingMemberException("Content");
                var portRegionsField = AccessTools.Field(content, "PortRegions") ?? throw new MissingFieldException("Content", "PortRegions");
                var ownAccountGetter = AccessTools.PropertyGetter(content, "OwnAccount") ?? throw new MissingMethodException("Content", "get_OwnAccount");
                int coreAccounts = (int)portRegionsField.GetValue(null);
                int ownAccount = (int)ownAccountGetter.Invoke(null, null);
                ClassicFeeAccounts = Math.Max(coreAccounts, ownAccount + 1);
                if (ClassicFeeAccounts < 1 || ClassicFeeAccounts > EconomyStateMsg.MaxClassicFeeAccounts)
                    throw new InvalidOperationException("Unsupported number of EO fee accounts.");
                _batchQuote = Method("Fx", "Quote");
                _batchPressure = Method("Fx", "PurchasePressure");
                _batchQueue = Method("FxRules", "Queue");
                _batchSale = Method("FxRules", "QueueSale");
                _batchSpread = Method("Rules", "Spread");
                _batchOrigin = Method("Rules", "PurchaseOriginAllowed");
                _batchTrack = Method("CargoCondition", "Track");
                _batchFactor = Method("CargoCondition", "Factor");
                _batchCartFee = Method("CartDelivery", "Fee");
                _batchEligible = Method("BulkTrade", "SaleGoods");
                _batchWharfGoods = Method("WharfGoods", "AtPort");
                _batchOfficePortOf = Method("Office", "PortOf");
                _batchOfficeSlot = Method("Office", "Slot");
                _batchOfficeWorking = Method("Office", "Working");
                _batchOfficeAbsent = Method("OfficeBook", "Absent");
                _batchOfficeOffered = Method("OfficeBook", "Offered");
                _batchOfficeLeft = Method("OfficeBook", "Left");
                _batchOfficeBuyRaw = Method("OfficeBook", "BuyRaw");
                _batchOfficeCount = Method("OfficeBook", "Count");
                var fxStateType = T("FxState") ?? throw new MissingMemberException("FxState");
                _batchFxStateCtor = AccessTools.Constructor(fxStateType, Type.EmptyTypes, searchForStatic: false) ??
                    throw new MissingMethodException("FxState", ".ctor");
                _batchFxStateCargo = AccessTools.Field(fxStateType, "cargo") ?? throw new MissingFieldException("FxState", "cargo");
                var quoteType = _batchQuote.ReturnType;
                if (AccessTools.Field(quoteType, "Total") == null && AccessTools.Property(quoteType, "Total") == null)
                    throw new MissingMemberException(quoteType.Name, "Total");
                if (AccessTools.Field(quoteType, "Gross") == null && AccessTools.Property(quoteType, "Gross") == null)
                    throw new MissingMemberException(quoteType.Name, "Gross");
                var cargoStateType = _batchTrack.ReturnType;
                foreach (string member in new[] { "paid", "paidCurrency", "paidPort", "officePort", "fxCurrency", "fxPressure" })
                    if (AccessTools.Field(cargoStateType, member) == null && AccessTools.Property(cargoStateType, member) == null)
                        throw new MissingMemberException(cargoStateType.Name, member);
                _batchSource = Enum.Parse(T("TradeSource"), "Cargo");
                _batchOfficeCooperation = Enum.Parse(T("OfficeUpgrade"), "Cooperation");
                var begin = Hook(nameof(ClassicFeeBegin));
                var end = Hook(nameof(ClassicFeeEnd));
                harmony.Patch(Method("BulkTrade", "Quote"), prefix: begin, finalizer: end);
                harmony.Patch(Method("Fx", "BookQuote"), prefix: begin, finalizer: end);
                harmony.Patch(_batchQuote, transpiler: Hook(nameof(ClassicFeeTranspiler)));
                CargoTradeCapture.Install(harmony);
                _classicBatchInstalled = true;
                InstallClassicReputation(harmony);
            }
            catch (Exception e) { Fault("Classic trade adapter", e); }
        }

        internal static byte[] ReadClassicFeeLevels()
        {
            var levels = new byte[ClassicFeeAccounts];
            for (int i = 0; i < levels.Length; i++) levels[i] = checked((byte)ReadFeeReputation(i));
            return levels;
        }

        internal static byte[] ClassicFeeLevelsForPoints(int[] points)
        {
            var levels = new byte[ClassicFeeAccounts];
            for (int i = 0; i < levels.Length; i++)
                levels[i] = checked((byte)(int)_reputationLevelAt.Invoke(null, new object[] { i, points[i] }));
            return levels;
        }

        private static int ReadFeeReputation(int account) => (int)_fxReputation.Invoke(null, new object[] { account });

        private static void ClassicFeeBegin(out bool __state)
        {
            __state = false;
            try
            {
                __state = ItemSync.Instance?.ClassicBatchHost == true;
                if (__state) _classicFeeScope++;
            }
            catch (Exception e) { Fault("classic fee begin", e); }
        }

        private static Exception ClassicFeeEnd(bool __state, Exception __exception)
        {
            if (__state) _classicFeeScope--;
            return __exception;
        }

        private static int ClassicFeeReputation(int account)
        {
            if (TryClassicFeeLevel(_classicHostQuoteLevels, 1, account, out int canonical)) return canonical;
            return TryClassicFeeLevel(MarketSync.Instance?.ClassicFeeLevels, _classicFeeScope, account, out int level)
                ? level : ReadFeeReputation(account);
        }

        internal static bool TryClassicFeeLevel(byte[] levels, int scope, int account, out int level)
        {
            level = 0;
            if (scope <= 0 || levels == null || account < 0 || account >= levels.Length) return false;
            level = levels[account];
            return true;
        }

        private static IEnumerable<CodeInstruction> ClassicFeeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var replacement = AccessTools.Method(typeof(EconomyOverhaulCompat), nameof(ClassicFeeReputation));
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(_fxReputation))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced != 1) throw new InvalidOperationException("EO FX quote no longer has one reputation lookup.");
        }

        // Preserve the host's native execution and the original Dedicated/older-peer path.
        // EO owns placement, receipts and the local wallet. A single durable request now covers
        // the resulting physical items, charges, stock and pressure instead of several messages.
        private static bool BatchBegin(object[] __args, out CargoTradeCapture __state)
        {
            __state = null;
            try
            {
                var items = ItemSync.Instance;
                if (items?.BlocksClassicNativeCartBulk == true && !AllowClassicNonCartBulk(__args)) return false;
                if (items?.ClassicBatchHost != true || !items.IsClientSession || __args?.Length != 3 ||
                    Convert.ToInt32(__args[1]) == TradeLoan) return TradeBegin(__args);
                if (!items.CanQueueCargoTrade || MarketSync.Instance?.Mirrors != true ||
                    MarketSync.Instance.ClassicFeeLevels == null || CargoTradeCapture.Active)
                {
                    Notify("Waiting for the host's trade ledger and markets.");
                    return false;
                }
                var order = _tradeQuote.Invoke(null, __args);
                if (order == null) return false;
                bool buying = Convert.ToInt32(__args[1]) != TradeSell;
                if (Get(order, "Error") != null) return true; // Native Execute reports the reason without charging.
                if (!buying)
                    foreach (var unit in (IEnumerable)_tradeUnits.GetValue(order))
                    {
                        var cargo = (Good)_tradeCargo.GetValue(unit);
                        if (!ItemOwnership.Allowed(cargo)) { Notify("This cargo belongs to another player."); return false; }
                        if (FinancedCargoSync.Instance?.Blocks(cargo.GetComponent<ShipItem>()) == true)
                        { Notify(FinancedText); return false; }
                    }
                __state = CargoTradeCapture.Begin(buying, false, economyOverhaul: true);
                if (__state == null) return false;
                __state.ClassicCurrency = (int)Get(order, "Currency");
                var carrier = (CargoCarrier)Get(order, "Carrier");
                __state.ClassicCart = carrier != null ? carrier.portIndex : -1;
                __state.ClassicOffice = (int)Get(order, "Office");
                __state.RememberMarket((IslandMarket)Get(order, "Market"), (int)Get(order, "Good"));
                return true;
            }
            catch (Exception e)
            {
                Fault("start Classic order", e);
                Notify("Could not verify this order with the host.");
                return false;
            }
        }

        private static Exception BatchEnd(Exception __exception, CargoTradeCapture __state)
        {
            try
            {
                if (__state == null) return TradeEnd(__exception);
                __state.Finish();
            }
            catch (Exception e) { Fault("finish Classic order", e); }
            return __exception;
        }

        internal sealed class ClassicSettlement
        {
            internal int Currency, Port, Office;
            internal bool Absent;

            internal void CountOfficePurchases()
            {
                if (Absent) _batchOfficeCount.Invoke(null, new object[] { Office, Paid.Length });
            }
            internal int[] Paid;
            internal double[] Pressure;

            internal void Record(ShipItem item, int index)
            {
                var state = _batchTrack.Invoke(null, new object[] { item });
                if (state == null) throw new InvalidOperationException("EO could not register purchased cargo.");
                Set(state, "paid", Paid[index]);
                Set(state, "paidCurrency", Currency);
                Set(state, "paidPort", Port + 1);
                if (Office != 0) Set(state, "officePort", Port + 1);
                Set(state, "fxCurrency", Currency);
                Set(state, "fxPressure", Pressure[index]);
            }
        }

        internal static float ClassicStockStep(bool buy, int office, bool absent)
        {
            return !buy ? 1f : office == 0 ? -1f : absent ? 0f : -.5f;
        }

        internal static bool ClassicQuoteReady()
        {
            var world = _state.GetValue(null);
            var fx = world != null ? _classicFxState.GetValue(world) : null;
            // Do not settle FX as a side effect of validating a guest request. The
            // native day tick publishes the settled state before retries can commit.
            return fx != null && (int)_fxDay.GetValue(fx) == GameState.day;
        }

        // Requote from the host's current stock one unit at a time. Never use the guest's
        // pressure, fees, supply or balance as authority. A stale local receipt is reversed
        // by the normal rejection path; no alternate price is charged without the player.
        internal static ClassicSettlement QuoteClassic(TradePurchaseMsg trade, ShipItem[] sales, byte[] hostQuoteLevels, uint actor)
        {
            bool buy = trade.Purchases.Length > 0;
            int n = buy ? trade.Purchases.Length : sales.Length;
            int currency = trade.ClassicCurrency;
            if (n < 1 || n > 20 || (buy && sales.Length != 0) || trade.Market.Length != 1 ||
                trade.BetterTradeBook || trade.Overhaul == null || currency < 0 || currency > 3)
                throw new InvalidOperationException("Invalid Classic order.");
            var effect = trade.Market[0];
            int good = effect.Good, port = effect.Port;
            if (Port.ports == null || PrefabsDirectory.instance == null ||
                port < 0 || port >= Port.ports.Length || good <= 0 || good == 45 || good == 51)
                throw new InvalidOperationException("Unknown cargo market.");
            var market = Port.ports[port]?.GetComponent<IslandMarket>();
            var prefab = PrefabsDirectory.instance.GetGood(good);
            if (market == null || market.GetPortIndex() != port || prefab == null ||
                market.currentSupply == null || good >= market.currentSupply.Length ||
                (currency != (int)_batchCurrency.Invoke(null, new object[] { market }) && !market.allowCurrencyConversion) ||
                (buy && !(bool)_batchOrigin.Invoke(null, new object[] { port, good })))
                throw new InvalidOperationException("This market does not allow that order.");
            int office = trade.ClassicOffice;
            if (office != 0)
            {
                if ((Port)_batchOfficePortOf.Invoke(null, new object[] { office }) != Port.ports[port] ||
                    (int)_batchOfficeSlot.Invoke(null, new object[] { office }) < 0 ||
                    !(bool)_batchOfficeWorking.Invoke(null, new object[] { office, _batchOfficeCooperation }))
                    throw new InvalidOperationException("Trade office unavailable.");
            }
            bool absent = buy && office != 0 && (bool)_batchOfficeAbsent.Invoke(null, new object[] { market, good });
            if (absent && (!(bool)_batchOfficeOffered.Invoke(null, new object[] { good }) ||
                           (int)_batchOfficeLeft.Invoke(null, new object[] { office }) < n))
                throw new InvalidOperationException("The trade office's daily allowance changed.");
            float step = ClassicStockStep(buy, office, absent);
            if (Math.Abs(effect.Supply - step * n) > .001f || float.IsNaN(effect.Supply))
                throw new InvalidOperationException("Office availability or cargo supply changed.");
            var cart = ResolveClassicCart(market, trade.ClassicCart, actor);
            HashSet<Good> wharf = null;
            HashSet<Good> eligible = buy ? null : new HashSet<Good>((IEnumerable<Good>)
                _batchEligible.Invoke(null, new object[] { market, good, cart }));
            var result = new ClassicSettlement { Port = port, Currency = currency, Office = office, Absent = absent,
                Paid = new int[n], Pressure = new double[n] };
            var delta = new long[4];
            var scratch = _batchFxStateCtor.Invoke(null);
            double supply = market.currentSupply[good];
            for (int i = 0; i < n; i++)
            {
                ShipItem item = buy ? prefab : sales[i];
                if (buy)
                {
                    var purchase = trade.Purchases[i];
                    if ((!absent && supply < market.supplyPurchaseLimit) || !purchase.Item.Sold ||
                        purchase.Item.PrefabIndex != prefab.GetComponent<SaveablePrefab>().prefabIndex ||
                        purchase.CargoPort != trade.ClassicCart)
                        throw new InvalidOperationException("Stock or delivery has changed.");
                }
                else
                {
                    if (item == null || !eligible.Remove(item.GetComponent<Good>()) || LocalFinanced(item) ||
                        !ItemSync.TryNativeCargoScope(item, out int slot, out int parent))
                        throw new InvalidOperationException("Cargo is no longer available for sale.");
                    if (cart != null && (slot != 100 + trade.ClassicCart || !cart.cargo.Contains(item)))
                        throw new InvalidOperationException("Cargo is not stored in that cart.");
                    if (cart == null)
                    {
                        if (slot >= 0) throw new InvalidOperationException("Withdraw stored cargo before selling.");
                        if (parent > 0)
                        {
                            // EO explicitly includes vessels docked at a registered
                            // wharf serving this market. Other house/scene parents
                            // do not acquire warehouse sale permission by proximity.
                            if (wharf == null)
                                wharf = new HashSet<Good>((IEnumerable<Good>)_batchWharfGoods.Invoke(null, new object[] { market }));
                            if (!wharf.Contains(item.GetComponent<Good>()))
                                throw new InvalidOperationException("Move cargo out of its house or scene storage to the warehouse.");
                        }
                    }
                }
                if (cart != null)
                {
                    int fee = (int)_batchCartFee.Invoke(null, new object[] { cart, item, buy ? 10 : 20 });
                    int storage = buy ? 0 : cart.GetWithdrawPrice(cart.cargo.IndexOf(item));
                    if (fee < 0 || storage < 0) throw new InvalidOperationException("Invalid cart fee.");
                    delta[(int)cart.currency] -= (long)fee + storage;
                }

                float price = market.GetGoodPriceAtSupply(good, (float)(supply + (buy ? 0 : 1)));
                float spread = Convert.ToSingle(_batchSpread.Invoke(null, new object[] { (double)price }));
                int raw = buy && office != 0 ? (int)_batchOfficeBuyRaw.Invoke(null, new object[] { market, good, supply, absent }) :
                    Mathf.RoundToInt(price * (1f + (buy ? spread : -spread)));
                double condition = buy ? 1d : Convert.ToDouble(_batchFactor.Invoke(null, new object[] { item }));
                object quote;
                byte[] previous = _classicHostQuoteLevels;
                _classicHostQuoteLevels = hostQuoteLevels;
                try { quote = _batchQuote.Invoke(null, new object[] { (double)raw, market, currency, buy, condition, false }); }
                finally { _classicHostQuoteLevels = previous; }
                int total = (int)Get(quote, "Total");
                double gross = Convert.ToDouble(Get(quote, "Gross"));
                result.Paid[i] = total;
                delta[currency] += buy ? -(long)total : total;
                supply += step;
                if (buy)
                    result.Pressure[i] = (double)_batchQueue.Invoke(null, new[] { scratch, currency, gross, true, _batchSource });
                else
                {
                    var remembered = new object[] { item, 0, 0d };
                    bool known = (bool)_batchPressure.Invoke(null, remembered);
                    _batchSale.Invoke(null, new[] { scratch, currency, gross, _batchSource, known, remembered[1], remembered[2] });
                }
            }

            bool shared = WalletSync.Instance?.Shared == true;
            if (!ClassicOrderMatches(trade, delta, shared, PlayerGold.currency))
                throw new InvalidOperationException("Order price, fees or wallet changed.");
            trade.Overhaul = new EconomyDeltaMsg { Cargo = (double[])_batchFxStateCargo.GetValue(scratch) };
            trade.Market[0] = new TradeMarketEffect { Port = effect.Port, Good = effect.Good, Supply = step * n, Traded = buy ? -n : n };
            return result;
        }

        internal static bool ClassicOrderMatches(TradePurchaseMsg trade, long[] delta, bool shared, int[] wallet)
        {
            var claimed = shared ? trade.SharedWallet : trade.PersonalWallet;
            if ((shared ? trade.PersonalWallet : trade.SharedWallet).Length != 0 || claimed.Length != 4 ||
                (shared && (wallet == null || wallet.Length != 4))) return false;
            for (int i = 0; i < 4; i++)
            {
                if (claimed[i] != delta[i]) return false;
                if (shared && (wallet[i] + delta[i] > int.MaxValue ||
                    (delta[i] < 0 && wallet[i] + delta[i] < 0))) return false;
            }
            return true;
        }
    }
}
