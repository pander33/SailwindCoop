using System;
using System.Collections;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Tracks clone anchor offset aliases inserted into HooksHangMore.Offsets.AttachedItems
    /// so session teardown removes only entries still owned by this adapter in the same dictionary.
    /// </summary>
    internal sealed class CloneAnchorOffsetAliases
    {
        private readonly struct AddedAlias
        {
            internal readonly IDictionary Dictionary;
            internal readonly object Value;

            internal AddedAlias(IDictionary dictionary, object value)
            {
                Dictionary = dictionary;
                Value = value;
            }
        }

        private readonly Dictionary<string, AddedAlias> _added =
            new Dictionary<string, AddedAlias>(StringComparer.Ordinal);

        internal int Count => _added.Count;

        internal bool EnsureAlias(IDictionary dict, string name, string cloneSuffix)
        {
            if (dict == null || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(cloneSuffix))
                return false;
            int mark = name.IndexOf(cloneSuffix, StringComparison.Ordinal);
            if (mark <= 0 || dict.Contains(name))
                return false;

            string baseName = name.Substring(0, mark);
            if (!dict.Contains(baseName) && baseName.EndsWith("(Clone)", StringComparison.Ordinal))
                baseName = baseName.Substring(0, baseName.Length - "(Clone)".Length);
            if (!dict.Contains(baseName))
                return false;

            object value = dict[baseName];
            dict[name] = value;
            _added[name] = new AddedAlias(dict, value);
            return true;
        }

        internal void RemoveAll(Func<IDictionary> getCurrentDictionary, Action<Exception> report = null)
        {
            if (_added.Count == 0) return;
            try
            {
                var current = getCurrentDictionary != null ? getCurrentDictionary() : null;
                if (current == null) return;
                foreach (var kv in _added)
                {
                    if (!ReferenceEquals(current, kv.Value.Dictionary)) continue;
                    if (!current.Contains(kv.Key)) continue;
                    if (SameInsertedValue(current[kv.Key], kv.Value.Value))
                        current.Remove(kv.Key);
                }
            }
            catch (Exception error)
            {
                report?.Invoke(error);
            }
            finally
            {
                _added.Clear();
            }
        }

        private static bool SameInsertedValue(object existing, object inserted)
        {
            if (ReferenceEquals(existing, inserted)) return true;
            return inserted != null && inserted.GetType().IsValueType && Equals(existing, inserted);
        }
    }
}
