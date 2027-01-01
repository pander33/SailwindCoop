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
            public Func<bool> OwnerActive;
            public readonly object Registration = new object();
            // Snapshots may outlive registration changes during an earlier callback.
            public volatile bool Retired;
        }

        private readonly object _lock = new object();
        private readonly List<Entry> _entries = new List<Entry>();

        public int Count
        {
            get { lock (_lock) return _entries.Count; }
        }

        public IDisposable Register(string modifierId, Func<int, int, float, float> modifier, string ownerKey = "", Action<Exception> faultHandler = null)
            => RegisterOwned(modifierId, modifier, ownerKey, faultHandler, null);

        // Owned callbacks must use the exact registration lifetime, not just its reusable GUID.
        internal IDisposable RegisterOwned(string modifierId, Func<int, int, float, float> modifier, string ownerKey,
            Action<Exception> faultHandler, Func<bool> ownerActive)
        {
            if (string.IsNullOrWhiteSpace(modifierId)) throw new ArgumentException("Modifier id required.", nameof(modifierId));
            if (modifier == null) throw new ArgumentNullException(nameof(modifier));
            string cleanId = modifierId.Trim();
            var entry = new Entry
            {
                Id = cleanId,
                OwnerKey = ownerKey ?? "",
                Fn = modifier,
                FaultHandler = faultHandler,
                OwnerActive = ownerActive,
            };
            lock (_lock)
            {
                // Both registration and removal by owner share this lock. The predicate
                // only reads the owner's monotonic lifetime and never calls plugin code.
                if (ownerActive != null && !ownerActive()) throw new ObjectDisposedException(ownerKey);
                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_entries[i].Id, cleanId, StringComparison.OrdinalIgnoreCase))
                        RetireAtLocked(i);
                }
                _entries.Add(entry);
            }
            return new ModifierDisposer(this, entry.Registration);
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
                        RetireAtLocked(i);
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
                        RetireAtLocked(i);
                }
            }
        }

        private void RetireAtLocked(int index)
        {
            _entries[index].Retired = true;
            _entries.RemoveAt(index);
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
                    Entry entry = snapshot[i];
                    // Honor removal/replacement before a callback starts, without holding
                    // the registry lock through plugin code. A call already started may
                    // finish its return (including a one-shot modifier that retires itself).
                    if (entry.Retired || (entry.OwnerActive != null && !entry.OwnerActive())) continue;
                    float next = entry.Fn(portId, goodIndex, price);
                    if ((entry.OwnerActive == null || entry.OwnerActive()) &&
                        !float.IsNaN(next) && !float.IsInfinity(next) && next >= 0f)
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
            private readonly object _registration;

            public ModifierDisposer(MarketPriceModifierRegistry registry, object registration)
            {
                _registry = registry;
                _registration = registration;
            }

            public void Dispose()
            {
                // Remove only this instance. An older handle cannot remove another owner's
                // replacement, and repeated/concurrent Dispose is naturally a no-op.
                lock (_registry._lock)
                {
                    for (int i = _registry._entries.Count - 1; i >= 0; i--)
                        if (ReferenceEquals(_registry._entries[i].Registration, _registration))
                            _registry.RetireAtLocked(i);
                }
            }
        }
    }
}
