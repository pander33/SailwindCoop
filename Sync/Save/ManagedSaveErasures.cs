using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // An absent key in GameState.modData is not proof of deletion: many unknown mod keys
    // are intentionally private in the import sidecar. Participating adapters record
    // only successful changes, using the native key for the specific item.
    internal sealed class ManagedSaveErasures
    {
        private readonly HashSet<string> _removed = new HashSet<string>(StringComparer.Ordinal);
        internal void Record(string key, bool present)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (present) _removed.Remove(key); else _removed.Add(key);
        }
        internal void Capture(LiveSceneExportOverlay overlay)
        {
            var copy = new string[_removed.Count];
            _removed.CopyTo(copy);
            overlay.RemovedManagedKeys = copy;
        }
        internal void Clear() => _removed.Clear();
    }
}
