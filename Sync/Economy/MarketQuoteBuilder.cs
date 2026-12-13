using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static class MarketQuoteBuilder
    {
        internal static bool RateReady(int currency, double[] pending, double[] confirmed, float[] actual) =>
            currency >= 0 && currency < pending.Length && pending[currency] == 0 &&
            confirmed != null && currency < confirmed.Length && currency < actual.Length &&
            actual[currency] > 0 && actual[currency] == (float)confirmed[currency];

        internal static void InvalidateChangedRates(Dictionary<short, MarketQuotesMsg> sent, double[] before, double[] after)
        {
            if (before == null || after == null) { sent.Clear(); return; }
            List<short> changed = null;
            foreach (var pair in sent)
            {
                int i = pair.Value.CurrencyIndex;
                if (i < before.Length && i < after.Length && before[i] == after[i]) continue;
                if (changed == null) changed = new List<short>();
                changed.Add(pair.Key);
            }
            if (changed != null)
                foreach (short port in changed) sent.Remove(port);
        }

        // The game supplies the market spread and performs local currency rounding.
        // A missing buy offer does not prevent the player from selling to this port.
        internal static MarketQuotesMsg Capture(MarketPort port, float[] stock, ulong revision,
            byte currency, MarketQuotesMsg previous, Func<int, bool> exists, Func<int, bool> available,
            Func<int, int> buy, Func<int, int> sell, Func<int, int> convertBuy, Func<int, int> convertSell)
        {
            int count = stock.Length;
            if (port.Supply == null || port.Supply.Length != count || count > EconomyStateMsg.MaxGoods) return null;
            for (int i = 0; i < count; i++)
                if (port.Supply[i] != stock[i]) return null;

            var result = new MarketQuotesMsg { MarketRevision = revision, Port = port.Port,
                CurrencyIndex = currency, Buy = new int[count], Sell = new int[count] };
            bool changed = previous == null || previous.CurrencyIndex != currency || previous.Buy.Length != count;
            for (int i = 0; i < count; i++)
            {
                if (exists(i))
                {
                    if (available(i)) result.Buy[i] = convertBuy(buy(i));
                    result.Sell[i] = convertSell(sell(i));
                }
                if (!changed && (previous.Buy[i] != result.Buy[i] || previous.Sell[i] != result.Sell[i]))
                    changed = true;
            }
            return changed ? result : null;
        }
    }
}
