using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        /// <summary>
        /// Prunes entity-keyed persisted compat sidecar records for deleted vessels and/or items.
        /// Used by administrative hard-delete operations (Stage 3c &amp; Stage 5).
        /// </summary>
        public int PruneDeletedEntities(ushort deletedBoatIndex, IReadOnlyCollection<uint> deletedItemIds)
        {
            int removed = 0;
            HashSet<int> itemSet = null;
            if (deletedItemIds != null && deletedItemIds.Count > 0)
            {
                itemSet = new HashSet<int>();
                foreach (uint id in deletedItemIds)
                {
                    if (id != 0u) itemSet.Add(unchecked((int)id));
                }
            }

            if (deletedBoatIndex != 0)
            {
                if (PruneStringKeyedMapByBoat(_boatColors, deletedBoatIndex, out int n))
                {
                    removed += n;
                    SaveBoatColors();
                }
                if (PruneStringKeyedMapByBoat(_sailPaint, deletedBoatIndex, out n))
                {
                    removed += n;
                    SaveSailPaint();
                }
                if (PruneStringKeyedMapByBoat(_sailDamage, deletedBoatIndex, out n))
                {
                    removed += n;
                    SaveSailDamage();
                }
            }

            if (deletedBoatIndex != 0 || (itemSet != null && itemSet.Count > 0))
            {
                var hookRemove = new List<string>();
                foreach (var kv in _hooks)
                {
                    HookAttachmentMsg h = kv.Value;
                    if (h == null) { hookRemove.Add(kv.Key); continue; }
                    if ((deletedBoatIndex != 0 && h.BoatIndex == deletedBoatIndex) ||
                        (itemSet != null && (itemSet.Contains(h.HookId) || itemSet.Contains(h.ItemId))))
                    {
                        hookRemove.Add(kv.Key);
                    }
                }
                if (hookRemove.Count > 0)
                {
                    for (int i = 0; i < hookRemove.Count; i++) _hooks.Remove(hookRemove[i]);
                    removed += hookRemove.Count;
                    SaveHooks();
                }
            }

            if (itemSet != null && itemSet.Count > 0)
            {
                bool keepsakesChanged = false;
                var rackRemove = new List<long>();
                foreach (var kv in _keepsakeRacks)
                {
                    if (kv.Value == null || itemSet.Contains(kv.Value.HolderId) || itemSet.Contains(kv.Value.ItemId))
                        rackRemove.Add(kv.Key);
                }
                for (int i = 0; i < rackRemove.Count; i++)
                {
                    _keepsakeRacks.Remove(rackRemove[i]);
                    removed++;
                    keepsakesChanged = true;
                }

                var incenseRemove = new List<int>();
                foreach (int holderId in _keepsakeIncense.Keys)
                {
                    if (itemSet.Contains(holderId))
                        incenseRemove.Add(holderId);
                }
                for (int i = 0; i < incenseRemove.Count; i++)
                {
                    _keepsakeIncense.Remove(incenseRemove[i]);
                    removed++;
                    keepsakesChanged = true;
                }
                if (keepsakesChanged)
                    SaveKeepsakes();

                if (_config.OwnerBoundFinancedCargo)
                    removed += PruneLoanBook(itemSet);

                if (_hasFinancedCargo && _financedInstanceIds != null && _financedInstanceIds.Length > 0)
                {
                    var kept = new List<int>(_financedInstanceIds.Length);
                    int dropped = 0;
                    for (int i = 0; i < _financedInstanceIds.Length; i++)
                    {
                        int id = _financedInstanceIds[i];
                        if (itemSet.Contains(id)) dropped++;
                        else kept.Add(id);
                    }
                    if (dropped > 0)
                    {
                        _financedInstanceIds = kept.ToArray();
                        removed += dropped;
                        SaveFinancedCargo();
                    }
                }

                int clocksRemoved = RemoveMatchingIntKeys(_alarmClocks, itemSet);
                if (clocksRemoved > 0)
                {
                    removed += clocksRemoved;
                    SaveAlarmClocks();
                }

                int mugsRemoved = RemoveMatchingIntKeys(_soupMugs, itemSet);
                if (mugsRemoved > 0)
                {
                    removed += mugsRemoved;
                    SaveSoupMugs();
                }

                int paintingsRemoved = RemoveMatchingIntKeys(_paintings, itemSet);
                if (paintingsRemoved > 0)
                {
                    removed += paintingsRemoved;
                    SavePaintings();
                }
            }

            return removed;
        }

        private static int RemoveMatchingIntKeys<T>(Dictionary<int, T> map, HashSet<int> targets)
        {
            if (map == null || map.Count == 0 || targets == null || targets.Count == 0) return 0;
            List<int> dead = null;
            foreach (int key in map.Keys)
            {
                if (targets.Contains(key))
                    (dead ?? (dead = new List<int>())).Add(key);
            }
            if (dead == null) return 0;
            for (int i = 0; i < dead.Count; i++)
                map.Remove(dead[i]);
            return dead.Count;
        }

        private static bool PruneStringKeyedMapByBoat<T>(Dictionary<string, T> map, ushort boatIndex, out int removedCount)
        {
            removedCount = 0;
            if (map == null || map.Count == 0 || boatIndex == 0) return false;
            string token = boatIndex.ToString(CultureInfo.InvariantCulture);
            List<string> dead = null;
            foreach (string key in map.Keys)
            {
                if (KeyReferencesBoatIndex(key, token))
                    (dead ?? (dead = new List<string>())).Add(key);
            }
            if (dead == null) return false;
            for (int i = 0; i < dead.Count; i++)
                map.Remove(dead[i]);
            removedCount = dead.Count;
            return true;
        }

        private static bool KeyReferencesBoatIndex(string key, string boatToken)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(boatToken)) return false;
            int idx = 0;
            while (idx <= key.Length - boatToken.Length)
            {
                int found = key.IndexOf(boatToken, idx, StringComparison.Ordinal);
                if (found < 0) return false;
                bool leftOk = found == 0 || !char.IsDigit(key[found - 1]);
                int end = found + boatToken.Length;
                bool rightOk = end == key.Length || !char.IsDigit(key[end]);
                if (leftOk && rightOk)
                {
                    // Require standard prefix/delimiter context (start of key, ':', '_', '#', '(', '|', '/')
                    if (found == 0 || key[found - 1] == ':' || key[found - 1] == '_' ||
                        key[found - 1] == '#' || key[found - 1] == '(' || key[found - 1] == '|' ||
                        key[found - 1] == '/' || key[found - 1] == ' ')
                        return true;
                }
                idx = found + 1;
            }
            return false;
        }
    }
}
