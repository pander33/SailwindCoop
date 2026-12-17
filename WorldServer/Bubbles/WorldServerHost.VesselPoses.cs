using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private enum VesselPoseSource : byte { Far, Checkpoint, Final }
        [Flags]
        private enum VesselPosePart : byte { None = 0, Motion = 1, Details = 2, Angular = 4 }

        // Runtime only. Tick is comparable within this vessel, layout, and
        // producer, not with the database's simulation-tick counter or with a
        // newly elected producer's clock. Membership-only epochs do not reset it.
        private struct VesselPoseHead
        {
            public Guid VesselId;
            public uint Generation, Producer;
            public long MotionTick, DetailsTick;
            public bool HasMotion, HasAngularAtMotionTick, HasDetails;

            // Older clients may emit 0 (unstamped). Preserve best-effort
            // behavior until there is a comparable sample, never after it.
            public bool CanAdvanceMotion(long tick) => tick >= 0L && Producer != 0u &&
                (!HasMotion || tick > MotionTick || tick == 0L && MotionTick == 0L);

            public bool IsSameMotionTick(long tick) => HasMotion && tick > 0L && MotionTick == tick;

            public bool CanAdvanceDetails(long tick, VesselPoseSource source) =>
                tick >= 0L && Producer != 0u && source != VesselPoseSource.Far &&
                (!HasDetails || tick > DetailsTick ||
                    tick == DetailsTick && (tick == 0L || source == VesselPoseSource.Final));
        }

        private readonly Dictionary<ushort, VesselPoseHead> _vesselPoseHeads =
            new Dictionary<ushort, VesselPoseHead>();

        private VesselPoseHead GetVesselPoseHead(VesselRecord vessel, uint producer)
        {
            if (_vesselPoseHeads.TryGetValue(vessel.BoatIndex, out VesselPoseHead head) &&
                head.VesselId == vessel.VesselId && head.Generation == vessel.Generation && head.Producer == producer)
                return head;
            return new VesselPoseHead { VesselId = vessel.VesselId, Generation = vessel.Generation, Producer = producer };
        }

        private void ResetVesselPoseHead(ushort boatIndex) => _vesselPoseHeads.Remove(boatIndex);

        // Compare values exactly, rather than Unity's approximate operators.
        // Negating all quaternion components represents the same rotation.
        private static bool MatchesVesselMotion(VesselRecord vessel, Vector3 position, Quaternion rotation, Vector3 linearVelocity) =>
            vessel.RealPos.Equals(position) && vessel.LinearVel.Equals(linearVelocity) &&
            (vessel.Rot.Equals(rotation) || vessel.Rot.Equals(new Quaternion(-rotation.x, -rotation.y, -rotation.z, -rotation.w)));

        private bool CanUseFinalVesselPose(VesselRecord vessel, uint producer, VesselHandoverSnapshotMsg snap)
        {
            VesselPoseHead head = GetVesselPoseHead(vessel, producer);
            return head.CanAdvanceMotion(snap.Tick) || head.IsSameMotionTick(snap.Tick) &&
                MatchesVesselMotion(vessel, snap.RealPos, snap.Rot, snap.LinearVel) &&
                (!head.HasAngularAtMotionTick || vessel.AngularVel.Equals(snap.AngularVel));
        }

        // Call only after wire, scope and generation validation. The reliable
        // checkpoint can advance rig details behind a newer Far pose, but its
        // angular velocity cannot be paired with that newer position.
        private VesselPosePart ApplyVesselPoseSample(VesselRecord vessel, uint producer, long tick, VesselPoseSource source,
            Vector3 position, Quaternion rotation, Vector3 linearVelocity, Vector3? angularVelocity)
        {
            VesselPoseHead head = GetVesselPoseHead(vessel, producer);
            VesselPosePart parts = VesselPosePart.None;
            if (head.CanAdvanceMotion(tick))
            {
                head.MotionTick = tick;
                head.HasMotion = true;
                head.HasAngularAtMotionTick = angularVelocity.HasValue;
                vessel.RealPos = position;
                vessel.Rot = rotation;
                vessel.LinearVel = linearVelocity;
                if (angularVelocity.HasValue) vessel.AngularVel = angularVelocity.Value;
                UpdateStarterHarbourLeftFlag(vessel);
                UpdateAboardRoutingForVessel(vessel);
                parts |= VesselPosePart.Motion;
            }
            else if (angularVelocity.HasValue && !head.HasAngularAtMotionTick && head.IsSameMotionTick(tick) &&
                MatchesVesselMotion(vessel, position, rotation, linearVelocity))
            {
                // The first stamped core wins. A matching richer sample can
                // complete it, but a conflicting one cannot change the core.
                vessel.AngularVel = angularVelocity.Value;
                head.HasAngularAtMotionTick = true;
                parts |= VesselPosePart.Angular;
            }
            if (head.CanAdvanceDetails(tick, source))
            {
                head.DetailsTick = tick;
                head.HasDetails = true;
                vessel.LastCheckpointTick = tick; // Existing checkpoint field; not a pose fence.
                parts |= VesselPosePart.Details;
            }
            if (parts != VesselPosePart.None) _vesselPoseHeads[vessel.BoatIndex] = head;
            return parts;
        }

        private void UpdateAboardRoutingForVessel(VesselRecord vessel)
        {
            foreach (var session in _sessionsById.Values)
            {
                if (session.Stage != PeerJoinStage.Playing ||
                    session.AboardBoatIndex != vessel.BoatIndex ||
                    session.PendingTeleportGuardUntilMs > 0L)
                    continue;
                Vector3 position = vessel.RealPos;
                if (session.PlayerId != Guid.Empty &&
                    Database.Players.TryGetValue(session.PlayerId, out var player) &&
                    player != null && player.SupportKind == SupportAnchorKind.Vessel &&
                    player.SupportBoatIndex == vessel.BoatIndex && IsFinite(player.SupportPos))
                {
                    Vector3 candidate = vessel.RealPos + vessel.Rot * player.SupportPos;
                    if (IsReasonablePos(candidate)) position = candidate;
                }
                if (IsReasonablePos(position)) session.Routing.RealPos = position;
            }
        }
    }
}
