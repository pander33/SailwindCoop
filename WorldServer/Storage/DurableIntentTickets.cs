using System;
using System.Collections.Generic;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Single-use reservations owned by the server, not client-created operation IDs.
    /// A missing reservation can be queried through a domain receipt, never executed.
    /// A restart deliberately discards outstanding reservations.
    /// </summary>
    internal sealed class DurableIntentTickets<T>
    {
        private sealed class Ticket
        {
            internal Guid Id;
            internal Guid Nonce;
            internal ulong Epoch;
            internal long ExpiresAtMs;
            internal T Terms;
            internal bool Used;
        }

        private readonly Dictionary<Guid, Ticket> _byActor = new Dictionary<Guid, Ticket>();
        private readonly int _capacity;
        private readonly long _ttlMs;

        internal DurableIntentTickets(int capacity, long ttlMs)
        {
            _capacity = Math.Max(1, capacity);
            _ttlMs = Math.Max(1, ttlMs);
        }

        internal bool TryIssue(Guid actor, ulong epoch, Guid nonce, T terms, long nowMs, out Guid id)
        {
            id = Guid.Empty;
            if (actor == Guid.Empty || epoch == 0 || nonce == Guid.Empty) return false;
            if (_byActor.TryGetValue(actor, out Ticket old) && old.Epoch == epoch && old.Nonce == nonce)
            {
                if (nowMs >= old.ExpiresAtMs || !EqualityComparer<T>.Default.Equals(old.Terms, terms)) return false;
                id = old.Id;
                return true;
            }
            if (_byActor.Count >= _capacity && !_byActor.ContainsKey(actor))
            {
                var expired = new List<Guid>();
                foreach (var pair in _byActor)
                    if (nowMs >= pair.Value.ExpiresAtMs) expired.Add(pair.Key);
                foreach (Guid owner in expired) _byActor.Remove(owner);
                if (_byActor.Count >= _capacity) return false;
            }

            id = Guid.NewGuid();
            _byActor[actor] = new Ticket { Id = id, Nonce = nonce, Epoch = epoch,
                ExpiresAtMs = checked(nowMs + _ttlMs), Terms = terms };
            return true;
        }

        internal bool TryConsume(Guid actor, ulong epoch, Guid id, long nowMs, out T terms)
        {
            terms = default;
            if (id == Guid.Empty || !_byActor.TryGetValue(actor, out Ticket ticket) ||
                ticket.Id != id || ticket.Epoch != epoch || ticket.Used || nowMs >= ticket.ExpiresAtMs) return false;
            ticket.Used = true;
            terms = ticket.Terms;
            return true;
        }
    }
}
