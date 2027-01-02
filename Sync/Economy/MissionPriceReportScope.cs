using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal static class MissionPriceNumbers
    {
        // Same raw native report arithmetic. Do not temporarily change a source market's stock.
        internal static bool TryBuild(float[] stock, Func<int, float, bool> available,
            Func<int, float, int> raw, Func<float, float> spread, Func<float, int> round,
            out int[] buy, out int[] sell)
        {
            buy = sell = null;
            if (stock == null) return false;
            foreach (float supply in stock)
                if (float.IsNaN(supply) || float.IsInfinity(supply)) return false;
            var purchases = new int[stock.Length];
            var sales = new int[stock.Length];
            for (int i = 0; i < stock.Length; i++)
            {
                float supply = stock[i];
                if (available(i, supply))
                {
                    float price = raw(i, supply);
                    purchases[i] = round(price * (1f + spread(price)));
                }
                float sellPrice = raw(i, supply + 1f);
                sales[i] = round(sellPrice * (1f - spread(sellPrice)));
            }
            buy = purchases;
            sell = sales;
            return true;
        }
    }

    // Commit readiness only after the actual board redraw succeeded. World/port/object
    // replacements are identity changes even when all destination indexes stay the same.
    internal sealed class MissionPriceReadiness<T> where T : IEquatable<T>
    {
        private readonly Dictionary<int, T> _ready = new Dictionary<int, T>();
        private int _origin = -1, _generation;
        private object _world;

        internal bool TryRefresh(int origin, object world, Dictionary<int, T> next, Func<bool> redraw)
        {
            bool changed = _origin != origin || !ReferenceEquals(_world, world) || _ready.Count != next.Count;
            if (!changed)
                foreach (var pair in next)
                    if (!_ready.TryGetValue(pair.Key, out var prior) || !prior.Equals(pair.Value)) { changed = true; break; }
            if (!changed) return false;
            int generation = _generation;
            if (!redraw() || generation != _generation) return false;
            _origin = origin;
            _world = world;
            _ready.Clear();
            foreach (var pair in next) _ready.Add(pair.Key, pair.Value);
            return true;
        }

        internal void Reset()
        {
            _generation++;
            _origin = -1;
            _world = null;
            _ready.Clear();
        }
    }

    // FIFO preserves the server's one-response-per-request routing even when two
    // guests happen to have the same local request number. This is transient only.
    internal sealed class DeferredMissionBoards<T>
    {
        private const int Limit = 32;
        private const float Timeout = 8f;
        private struct Entry { internal T Request; internal float Deadline; }
        private readonly Queue<Entry> _queue = new Queue<Entry>();
        internal bool IsEmpty => _queue.Count == 0;
        internal bool TryEnqueue(T request, float now)
        {
            if (_queue.Count >= Limit) return false;
            _queue.Enqueue(new Entry { Request = request, Deadline = now + Timeout });
            return true;
        }
        internal void Pump(float now, bool force, Func<T, bool> ready, Action<T, bool> send)
        {
            while (_queue.Count != 0)
            {
                var entry = _queue.Peek();
                bool complete = ready(entry.Request);
                if (!force && now < entry.Deadline && !complete) return;
                _queue.Dequeue();
                send(entry.Request, complete);
            }
        }
        internal void Clear() => _queue.Clear();
    }

    // Native price books may alias the entire market array. Replace, never edit it.
    // The generator and Postal outer method are synchronous on Unity's main thread.
    internal static class MissionPriceReportScope<T> where T : class
    {
        [ThreadStatic] private static Dictionary<T[], float[]> _active;

        internal static IDisposable Enter(Func<T[]> get, Action<T[]> set, int origin, Func<int, T> qualified, bool enabled, float[] originStock)
        {
            if (!enabled) return null;
            var previous = get();
            if (previous == null || origin < 0 || origin >= previous.Length) return null;
            var active = _active ?? (_active = new Dictionary<T[], float[]>());
            if (active.ContainsKey(previous)) return null; // Postal's inner native generator uses the same scope.
            var projected = new T[previous.Length];
            for (int i = 0; i < projected.Length; i++)
                projected[i] = qualified(i);
            var lease = new Lease(set, previous, projected, active);
            active.Add(projected, originStock);
            try { set(projected); }
            catch { active.Remove(projected); throw; }
            return lease;
        }

        internal static bool TryOriginSupply(T[] rows, int good, out float supply)
        {
            supply = 0f;
            if (rows == null || _active == null || !_active.TryGetValue(rows, out var stock) ||
                stock == null || good < 0 || good >= stock.Length) return false;
            supply = stock[good];
            return !float.IsNaN(supply) && !float.IsInfinity(supply);
        }

        private sealed class Lease : IDisposable
        {
            private Action<T[]> _set;
            private readonly T[] _previous, _projected;
            private readonly Dictionary<T[], float[]> _active;
            internal Lease(Action<T[]> set, T[] previous, T[] projected, Dictionary<T[], float[]> active)
            { _set = set; _previous = previous; _projected = projected; _active = active; }
            public void Dispose()
            {
                var set = _set;
                if (set == null) return;
                _set = null;
                try { set(_previous); }
                finally { _active.Remove(_projected); }
            }
        }
    }
}
