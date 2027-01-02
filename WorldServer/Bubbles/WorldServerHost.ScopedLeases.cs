using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly Dictionary<ushort, ScopedLease> _scopedLeases = new Dictionary<ushort, ScopedLease>();
        // A grant admits the new producer. Member item requests have to wait for its
        // first stamped sample, otherwise they can reach a still-staged Unity body.
        private readonly Dictionary<ushort, ScopedLease> _deckAwaitingPose = new Dictionary<ushort, ScopedLease>();
        private HashSet<uint> _scopedYieldingNetIds;
        private static readonly long[] ScopedLeaseBackoffScheduleMs = { 30_000, 60_000, 120_000, 240_000, 300_000 };
        private const long ScopedPrepareRepeatLogIntervalMs = 300_000;

        private static long ScopedBackoffDurationMs(int consecutiveTimeouts)
        {
            int index = Math.Max(0, Math.Min(consecutiveTimeouts - 1, ScopedLeaseBackoffScheduleMs.Length - 1));
            return ScopedLeaseBackoffScheduleMs[index];
        }

        private bool ScopedLeaseStillOwns(VesselRecord vessel, ActiveBubble bubble)
        {
            if (vessel == null || !_scopedLeases.TryGetValue(vessel.BoatIndex, out var lease) ||
                lease.Vessel != vessel.VesselId || lease.Generation != vessel.Generation ||
                lease.Bubble != bubble.BubbleId || lease.Epoch != bubble.BubbleEpoch ||
                vessel.AssignedBubbleId != bubble.BubbleId || bubble.LeaderNetId == 0u ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var holder))
                return false;
            return ShipyardRigContinuity.CanSimulate(holder, vessel) && holder.Stage == PeerJoinStage.Playing && holder.ScopedGrantSent &&
                holder.Routing.IsBubbleLeader && holder.Routing.BubbleId == lease.Bubble &&
                holder.Routing.BubbleEpoch == lease.Epoch && holder.ScopedJoin.Equals(lease.Holder);
        }

        internal bool CanPublishScopedVessel(WorldClientSession s, ushort boat)
        {
            if (BlocksPaidVesselWriter(boat)) return false;
            if (!RequiresScopedAuthorityV1)
                return !Database.TryGetVesselByBoatIndex(boat, out var legacy) || ShipyardRigContinuity.CanSimulate(s, legacy);
            return s.ScopedGrantSent && !Handovers.HasActiveHandover(boat) &&
                Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out var bubble) &&
                bubble.LeaderNetId == s.NetId && bubble.SimulatedBoatIndices.Contains(boat) &&
                Database.TryGetVesselByBoatIndex(boat, out var v) && !v.IsStored && ScopedLeaseStillOwns(v, bubble);
        }

        private bool IsCurrentAnchorOrigin(WorldClientSession sender, ActiveBubble bubble, ArraySegment<byte> body)
        {
            var r = new NetDataReader(body.Array, body.Offset, body.Offset + body.Count);
            var anchor = (AnchorStateMsg)Protocol.ReadBody(MsgType.AnchorState, r);
            if (!r.EndOfData || anchor == null || !bubble.SimulatedBoatIndices.Contains(anchor.BoatIndex) ||
                !Database.TryGetVesselByBoatIndex(anchor.BoatIndex, out var vessel) || vessel.IsStored ||
                vessel.Generation != anchor.Generation || vessel.AssignedBubbleId != bubble.BubbleId ||
                Handovers.HasActiveHandover(anchor.BoatIndex) ||
                !CanPublishScopedVessel(sender, anchor.BoatIndex)) return false;
            return RequiresScopedAuthorityV1
                ? anchor.AuthorityTransfer != 0 && _scopedLeases.TryGetValue(anchor.BoatIndex, out var lease) &&
                    lease.Generation == anchor.Generation && lease.Transfer == anchor.AuthorityTransfer
                : anchor.AuthorityTransfer != 0 && anchor.AuthorityTransfer == bubble.BoatSetRevision;
        }

        private bool ScopedDeckAssignmentPending(ushort boat)
        {
            if (Handovers.HasActiveHandover(boat) || BlocksPaidVesselWriter(boat)) return true;
            return RequiresScopedAuthorityV1 && boat != 0 && boat != ushort.MaxValue &&
                Database.TryGetVesselByBoatIndex(boat, out var v) && v.AssignedBubbleId != 0u &&
                Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId, out var bubble) &&
                !ScopedLeaseStillOwns(v, bubble);
        }

        // Controls can resume on grant. Deck requests additionally need the first stamped pose.
        private bool DeckFenceActive(ushort boat) =>
            _deckAwaitingPose.ContainsKey(boat) || ScopedDeckAssignmentPending(boat);

        private bool ScopedMayRouteBoatMessage(WorldClientSession s, MsgType type, INetMessage msg)
        {
            if (msg is BoatStateMsg pose)
                return CanPublishScopedVessel(s, pose.BoatIndex);
            if (msg is IBoatLayoutMessage layout)
            {
                if (layout.LayoutBoat == 0 || layout.LayoutBoat == ushort.MaxValue)
                    return !MessageDirection.IsBubbleLeaderRequest(type) && type != MsgType.ControlState;
                if (!Database.TryGetVesselByBoatIndex(layout.LayoutBoat, out var vessel) || vessel.IsStored ||
                    vessel.Generation != layout.LayoutGeneration || vessel.AssignedBubbleId != s.Routing.BubbleId ||
                    !Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out var bubble) ||
                    bubble.BubbleEpoch != s.Routing.BubbleEpoch || !bubble.MemberNetIds.Contains(s.NetId) ||
                    !bubble.SimulatedBoatIndices.Contains(layout.LayoutBoat)) return false;
                bool dualRequest = type == MsgType.ControlEvent || type == MsgType.PumpStroke;
                return s.Routing.IsBubbleLeader ||
                    (MessageDirection.IsBubbleBroadcastState(type) && !dualRequest && !MessageDirection.IsBubbleLeaderRequest(type))
                    ? CanPublishScopedVessel(s, layout.LayoutBoat)
                    : !ScopedDeckAssignmentPending(layout.LayoutBoat);
            }
            if (msg is ItemRequestMsg item)
                return !DeckRequestFrozen(item);
            return true;
        }

        private bool DeckRequestFrozen(ItemRequestMsg item)
        {
            ushort boat = item.Frame == CoordFrame.Boat ? item.BoatIndex : (ushort)0;
            uint id = (uint)Math.Max(0, item.InstanceId), parent = (uint)Math.Max(0, item.CrateId);
            return IsDeckAuthorityPending(boat, id, parent) || (_deckAwaitingPose.Count != 0 &&
                (_deckAwaitingPose.ContainsKey(boat) || DeckItemAwaitingPose(id) || DeckItemAwaitingPose(parent)));
        }

        private bool DeckItemAwaitingPose(uint id)
        {
            // Same custody boundary as HasPendingDeckAnchor, including nested crates.
            for (int depth = 0; id != 0 && depth < 8; depth++)
            {
                if (!Database.Items.TryGetValue(id, out var item) || item == null ||
                    item.Placement == ItemPlacementKind.PlayerHand || item.Placement == ItemPlacementKind.PlayerBelt)
                    return false;
                if (item.ParentItemId == 0)
                    return (item.Placement == ItemPlacementKind.VesselDeck || item.Placement == ItemPlacementKind.Container ||
                        item.Placement == ItemPlacementKind.Fixture) &&
                        Database.Vessels.TryGetValue(item.VesselId, out var vessel) && _deckAwaitingPose.ContainsKey(vessel.BoatIndex);
                id = item.ParentItemId;
            }
            return false;
        }

        private bool MatchesScopedPoseOrigin(WorldClientSession s, ushort boat, ScopedPoseStamp stamp) =>
            _scopedLeases.TryGetValue(boat, out var lease) && stamp.Matches(lease) &&
            CanPublishScopedVessel(s, boat);

        private bool TryVerifyScopedPose(WorldClientSession s, MsgType type, ref ArraySegment<byte> payload)
        {
            if (!ScopedPoseStamp.TrySplit(payload, out var body, out var stamps)) return false;
            var reader = new NetDataReader(body.Array, body.Offset, body.Offset + body.Count);
            var decoded = Protocol.ReadBody(type, reader);
            if (!reader.EndOfData) return false;
            bool valid = decoded is BoatStateMsg near
                ? stamps.Length == 1 && MatchesScopedPoseOrigin(s, near.BoatIndex, stamps[0])
                : decoded is FarBoatStateMsg far
                    ? stamps.Length == 1 && far.Generation == stamps[0].Generation &&
                        MatchesScopedPoseOrigin(s, far.BoatIndex, stamps[0])
                    : decoded is BubbleCheckpointMsg cp && VerifyScopedCheckpoint(s, cp, stamps);
            if (!valid) return false;
            payload = body; // Server relays and old decoders only see the canonical body.
            // Open before replaying the belt sequence, which re-enters normal request routing.
            if (_deckAwaitingPose.Count != 0)
                foreach (var stamp in stamps)
                {
                    if (!_deckAwaitingPose.TryGetValue(stamp.Boat, out var waiting) ||
                        !_scopedLeases.TryGetValue(stamp.Boat, out var current) ||
                        !stamp.Matches(current) || current.Transfer != waiting.Transfer ||
                        !current.Holder.Equals(waiting.Holder) || current.Vessel != waiting.Vessel ||
                        current.Bubble != waiting.Bubble || current.Epoch != waiting.Epoch ||
                        !Clusterer.CurrentBubbles.TryGetValue(current.Bubble, out var bubble)) continue;
                    // A paid paint/repair can advance generation on this same authenticated transfer.
                    _deckAwaitingPose.Remove(stamp.Boat);
                    BroadcastDeckFenceState(bubble, stamp.Boat, current.Generation, fenced: false);
                }
            if (_scopedBeltAwaitingPose.Count != 0)
                foreach (var stamp in stamps) FlushScopedBeltAfterPose(stamp);
            if (_pendingPaidShipyardPose.Count != 0)
                foreach (var stamp in stamps) ObservePaidShipyardPose(stamp);
            return true;
        }

        private bool VerifyScopedCheckpoint(WorldClientSession s, BubbleCheckpointMsg cp, ScopedPoseStamp[] stamps)
        {
            if (!RequiresScopedAuthorityV1) return true;
            if (stamps == null || stamps.Length == 0 || cp.Vessels.Length != stamps.Length ||
                cp.BubbleId != s.Routing.BubbleId || cp.BubbleEpoch != s.Routing.BubbleEpoch) return false;
            var vessels = new HashSet<Guid>();
            for (int i = 0; i < stamps.Length; i++)
            {
                var v = cp.Vessels[i];
                if (v == null || v.Generation != stamps[i].Generation ||
                    !MatchesScopedPoseOrigin(s, v.BoatIndex, stamps[i]) ||
                    _scopedLeases[v.BoatIndex].Vessel != v.VesselId || !vessels.Add(v.VesselId))
                    return false;
            }

            foreach (var item in cp.SettledItems)
                if (item == null || !vessels.Contains(item.VesselId)) return false;
            return true;
        }

        private void ForgetScopedLease(ushort boat)
        {
            if (_scopedLeases.TryGetValue(boat, out var lost) && _paidMaterializations.TryGetValue(lost.Vessel, out var paid))
                paid.LostAuthoritativeRoute(lost);
            if (_scopedLeases.Remove(boat))
                RetireInvalidCaulkAdmissions(boat);
            _deckAwaitingPose.Remove(boat);
            _scopedBeltAwaitingPose.Remove(boat);
            _pendingPaidShipyardPose.Remove(boat);
        }

        private void InstallScopedLease(ScopedLease lease)
        {
            _scopedLeases[lease.Boat] = lease;
            // A successor can retain the same holder/bubble/epoch, including the
            // transfer itself when the shipyard advances generation.
            RetireInvalidCaulkAdmissions(lease.Boat);
        }

        private bool TryGetScopedFinalSource(ScopedLease witness, VesselRecord vessel, out WorldClientSession holder)
        {
            holder = null;
            return vessel != null && !vessel.IsStored && !BlocksPaidFinalSource(vessel, witness) && vessel.VesselId == witness.Vessel &&
                vessel.BoatIndex == witness.Boat && vessel.Generation == witness.Generation &&
                _sessionsById.TryGetValue(witness.Holder.Session, out holder) &&
                holder.Stage == PeerJoinStage.Playing && holder.ScopedGrantSent && holder.ScopedJoin.Equals(witness.Holder);
        }

        private void BeginScopedVesselHandover(VesselRecord vessel, ActiveBubble bubble, long nowMs, uint oldLeader,
            ScopedLease? continuingSource, ScopedLease? outgoingSource = null, bool isColdWakeup = false)
        {
            // Even a same-epoch reacquisition creates a different grant. A refit
            // authorized for the previous holder must not survive the transfer.
            // A paid candidate must install the last accepted canonical vessel/deck
            // cut. Do not request a Final from the holder whose cut was just retired.
            if (_paidMaterializations.ContainsKey(vessel.VesselId)) { oldLeader = 0u; continuingSource = outgoingSource = null; }
            InvalidateRefitLeasesForBoat(vessel.BoatIndex);
            var freeze = Handovers.BeginScopedHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
                bubble.BubbleEpoch, oldLeader, bubble.LeaderNetId, nowMs, continuingSource, outgoingSource, isColdWakeup);
            if (oldLeader != 0u && _sessionsByNetId.TryGetValue(oldLeader, out var previousHolder))
                _transport.SendToPeer(previousHolder.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, freeze);
        }

        private void AddScopedPendingTransition(ClusterStepResult step, ActiveBubble bubble)
        {
            if (step.Transitions.Exists(t => t.BubbleId == bubble.BubbleId)) return;
            step.Transitions.Add(new BubbleTransition
            {
                BubbleId = bubble.BubbleId,
                BubbleEpoch = bubble.BubbleEpoch,
                LeaderNetId = bubble.LeaderNetId,
                Reason = BubbleAssignReason.MemberChange,
                MemberNetIds = bubble.MemberNetIds.ToArray(),
                SimulatedBoatIndices = bubble.SimulatedBoatIndices.ToArray(),
            });
        }

        private bool SendScopedLeasePrepare(WorldClientSession s, VesselHandoverSnapshotMsg snapshot, long nowMs)
        {
            if (!Handovers.TryGetActive(snapshot.BoatIndex, out var pending) ||
                pending.NewLeaderNetId != s.NetId || !ReferenceEquals(snapshot, pending.OfferedSnapshot))
                return false;
            if (!s.ScopedGrantSent || s.Stage != PeerJoinStage.Playing ||
                pending.NewEpoch != s.Routing.BubbleEpoch || pending.NewBubbleId != s.Routing.BubbleId ||
                !Database.TryGetVesselByBoatIndex(snapshot.BoatIndex, out VesselRecord vessel) ||
                vessel.IsStored || vessel.VesselId != pending.VesselId || vessel.Generation != snapshot.Generation)
            {
                pending.LastPrepareDispatch = "route_or_state_mismatch";
                return false;
            }

            var lease = new ScopedLease(s.ScopedJoin, vessel.VesselId, vessel.BoatIndex, vessel.Generation,
                pending.NewBubbleId, pending.NewEpoch, pending.HandoverId, snapshot.Tick);
            if (!lease.IsValid)
            {
                pending.LastPrepareDispatch = "invalid_lease";
                return false;
            }
            if (pending.ScopedOffer.HasValue)
            {
                if (!pending.ScopedOffer.Value.Equals(lease) || !ScopedVesselBasisUnchanged(pending, vessel))
                {
                    pending.LastPrepareDispatch = "basis_changed";
                    return false;
                }
            }
            else
            {
                pending.ScopedManifest = BuildVesselManifest(vessel, out bool truncatedDeck);
                if (truncatedDeck)
                {
                    pending.LastPrepareDispatch = "manifest_overflow";
                    if (!pending.ScopedManifestOverflow)
                    {
                        pending.ScopedManifestOverflow = true;
                        EmitLog("Scoped vessel preparation skipped for boat #" + pending.BoatIndex +
                            ": deck item count exceeds VesselManifestDto.MaxItems (" + VesselManifestDto.MaxItems + ").");
                    }
                    return false;
                }
                pending.ScopedOffer = lease;
                pending.CheckpointTickAtOffer = vessel.LastCheckpointTick;
                pending.ScopedVesselBasis = DigestScopedVesselBasis(vessel, pending.ScopedManifest);
            }

            if (NativeLampSocketRuntime && !SendNativeLampBaseline(s, lease.Bubble, lease.Epoch))
            {
                pending.LastPrepareDispatch = "lamp_baseline_failed";
                return false;
            }
            if (!TryPrepareStagedPaidVesselOffer(vessel, lease, nowMs, out var paid))
            {
                pending.LastPrepareDispatch = "paid_offer_failed";
                return false;
            }
            if (!SendPrewarmManifestChunks(s, enqueueIfLoading: false, 0u, 0, 0,
                new List<VesselManifestDto> { pending.ScopedManifest }, null, null, nowMs))
            {
                pending.LastPrepareDispatch = "prewarm_overflow";
                pending.ScopedManifestOverflow = true;
                return false;
            }
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeasePrepare, lease));
            if (paid != null)
                _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    PaidVesselProofWire.PackOffer(paid));
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, snapshot);
            pending.LastPrepareDispatch = "sent";
            pending.PrepareDispatchCount++;
            return true;
        }

        private static byte[] DigestScopedVesselBasis(VesselRecord vessel, VesselManifestDto manifest)
        {
            var writer = new NetDataWriter();
            manifest.Write(writer);
            writer.PutVector3(vessel.LinearVel);
            writer.PutVector3(vessel.AngularVel);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return sha.ComputeHash(writer.Data, 0, writer.Length);
        }

        private bool ScopedVesselBasisUnchanged(PendingHandover pending, VesselRecord vessel)
        {
            bool unchanged = MatchesFinalSourceBasis(pending.ScopedVesselBasis, pending.CheckpointTickAtOffer, vessel, out bool overflow);
            if (overflow) pending.ScopedManifestOverflow = true;
            return unchanged;
        }

        private bool MatchesFinalSourceBasis(byte[] basis, long tick, VesselRecord vessel, out bool overflow)
        {
            overflow = false;
            if (basis == null || tick != vessel.LastCheckpointTick) return false;
            var manifest = BuildVesselManifest(vessel, out overflow);
            // A new tail can leave every serialized prefix row unchanged.
            return !overflow && System.Linq.Enumerable.SequenceEqual(basis, DigestScopedVesselBasis(vessel, manifest));
        }

        private void HandleScopedLeaseReady(WorldClientSession s, BubbleControlEnvelopeMsg env)
        {
            if (!s.ScopedGrantSent || s.Stage != PeerJoinStage.Playing ||
                !ScopedAuthorityWire.TryLease(env, out var ready) || !s.ScopedJoin.Equals(ready.Holder))
                return;

            if (NativeLampSocketRuntime && !HasAppliedNativeLampScope(s))
            {
                if (Handovers.TryGetActive(ready.Boat, out var lampPending) &&
                    ready.Transfer == lampPending.HandoverId && s.NetId == lampPending.NewLeaderNetId)
                {
                    lampPending.AnyReadyReceived = true;
                    lampPending.LastReadyReject = "lamp_scope_unapplied";
                }
                return;
            }
            if (BlocksPaidVesselWriter(ready.Boat))
            {
                if (Handovers.TryGetActive(ready.Boat, out var paidPending) &&
                    ready.Transfer == paidPending.HandoverId && s.NetId == paidPending.NewLeaderNetId)
                {
                    paidPending.AnyReadyReceived = true;
                    paidPending.LastReadyReject = "paid_vessel_blocked";
                }
                return; // Only the qualified paid-body checkpoint may grant this vessel.
            }
            if (_scopedLeases.TryGetValue(ready.Boat, out var current) && current.Equals(ready) &&
                CanPublishScopedVessel(s, ready.Boat))
            {
                SendScopedLeaseGrant(s, current);
                return;
            }

            if (NoteLateScopedReady(s, ready)) return;
            if (!Handovers.TryGetActive(ready.Boat, out var pending)) return;
            bool matchesCandidate = ready.Transfer == pending.HandoverId && s.NetId == pending.NewLeaderNetId;
            if (matchesCandidate) pending.AnyReadyReceived = true;
            if (pending.ScopedRetired)
            {
                if (matchesCandidate) pending.LastReadyReject = "retired";
                return;
            }
            if (!pending.ScopedOffer.HasValue || !pending.ScopedOffer.Value.Equals(ready))
            {
                if (matchesCandidate) pending.LastReadyReject = "offer_mismatch";
                return;
            }
            if (CurrentLogicMs() - pending.SnapshotAtMs >= HandoverCoordinator.ScopedPrepareTimeoutMs)
            {
                pending.LastReadyReject = "expired";
                return;
            }
            if (!Database.TryGetVesselByBoatIndex(ready.Boat, out var vessel) || vessel.IsStored ||
                !ShipyardRigContinuity.CanSimulate(s, vessel) || vessel.VesselId != ready.Vessel || vessel.Generation != ready.Generation ||
                vessel.AssignedBubbleId != ready.Bubble ||
                s.Routing.BubbleId != ready.Bubble || s.Routing.BubbleEpoch != ready.Epoch ||
                !Clusterer.CurrentBubbles.TryGetValue(ready.Bubble, out var bubble) ||
                bubble.BubbleEpoch != ready.Epoch || bubble.LeaderNetId != s.NetId ||
                !bubble.SimulatedBoatIndices.Contains(ready.Boat))
            {
                pending.LastReadyReject = "vessel_or_route_mismatch";
                return;
            }

            if (!ready.MatchesSnapshot(pending.OfferedSnapshot) || !ScopedVesselBasisUnchanged(pending, vessel) ||
                (pending.Stage == HandoverStage.SnapshotForwarded &&
                 !ApplyHandoverSnapshotToDb(pending.OfferedSnapshot, pending.OldLeaderNetId, commit: true)))
            {
                pending.LastReadyReject = "basis_or_snapshot_mismatch";
                // Fence this confirm; a still-live exact source must supply a
                // new Final, not be snapped back to the last durable pose.
                if (pending.ScopedContinuingSource.HasValue)
                    RecoverScopedFinal(pending, CurrentLogicMs());
                else
                    BeginScopedVesselHandover(vessel, bubble, CurrentLogicMs(), 0u, null, isColdWakeup: pending.IsColdWakeup);
                return;
            }

            if (!Handovers.CommitScoped(s.NetId, ready))
            {
                pending.LastReadyReject = "commit_failed";
                return;
            }
            InstallScopedLease(ready);
            RecordFormerLeaderQueueBarrier(s, ready);
            _pendingPaidShipyardPose.Remove(ready.Boat);
            ResetVesselPoseHead(ready.Boat); // Stamped near/far/checkpoint now belong to a new producer scope.
            _deckAwaitingPose[ready.Boat] = ready;
            SendScopedLeaseGrant(s, ready, announceAnchorWriter: true);
            AwaitScopedBeltPose(ready, pending, bubble, vessel);
        }

        // Reuse the reliable assignment and deck-open cut. A follower never discovers its
        // new writer from a gameplay packet, even when the same producer immediately reacquires it.
        private uint AnchorGrant(ActiveBubble bubble, ushort boat, bool fenced)
        {
            if (bubble == null) return 0;
            if (!RequiresScopedAuthorityV1) return bubble.BoatSetRevision;
            // An admitted anchor writer is valid before its first stamped hull pose.
            // Deck item custody still waits for that pose; the two cuts are independent.
            return _scopedLeases.TryGetValue(boat, out var lease) &&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var producer) &&
                CanPublishScopedVessel(producer, boat) ? lease.Transfer : 0;
        }

        internal void BroadcastDeckFenceState(ActiveBubble bubble, ushort boat, uint generation, bool fenced)
        {
            if (bubble == null || boat == 0 || boat == ushort.MaxValue) return;
            var msg = DeckFenceWire.EncodeFenceState(new DeckFenceStateFrame(
                bubble.BubbleId, bubble.BubbleEpoch, boat, generation, fenced, AnchorGrant(bubble, boat, fenced)));
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (!_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out var member) ||
                    !member.SupportsDeckHandoverFence)
                    continue;
                if (member.Stage == PeerJoinStage.LoadingBootstrap)
                    EnqueueCatchUp(member, PeerExt.InteractiveChannel, msg);
                else if (member.Stage == PeerJoinStage.Playing || member.Stage == PeerJoinStage.WaitingCatchUpAck)
                    _transport.SendToPeer(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
            }
        }

        internal void SyncCurrentDeckFenceStatesToSession(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing || !session.SupportsDeckHandoverFence)
                return;
            if (!Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var bubble) ||
                bubble.BubbleEpoch != session.Routing.BubbleEpoch ||
                bubble.SimulatedBoatIndices == null || bubble.SimulatedBoatIndices.Count == 0)
                return;
            for (int i = 0; i < bubble.SimulatedBoatIndices.Count; i++)
            {
                ushort boat = bubble.SimulatedBoatIndices[i];
                if (boat == 0 || boat == ushort.MaxValue)
                    continue;
                uint gen = Database.TryGetVesselByBoatIndex(boat, out var vessel) && vessel != null ? vessel.Generation : 0u;
                bool fenced = DeckFenceActive(boat);
                var msg = DeckFenceWire.EncodeFenceState(new DeckFenceStateFrame(
                    bubble.BubbleId, bubble.BubbleEpoch, boat, gen, fenced, AnchorGrant(bubble, boat, fenced)));
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
            }
        }

        private void SendScopedLeaseGrant(WorldClientSession s, ScopedLease grant, bool announceAnchorWriter = false)
        {
            // The boat has a simulator again: earlier failures must not delay its next handover.
            foreach (var session in _sessionsByNetId.Values) session.ScopedBoatFailures.Remove(grant.Boat);
            // Reliable interactive ordering: announce the exact writer to each follower
            // before the writer may answer any control/anchor request. This does not open the item deck.
            // Retried Ready/paid proofs acknowledge the same lease and must not emit a second fence transition.
            if (announceAnchorWriter && Clusterer.CurrentBubbles.TryGetValue(grant.Bubble, out var bubble) && bubble.BubbleEpoch == grant.Epoch)
                BroadcastDeckFenceState(bubble, grant.Boat, grant.Generation, DeckFenceActive(grant.Boat));
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseGranted, grant));
        }

        // The expired transfer cannot be granted, but its exact Ready proves the client can load this hull after all.
        private bool NoteLateScopedReady(WorldClientSession s, ScopedLease ready)
        {
            if (!Database.TryGetVesselByBoatIndex(ready.Boat, out var vessel) || vessel.IsStored ||
                !s.TryGetScopedBoatFailure(vessel, out var failure) || !failure.Unprepared ||
                !failure.Offer.Equals(ready)) return false;
            failure.Unprepared = false;
            failure.ConsecutiveTimeouts = 0;
            failure.HasLogged = false;
            failure.SuppressedLogCount = 0;
            failure.LastLoggedAtMs = 0;
            EmitLog("Late preparation confirmed for boat #" + ready.Boat + "; offering it again.");
            StepClustering(CurrentLogicMs(), forceRun: true);
            return true;
        }

        private void RecoverScopedFinal(PendingHandover old, long nowMs)
        {
            // Keep the source witness even after expiry. Dropping this entry
            // would let the next cluster tick silently cold-start a live hull.
            old.ScopedRetired = true;
            if (!old.ScopedContinuingSource.HasValue ||
                !Database.TryGetVesselByBoatIndex(old.BoatIndex, out var vessel) ||
                !TryGetScopedFinalSource(old.ScopedContinuingSource.Value, vessel, out var holder) ||
                !Clusterer.CurrentBubbles.TryGetValue(old.NewBubbleId, out var bubble) ||
                bubble.BubbleEpoch != old.NewEpoch || bubble.LeaderNetId != old.NewLeaderNetId ||
                vessel.AssignedBubbleId != bubble.BubbleId || !bubble.SimulatedBoatIndices.Contains(old.BoatIndex))
                return; // A topology or source change is reconciled by StepClustering.

            // At most one new transfer for the same route. Its own Freeze
            // must produce a new Final. Neither old Final nor Ready can win.
            bool retry = !old.ScopedReacquired;
            if (retry)
            {
                BeginScopedVesselHandover(vessel, bubble, nowMs, holder.NetId, old.ScopedContinuingSource);
                if (Handovers.TryGetActive(old.BoatIndex, out var next))
                    next.ScopedReacquired = true;
            }
            string text = "Boat #" + old.BoatIndex + (retry
                ? ": controls paused. Retrying handover with a fresh position."
                : ": handover failed. Disconnect and rejoin to resume controls.");
            EmitLog("Scoped transfer " + old.HandoverId + " retired. " + text);
            _transport.SendToPeer(holder.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new GameplayNoticeMsg { Kind = GameplayNoticeKind.ActionUnavailable, Detail = text });
        }

        private void PollScopedHandovers(long nowMs)
        {
            var next = Handovers.PollScopedTimeouts(nowMs, Config.HandoverTimeoutMs, Database, out var expired);
            foreach (var held in Handovers.TakeScopedFreshFinalRetries(nowMs, Config.HandoverTimeoutMs))
                if (_sessionsByNetId.TryGetValue(held.OldLeaderNetId, out var holder))
                {
                    _transport.SendToPeer(holder.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        HandoverCoordinator.FreezeMessage(held));
                    EmitLog("Awaiting the continuing simulator's final sample for boat #" + held.BoatIndex +
                        "; keeping the hull fenced rather than using its old saved pose.");
                }
            HashSet<uint> yieldedLeaders = null;
            foreach (var old in expired)
            {
                if (old.ScopedContinuingSource.HasValue)
                {
                    RecoverScopedFinal(old, nowMs);
                    continue;
                }
                if (old.ScopedManifestOverflow)
                {
                    EmitLog("Scoped vessel preparation expired for boat #" + old.BoatIndex +
                        " due to deck item cap; not penalizing candidate leader.");
                    continue;
                }
                if (_sessionsByNetId.TryGetValue(old.NewLeaderNetId, out var candidate))
                    NoteScopedPrepareTimeout(candidate, old, nowMs, ref yieldedLeaders);
            }
            if (expired.Count != 0)
            {
                _scopedYieldingNetIds = yieldedLeaders;
                try { StepClustering(nowMs, forceRun: true); }
                finally { _scopedYieldingNetIds = null; }
            }
            DispatchHandoverSnapshots(next);
        }

        /// <summary>
        /// Losing the role interrupts every boat of the bubble, so an unprepared boat takes it away only when
        /// somebody else may still manage that boat, and only once per player. Otherwise just this boat waits:
        /// the leader keeps its other leases and transfers in progress. A leader without any other boat has
        /// nothing to interrupt, so there the role also returns to players whose own wait is over.
        /// </summary>
        private void NoteScopedPrepareTimeout(WorldClientSession candidate, PendingHandover old, long nowMs,
            ref HashSet<uint> yieldedLeaders)
        {
            if (!Database.TryGetVesselByBoatIndex(old.BoatIndex, out var vessel) || vessel.VesselId != old.VesselId)
                return;
            candidate.TryGetScopedBoatFailure(vessel, out var earlier);
            int consecutive = (earlier != null ? earlier.ConsecutiveTimeouts : 0) + 1;
            long backoffMs = ScopedBackoffDurationMs(consecutive);
            var failure = new WorldClientSession.ScopedBoatFailure
            {
                Offer = old.ScopedOffer ?? new ScopedLease(candidate.ScopedJoin, vessel.VesselId, vessel.BoatIndex,
                    vessel.Generation, old.NewBubbleId, old.NewEpoch, old.HandoverId, 0L),
                RetryAtMs = nowMs + backoffMs,
                ConsecutiveTimeouts = consecutive,
                HasLogged = earlier?.HasLogged == true,
                LastLoggedAtMs = earlier?.LastLoggedAtMs ?? 0L,
                SuppressedLogCount = earlier?.SuppressedLogCount ?? 0,
                Unprepared = true,
                YieldedLead = earlier?.YieldedLead == true,
            };
            candidate.ScopedBoatFailures[old.BoatIndex] = failure;
            // A refit replaced the offered hull meanwhile. The new generation was never offered to anyone.
            if (failure.Offer.Generation != vessel.Generation) return;

            string dispatch = string.IsNullOrEmpty(old.LastPrepareDispatch) ? "not_sent" : old.LastPrepareDispatch;
            string FormatDetail(int suppressedCount)
            {
                string d = "attempts=" + consecutive + ", nextRetry=" + (backoffMs / 1000L) + "s, dispatch=" + dispatch;
                if (suppressedCount > 0) d += ", suppressed=" + suppressedCount;
                if (!string.IsNullOrEmpty(old.LastReadyReject)) d += ", readyReject=" + old.LastReadyReject;
                return d;
            }
            if (Clusterer.CurrentBubbles.TryGetValue(old.NewBubbleId, out var bubble) && bubble.LeaderNetId == candidate.NetId)
            {
                bool idle = !ManagesAnotherScopedBoat(bubble, vessel);
                bool fresh = HasAlternativeScopedLeader(bubble, candidate, vessel, nowMs, yieldedLeaders, allowRecovered: false);
                if (fresh ? idle || !failure.YieldedLead
                    : idle && HasAlternativeScopedLeader(bubble, candidate, vessel, nowMs, yieldedLeaders, allowRecovered: true))
                {
                    failure.YieldedLead = true;
                    if (yieldedLeaders == null) yieldedLeaders = new HashSet<uint>();
                    bool alreadyYielding = !yieldedLeaders.Add(candidate.NetId);
                    if (!alreadyYielding)
                    {
                        // Keep other members who already failed this hull from taking the handoff ahead of a fresh
                        // candidate, and those who still wait ahead of a recovered one.
                        foreach (uint netId in bubble.MemberNetIds)
                            if (netId != candidate.NetId && _sessionsByNetId.TryGetValue(netId, out var member) &&
                                (fresh ? member.HasFailedScopedBoat(vessel) : member.IsScopedBoatBackedOff(vessel, nowMs)))
                                yieldedLeaders.Add(netId);
                    }
                    int suppressed = failure.SuppressedLogCount;
                    failure.HasLogged = true;
                    failure.LastLoggedAtMs = nowMs;
                    failure.SuppressedLogCount = 0;
                    NotePrepareTimeout(old, candidate, yields: true, attempts: consecutive, backoffMs: backoffMs, suppressed: suppressed);
                    EmitLog("Scoped vessel preparation timed out for boat #" + old.BoatIndex + " on " + SanitizeForLog(candidate.PlayerName) +
                        "; closing that authority offer and choosing a ready leader (" + FormatDetail(suppressed) + ").");
                    return;
                }
            }
            bool shouldLog = consecutive == 1 || !failure.HasLogged ||
                nowMs - failure.LastLoggedAtMs >= ScopedPrepareRepeatLogIntervalMs;
            if (!shouldLog)
            {
                failure.SuppressedLogCount++;
                return;
            }
            int priorSuppressed = failure.SuppressedLogCount;
            failure.HasLogged = true;
            failure.LastLoggedAtMs = nowMs;
            failure.SuppressedLogCount = 0;
            NotePrepareTimeout(old, candidate, yields: false, attempts: consecutive, backoffMs: backoffMs, suppressed: priorSuppressed);
            EmitLog("Scoped vessel preparation timed out for boat #" + old.BoatIndex + " on " + SanitizeForLog(candidate.PlayerName) +
                "; pausing offers for that boat while its leader keeps the other vessels (" + FormatDetail(priorSuppressed) + ").");
        }

        private bool ManagesAnotherScopedBoat(ActiveBubble bubble, VesselRecord except)
        {
            foreach (ushort boat in bubble.SimulatedBoatIndices)
                if (boat != except.BoatIndex && (Handovers.HasActiveHandover(boat) ||
                    Database.TryGetVesselByBoatIndex(boat, out var other) && ScopedLeaseStillOwns(other, bubble)))
                    return true;
            return false;
        }

        private bool HasAlternativeScopedLeader(ActiveBubble bubble, WorldClientSession current, VesselRecord vessel,
            long nowMs, HashSet<uint> excluded, bool allowRecovered)
        {
            foreach (uint netId in bubble.MemberNetIds)
                if (netId != current.NetId && (excluded == null || !excluded.Contains(netId)) &&
                    _sessionsByNetId.TryGetValue(netId, out var member) && ShipyardRigContinuity.CanSimulate(member, vessel) &&
                    CanTakeOverBubble(member, nowMs) &&
                    !(allowRecovered ? member.IsScopedBoatBackedOff(vessel, nowMs) : member.HasFailedScopedBoat(vessel)))
                    return true;
            return false;
        }

        // The election input. It must stay the same rule that decides who can replace a leader.
        private bool CannotLeadBubble(WorldClientSession s, long nowMs) =>
            s.AdminBodyFlight != null || s.AdminDeckTravelBoatIndex != 0 || s.AwaitingPanelLanding ||
            (RequiresScopedAuthorityV1 && (!s.ScopedGrantSent || s.Stage != PeerJoinStage.Playing ||
                nowMs < s.ScopedLeaseBackoffUntilMs ||
                (_scopedYieldingNetIds != null && _scopedYieldingNetIds.Contains(s.NetId))));

        // The election falls back to loading, degraded or yielding players; none of them is worth a transfer.
        private bool CanTakeOverBubble(WorldClientSession s, long nowMs) =>
            !CannotLeadBubble(s, nowMs) && s.Stage == PeerJoinStage.Playing && !s.ScopedResnapshotSent &&
            !s.IsRelocating && !s.DegradedHost && s.AdminBodyYieldUntil <= ClockMs;
    }
}
