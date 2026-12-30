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
            internal readonly Guid Id = Guid.NewGuid();
            internal int[] Delta;
            internal bool Sale, Shared;
            internal double Deadline;
            internal T[] Items;
            internal uint[] Ids;
            internal Guid CargoBatch;
            internal bool CargoDenied;
            internal ITradeBookCut<T> Book;
        }

        private readonly Queue<Trade> _queue = new Queue<Trade>();

        internal void Add(int[] delta, bool sale, bool shared, double deadline, T[] items, uint[] ids, Guid cargoBatch=default, ITradeBookCut<T> book=null)
        {
            _queue.Enqueue(new Trade
            {
                Delta = delta, Sale = sale, Shared = shared, Deadline = deadline, Items = items, Ids = ids, CargoBatch = cargoBatch, Book = book
            });
        }

        // A guest's native cargo batch has its own elected leader. This receipt only
        // releases the item-backed wallet request; it never pays the crew.
        internal void ResolveBatch(Guid batch,bool accepted)
        {
            if(batch==Guid.Empty)return;
            foreach(var t in _queue) if(t.CargoBatch==batch)
            {t.CargoBatch=Guid.Empty;t.CargoDenied=!accepted;return;}
        }

        internal void Bind(T item, int id)
        {
            if (ReferenceEquals(item, null) || id <= 0) return;
            foreach (var t in _queue)
                for (int i = 0; i < t.Items.Length; i++)
                    if (t.Ids[i] == 0 && ReferenceEquals(t.Items[i], item)) t.Ids[i] = (uint)id;
        }

        internal bool Take(double now, out Trade trade, out bool expired)
        {
            trade = null;
            expired = false;
            if (_queue.Count == 0) return false;
            var head = _queue.Peek();
            if (head.CargoDenied) expired = true;
            else if (head.CargoBatch != Guid.Empty || Array.IndexOf(head.Ids, 0u) >= 0)
            {
                if (now < head.Deadline) return false;
                expired = true;
            }
            trade = _queue.Dequeue();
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

        internal void Clear() => _queue.Clear();
    }
}
