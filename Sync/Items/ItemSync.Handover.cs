using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private bool IsLooseHandoverItem(ItemEntry entry, Transform boat)
        {
            if (entry == null || entry.InstanceId <= 0 || BlocksNativeLampLegacyItem(entry.InstanceId) || entry.PendingDrop || entry.PendingDropHandover)
                return false;
            ShipItem item = entry.Item;
            return item != null && item.currentActualBoat == boat && item.gameObject.activeInHierarchy &&
                   !item.nailed && !LocalHand(item) && !_localHeld.ContainsKey(item) &&
                   !_hiddenVisuals.ContainsKey(item) && !IsOperationCreated(item) && CanEnterPendingDynamic(item);
        }

        // Match checkpoint/manifest coordinates: item pose in saveable body space, not hull
        // space. Proxy velocities are kept in walk-collider space, local to the same deck.
        internal DeckItemPoseDto[] CaptureHandoverDeckItems(Transform boat)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return Array.Empty<DeckItemPoseDto>();
            var poses = new List<DeckItemPoseDto>();
            Quaternion inverse = Quaternion.Inverse(body.rotation);
            for (int i = 0; i < _items.Count && poses.Count < VesselHandoverSnapshotMsg.MaxLiveItems; i++)
            {
                ItemEntry entry = _items[i];
                if (!IsLooseHandoverItem(entry, boat) ||
                    !_byInstanceId.TryGetValue(entry.InstanceId, out ItemEntry current) || current != entry) continue;
                ShipItem item = entry.Item;
                var proxy = item.GetItemRigidbody();
                var rb = proxy != null ? proxy.GetBody() : null;
                Transform frame = item.currentWalkCol != null ? item.currentWalkCol : body;
                bool moving = rb != null && !rb.isKinematic && !rb.IsSleeping();
                poses.Add(new DeckItemPoseDto
                {
                    ItemId = (uint)entry.InstanceId,
                    PrefabIndex = entry.PrefabIndex,
                    ItemRevision = GetTrackedRevision(entry.InstanceId),
                    LocalPos = body.InverseTransformPoint(item.transform.position),
                    LocalRot = WorldPortCatalog.NormalizeOrIdentity(inverse * item.transform.rotation),
                    LinearVel = moving ? frame.InverseTransformDirection(rb.velocity) : Vector3.zero,
                    AngularVel = moving ? frame.InverseTransformDirection(rb.angularVelocity) : Vector3.zero,
                });
            }
            return poses.ToArray();
        }

        private uint ConfirmedHandoverRevision(int id)
        {
            // Previous local authoring and peer manifests can advance the visual
            // revision without advancing the server ledger. A negotiated
            // canonical handover must not skip the right pose for such an ID.
            if (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsDeckHandoverFence != true)
                return GetTrackedRevision(id);
            // ClientItemLedger also records peer snapshots for pruning; it is not
            // a trusted revision source here. This map is fed by server restores,
            // bootstrap and the server vessel manifest only.
            _seededServerRevisions.TryGetValue(id, out uint confirmed);
            return Math.Max(1u, confirmed);
        }

        internal bool ReconcileHandoverDeck(ushort index, Transform boat, ItemManifestDto[] deck,
            out Dictionary<uint, ItemManifestDto> reconciled)
        {
            reconciled = null;
            if (deck == null || !_baselineReady || BoatSync.ResolveSaveableBody(boat) == null) return false;
            var rows = new Dictionary<uint, ItemManifestDto>(deck.Length);
            foreach (var row in deck)
            {
                if (row == null || row.ItemId == 0 || row.ItemId > int.MaxValue || rows.ContainsKey(row.ItemId))
                    return false;
                rows.Add(row.ItemId, row);
            }
            ReconcileColdWakeupDeckItems(index, boat, deck, handoverRestore: true);
            foreach (var row in deck)
            {
                int id = (int)row.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > row.ItemRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var item) || item?.Item == null ||
                    item.PrefabIndex != row.PrefabIndex || item.Item.currentActualBoat != boat ||
                    item.Item.transform.parent != boat ||
                    item.Item.GetItemRigidbody()?.GetBody() == null) return false;
            }
            reconciled = rows;
            return true;
        }

        internal bool HandoverDeckReady(Transform boat, DeckItemPoseDto[] poses,
            Dictionary<uint, ItemManifestDto> reconciled)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null || reconciled == null) return false;
            RefreshItems(force: true);
            foreach (var pose in poses)
            {
                if (pose == null || pose.ItemId == 0 || pose.ItemId > int.MaxValue) continue;
                int id = (int)pose.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > pose.ItemRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var entry)) return false;
                if (CanApplyDeckPose(entry, pose)) continue;
                if (!reconciled.TryGetValue(pose.ItemId, out var row) || !pose.RepeatsStationaryDeckRow(row) ||
                    !MatchesBoundDeckAttachment(entry, boat, body, row)) return false;
            }
            return true;
        }

        // Headless fallback does not always know the native attachment bit (notably
        // after a reload). A matching static replica is already projected by the
        // verified manifest; it must NOT become a loose body just to pass takeover.
        private bool MatchesBoundDeckAttachment(ItemEntry entry, Transform boat, Transform body, ItemManifestDto row)
        {
            var item = entry?.Item;
            if (item == null || entry.PrefabIndex != row.PrefabIndex || entry.Revision != row.ItemRevision ||
                !item.gameObject.activeInHierarchy || item.currentActualBoat != boat || item.transform.parent != boat ||
                item.nailed || item.held != null || LocalHand(item) || entry.HolderNetId != 0 || entry.InventorySlot >= 0 ||
                entry.PendingDrop || entry.PendingDropHandover || entry.NativeContainerReplica ||
                _localHeld.ContainsKey(item) || _hiddenVisuals.ContainsKey(item) || _destroyingItems.Contains(item) ||
                IsOperationCreated(item) || InPersonalInventory(item) || CrateIdOf(entry) != 0 ||
                CargoPortOf(item) >= 0 || ItemComponents.InStove(item)) return false;
            var proxy = item.itemRigidbodyC;
            if (proxy == null || proxy.GetBody() == null || !proxy.attached || proxy.inStove ||
                proxy.GetCurrentInventorySlot() != null || proxy.GetCurrentBox() != null) return false;
            return DedicatedItemPolicy.WallProxyAligned(
                (body.InverseTransformPoint(item.transform.position) - row.LocalPos).sqrMagnitude,
                Quaternion.Dot(Quaternion.Inverse(body.rotation) * item.transform.rotation,
                    WorldPortCatalog.NormalizeOrIdentity(row.LocalRot)));
        }

        private bool CanApplyDeckPose(ItemEntry entry, DeckItemPoseDto pose) =>
            entry?.Item != null && entry.PrefabIndex == pose.PrefabIndex &&
            entry.Item.gameObject.activeInHierarchy && !entry.Item.nailed &&
            !LocalHand(entry.Item) && !_localHeld.ContainsKey(entry.Item) &&
            !_hiddenVisuals.ContainsKey(entry.Item) && !IsOperationCreated(entry.Item) &&
            CanEnterPendingDynamic(entry.Item) && entry.Item.GetItemRigidbody()?.GetBody() != null;

        // LiveItems is a sparse pose overlay, NOT a manifest. Never spawn, delete,
        // alter ownership or release a proxy solely because a handover mentions it.
        internal bool ApplyHandoverDeckItems(Transform boat, DeckItemPoseDto[] poses, bool restoreVelocity = false)
        {
            if (poses == null || poses.Length == 0) return true;
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return false;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                foreach (var pose in poses)
                {
                    if (pose == null || pose.ItemId == 0 || pose.ItemId > int.MaxValue ||
                        !_byInstanceId.TryGetValue((int)pose.ItemId, out ItemEntry entry) ||
                        !CanApplyDeckPose(entry, pose) ||
                        ConfirmedHandoverRevision(entry.InstanceId) > pose.ItemRevision) continue;
                    ShipItem item = entry.Item;
                    if (!restoreVelocity)
                    {
                        SetPuppet(entry, true);
                        // The server validated this exact ID against the authoritative deck.
                        // Restore its support before writing the body-local pose; a late
                        // native parent can still point to shore or a previous hull.
                        EnsureBoatParentState(item, BoatLocator.IndexOf(boat));
                        if (item.currentActualBoat != boat || item.transform.parent != boat ||
                            item.currentWalkCol == null) return false;
                        ResetItemPose(entry);
                        item.transform.SetPositionAndRotation(body.TransformPoint(pose.LocalPos),
                            body.rotation * WorldPortCatalog.NormalizeOrIdentity(pose.LocalRot));
                        entry.Revision = pose.ItemRevision;
                        entry.Gate.Clear();
                        entry.LastSemantic = null;
                        entry.HaveLast = entry.HasHostSentPose = false;
                    }
                    var proxy = item.GetItemRigidbody();
                    if (proxy == null) continue;
                    ComputeProxyPoseForItem(item, out Vector3 pos, out Quaternion rot);
                    proxy.transform.SetPositionAndRotation(pos, rot);
                    var rb = proxy.GetBody();
                    if (!restoreVelocity || rb == null || rb.isKinematic) continue;
                    Transform frame = item.currentWalkCol != null ? item.currentWalkCol : body;
                    rb.velocity = Vector3.ClampMagnitude(frame.TransformDirection(pose.LinearVel), MaxDropSpeed);
                    rb.angularVelocity = Vector3.ClampMagnitude(frame.TransformDirection(pose.AngularVel), rb.maxAngularVelocity);
                }
            }
            return true;
        }

        internal void ReleaseHandoverDeckItems(Transform boat, DeckItemPoseDto[] poses)
        {
            if (boat == null) return;
            foreach (var entry in _items)
            {
                var item = entry.Item;
                if (item == null || item.currentActualBoat != boat || LocalHand(item) || entry.HolderNetId != 0 ||
                    PreserveStoredItemOnPromotion(entry)) continue;
                // Restore native interaction only after commit. A wall-mounted
                // proxy stays kinematic: no transient drop or loose velocity.
                SetPuppet(item, false, preserveAttachment: true);
                entry.HasHostSentPose = false;
            }
            ApplyHandoverDeckItems(boat, poses, restoreVelocity: true);
            QueueDeferredManifest(null);
            InvalidateLooseCache();
        }

        internal bool BlockHandoverItemMessage(INetMessage message)
        {
            bool handover = HandoverManifestHeld();
            if (!handover && NativeLampSession?.UsesNativeLampSockets != true) return false;
            bool IsHeld(int id) => BlocksNativeLampLegacyItem(id) ||
                handover && _byInstanceId.TryGetValue(id, out var item) && DeckAuthorityHeld(item);
            bool StateHeld(ItemStateMsg item) => item != null &&
                (DeckAuthorityHeld(item.BoatIndex) || IsHeld(item.InstanceId) || IsHeld(item.CrateId));
            switch (message)
            {
                case ItemStateMsg state: return StateHeld(state);
                case SpawnObjectMsg spawn when spawn.Kind == (byte)NetObjKind.Item:
                    return DeckAuthorityHeld(spawn.BoatIndex) || IsHeld(spawn.InstanceId) || IsHeld(spawn.CrateId);
                case DespawnObjectMsg despawn when despawn.Kind == (byte)NetObjKind.Item:
                    return handover && despawn.InstanceId == 0 || IsHeld(despawn.InstanceId);
                case ItemExtraStateMsg extra: return IsHeld(extra.InstanceId);
                case ItemOperationResultMsg operation:
                    foreach (var state in operation.Changed) if (StateHeld(state)) return true;
                    foreach (var created in operation.Created) if (StateHeld(created.State)) return true;
                    foreach (int id in operation.Consumed) if (IsHeld(id)) return true;
                    return false;
                default: return false;
            }
        }

        internal bool DeckAuthorityHeld(ushort boatIndex) =>
            boatIndex != BoatLocator.NoBoat && SessionGateway.IsDedicatedActive &&
            SessionGateway.IsBubbleLeader(_net) && BoatSync.IsHandoverAwaitingSnapshot(boatIndex);

        private bool DeckAuthorityHeld(ItemEntry entry) => entry?.Item != null &&
            (DeckAuthorityHeld(entry.Item) || entry.RemotePose?.Frame == CoordFrame.Boat && DeckAuthorityHeld(entry.RemotePose.BoatIndex));

        internal bool DeckAuthorityHeld(ShipItem item)
        {
            if (item == null) return false;
            if (_pendingDedicatedBootstrapSpawns.Count != 0 && _byItem.TryGetValue(item, out var entry) &&
                PlacementPending(entry)) return true;
            if (!HandoverManifestHeld()) return false;
            var hull = item.currentActualBoat != null ? item.currentActualBoat : ParentBoat(item.transform);
            return hull != null && DeckAuthorityHeld(BoatLocator.IndexOf(hull));
        }

        private bool HandoverManifestHeld()
        {
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            return SessionGateway.IsDedicatedActive && SessionGateway.IsBubbleLeader(_net) && dedicated != null &&
                (dedicated.Bubbles.HasPendingVesselHandover || dedicated.Handovers.HasPendingVesselHandover);
        }
    }
}
