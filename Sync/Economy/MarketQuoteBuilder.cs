using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static class MarketQuoteBuilder
    {
        internal static MarketQuotesMsg ForServer(TradeBookQuotesMsg book, bool extended)
        {
            if (extended) return book;
            if (book.CurrencyIndex != book.LocalCurrency) throw new ArgumentException("Legacy quotes must be local");
            return new MarketQuotesMsg {
                MarketRevision = book.MarketRevision, Port = book.Port, CurrencyIndex = book.CurrencyIndex,
                Buy = book.Buy, Sell = Array.ConvertAll(book.Sell, price => Math.Max(0, price))
            };
        }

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
        internal static TradeBookQuotesMsg Capture(MarketPort port, float[] stock, ulong revision,
            byte currency, MarketQuotesMsg previous, Func<int, bool> exists, Func<int, bool> available,
            Func<int, int> buy, Func<int, int> sell, Func<int, int> convertBuy, Func<int, int> convertSell,
            byte localCurrency, bool allowsConversion, float purchaseLimit)
        {
            int count = stock.Length;
            if (port.Supply == null || port.Supply.Length != count || count > EconomyStateMsg.MaxGoods) return null;
            for (int i = 0; i < count; i++)
                if (port.Supply[i] != stock[i]) return null;

            bool local = currency == localCurrency;
            var old = previous as TradeBookQuotesMsg;
            var result = new TradeBookQuotesMsg { MarketRevision = revision, Port = port.Port,
                LocalCurrency = localCurrency, AllowsConversion = allowsConversion,
                Available = local ? new int[count] : Array.Empty<int>(),
                CurrencyIndex = currency, Buy = new int[count], Sell = new int[count] };
            bool changed = old == null || old.CurrencyIndex != currency || old.Buy.Length != count ||
                old.LocalCurrency != localCurrency || old.AllowsConversion != allowsConversion;
            for (int i = 0; i < count; i++)
            {
                if (exists(i))
                {
                    if (available(i))
                    {
                        result.Buy[i] = convertBuy(buy(i));
                        if (local) result.Available[i] = (int)Math.Floor(Math.Max(0f, stock[i] - purchaseLimit + 1f));
                    }
                    result.Sell[i] = convertSell(sell(i));
                }
                else result.Sell[i] = -1; // Zero is a valid rounded sale price.
                if (!changed && (previous.Buy[i] != result.Buy[i] || previous.Sell[i] != result.Sell[i] ||
                    (local && old.Available[i] != result.Available[i])))
                    changed = true;
            }
            return changed ? result : null;
        }
    }
}
