using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Unity can recycle an instance ID while the previous managed wrapper still exists.
    internal sealed class WinchFallbackCycles<T> where T : class
    {
        private readonly Dictionary<int, T> _renderers = new Dictionary<int, T>();
        internal int Count => _renderers.Count;
        internal void BeginFallback(int id, T renderer) => _renderers[id] = renderer;

        internal bool ContinueFallback(int id, T renderer, bool active)
        {
            if (!_renderers.TryGetValue(id, out var previous)) return false;
            bool same = ReferenceEquals(previous, renderer);
            if (!same || !active) _renderers.Remove(id);
            // Vanilla also owns the first inactive frame, which restores defaultMaterial.
            return same;
        }

        internal bool Remove(int id, T renderer)
        {
            return _renderers.TryGetValue(id, out var previous) && ReferenceEquals(previous, renderer) &&
                _renderers.Remove(id);
        }

        internal static bool NeedsRestingRecovery(bool active, bool exactNativePull)
            => !active && exactNativePull;

        internal void Clear(Action<T> restore = null)
        {
            if (restore == null || _renderers.Count == 0) { _renderers.Clear(); return; }
            var renderers = new List<T>(_renderers.Values);
            _renderers.Clear();
            foreach (var renderer in renderers) restore(renderer);
        }
    }
}
