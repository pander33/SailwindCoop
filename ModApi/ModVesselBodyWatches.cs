using System;
using System.Collections.Generic;

namespace SailwindCoop.ModApi
{
    // Main-thread only. The session owns the bodies, each subscriber owns its own attachment set.
    internal sealed class ModVesselBodyWatches<T> where T : class
    {
        internal readonly struct Body
        {
            internal readonly Guid Vessel;
            internal readonly int Prefab;
            internal readonly bool Clone;
            internal readonly T Root;

            internal Body(Guid vessel, int prefab, bool clone, T root)
            {
                Vessel = vessel;
                Prefab = prefab;
                Clone = clone;
                Root = root;
            }

            internal bool Same(Body other) => Vessel == other.Vessel && Prefab == other.Prefab &&
                Clone == other.Clone && ReferenceEquals(Root, other.Root);
        }

        private sealed class Watch : IDisposable
        {
            internal ModVesselBodyWatches<T> Owner;
            internal int Prefab;
            internal ModFaultTracker Faults;
            internal Action<ushort, Guid, int, bool, T> Attach;
            internal Action<ushort, Guid> Detach;
            internal readonly Dictionary<ushort, Body> Active = new Dictionary<ushort, Body>();

            public void Dispose()
            {
                var owner = Owner;
                if (owner == null) return;
                Owner = null;
                owner._watches.Remove(this);
                owner._snapshot = null;
                ReleaseAll();
            }

            internal void Release(ushort slot)
            {
                if (!Active.TryGetValue(slot, out var old)) return;
                Active.Remove(slot);
                if (Detach != null)
                    Faults.ExecuteGuarded("VesselBodyDetached", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), () => Detach(slot, old.Vessel));
            }

            internal void ReleaseAll()
            {
                if (Active.Count == 0) return;
                foreach (ushort slot in new List<ushort>(Active.Keys)) Release(slot);
            }

            internal void Accept(ushort slot, Body body)
            {
                if (Owner == null || Faults.IsTripped || (Prefab != 0 && Prefab != body.Prefab) ||
                    Active.ContainsKey(slot)) return;
                Active.Add(slot, body); // A callback can dispose its own watch or close the world.
                NotifyAttached(slot, body);
            }

            // Keep the captured arguments off the unchanged-body path.
            private void NotifyAttached(ushort slot, Body body)
            {
                Faults.ExecuteGuarded("VesselBodyAttached", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    () => Attach(slot, body.Vessel, body.Prefab, body.Clone, body.Root));
            }
        }

        private readonly List<Watch> _watches = new List<Watch>();
        private Watch[] _snapshot;
        private Watch[] Snapshot => _snapshot ??= _watches.ToArray();
        private int _session;
        internal bool HasSubscribers => _watches.Count != 0;
        internal bool NeedsSnapshot { get; set; }

        internal IDisposable Subscribe(ModFaultTracker faults, Action<ushort, Guid, int, bool, T> attach,
            Action<ushort, Guid> detach, int prefab)
        {
            if (attach == null || prefab < 0) return null;
            var watch = new Watch { Owner = this, Faults = faults, Attach = attach, Detach = detach, Prefab = prefab };
            _watches.Add(watch);
            _snapshot = null;
            NeedsSnapshot = true;
            return watch;
        }

        internal void EndSession()
        {
            _session++;
            NeedsSnapshot = true;
            if (HasSubscribers)
                foreach (var watch in Snapshot) watch.ReleaseAll();
        }

        internal void Reconcile(Dictionary<ushort, Body> visible)
        {
            int session = _session;
            NeedsSnapshot = false;
            var watches = Snapshot;
            // Release every old association first, including both sides of a slot swap.
            foreach (var watch in watches)
            {
                List<ushort> removed = null;
                foreach (var pair in watch.Active)
                    if (!visible.TryGetValue(pair.Key, out var current) || !current.Same(pair.Value))
                        (removed ??= new List<ushort>()).Add(pair.Key);
                if (removed == null) continue;
                foreach (ushort slot in removed)
                {
                    watch.Release(slot);
                    if (_session != session) return;
                }
            }
            foreach (var pair in visible)
                foreach (var watch in watches)
                {
                    watch.Accept(pair.Key, pair.Value);
                    if (_session != session) return;
                }
        }
    }
}
