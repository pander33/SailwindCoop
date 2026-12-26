using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class SharedPrefabRegistry
    {
        // Persist identities rather than reading a changed/destroyed template to infer its old mapping.
        private sealed class Binding
        {
            internal string Owner, Key, ItemType;
            internal bool WorldContent;
        }
        private static readonly Dictionary<int, Binding> Bindings = new Dictionary<int, Binding>();
        private static readonly Dictionary<int, GameObject> CustomPrefabsByIndex =
            new Dictionary<int, GameObject>();

        // Reserve the entire package atomically, before scene templates exist.
        private static readonly Dictionary<int, string> WorldContentOwners = new Dictionary<int, string>();

        internal static bool ReserveWorldContent(string guid, ICollection<int> indices)
        {
            if (string.IsNullOrWhiteSpace(guid) || indices == null || indices.Count == 0) return false;
            var seen = new HashSet<int>();
            foreach (int id in indices)
                if (id <= 0 || id > ushort.MaxValue || !seen.Add(id) || WorldContentOwners.ContainsKey(id) ||
                    CustomPrefabsByIndex.ContainsKey(id)) return false;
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
            internal readonly bool RestoreItemCache;
            internal HostThisGamePrefabBinding(int id, GameObject template, SaveablePrefab saved, ShipItem item, string owner, bool restoreItemCache)
            { Id = id; Template = template; Saved = saved; Item = item; WorldContentOwner = owner; RestoreItemCache = restoreItemCache; }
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
            // A saved numeric item proves ownership only for its registered package. The package's
            // fingerprint includes all sibling IDs, even siblings absent from this particular save.
            var included = new HashSet<int>(requested);
            var neededOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (int id in included)
                if (Bindings.TryGetValue(id, out var binding) && !binding.WorldContent) neededOwners.Add(binding.Owner);
            foreach (var pair in Bindings)
                if (!pair.Value.WorldContent && neededOwners.Contains(pair.Value.Owner)) included.Add(pair.Key);
            included.UnionWith(expectedWorldContent.Keys);
            var bindings = new List<HostThisGamePrefabBinding>();
            foreach (int id in included.OrderBy(id => id))
            {
                if (id <= 0) throw HostPrefabChanged();
                expectedWorldContent.TryGetValue(id, out string expectedOwner);
                if (!CustomPrefabsByIndex.TryGetValue(id, out var template))
                {
                    if (expectedOwner != null || Bindings.ContainsKey(id)) throw HostPrefabChanged();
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
                bindings.Add(new HostThisGamePrefabBinding(id, template, saved, item, owner, owner != null || cached != null));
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
                DirectoryMatches, ItemMatches, id => bindings[id].RestoreItemCache);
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

        private static string TypeKey(ShipItem item)
        {
            var type = item.GetType();
            return type.Assembly.GetName().Name + "/" + type.FullName;
        }

        // A detached snapshot of declared identities: no Unity calls on the import writer.
        internal static KeyValuePair<string,uint>[] ImportedLegacyMaps(IEnumerable<int> savedIds)
        {
            if (Bindings.Count == 0) return Array.Empty<KeyValuePair<string,uint>>();
            var owners = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (int id in savedIds ?? Enumerable.Empty<int>())
                if (Bindings.TryGetValue(id, out var binding) && !binding.WorldContent) owners.Add(binding.Owner);
            return owners.Select(owner => new KeyValuePair<string,uint>(owner, Fingerprint(Bindings.Where(p =>
                !p.Value.WorldContent && string.Equals(p.Value.Owner, owner, StringComparison.OrdinalIgnoreCase))))).ToArray();
        }

        internal static bool LegacyCatalog(string owner, out uint fingerprint)
        {
            fingerprint = 0;
            var entries = Bindings.Where(p => !p.Value.WorldContent &&
                string.Equals(p.Value.Owner, owner, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Key).ToArray();
            if (entries.Length == 0) return false;
            // Pure registrations don't touch Unity at all (including the JIT of native ECalls).
            // A provider with an actual native mapping that can't be inspected fails closed.
            try { fingerprint = LiveLegacyFingerprint(entries); }
            catch (Exception) { fingerprint = 0; }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint LiveLegacyFingerprint(KeyValuePair<int, Binding>[] entries)
        {
            var directory = PrefabsDirectory.instance;
            if (directory == null || directory.directory == null) return 0;
            foreach (var pair in entries)
            {
                int id = pair.Key;
                var go = CustomPrefabsByIndex[id];
                if (go == null || id >= directory.directory.Length || directory.directory[id] != go ||
                    go.GetComponent<SaveablePrefab>()?.prefabIndex != id || go.name?.Trim() != pair.Value.Key)
                    return 0; // marked as legacy, but unready: cannot pass required admission
                var item = go.GetComponent<ShipItem>();
                if (item == null || TypeKey(item) != pair.Value.ItemType ||
                    (directory.shipItems != null && id < directory.shipItems.Length && directory.shipItems[id] != null &&
                     directory.shipItems[id] != item)) return 0;
            }
            return Fingerprint(entries);
        }

        // Domain-separated, deterministic over ID -> stable prefab key + compatible runtime component.
        private static uint Fingerprint(IEnumerable<KeyValuePair<int, Binding>> entries)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write("SC.LegacyPrefabMap.1");
                foreach (var row in entries.OrderBy(p => p.Key))
                {
                    writer.Write(row.Key); writer.Write(row.Value.Key); writer.Write(row.Value.ItemType);
                }
                writer.Flush();
                uint crc = Crc32.Compute(stream.ToArray());
                return crc == 0 ? 1u : crc;
            }
        }

        internal static uint RegisterCustomModPrefabs(string modGuid, IEnumerable<GameObject> prefabs, bool worldContent = false)
        {
            if (string.IsNullOrWhiteSpace(modGuid) || prefabs == null) return 0;
            var batch = new Dictionary<int, GameObject>();
            var additions = new Dictionary<int, Binding>();
            var batchItems = new Dictionary<int, ShipItem>();
            var keys = new Dictionary<string, int>(StringComparer.Ordinal);
            if (!worldContent)
                foreach (var p in Bindings)
                    if (string.Equals(p.Value.Owner, modGuid, StringComparison.OrdinalIgnoreCase)) keys.Add(p.Value.Key, p.Key);
            var dir = PrefabsDirectory.instance;
            foreach (var go in prefabs)
            {
                if (go == null || string.IsNullOrWhiteSpace(go.name)) return 0;
                var item = go.GetComponent<ShipItem>();
                int id = go.GetComponent<SaveablePrefab>()?.prefabIndex ?? -1;
                if (id <= 0 || id > ushort.MaxValue || item == null || batch.ContainsKey(id)) return 0;
                string key = go.name.Trim(), itemType = TypeKey(item);
                if (!worldContent && keys.TryGetValue(key, out int claimed) && claimed != id) return 0;
                if (!worldContent) keys[key] = id;
                bool reserved = WorldContentOwners.TryGetValue(id, out string reservedFor);
                if (reserved != worldContent || (reserved && !string.Equals(reservedFor, modGuid, StringComparison.OrdinalIgnoreCase))) return 0;
                if (Bindings.TryGetValue(id, out var prev) && (!string.Equals(prev.Owner, modGuid, StringComparison.OrdinalIgnoreCase) ||
                    prev.WorldContent != worldContent || prev.Key != key || prev.ItemType != itemType ||
                    (CustomPrefabsByIndex[id] != null && CustomPrefabsByIndex[id] != go))) return 0;
                if (dir != null && ((dir.directory != null && id < dir.directory.Length && dir.directory[id] != null && dir.directory[id] != go) ||
                    (dir.shipItems != null && id < dir.shipItems.Length && dir.shipItems[id] != null && dir.shipItems[id] != item))) return 0;
                batch.Add(id, go);
                batchItems.Add(id, item);
                additions.Add(id, new Binding { Owner = modGuid, Key = key, ItemType = itemType, WorldContent = worldContent });
            }
            if (batch.Count == 0) return 0;
            int len = batch.Keys.Max() + 1;
            // Allocate any replacement arrays before publishing either, and only fill validated slots in this batch.
            if (dir != null)
            {
                var native = dir.directory ?? Array.Empty<GameObject>();
                var items = dir.shipItems;
                if (native.Length < len) Array.Resize(ref native, len);
                if (worldContent && (items == null || items.Length < len)) Array.Resize(ref items, len);
                foreach (var pair in batch)
                {
                    native[pair.Key] = pair.Value;
                    if (worldContent) items[pair.Key] = batchItems[pair.Key];
                }
                dir.directory = native;
                if (worldContent) dir.shipItems = items;
            }
            foreach (var pair in batch) { Bindings[pair.Key] = additions[pair.Key]; CustomPrefabsByIndex[pair.Key] = pair.Value; }
            return Fingerprint(Bindings.Where(p => string.Equals(p.Value.Owner, modGuid, StringComparison.OrdinalIgnoreCase)));
        }
    }
}
