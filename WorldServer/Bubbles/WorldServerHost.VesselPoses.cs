using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private enum VesselPoseSource : byte { None, Far, Checkpoint, Final }
        [Flags]
        private enum VesselPosePart : byte { None = 0, Motion = 1, Details = 2 }

        // Runtime only. Tick is comparable within this vessel, layout, and
        // producer, not with the database's simulation-tick counter or with a
        // newly elected producer's clock. Membership-only epochs do not reset it.
        private struct VesselPoseHead
        {
            public Guid VesselId;
            public uint Generation, Producer;
            public long MotionTick, DetailsTick;
            public VesselPoseSource MotionSource, DetailsSource;

            public VesselPosePart Select(long tick, VesselPoseSource source)
            {
                if (tick < 0L || Producer == 0u) return VesselPosePart.None;
                VesselPosePart parts = VesselPosePart.None;
                if (Wins(tick, source, MotionTick, MotionSource)) parts |= VesselPosePart.Motion;
                if (source != VesselPoseSource.Far && Wins(tick, source, DetailsTick, DetailsSource))
                    parts |= VesselPosePart.Details;
                return parts;
            }

            private static bool Wins(long tick, VesselPoseSource source, long priorTick, VesselPoseSource prior)
            {
                // Older clients may emit 0 (unstamped). Preserve best-effort
                // behavior until there is a comparable sample, never after it.
                // A fresh freeze may re-offer a final at the same clock tick.
                // Its transfer ID and canonical view are checked separately.
                return prior == VesselPoseSource.None || tick > priorTick ||
                    tick == priorTick && (tick == 0L || source > prior || source == VesselPoseSource.Final);
            }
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

        // Call only after wire, scope and generation validation. The reliable
        // checkpoint can advance rig details behind a newer Far pose, but its
        // angular velocity cannot be paired with that newer position.
        private VesselPosePart ApplyVesselPoseSample(VesselRecord vessel, uint producer, long tick, VesselPoseSource source,
            Vector3 position, Quaternion rotation, Vector3 linearVelocity, Vector3? angularVelocity)
        {
            VesselPoseHead head = GetVesselPoseHead(vessel, producer);
            VesselPosePart parts = head.Select(tick, source);
            if ((parts & VesselPosePart.Motion) != 0)
            {
                head.MotionTick = tick;
                head.MotionSource = source;
                vessel.RealPos = position;
                vessel.Rot = rotation;
                vessel.LinearVel = linearVelocity;
                if (angularVelocity.HasValue) vessel.AngularVel = angularVelocity.Value;
                UpdateStarterHarbourLeftFlag(vessel);
                UpdateAboardRoutingForVessel(vessel);
            }
            if ((parts & VesselPosePart.Details) != 0)
            {
                head.DetailsTick = tick;
                head.DetailsSource = source;
                vessel.LastCheckpointTick = tick; // Existing checkpoint field; not a pose fence.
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
