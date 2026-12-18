using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SailwindCoop.Sync
{
    internal readonly struct LegacyCargoScope
    {
        private readonly ulong _session, _worldEpoch;
        private readonly uint _bubble, _bubbleEpoch;
        private readonly Guid _crew;
        internal LegacyCargoScope(ulong session, ulong worldEpoch, Guid crew, uint bubble, uint bubbleEpoch)
        { _session = session; _worldEpoch = worldEpoch; _crew = crew; _bubble = bubble; _bubbleEpoch = bubbleEpoch; }
        internal bool Valid => _session != 0 && _crew != Guid.Empty;
        internal bool Matches(LegacyCargoScope other) => Valid && _session == other._session && _worldEpoch == other._worldEpoch &&
            _crew == other._crew && _bubble == other._bubble && _bubbleEpoch == other._bubbleEpoch;
    }

    // Only the very same native cache row can transfer a verified hint to the new physical replica.
    // The weak marker outlives cancellation: vanilla must not use a cancelled row's serialized slot.
    internal sealed class LegacyBoatCargoCache<T> where T : class
    {
        private sealed class Ticket
        {
            internal int Id, Prefab;
            internal LegacyCargoScope Scope;
            internal T Proof;
            internal bool Loaded;
        }
        private const int Capacity = 4096;
        private readonly Dictionary<int, Ticket> _active = new Dictionary<int, Ticket>();
        private readonly ConditionalWeakTable<object, Ticket> _rows = new ConditionalWeakTable<object, Ticket>();
        private readonly ConditionalWeakTable<object, Ticket> _items = new ConditionalWeakTable<object, Ticket>();
        private readonly List<int> _expired = new List<int>();
        internal int Count => _active.Count;
        internal bool IsMarked(object row) => row != null && _rows.TryGetValue(row, out _);

        internal void Pack(object row, int id, int prefab, LegacyCargoScope scope, T proof)
        {
            if (row == null || id <= 0 || !scope.Valid || proof == null) return;
            Forget(id);
            var t = new Ticket { Id = id, Prefab = prefab, Scope = scope, Proof = proof };
            if (_rows.TryGetValue(row, out var previous))
            {
                if (_active.TryGetValue(previous.Id, out var live) && ReferenceEquals(previous, live)) Forget(previous.Id);
                _rows.Remove(row);
            }
            _rows.Add(row, t);
            if (_active.Count < Capacity) _active[id] = t;
        }

        // true includes expired rows: their safe native mission slot is -1.
        internal bool Unpack(object row, int id, int prefab, LegacyCargoScope scope,
            object item, Func<int, int, T, bool> current, out T proof)
        {
            proof = null;
            if (row == null || !_rows.TryGetValue(row, out var t)) return false;
            if (!_active.TryGetValue(t.Id, out var active) || !ReferenceEquals(active, t) || t.Loaded) return true;
            if (t.Id != id || t.Prefab != prefab || !scope.Matches(t.Scope) || item == null || !current(id, prefab, t.Proof))
            { Forget(t.Id); return true; }
            t.Loaded = true;
            _items.Remove(item);
            _items.Add(item, t);
            proof = t.Proof;
            return true;
        }

        internal T Materialize(object item, int id, int prefab, LegacyCargoScope scope,
            Func<int, int, T, bool> current, out bool restored)
        {
            Ticket t = null;
            restored = item != null && _items.TryGetValue(item, out t);
            if (restored) _items.Remove(item);
            if (!_active.TryGetValue(id, out var active)) return null;
            Forget(id); // a new replica with coincident ids is not a cache restore
            return restored && ReferenceEquals(active, t) && t.Loaded && t.Prefab == prefab &&
                scope.Matches(t.Scope) && current(id, prefab, t.Proof) ? t.Proof : null;
        }

        internal void Refresh(LegacyCargoScope scope, Func<int, int, T, bool> current)
        {
            _expired.Clear();
            foreach (var t in _active.Values)
                if (!scope.Matches(t.Scope) || !current(t.Id, t.Prefab, t.Proof)) _expired.Add(t.Id);
            foreach (int id in _expired) Forget(id);
            _expired.Clear();
        }
        internal void Forget(int id) => _active.Remove(id);
        internal void Clear() => _active.Clear();
    }
}
