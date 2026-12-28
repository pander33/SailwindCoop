using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    public static partial class CoopModApiBridgeEntry
    {
        // Optional ABI 3 extension. Declare before joining; no Unity types cross the wire.
        public static bool DeclareWorldContent(string modGuid, uint prefabFingerprint, string[] productKeys,
            int[] boxPrefabs, int[] unitPrefabs, int[] capacities) =>
            ModApiRuntime.DeclareWorldContent(modGuid, prefabFingerprint, productKeys, boxPrefabs, unitPrefabs, capacities);

        // Optional ABI 4 convenience overload that computes the layout fingerprint automatically.
        public static bool DeclareWorldContentAuto(string modGuid, string[] productKeys,
            int[] boxPrefabs, int[] unitPrefabs, int[] capacities, out uint computedFingerprint) =>
            ModApiRuntime.DeclareWorldContentAuto(modGuid, productKeys, boxPrefabs, unitPrefabs, capacities, out computedFingerprint);
    }

    internal static partial class ModApiRuntime
    {
        // These declarations describe how to render saved numeric IDs, NOT what the server
        // sells. Only an operator's catalog and a matching handshake can enable transactions.
        private sealed class ContentPackage
        {
            internal ModHandle Handle;
            internal uint Fingerprint;
            internal bool Negotiated;
            internal bool CanRecoverHerald;
            internal bool TemplatesRegistered;
            // Preserve product keys and exact declarations: the prefab-index registry
            // alone cannot establish the registered configuration policy later.
            internal HostThisGameContentCatalog.Product[] Products;
            internal readonly Dictionary<int, ContentSlot> Slots = new Dictionary<int, ContentSlot>();
        }

        private sealed class ContentSlot
        {
            internal ContentPackage Owner;
            internal string ProductKey;
            internal int Unit, Capacity;
            internal bool IsBox;
            internal GameObject Template;
            internal Type ItemType;
            internal string TemplateName;
        }

        private static readonly Dictionary<uint, ContentPackage> ContentMods = new Dictionary<uint, ContentPackage>();
        private static readonly Dictionary<int, ContentSlot> ContentSlots = new Dictionary<int, ContentSlot>();

        internal static bool DeclareWorldContentAuto(string guid, string[] keys,
            int[] boxes, int[] units, int[] capacities, out uint computedFingerprint)
        {
            computedFingerprint = 0u;
            if (keys == null || keys.Length == 0 || boxes?.Length != keys.Length ||
                units?.Length != keys.Length || capacities?.Length != keys.Length)
                return false;
            var rows = new List<string>(keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                if (!ModConsumable.IsWorldContentKey(keys[i])) return false;
                rows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}",
                    keys[i], boxes[i], units[i], capacities[i]));
            }
            uint fp = ModConsumable.WorldContentPrefabFingerprint(rows);
            if (!DeclareWorldContent(guid, fp, keys, boxes, units, capacities))
                return false;
            computedFingerprint = fp;
            return true;
        }

        internal static bool DeclareWorldContent(string guid, uint fingerprint, string[] keys,
            int[] boxes, int[] units, int[] capacities)
        {
            lock (Sync)
            {
                if (_sessionActiveFlag || IsInSession || RestoringHostPrefabs || fingerprint == 0 || !TryGetModHandle(guid, out var mod) ||
                    !(mod is ModHandle handle) || handle.ModGuid != guid || handle.ModId == ModConsumable.ModId ||
                    handle.Spec.Requirement != ModRequirementPolicy.WorldCritical || handle.Spec.ConfigFingerprint == 0 ||
                    SharedPrefabRegistry.HasLegacyBindings(guid) || ContentMods.ContainsKey(handle.ModId) ||
                    ContentMods.Count >= 16 || keys == null || keys.Length == 0 ||
                    keys.Length > 128 - ContentSlots.Count / 2 || boxes?.Length != keys.Length ||
                    units?.Length != keys.Length || capacities?.Length != keys.Length) return false;

                var package = new ContentPackage {
                    Handle = handle, Fingerprint = fingerprint, Products = new HostThisGameContentCatalog.Product[keys.Length]
                };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var rows = new List<string>(keys.Length);
                for (int i = 0; i < keys.Length; i++)
                {
                    if (!ModConsumable.IsWorldContentKey(keys[i]) || !seen.Add(keys[i]) ||
                        capacities[i] < 1 || capacities[i] > ModConsumable.MaxWorldContentCapacity) return false;
                    int boxId = boxes[i];
                    int unitId = units[i];
                    if (boxId < ModConsumable.FirstWorldContentPrefab || boxId > short.MaxValue ||
                        unitId < ModConsumable.FirstWorldContentPrefab || unitId > short.MaxValue ||
                        ContentSlots.ContainsKey(boxId) || package.Slots.ContainsKey(boxId))
                        return false;
                    package.Slots.Add(boxId, new ContentSlot { Owner = package, ProductKey = keys[i], Unit = unitId, Capacity = capacities[i], IsBox = true });
                    if (unitId != boxId)
                    {
                        if (ContentSlots.ContainsKey(unitId) || package.Slots.ContainsKey(unitId)) return false;
                        package.Slots.Add(unitId, new ContentSlot { Owner = package, ProductKey = keys[i], Unit = unitId, Capacity = capacities[i], IsBox = false });
                    }
                    package.Products[i] = new HostThisGameContentCatalog.Product(keys[i], boxId, unitId, capacities[i]);
                    rows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}",
                        keys[i], boxes[i], units[i], capacities[i]));
                }
                if (ModConsumable.WorldContentPrefabFingerprint(rows) != fingerprint) return false;
                if (!SharedPrefabRegistry.ReserveWorldContent(guid, package.Slots.Keys)) return false;
                ClearPrefabFingerprintLocked(handle.ModId);
                ContentMods.Add(handle.ModId, package);
                foreach (var slot in package.Slots) ContentSlots.Add(slot.Key, slot.Value);
                // Do not advertise a usable fingerprint until every local template has been bound.
                return true;
            }
        }

        private static bool RegisterWorldContentTemplates(string guid, GameObject[] prefabs)
        {
            lock (Sync)
            {
                if (!TryGetModHandle(guid, out var mod) || !ContentMods.TryGetValue(mod.ModId, out var package) ||
                    package.Handle.ModGuid != guid || prefabs == null || prefabs.Length != package.Slots.Count) return false;
                bool session = IsInSession || _sessionActiveFlag;
                bool restoring = RestoringHostPrefabs;
                var directory = SharedPrefabRegistry.ActiveDirectory;
                if (session && !IsWorldContentBoundToDirectory(package, PrefabsDirectory.instance)) return false;
                if (restoring && !IsWorldContentBoundToDirectory(package, directory, requireDirectory: false)) return false;
                var items = new Dictionary<int, ShipItem>();
                foreach (var go in prefabs)
                {
                    if (go == null || string.IsNullOrWhiteSpace(go.name)) return false;
                    var saved = go.GetComponent<SaveablePrefab>();
                    if (saved == null) return false;
                    int id = saved.prefabIndex;
                    var item = go.GetComponent<ShipItem>();
                    if (!package.Slots.TryGetValue(id, out var slot) || items.ContainsKey(id) ||
                        item == null || item.amount != (slot.IsBox ? slot.Capacity : 1) ||
                        ((session || restoring) ? (slot.Template == null || slot.Template != go) : (slot.Template != null && slot.Template != go)) ||
                        (directory != null && directory.directory != null && id < directory.directory.Length &&
                         directory.directory[id] != null && directory.directory[id] != go) ||
                        (directory != null && directory.shipItems != null && id < directory.shipItems.Length &&
                         directory.shipItems[id] != null && directory.shipItems[id] != item))
                        return false;
                    items.Add(id, item);
                }
                if (session) return ReferenceEquals(directory, PrefabsDirectory.instance); // exact, already live
                if (restoring) return true; // exact surviving templates; T08 approval owns title directory writes
                if (SharedPrefabRegistry.RegisterCustomModPrefabs(guid, prefabs, worldContent: true, directoryOverride: directory) == 0)
                    return false;
                foreach (var pair in items)
                {
                    var slot = package.Slots[pair.Key];
                    slot.Template = pair.Value.gameObject;
                    slot.ItemType = pair.Value.GetType();
                    slot.TemplateName = slot.Template.name;
                }
                package.TemplatesRegistered = true;
                // Only publish the fingerprint once templates are live in PrefabsDirectory.instance.
                // Earlier registrations (Awake or Start prefix) are finalized by OnPrefabsDirectoryReady.
                if (IsWorldContentBoundToDirectory(package, PrefabsDirectory.instance))
                    package.Handle.Spec.PrefabFingerprint = package.Fingerprint;
                else
                    ClearPrefabFingerprintLocked(mod.ModId);
                return true;
            }
        }

        private static void RebindWorldContentPackagesLocked(PrefabsDirectory directory)
        {
            foreach (var package in ContentMods.Values)
            {
                if (!package.TemplatesRegistered) continue;
                if (!IsWorldContentBoundToDirectory(package, directory, requireDirectory: false) ||
                    SharedPrefabRegistry.RegisterCustomModPrefabs(package.Handle.ModGuid, package.Slots.Values.Select(s => s.Template),
                        worldContent: true, directoryOverride: directory) == 0 ||
                    !IsWorldContentBoundToDirectory(package, directory))
                {
                    ClearPrefabFingerprintLocked(package.Handle.ModId);
                    Plugin.Logger?.LogWarning("[ModApi] Failed to bind World Content templates for '" +
                        package.Handle.ModGuid + "' into PrefabsDirectory (destroyed template or slot conflict); admission disabled.");
                    continue;
                }
                package.Handle.Spec.PrefabFingerprint = package.Fingerprint;
            }
        }

        // Explicit consent/confirmation on the Unity main thread, never a worker or render tick.
        internal static byte[] CaptureHostThisGameCatalog()
        {
            lock (Sync)
            {
                var registrations = BuildHandshakeRecords();
                HostThisGameContentCatalog.RequireAnnouncedPackages(registrations, ContentMods.Keys.ToArray());
                var packages = new HostThisGameContentCatalog.Package[ContentMods.Count];
                int next = 0, slots = 0;
                foreach (var package in ContentMods.Values)
                {
                    packages[next++] = RequireBoundHostContentPackage(package, registrations, requireDirectory: true);
                    slots += package.Slots.Count;
                }
                if (slots != ContentSlots.Count) throw HostContentChanged();
                return HostThisGameContentCatalog.Build(packages);
            }
        }

        // The native directory may have been reconstructed with the title scene, but the
        // actual content registration, owned templates and authored policy must still match.
        internal static void RequireHostThisGameCatalogCurrent(byte[] captured)
        {
            lock (Sync)
            {
                var registrations = BuildRegistrationRecords(requireDirectory: false);
                HostThisGameContentCatalog.RequireAnnouncedPackages(registrations, ContentMods.Keys.ToArray());
                var packages = new HostThisGameContentCatalog.Package[ContentMods.Count];
                int next = 0, slots = 0;
                foreach (var package in ContentMods.Values)
                {
                    packages[next++] = RequireBoundHostContentPackage(package, registrations, requireDirectory: false);
                    slots += package.Slots.Count;
                }
                if (slots != ContentSlots.Count) throw HostContentChanged();
                byte[] current = HostThisGameContentCatalog.Build(packages);
                if (captured == null ? current != null : current == null || !captured.SequenceEqual(current))
                    throw HostContentChanged();
            }
        }

        private static HostThisGameContentCatalog.Package RequireBoundHostContentPackage(ContentPackage package, ModRegistrationRecord[] registrations, bool requireDirectory)
        {
            var handle = package?.Handle;
            if (handle == null || package.Products == null || package.Products.Length == 0 ||
                !HandlesById.TryGetValue(handle.ModId, out var registered) || !ReferenceEquals(registered, handle) ||
                !ContentMods.TryGetValue(handle.ModId, out var selected) || !ReferenceEquals(selected, package))
                throw HostContentChanged();
            ModRegistrationRecord row = registrations.SingleOrDefault(record => record.ModId == handle.ModId);
            if (row == null || row.ModGuid != handle.ModGuid || row.ModVersion != handle.Spec.ModVersion ||
                row.SchemaVersion != handle.SchemaVersion || row.Requirement != ModRequirementPolicy.WorldCritical ||
                row.ConfigFingerprint != handle.Spec.ConfigFingerprint || row.ConfigFingerprint == 0 ||
                row.PrefabFingerprint == 0 || row.PrefabFingerprint != package.Fingerprint ||
                (row.Flags & ModConsumable.WorldContentRegistrationFlag) == 0)
                throw HostContentChanged();

            var directory = PrefabsDirectory.instance;
            if (requireDirectory && !SharedPrefabRegistry.IsReady(directory))
                throw HostContentChanged();
            var expected = new HashSet<int>();
            foreach (var product in package.Products)
            {
                if (product == null || !expected.Add(product.Box) ||
                    (product.Unit != product.Box && !expected.Add(product.Unit))) throw HostContentChanged();
            }
            if (expected.Count != package.Slots.Count) throw HostContentChanged();
            foreach (var id in expected)
            {
                if (!package.Slots.TryGetValue(id, out var slot) || !ReferenceEquals(slot.Owner, package) ||
                    !ContentSlots.TryGetValue(id, out var bound) || !ReferenceEquals(slot, bound) ||
                    slot.Template == null || string.IsNullOrWhiteSpace(slot.Template.name)) throw HostContentChanged();
                var saved = slot.Template.GetComponent<SaveablePrefab>();
                var item = slot.Template.GetComponent<ShipItem>();
                if (saved == null || saved.prefabIndex != id || item == null || item.GetType() != slot.ItemType ||
                    item.amount != (slot.IsBox ? slot.Capacity : 1)) throw HostContentChanged();
                // On title, tolerate an as-yet-empty recreated registry, not a conflicting prefab.
                GameObject native = directory != null && directory.directory != null && id < directory.directory.Length
                    ? directory.directory[id] : null;
                ShipItem nativeItem = directory != null && directory.shipItems != null && id < directory.shipItems.Length
                    ? directory.shipItems[id] : null;
                if ((requireDirectory || native != null) && native != slot.Template ||
                    (requireDirectory || nativeItem != null) && nativeItem != item) throw HostContentChanged();
            }
            return new HostThisGameContentCatalog.Package(row.ModGuid, row.ModVersion, row.SchemaVersion,
                row.ConfigFingerprint, row.PrefabFingerprint, package.Products);
        }

        // Called with the exact native SaveContainer while the Solo scene is still
        // loaded, and again before starting its hosted copy. Lower/ordinary mod IDs
        // are legal: the actual native binding, not the World Content catalog range,
        // proves whether the owner can load the retained item.
        internal static void RequireHostThisGameNativePrefabs(SaveContainer source, bool requireDirectory)
        {
            lock (Sync)
            {
                if (source == null || source.savedPrefabs == null)
                    throw new InvalidDataException("The native save has no verified item list.");
                var directory = PrefabsDirectory.instance;
                if ((requireDirectory || source.savedPrefabs.Count != 0) && !SharedPrefabRegistry.IsReady(directory))
                    throw new InvalidDataException("The native item directory is unavailable. Reload the exact mods before hosting.");
                ImportedLegacyRequirements(source.savedPrefabs.Where(row => row != null).Select(row => row.prefabIndex), requireLive: true);
                if (source.savedPrefabs.Any(row => row != null && KemyNavigationWire.IsPrefab(row.prefabIndex)) && !KemyNavigationCompat.Ready())
                    throw new InvalidDataException("This save contains Kemy's Navigation Tools. Install the matching Inclinometer.dll and navigation_suite_assets and reload the native item directory before hosting.");
                if (source.savedPrefabs.Any(row => row != null && ModConsumable.IsPrefab(row.prefabIndex)) &&
                    (!HasConsumableRegistration(ModConsumable.ModGuid) || !VerifiedConsumableStock()))
                    throw new InvalidDataException("This save contains Signal Flares supplies. Reload the eight matching Signal Flares item templates before hosting.");
                HostThisGameContentCatalog.RequireNativePrefabBindings(source.savedPrefabs.Select(row =>
                    row == null ? (int?)null : row.prefabIndex), id => ResolveHostThisGameNativePrefab(directory, id));
            }
        }

        private static int? ResolveHostThisGameNativePrefab(PrefabsDirectory directory, int id)
        {
            if (directory == null || directory.directory == null || id <= 0 || id >= directory.directory.Length)
                return null;
            GameObject template = directory.directory[id];
            if (template == null) return null;
            var saved = template.GetComponent<SaveablePrefab>();
            var item = template.GetComponent<ShipItem>();
            if (saved == null || saved.prefabIndex != id || item == null) return null;
            // Old ordinary prefab registration may only populate directory. Native
            // SaveLoadManager and ItemSync instantiate that object directly; absence
            // from the auxiliary ShipItems lookup alone does not lose the saved item.
            // A *different* binding there, however, is not permission to load it.
            var cached = directory.shipItems != null && id < directory.shipItems.Length ? directory.shipItems[id] : null;
            if (cached != null && cached != item) return null;
            return saved.prefabIndex;
        }

        internal static SharedPrefabRegistry.HostThisGamePrefabApproval CaptureHostThisGamePrefabApproval(SaveContainer source)
        {
            lock (Sync)
            {
                RequireHostThisGameNativePrefabs(source, requireDirectory: true);
                // Include every approved content slot, not just existing save items: a
                // fresh starter grant (e.g. Herald Scroll) needs its projection too.
                var expected = ContentSlots.ToDictionary(p => p.Key, p => p.Value.Owner.Handle.ModGuid);
                IEnumerable<int> requested = source.savedPrefabs.Select(row => row.prefabIndex);
                if (HasConsumableRegistration(ModConsumable.ModGuid))
                {
                    if (!VerifiedConsumableStock())
                        throw new InvalidDataException("Reload all eight Signal Flares supply templates before hosting this game.");
                    requested = requested.Concat(Enumerable.Range(ModConsumable.FirstBox, 8));
                }
                return SharedPrefabRegistry.CaptureHostThisGamePrefabApproval(PrefabsDirectory.instance, requested, expected);
            }
        }

        internal static void ReapplyHostThisGamePrefabApproval(SharedPrefabRegistry.HostThisGamePrefabApproval approval)
        {
            lock (Sync)
                SharedPrefabRegistry.ReapplyHostThisGamePrefabApproval(approval, PrefabsDirectory.instance);
        }

        private static InvalidDataException HostContentChanged() => new InvalidDataException(
            "The local World Content registration or its item templates are missing or changed. Reload the exact mods before hosting.");

        internal static bool RequiresWorldContent => ContentMods.Count != 0;

        internal static void OnWorldContentHandshake(NegotiatedModApiEntry[] entries, uint serverFlags)
        {
            lock (Sync)
            {
                foreach (var package in ContentMods.Values)
                {
                    var h = package.Handle;
                    package.Negotiated = (serverFlags & (uint)HelloExtServerFlags.WorldContent) != 0 &&
                        h.Spec.Requirement == ModRequirementPolicy.WorldCritical &&
                        IsWorldContentBoundToDirectory(package, PrefabsDirectory.instance) && entries != null &&
                        Array.Exists(entries, e => e != null && e.ModId == h.ModId && e.SchemaVersion == h.SchemaVersion &&
                            e.Requirement == ModRequirementPolicy.WorldCritical &&
                            (e.NegotiatedFlags & (ModConsumable.WorldContentNegotiatedFlag | 0x200u)) ==
                            ModConsumable.WorldContentNegotiatedFlag);
                    package.CanRecoverHerald = package.Negotiated && Array.Exists(entries, e => e != null &&
                        e.ModId == h.ModId && (e.NegotiatedFlags & ModConsumable.HeraldRecoveryFlag) != 0);
                }
            }
        }

        internal static bool IsWorldContentReady(string guid)
        {
            if (!TryGetModHandle(guid, out var mod) || !ContentMods.TryGetValue(mod.ModId, out var package) ||
                !package.Negotiated || package.Handle.ModGuid != guid || package.Handle.Faults.IsTripped ||
                !_sessionStartedEmitted || !IsInSession || !GameState.playing || GameState.currentlyLoading ||
                (CurrentTopology != SessionTopology.Dedicated && CurrentTopology != SessionTopology.EmbeddedBubble))
                return false;
            var coop = CoopBehaviour.Instance;
            return coop != null && coop.Items != null && coop.Items.BaselineReady && !coop.ClientAwaitingWorldSync &&
                IsWorldContentBoundToDirectory(package, PrefabsDirectory.instance);
        }

        internal static bool IsWorldContentItem(int id, ShipItem item) =>
            ContentSlots.TryGetValue(id, out var slot) && slot.Template != null && item != null &&
            item.GetType() == slot.ItemType;

        internal static bool CanMirrorWorldContentScroll(int id, ShipItem item, bool freshHolderState)
        {
            if (!(item is ShipItemScroll) || !ContentSlots.TryGetValue(id, out var slot)) return false;
            var saved = item.GetComponent<SaveablePrefab>();
            return WorldContentSlotPolicy.AllowsScrollPresentation(freshHolderState,
                saved != null && saved.prefabIndex == id && IsWorldContentItem(id, item),
                slot.Owner.Negotiated, slot.IsBox, id, slot.Unit, slot.Capacity);
        }

        // The new negotiated ground presentation is Herald-specific. Other
        // native scroll products keep their ordinary page replication.
        internal static bool CanProjectHeraldGroundScroll(int id, ShipItem item)
            => ContentSlots.TryGetValue(id, out var slot) &&
               WorldContentSlotPolicy.IsHeraldGroundScrollProduct(slot.Owner.Handle.ModGuid, slot.ProductKey) &&
               CanMirrorWorldContentScroll(id, item, true);

        internal static int WorldContentBoxCapacity(int id) =>
            ContentSlots.TryGetValue(id, out var slot) && id != slot.Unit ? slot.Capacity : 0;

        internal static bool ResolveWorldContent(uint modId, ModConsumable.Request request, out int grantPrefab)
        {
            grantPrefab = 0;
            if (!ModConsumable.ValidWorldContentRequest(request) ||
                !ContentSlots.TryGetValue(request.PrefabIndex, out var slot) || !slot.Owner.Negotiated ||
                slot.Owner.Handle.ModId != modId)
                return false;
            return WorldContentSlotPolicy.TryResolve(request.Op, request.PrefabIndex, slot.Unit,
                slot.Capacity, slot.IsBox, request.ExpectedAmount, out grantPrefab);
        }
    }
}
