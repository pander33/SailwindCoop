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
        private static bool CargoPilotActive => CoopBehaviour.Instance?.Dedicated?.SupportsCargoPriceGrid == true;

        private static bool AllowOutsideCargoPilot()
        {
            if (!CargoPilotActive) return true;
            Notify("Economy Overhaul finance, FX and offices are unavailable in this cargo pilot.");
            return false;
        }

        // Exact data that the operator collected on a disposable reference client.
        // Include all live BepInEx values to fail closed if the profile drifts.
        internal static bool TryCargoPilotIdentity(out string assembly, out string settings)
        {
            assembly = settings = "";
            try
            {
                if (!Present || !MarketsOn || FindPilotOffice() == null || FindPilotCart() == null ||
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

        internal static bool IsSinglePilotTrade()
        {
            try
            {
                var count = AccessTools.DeclaredMethod(T("BulkTrade"), "HeldQuantity", Type.EmptyTypes);
                return count != null && count.Invoke(null, null) is int value && value == 1;
            }
            catch (Exception ex) { Fault("cargo pilot quantity", ex); return false; }
        }

        private static System.Reflection.MethodInfo FindPilotOffice() =>
            AccessTools.DeclaredMethod(T("OfficeBook"), "Active", new[] { typeof(EconomyUI) });

        private static System.Reflection.MethodInfo FindPilotCart() =>
            AccessTools.DeclaredMethod(T("CartDelivery"), "Hired", new[] { typeof(IslandMarket), typeof(string).MakeByRefType() });

        internal static bool ReadCargoPilotSelection(EconomyUI ui, bool buy, out CargoTradeQuoteRequestMsg request,
            out int displayedPrice, out string error)
        {
            request = null;
            displayedPrice = 0;
            error = "The pilot supports one ordinary cargo at the local trade office, without cart or loan.";
            if (ui == null || !ui.uiActive || !IsSinglePilotTrade()) return false;
            try
            {
                var market = AuthoritativeCargoTradePatches.ReadSelectedMarket(ui);
                var cart = FindPilotCart();
                if (market == null || cart == null ||
                    !(FindPilotOffice()?.Invoke(null, new object[] { ui }) is int office) || office != 0 ||
                    (cart.Invoke(null, new object[] { market, null }) is CargoCarrier carrier && carrier != null))
                    return false;
                // Don't ask EO to validate a transaction against its local stock,
                // gold or cached UI prices. Only the server can quote/settle the grid.
                return AuthoritativeCargoTradePatches.TryRead(ui, buy, out request, out displayedPrice, out error,
                    readDisplayedPrice: false, saleFilter: item => !LocalFinanced(item) && !(FinancedCargoSync.Instance?.Blocks(item) ?? false));
            }
            catch (Exception ex) { Fault("cargo pilot selection", ex); return false; }
        }
    }
}
