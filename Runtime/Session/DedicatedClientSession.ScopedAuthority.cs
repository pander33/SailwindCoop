using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsScopedAuthorityV1 { get; private set; }
        internal bool HasScopedVesselHold(ushort boat) => _authority.IsScopedLeasePending(boat);

        internal bool TryAdvancePaidShipyardLease(ShipyardOrderWire.Reply reply) =>
            _joinCommitted && _nativeShipyardLeaseContinuity && SupportsScopedAuthorityV1 &&
            reply.Op != 0 && reply.Epoch == WorldEpoch &&
            (reply.Result == ShipyardOrderResult.Committed || reply.Result == ShipyardOrderResult.Projection) &&
            Bubbles.TryGetKnownVesselState(reply.Boat, out var state) && state != null &&
            _authority.TryAdvancePaidShipyardLease(reply.Boat, state.VesselId, reply.Generation);
        internal bool TryMatchPaidShipyardLease(ShipyardOrderWire.Reply reply, LocalScopedVesselLease witness, out bool installed)
        {
            installed = false;
            return _joinCommitted && _nativeShipyardLeaseContinuity && SupportsScopedAuthorityV1 &&
                reply.Result == ShipyardOrderResult.Projection && reply.Op != 0 && reply.Epoch == WorldEpoch &&
                witness.Boat == reply.Boat && Bubbles.TryGetKnownVesselState(reply.Boat, out var state) &&
                state?.VesselId == witness.Vessel && _authority.TryMatchPaidShipyardLease(witness, reply.Generation, out installed);
        }

        private ScopedJoinKey _scopedJoin;
        private ScopedJoinFence? _scopedFence;
        private readonly ScopedJoinBarrierLatch _scopedBarriers = new ScopedJoinBarrierLatch();
        private readonly List<PendingModBaseline> _scopedBefore = new List<PendingModBaseline>();
        private readonly List<PendingModBaseline> _scopedAfter = new List<PendingModBaseline>();
        internal const int MaxRefreshDoorTargets = 16384;
        // LiveGranted and the global door baseline can overtake the bulk refresh on lane 2.
        // Keep one bounded absolute target per address outside the ordered event mailbox.
        private readonly Dictionary<Tuple<ushort, Guid>, Dictionary<ushort, PendingModBaseline>> _refreshDoors =
            new Dictionary<Tuple<ushort, Guid>, Dictionary<ushort, PendingModBaseline>>();
        private int _refreshDoorCount;
        private int _scopedBufferedBytes;
        private bool _projectingScopedJoin, _scopedLiveReceived;
        // Kept across Stop, only overwritten by a completed join.
        private Guid _lastScopedRun;

        private void ResetScopedJoin()
        {
            ResetStagedLeaderFreightPickup();
            ResetNativeLampMode();
            SupportsScopedAuthorityV1 = false;
            SupportsAtomicNativeShipyard = _offeredAtomicNativeShipyard = false;
            SupportsLegacyRefitReceipts=_offeredLegacyRefitReceipts=false;
            _nativeShipyardLeaseContinuity = _offeredNativeShipyardLeaseContinuity = false;
            _scopedJoin = default;
            _scopedFence = null;
            _scopedBarriers.Clear();
            _scopedBefore.Clear();
            _scopedAfter.Clear();
            ResetScopedRefresh();
            _scopedBufferedBytes = 0;
            _projectingScopedJoin = _scopedLiveReceived = false;
#if EMBEDDED_OWNER_UNITY_QA
            ResetPrivateQaAdmissionObservation();
#endif
            _scopedOffers.Clear();
            _paidVesselOffers.Clear();
        }

        private bool CanSendScopedMessage(INetMessage msg)
        {
            if (HasPublishedWorldSession || ScopedAuthorityWire.AllowedBeforeLive(msg.Type))
                return true;
            if (!SupportsScopedAuthorityV1)
                return msg is CatchUpAckMsg && _joinAttempt.IsApplyingCatchUp;
            if (!(msg is BubbleControlEnvelopeMsg env)) return false;
            if (UsesNativeLampSockets &&
                (State == DedicatedClientState.LoadingBootstrap && NativeLampSocketWire.TryMode(env, fromServer: false, out var mode, walls: _nativeWallMode) &&
                    _scopedJoin.Equals(mode) ||
                 NativeLampSocketWire.TryBaselineApplied(env, _scopedJoin, out uint bubble, out uint epoch, out _) &&
                    _projectingScopedJoin && bubble == _authority.ActiveBubbleId && epoch == _authority.ActiveBubbleEpoch))
                return true;
            return env.SubType == (ushort)ScopedAuthorityOp.JoinApplied && State == DedicatedClientState.WaitingLiveGrant;
        }

        private bool TryStampCurrentCheckpoint(BubbleCheckpointMsg checkpoint)
        {
            checkpoint.ScopedStamps = null;
            if (checkpoint.Vessels.Length == 0 || checkpoint.Vessels.Length > BubbleCheckpointMsg.MaxVessels)
                return false;
            var stamps = new ScopedPoseStamp[checkpoint.Vessels.Length];
            for (int i = 0; i < stamps.Length; i++)
            {
                var v = checkpoint.Vessels[i];
                if (!_authority.TryGetActiveScopedLease(v.BoatIndex, out var lease) ||
                    v.VesselId != lease.Vessel || v.Generation != lease.Generation) return false;
                stamps[i] = new ScopedPoseStamp(lease.Boat, lease.Generation, lease.Epoch, lease.Transfer);
            }
            checkpoint.ScopedStamps = stamps;
            return true;
        }

        private bool TrySendScopedPose(INetMessage msg, DeliveryMethod method)
        {
            if (!SupportsScopedAuthorityV1 || !ScopedPoseStamp.IsPose(msg.Type)) return false;
            ScopedPoseStamp[] stamps;
            if (msg is BubbleCheckpointMsg checkpoint)
            {
                if (!TryStampCurrentCheckpoint(checkpoint)) return true;
                stamps = checkpoint.ScopedStamps;
            }
            else
            {
                ushort boat = msg is BoatStateMsg p ? p.BoatIndex : ((FarBoatStateMsg)msg).BoatIndex;
                if (!_authority.TryGetActiveScopedLease(boat, out var lease) ||
                    BoatGenerationBook.Session.Get(boat) != lease.Generation) return true;
                stamps = new[] { new ScopedPoseStamp(lease.Boat, lease.Generation, lease.Epoch, lease.Transfer) };
            }

            var writer = Protocol.WriteShared(msg);
            ScopedPoseStamp.Append(writer, stamps);
            if (_serverPeer.SendWritten(writer, method)) PeerExt.ReportOversized(msg.Type, writer.Length);
            return true;
        }

        private bool HandleScopedPacket(MsgType type, INetMessage msg, NetPeer peer, byte channel,
            DeliveryMethod method, int packetBytes)
        {
            if (msg is BubbleControlEnvelopeMsg paid && PaidVesselProofWire.IsSubtype(paid.SubType))
            {
                if (IsServerPeer(peer) && channel == PeerExt.InteractiveChannel && method == DeliveryMethod.ReliableOrdered)
                {
                    if (SupportsScopedAuthorityV1 && !_joinCommitted && _joinAttempt.Pending &&
                        State == DedicatedClientState.WaitingLiveGrant && _scopedRefreshGate.AfterBarrier(channel))
                    {
                        BufferScopedJoinPacket(type, msg, peer, channel, packetBytes);
                        return true;
                    }
                    ReceiveStagedPaidVesselOffer(paid);
                }
                return true; // Private fixture frames never fall through into mods or normal gameplay.
            }

            if (msg is BubbleControlEnvelopeMsg lamp && NativeLampSocketWire.IsEnvelope(lamp))
            {
                if (!IsServerPeer(peer) || method != DeliveryMethod.ReliableOrdered) return true;
                if (TryNativeLampMode(lamp, channel)) return true;
                if (!UsesNativeLampSockets || channel != PeerExt.InteractiveChannel) return true;
                if (_joinCommitted) { HandleNativeLampDelivery(lamp); return true; }
                // During bootstrap, buffer canonical deliveries with their
                // exact interactive cut and replay only after scene apply.
            }
            if (msg is BubbleControlEnvelopeMsg deckFenceEnv && DeckFenceWire.IsEnvelope(deckFenceEnv.SubType))
            {
                if (IsServerPeer(peer) && channel == PeerExt.InteractiveChannel && method == DeliveryMethod.ReliableOrdered)
                {
                    // Keep the frame behind its BubbleAssign even when a different lane
                    // is still missing an initial or refresh barrier.
                    if (SupportsScopedAuthorityV1 && !_joinCommitted && _joinAttempt.Pending)
                        BufferScopedJoinPacket(type, msg, peer, channel, packetBytes);
                    else
                        ApplyDeckFenceEnvelope(deckFenceEnv);
                }
                return true;
            }

            if (msg is BubbleControlEnvelopeMsg env && ScopedAuthorityWire.IsScoped(env.SubType))
            {
                if (SupportsScopedAuthorityV1 && IsServerPeer(peer) && method == DeliveryMethod.ReliableOrdered)
                {
                    var op = (ScopedAuthorityOp)env.SubType;
                    if (!_joinCommitted && _joinAttempt.Pending &&
                        State == DedicatedClientState.WaitingLiveGrant &&
                        channel == PeerExt.InteractiveChannel &&
                        _scopedRefreshGate.AfterBarrier(channel) &&
                        (op == ScopedAuthorityOp.LeasePrepare || op == ScopedAuthorityOp.LeaseGranted))
                    {
                        BufferScopedJoinPacket(type, msg, peer, channel, packetBytes);
                        return true;
                    }
                    HandleScopedControl(env, channel);
                }
                return true; // Core subtypes cannot fall through to gameplay or mods.
            }

            if (!SupportsScopedAuthorityV1 || _joinCommitted || !_joinAttempt.Pending)
                return false;
            if (msg is CatchUpBarrierMsg marker)
            {
                if (method == DeliveryMethod.ReliableOrdered)
                {
                    if (State == DedicatedClientState.WaitingLiveGrant)
                        HandleScopedRefreshBarrier(channel, marker);
                    else if ((!_scopedJoin.IsValid || marker.SubscriptionId == _scopedJoin.Subscription) &&
                        _scopedBarriers.Record(channel, marker.SubscriptionId, marker.ChannelIndex, marker.Seq))
                        TryCompleteCatchUp();
                }
                return true;
            }

            switch (type)
            {
                case MsgType.HelloExtAck:
                case MsgType.ModManifest:
#if !THUNDERSTORE
                case MsgType.ModFileChunk:
                case MsgType.ModFileEnd:
#endif
                case MsgType.TemplateChunk:
                case MsgType.TemplateEnd:
                case MsgType.SpawnOptions:
                case MsgType.SpawnGrant:
                case MsgType.JoinBootstrapBegin:
                case MsgType.JoinBootstrapChunk:
                case MsgType.JoinBootstrapEnd:
                case MsgType.Disconnect:
                case MsgType.Reject:
                case MsgType.TimeSync:
                    return false;
            }

            // Optional realtime frames are not part of this reliable cut.
            if (method != DeliveryMethod.ReliableOrdered || channel >= PeerExt.FileTransferChannel) return true;
            BufferScopedJoinPacket(type, msg, peer, channel, packetBytes);
            return true;
        }

        private void ApplyDeckFenceEnvelope(BubbleControlEnvelopeMsg env)
        {
            if (DeckFenceWire.TryReadFenceState(env, out var frame))
            {
                if (!_authority.HasBubbleAssignment || frame.BubbleId != _authority.ActiveBubbleId ||
                    frame.BubbleEpoch != _authority.ActiveBubbleEpoch) return;
                _authority.SetServerBoatFenced(frame.BoatIndex, frame.Fenced);
                ObserveAnchorFence(in frame);
                CoopBehaviour.Instance?.Items?.OnServerDeckFenceChanged(
                    frame.BoatIndex, frame.BubbleId, frame.BubbleEpoch, frame.Fenced);
            }
            else if (DeckFenceWire.TryReadItemRequestRejected(env, out var reject))
                CoopBehaviour.Instance?.Items?.OnServerItemRequestRejected(in reject);
        }

        private void BufferScopedJoinPacket(MsgType type, INetMessage msg, NetPeer peer, byte channel, int packetBytes)
        {
            var entry = new PendingModBaseline { Type = type, Message = msg, Peer = peer, Channel = channel };
            if (State == DedicatedClientState.WaitingLiveGrant && channel == PeerExt.InteractiveChannel &&
                _scopedRefreshGate.AfterBarrier(channel))
            {
                if (msg is HouseDoorMsg door)
                {
                    var hull = Tuple.Create(door.BoatIndex, door.VesselId);
                    bool hasHull = _refreshDoors.TryGetValue(hull, out var targets);
                    if (!hasHull || !targets.ContainsKey(door.Door))
                    {
                        if (_refreshDoorCount >= MaxRefreshDoorTargets)
                        {
                            RequireFreshScopedBootstrap("scoped-join-overflow", "The world changed too much during load. Rejoin for a fresh snapshot.");
                            return;
                        }
                        if (!hasHull) _refreshDoors.Add(hull, targets = new Dictionary<ushort, PendingModBaseline>());
                        _refreshDoorCount++;
                    }
                    targets[door.Door] = entry;
                    return;
                }
                // Removal must also retire targets buffered before a same-identity restore.
                if (msg is VesselLifecycleStateMsg change && change.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel)
                {
                    var hull = Tuple.Create(change.BoatIndex, change.VesselId);
                    if (_refreshDoors.TryGetValue(hull, out var removed))
                    {
                        _refreshDoorCount -= removed.Count;
                        _refreshDoors.Remove(hull);
                    }
                }
            }
            int totalBuffered = _scopedBefore.Count + _scopedAfter.Count +
                _scopedRefreshGate.BeforeBarriers.Count + _scopedRefreshGate.AfterBarriers.Count;
            if (!ScopedAuthorityWire.WithinMailbox(totalBuffered,
                _scopedBufferedBytes, packetBytes, ScopedAuthorityWire.MaxQueuedMessages))
            {
                RequireFreshScopedBootstrap("scoped-join-overflow", "The world changed too much during load. Rejoin for a fresh snapshot.");
                return;
            }
            _scopedBufferedBytes += packetBytes;
            if (State == DedicatedClientState.WaitingLiveGrant)
                _scopedRefreshGate.BufferMessage(channel, entry);
            else
            {
                var queue = _scopedBarriers.AfterMarker(channel) ? _scopedAfter : _scopedBefore;
                queue.Add(entry);
            }
        }

        private bool MatchesScopedSession(ScopedJoinKey key) => key.IsValid && key.Session == SessionId &&
            key.WorldEpoch == WorldEpoch;

        private void HandleScopedControl(BubbleControlEnvelopeMsg env, byte channel)
        {
            var op = (ScopedAuthorityOp)env.SubType;
            if (op == ScopedAuthorityOp.JoinBegin)
            {
                if (channel != PeerExt.BulkStateChannel || State != DedicatedClientState.LoadingBootstrap ||
                    !ScopedAuthorityWire.TryKey(env, out var key) || !MatchesScopedSession(key) ||
                    (_scopedJoin.IsValid && !_scopedJoin.Equals(key)))
                    return;
                _scopedJoin = key;
                if (InPlaceReconnectMode && _lastScopedRun != key.Run)
                    EndLink("scoped-run-changed", "The server restarted or changed authority mode. Reloading to rejoin.",
                        DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                return;
            }
            if (channel != PeerExt.InteractiveChannel) return;
            if (op == ScopedAuthorityOp.Resnapshot)
            {
                if (_joinAttempt.Pending && ScopedAuthorityWire.TryKey(env, out var key) && MatchesScopedSession(key) &&
                    (!_scopedJoin.IsValid || _scopedJoin.Equals(key)))
                    RequireFreshScopedBootstrap("scoped-resnapshot-required", "The world changed during load. Rejoin for a fresh snapshot.");
                return;
            }
            if (op == ScopedAuthorityOp.JoinFence)
            {
                if (State != DedicatedClientState.WaitingCatchUp ||
                    !ScopedAuthorityWire.TryFence(env, out var fence) || !_scopedJoin.Equals(fence.Key) ||
                    (_scopedFence.HasValue && !_scopedFence.Value.Equals(fence))) return;
                _scopedFence = fence;
                TryCompleteCatchUp();
                return;
            }
            if (op == ScopedAuthorityOp.JoinRefresh)
            {
                HandleScopedJoinRefresh(env);
                return;
            }
            if (op == ScopedAuthorityOp.LiveGranted)
            {
                HandleScopedLiveGranted(env);
                return;
            }
            if (HasPublishedWorldSession && ScopedAuthorityWire.TryLease(env, out var lease) && lease.Holder.Equals(_scopedJoin))
                HandleScopedLease(op, lease);
        }

        private void TryApplyScopedJoin()
        {
            long ticket = JoinTicket;
            if (State != DedicatedClientState.WaitingCatchUp || !IsConnected || PendingSpawnGrant == null ||
                !_scopedFence.HasValue) return;
            var fence = _scopedFence.Value;
            if (!_scopedBarriers.IsComplete(fence) ||
                !fence.MatchesSpawn(PendingSpawnGrant.BubbleId, PendingSpawnGrant.BubbleEpoch, PendingSpawnGrant.CatchUpBarrierSeq) ||
                !_joinAttempt.TryApplyCatchUp(ticket, null, null)) return;

            try
            {
                _projectingScopedJoin = true;
                // Compatibility handlers use Playing while replaying. This is
                // synchronous; no role grant, native publication or UI success
                // is allowed from this temporary projection context.
                State = DedicatedClientState.Playing;
                PrimeScopedProjection();
                if (!ReplayScoped(ticket, _scopedBefore)) return;
                if (_authority.ActiveBubbleId != fence.Bubble || _authority.ActiveBubbleEpoch != fence.Epoch ||
                    _authority.IsBubbleLeader || UsesNativeLampSockets &&
                    (!_nativeLampProjection.IsReady || UsesNativeWalls && !_nativeFittings.IsReady || _nativeLampBubble != fence.Bubble || _nativeLampEpoch != fence.Epoch))
                {
                    RequireFreshScopedBootstrap("scoped-baseline-route", "The world moved during scene load. Rejoin for a fresh snapshot.");
                    return;
                }
                Bubbles.ApplyBootstrapSailState();
                if (!_joinAttempt.RequestLiveGrant(ticket)) return;
                State = DedicatedClientState.WaitingLiveGrant;
                ArmScopedRefreshGate(fence);
                Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence), DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { FailScopedProjection(ticket, ex); }
            finally { if (JoinTicket == ticket) _projectingScopedJoin = false; }
        }

        private void PrimeScopedProjection()
        {
            if (GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
            {
                if (InPlaceReconnectMode)
                    DynamicBoatCloneManager.ReconcileAllMooringsAndAnchorsInPlace(Bootstrap.LastBootstrap.Vessels);
                else
                    DynamicBoatCloneManager.HideConflictingUnownedStarterVanillaVessels(Bootstrap.LastBootstrap.Vessels);
            }
            CoopBehaviour.Instance?.Items?.QueueColdBootstrapMemberships(Bootstrap.LastBootstrap, Bootstrap.TakeDeferredSceneItems());
            Guid crew = LatestCrewRoster?.CrewId ?? Bootstrap.LastBootstrap?.Player?.CrewId ?? Guid.Empty;
            HouseOwnershipSync.ApplyFromBootstrap(Bootstrap.LastBootstrap, crew);
            SailwindCoop.ModApi.ModApiRuntime.SeedDedicatedBootstrapVessels(Bootstrap.LastBootstrap);
        }

        private bool ReplayScoped(long ticket, List<PendingModBaseline> queue,
            List<PendingModBaseline> deferredPostGrant = null)
        {
            bool replayRefreshDoors = ReferenceEquals(queue, _scopedRefreshGate.AfterBarriers) && _refreshDoors.Count > 0;
            for (int i = 0; i < queue.Count; i++)
            {
                if (!IsCurrentJoin(ticket)) return false;
                var entry = queue[i];
                if (deferredPostGrant != null && IsPostGrantScopedPacket(entry))
                {
                    deferredPostGrant.Add(entry);
                    continue;
                }
                if (entry.Message is BubbleControlEnvelopeMsg deck && DeckFenceWire.IsEnvelope(deck.SubType))
                {
                    ApplyDeckFenceEnvelope(deck);
                    continue;
                }
                if (entry.Message is BubbleControlEnvelopeMsg lamp && NativeLampSocketWire.IsEnvelope(lamp))
                {
                    if (!HandleNativeLampDelivery(lamp))
                    {
                        RequireFreshScopedBootstrap("native-lamp-baseline-invalid", "Native fittings could not be loaded. Rejoin for a fresh view.", worldChanged: false);
                        return false;
                    }
                    continue;
                }
                if (entry.Message is WorldAdminEnvelopeMsg chartMsg && chartMsg.SubType == DeckChartWire.Subtype)
                {
                    if (DeckCharts && DeckChartWire.Read(chartMsg, out var chart))
                        ChartSync.Instance?.ReceiveDeckChart(chart);
                    continue;
                }
                if (entry.Message is WorldAdminEnvelopeMsg water && NativeWaterCommitWire.TryDetached(water, out var delta))
                {
                    // The server selected this single endpoint from our bootstrap.
                    // Its original simulator can be in a different bubble.
                    if (delta.Authority.World == WorldEpoch)
                    {
                        _pendingJoinWater.RemoveAll(p => p.After.Instance == delta.After.Instance);
                        if (ItemSync.Instance?.ProjectJoinWater(delta) != true) _pendingJoinWater.Add(delta);
                    }
                }
                else if (IsNativeConsumptionItem(entry.Message))
                    ReplayNativeConsumptionItem(entry.Message);
                else
                    HandleMessage(entry.Type, entry.Message, entry.Peer);
            }
            if (!IsCurrentJoin(ticket)) return false;
            queue.Clear();
            if (replayRefreshDoors)
            {
                var groups = new List<Dictionary<ushort, PendingModBaseline>>(_refreshDoors.Values);
                _refreshDoors.Clear();
                _refreshDoorCount = 0;
                for (int g = 0; g < groups.Count; g++)
                {
                    foreach (var entry in groups[g].Values)
                    {
                        if (!IsCurrentJoin(ticket)) return false;
                        HandleMessage(entry.Type, entry.Message, entry.Peer);
                    }
                }
            }
            return true;
        }

        private void FinishScopedGrant()
        {
            long ticket = JoinTicket;
            if (!_joinAttempt.AcceptLiveGrant(ticket) || !_scopedFence.HasValue) return;
            _scopedLiveReceived = true;
            bool wasInPlace = InPlaceReconnectMode;
            try
            {
                _projectingScopedJoin = true;
                State = DedicatedClientState.Playing;
                var deferredPostGrant = new List<PendingModBaseline>();
                if (!ReplayScoped(ticket, _scopedRefreshGate.BeforeBarriers, deferredPostGrant)) return;
                _scopedBufferedBytes = 0;
                _joinCommitted = true; // The server grant is now matched and replay is complete.
                _projectingScopedJoin = false;
                if (!ReplayPostGrantScoped(ticket, deferredPostGrant)) return;
                RestoreBootstrapMushroom();
                if (!IsCurrentJoin(ticket)) return;
                CoopBehaviour.Instance?.Items?.QueueColdBootstrapBeltRepair(this);
            }
            catch (Exception ex) { FailScopedProjection(ticket, ex); return; }
            finally { if (JoinTicket == ticket) _projectingScopedJoin = false; }

            var ready = _joinAttempt.End(ticket, DedicatedJoinOutcome.Ready, "");
            if (!ready.HasValue) return;
            Telemetry.MarkCatchUpComplete(ticket);
            Telemetry.MarkPublishedPlaying(ticket);
            _lastScopedRun = _scopedJoin.Run;
#if EMBEDDED_OWNER_UNITY_QA
            ObservePrivateQaPublishedJoin(ticket);
#endif
            ClearInPlaceJoin();
            PublishTradeReceipts(ticket);
            ReportJoinResult(ready);
            CompletePublishedLegacyGuestPersonalSource(ticket);
            if (!IsPublishedJoin(ticket)) return;
            CoopBehaviour.Instance?.Items?.FlushDeferredDedicatedBeltConsumes();
            if (wasInPlace) OnInPlaceReconnectCompleted?.Invoke(this);
            if (!IsPublishedJoin(ticket)) return;
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedCatchUpComplete(WorldId, AssignedNetId, PlayerId, bootstrap: null);
            if (!IsPublishedJoin(ticket)) return;
            Modules.NotifyWorldLoaded();
            Plugin.Logger?.LogInfo("[Dedicated] Scoped join granted and applied (NetId=" + AssignedNetId + ")");
        }

        private readonly Dictionary<ushort, ScopedLease> _scopedOffers = new Dictionary<ushort, ScopedLease>();

        private void HandleScopedLease(ScopedAuthorityOp op, ScopedLease lease)
        {
            if (op == ScopedAuthorityOp.LeasePrepare)
            {
                if (_authority.ActiveBubbleId != lease.Bubble || _authority.ActiveBubbleEpoch != lease.Epoch ||
                    !_authority.IsScopedLeasePending(lease.Boat) ||
                    !_authority.CanApplyVesselHandover(lease.Boat, lease.Epoch)) return;
                if (_scopedOffers.Count >= BubbleAssignMsg.MaxBoats && !_scopedOffers.ContainsKey(lease.Boat))
                {
                    EndLink("scoped-lease-mailbox-overflow", "Too many pending vessel authority offers. Rejoin to recover.");
                    return;
                }
                if (_scopedOffers.TryGetValue(lease.Boat, out var previous) && !previous.Equals(lease))
                    _paidVesselOffers.Remove(lease.Boat);
                _scopedOffers[lease.Boat] = lease;
            }
            else if (op == ScopedAuthorityOp.LeaseGranted)
            {
                if (_scopedOffers.TryGetValue(lease.Boat, out var expected) && expected.Equals(lease) &&
                    Handovers.NoteScopedGrant(lease))
                {
                    _scopedOffers.Remove(lease.Boat);
                    _paidVesselOffers.Remove(lease.Boat);
                }
            }
        }

        internal void ReceiveScopedHandoverSnapshot(VesselHandoverSnapshotMsg snapshot)
        {
            if (!HasPublishedWorldSession || snapshot == null || !_scopedOffers.TryGetValue(snapshot.BoatIndex, out var lease) ||
                !lease.MatchesSnapshot(snapshot)) return;
            _paidVesselOffers.TryGetValue(lease.Boat, out var paid);
            Handovers.OnScopedSnapshot(snapshot, lease, Send, () =>
                EndLink("scoped-lease-projection-lost", "The granted vessel changed during preparation. Rejoin for a fresh snapshot."), paid);
        }

        internal void PruneScopedOffers()
        {
            if (!SupportsScopedAuthorityV1 || _scopedOffers.Count == 0) return;
            var expired = new List<ushort>();
            foreach (var kv in _scopedOffers)
                if (kv.Value.Bubble != _authority.ActiveBubbleId || kv.Value.Epoch != _authority.ActiveBubbleEpoch ||
                    !_authority.IsScopedLeasePending(kv.Key)) expired.Add(kv.Key);
            foreach (ushort boat in expired)
            {
                _scopedOffers.Remove(boat);
                _paidVesselOffers.Remove(boat);
            }
        }

        private void RequireFreshScopedBootstrap(string reason, string userMessage, bool worldChanged = true)
        {
            if (InPlaceReconnectMode) CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            WorldChangedDuringJoin = worldChanged;
            EndLink(reason, userMessage);
        }

        private void FailScopedProjection(long ticket, Exception ex)
        {
            if (!IsCurrentJoin(ticket)) return;
            if (InPlaceReconnectMode) CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            Plugin.Logger?.LogWarning("[Dedicated] Scoped join projection failed: " + ex);
            EndLink("scoped-projection-failed", "Could not apply the dedicated world snapshot.",
                preserveHouseScene: InPlaceReconnectMode);
        }
    }
}
