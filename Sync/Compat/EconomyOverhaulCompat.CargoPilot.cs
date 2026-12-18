using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static string _pilotAssemblySha;
        private static bool _pilotBookReady;
        private static System.Reflection.FieldInfo _pilotAmounts, _pilotMaterials, _pilotNotice;
        private static System.Reflection.FieldInfo[] _pilotLocalReports;
        private static System.Reflection.MethodInfo _pilotCurrency, _pilotOffice, _pilotCart, _pilotQuantity;

        internal static void InstallCargoPilotBook(Harmony harmony, bool checkoutReady)
        {
            if (!checkoutReady || !TradeSalesOn) return;
            _pilotAmounts = AccessTools.DeclaredField(typeof(EconomyUI), "textGoodAmounts");
            _pilotMaterials = AccessTools.DeclaredField(typeof(EconomyUI), "buttonMaterials");
            _pilotNotice = AccessTools.DeclaredField(typeof(EconomyUI), "textConversionInfo");
            _pilotLocalReports = Array.ConvertAll(new[] { "textBuyPrice", "textSellPrice", "textProfit",
                "textProfitPercent", "textDaysAgo" }, name => AccessTools.DeclaredField(typeof(EconomyUI), name));
            _pilotCurrency = AccessTools.DeclaredMethod(T("Fx"), "Currency", new[] { typeof(IslandMarket) });
            _pilotOffice = FindPilotOffice();
            _pilotCart = FindPilotCart();
            _pilotQuantity = AccessTools.DeclaredMethod(T("BulkTrade"), "HeldQuantity", Type.EmptyTypes);
            _pilotBookReady = _pilotAmounts != null && _pilotMaterials != null && _pilotNotice != null &&
                Array.TrueForAll(_pilotLocalReports, f => f != null) && _pilotCurrency != null &&
                _pilotOffice != null && _pilotCart != null && _pilotQuantity != null &&
                Patch(harmony, "BulkTradeUI", "RefreshLabels", postfix: nameof(PilotBookLabels));
        }

        // EO recalculates both prices and button.unclickable from local state
        // every 0.15 s. Its local validation must not shadow the canonical ledger.
        private static void PilotBookLabels(EconomyUI ___ui, EconomyUIButton ___buy, EconomyUIButton ___sell,
            UnityEngine.TextMesh ___loanText, GoPointerButton ___loan, GoPointerButton ___cart, bool ___cartSelected)
        {
            if (___ui == null || !___ui.uiActive) return;
            if (!CargoPilotActive) { CaptureNativeQuoteReference(___ui, ___cartSelected); return; }
            try
            {
                // The island list uses local rumours and EO conversion estimates,
                // not the server's market. Never present these as verified offers.
                foreach (var field in _pilotLocalReports)
                    if (field.GetValue(___ui) is UnityEngine.TextMesh text && text != null) text.text = "";
                if (_pilotNotice.GetValue(___ui) is UnityEngine.TextMesh notice && notice != null)
                    notice.text = CoopBehaviour.Instance.Dedicated.SupportsNativeCargoQuotes
                        ? "Server quotes only. Local warehouse." : "Server quotes only. Local warehouse, one unit.";
                if (___cart != null)
                {
                    ___cart.unclickable = !___cartSelected;
                    ___cart.description = ___cartSelected ? "Switch to the warehouse." : "Cart delivery unavailable.";
                }
                string error = ___cartSelected ? "Switch to the warehouse." : PilotSelectionError(___ui);
                CoopBehaviour.Instance.Dedicated.CargoTrade.RenderPilotBook(___ui, ___buy, ___sell, error,
                    _pilotAmounts.GetValue(___ui) as UnityEngine.TextMesh, _pilotMaterials.GetValue(___ui) as UnityEngine.Material[], ___loan, ___loanText);
            }
            catch (Exception ex) { Fault("cargo pilot labels", ex); }
        }

        private static bool CargoPilotActive => CoopBehaviour.Instance?.Dedicated?.SupportsCargoPriceGrid == true;

        internal static bool AllowLiveMarketTrade(EconomyUI ui)
        {
            var net = CoopBehaviour.Instance?.Net;
            if (!MarketsOn || !SessionGateway.IsDedicatedPlaying ||
                !SessionGateway.HasRemoteModFeature(net, ModFeatures.EoMarketContinuation124)) return true;
            if (MarketSync.Instance?.CanTradeAtCanonicalPort(AuthoritativeCargoTradePatches.ReadSelectedMarket(ui)) == true)
                return true;
            Notify("Wait for this port's shared stock to load before trading.");
            return false;
        }

        private static bool AllowOutsideCargoPilot()
        {
            try
            {
                if (!CargoPilotActive) return true;
                Notify("Economy Overhaul finance, FX and offices are unavailable in this cargo pilot.");
                return false;
            }
            catch (Exception e) { Fault("cargo pilot guard", e); return !SessionGateway.IsDedicatedPlaying; }
        }

        // Exact data that the operator collected on a disposable reference client.
        // Include all live BepInEx values to fail closed if the profile drifts.
        internal static bool TryCargoPilotIdentity(out string assembly, out string settings)
        {
            assembly = settings = "";
            return Present && MarketsOn && _pilotBookReady && TryEconomyOverhaulFingerprint(out assembly, out settings);
        }

        private static bool TryEconomyOverhaulFingerprint(out string assembly, out string settings)
        {
            assembly = settings = "";
            try
            {
                if (!Present ||
                    !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) ||
                    info?.Instance == null || info.Metadata.Version?.ToString() != "1.2.4")
                    return false;
                using (var sha = SHA256.Create())
                {
                    if (_pilotAssemblySha == null)
                    {
                        using (var stream = File.OpenRead(info.Location)) _pilotAssemblySha = IdentityCrypto.ToHex(sha.ComputeHash(stream));
                    }
                    var config = info.Instance.Config;
                    var keys = new List<BepInEx.Configuration.ConfigDefinition>(config.Keys);
                    keys.Sort((a, b) =>
                    {
                        int cmp = StringComparer.Ordinal.Compare(a.Section, b.Section);
                        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Key, b.Key);
                    });
                    using (var data = new MemoryStream())
                    using (var writer = new BinaryWriter(data, new UTF8Encoding(false), true))
                    {
                        writer.Write(keys.Count);
                        foreach (var key in keys)
                        {
                            writer.Write(key.Section);
                            writer.Write(key.Key);
                            writer.Write(config[key].GetSerializedValue());
                        }
                        writer.Flush();
                        data.Position = 0;
                        settings = IdentityCrypto.ToHex(sha.ComputeHash(data));
                    }
                }
                assembly = _pilotAssemblySha;
                return true;
            }
            catch (Exception ex) { Fault("cargo pilot fingerprint", ex); return false; }
        }

        internal static int PilotQuantity()
        {
            try
            {
                return _pilotQuantity != null && _pilotQuantity.Invoke(null, null) is int value ? value : 0;
            }
            catch (Exception ex) { Fault("cargo pilot quantity", ex); return 0; }
        }

        private static System.Reflection.MethodInfo FindPilotOffice() =>
            AccessTools.DeclaredMethod(T("OfficeBook"), "Active", new[] { typeof(EconomyUI) });

        private static System.Reflection.MethodInfo FindPilotCart() =>
            AccessTools.DeclaredMethod(T("CartDelivery"), "Hired", new[] { typeof(IslandMarket), typeof(string).MakeByRefType() });

        private static string PilotSelectionError(EconomyUI ui, int quantity = 0)
        {
            if (quantity <= 0) quantity = PilotQuantity();
            if (quantity < 1 || quantity > (CoopBehaviour.Instance?.Dedicated?.SupportsNativeCargoQuotes == true ? CargoTxWire.NativeLimit : 1))
                return "This market does not allow that order size.";
            var market = AuthoritativeCargoTradePatches.ReadSelectedMarket(ui);
            if (market == null || !(_pilotOffice.Invoke(null, new object[] { ui }) is int office) || office != 0 ||
                (_pilotCart.Invoke(null, new object[] { market, null }) is CargoCarrier carrier && carrier != null))
                return "This market supports the local warehouse only, without an office or hired cart.";
            // EO can override a port's settlement currency independently of its
            // vanilla region. Never silently settle that trade in vanilla coins.
            if (!(_pilotCurrency.Invoke(null, new object[] { market }) is int native) ||
                native < 0 || native > 2 || native != market.GetPortRegion())
                return "This port uses a currency outside the verified catalog.";
            return AuthoritativeCargoTradePatches.ReadCurrency(ui) == native ? null : "Select the local currency.";
        }

        internal static bool ReadCargoPilotSelection(EconomyUI ui, bool buy, out CargoTradeQuoteRequestMsg request,
            out int displayedPrice, out string error, int quantity = 0)
        {
            request = null;
            displayedPrice = 0;
            error = "The pilot supports one ordinary cargo at the local trade office, without cart or loan.";
            if (ui == null || !ui.uiActive) return false;
            try
            {
                int resolvedQuantity = quantity > 0 ? quantity : PilotQuantity();
                string selectionError = PilotSelectionError(ui, resolvedQuantity);
                if (selectionError != null) { error = selectionError; return false; }
                // Don't ask EO to validate a transaction against its local stock,
                // gold or cached UI prices. Only the server can quote/settle the grid.
                return AuthoritativeCargoTradePatches.TryRead(ui, buy, out request, out displayedPrice, out error,
                    readDisplayedPrice: false, saleFilter: item => !LocalFinanced(item) &&
                        (SessionGateway.AtomicCargoCredit || !(FinancedCargoSync.Instance?.Blocks(item) ?? false)),
                    quantity: resolvedQuantity);
            }
            catch (Exception ex) { Fault("cargo pilot selection", ex); return false; }
        }
    }
}
