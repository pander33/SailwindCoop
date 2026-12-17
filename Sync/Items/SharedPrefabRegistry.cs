using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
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
            if (directory != null && directory.shipItems != null && CustomPrefabsByIndex.Count > 0)
                ApplyCustomPrefabsToDirectory(directory);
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

        internal static string WorldItemProblem(JoinWorldManifest host, GameObject[] local, SaveContainer world, out bool waiting,
            bool requireExactCatalog = false)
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

            if (requireExactCatalog)
            {
                foreach (var prefab in host.Prefabs)
                {
                    if (prefab.Key < 0 || prefab.Key >= local.Length || local[prefab.Key] == null)
                    {
                        waiting = true;
                        return host.ItemProblem(prefab.Key, null);
                    }
                }
            }

            return LiveWorldItemProblem(host, local, requireExactCatalog);
        }

        internal static string LiveWorldItemProblem(JoinWorldManifest host, GameObject[] local, bool requireExactCatalog = false)
        {
            using (var hash = SHA256.Create())
            {
                return host.CatalogProblem(
                    local.Length,
                    i => local[i] != null ? Identify(local[i], hash) : (JoinWorldManifest.PrefabIdentity?)null,
                    i => local[i] != null ? local[i].name : null,
                    requireExactCatalog,
                    (i, remote, here) => MatchesKnownAlias(i, local[i], remote, here));
            }
        }

        internal static string LiveItemProblem(JoinWorldManifest host, int index, GameObject local)
        {
            if (local == null || !host.Prefabs.ContainsKey(index)) return host.ItemProblem(index, null);
            using (var hash = SHA256.Create())
                return host.ItemProblem(index, Identify(local, hash), (i, remote, here) => MatchesKnownAlias(i, local, remote, here));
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

        private static JoinWorldManifest.PrefabIdentity Identify(GameObject prefab, HashAlgorithm hash)
            => Describe(prefab).Identify(MeshNames(prefab), hash);

        private static bool MatchesKnownAlias(int index, GameObject prefab, JoinWorldManifest.PrefabIdentity remote,
            JoinWorldManifest.PrefabIdentity here)
        {
            if (prefab == null || !BetterFishingPrefabAliases.TryGet(index, out var alias) ||
                !alias.TryMatchRawPair(here, remote, out string rootMeshName))
                return false;

            // The renamed mesh must be on the root, never on a swapped child filter. The
            // four two-mesh prefabs use the other mesh on their direct label child.
            var filter = prefab.GetComponent<MeshFilter>();
            Mesh rootMesh = filter != null ? filter.sharedMesh : null;
            if (rootMesh == null) return false;
            var label = prefab.transform.Find("label");
            var labelFilter = label != null ? label.GetComponent<MeshFilter>() : null;
            Mesh labelMesh = labelFilter != null ? labelFilter.sharedMesh : null;
            return alias.MatchesTopology(rootMeshName, rootMesh.name, rootMesh.vertexCount, rootMesh.subMeshCount,
                    labelMesh != null ? labelMesh.name : null) &&
                BetterFishingCompat.OwnsPinnedPrefabAlias(alias.ItemsProperty, prefab);
        }

        private static PrefabRegistryFingerprint Describe(GameObject prefab)
        {
            // Other mods may fix colliders, add cosmetic components or change descriptions.
            var item = prefab.GetComponent<ShipItem>();
            var saveable = prefab.GetComponent<SaveablePrefab>();
            return new PrefabRegistryFingerprint(prefab.name, TypeName(item), TypeName(saveable),
                TypeName(prefab.GetComponent<Good>()), saveable != null ? saveable.prefabIndex : -1, item != null,
                item != null ? (int)item.category : 0, item != null ? item.firewoodAmount : 0);
        }

        private static string TypeName(Component component)
        {
            if (component == null) return "";
            var type = component.GetType();
            return type.Assembly.GetName().Name + ":" + type.FullName;
        }

        private static List<string> MeshNames(GameObject prefab)
        {
            var names = new List<string>();
            foreach (var filter in prefab.GetComponentsInChildren<MeshFilter>(true))
                if (filter != null && filter.sharedMesh != null) names.Add(filter.sharedMesh.name);
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        private static readonly Dictionary<string, List<string>> CustomPrefabNamesByMod =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<int, GameObject> CustomPrefabsByIndex =
            new Dictionary<int, GameObject>();

        // Reserve the entire package atomically, before scene templates exist.
        private static readonly Dictionary<int, string> WorldContentOwners = new Dictionary<int, string>();

        internal static bool ReserveWorldContent(string guid, ICollection<int> indices)
        {
            foreach (int id in indices)
                if (WorldContentOwners.ContainsKey(id) || CustomPrefabsByIndex.ContainsKey(id)) return false;
            foreach (int id in indices) WorldContentOwners.Add(id, guid);
            return true;
        }

        private static void ApplyCustomPrefabsToDirectory(PrefabsDirectory dir)
        {
            if (dir == null || CustomPrefabsByIndex.Count == 0) return;
            GameObject[] currentDir = dir.directory;
            int neededLen = currentDir != null ? currentDir.Length : 0;
            foreach (int idx in CustomPrefabsByIndex.Keys)
            {
                if (idx + 1 > neededLen) neededLen = idx + 1;
            }
            if (currentDir == null || neededLen > currentDir.Length)
            {
                var resized = new GameObject[neededLen];
                if (currentDir != null)
                    Array.Copy(currentDir, resized, currentDir.Length);
                currentDir = resized;
                dir.directory = currentDir;
            }
            if (WorldContentOwners.Count > 0 && dir.shipItems != null && dir.shipItems.Length < neededLen)
                Array.Resize(ref dir.shipItems, neededLen);
            foreach (KeyValuePair<int, GameObject> kv in CustomPrefabsByIndex)
            {
                if (kv.Value != null && currentDir[kv.Key] == null)
                    currentDir[kv.Key] = kv.Value;
                if (WorldContentOwners.ContainsKey(kv.Key) && dir.shipItems != null && dir.shipItems[kv.Key] == null &&
                    kv.Value != null && currentDir[kv.Key] == kv.Value)
                    dir.shipItems[kv.Key] = kv.Value.GetComponent<ShipItem>();
            }
        }

        internal static uint RegisterCustomModPrefabs(string modGuid, IEnumerable<GameObject> prefabs, bool worldContent = false)
        {
            if (string.IsNullOrWhiteSpace(modGuid) || prefabs == null)
                return 0u;

            var slots = new Dictionary<int, GameObject>();
            var names = new SortedSet<string>(StringComparer.Ordinal);
            if (CustomPrefabNamesByMod.TryGetValue(modGuid, out List<string> prev))
            {
                for (int i = 0; i < prev.Count; i++)
                    names.Add(prev[i]);
            }

            foreach (GameObject go in prefabs)
            {
                if (go == null) continue;
                string name = string.IsNullOrEmpty(go.name) ? "" : go.name.Trim();
                if (name.Length > 0) names.Add(name);

                SaveablePrefab sav = go.GetComponent<SaveablePrefab>();
                if (sav == null || sav.prefabIndex <= 0) continue;
                bool reserved = WorldContentOwners.TryGetValue(sav.prefabIndex, out string owner);
                if (reserved != worldContent || (reserved && owner != modGuid)) return 0u;
                slots[sav.prefabIndex] = go;
            }
            foreach (var slot in slots) CustomPrefabsByIndex[slot.Key] = slot.Value;

            PrefabsDirectory dir = PrefabsDirectory.instance;
            if (dir != null)
                ApplyCustomPrefabsToDirectory(dir);

            var sortedList = new List<string>(names);
            CustomPrefabNamesByMod[modGuid] = sortedList;
            if (sortedList.Count == 0) return 0u;

            using (var ms = new MemoryStream(sortedList.Count * 32))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(sortedList.Count);
                for (int i = 0; i < sortedList.Count; i++)
                    bw.Write(sortedList[i]);
                bw.Flush();
                uint crc = Crc32.Compute(ms.ToArray());
                return crc == 0u ? 1u : crc;
            }
        }
    }
}
