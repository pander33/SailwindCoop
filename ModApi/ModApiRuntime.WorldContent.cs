using System;
using System.Collections.Generic;
using System.Globalization;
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
            internal readonly Dictionary<int, ContentSlot> Slots = new Dictionary<int, ContentSlot>();
        }

        private sealed class ContentSlot
        {
            internal ContentPackage Owner;
            internal int Unit, Capacity;
            internal bool IsBox;
            internal GameObject Template;
            internal Type ItemType;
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
            if (_sessionActiveFlag || IsInSession || fingerprint == 0 || !TryGetModHandle(guid, out var mod) ||
                !(mod is ModHandle handle) || handle.ModGuid != guid || handle.ModId == ModConsumable.ModId ||
                handle.Spec.Requirement != ModRequirementPolicy.WorldCritical || handle.Spec.ConfigFingerprint == 0 ||
                ContentMods.ContainsKey(handle.ModId) || ContentMods.Count >= 16 || keys == null || keys.Length == 0 ||
                keys.Length > 128 - ContentSlots.Count / 2 || boxes?.Length != keys.Length ||
                units?.Length != keys.Length || capacities?.Length != keys.Length) return false;

            var package = new ContentPackage { Handle = handle, Fingerprint = fingerprint };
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
                package.Slots.Add(boxId, new ContentSlot { Owner = package, Unit = unitId, Capacity = capacities[i], IsBox = true });
                if (unitId != boxId)
                {
                    if (ContentSlots.ContainsKey(unitId) || package.Slots.ContainsKey(unitId)) return false;
                    package.Slots.Add(unitId, new ContentSlot { Owner = package, Unit = unitId, Capacity = capacities[i], IsBox = false });
                }
                rows.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}",
                    keys[i], boxes[i], units[i], capacities[i]));
            }
            if (ModConsumable.WorldContentPrefabFingerprint(rows) != fingerprint) return false;
            if (!SharedPrefabRegistry.ReserveWorldContent(guid, package.Slots.Keys)) return false;
            ContentMods.Add(handle.ModId, package);
            foreach (var slot in package.Slots) ContentSlots.Add(slot.Key, slot.Value);
            // Do not advertise a usable fingerprint until every local template has been bound.
            return true;
        }

        private static bool RegisterWorldContentTemplates(string guid, GameObject[] prefabs)
        {
            if (!TryGetModHandle(guid, out var mod) || !ContentMods.TryGetValue(mod.ModId, out var package) ||
                package.Handle.ModGuid != guid || prefabs == null || prefabs.Length != package.Slots.Count) return false;
            var directory = PrefabsDirectory.instance;
            if (directory == null || directory.directory == null || directory.shipItems == null) return false;
            var items = new Dictionary<int, ShipItem>();
            foreach (var go in prefabs)
            {
                if (go == null || string.IsNullOrWhiteSpace(go.name)) return false;
                int id = go.GetComponent<SaveablePrefab>()?.prefabIndex ?? -1;
                var item = go.GetComponent<ShipItem>();
                if (!package.Slots.TryGetValue(id, out var slot) || items.ContainsKey(id) ||
                    item == null || item.amount != (slot.IsBox ? slot.Capacity : 1) ||
                    (slot.Template != null && slot.Template != go) ||
                    (id < directory.directory.Length && directory.directory[id] != null && directory.directory[id] != go) ||
                    (id < directory.shipItems.Length && directory.shipItems[id] != null && directory.shipItems[id] != item))
                    return false;
                items.Add(id, item);
            }
            if (SharedPrefabRegistry.RegisterCustomModPrefabs(guid, prefabs, worldContent: true) == 0) return false;
            if (directory.shipItems.Length < directory.directory.Length)
                Array.Resize(ref directory.shipItems, directory.directory.Length);
            foreach (var pair in items)
            {
                var slot = package.Slots[pair.Key];
                slot.Template = pair.Value.gameObject;
                slot.ItemType = pair.Value.GetType();
                directory.shipItems[pair.Key] = pair.Value;
            }
            UpdatePrefabFingerprint(mod.ModId, package.Fingerprint);
            return true;
        }

        internal static bool RequiresWorldContent => ContentMods.Count != 0;

        internal static void OnWorldContentHandshake(NegotiatedModApiEntry[] entries, uint serverFlags)
        {
            foreach (var package in ContentMods.Values)
            {
                var h = package.Handle;
                package.Negotiated = (serverFlags & (uint)HelloExtServerFlags.WorldContent) != 0 &&
                    h.Spec.Requirement == ModRequirementPolicy.WorldCritical &&
                    h.Spec.PrefabFingerprint == package.Fingerprint && entries != null &&
                    Array.Exists(entries, e => e != null && e.ModId == h.ModId && e.SchemaVersion == h.SchemaVersion &&
                        e.Requirement == ModRequirementPolicy.WorldCritical &&
                        (e.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) != 0);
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
            var directory = PrefabsDirectory.instance;
            if (coop == null || coop.Items == null || !coop.Items.BaselineReady || coop.ClientAwaitingWorldSync ||
                directory == null || directory.directory == null || directory.shipItems == null) return false;
            foreach (var pair in package.Slots)
            {
                int id = pair.Key;
                if (id >= directory.directory.Length || id >= directory.shipItems.Length ||
                    pair.Value.Template == null || pair.Value.Template != directory.directory[id] ||
                    directory.shipItems[id] == null || directory.shipItems[id].gameObject != pair.Value.Template)
                    return false;
            }
            return true;
        }

        internal static bool IsWorldContentItem(int id, ShipItem item) =>
            ContentSlots.TryGetValue(id, out var slot) && slot.Template != null && item != null &&
            item.GetType() == slot.ItemType;

        internal static int WorldContentBoxCapacity(int id) =>
            ContentSlots.TryGetValue(id, out var slot) && id != slot.Unit ? slot.Capacity : 0;

        internal static bool ResolveWorldContent(uint modId, ModConsumable.Request request, out int grantPrefab)
        {
            grantPrefab = 0;
            if (!ModConsumable.ValidWorldContentRequest(request) ||
                !ContentSlots.TryGetValue(request.PrefabIndex, out var slot) || !slot.Owner.Negotiated ||
                slot.Owner.Handle.ModId != modId || (request.Op == 3) != (request.PrefabIndex == slot.Unit) ||
                request.ExpectedAmount > slot.Capacity || (request.Op == 1 && request.ExpectedAmount != slot.Capacity))
                return false;
            grantPrefab = request.Op == 1 ? request.PrefabIndex : slot.Unit;
            return true;
        }
    }
}
