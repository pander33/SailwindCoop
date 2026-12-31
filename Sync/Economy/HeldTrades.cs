using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal interface ITradeBookCut<T>
    {
        ITradeBookPayment Bind(Guid id,T[] items,uint[] resolved);
    }
    internal interface ITradeBookPayment
    {
        void Observe(Guid id,byte status,ulong op);
        void Finish();
    }

    // Do not mix a vanilla trade with another trade (or a fee) in the frame wallet diff.
    // Unity can destroy a sold object before its pending author request returns, so bind
    // by CLR reference and keep the eventual server ID, never its temporary local ID.
    internal sealed class HeldTrades<T> where T : class
    {
        internal sealed class Trade
        {
            internal Guid Id;
            internal int[] Delta;
            internal bool Sale, Shared;
            internal double Deadline, UnsentGrantDeadline;
            internal T[] Items;
            internal uint[] Ids;
            internal Guid CargoBatch;
            internal bool CargoDenied;
            internal ITradeBookCut<T> Book;
        }

        private readonly LinkedList<Trade> _queue = new LinkedList<Trade>();
        private sealed class SameReference : IEqualityComparer<T>
        {
            public bool Equals(T x, T y) => ReferenceEquals(x, y);
            public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
        // Scratch sets for a single drain pass. Unity's overloaded equality is
        // not an identity witness once a native sale has destroyed its object.
        private readonly HashSet<T> _waitingItems = new HashSet<T>(new SameReference());
        private readonly HashSet<uint> _waitingIds = new HashSet<uint>();

        private bool SharesWaitingItem(Trade t)
        {
            if (_waitingItems.Count == 0 && _waitingIds.Count == 0) return false;
            for (int i = 0; i < t.Ids.Length; i++)
                if ((t.Ids[i] != 0 && _waitingIds.Contains(t.Ids[i])) ||
                    (!ReferenceEquals(t.Items[i], null) && _waitingItems.Contains(t.Items[i]))) return true;
            return false;
        }

        private void RememberWaitingItems(Trade t)
        {
            for (int i = 0; i < t.Ids.Length; i++)
            {
                if (t.Ids[i] != 0) _waitingIds.Add(t.Ids[i]);
                if (!ReferenceEquals(t.Items[i], null)) _waitingItems.Add(t.Items[i]);
            }
        }

        internal void Add(int[] delta, bool sale, bool shared, double deadline, T[] items, uint[] ids, Guid cargoBatch=default, ITradeBookCut<T> book=null)
        {
            _queue.AddLast(new Trade
            {
                // The optional guest-sale route can correlate the later wallet debit/
                // credit with its existing cargo order without a new wire field.
                Id = sale && cargoBatch != Guid.Empty ? cargoBatch : Guid.NewGuid(),
                Delta = delta, Sale = sale, Shared = shared, Deadline = deadline, Items = items, Ids = ids, CargoBatch = cargoBatch, Book = book
            });
        }

        // A guest's native cargo batch has its own elected leader. This receipt only
        // releases the item-backed wallet request; it never pays the crew.
        internal bool HasBatch(Guid batch)
        {
            if (batch != Guid.Empty)
                foreach (var trade in _queue) if (trade.CargoBatch == batch) return true;
            return false;
        }

        // Start this clock only at the front of the unsent outbox, not at the
        // click. Once dispatched, an elapsed grant wait is never a refusal.
        internal uint[] BoundSaleIds(Guid batch, double now, out bool expired)
        {
            expired = false;
            if (batch == Guid.Empty) return null;
            foreach (var t in _queue)
            {
                if (t.CargoBatch != batch || !t.Sale) continue;
                if (Array.IndexOf(t.Ids, 0u) < 0) return (uint[])t.Ids.Clone();
                if (t.UnsentGrantDeadline == 0) t.UnsentGrantDeadline = now + 30;
                expired = now >= t.UnsentGrantDeadline;
                return null;
            }
            return null;
        }

        internal void ResolveBatch(Guid batch,bool accepted)
        {
            if(batch==Guid.Empty)return;
            foreach(var t in _queue) if(t.CargoBatch==batch)
            {
                t.CargoBatch=Guid.Empty;
                t.CargoDenied=!accepted;
                // The original deadline was measured from the click, not the
                // accepted cargo result. Keep its exact author binding until it
                // arrives or the current wallet session ends.
                if (accepted) t.Deadline = double.PositiveInfinity;
                return;
            }
        }

        internal void Bind(T item, int id)
        {
            if (ReferenceEquals(item, null) || id <= 0) return;
            foreach (var t in _queue)
                for (int i = 0; i < t.Items.Length; i++)
                    if (t.Ids[i] == 0 && ReferenceEquals(t.Items[i], item)) t.Ids[i] = (uint)id;
        }

        // Only wait on an earlier credit when this debit cannot be funded without
        // it. Reserve prior unsent debits on the same wallet as well. A credit in
        // another currency or wallet cannot finance this purchase.
        private static bool DependsOnEarlierCredit(LinkedListNode<Trade> node, int[] spendable, bool shared)
        {
            Trade trade = node.Value;
            for (int c = 0; c < trade.Delta.Length; c++)
            {
                if (trade.Delta[c] >= 0) continue;
                long funds = trade.Shared == shared && spendable != null && c < spendable.Length ? spendable[c] : 0;
                bool earlierCredit = false;
                for (var prior = node.Previous; prior != null; prior = prior.Previous)
                {
                    var p = prior.Value;
                    if (p.CargoDenied || p.Shared != trade.Shared || c >= p.Delta.Length) continue;
                    if (p.Delta[c] < 0) funds += p.Delta[c];
                    if (p.Delta[c] > 0) earlierCredit = true;
                }
                if (earlierCredit && funds + trade.Delta[c] < 0) return true;
            }
            return false;
        }

        internal bool WaitsForPurchaseFunds(Guid batch, int[] spendable, bool shared)
        {
            if (batch == Guid.Empty) return false;
            for (var n = _queue.First; n != null; n = n.Next)
                if (n.Value.CargoBatch == batch && !n.Value.Sale)
                    return DependsOnEarlierCredit(n, spendable, shared);
            return false;
        }

        // This purchase never left the client, so it can still be undone when the sale that pays
        // for it stays unconfirmed. The clock starts at the front of the outbox, not at the click.
        internal bool PurchaseFundsExpired(Guid batch, double now)
        {
            if (batch == Guid.Empty) return false;
            foreach (var t in _queue)
            {
                if (t.CargoBatch != batch || t.Sale) continue;
                if (t.UnsentGrantDeadline == 0) t.UnsentGrantDeadline = now + 30;
                return now >= t.UnsentGrantDeadline;
            }
            return false;
        }

        internal bool Take(double now, out Trade trade, out bool expired, int[] spendable = null, bool shared = false)
        {
            trade = null;
            expired = false;
            // A guest batch can be in review while another ordinary action has
            // already completed in this session. Keep its exact wallet delta
            // held, but let independent, ready payments reach the server.
            _waitingItems.Clear();
            _waitingIds.Clear();
            for (var n = _queue.First; n != null; n = n.Next)
            {
                var t = n.Value;
                bool waiting = t.CargoBatch != Guid.Empty;
                if (t.CargoDenied) expired = true;
                else if (!waiting && Array.IndexOf(t.Ids, 0u) >= 0)
                {
                    if (double.IsPositiveInfinity(t.Deadline)) waiting = true; // accepted; awaiting its author grant
                    else if (now < t.Deadline) return false; // unchanged ordinary trade ordering
                    else expired = true;
                }
                if (!expired && (waiting || SharesWaitingItem(t) || DependsOnEarlierCredit(n, spendable, shared)))
                {
                    if (n.Next == null) return false;
                    RememberWaitingItems(t);
                    continue;
                }
                trade = t;
                _queue.Remove(n);
                break;
            }
            if (trade == null) return false;
            // Repeated destruction callbacks can name the same item. Deduplicate after
            // binding so two unresolved references are never collapsed into one zero.
            if (!expired && trade.Ids.Length > 1)
            {
                var ids = new HashSet<uint>();
                int count = 0;
                foreach (uint id in trade.Ids)
                    if (ids.Add(id)) trade.Ids[count++] = id;
                if (count != trade.Ids.Length) Array.Resize(ref trade.Ids, count);
            }
            return true;
        }

        internal int[] WithoutPending(int[] wallet)
        {
            var seen = (int[])wallet.Clone();
            foreach (var t in _queue)
                for (int i = 0; i < t.Delta.Length && i < seen.Length; i++)
                    seen[i] -= t.Delta[i];
            return seen;
        }

        internal int[] WithoutPending(int[] wallet, bool shared)
        {
            var seen = (int[])wallet.Clone();
            foreach (var t in _queue)
                if (t.Shared == shared)
                    for (int i = 0; i < t.Delta.Length && i < seen.Length; i++)
                        seen[i] -= t.Delta[i];
            return seen;
        }

        internal void Clear()
        {
            _queue.Clear();
            _waitingItems.Clear();
            _waitingIds.Clear();
        }
    }
}
