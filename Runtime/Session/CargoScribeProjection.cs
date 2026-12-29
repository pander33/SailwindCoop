using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    // Projects only the information the server settled. No native trade actions or Unity
    // singletons here; especially no EconomyUIReceiptScribe.AddTransaction, which reads the
    // currently selected port and current day even if this acknowledgement is for an old book.
    internal static class CargoScribeProjection
    {
        internal static CargoReceiptTerms Describe(CargoTradeQuoteRequestMsg input, CargoTradeQuoteMsg quote,
            int port, string name, int day, int selectedGood)
        {
            if (input == null || quote == null || input.RequestId == Guid.Empty || quote.RequestId != input.RequestId ||
                quote.Code != CargoTxCode.Ok || quote.QuoteId == Guid.Empty || input.PortId != port ||
                input.PayoffItemId != 0 || input.Borrow || !string.IsNullOrEmpty(quote.Detail) ||
                input.Buys == null || input.Sales == null) return null;
            // Credit changes NetCost by the borrowed/repaid balance. With protocol 156 there
            // is no separate gross price field; never print that balance as the cost of cargo.
            if (input.Buys.Length == 1 && input.Sales.Length == 0 && input.Buys[0].Good == selectedGood)
                return CargoReceiptTerms.Create(port, name, day, selectedGood, input.Buys[0].Quantity,
                    input.Currency, quote.NetCost, Array.Empty<uint>());
            if (input.Buys.Length != 0 || input.Sales.Length == 0 || input.Sales.Length > CargoTxWire.NativeLimit) return null;
            // TryRead selected exactly these eligible warehouse items of the same good.
            return CargoReceiptTerms.Create(port, name, day, selectedGood, -input.Sales.Length, input.Currency,
                quote.NetCost, Array.ConvertAll(input.Sales, s => s.ItemId));
        }

        internal static TradeReceipt Apply(TradeReceipt[] printed, TradeReceipt draft, CargoReceiptTerms terms,
            int netCost, int currentPort, int currentDay)
        {
            if (printed == null || printed.Length != 12 || terms == null || !terms.ValidCost(netCost))
                throw new ArgumentException("Cannot project a receipt without its exact native trade terms.");
            int total = Math.Abs(netCost);
            bool originalBook = currentPort == terms.Port && currentDay == terms.Day;
            bool compatibleDraft = draft == null || draft.day < 0 ||
                (string.Equals(draft.portName, terms.PortName, StringComparison.Ordinal) &&
                 draft.day >= terms.Day - 1 && draft.day <= terms.Day);
            if (!originalBook || !compatibleDraft)
            {
                // A late/status reply must not replace the active book's unrelated draft.
                // Its original book is no longer available: keep a separate dated print.
                Print(printed, NewLine(terms, total));
                return draft;
            }
            if (draft == null || draft.day < 0) return NewLine(terms, total);

            int empty = -1;
            for (int i = 0; i < draft.goods.Length; i++)
            {
                int amount = draft.tradeAmounts[i];
                if (draft.goods[i] == terms.Good && draft.tradeCurrencies[i] == terms.Currency &&
                    Math.Sign(amount) == Math.Sign(terms.Quantity))
                {
                    long nextAmount = (long)amount + terms.Quantity, nextTotal = (long)draft.tradeTotals[i] + total;
                    if (nextAmount < -int.MaxValue || nextAmount > int.MaxValue || nextTotal > int.MaxValue)
                    {
                        Print(printed, draft);
                        return NewLine(terms, total); // an exact total needs a new page rather than signed overflow
                    }
                    draft.tradeAmounts[i] = (int)nextAmount;
                    draft.tradeTotals[i] = (int)nextTotal;
                    draft.day = terms.Day;
                    return draft;
                }
                if (empty < 0 && draft.goods[i] <= 0) empty = i;
            }
            if (empty >= 0)
            {
                SetLine(draft, empty, terms, total);
                return draft;
            }
            Print(printed, draft);
            return NewLine(terms, total);
        }

        private static TradeReceipt NewLine(CargoReceiptTerms terms, int total)
        {
            var receipt = new TradeReceipt();
            SetLine(receipt, 0, terms, total);
            return receipt;
        }

        private static void SetLine(TradeReceipt r, int i, CargoReceiptTerms t, int total)
        {
            r.day = t.Day; r.portName = t.PortName;
            r.goods[i] = t.Good; r.tradeAmounts[i] = t.Quantity;
            r.tradeTotals[i] = total; r.tradeCurrencies[i] = t.Currency;
        }

        private static void Print(TradeReceipt[] printed, TradeReceipt r)
        {
            Array.Copy(printed, 0, printed, 1, printed.Length - 1);
            printed[0] = r;
        }
    }
}
