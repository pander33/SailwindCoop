using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One typed mark for the existing item row. No second stored position or
    // collider/instance identifier. The row owns its body-local coordinates;
    // this mark says how they were witnessed on this exact hull layout.
    internal readonly struct NativeWallMountMark
    {
        internal readonly NativeWallFrame Frame;
        internal readonly Guid Vessel;
        internal readonly uint Generation, Item, MountedLifecycle;
        internal readonly int Prefab, HullPrefab;
        internal readonly ushort Boat;

        internal NativeWallMountMark(NativeWallFrame frame, Guid vessel, uint generation, uint item, int prefab,
            uint mountedLifecycle, ushort boat, int hullPrefab)
        {
            Frame = frame; Vessel = vessel; Generation = generation; Item = item; Prefab = prefab;
            MountedLifecycle = mountedLifecycle; Boat = boat; HullPrefab = hullPrefab;
        }
    }

    internal readonly struct NativeWallHullPose
    {
        internal readonly Vector3 Position;
        internal readonly Quaternion Rotation;

        internal NativeWallHullPose(Vector3 position, Quaternion rotation) { Position = position; Rotation = rotation; }

        internal bool IsValid
        {
            get
            {
                float norm = Quaternion.Dot(Rotation, Rotation);
                return Position.sqrMagnitude < 1024f * 1024f && norm >= .999f && norm <= 1.001f;
            }
        }

        internal bool Matches(NativeWallHullPose other) =>
            (Position - other.Position).sqrMagnitude <= .000004f &&
            Math.Abs(Quaternion.Dot(WorldPortCatalog.NormalizeOrIdentity(Rotation),
                WorldPortCatalog.NormalizeOrIdentity(other.Rotation))) >= .99999f;
    }

    internal readonly struct NativeWallChange
    {
        internal readonly NativeWallAction Action;
        internal readonly NativeWallFrame Frame;
        internal readonly NativeWallBasis Basis;
        internal readonly NativeWallHullPose Pose;

        internal NativeWallChange(NativeWallAction action, NativeWallFrame frame, NativeWallBasis basis, NativeWallHullPose pose)
        { Action = action; Frame = frame; Basis = basis; Pose = pose; }
    }

    internal readonly struct NativeWallPlan
    {
        internal readonly ItemRecord Next;
        internal readonly NativeWallMountMark? NextMark;

        internal NativeWallPlan(ItemRecord next, NativeWallMountMark? nextMark) { Next = next; NextMark = nextMark; }
    }

    // The ingress verifies the lease and the native witness. Only validated
    // WAL replay may omit ephemeral peer presence after process restart.
    internal static class NativeWallPlacementPlanner
    {
        private const int MaxPlanningItems = 32768;

        // Supply currentMark from the validated canonical attachment section,
        // never from the actor's request or an untyped saved item pose.
        internal static bool TryPlan(WorldDatabase db, Guid verifiedActor, NativeWallBasis verifiedBasis,
            NativeWallChange change, NativeWallMountMark? currentMark, out NativeWallPlan plan) =>
            TryPlanCore(db, verifiedActor, verifiedBasis, change, currentMark, false, out plan);

        internal static bool TryReplay(WorldDatabase db, Guid actor, NativeWallChange change,
            NativeWallMountMark? currentMark, out NativeWallPlan plan) =>
            TryPlanCore(db, actor, change.Basis, change, currentMark, true, out plan);

        private static bool TryPlanCore(WorldDatabase db, Guid verifiedActor, NativeWallBasis verifiedBasis,
            NativeWallChange change, NativeWallMountMark? currentMark, bool replay, out NativeWallPlan plan)
        {
            plan = default;
            var basis = change.Basis;
            if (db == null || !db.IsDurableCommandWorld || db.Items.Count > MaxPlanningItems ||
                !basis.IsValid || !basis.Matches(verifiedBasis) || basis.World != db.WorldEpoch ||
                change.Frame != NativeWallFrame.VesselWalkColV1 || !change.Pose.IsValid ||
                (change.Action != NativeWallAction.Place && change.Action != NativeWallAction.Detach) ||
                !TryCurrentVessel(db, basis.Vessel, basis.Generation, out var vessel) ||
                vessel.BoatIndex != basis.Boat || (!replay && (vessel.AssignedBubbleId != basis.Bubble ||
                vessel.SimState != VesselSimState.Simulated)) ||
                verifiedActor == Guid.Empty || !db.Players.TryGetValue(verifiedActor, out var actor) || actor == null ||
                actor.PlayerId != verifiedActor || (!replay && (!actor.IsOnline || actor.CurrentNetId == 0 ||
                // Session routing (checked by the adapter) owns bubble
                // membership. PlayerRecord.CurrentBubbleId is not maintained.
                actor.SupportKind != SupportAnchorKind.Vessel || actor.SupportVesselId != basis.Vessel ||
                actor.SupportBoatIndex != basis.Boat)) ||
                !db.Items.TryGetValue((uint)basis.Item, out var item) || item == null ||
                item.ItemId != (uint)basis.Item || item.PrefabIndex != basis.Prefab || item.VesselId != basis.Vessel ||
                item.ItemRevision != basis.Revision || item.LifecycleRevision != basis.Lifecycle ||
                item.ItemRevision == uint.MaxValue || item.LifecycleRevision == uint.MaxValue ||
                !IsUnnestedNativeWallItem(item) || item.Nailed)
                return false;

            // Both the actor's single hand and the wall root's child graph must
            // remain consistent. Never orphan a live lamp/socket child by
            // treating a compound move as this one-row primitive.
            foreach (var other in db.Items.Values)
                if (other != null && other.ItemId != item.ItemId && other.Placement != ItemPlacementKind.Tombstone &&
                    (other.ParentItemId == item.ItemId ||
                     (other.Placement == ItemPlacementKind.PlayerHand && other.HolderPlayerId == verifiedActor)))
                    return false;

            Vector3 bodyPos;
            Quaternion bodyRot;
            bool placing = change.Action == NativeWallAction.Place;
            if (placing)
            {
                if (currentMark.HasValue || db.NativeLampSocketOwnership.WallCount >= NativeWallSnapshot.MaxActive ||
                    item.Placement != ItemPlacementKind.PlayerHand ||
                    item.HolderPlayerId != verifiedActor ||
                    !WorldPortCatalog.ConvertHullLocalToBodyLocal(vessel.PrefabIndex, change.Pose.Position,
                        change.Pose.Rotation, out bodyPos, out bodyRot) ||
                    !new NativeWallHullPose(bodyPos, bodyRot).IsValid)
                    return false;
            }
            else
            {
                if (!TryResolveMount(db, item.ItemId, currentMark, out var canonical) || !change.Pose.Matches(canonical))
                    return false;
                // Keep the accepted geometry, not a second placement proposal.
                bodyPos = item.LocalPos;
                bodyRot = item.LocalRot;
            }

            var next = item.Clone();
            next.Placement = placing ? ItemPlacementKind.Fixture : ItemPlacementKind.PlayerHand;
            next.HolderPlayerId = placing ? Guid.Empty : verifiedActor;
            next.LocalPos = bodyPos;
            next.LocalRot = bodyRot;
            next.LastConfirmedKind = SupportAnchorKind.Vessel;
            next.LastConfirmedVesselId = vessel.VesselId;
            next.LastConfirmedSceneKey = "";
            next.LastConfirmedPos = bodyPos;
            next.LastConfirmedRot = bodyRot;
            next.ItemRevision++;
            next.LifecycleRevision++;
            next.LastLoosePose = default;
            NativeWallMountMark? mark = placing ? new NativeWallMountMark(change.Frame, vessel.VesselId,
                vessel.Generation, next.ItemId, next.PrefabIndex, next.LifecycleRevision, vessel.BoatIndex,
                vessel.PrefabIndex) : (NativeWallMountMark?)null;
            next.NativeWall = mark;
            next.NativeSocketReleaseRevision = placing ? 0u : next.ItemRevision;
            plan = new NativeWallPlan(next, mark);
            return true;
        }

        // Cold/warm projection can read an exact future mark even while its
        // vessel is parked, but must wait for compatible native geometry to
        // realize it. A generic deck or fixture row can never acquire a mark here.
        internal static bool TryResolveMount(WorldDatabase db, uint itemId, NativeWallMountMark? mark,
            out NativeWallHullPose pose)
        {
            pose = default;
            if (db == null || !db.IsDurableCommandWorld || itemId == 0 || !mark.HasValue) return false;
            var anchor = mark.Value;
            if (anchor.Frame != NativeWallFrame.VesselWalkColV1 || anchor.Item != itemId || anchor.MountedLifecycle == 0 ||
                !TryCurrentVessel(db, anchor.Vessel, anchor.Generation, out var vessel) ||
                anchor.Boat != vessel.BoatIndex || anchor.HullPrefab != vessel.PrefabIndex ||
                !db.Items.TryGetValue(itemId, out var item) || item == null || item.ItemId != itemId || item.PrefabIndex != anchor.Prefab ||
                item.ItemRevision == 0 || item.LifecycleRevision != anchor.MountedLifecycle ||
                item.Placement != ItemPlacementKind.Fixture || item.VesselId != anchor.Vessel ||
                item.HolderPlayerId != Guid.Empty || !IsUnnestedNativeWallItem(item) ||
                item.LastConfirmedKind != SupportAnchorKind.Vessel || item.LastConfirmedVesselId != anchor.Vessel ||
                !string.IsNullOrEmpty(item.LastConfirmedSceneKey))
                return false;
            var body = new NativeWallHullPose(item.LocalPos, item.LocalRot);
            var confirmed = new NativeWallHullPose(item.LastConfirmedPos, item.LastConfirmedRot);
            if (!body.IsValid || !confirmed.IsValid || !body.Matches(confirmed) ||
                !WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex, body.Position, body.Rotation,
                    out var localPosition, out var localRotation))
                return false;
            var resolved = new NativeWallHullPose(localPosition, localRotation);
            if (!resolved.IsValid) return false;
            pose = resolved;
            return true;
        }

        private static bool IsUnnestedNativeWallItem(ItemRecord item) =>
            NativeWallPrefabs.Supports(item.PrefabIndex) && item.IsSold && item.MissionIndex < 0 &&
            item.NativeSocket == NativeSocketKind.None && item.ParentItemId == 0 && item.SlotKey == 0 &&
            string.IsNullOrEmpty(item.SceneKey);

        private static bool TryCurrentVessel(WorldDatabase db, Guid id, uint generation, out VesselRecord vessel)
        {
            vessel = null;
            return id != Guid.Empty && generation != 0 &&
                db.Vessels.TryGetValue(id, out vessel) && vessel != null && vessel.VesselId == id &&
                vessel.Generation == generation && !vessel.IsStored && vessel.BoatIndex > 0 &&
                vessel.BoatIndex != ushort.MaxValue && db.TryGetVesselByBoatIndex(vessel.BoatIndex, out var byIndex) &&
                ReferenceEquals(vessel, byIndex);
        }
    }
}
