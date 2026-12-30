using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // The independent sign authority supplies the surveyed hull, home/berth, and exact
        // admitted release/settings. The price inputs come ONLY from the current EO world
        // market. Never substitute spot, displayed player prices, vanilla FX, or static defaults.
        internal bool TryPriceOpenWorldRental(WorldDatabase world, RentalTariff124 sign, out RentalTariff124 quote)
        {
            quote = null;
            if (!QualifiedRentalMarket(world, sign)) return false;
            return PriceCurrentSign(sign, out quote);
        }

        private bool QualifiedRentalMarket(WorldDatabase world, RentalTariff124 sign)
        {
            if (!ReferenceEquals(world, _db) || sign == null || sign.DurableProfile < 2 ||
                _eoFleetInvalid || CargoPriceGridActive || !_hasMarket || _marketVanillaStock || !_marketHasFx ||
                _primaryEconomyNetId == 0 || _marketRevision == 0 || _marketFxDay != _db.GameDay ||
                !IsValidPositiveRates(_marketSmooth) || !_marketPorts.ContainsKey((short)sign.Port) ||
                !sign.Verified(out _) || _marketContinuation == null || _marketContinuation.SettingsSha256 != sign.SettingsDigest)
                return false;
            string version = sign.DurableProfile == 2 ? ModCatalog.EconomyOverhaul124Version : ModCatalog.EconomyOverhaul133Version;
            string id = ModCatalog.EconomyOverhaulGuid;
            string prefix = id + "@";
            bool Matches(string value) => value == version || value == version + ".0";
            bool qualified = false;
            foreach (var value in _config?.RequiredModGuids ?? Enumerable.Empty<string>())
            {
                if (value == null || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Matches(value.Substring(prefix.Length))) return false;
                qualified = true;
            }
            foreach (var pin in _pinnedCaps)
            {
                if (pin == null || !string.Equals(pin.Guid, id, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Matches(pin.Version) || ((ModFeatures)pin.FeatureFlags & ModFeatures.SharedMarkets) == 0) return false;
                qualified = true;
            }
            return qualified;
        }

        // EO Rentals.Rate reads CurrencyMarket.currentPrices when that singleton exists.
        // EO Fx.Sync writes Single(smoothed) there. Only with no singleton does Rate read
        // Single(spot). An unsynchronised or custom currency market is not a matching witness.
        internal bool MatchesRentalReturnRate(WorldDatabase world, RentalTariff124 sign, RentalReturnBasis basis)
        {
            if (basis == null || !QualifiedRentalMarket(world,sign) || !IsValidPositiveRates(_marketRates)) return false;
            if (basis.RateSource == RentalRateSource.NativeCurrencyMarket) return (float)_marketSmooth[sign.Currency] == basis.Rate;
            return basis.RateSource == RentalRateSource.AbsentMarketFallback && (float)_marketRates[sign.Currency] == basis.Rate;
        }

        private bool PriceCurrentSign(RentalTariff124 sign, out RentalTariff124 quote)
        {
            quote = null;
            // Both named releases' base regions use currency index 3 for gold and the
            // region's own index for local coin. A custom region/catalog needs another witness.
            var result = sign.Copy();
            result.FxDay = _marketFxDay;
            result.GoldRate = _marketSmooth[3];
            result.HomeRate = _marketSmooth[result.Currency];
            double hireValue = result.Price / result.GoldRate * result.HomeRate;
            double deposit = Math.Round(0.20 * hireValue, MidpointRounding.ToEven);
            double daily = Math.Round(0.05 * hireValue, MidpointRounding.ToEven);
            if (!(deposit >= 1 && deposit <= int.MaxValue && daily >= 1 && daily <= int.MaxValue)) return false;
            result.Deposit = (int)deposit;
            result.Daily = (int)daily;
            if (!result.Verified(out _)) return false;
            quote = result;
            return true;
        }
    }
}
