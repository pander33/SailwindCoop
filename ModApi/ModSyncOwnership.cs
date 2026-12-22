using System;
using System.Collections.Generic;
using System.Threading;
using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    /// <summary>
    /// Decides who synchronizes a mod in this world: its built-in adapter or the mod itself.
    /// Adapters ask on every use because other mods register after Sailwind Co-op has started.
    /// </summary>
    internal static class ModSyncOwnership
    {
        private static readonly object Gate = new object();
        private static readonly HashSet<string> SelfSynced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, ModWorldStatus> _statuses = NewStatuses();
        private static HashSet<string> _blocked; // Replaced as a whole and null while empty: patches read it every frame.

        /// <summary>Replaces the statuses with the list the server sent for this world.</summary>
        internal static void SetStatuses(IReadOnlyList<KeyValuePair<string, ModWorldStatus>> rows)
        {
            var statuses = NewStatuses();
            if (rows != null)
                foreach (KeyValuePair<string, ModWorldStatus> row in rows)
                    if (!string.IsNullOrEmpty(row.Key)) statuses[row.Key] = row.Value;
            lock (Gate)
            {
                _statuses = statuses;
                Rebuild();
            }
        }

        internal static ModWorldStatus StatusOf(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return ModWorldStatus.Optional;
            lock (Gate) return _statuses.TryGetValue(guid, out ModWorldStatus status) ? status : ModWorldStatus.Optional;
        }

        /// <summary>False when the mod synchronizes itself or is inactive in this world.</summary>
        internal static bool AdapterMayRun(string guid)
        {
            HashSet<string> blocked = Volatile.Read(ref _blocked);
            return blocked == null || guid == null || !blocked.Contains(guid);
        }

        internal static bool SynchronizesItself(string guid)
        {
            lock (Gate) return guid != null && SelfSynced.Contains(guid);
        }

        /// <summary>Records what the mod declared. A session keeps the owner it was joined with.</summary>
        internal static void Declare(string guid, bool synchronizesItself)
        {
            lock (Gate)
            {
                if (synchronizesItself) SelfSynced.Add(guid); else SelfSynced.Remove(guid);
                Rebuild();
            }
        }

        /// <summary>Ends the session's statuses. The mods' own declarations stay.</summary>
        internal static void Reset() => SetStatuses(null);

        private static void Rebuild()
        {
            var blocked = new HashSet<string>(SelfSynced, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, ModWorldStatus> row in _statuses)
                if (row.Value == ModWorldStatus.Inactive) blocked.Add(row.Key);
            Volatile.Write(ref _blocked, blocked.Count == 0 ? null : blocked);
        }

        private static Dictionary<string, ModWorldStatus> NewStatuses() =>
            new Dictionary<string, ModWorldStatus>(StringComparer.OrdinalIgnoreCase);
    }
}
