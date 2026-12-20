using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class SharedPrefabRegistry
    {
        // The title screen and the load coroutine use the same scene in Sailwind 0.41.1.
        // PrefabsDirectory.Start sets instance and fills shipItems before the menu can load a save.
        internal static bool TryGetDirectory(out GameObject[] entries)
        {
            var directory = PrefabsDirectory.instance;
            entries = directory != null && directory.shipItems != null ? directory.directory : null;
            return entries != null && entries.Length > 0;
        }

        internal static void Capture(GameObject[] entries, JoinWorldManifest manifest)
        {
            using (var hash = SHA256.Create())
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    var prefab = entries[i];
                    if (prefab != null) manifest.Prefabs.Add(i, Identify(prefab, hash));
                }
            }
        }

        internal static string WorldItemProblem(JoinWorldManifest host, GameObject[] local, SaveContainer world, out bool waiting)
        {
            waiting = false;
            if (world.savedPrefabs == null) return "the host's save is missing its item list";
            foreach (var prefab in world.savedPrefabs)
            {
                if (prefab == null) return "the host's save contains an empty item record";
                if (CoopProfile.IsPersonalBelt(prefab)) continue;
                if (!host.Prefabs.ContainsKey(prefab.prefabIndex))
                    return host.ItemProblem(prefab.prefabIndex, null);
                if (prefab.prefabIndex < 0 || prefab.prefabIndex >= local.Length || local[prefab.prefabIndex] == null)
                {
                    waiting = true;
                    return host.ItemProblem(prefab.prefabIndex, null);
                }
                if (local[prefab.prefabIndex].GetComponent<SaveablePrefab>() == null)
                    return "the host's save uses item slot " + prefab.prefabIndex + " without a saveable prefab";
            }

            using (var hash = SHA256.Create())
            {
                foreach (var prefab in host.Prefabs)
                {
                    if (prefab.Key >= local.Length || local[prefab.Key] == null) continue;
                    string problem = ItemProblem(host, prefab.Key, local[prefab.Key], hash);
                    if (problem != null)
                    {
                        // Only enrich the already-refused join diagnostic. This
                        // does not change item matching or the live item path.
                        if (prefab.Key == 451 &&
                            BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(ModCatalog.KemyFurnitureGuid, out var kemy) &&
                            kemy?.Instance != null)
                        {
                            string hint = ModCatalog.KemyShelfRepairHint(prefab.Key, prefab.Value.Name, local[prefab.Key].name, true);
                            if (hint != null) return problem + ". " + hint;
                        }
                        return problem;
                    }
                }
            }
            return null;
        }

        internal static string LiveItemProblem(JoinWorldManifest host, int index, GameObject local)
        {
            if (local == null || !host.Prefabs.ContainsKey(index)) return host.ItemProblem(index, null);
            using (var hash = SHA256.Create()) return ItemProblem(host, index, local, hash);
        }

        internal static string PersonalItemProblem(GameObject[] local, SaveContainer world)
        {
            if (world.savedPrefabs == null) return null;
            foreach (var prefab in world.savedPrefabs)
            {
                if (prefab == null || prefab.prefabIndex < 0 || prefab.prefabIndex >= local.Length ||
                    local[prefab.prefabIndex] == null || local[prefab.prefabIndex].GetComponent<SaveablePrefab>() == null)
                    return "the joined world or your personal belt references an item that is not installed here (slot " +
                        (prefab?.prefabIndex.ToString() ?? "unknown") + "). Install its package and restart";
            }
            return null;
        }

        private static string ItemProblem(JoinWorldManifest host, int index, GameObject prefab, HashAlgorithm hash)
        {
            var local = Identify(prefab, hash);
            string problem = host.ItemProblem(index, local);
            if (problem != null && host.Prefabs.TryGetValue(index, out var remote) &&
                BetterFishingPrefabAliases.MatchesOtherMeshNames(index, local, remote, out var registration) &&
                BetterFishingCompat.Owns172ToolsPrefab(prefab, index, registration))
                return null;
            return problem;
        }

        private static JoinWorldManifest.PrefabIdentity Identify(GameObject prefab, HashAlgorithm hash)
        {
            string display = prefab.name;
            var item = prefab.GetComponent<ShipItem>();
            var saveable = prefab.GetComponent<SaveablePrefab>();
            // Use stable asset names and the item, save and cargo types. Other mods may fix
            // colliders, add cosmetic components or change descriptions on these same prefabs.
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(display);
                writer.Write(TypeName(item));
                writer.Write(TypeName(saveable));
                writer.Write(TypeName(prefab.GetComponent<Good>()));
                writer.Write(saveable != null ? saveable.prefabIndex : -1);
                if (item != null)
                {
                    writer.Write((int)item.category);
                    writer.Write(item.firewoodAmount);
                }
                WriteMeshNames(writer, prefab);
                writer.Flush();
                stream.Position = 0;
                var fingerprint = hash.ComputeHash(stream);
                Array.Resize(ref fingerprint, JoinWorldManifest.PrefabHashBytes);
                return new JoinWorldManifest.PrefabIdentity(display, fingerprint);
            }
        }

        private static string TypeName(Component component)
        {
            if (component == null) return "";
            var type = component.GetType();
            return type.Assembly.GetName().Name + ":" + type.FullName;
        }

        private static void WriteMeshNames(BinaryWriter writer, GameObject prefab)
        {
            var names = new List<string>();
            foreach (var filter in prefab.GetComponentsInChildren<MeshFilter>(true))
                if (filter != null && filter.sharedMesh != null) names.Add(filter.sharedMesh.name);
            names.Sort(StringComparer.Ordinal);
            writer.Write(names.Count);
            foreach (string name in names) writer.Write(name);
        }
    }
}
