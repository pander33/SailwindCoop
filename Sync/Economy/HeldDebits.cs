using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Money the game has already taken for goods the server does not have yet. It is not reported as
    /// spent until the item is confirmed, so a server crash in between cannot keep the payment alone.
    /// </summary>
    internal sealed class HeldDebits
    {
        private struct Hold
        {
            internal int Currency, Amount;
            internal double Deadline;
            internal Func<bool> Waiting;
        }

        private readonly List<Hold> _holds = new List<Hold>();

        internal void Add(int currency, int amount, double deadline, Func<bool> waiting)
        {
            if (currency >= 0 && currency < 4 && amount > 0)
                _holds.Add(new Hold { Currency = currency, Amount = amount, Deadline = deadline, Waiting = waiting });
        }

        /// <summary>The wallet as the server should see it now: with the payments still held added back.</summary>
        internal int[] Including(int[] wallet, double now)
        {
            var seen = (int[])wallet.Clone();
            _holds.RemoveAll(h => now >= h.Deadline || !h.Waiting());
            foreach (Hold h in _holds)
                if (h.Currency < seen.Length) seen[h.Currency] += h.Amount;
            return seen;
        }

        internal void Clear() => _holds.Clear();
    }
}
