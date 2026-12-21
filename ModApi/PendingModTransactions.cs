using System;
using System.Collections.Generic;

namespace SailwindCoop.ModApi
{
    // Called with the ModApi runtime lock held. The receipt and deadline paths consume
    // the same entry, and never invoke callbacks while holding that lock.
    internal sealed class PendingModTransactions<T>
    {
        private struct PendingTxKey : IEquatable<PendingTxKey>
        {
            public readonly uint ModId;
            public readonly Guid RequestId;

            public PendingTxKey(uint modId, Guid requestId)
            {
                ModId = modId;
                RequestId = requestId;
            }

            public bool Equals(PendingTxKey other) => ModId == other.ModId && RequestId == other.RequestId;
            public override bool Equals(object obj) => obj is PendingTxKey other && Equals(other);
            public override int GetHashCode()
            {
                unchecked { return ((int)ModId * 397) ^ RequestId.GetHashCode(); }
            }
        }

        private struct Entry
        {
            public float Deadline;
            public ulong Sequence;
            public T Value;
        }

        private readonly Dictionary<PendingTxKey, Entry> _entries = new Dictionary<PendingTxKey, Entry>();
        private ulong _nextSeq;

        public bool Contains(Guid requestId) => Contains(0u, requestId);

        public bool Contains(uint modId, Guid requestId) => _entries.ContainsKey(new PendingTxKey(modId, requestId));

        public void Register(Guid requestId, T value, float deadline) => Register(0u, requestId, value, deadline);

        public void Register(uint modId, Guid requestId, T value, float deadline)
        {
            _entries.Add(new PendingTxKey(modId, requestId), new Entry
            {
                Value = value,
                Deadline = deadline,
                Sequence = ++_nextSeq,
            });
        }

        public bool TryTake(Guid requestId, out T value) => TryTake(0u, requestId, out value);

        public bool TryTake(uint modId, Guid requestId, out T value)
        {
            var key = new PendingTxKey(modId, requestId);
            if (_entries.TryGetValue(key, out Entry found))
            {
                _entries.Remove(key);
                value = found.Value;
                return true;
            }
            value = default(T);
            return false;
        }

        public bool TryTakeByGuid(Guid requestId, out T value)
        {
            PendingTxKey bestKey = default(PendingTxKey);
            Entry bestEntry = default(Entry);
            bool found = false;
            foreach (var pair in _entries)
            {
                if (pair.Key.RequestId != requestId) continue;
                if (!found || pair.Value.Sequence < bestEntry.Sequence)
                {
                    bestKey = pair.Key;
                    bestEntry = pair.Value;
                    found = true;
                }
            }
            if (found)
            {
                _entries.Remove(bestKey);
                value = bestEntry.Value;
                return true;
            }
            value = default(T);
            return false;
        }

        public KeyValuePair<Guid, T>[] TakeDue(float now, bool drain = false)
        {
            List<PendingTxKey> keys = null;
            List<KeyValuePair<Guid, T>> due = null;
            foreach (var entry in _entries)
            {
                if (!drain && now < entry.Value.Deadline) continue;
                if (keys == null)
                {
                    keys = new List<PendingTxKey>();
                    due = new List<KeyValuePair<Guid, T>>();
                }
                keys.Add(entry.Key);
                due.Add(new KeyValuePair<Guid, T>(entry.Key.RequestId, entry.Value.Value));
            }

            if (due == null) return Array.Empty<KeyValuePair<Guid, T>>();
            for (int i = 0; i < keys.Count; i++) _entries.Remove(keys[i]);
            return due.ToArray();
        }
    }
}
