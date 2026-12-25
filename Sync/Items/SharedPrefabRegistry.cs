using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class SharedPrefabRegistry
    {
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

        // A per-T08 departure approval, not a global prefab replay. Only exact
        // registered templates used by the retained save or its content catalog
        // may be reinstated in the new title directory. Unity can still destroy
        // these native objects; holding their managed references does not revive them.
        internal sealed class HostThisGamePrefabBinding
        {
            internal readonly int Id;
            internal readonly GameObject Template;
            internal readonly SaveablePrefab Saved;
            internal readonly ShipItem Item;
            internal readonly string WorldContentOwner;
            internal HostThisGamePrefabBinding(int id, GameObject template, SaveablePrefab saved, ShipItem item, string owner)
            { Id = id; Template = template; Saved = saved; Item = item; WorldContentOwner = owner; }
        }

        internal sealed class HostThisGamePrefabApproval
        {
            internal readonly IReadOnlyList<HostThisGamePrefabBinding> Bindings;
            internal HostThisGamePrefabApproval(IEnumerable<HostThisGamePrefabBinding> bindings) =>
                Bindings = Array.AsReadOnly(bindings.ToArray());
        }

        internal static HostThisGamePrefabApproval CaptureHostThisGamePrefabApproval(PrefabsDirectory directory,
            IEnumerable<int> requested, IDictionary<int, string> expectedWorldContent)
        {
            if (directory == null || directory.directory == null || requested == null || expectedWorldContent == null)
                throw HostPrefabChanged();
            var bindings = new List<HostThisGamePrefabBinding>();
            foreach (int id in requested.Concat(expectedWorldContent.Keys).Distinct().OrderBy(id => id))
            {
                if (id <= 0) throw HostPrefabChanged();
                expectedWorldContent.TryGetValue(id, out string expectedOwner);
                if (!CustomPrefabsByIndex.TryGetValue(id, out var template))
                {
                    if (expectedOwner != null) throw HostPrefabChanged();
                    // Vanilla or externally registered native rows are not ours to restore.
                    // The title's strict native validation will still require their real bindings.
                    continue;
                }
                WorldContentOwners.TryGetValue(id, out string owner);
                if (template == null || owner != expectedOwner || id >= directory.directory.Length ||
                    directory.directory[id] != template) throw HostPrefabChanged();
                var saved = template.GetComponent<SaveablePrefab>();
                var item = template.GetComponent<ShipItem>();
                if (saved == null || saved.prefabIndex != id || item == null) throw HostPrefabChanged();
                var cached = directory.shipItems != null && id < directory.shipItems.Length ? directory.shipItems[id] : null;
                if ((owner != null || cached != null) && cached != item) throw HostPrefabChanged();
                bindings.Add(new HostThisGamePrefabBinding(id, template, saved, item, owner));
            }
            return new HostThisGamePrefabApproval(bindings);
        }

        // Pure preflight: null means an empty destination slot; true is already
        // exact, and false is a conflict. Complete the entire plan before changing
        // either array. No unapproved ID is ever visited or returned for writing.
        internal static int[][] PlanHostThisGameRebind(int[] approved, Func<int, bool> registrationExact,
            Func<int, bool> templateAlive, Func<int, bool?> directoryMatches, Func<int, bool?> itemMatches,
            Func<int, bool> worldContent)
        {
            if (approved == null || registrationExact == null || templateAlive == null || directoryMatches == null ||
                itemMatches == null || worldContent == null) throw HostPrefabChanged();
            var seen = new HashSet<int>();
            var directoryWrites = new List<int>();
            var itemWrites = new List<int>();
            foreach (int id in approved)
            {
                if (id <= 0 || !seen.Add(id) || !registrationExact(id) || !templateAlive(id)) throw HostPrefabChanged();
                bool? native = directoryMatches(id), cached = itemMatches(id);
                if (native == false || cached == false) throw HostPrefabChanged();
                if (!native.HasValue) directoryWrites.Add(id);
                if (worldContent(id) && !cached.HasValue) itemWrites.Add(id);
            }
            return new[] { directoryWrites.ToArray(), itemWrites.ToArray() };
        }

        internal static void ReapplyHostThisGamePrefabApproval(HostThisGamePrefabApproval approval, PrefabsDirectory directory)
        {
            if (approval == null) throw HostPrefabChanged();
            if (approval.Bindings.Count == 0) return;
            if (directory == null) throw HostPrefabChanged();
            var bindings = approval.Bindings.ToDictionary(b => b.Id);
            bool RegistrationExact(int id)
            {
                var b = bindings[id];
                WorldContentOwners.TryGetValue(id, out string owner);
                return owner == b.WorldContentOwner && CustomPrefabsByIndex.TryGetValue(id, out var current) &&
                    current != null && current == b.Template;
            }
            bool TemplateAlive(int id)
            {
                var b = bindings[id];
                return b.Template != null && b.Saved != null && b.Saved.prefabIndex == id && b.Item != null &&
                    b.Template.GetComponent<SaveablePrefab>() == b.Saved && b.Template.GetComponent<ShipItem>() == b.Item;
            }
            bool? DirectoryMatches(int id)
            {
                var current = directory.directory != null && id < directory.directory.Length ? directory.directory[id] : null;
                return current == null ? (bool?)null : current == bindings[id].Template;
            }
            bool? ItemMatches(int id)
            {
                var current = directory.shipItems != null && id < directory.shipItems.Length ? directory.shipItems[id] : null;
                return current == null ? (bool?)null : current == bindings[id].Item;
            }
            var plan = PlanHostThisGameRebind(bindings.Keys.ToArray(), RegistrationExact, TemplateAlive,
                DirectoryMatches, ItemMatches, id => bindings[id].WorldContentOwner != null);
            int[] directoryWrites = plan[0], itemWrites = plan[1];
            // Prepare both new arrays before publishing either. Existing references in
            // unrelated native/mod slots are preserved, including legacy auxiliary lookup.
            var newDirectory = directory.directory;
            var newItems = directory.shipItems;
            if (directoryWrites.Length != 0)
            {
                newDirectory = newDirectory == null ? Array.Empty<GameObject>() : (GameObject[])newDirectory.Clone();
                int required = checked(directoryWrites.Max() + 1);
                if (newDirectory.Length < required) Array.Resize(ref newDirectory, required);
                foreach (int id in directoryWrites) newDirectory[id] = bindings[id].Template;
            }
            if (itemWrites.Length != 0)
            {
                newItems = newItems == null ? Array.Empty<ShipItem>() : (ShipItem[])newItems.Clone();
                int required = checked(itemWrites.Max() + 1);
                if (newItems.Length < required) Array.Resize(ref newItems, required);
                foreach (int id in itemWrites) newItems[id] = bindings[id].Item;
            }
            if (directoryWrites.Length != 0) directory.directory = newDirectory;
            if (itemWrites.Length != 0) directory.shipItems = newItems;
        }

        private static InvalidDataException HostPrefabChanged() => new InvalidDataException(
            "An approved native item template is missing, destroyed or conflicts with the title's prefab directory. Hosting stopped without replacing another prefab.");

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
