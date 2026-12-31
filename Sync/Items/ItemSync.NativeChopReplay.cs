using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // The legacy request has no recipe tag. The stock 1.0.7 axe sends exactly one
        // consumed target, no changes or world effects, and only prefab 282 or 283.
        // RadRefinements 1.10's typed #71 knife operation does not take this path.
        private static bool IsNativeChop(ItemOperationRequestMsg msg) =>
            msg.WorldEffects == 0 && msg.Consumed.Length == 1 && msg.Changes.Length == 0 &&
            msg.Damage.Length == 0 && msg.Created.Length != 0 &&
            Array.TrueForAll(msg.Created, c => c?.State != null && (c.State.PrefabIndex == 282 || c.State.PrefabIndex == 283));

        private HashSet<ShipItem> _unpublishedNativeWood;
        private sealed class NativeWood
        {
            internal ShipItem Item;
            internal SaveablePrefab Save;
            internal int Id;
        }

        private bool CommitNativeChop(ItemOperationRequestMsg msg, List<CreatedItemState> created, List<int> consumed)
        {
            int id = msg.Consumed[0];
            if (_unpublishedNativeWood != null || !ItemOperationPatches.NativeChopRemovalBound ||
                !_byInstanceId.TryGetValue(id, out var source) || !CanRetireNativeChop(source, msg.Created.Length))
                return false;

            var localIds = new HashSet<int>();
            foreach (var creation in msg.Created)
            {
                var s = creation.State;
                if (creation.LocalId <= 0 || creation.LocalId == id || s.InstanceId != creation.LocalId ||
                    !localIds.Add(creation.LocalId) || !s.Sold || s.Nailed || s.HolderNetId != 0 ||
                    s.InventorySlot >= 0 || s.CargoPort >= 0 || s.CrateId != 0 || s.Details == null ||
                    s.Details.CookStoveId != 0 || s.Details.FuelStoveId != 0) return false;
            }

            var prefs = SaveLoadManager.instance?.GetCurrentPrefabs();
            if (prefs == null) return false;
            var priorIds = CachedLocalItemIds(failClosed: true);
            if (priorIds == null) return false;
            if (SaveablePrefab.existingInstanceIds != null) priorIds.UnionWith(SaveablePrefab.existingInstanceIds);
            // Do not call RefreshItems during preparation: that publishes mod registration
            // notifications and queues passive spawns. Re-entrant scene scans skip these clones.
            var finalIds = new HashSet<int>();
            _unpublishedNativeWood = new HashSet<ShipItem>();
            try
            {
                var rows = NativeChopReplay.TryCommit<NativeWood, CreatedItemState>(msg.Created.Length,
                    i => {
                        var item = CreateOperationItem(msg.Created[i].State, register: false);
                        if (item == null) return null;
                        _unpublishedNativeWood.Add(item);
                        return new NativeWood { Item = item };
                    },
                    (i,wood) => {
                        var row = msg.Created[i];
                        var s = row.State;
                        var item = wood.Item;
                        var save = wood.Save = item.GetComponent<SaveablePrefab>();
                        if (save == null || save.instanceId != 0 || prefs.Contains(save)) return null;
                        ApplyCreatedOperationState(item, s);
                        if (s.Frame == CoordFrame.Boat) EnsureBoatParentState(item, s.BoatIndex);
                        // A leader can have cached or server-owned identities absent from the native list.
                        int reserved = 0;
                        for (int n = 0; n < 32 && reserved == 0; n++)
                        {
                            int candidate = UnityEngine.Random.Range(1, int.MaxValue);
                            if (!priorIds.Contains(candidate) && !_byInstanceId.ContainsKey(candidate) && !_tombstones.Contains(candidate) &&
                                !KnownServerItem(candidate) && !_hostIds.Contains(candidate) &&
                                SaveablePrefab.existingInstanceIds?.Contains(candidate) != true) reserved = candidate;
                        }
                        if (reserved == 0) return null;
                        wood.Id = save.instanceId = reserved;
                        RegisterOperationItem(item, s);
                        if (save.instanceId != reserved || !HasStableIdentity(item, save) || !prefs.Contains(save) ||
                            SaveablePrefab.existingInstanceIds?.Contains(reserved) != true) return null;
                        var entry = NewItemEntry(item, reserved, s.PrefabIndex);
                        entry.Item = item;
                        var result = BuildState(entry, _clock.ServerTick);
                        if (result.Frame != s.Frame || (s.Frame == CoordFrame.Boat && result.BoatIndex != s.BoatIndex) ||
                            result.InstanceId != reserved || result.PrefabIndex != s.PrefabIndex) return null;
                        ZeroInactiveStateVelocity(entry, result);
                        return new CreatedItemState { LocalId = row.LocalId, State = result };
                    },
                    (wood,row) => HasStableIdentity(wood.Item, wood.Save) && wood.Save.instanceId == wood.Id &&
                        wood.Save.prefabIndex == row.State.PrefabIndex && prefs.Contains(wood.Save) &&
                        SaveablePrefab.existingInstanceIds?.Contains(wood.Id) == true && !_tombstones.Contains(wood.Id) && finalIds.Add(wood.Id),
                    () => CanRetireNativeChop(source, msg.Created.Length) && TryRetireNativeChop(source),
                    wood => DiscardNativeWood(wood, prefs, priorIds), LogNativeChopFault);
                if (rows == null) return false;
                _tombstones.Add(id);
                _destroyingItems.Add(source.Item);
                source.Disappearance = ItemDisappearance.NativeDestruction;
                consumed.Add(id); created.AddRange(rows);
                // Normal discovery after the correlated reply publishes complete native lifecycles.
                return true;
            }
            finally { _unpublishedNativeWood = null; }
        }

        private bool CanRetireNativeChop(ItemEntry source, int count)
        {
            if (!IsCurrentItemEntry(source) || _tombstones.Contains(source.InstanceId) || DeckAuthorityHeld(source) ||
                !_byItem.TryGetValue(source.Item, out var current) || !ReferenceEquals(current, source) ||
                source.Item.firewoodAmount != count) return false;
            var item = source.Item;
            var crate = item.GetComponent<CrateInventory>();
            return (crate == null || (crate.containedItems?.Count == 0 && item.amount <= 0f)) &&
                (!(item is ShipItemBottle) || item.health <= 0f) &&
                (!(item is ShipItemTea || item is ShipItemSalt || item is ShipItemOakum) || item.amount <= 0f);
        }

        private static void LogNativeChopFault(Exception e) =>
            Plugin.Logger?.LogWarning("[ItemSync] Native hatchet settlement: " + e.Message);

        private void DiscardNativeWood(NativeWood wood, List<SaveablePrefab> prefs, HashSet<int> priorIds)
        {
            var item = wood.Item;
            // A late callback may already have destroyed a provisional object, while its
            // managed save-list entry survives. Roll back the exact reference either way.
            int actualId = 0;
            if (!ReferenceEquals(wood.Save, null))
            {
                actualId = wood.Save.instanceId;
                // Only an exact list entry proves a callback registered this clone.
                if (prefs.RemoveAll(pref => ReferenceEquals(pref, wood.Save)) == 0) actualId = 0;
            }
            void ReleaseId(int id)
            {
                if (id > 0 && !priorIds.Contains(id) && !_byInstanceId.ContainsKey(id) &&
                    !_hostIds.Contains(id) && !KnownServerItem(id) &&
                    !prefs.Exists(pref => pref != null && pref.instanceId == id))
                    SaveablePrefab.existingInstanceIds?.Remove(id);
            }
            ReleaseId(wood.Id); // Registration might have appended the reservation before throwing.
            if (actualId != wood.Id) ReleaseId(actualId);
            if (item == null) return;
            _destroyingItems.Add(item); // Unity defers Destroy until the end of the frame.
            try
            {
                var boat = item.currentActualBoat;
                var body = item.itemRigidbodyC;
                if (boat != null && boat.parent != null && body != null)
                    boat.parent.GetComponent<BoatMass>()?.RemoveItem(body);
                ItemComponents.RemoveBindings(item);
            }
            finally { UnityEngine.Object.Destroy(item.gameObject); }
        }

        [ThreadStatic] private static ShipItem _nativeChopRetiring;
        [ThreadStatic] private static GameObject _nativeChopQueued;

        // Invoked at the entry of the qualified original native body, not by a prefix.
        // A preceding mod veto therefore cannot destroy a source or produce a success receipt.
        internal static bool BeginNativeChopRemoval(ShipItem item)
        {
            if (!ReferenceEquals(item, _nativeChopRetiring))
                return ItemOperationCapture.QueueLocalChopRemoval(item);
            if (!ReferenceEquals(_nativeChopQueued, null)) return true;
            var go = item.gameObject;
            UnityEngine.Object.Destroy(go);
            _nativeChopQueued = go;
            return true;
        }

        internal static void FinishNativeChopRemoval(UnityEngine.Object target)
        {
            if ((!ReferenceEquals(target, _nativeChopQueued) || ReferenceEquals(target, null)) &&
                !ItemOperationCapture.IsLocalChopQueued(target)) UnityEngine.Object.Destroy(target);
        }

        // Capture the exact native membership before the irreversible step. On an
        // interrupted original body, clean only this source, as for the receiver path.
        internal static bool TryPrepareLocalChopCleanup(ShipItem item, int id, out Action cleanup)
        {
            cleanup = null;
            var save = item.GetComponent<SaveablePrefab>();
            var prefs = SaveLoadManager.instance?.GetCurrentPrefabs();
            if (save == null || save.instanceId != id || prefs == null) return false;
            var boat = item.currentActualBoat;
            var body = item.itemRigidbodyC;
            var mass = boat != null && boat.parent != null ? boat.parent.GetComponent<BoatMass>() : null;
            cleanup = () => {
                prefs.RemoveAll(p => ReferenceEquals(p, save));
                if (!prefs.Exists(p => p != null && p.instanceId == id))
                    SaveablePrefab.existingInstanceIds?.Remove(id);
                // Native BoatMass.RemoveItem removes this exact reference from a list;
                // a second removal after successful native cleanup is harmless.
                if (mass != null && body != null) mass.RemoveItem(body);
            };
            return true;
        }

        private static bool TryRetireNativeChop(ItemEntry source)
        {
            if (!ReferenceEquals(_nativeChopRetiring, null)) return false;
            var item = source.Item;
            var save = item.GetComponent<SaveablePrefab>();
            var prefs = SaveLoadManager.instance?.GetCurrentPrefabs();
            if (save == null || prefs == null) return false;
            var boat = item.currentActualBoat;
            var body = item.itemRigidbodyC;
            var mass = boat != null && boat.parent != null ? boat.parent.GetComponent<BoatMass>() : null;
            bool registered = prefs.Exists(pref => ReferenceEquals(pref, save));
            _nativeChopRetiring = item;
            try
            {
                try { item.DestroyItem(); }
                catch (Exception ex) { LogNativeChopFault(ex); }
                if (ReferenceEquals(_nativeChopQueued, null))
                {
                    // A later repatch could omit our original-body marker. Never erase the
                    // products of a source that is already retired from the native save.
                    if (item != null && (!registered || prefs.Exists(pref => ReferenceEquals(pref, save)))) return false;
                    if (item != null) UnityEngine.Object.Destroy(item.gameObject);
                }
                // The exact source is already queued for destruction even if a cleanup or postfix threw.
                // Repeat only idempotent native save cleanup, never the player action.
                try
                {
                    prefs.RemoveAll(pref => ReferenceEquals(pref, save));
                    SaveablePrefab.existingInstanceIds?.Remove(source.InstanceId);
                    if (mass != null && body != null) mass.RemoveItem(body);
                }
                catch (Exception ex) { LogNativeChopFault(ex); }
                return true;
            }
            finally { _nativeChopRetiring = null; _nativeChopQueued = null; }
        }

        private static void ReplayNativeChopReceipt(byte[] retained)
        {
            var reader = new LiteNetLib.Utils.NetDataReader(retained);
            if ((MsgType)reader.GetByte() == MsgType.ItemOperationResult &&
                Protocol.ReadBody(MsgType.ItemOperationResult, reader) is ItemOperationResultMsg result)
                SessionGateway.Send(result, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }
    }
}
