using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Static, operator-approved price samples. This is intentionally not an EO
    // simulator: no Unity assembly, client prices, interpolation, events or FX.
    internal sealed class CargoPriceGridProvider
    {
        internal const string Kind = "PriceGridV1";
        internal const string NativeKind = "NativeQuotesV2";
        // Separate discriminator: an older reader cannot silently apply a legacy reference.
        internal const string Witnessed107Kind = "NativeQuotes107V1";
        internal const string ReleasedEoDigest = "77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f";
        internal const string GameAssemblyDigest = SailwindBuildProfile.Assembly102;
        internal const string EconomyOverhaulGuid = "DogEggz.EconomyOverhaul";
        internal const string EconomyOverhaulVersion = "1.2.4";
        internal string AssemblySha256, SettingsSha256;
        internal bool MultiMarket, NativeQuotes, Witnessed107;

        // Provenance is for this optional observed pricing contract, not for admitting a mod to ordinary play.
        internal static bool SupportsNative124(SailwindBuildProfile game, string eoDigest, bool hasCouncil)
        {
            if (game == null || hasCouncil) return false;
            return game.AssemblySha256 == GameAssemblyDigest ||
                (game.AssemblySha256 == SailwindBuildProfile.Assembly107 &&
                 string.Equals(eoDigest, ReleasedEoDigest, StringComparison.OrdinalIgnoreCase));
        }
        internal int FxDay;
        internal bool RequiresVerifiedCondition => MultiMarket;

        internal sealed class PriceSteps
        {
            private readonly Dictionary<float, Price> _rows = new Dictionary<float, Price>();
            private readonly struct Price
            {
                internal readonly int Buy, Sell;
                internal Price(int buy, int sell) { Buy = buy; Sell = sell; }
            }

            internal bool CanTrade(float stock, bool buy, out int cost)
            {
                cost = 0;
                if (!_rows.TryGetValue(stock, out var row) || !_rows.ContainsKey(stock + (buy ? -1f : 1f)))
                    return false;
                cost = buy ? row.Buy : row.Sell;
                return true;
            }

            internal static PriceSteps Read(Dictionary<string, object> good, float initialStock)
            {
                var rows = SimpleJson.GetObjectList(good, "PriceSteps");
                if (rows.Count < 3 || rows.Count > 4096)
                    throw new InvalidDataException("A verified price grid needs 3–4096 contiguous stock rows.");
                var result = new PriceSteps();
                float prior = 0f;
                bool first = true;
                foreach (var row in rows)
                {
                    float stock = CargoTradeCatalog.RequiredNumber(row, "Stock", -1_000_000f, 1_000_000f);
                    if (!first && (prior + 1f != stock || stock - 1f != prior))
                        throw new InvalidDataException("Price grid stock rows must be sorted and exactly one unit apart in both directions.");
                    int buy = ReadPrice(row, "Buy");
                    int sell = ReadPrice(row, "Sell");
                    result._rows.Add(stock, new Price(buy, sell));
                    prior = stock;
                    first = false;
                }
                if (!result._rows.ContainsKey(initialStock))
                    throw new InvalidDataException("Initial cargo stock is outside the verified price grid.");
                return result;
            }

            private static int ReadPrice(Dictionary<string, object> row, string name)
            {
                if (!row.TryGetValue(name, out object raw) || !(raw is long value) || value < 0 || value > 100_000_000)
                    throw new InvalidDataException("Invalid localized whole-coin price in cargo grid: " + name);
                return (int)value;
            }
        }

        internal static CargoPriceGridProvider Read(object descriptor)
        {
            if (!(descriptor is Dictionary<string, object> row) ||
                !string.Equals(SimpleJson.GetString(row, "ModGuid", ""), EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsupported cargo price provider.");
            string kind = SimpleJson.GetString(row, "Kind", "");
            bool witnessed = kind == Witnessed107Kind;
            bool native = kind == NativeKind || witnessed;
            string assembly = ReadDigest(row, "AssemblySha256");
            if (witnessed && (assembly != ReleasedEoDigest ||
                SimpleJson.GetString(row, "ModVersion", "") != EconomyOverhaulVersion))
                throw new InvalidDataException("The witnessed warehouse provider requires the surveyed ordinary quote contract (EO 1.2.4).");
            if (kind != Kind && !native)
                throw new InvalidDataException("Unsupported quote provider.");
            int day = native ? SimpleJson.GetInt(row, "FxDay", -1) : 0;
            if (day < 0 || day > 1000000)
                throw new InvalidDataException("Invalid native quote reference FX day.");
            return new CargoPriceGridProvider
            {
                FxDay = day,
                NativeQuotes = native,
                Witnessed107 = witnessed,
                MultiMarket = native || SimpleJson.GetBool(row, "MultiMarket", false),
                AssemblySha256 = assembly,
                SettingsSha256 = ReadDigest(row, "SettingsSha256")
            };
        }

        internal bool Matches(HelloExtMsg hello)
        {
            if (hello == null || (hello.RequestedMode & HelloExtMsg.ModeFlagCargoPriceGrid) == 0 ||
                !string.Equals(SettingsSha256, hello.CargoProviderSettings, StringComparison.OrdinalIgnoreCase)) return false;
            if (Witnessed107 && (hello.GameBuild != "1.0.7" ||
                !string.Equals(AssemblySha256, hello.CargoProviderAssembly, StringComparison.OrdinalIgnoreCase))) return false;
            ModFeatures required = ModFeatures.SharedMarkets;
            if (RequiresVerifiedCondition)
                required |= ModFeatures.EconomyOverhaul | ModFeatures.EconomyCargoCondition124;
            if (NativeQuotes) required |= ModFeatures.EconomyNativeQuotes124;
            foreach (var row in hello.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                if (row != null && string.Equals(row.Guid, EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase) &&
                    (row.FeatureFlags & (ulong)required) == (ulong)required)
                    return true;
            return false;
        }

        private static string ReadDigest(Dictionary<string, object> row, string field)
        {
            string digest = SimpleJson.GetString(row, field, "");
            if (digest.Length != 64 || !CargoTradeCatalog.IsHex(digest) || digest == new string('0', 64))
                throw new InvalidDataException("The cargo provider requires a SHA-256 digest: " + field);
            return digest.ToLowerInvariant();
        }
    }
}
