using System;
using System.Collections.Generic;
using System.Diagnostics;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Money is journaled at once, an item normally waits for the checkpoint. An item that was paid for
    // is journaled with its payment, so a crash cannot keep one without the other. Nothing else is: an
    // item out of a crate or into a pot must roll back together with the crate or the pot.
    //
    // The two messages use different channels, so either may come first. A buyer reports the payment
    // after the item, at most 15 s later (ShopSync.HoldUntilServerHasIt); a sale sends both at once.
    public sealed partial class WorldServerHost
    {
        private const long PurchaseWindowMs = 20_000, SaleWindowMs = 5_000;
        private const int MaxTradeItems = 512;

        private struct TradeItem
        {
            internal uint Id;
            internal uint Bubble;
            internal long At;
            internal bool Sale;
        }

        private struct TradePayment
        {
            internal uint Bubble;
            internal long At;
            internal bool Sale;
        }

        private readonly List<TradeItem> _tradeItems = new List<TradeItem>();
        private readonly List<TradePayment> _tradePayments = new List<TradePayment>();

        private static long TradeClockMs => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
        private static long TradeWindow(bool sale) => sale ? SaleWindowMs : PurchaseWindowMs;

        /// <summary>A new or removed loose item: journal it now if it is already paid for, else remember it.</summary>
        private void ObserveTradeItem(ActiveBubble bubble, uint itemId, bool sale, long wallNowMs)
        {
            long now = TradeClockMs;
            PruneTrades(now);
            foreach (var payment in _tradePayments)
                if (payment.Bubble == bubble.BubbleId && payment.Sale == sale)
                {
                    Economy.CommitItem(Database.Items[itemId], wallNowMs);
                    return;
                }
            if (_tradeItems.Count >= MaxTradeItems) _tradeItems.RemoveAt(0);
            _tradeItems.Add(new TradeItem { Id = itemId, Bubble = bubble.BubbleId, At = now, Sale = sale });
        }

        /// <summary>Called before the wallet change itself is journaled.</summary>
        internal void ObserveTradePayment(WorldClientSession session, bool sale, long wallNowMs)
        {
            long now = TradeClockMs;
            PruneTrades(now);
            uint bubble = session.Routing.BubbleId;
            bool found = false;
            for (int i = 0; i < _tradeItems.Count; i++)
            {
                var entry = _tradeItems[i];
                if (entry.Sale != sale || !Database.Items.TryGetValue(entry.Id, out var item) || item == null ||
                    entry.Bubble != bubble && item.OwnerPlayerId != session.PlayerId) continue;
                _tradeItems.RemoveAt(i--);
                if (!sale && item.Placement == ItemPlacementKind.Tombstone) continue; // used up before anything was paid
                Economy.CommitItem(item, wallNowMs);
                found = true;
            }
            // One report may cover several sales whose items are still on the way. A purchase is reported on its own.
            if (found && !sale) return;
            _tradePayments.RemoveAll(p => p.Bubble == bubble && p.Sale == sale);
            _tradePayments.Add(new TradePayment { Bubble = bubble, At = now, Sale = sale });
        }

        private void PruneTrades(long now)
        {
            _tradeItems.RemoveAll(e => now - e.At > TradeWindow(e.Sale));
            _tradePayments.RemoveAll(p => now - p.At > TradeWindow(p.Sale));
        }
    }
}
