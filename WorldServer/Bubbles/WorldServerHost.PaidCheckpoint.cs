using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Run-local projection index, not a financial ledger. Only a canonical
        // paid publication/recovery may install a marker. Until T2's durable
        // adapter and the matching client are active the index remains empty.
        private readonly Dictionary<Guid, PaidVesselReadiness> _paidMaterializations = new Dictionary<Guid, PaidVesselReadiness>();

        internal bool TryFenceCommittedPaidVessel(PaidVesselServiceMarker marker, out PaidVesselReadiness fence)
        {
            fence = null;
            if (!RequiresScopedAuthorityV1 || !marker.IsValid || marker.WorldEpoch != Database.WorldEpoch ||
                !Database.Vessels.TryGetValue(marker.Vessel, out var vessel) || vessel.Generation != marker.Generation) return false;
            if (_paidMaterializations.TryGetValue(marker.Vessel, out var prior))
            {
                if (prior.Marker.Same(marker)) { fence = prior; return true; }
                if (prior.Stage != PaidVesselStage.ReadyForService || marker.Generation <= prior.Marker.Generation ||
                    marker.PaidOp <= prior.Marker.PaidOp || marker.MaterializationRevision <= prior.Marker.MaterializationRevision)
                    return false;
            }
            fence = new PaidVesselReadiness(marker, _scopedRunId);
            _paidMaterializations[marker.Vessel] = fence;
            return true;
        }

        // Separate from ScopedLeaseStillOwns: a live transport holder stays a
        // candidate during a body replacement, but cannot publish generic data.
        private bool BlocksPaidVesselWriter(ushort boat) => _paidMaterializations.Count != 0 &&
            Database.TryGetVesselByBoatIndex(boat, out var vessel) && _paidMaterializations.TryGetValue(vessel.VesselId, out var fence) &&
            (vessel.Generation != fence.Marker.Generation || !_scopedLeases.TryGetValue(boat, out var lease) || !fence.IsReadyFor(fence.Marker, lease));

        private bool BlocksPaidFinalSource(VesselRecord vessel, ScopedLease source) =>
            _paidMaterializations.TryGetValue(vessel.VesselId, out var fence) &&
            (vessel.Generation != fence.Marker.Generation || !fence.IsReadyFor(fence.Marker, source));

        private bool BlocksPaidFinal(VesselRecord vessel, VesselHandoverSnapshotMsg snap, uint producer)
        {
            if (!_paidMaterializations.ContainsKey(vessel.VesselId)) return false;
            return !Handovers.TryGetActive(vessel.BoatIndex, out var move) || move.HandoverId != snap.HandoverId ||
                !move.ScopedContinuingSource.HasValue || BlocksPaidFinalSource(vessel, move.ScopedContinuingSource.Value) ||
                !_sessionsByNetId.TryGetValue(producer, out var sender) || !sender.ScopedJoin.Equals(move.ScopedContinuingSource.Value.Holder);
        }

        // The constructor is deliberately private. A near/far pose, parsed stamp,
        // heartbeat, Final, or datagram receipt cannot construct this proof. V1
        // does not register a receiver until the atomic storage and wire are ready.
        internal sealed class PaidCheckpointApplied
        {
            internal readonly PaidVesselReadiness Owner;
            internal readonly ScopedLease Route;
            internal readonly Guid Token;
            internal readonly long Tick;

            private PaidCheckpointApplied(PaidVesselReadiness owner, ScopedLease route, Guid token, long tick)
            { Owner = owner; Route = route; Token = token; Tick = tick; }

            // Shares the normal authoritative checkpoint writer, not the pose stamp
            // parser. Only the single named vessel may be written by a provisional
            // candidate. The caller must sequence grants separately after this returns.
            internal static bool TryAccept(WorldServerHost host, PaidVesselReadiness owner, WorldClientSession sender,
                ScopedLease route, Guid token, ulong currentComponentRevision, byte channel, DeliveryMethod delivery, BubbleCheckpointMsg cp)
            {
                if (host == null || cp?.Vessels?.Length != 1 || cp.SettledItems?.Length != 0 ||
                    cp.BubbleId != route.Bubble || cp.BubbleEpoch != route.Epoch ||
                    !host.TryGetPaidCandidate(owner, sender, route, channel, delivery, out var vessel, out var bubble, out var pending))
                    return false;
                var dto = cp.Vessels[0];
                if (!ValidVesselCheckpointValues(dto) ||
                    !owner.MayAcceptCheckpoint(route, token, cp.Tick, vessel, currentComponentRevision, dto))
                    return false;

                // The old head may have the same NetId but belongs to an earlier
                // transfer and producer clock. Check everything on a fresh head
                // without mutating the old one until the valid first candidate write.
                var head = pending != null ? new VesselPoseHead { Producer = sender.NetId } : host.GetVesselPoseHead(vessel, sender.NetId);
                if (!head.CanAdvanceMotion(cp.Tick) || !head.CanAdvanceDetails(cp.Tick, VesselPoseSource.Checkpoint))
                    return false;
                if (pending != null) host.ResetVesselPoseHead(route.Boat);
                var applied = host.ApplyCheckpointVessel(vessel, sender.NetId, cp.Tick, dto);
                const VesselPosePart required = VesselPosePart.Motion | VesselPosePart.Details;
                if ((applied & required) != required) return false;
                if (pending != null)
                {
                    // We already verified the exact pre-application snapshot
                    // basis. Ordinary Ready would now quite correctly reject
                    // that old basis if re-used after this advancing checkpoint.
                    if (!host.Handovers.CommitScoped(sender.NetId, route))
                        throw new InvalidOperationException("Paid candidate changed within the checkpoint writer.");
                    host._scopedLeases[route.Boat] = route;
                    // Do not reset the producer head: this checkpoint is its
                    // first accepted sample. Replay must not advance it twice.
                    host.AwaitScopedBeltPose(route, pending, bubble, vessel);
                }
                return owner.ObserveCheckpoint(new PaidCheckpointApplied(owner, route, token, cp.Tick));
            }
        }

        internal bool ReceivePaidBodyApplied(PaidVesselReadiness owner, WorldClientSession sender, ScopedLease route, Guid token,
            ulong paidOp, PaidVesselBodyCut actualBody, ulong currentComponentRevision, byte channel, DeliveryMethod delivery)
        {
            return TryGetPaidCandidate(owner, sender, route, channel, delivery, out var vessel, out _, out _) &&
                actualBody != null && actualBody.Matches(currentComponentRevision, vessel.HullColors, vessel.HullDamage, vessel.WaterLevel) &&
                owner.BodyApplied(route, token, paidOp, actualBody);
        }

        private bool TryGetPaidCandidate(PaidVesselReadiness owner, WorldClientSession sender, ScopedLease route, byte channel,
            DeliveryMethod delivery, out VesselRecord vessel, out ActiveBubble bubble, out PendingHandover pending)
        {
            vessel = null; bubble = null; pending = null;
            if (owner == null || sender == null || !_paidMaterializations.TryGetValue(route.Vessel, out var tracked) || !ReferenceEquals(tracked, owner) ||
                channel != PeerExt.InteractiveChannel || delivery != DeliveryMethod.ReliableOrdered ||
                !RequiresScopedAuthorityV1 || IsPaused || IsDraining || _offlineMaintenanceMode ||
                sender.Stage != PeerJoinStage.Playing || !sender.ScopedGrantSent || sender.NetId == 0 ||
                !_sessionsById.TryGetValue(sender.SessionId, out var actual) || !ReferenceEquals(actual, sender) ||
                !sender.ScopedJoin.Equals(route.Holder) || Database.WorldEpoch != owner.Marker.WorldEpoch ||
                !sender.Routing.IsBubbleLeader || sender.Routing.BubbleId != route.Bubble || sender.Routing.BubbleEpoch != route.Epoch ||
                (NativeLampSocketRuntime && !HasAppliedNativeLampScope(sender)) ||
                !Clusterer.CurrentBubbles.TryGetValue(route.Bubble, out bubble) || bubble.BubbleEpoch != route.Epoch ||
                bubble.LeaderNetId != sender.NetId || !bubble.SimulatedBoatIndices.Contains(route.Boat) ||
                !Database.TryGetVesselByBoatIndex(route.Boat, out vessel) || vessel.IsStored ||
                vessel.VesselId != route.Vessel || vessel.Generation != route.Generation ||
                vessel.SimState != VesselSimState.Simulated || vessel.AssignedBubbleId != route.Bubble)
                return false;
            long now = CurrentLogicMs();
            if (now < vessel.SuppressPoseUpdatesUntilLogicMs) return false;
            if (!Handovers.TryGetActive(route.Boat, out pending))
                return _scopedLeases.TryGetValue(route.Boat, out var current) && current.Equals(route);
            // Paid reacquisition installs the current server cut, not an
            // uncommitted predecessor Final to be reapplied after verification.
            return pending.Stage == HandoverStage.FailedOver && !pending.ScopedRetired && pending.NewLeaderNetId == sender.NetId &&
                pending.NewEpoch == route.Epoch && pending.HandoverId == route.Transfer && pending.ScopedOffer.HasValue &&
                pending.ScopedOffer.Value.Equals(route) && now >= pending.SnapshotAtMs &&
                now - pending.SnapshotAtMs < HandoverCoordinator.ScopedPrepareTimeoutMs &&
                route.MatchesSnapshot(pending.OfferedSnapshot) && ScopedVesselBasisUnchanged(pending, vessel);
        }

        private static bool ValidVesselCheckpointValues(VesselCheckpointDto dto) =>
            dto != null && dto.Anchor != null && dto.Damage != null && IsReasonablePos(dto.RealPos) &&
            IsFinite(dto.Rot) && IsFinite(dto.LinearVel) && IsFinite(dto.AngularVel) && IsFinite(dto.RudderInput) &&
            IsFinite(dto.Anchor.CurrentLength) && IsFinite(dto.Damage.HullDamage) && IsFinite(dto.Damage.WaterLevel) &&
            IsFinite(dto.Damage.Oakum) && (dto.RopeLengths == null || dto.RopeLengths.Length <= VesselCheckpointDto.MaxRopes) &&
            (dto.Moorings == null || (dto.Moorings.Length <= VesselCheckpointDto.MaxMoorings && !Array.Exists(dto.Moorings, m => m == null))) &&
            AreFloatsFinite(dto.RopeLengths) && AreMooringsFinite(dto.Moorings);

        private VesselPosePart ApplyCheckpointVessel(VesselRecord vr, uint producer, long tick, VesselCheckpointDto dto)
        {
            VesselPosePart applied = ApplyVesselPoseSample(vr, producer, tick, VesselPoseSource.Checkpoint,
                dto.RealPos, dto.Rot, dto.LinearVel, dto.AngularVel);
            if ((applied & VesselPosePart.Details) == 0) return applied;
            if ((!vr.HasCustomRig && vr.PartLayout.Length == 0) || dto.Generation == vr.Generation)
                vr.RopeLengths = (float[])(dto.RopeLengths ?? Array.Empty<float>()).Clone();
            vr.RudderInput = dto.RudderInput;
            vr.WheelLocked = dto.WheelLocked;
            vr.AnchorSet = dto.Anchor.Set;
            vr.AnchorHeld = dto.Anchor.Held;
            vr.AnchorLength = dto.Anchor.CurrentLength;
            vr.HullDamage = dto.Damage.HullDamage;
            vr.WaterLevel = dto.Damage.WaterLevel;
            vr.Oakum = CaulkOakumObservation(vr, producer, tick, dto.Damage.Oakum);
            vr.Moorings.Clear();
            vr.Moorings.AddRange(FilterStoredMoorings(dto.Moorings));
            if (vr.NeedsInitialDockMooring && (vr.Moorings.Count > 0 || dto.Anchor.Set || vr.LinearVel.sqrMagnitude > 1.0f))
                vr.NeedsInitialDockMooring = false;
            return applied;
        }
    }
}
