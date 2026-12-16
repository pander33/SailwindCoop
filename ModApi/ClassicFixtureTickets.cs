using System;
using System.Collections.Generic;

namespace SailwindCoop.ModApi
{
    // One short-lived, single-use read ticket per (registered mod, ready player).
    // Records bind to the exact live object, not just a reusable numeric item ID.
    internal sealed class ClassicFixtureTickets<T> where T : class
    {
        internal readonly struct Ticket
        {
            public readonly Guid Id;
            public readonly T Entity;
            public readonly uint ItemId, Revision, Layout;
            public readonly ushort Boat;
            public readonly float Deadline;

            internal Ticket(Guid id, T entity, uint itemId, uint revision, ushort boat, uint layout, float deadline)
            {
                Id = id;
                Entity = entity;
                ItemId = itemId;
                Revision = revision;
                Boat = boat;
                Layout = layout;
                Deadline = deadline;
            }

            internal bool Matches(T target, uint revision, ushort boat, uint layout) =>
                ReferenceEquals(target, Entity) && revision == Revision && boat == Boat && layout == Layout;
        }

        private readonly Dictionary<ulong, Ticket> _tickets = new Dictionary<ulong, Ticket>();
        private static ulong Key(uint mod, uint sender) => ((ulong)sender << 32) | mod;

        internal bool TryIssue(uint mod, uint sender, T entity, uint itemId, uint revision, ushort boat,
            uint layout, float now, out Guid id)
        {
            id = Guid.Empty;
            if (mod == 0 || sender == 0 || entity == null || itemId == 0 || revision == 0 ||
                boat == 0 || boat == ushort.MaxValue || layout == 0) return false;
            ulong key = Key(mod, sender);
            if (_tickets.Count >= 256 && !_tickets.ContainsKey(key))
            {
                RemoveExpired(now);
                if (_tickets.Count >= 256) return false;
            }
            id = Guid.NewGuid();
            _tickets[key] = new Ticket(id, entity, itemId, revision, boat, layout, now + 10f);
            return true;
        }

        internal bool TryTake(uint mod, uint sender, Guid id, float now, out Ticket ticket)
        {
            ulong key = Key(mod, sender);
            if (id == Guid.Empty || !_tickets.TryGetValue(key, out ticket) || ticket.Id != id)
            {
                ticket = default;
                return false;
            }
            _tickets.Remove(key);
            return now < ticket.Deadline;
        }

        internal void RemoveExpired(float now)
        {
            var remove = new List<ulong>();
            foreach (var pair in _tickets)
                if (now >= pair.Value.Deadline) remove.Add(pair.Key);
            foreach (ulong key in remove) _tickets.Remove(key);
        }

        internal void ForgetActor(uint sender)
        {
            var remove = new List<ulong>();
            foreach (ulong key in _tickets.Keys)
                if ((uint)(key >> 32) == sender) remove.Add(key);
            foreach (ulong key in remove) _tickets.Remove(key);
        }

        internal void Reset() => _tickets.Clear();
    }
}
