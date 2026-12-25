using System;
using System.Collections.Generic;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Pure C# persistence helpers for tracking which (worldId, playerId) characters have
    /// already opened the Co-op Guide scroll once. Testable in RuntimeSmoke without Unity.
    /// </summary>
    internal static class CoopGuideCharacterStore
    {
        internal const int MaxEntries = 64;

        internal static string MakeKey(string worldId, Guid playerId)
        {
            if (string.IsNullOrWhiteSpace(worldId) || playerId == Guid.Empty) return "";
            string cleanWorld = worldId.Trim().Replace(',', '_').Replace(';', '_').Replace('\r', '_').Replace('\n', '_');
            return cleanWorld.Length == 0 ? "" : cleanWorld + ":" + playerId.ToString("N");
        }

        internal static bool HasOpened(string stored, string key)
        {
            if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(key)) return false;
            string[] parts = stored.Split(',');
            for (int i = 0; i < parts.Length; i++)
                if (string.Equals(parts[i].Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        internal static string MarkOpened(string stored, string key)
        {
            if (string.IsNullOrEmpty(key)) return stored ?? "";
            var list = new List<string>();
            if (!string.IsNullOrEmpty(stored))
            {
                string[] parts = stored.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string item = parts[i].Trim();
                    if (item.Length == 0) continue;
                    if (string.Equals(item, key, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(item);
                }
            }
            list.Add(key);
            while (list.Count > MaxEntries) list.RemoveAt(0);
            return string.Join(",", list.ToArray());
        }
    }
}
