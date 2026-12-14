using System;
using System.Collections.Generic;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Thread-safe registry of plugin market price modifiers with fault isolation and owner teardown.
    /// </summary>
    public sealed class MarketPriceModifierRegistry
    {
        private sealed class Entry
        {
            public string Id = "";
            public string OwnerKey = "";
            public Func<int, int, float, float> Fn;
            public Action<Exception> FaultHandler;
        }

        private readonly object _lock = new object();
        private readonly List<Entry> _entries = new List<Entry>();

        public int Count
        {
            get { lock (_lock) return _entries.Count; }
        }

        public IDisposable Register(string modifierId, Func<int, int, float, float> modifier, string ownerKey = "", Action<Exception> faultHandler = null)
        {
            if (string.IsNullOrWhiteSpace(modifierId)) throw new ArgumentException("Modifier id required.", nameof(modifierId));
            if (modifier == null) throw new ArgumentNullException(nameof(modifier));
            string cleanId = modifierId.Trim();
            lock (_lock)
            {
                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_entries[i].Id, cleanId, StringComparison.OrdinalIgnoreCase))
                        _entries.RemoveAt(i);
                }
                _entries.Add(new Entry
                {
                    Id = cleanId,
                    OwnerKey = ownerKey ?? "",
                    Fn = modifier,
                    FaultHandler = faultHandler,
                });
            }
            return new ModifierDisposer(this, cleanId);
        }

        public void Unregister(string modifierId)
        {
            if (string.IsNullOrWhiteSpace(modifierId)) return;
            string cleanId = modifierId.Trim();
            lock (_lock)
            {
                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_entries[i].Id, cleanId, StringComparison.OrdinalIgnoreCase))
                        _entries.RemoveAt(i);
                }
            }
        }

        public void UnregisterByOwner(string ownerKey)
        {
            if (string.IsNullOrWhiteSpace(ownerKey)) return;
            lock (_lock)
            {
                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_entries[i].OwnerKey, ownerKey, StringComparison.OrdinalIgnoreCase))
                        _entries.RemoveAt(i);
                }
            }
        }

        public float Apply(int portId, int goodIndex, float basePrice)
        {
            float price = basePrice;
            Entry[] snapshot;
            lock (_lock)
            {
                if (_entries.Count == 0) return price;
                snapshot = _entries.ToArray();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    float next = snapshot[i].Fn(portId, goodIndex, price);
                    if (!float.IsNaN(next) && !float.IsInfinity(next) && next >= 0f)
                        price = next;
                }
                catch (Exception ex)
                {
                    try { snapshot[i].FaultHandler?.Invoke(ex); } catch { }
                }
            }
            return price;
        }

        private sealed class ModifierDisposer : IDisposable
        {
            private readonly MarketPriceModifierRegistry _registry;
            private readonly string _id;
            private bool _disposed;

            public ModifierDisposer(MarketPriceModifierRegistry registry, string id)
            {
                _registry = registry;
                _id = id;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _registry.Unregister(_id);
            }
        }
    }
}
