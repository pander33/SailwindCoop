using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static bool? _nativeQuoteBinaryReady;

        internal static bool NativeCargoQuotesReady
        {
            get
            {
                if (!_pilotBookReady || !CargoConditionReady) return false;
                if (_nativeQuoteBinaryReady.HasValue) return _nativeQuoteBinaryReady.Value;
                try
                {
                    bool compatible = TryCargoPilotIdentity(out string release, out _) &&
                        CargoPriceGridProvider.SupportsNative124(NativeSailwindBuild.ObservedExactProfile, release, _verified133);
                    _nativeQuoteBinaryReady = compatible;
                    return compatible;
                }
                catch (Exception ex) { _nativeQuoteBinaryReady = false; Fault("native cargo binary fingerprint", ex); return false; }
            }
        }
        private static MethodInfo _ordinaryFxCurrency, _ordinarySpread, _ordinaryOrigin, _ordinaryQuote;
        private static FieldInfo _ordinaryQuoteTotal;
        private static bool _ordinaryQuoteResolved;
        internal static bool NativeOrdinaryMarketQuotes
        {
            get
            {
                if (!NativeMarketContinuationReady) return false;
                if (!_ordinaryQuoteResolved)
                {
                    _ordinaryQuoteResolved = true;
                    _ordinaryFxCurrency = AccessTools.DeclaredMethod(T("Fx"), "Currency", new[] { typeof(IslandMarket) });
                    _ordinarySpread = AccessTools.DeclaredMethod(T("Rules"), "Spread", new[] { typeof(double) });
                    _ordinaryOrigin = AccessTools.DeclaredMethod(T("Rules"), "PurchaseOriginAllowed", new[] { typeof(int), typeof(int) });
                    _ordinaryQuote = AccessTools.DeclaredMethod(T("Fx"), "Quote",
                        new[] { typeof(double), typeof(IslandMarket), typeof(int), typeof(bool), typeof(double), typeof(bool) });
                    _ordinaryQuoteTotal = _ordinaryQuote == null ? null : AccessTools.Field(_ordinaryQuote.ReturnType, "Total");
                }
                return _ordinaryFxCurrency?.ReturnType == typeof(int) && _ordinarySpread?.ReturnType == typeof(double) &&
                    _ordinaryOrigin?.ReturnType == typeof(bool) && _ordinaryQuoteTotal?.FieldType == typeof(int);
            }
        }

        internal static int NativeOrdinaryMarketCurrency(IslandMarket market) =>
            (int)_ordinaryFxCurrency.Invoke(null, new object[] { market });

        internal static bool NativeOrdinaryPurchaseAllowed(IslandMarket market, int good) =>
            (bool)_ordinaryOrigin.Invoke(null, new object[] { market.GetPortIndex(), good });

        internal static int NativeOrdinaryMarketUnit(IslandMarket market, int good, float supply, int currency, bool buy)
        {
            // Read-only, pristine ordinary warehouse unit: not a player-specific
            // checkout, damaged cargo, credit, an office book, or a cart fee.
            float @base = market.GetGoodPriceAtSupply(good, buy ? supply : supply + 1f);
            float margin = (float)(double)_ordinarySpread.Invoke(null, new object[] { (double)@base });
            int raw = Mathf.RoundToInt(@base * (1f + (buy ? margin : -margin)));
            var quote = _ordinaryQuote.Invoke(null, new object[] { (double)raw, market, currency, buy, 1d, false });
            int total = (int)_ordinaryQuoteTotal.GetValue(quote);
            if (total < 0 || total > 100000000) throw new InvalidDataException("Invalid ordinary EO market price.");
            return total;
        }

        private const string ReferenceExportOption = "--sailwind-coop-eo-reference-directory";
        private static string _referenceDirectory;
        private static bool _referenceOptionRead;
        private static int _retryReferenceKey = -1;
        private static float _retryReferenceAfter;
        private static readonly HashSet<int> ReferenceAttempts = new HashSet<int>();

        // Open a selected trade-book page in a disposable, offline reference
        // profile. Query the mod's patched market and pure per-unit settlement;
        // never call Execute, change stock, create cargo, or spend money.
        private static void CaptureNativeQuoteReference(EconomyUI ui, bool cartSelected)
        {
            if (!_referenceOptionRead)
            {
                _referenceOptionRead = true;
                string[] args = Environment.GetCommandLineArgs();
                int at = Array.IndexOf(args, ReferenceExportOption);
                if (at >= 0 && at + 1 < args.Length)
                {
                    try { _referenceDirectory = ResolveReferenceOutput(args[at + 1]); }
                    catch (Exception ex) { Fault("EO reference directory", ex); }
                }
            }
            if (_referenceDirectory == null || !NativeCargoQuotesReady || cartSelected ||
                CoopBehaviour.Instance?.CanUseSoloWorldFiles != true)
                return;
            try
            {
                var market = AuthoritativeCargoTradePatches.ReadSelectedMarket(ui);
                if (market == null || PilotSelectionError(ui) != null || PilotQuantity() != 1) return;
                int port = market.GetPortIndex(), good = ui.currentSelectedGood;
                if (port < 0 || port > short.MaxValue || good <= 0 || good > 255 || good == 45 || good == 51 ||
                    market.currentSupply == null || good >= market.currentSupply.Length || PrefabsDirectory.instance.GetGood(good) == null)
                    return;
                int key = (port << 8) | good;
                if ((_retryReferenceKey == key && Time.unscaledTime < _retryReferenceAfter) || !ReferenceAttempts.Add(key)) return;
                var game = NativeSailwindBuild.ObservedExactProfile;
                if (!TryCargoPilotIdentity(out string assembly, out string settings) ||
                    !CargoPriceGridProvider.SupportsNative124(game, assembly, _verified133))
                    throw new InvalidDataException("This EO or Sailwind binary is outside the verified observation profile.");

                var spread = AccessTools.DeclaredMethod(T("Rules"), "Spread", new[] { typeof(double) });
                var origin = AccessTools.DeclaredMethod(T("Rules"), "PurchaseOriginAllowed", new[] { typeof(int), typeof(int) });
                var quote = AccessTools.DeclaredMethod(T("Fx"), "Quote",
                    new[] { typeof(double), typeof(IslandMarket), typeof(int), typeof(bool), typeof(double), typeof(bool) });
                var total = quote == null ? null : AccessTools.Field(quote.ReturnType, "Total");
                var reputation = AccessTools.DeclaredMethod(T("Reputations"), "Account", new[] { typeof(IslandMarket) });
                var level = AccessTools.DeclaredMethod(T("Reputations"), "Level", new[] { typeof(int) });
                if (spread == null || quote == null || total == null || origin == null || reputation == null || level == null)
                    throw new MissingMemberException("Economy Overhaul native price, rounding or purchase origin");
                int currency = market.GetPortRegion();
                int account = (int)reputation.Invoke(null, new object[] { market });
                int feeLevel = (int)level.Invoke(null, new object[] { account });
                float initial = market.currentSupply[good];
                float limit = market.supplyPurchaseLimit;
                int worldDay = GameState.day;
                ReadFx(out int fxDay, out _, out _, out var smooth, out _);
                if (smooth?.Length != 4 || !Usable(smooth) || !CargoTradeCatalog.IsFinite(initial) ||
                    Math.Abs(initial) > 999900 || !CargoTradeCatalog.IsFinite(limit) || Math.Abs(limit) > 1000000)
                    throw new InvalidDataException("The selected EO market lacks a usable quote state.");
                bool allowed = (bool)origin.Invoke(null, new object[] { port, good });
                int Observe(float stock, bool buy)
                {
                    // In EO BulkTrade.Quote the sale reads price at post-sale
                    // stock but consumes the pre-sale state for each next unit.
                    float basePrice = market.GetGoodPriceAtSupply(good, buy ? stock : stock + 1f);
                    float margin = (float)(double)spread.Invoke(null, new object[] { (double)basePrice });
                    int raw = Mathf.RoundToInt(basePrice * (1f + (buy ? margin : -margin)));
                    var result = quote.Invoke(null, new object[] { (double)raw, market, currency, buy, 1d, false });
                    int coins = (int)total.GetValue(result);
                    if (coins < 0 || coins > 100000000) throw new InvalidDataException("Invalid native quote amount.");
                    return coins;
                }
                // Also compare the native book's real unit preview when
                // currently buyable. A poor/closed market can still provide
                // reference curve rows, but never a claim of this cross-check.
                bool liveBuyCrossChecked = false;
                var args = _tradeQuote.GetParameters();
                if (args.Length != 3 || !args[1].ParameterType.IsEnum)
                    throw new MissingMemberException("Economy Overhaul bulk preview");
                var batch = _tradeQuote.Invoke(null, new object[] { ui, Enum.ToObject(args[1].ParameterType, 0), 1 });
                var validGetter = AccessTools.PropertyGetter(_tradeQuote.ReturnType, "Valid");
                var totalGetter = AccessTools.PropertyGetter(_tradeQuote.ReturnType, "Total");
                if (validGetter == null || totalGetter == null)
                    throw new MissingMemberException("Economy Overhaul bulk preview totals");
                if (batch != null && (bool)validGetter.Invoke(batch, null))
                {
                    if ((long)totalGetter.Invoke(batch, null) != Observe(initial, true))
                        throw new InvalidDataException("Raw observation disagrees with the live EO unit quote.");
                    liveBuyCrossChecked = true;
                }
                // New 1.0.7 source must witness BOTH actually available native order previews.
                // No stock movement, handoff or transaction. Ineligible selections can be retried
                // after the tester changes their disposable warehouse, without reopening the game.
                bool current = game.AssemblySha256 == SailwindBuildProfile.Assembly107;
                bool sellChecked = false;
                if (current)
                {
                    var sell = _tradeQuote.Invoke(null, new object[] { ui, Enum.Parse(args[1].ParameterType, "Sell"), 1 });
                    sellChecked = sell != null && (bool)validGetter.Invoke(sell, null) &&
                        (long)totalGetter.Invoke(sell, null) == Observe(initial, false);
                    if (!liveBuyCrossChecked || !sellChecked)
                    {
                        _retryReferenceKey = key; _retryReferenceAfter = Time.unscaledTime + 5f;
                        ReferenceAttempts.Remove(key); return;
                    }
                }
                var stockRows = new List<Dictionary<string, object>>(81);
                float low = initial, high = initial;
                for (int i = 0; i < 40; i++) { low -= 1f; high += 1f; }
                float rowStock = low;
                bool containsInitial = false;
                for (int i = 0; i <= 80; i++)
                {
                    containsInitial |= rowStock == initial;
                    stockRows.Add(new Dictionary<string, object>
                    { ["Stock"] = rowStock, ["Buy"] = Observe(rowStock, true), ["Sell"] = Observe(rowStock, false) });
                    float next = rowStock + 1f;
                    if (next - 1f != rowStock) throw new InvalidDataException("Stock is not an exact reversible float32 unit.");
                    rowStock = next;
                }
                ReadFx(out int nextFxDay, out _, out _, out var nextSmooth, out _);
                if (!containsInitial || rowStock - 1f != high || worldDay != GameState.day || fxDay != nextFxDay ||
                    nextSmooth == null || !smooth.SequenceEqual(nextSmooth) || initial != market.currentSupply[good] ||
                    limit != market.supplyPurchaseLimit || feeLevel != (int)level.Invoke(null, new object[] { account }))
                    throw new InvalidDataException("Quote state drifted or has no exact reversible stock window.");
                var record = new Dictionary<string, object>
                {
                    ["Format"] = 2, ["Mode"] = current ? "EO124WitnessedWarehouse107" : "EO124NativeWarehouse",
                    ["GameAssemblySha256"] = game.AssemblySha256,
                    ["AssemblySha256"] = assembly, ["SettingsSha256"] = settings,
                    ["PortId"] = port, ["GoodId"] = good, ["PaymentCurrency"] = currency,
                    ["GameDay"] = worldDay, ["FxDay"] = fxDay, ["ReputationLevel"] = feeLevel,
                    ["SmoothedRates"] = smooth, ["InitialStock"] = initial, ["PurchaseLimit"] = limit,
                    ["OriginAllowed"] = allowed, ["LiveBuyCrossChecked"] = liveBuyCrossChecked, ["Rows"] = stockRows,
                };
                if (current)
                {
                    if (!TryCargoPilotIdentity(out _, out string finalSettings) || finalSettings != settings || fxDay != worldDay)
                        throw new InvalidDataException("Native settings or FX day changed during price observation.");
                    record["LiveSellCrossChecked"] = sellChecked;
                }
                var credit = ReadNativeCreditReference(port, account, currency, feeLevel, fxDay, smooth);
                if (credit != null) record["CreditReference"] = credit;
                string path = Path.Combine(_referenceDirectory, "eo124-port-" + port + "-good-" + good + ".json");
                byte[] bytes = new UTF8Encoding(false).GetBytes(SimpleJson.SerializeObject(record, false));
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(bytes, 0, bytes.Length);
                Plugin.Logger.LogInfo("[EconomyOverhaul] Recorded reference quote profile for port " + port + ", good " + good + ".");
            }
            catch (Exception ex) { Fault("EO native price observation", ex); }
        }

        private static Dictionary<string, object> ReadNativeCreditReference(int port, int account,
            int currency, int level, int fxDay, double[] smooth)
        {
            // Pure reference reads only. Never invoke EO's loan quote, native
            // settlement or pawn actions to create a runtime reference profile.
            if (!FinanceReady || level < 1 || level > 8 || account < 0 || account > 2 || account != currency ||
                !WorldPortCatalog.TryGetPort(port, out var island) || island.Region != account) return null;
            try
            {
                var rules = T("Rules");
                var reputation = T("Reputations");
                var loans = T("Loans");
                var regionCurrency = AccessTools.DeclaredMethod(rules, "RegionCurrency", new[] { typeof(int) });
                var capacity = AccessTools.DeclaredMethod(rules, "CreditLimit", new[] { typeof(int) });
                var interest = AccessTools.DeclaredMethod(rules, "Interest", new[] { typeof(int) });
                var required = AccessTools.DeclaredMethod(reputation, "Required", new[] { typeof(int), typeof(int) });
                var rate = AccessTools.DeclaredMethod(loans, "Rate", new[] { typeof(int) });
                if (regionCurrency?.Invoke(null, new object[] { account }) is not int lender || lender != currency ||
                    capacity?.Invoke(null, new object[] { level }) is not double observedCapacity ||
                    interest?.Invoke(null, new object[] { level }) is not double observedInterest ||
                    required?.Invoke(null, new object[] { account, level }) is not int low ||
                    required.Invoke(null, new object[] { account, level + 1 }) is not int next ||
                    rate?.Invoke(null, new object[] { currency }) is not double observedRate || observedRate != smooth[currency])
                    return null;
                return new Dictionary<string, object>
                {
                    ["PortId"] = port, ["LenderAccount"] = account, ["LenderCurrency"] = lender,
                    ["Level"] = level, ["MinimumReputation"] = low, ["MaximumReputation"] = next - 1,
                    ["CreditUnits"] = observedCapacity, ["Interest"] = observedInterest,
                    ["SmoothRate"] = observedRate, ["FxDay"] = fxDay,
                };
            }
            catch (Exception ex) { Fault("native cargo credit observation", ex); return null; }
        }

        private static string ResolveReferenceOutput(string path)
        {
            if (!Path.IsPathRooted(path)) throw new InvalidDataException("Use an existing absolute output directory.");
            var output = new DirectoryInfo(Path.GetFullPath(path));
            if (!output.Exists) throw new DirectoryNotFoundException("Create the output directory first.");
            string full = output.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string game = Directory.GetParent(Application.dataPath).FullName;
            string save = Path.GetFullPath(Application.persistentDataPath);
            foreach (string forbidden in new[] { game, save })
            {
                string root = forbidden.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Reference output must be outside the game and save directories.");
            }
            for (var dir = output; dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Reference output directory may not use a symlink or junction.");
            return full;
        }

        private static string Sha256File(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var hash = SHA256.Create())
                return IdentityCrypto.ToHex(hash.ComputeHash(stream));
        }
    }
}
