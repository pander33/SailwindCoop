using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using UnityEngine.SceneManagement;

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

        internal static bool IsInActiveScene(this PrefabsDirectory directory)
        {
            var scene = directory.gameObject.scene;
            return scene.IsValid() && scene.isLoaded && scene == SceneManager.GetActiveScene();
        }

        private static bool TryFindPlugin(string guid, out string canonicalGuid, out BepInEx.PluginInfo info)
        {
            canonicalGuid = "";
            info = null;
            if (string.IsNullOrWhiteSpace(guid)) return false;
            string trimmed = guid.Trim();
            if (Chainloader.PluginInfos.TryGetValue(trimmed, out info) && info != null)
            {
                canonicalGuid = trimmed;
                return true;
            }
            foreach (var pair in Chainloader.PluginInfos)
            {
                if (pair.Value != null && string.Equals(pair.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    canonicalGuid = pair.Key;
                    info = pair.Value;
                    return true;
                }
            }
            return false;
        }

        internal static string ResolvePatchOwner(HarmonyLib.Patch patch)
        {
            if (patch == null) return "";
            return PrefabInventoryBuilder.ResolvePatchOwner(
                PluginOwners(new[] { patch.PatchMethod?.DeclaringType?.Assembly }),
                patch.owner,
                guid => TryFindPlugin(guid, out string canonical, out _) ? canonical : "");
        }

        private static string[] PatchOwners()
        {
            // Harmony IDs are not necessarily plugin GUIDs. Resolve patch assemblies too,
            // leaving an ambiguous fallback unattributed instead of blaming a random plugin.
            try
            {
                return PrefabsDirectoryPatches.DirectoryPatches().Where(p => p != null)
                    .Select(ResolvePatchOwner).Where(g => !string.IsNullOrEmpty(g)).ToArray();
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
                if (item == null || saved == null || PrefabInventoryBuilder.IsCanonicalAlias(slots, id, saved.prefabIndex)) continue;
                // Preserve both missing (null) and ambiguous ("") observations through owner selection.
                string observed = PrefabsDirectoryPatches.ObservedOwner(id, prefab);
                string owner = PrefabInventoryBuilder.Owner(
                    SharedPrefabRegistry.BoundOwner(id, prefab),
                    PluginOwners(prefab.GetComponentsInChildren<Component>(true)
                        .Where(c => c != null).Select(c => c.GetType().Assembly)),
                    patches, observed);
                rows.Add(new PrefabInventoryBuilder.Row
                {
                    Slot = id, SavedId = saved.prefabIndex, Component = item.GetType().FullName,
                    Name = string.IsNullOrEmpty(item.name) ? prefab.name : item.name, Owner = owner,
                    OwnerName = TryFindPlugin(owner, out _, out var plugin) ? plugin?.Metadata?.Name ?? owner : owner
                });
            }
            return PrefabInventoryBuilder.Build(rows, VanillaItemCatalog.Items.ContainsKey);
        }
    }
}
