using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Vanilla NPC IDs are stable slots in the scene's native save list,
    /// SaveLoadManager.npcBoats. Client-specific active/hierarchy order is not
    /// a network identity. Preserve null slots; wait for initialization rather
    /// than guessing a hull to move or advertising a temporary local ID.
    /// </summary>
    public static class NpcBoatLocator
    {
        // Retained for callers compiled against the older diagnostic API. A
        // network lookup now samples at most once per scene instance/frame.
        public const float CacheSeconds = 5f;
        public static bool UsingFallback => false;
        public static int Count => TryNetworkBoats(out var boats) ? boats.Length : 0;

        private static NPCBoatController[] _cache;
        private static SaveLoadManager _manager;
        private static int _frame = -1;
        private static Runtime.CoopLog.Repeat _reflectReport;
        private static FieldInfo _npcBoatsField;
        private static bool _fieldLookupDone;

        internal static bool TryNetworkBoats(out NPCBoatController[] boats)
        {
            var manager = SaveLoadManager.instance;
            if (manager == null)
            {
                Invalidate();
                boats = null;
                return false;
            }

            int frame = Time.frameCount;
            if (!ReferenceEquals(_manager, manager) || frame != _frame)
            {
                _manager = manager;
                _frame = frame;
                _cache = ReadSaveOrder(manager);
            }
            boats = _cache;
            // A null/unavailable list is distinct from an authoritative
            // empty list. Missing initialization is retried next frame.
            return boats != null;
        }

        // Diagnostic callers get a copy, so they cannot reindex the shared
        // native list or hold a mutable cache across scene changes.
        public static List<NPCBoatController> FindBoats() =>
            TryNetworkBoats(out var boats) ? new List<NPCBoatController>(boats) : new List<NPCBoatController>();

        public static NPCBoatController FindByIndex(int index) =>
            TryNetworkBoats(out var boats) ? At(boats, index) : null;

        internal static NPCBoatController At(NPCBoatController[] boats, int index)
        {
            // Use Unity-null for destroyed scene instances.
            if (boats == null || index < 0 || index >= boats.Length) return null;
            var boat = boats[index];
            return boat != null ? boat : null;
        }

        internal static bool OwnsSlot(NPCBoatController[] boats, int index, NPCBoatController binding)
        {
            var current = At(boats, index);
            return current != null && ReferenceEquals(current, binding);
        }

        public static void Invalidate()
        {
            _cache = null;
            _manager = null;
            _frame = -1;
        }

        private static NPCBoatController[] ReadSaveOrder(SaveLoadManager manager)
        {
            try
            {
                if (!_fieldLookupDone)
                {
                    _fieldLookupDone = true;
                    _npcBoatsField = typeof(SaveLoadManager).GetField("npcBoats",
                        BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (_npcBoatsField?.FieldType != typeof(NPCBoatController[]))
                    {
                        _npcBoatsField = null;
                        Plugin.Logger.ReportError("[NpcBoatLocator] Native NPC boat list is unavailable",
                            "Leaving vanilla NPC boats local instead of guessing their network IDs.", ref _reflectReport);
                    }
                }
                return _npcBoatsField?.GetValue(manager) as NPCBoatController[];
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatLocator] Could not read the save's NPC boat order",
                    e.Message, ref _reflectReport);
                return null;
            }
        }
    }
}
