using System;

namespace SailwindCoop.WorldServer
{
    // Pure EO 1.3.3 arithmetic for comparison with already-computed native warehouse quotes.
    // This does not resolve a council, authorize a trade, publish a quote, or mutate the world.
    internal static class EoObservedCouncilPrice133
    {
        private static bool Finite(double x) => !double.IsNaN(x) && !double.IsInfinity(x);

        // marketRaw already includes the native market's float spread and midpoint-even rounding.
        // effectiveFee is AFTER regional council/FX terms. originalPaidInBase is cash plus financed principal
        // using the respective lender currencies. Neither input can be derived from an old price grid.
        internal static bool TryUnit(int marketRaw, bool buying, double councilBonus, double nativePaymentRate,
            double condition, double effectiveFee, bool roundGoldUp, bool samePort,
            double originalPaidInBase, float originalCut, out int raw, out int gross, out int total)
        {
            raw = gross = total = 0;
            if (marketRaw < 0 || !Finite(councilBonus) || !Finite(nativePaymentRate) || nativePaymentRate <= 0 ||
                !Finite(condition) || condition < 0 || condition > 1 || !Finite(effectiveFee) || effectiveFee < 0 || effectiveFee > 1 ||
                (samePort && (buying || !Finite(originalPaidInBase) || originalPaidInBase < 0 || !(originalCut >= 0f && originalCut <= 1f)))) return false;
            double part = 1d + (buying ? -councilBonus : councilBonus) * 5d / 100d;
            double signed = Math.Round(marketRaw * part, MidpointRounding.ToEven);
            if (!Finite(signed) || signed < int.MinValue || signed > int.MaxValue) return false;
            double adjusted = Math.Max(0d, signed);
            if (samePort)
            {
                double remembered = Math.Floor(originalPaidInBase + 0.000001d);
                double repriced = Math.Floor(marketRaw * (originalCut > 0f && originalCut < 1f ? (double)originalCut : 1d) + 0.000001d);
                // ResaleRaw caps in double, then casts once: a large financed basis is not an overflowing raw quote.
                adjusted = Math.Min(adjusted, Math.Max(remembered, repriced));
            }
            if (!Whole(adjusted)) return false;
            double amount = adjusted * nativePaymentRate;
            double first = roundGoldUp ? Math.Max(0d, Math.Ceiling(amount - 0.000001d)) : Math.Round(amount, MidpointRounding.ToEven);
            if (!Whole(first)) return false;
            double conditioned = buying ? first : (roundGoldUp ? Math.Max(0d, Math.Ceiling(first * condition - 0.000001d)) : Math.Floor(first * condition));
            double priced = conditioned * (buying ? 1d + effectiveFee : 1d - effectiveFee);
            double result = roundGoldUp ? Math.Max(0d, Math.Ceiling(priced - 0.000001d)) :
                effectiveFee == 0 ? Math.Round(priced, MidpointRounding.ToEven) : buying ? Math.Ceiling(priced) : Math.Floor(priced);
            if (!Whole(result)) return false;
            raw = (int)adjusted; gross = (int)conditioned; total = (int)result; return true;
        }

        // Ordinary pristine, locally payable warehouse orders only. The first sale samples pre-sale+1,
        // not pre-sale+step; subsequent quote units advance the double preview cursor by the council step.
        internal static bool TryPreviewSupply(float initial, double step, bool buying, int ordinal, out float sample)
        {
            sample=0;
            if (!Finite(initial) || !Finite(step) || step < 0.1d || step > 1d || ordinal < 0 || ordinal >= 20) return false;
            double cursor=initial;
            for (int i=0; i<ordinal; i++) cursor += buying ? -step : step;
            sample=(float)(cursor + (buying ? 0d : 1d)); return Finite(sample);
        }

        private static bool Whole(double nonNegativeRounded) => nonNegativeRounded >= 0 && nonNegativeRounded <= int.MaxValue;
    }
}