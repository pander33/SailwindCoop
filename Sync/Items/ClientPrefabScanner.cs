using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Main thread only. Scan the live directory, including delayed registrations after Start.
    internal static class ClientPrefabScanner
    {
        private static string Location(Assembly assembly)
        {
            try { return assembly.IsDynamic ? "" : assembly.Location; }
            catch (Exception) { return ""; } // Dynamic and in-memory plugin assemblies may have no path.
        }

        private static IEnumerable<string> PluginOwners(IEnumerable<Assembly> sources)
        {
            foreach (var assembly in sources.Where(a => a != null).Distinct())
            {
                string name = assembly.GetName().Name;
                if (assembly == typeof(ClientPrefabScanner).Assembly || name.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                    name.StartsWith("Assembly-CSharp", StringComparison.Ordinal) || name.StartsWith("System", StringComparison.Ordinal) ||
                    name == "mscorlib") continue;
                string path = Location(assembly);
                foreach (var pair in Chainloader.PluginInfos)
                    if (pair.Value != null && ((pair.Value.Instance != null && pair.Value.Instance.GetType().Assembly == assembly) ||
                        (!string.IsNullOrEmpty(path) && string.Equals(path, pair.Value.Location, StringComparison.OrdinalIgnoreCase))))
                        yield return pair.Key;
            }
        }

        internal static bool Ready => SharedPrefabRegistry.IsReady(PrefabsDirectory.instance) &&
            PrefabsDirectory.instance.directory.Length > 1;

        private static string[] PatchOwners()
        {
            // Harmony IDs are not necessarily plugin GUIDs. Resolve patch assemblies too,
            // leaving an ambiguous fallback unattributed instead of blaming a random plugin.
            try
            {
                var start = PrefabsDirectoryPatches.StartPatches().Where(p => p != null).ToArray();
                return start.Select(p => p.owner).Where(g => !string.IsNullOrEmpty(g) &&
                    !string.Equals(g, DedicatedModCapabilities.CoopPluginGuid, StringComparison.OrdinalIgnoreCase) &&
                    Chainloader.PluginInfos.TryGetValue(g, out var info) && info != null)
                    .Concat(PluginOwners(start.Select(p => p.PatchMethod?.DeclaringType?.Assembly))).ToArray();
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Prefabs] Cannot identify directory patches: " + ex.Message);
                return Array.Empty<string>();
            }
        }

        internal static ClientPrefabGroup[] Scan()
        {
            if (!Ready) throw new InvalidOperationException("Item directory is not ready. Retry after loading.");
            var slots = PrefabsDirectory.instance.directory;
            var rows = new List<PrefabInventoryBuilder.Row>();
            var patches = PatchOwners();
            for (int id = 1; id < slots.Length && id <= ushort.MaxValue; id++)
            {
                var prefab = slots[id];
                if (prefab == null || VanillaItemCatalog.Items.ContainsKey(id)) continue;
                var item = prefab.GetComponent<ShipItem>();
                var saved = prefab.GetComponent<SaveablePrefab>();
                if (item == null || saved == null) continue;
                string owner = PrefabInventoryBuilder.Owner(SharedPrefabRegistry.BoundOwner(id, prefab),
                    PluginOwners(prefab.GetComponentsInChildren<Component>(true)
                        .Where(c => c != null).Select(c => c.GetType().Assembly)), patches);
                rows.Add(new PrefabInventoryBuilder.Row
                {
                    Slot = id, SavedId = saved.prefabIndex, Component = item.GetType().FullName,
                    Name = string.IsNullOrEmpty(item.name) ? prefab.name : item.name, Owner = owner,
                    OwnerName = Chainloader.PluginInfos.TryGetValue(owner, out var plugin) ? plugin?.Metadata?.Name ?? owner : owner
                });
            }
            return PrefabInventoryBuilder.Build(rows, VanillaItemCatalog.Items.ContainsKey);
        }
    }
}
