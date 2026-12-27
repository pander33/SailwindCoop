using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Each owned hull retains its own buffers and original physics, even off deck.</summary>
    internal sealed class BoatContexts<T> where T : class
    {
        private sealed class Entry { public Transform Boat; public long Stamp; public T Context; public float CreatedAt; public float NextStampAt; }
        private const float WarmupDurationSec = 8f;
        private const float WarmupStampIntervalSec = 2f;
        private const float SteadyStampIntervalSec = 15f;
        private static int _nextInstanceOrder;
        private readonly int _instanceOrder = System.Threading.Interlocked.Increment(ref _nextInstanceOrder);
        private static readonly List<T> Empty = new List<T>(0);
        private readonly Dictionary<ushort, Entry> _entries = new Dictionary<ushort, Entry>();
        private readonly HashSet<ushort> _alive = new HashSet<ushort>();
        private readonly List<ushort> _gone = new List<ushort>();
        private readonly Func<Transform, ushort, T> _create;
        private readonly Action<T> _clear;
        private readonly Func<Transform, long> _stamp;
        private List<T> _values = Empty;
        private List<T> _existing = Empty;
        private bool _hadSuspended;
        private float _nextScan;
        private int _lastSetEpoch = -1;

        private float StaggerOffset(ushort id)
            => ((_instanceOrder % 5) * 0.37f) + ((id % 3) * 0.23f);

        public BoatContexts(Func<Transform, ushort, T> create, Action<T> clear, Func<Transform, long> stamp)
        { _create = create; _clear = clear; _stamp = stamp; }

        /// <summary>Shared cache — do not modify.</summary>
        public List<T> Values
        {
            get
            {
                if (!GameState.playing || GameState.currentlyLoading) return Empty;
                Refresh();
                bool anySuspended = ShipyardSync.AnySuspended();
                if (anySuspended || _hadSuspended) RebuildValues(anySuspended);
                return _values;
            }
        }

        /// <summary>Shared cache — do not modify.</summary>
        public List<T> Existing => _existing;

        public string Describe(Func<T, string> describe)
        {
            var text = new StringBuilder();
            foreach (var context in Values)
            {
                if (text.Length > 0) text.Append(" | ");
                text.Append(describe(context));
            }
            return text.Length > 0 ? text.ToString() : "no boats";
        }
        private int _missingWarnings;
        public T Get(ushort id)
        {
            if (ShipyardSync.Suspended(id)) return null;
            Refresh();
            if (_entries.TryGetValue(id, out var e)) return e.Context;
            if (Plugin.Logger != null && Plugin.Logger.ShouldReport(ref _missingWarnings))
                Plugin.Logger.LogWarning("[" + typeof(T).Name + "] Rejected unknown owned boat=" + id);
            return null;
        }

        public void Refresh(bool force = false)
        {
            if (!GameState.playing || GameState.currentlyLoading) return;
            float now = Time.unscaledTime;
            if (!force && now < _nextScan && BoatLocator.SetEpoch == _lastSetEpoch) return;
            _nextScan = now + BoatLocator.CacheSeconds;
            _alive.Clear();
            _gone.Clear();
            bool changed = false;
            try
            {
                var boats = BoatLocator.FindBoats();
                int epoch = BoatLocator.SetEpoch;
                bool epochChanged = epoch != _lastSetEpoch;
                _lastSetEpoch = epoch;
                foreach (Transform boat in boats)
                {
                    ushort id = BoatLocator.IndexOf(boat);
                    if (boat == null || id == BoatLocator.NoBoat) continue;
                    _alive.Add(id);
                    if (ShipyardSync.Suspended(id))
                    {
                        if (_entries.TryGetValue(id, out var suspended))
                            suspended.NextStampAt = 0f;
                        continue;
                    }
                    if (_entries.TryGetValue(id, out var old))
                    {
                        if (old.Boat == boat && !epochChanged && now < old.NextStampAt) continue;
                        long existingStamp = _stamp(boat);
                        if (old.Boat == boat && old.Stamp == existingStamp)
                        {
                            float interval = (now - old.CreatedAt < WarmupDurationSec)
                                ? WarmupStampIntervalSec
                                : SteadyStampIntervalSec;
                            old.NextStampAt = now + interval + StaggerOffset(id);
                            continue;
                        }
                        _entries.Remove(id);
                        changed = true;
                        _clear(old.Context);
                    }
                    long stamp = _stamp(boat);
                    _entries.Add(id, new Entry
                    {
                        Boat = boat,
                        Stamp = stamp,
                        Context = _create(boat, id),
                        CreatedAt = now,
                        NextStampAt = now + WarmupStampIntervalSec + StaggerOffset(id),
                    });
                    changed = true;
                }
                foreach (var kv in _entries)
                    if (!_alive.Contains(kv.Key)) { _clear(kv.Value.Context); _gone.Add(kv.Key); }
                if (_gone.Count > 0)
                {
                    for (int i = 0; i < _gone.Count; i++) _entries.Remove(_gone[i]);
                    changed = true;
                }
            }
            finally
            {
                _alive.Clear();
                _gone.Clear();
                if (changed) RebuildCache();
            }
        }

        private void RebuildCache()
        {
            if (_entries.Count == 0)
            {
                _existing = Empty;
                _values = Empty;
                _hadSuspended = false;
                return;
            }
            var existing = new List<T>(_entries.Count);
            foreach (var e in _entries.Values) existing.Add(e.Context);
            _existing = existing;
            RebuildValues(ShipyardSync.AnySuspended());
        }

        private void RebuildValues(bool anySuspended)
        {
            if (!anySuspended)
            {
                _hadSuspended = false;
                _values = _existing;
                return;
            }
            int activeCount = 0;
            bool same = true;
            foreach (var pair in _entries)
            {
                if (ShipyardSync.Suspended(pair.Key)) continue;
                if (activeCount >= _values.Count || !ReferenceEquals(_values[activeCount], pair.Value.Context))
                    same = false;
                activeCount++;
            }
            if (same && activeCount == _values.Count)
            {
                _hadSuspended = activeCount != _existing.Count;
                return;
            }
            if (activeCount == 0)
            {
                _values = Empty;
                _hadSuspended = _existing.Count != 0;
                return;
            }
            var next = new List<T>(activeCount);
            foreach (var pair in _entries)
                if (!ShipyardSync.Suspended(pair.Key)) next.Add(pair.Value.Context);
            _values = next;
            _hadSuspended = activeCount != _existing.Count;
        }

        public void Clear()
        {
            foreach (var e in _entries.Values) _clear(e.Context);
            _entries.Clear();
            _alive.Clear();
            _gone.Clear();
            _existing = Empty;
            _values = Empty;
            _hadSuspended = false;
            _nextScan = 0f;
            _lastSetEpoch = -1;
        }

        public void Invalidate(ushort id)
        {
            if (_entries.TryGetValue(id, out var entry))
            {
                _clear(entry.Context);
                _entries.Remove(id);
                RebuildCache();
            }
            _nextScan = 0f;
        }
    }

    internal static class BoatLayout
    {
        private static int _mismatchWarnings;
        public static bool Matches(ushort boat, uint remote, uint local, string domain)
        {
            if (remote == local) return true;
            if (Plugin.Logger != null && Plugin.Logger.ShouldReport(ref _mismatchWarnings))
                Plugin.Logger.LogWarning("[" + domain + "] Layout differs; using existing boat/object indices boat=" + boat +
                    " remote=" + remote + " local=" + local);
            // Runtime hierarchy names differ between independently loaded copies of the same save.
            // This fingerprint is diagnostic; handlers still check boat, object index and payload.
            return true;
        }
        public static uint Hash(Transform boat, params Component[][] groups)
        {
            uint hash = 2166136261;
            // A part beside the hull is identified from the body down. Above it are scene objects,
            // whose names and order differ between machines.
            Transform body = boat != null ? BoatSync.ResolveSaveableBody(boat) : null;
            foreach (var group in groups)
            {
                Add(ref hash, "|");
                foreach (var node in group)
                {
                    if (node == null) { Add(ref hash, "null;"); continue; }
                    string path = "";
                    for (Transform t = node.transform; t != null && t != boat; t = t.parent)
                    {
                        if (t == body) { path = "^/" + path; break; }
                        // Dynamic cargo/player siblings do not change a static control's identity.
                        int ordinal = 0;
                        if (t.parent != null) for (int i = 0; i < t.GetSiblingIndex(); i++)
                            if (t.parent.GetChild(i).name == t.name) ordinal++;
                        path = t.name + ":" + ordinal + "/" + path;
                    }
                    Add(ref hash, node.GetType().FullName + ":" + path + ";");
                }
            }
            return hash;
        }

        private static class StampBuffer<T> where T : Component
        {
            internal static readonly List<T> Items = new List<T>(32);
        }

        internal static long BeginStamp() => 17L;

        internal static void AddStamp(ref long stamp, Component node)
        {
            unchecked { stamp = stamp * 31 + (node != null ? node.GetInstanceID() : 0); }
        }

        internal static void AddGroup<T>(ref long stamp, Transform boat) where T : Component
        {
            var list = StampBuffer<T>.Items;
            list.Clear();
            boat.GetComponentsInChildren(true, list);
            unchecked
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var node = list[i];
                    stamp = stamp * 31 + (node != null ? node.GetInstanceID() : 0);
                }
            }
            list.Clear();
        }

        // Detect replacement objects as well as topology changes locally (not a wire identity).
        public static long Stamp(Component[] group)
        {
            long result = 17;
            if (group != null)
            {
                unchecked
                {
                    for (int i = 0; i < group.Length; i++)
                    {
                        var node = group[i];
                        result = result * 31 + (node != null ? node.GetInstanceID() : 0);
                    }
                }
            }
            return result;
        }

        // Detect replacement objects as well as topology changes locally (not a wire identity).
        public static long Stamp(params Component[][] groups)
        {
            long result = 17;
            unchecked { foreach (var group in groups) foreach (var node in group)
                result = result * 31 + (node != null ? node.GetInstanceID() : 0); }
            return result;
        }

        // Mooring ropes reparent to docks; their stable identity is their serialized array slot.
        public static uint MooringHash(PickupableBoatMooringRope[] ropes)
        {
            uint hash = 2166136261;
            if (ropes != null) foreach (var rope in ropes)
                Add(ref hash, rope != null ? rope.GetType().FullName + ":" + rope.name + ";" : "null;");
            return hash;
        }

        private static void Add(ref uint hash, string text)
        { unchecked { foreach (char c in text) { hash ^= c; hash *= 16777619; } } }
    }
}
