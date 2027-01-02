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
            internal GameObject Template;
        }
        private static readonly Dictionary<int, Binding> Bindings = new Dictionary<int, Binding>();
        // Tentative claims participate in collision checks, never in save import or departure approval.
        private static readonly Dictionary<int, Binding> PendingLegacyRegistrations = new Dictionary<int, Binding>();

        // Reserve the entire package atomically, before scene templates exist.
        private static readonly Dictionary<int, string> WorldContentOwners = new Dictionary<int, string>();
        [ThreadStatic] private static PrefabsDirectory _startingDirectory;
        private static volatile PrefabsDirectory _readyDirectory;

        internal static PrefabsDirectory BeginPrefabsDirectoryStart(PrefabsDirectory directory)
        {
            var previous = _startingDirectory;
            _startingDirectory = directory;
            InvalidateDirectory(directory);
            return previous;
        }

        internal static void EndPrefabsDirectoryStart(PrefabsDirectory directory, PrefabsDirectory previous)
        {
            if (ReferenceEquals(_startingDirectory, directory)) _startingDirectory = previous;
        }

        internal static void InvalidateDirectory(PrefabsDirectory directory)
        {
            if (ReferenceEquals(_readyDirectory, directory)) _readyDirectory = null;
        }

        internal static bool MarkDirectoryReady(PrefabsDirectory directory)
        {
            if (directory == null || !ReferenceEquals(directory, PrefabsDirectory.instance) ||
                directory.directory == null || directory.shipItems == null) return false;
            _readyDirectory = directory;
            return true;
        }

        internal static bool IsReady(PrefabsDirectory directory) =>
            !ReferenceEquals(directory, null) && ReferenceEquals(directory, _readyDirectory) &&
            ReferenceEquals(directory, PrefabsDirectory.instance) &&
            directory != null && directory.directory != null && directory.shipItems != null;

        internal static PrefabsDirectory ActiveDirectory =>
            _startingDirectory != null ? _startingDirectory : PrefabsDirectory.instance != null ? PrefabsDirectory.instance : null;

        private static bool OwnedBy(Binding row, string owner) =>
            string.Equals(row.Owner, owner, StringComparison.OrdinalIgnoreCase);

        internal static bool HasPendingLegacy(string owner) =>
            PendingLegacyRegistrations.Values.Any(row => OwnedBy(row, owner));

        internal static bool HasLegacyBindings(string owner) =>
            HasPendingLegacy(owner) || Bindings.Values.Any(row => !row.WorldContent && OwnedBy(row, owner));

        internal static string BoundOwner(int id, GameObject template) =>
            Bindings.TryGetValue(id, out var row) && row.Template == template ? row.Owner : "";

        internal static bool IsManagedIndex(int id) =>
            WorldContentOwners.ContainsKey(id) || Bindings.ContainsKey(id) || PendingLegacyRegistrations.ContainsKey(id);

        internal static void DiscardPendingLegacy(string owner)
        {
            foreach (int id in PendingLegacyRegistrations.Where(p => OwnedBy(p.Value, owner)).Select(p => p.Key).ToArray())
                PendingLegacyRegistrations.Remove(id);
        }

        internal static bool ReserveWorldContent(string guid, ICollection<int> indices)
        {
            if (string.IsNullOrWhiteSpace(guid) || indices == null || indices.Count == 0 || HasLegacyBindings(guid)) return false;
            var seen = new HashSet<int>();
            foreach (int id in indices)
                if (id <= 0 || id > ushort.MaxValue || !seen.Add(id) || WorldContentOwners.ContainsKey(id) ||
                    Bindings.ContainsKey(id) || PendingLegacyRegistrations.ContainsKey(id)) return false;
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
            if (!IsReady(directory) || requested == null || expectedWorldContent == null)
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
                if (!Bindings.TryGetValue(id, out var registered))
                {
                    if (expectedOwner != null) throw HostPrefabChanged();
                    // Vanilla or externally registered native rows are not ours to restore.
                    // The title's strict native validation will still require their real bindings.
                    continue;
                }
                var template = registered.Template;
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
            if (!IsReady(directory)) throw HostPrefabChanged();
            var bindings = approval.Bindings.ToDictionary(b => b.Id);
            bool RegistrationExact(int id)
            {
                var b = bindings[id];
                WorldContentOwners.TryGetValue(id, out string owner);
                return owner == b.WorldContentOwner && Bindings.TryGetValue(id, out var current) &&
                    current.Template != null && current.Template == b.Template;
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
            if (HasPendingLegacy(owner)) return true;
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
            if (!IsReady(directory)) return 0;
            foreach (var pair in entries)
            {
                int id = pair.Key;
                var go = pair.Value.Template;
                if (go == null || id >= directory.directory.Length || directory.directory[id] != go ||
                    go.name?.Trim() != pair.Value.Key) return 0;
                var saved = go.GetComponent<SaveablePrefab>();
                var item = go.GetComponent<ShipItem>();
                if (saved == null || saved.prefabIndex != id || item == null || TypeKey(item) != pair.Value.ItemType ||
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

        internal static string[] RegisteredLegacyOwners() =>
            Bindings.Values.Concat(PendingLegacyRegistrations.Values).Where(row => !row.WorldContent)
                .Select(row => row.Owner).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(owner => owner, StringComparer.OrdinalIgnoreCase).ToArray();

        private static Dictionary<int, Binding> OwnerCatalog(string owner)
        {
            var rows = Bindings.Where(p => OwnedBy(p.Value, owner)).ToDictionary(p => p.Key, p => p.Value);
            foreach (var pair in PendingLegacyRegistrations)
                if (OwnedBy(pair.Value, owner)) rows[pair.Key] = pair.Value;
            return rows;
        }

        internal static bool TryBindLegacyCatalogToDirectory(string owner, PrefabsDirectory directory, out uint fingerprint)
        {
            fingerprint = 0;
            if (string.IsNullOrWhiteSpace(owner) || !IsReady(directory)) return false;
            var rows = OwnerCatalog(owner);
            if (rows.Count == 0 || rows.Values.Any(row => row.WorldContent)) return false;
            try
            {
                uint candidate = Fingerprint(rows);
                if (!TryWriteSlots(directory, rows)) return false;
                foreach (var pair in rows) Bindings[pair.Key] = pair.Value;
                fingerprint = candidate;
                return true;
            }
            finally
            {
                // A failed first bind must release every tentative ID, including non-conflicting siblings.
                DiscardPendingLegacy(owner);
            }
        }

        // Validate the entire batch against both native arrays without mutating or resizing either array.
        private static bool CanWriteSlots(PrefabsDirectory directory, Dictionary<int, Binding> rows,
            out Dictionary<int, ShipItem> validated)
        {
            validated = null;
            if (directory == null || directory.directory == null || rows == null || rows.Count == 0) return false;
            var native = directory.directory;
            var items = directory.shipItems;
            var resolved = new Dictionary<int, ShipItem>(rows.Count);
            foreach (var pair in rows)
            {
                int id = pair.Key;
                var row = pair.Value;
                var go = row.Template;
                if (id <= 0 || go == null || go.name?.Trim() != row.Key) return false;
                var saved = go.GetComponent<SaveablePrefab>();
                var item = go.GetComponent<ShipItem>();
                if (saved == null || saved.prefabIndex != id || item == null || TypeKey(item) != row.ItemType ||
                    (id < native.Length && native[id] != null && native[id] != go) ||
                    (items != null && id < items.Length && items[id] != null && items[id] != item)) return false;
                resolved.Add(id, item);
            }
            validated = resolved;
            return true;
        }

        // Validate the entire batch against both native arrays before resizing or publishing any slot.
        private static bool TryWriteSlots(PrefabsDirectory directory, Dictionary<int, Binding> rows)
        {
            if (!CanWriteSlots(directory, rows, out var validated)) return false;
            var native = directory.directory;
            var items = directory.shipItems;
            int required = checked(rows.Keys.Max() + 1);
            if (native.Length < required) Array.Resize(ref native, required);
            // PopulateShipItems owns initial allocation during Start.
            if (items != null && items.Length < native.Length) Array.Resize(ref items, native.Length);
            foreach (var pair in rows)
            {
                native[pair.Key] = pair.Value.Template;
                if (items != null) items[pair.Key] = validated[pair.Key];
            }
            directory.directory = native;
            directory.shipItems = items;
            return true;
        }

        internal static uint RegisterCustomModPrefabs(string modGuid, IEnumerable<GameObject> prefabs,
            bool worldContent = false, PrefabsDirectory directoryOverride = null)
        {
            if (string.IsNullOrWhiteSpace(modGuid) || prefabs == null) return 0;
            // Materialize before inspecting registry state so a lazy IEnumerable cannot re-enter
            // registration mid-validation and race against ownership or reservation checks.
            GameObject[] materialized = prefabs as GameObject[] ?? prefabs.ToArray();
            var dir = ReferenceEquals(directoryOverride, null) ? ActiveDirectory : directoryOverride;
            if (!ReferenceEquals(dir, null) && dir == null) return 0;
            if (!worldContent && WorldContentOwners.Values.Any(owner =>
                string.Equals(owner, modGuid, StringComparison.OrdinalIgnoreCase))) return 0;

            var rows = OwnerCatalog(modGuid);
            var batch = new Dictionary<int, Binding>();
            var keys = new Dictionary<string, int>(StringComparer.Ordinal);
            if (!worldContent)
                foreach (var pair in rows) keys.Add(pair.Value.Key, pair.Key);
            foreach (var go in materialized)
            {
                if (go == null || string.IsNullOrWhiteSpace(go.name)) return 0;
                var item = go.GetComponent<ShipItem>();
                var saved = go.GetComponent<SaveablePrefab>();
                if (saved == null || item == null) return 0;
                int id = saved.prefabIndex;
                if (id <= 0 || id > ushort.MaxValue || batch.ContainsKey(id)) return 0;
                string key = go.name.Trim(), itemType = TypeKey(item);
                if (!worldContent && keys.TryGetValue(key, out int claimed) && claimed != id) return 0;
                if (!worldContent) keys[key] = id;
                bool reserved = WorldContentOwners.TryGetValue(id, out string reservedFor);
                if (reserved != worldContent || (reserved && !string.Equals(reservedFor, modGuid, StringComparison.OrdinalIgnoreCase))) return 0;
                if ((PendingLegacyRegistrations.TryGetValue(id, out var prev) || Bindings.TryGetValue(id, out prev)) &&
                    (!OwnedBy(prev, modGuid) || prev.WorldContent != worldContent || prev.Key != key ||
                     prev.ItemType != itemType || (prev.Template != null && prev.Template != go))) return 0;
                var row = new Binding { Owner = modGuid, Key = key, ItemType = itemType, WorldContent = worldContent, Template = go };
                batch.Add(id, row);
                rows[id] = row;
            }
            if (batch.Count == 0) return 0;
            bool ready = IsReady(dir);
            bool pending = !worldContent && !ready;
            if (!pending && !worldContent)
                foreach (var pair in PendingLegacyRegistrations)
                    if (OwnedBy(pair.Value, modGuid) && !batch.ContainsKey(pair.Key))
                        batch.Add(pair.Key, pair.Value);
            uint fingerprint = Fingerprint(rows);
            // Only mutate the native arrays once PrefabsDirectory.Start has completed and marked
            // the directory ready. During a Start prefix or early postfix, validate conflicts
            // read-only and defer writes to OnPrefabsDirectoryReady so a failed or skipped Start
            // never leaves orphaned prefabs in directory.directory or directory.shipItems.
            if (dir != null)
            {
                if (ready)
                {
                    if (!TryWriteSlots(dir, batch)) return 0;
                }
                else if (!CanWriteSlots(dir, batch, out _))
                {
                    return 0;
                }
            }
            var target = pending ? PendingLegacyRegistrations : Bindings;
            foreach (var pair in batch)
            {
                target[pair.Key] = pair.Value;
                if (!pending) PendingLegacyRegistrations.Remove(pair.Key);
            }
            return fingerprint;
        }
    }
}
