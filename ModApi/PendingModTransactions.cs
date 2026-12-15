using System;
using System.Collections.Generic;

namespace SailwindCoop.ModApi
{
    // Called with the ModApi runtime lock held. The receipt and deadline paths consume
    // the same entry, and never invoke callbacks while holding that lock.
    internal sealed class PendingModTransactions<T>
    {
        private struct Entry
        {
            public float Deadline;
            public T Value;
        }

        private readonly Dictionary<Guid, Entry> _entries = new Dictionary<Guid, Entry>();

        public void Register(Guid requestId, T value, float deadline)
        {
            _entries.Add(requestId, new Entry { Value = value, Deadline = deadline });
        }

        public bool TryTake(Guid requestId, out T value)
        {
            if (_entries.TryGetValue(requestId, out Entry found))
            {
                _entries.Remove(requestId);
                value = found.Value;
                return true;
            }
            value = default(T);
            return false;
        }

        public KeyValuePair<Guid, T>[] TakeDue(float now, bool drain = false)
        {
            List<KeyValuePair<Guid, T>> due = null;
            foreach (var entry in _entries)
            {
                if (!drain && now < entry.Value.Deadline) continue;
                if (due == null) due = new List<KeyValuePair<Guid, T>>();
                due.Add(new KeyValuePair<Guid, T>(entry.Key, entry.Value.Value));
            }

            if (due == null) return Array.Empty<KeyValuePair<Guid, T>>();
            foreach (var entry in due) _entries.Remove(entry.Key);
            return due.ToArray();
        }
    }
}
