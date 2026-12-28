using System;
using System.Collections.Generic;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// What every saved scene ID is in the running game: ship mods add hulls, launch boats, ropes and
    /// anchors that no catalogue lists. Captured on the main thread; the export reads it on any thread.
    /// </summary>
    internal static class LiveFleetSlots
    {
        private static volatile Dictionary<int, VanillaSaveImporter.FleetSlot> _slots =
            new Dictionary<int, VanillaSaveImporter.FleetSlot>();

        internal static IReadOnlyDictionary<int, VanillaSaveImporter.FleetSlot> Current => _slots;

        internal static void Capture()
        {
            try
            {
                SaveableObject[] registry = SaveLoadManager.instance?.GetCurrentObjects();
                if (registry == null) return;
                // Keep what an earlier scene showed: a mod may build its ships only after a world loads.
                var slots = new Dictionary<int, VanillaSaveImporter.FleetSlot>(_slots);
                var gear = new Dictionary<int, VanillaSaveImporter.FleetSlot>();
                var anchors = new Dictionary<Anchor, int>();
                int count = Math.Min(registry.Length, WorldDatabase.FirstClonedBoatIndex);
                for (int i = 1; i < count; i++)
                {
                    SaveableObject so = registry[i];
                    if (so == null) continue;
                    bool hull = so.GetComponent<Crest.BoatProbes>() != null;
                    slots[i] = hull ? VanillaSaveImporter.FleetSlot.Hull : VanillaSaveImporter.FleetSlot.Other;
                    BoatMooringRopes moorings = hull ? so.GetComponent<BoatMooringRopes>() : null;
                    if (moorings == null) continue;
                    if (moorings.anchor != null) anchors[moorings.anchor] = i;
                    for (int r = 0; moorings.ropes != null && r < moorings.ropes.Length && r <= byte.MaxValue; r++)
                    {
                        SaveableObject rope = moorings.ropes[r] != null ? moorings.ropes[r].GetComponent<SaveableObject>() : null;
                        if (rope != null) gear[rope.sceneIndex] = VanillaSaveImporter.FleetSlot.Rope(i, r);
                    }
                }
                for (int i = 1; i < count; i++)
                {
                    SaveableObject so = registry[i];
                    if (so == null) continue;
                    if (gear.TryGetValue(i, out var rope)) slots[i] = rope;
                    else if (so.anchor != null && anchors.TryGetValue(so.anchor, out int hull))
                        slots[i] = VanillaSaveImporter.FleetSlot.AnchorOf(hull);
                }
                _slots = slots;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[WorldPack] The loaded ships could not be listed; the save alone decides: " + e.Message);
            }
        }
    }
}
