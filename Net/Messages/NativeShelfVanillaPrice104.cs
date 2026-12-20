using System;

namespace SailwindCoop.Net
{
    // Verified 1.0.4/1.0.5 ordinary non-bulk, non-CookableFood native path:
    // Shopkeeper.GetPrice then CurrencyMarket.GetBuyPriceInCurrency (fee=false).
    // Only qualified catalogue rows may use this helper; no default FX here.
    internal static class NativeShelfVanillaPrice104
    {
        private static readonly int[] ReputationThresholds =
            { 300, 1200, 3600, 9000, 18000, 36000, 72000, 144000, 288000, 576000 };

        internal static bool TryPrice(int nativeBaseValue, float shelfMultiplier, int reputation,
            double fxRate, out int coins)
        {
            coins = 0;
            float rate = (float)fxRate;
            if (nativeBaseValue <= 0 || !Positive(shelfMultiplier) || !Positive(rate)) return false;

            int level = 0;
            while (level < ReputationThresholds.Length && reputation >= ReputationThresholds[level]) level++;
            float retail = nativeBaseValue * shelfMultiplier;
            float discount = 0.05f * level;
            float discountAmount = retail * discount;
            float discounted = retail - discountAmount;
            double localNominal = Math.Round(discounted, MidpointRounding.ToEven);
            if (!(localNominal >= 0 && localNominal <= int.MaxValue) || !Positive(retail)) return false;
            float converted = rate * (float)(int)localNominal;
            double final = Math.Round(converted, MidpointRounding.ToEven);
            if (!(final >= 0 && final <= int.MaxValue)) return false;
            coins = (int)final;
            return true;
        }

        private static bool Positive(float value) =>
            value > 0f && !float.IsInfinity(value);
    }
}
