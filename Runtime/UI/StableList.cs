using System;
using System.Collections.Generic;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Keeps the rows of an open list where the player last saw them: a new row goes to the end, and
    /// one that is gone keeps its place in a changed form. The pointer never ends up over another row.
    /// </summary>
    internal sealed class StableList<T>
    {
        private readonly List<string> _keys = new List<string>();
        private readonly Dictionary<string, T> _last = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);

        internal void Clear()
        {
            _keys.Clear();
            _last.Clear();
        }

        internal List<T> Arrange(IList<string> keys, IList<T> rows, Func<T, T> gone)
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < keys.Count; i++)
            {
                if (!present.Add(keys[i])) continue;
                if (!_last.ContainsKey(keys[i])) _keys.Add(keys[i]);
                _last[keys[i]] = rows[i];
            }
            var shown = new List<T>(_keys.Count);
            foreach (string key in _keys) shown.Add(present.Contains(key) ? _last[key] : gone(_last[key]));
            return shown;
        }
    }
}
