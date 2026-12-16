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
            if (entry == null || entry.InstanceId <= 0 || entry.PendingDrop || entry.PendingDropHandover)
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

        // LiveItems is a sparse pose overlay, NOT a manifest. Never spawn, delete, change
        // ownership or unfreeze a proxy solely because a handover mentions an item.
        internal void ApplyHandoverDeckItems(Transform boat, DeckItemPoseDto[] poses)
        {
            if (boat == null || poses == null || poses.Length == 0) return;
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                foreach (var pose in poses)
                {
                    if (pose == null || pose.ItemId == 0 || pose.ItemId > int.MaxValue ||
                        !_byInstanceId.TryGetValue((int)pose.ItemId, out ItemEntry entry) ||
                        !IsLooseHandoverItem(entry, boat) || entry.PrefabIndex != pose.PrefabIndex ||
                        GetTrackedRevision(entry.InstanceId) > pose.ItemRevision) continue;
                    ShipItem item = entry.Item;
                    item.transform.SetPositionAndRotation(body.TransformPoint(pose.LocalPos),
                        body.rotation * WorldPortCatalog.NormalizeOrIdentity(pose.LocalRot));
                    entry.Revision = pose.ItemRevision;
                    entry.HaveLast = entry.HasHostSentPose = false;
                    var proxy = item.GetItemRigidbody();
                    if (proxy == null) continue;
                    ComputeProxyPoseForItem(item, out Vector3 pos, out Quaternion rot);
                    proxy.transform.SetPositionAndRotation(pos, rot);
                    var rb = proxy.GetBody();
                    if (rb == null || rb.isKinematic) continue;
                    Transform frame = item.currentWalkCol != null ? item.currentWalkCol : body;
                    rb.velocity = Vector3.ClampMagnitude(frame.TransformDirection(pose.LinearVel), MaxDropSpeed);
                    rb.angularVelocity = Vector3.ClampMagnitude(frame.TransformDirection(pose.AngularVel), rb.maxAngularVelocity);
                }
            }
        }
    }
}
