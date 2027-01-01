using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Droppable, process-local cache. Neither a hit nor a retained byte buffer pins a file on disk.
    internal sealed class PaintingHotCache<T>
    {
        private readonly int _maxEntries;
        private readonly long _maxWeight;
        private long _weight;
        private readonly Dictionary<string, LinkedListNode<Entry>> _byKey =
            new Dictionary<string, LinkedListNode<Entry>>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<Entry> _order = new LinkedList<Entry>();

        private struct Entry { public string Key; public T Value; public int Weight; }

        internal PaintingHotCache(int maxEntries, long maxWeight)
        {
            _maxEntries = maxEntries;
            _maxWeight = maxWeight;
        }

        internal bool TryGetValue(string key, out T value)
        {
            if (!_byKey.TryGetValue(key, out var node)) { value = default; return false; }
            _order.Remove(node);
            _order.AddLast(node);
            value = node.Value.Value;
            return true;
        }

        internal void Put(string key, T value, int weight)
        {
            Remove(key);
            if (weight > _maxWeight) return;
            while (_byKey.Count >= _maxEntries || _weight + weight > _maxWeight)
                Remove(_order.First.Value.Key);
            _byKey.Add(key, _order.AddLast(new Entry { Key = key, Value = value, Weight = weight }));
            _weight += weight;
        }

        internal void Remove(string key)
        {
            if (!_byKey.TryGetValue(key, out var node)) return;
            _byKey.Remove(key);
            _order.Remove(node);
            _weight -= node.Value.Weight;
        }

        internal void Clear() { _byKey.Clear(); _order.Clear(); _weight = 0; }
    }
}
