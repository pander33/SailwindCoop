using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly Guid _scopedRunId = Guid.NewGuid();
        private readonly bool _requireScopedAuthorityV1;
        private readonly bool _requireAtomicNativeWater;

        internal bool RequiresScopedAuthorityV1 => _requireScopedAuthorityV1;

        private const long ScopedStarterSetHoldMs = 30_000;

        private bool ShouldDeferScopedStarterSet(VesselRecord vessel, long nowMs)
        {
            if (!RequiresScopedAuthorityV1 ||
                (vessel.ScopedStarterSetHoldUntilMs != 0 && nowMs >= vessel.ScopedStarterSetHoldUntilMs))
                return false;

            // The grant changes the vessel manifest and makes the simulator spawn shared
            // items. It is not a private WAL entry we can skip when checking a join cut.
            // Delay this automatic request, not the join; clients already retry it.
            foreach (var s in _sessionsById.Values)
            {
                if (!HoldsScopedBootstrapCut(s)) continue;

                // One bounded window per pending vessel. Overlapping joins cannot keep
                // extending it, and failed/finished joins release it immediately.
                if (vessel.ScopedStarterSetHoldUntilMs == 0)
                    vessel.ScopedStarterSetHoldUntilMs = nowMs + ScopedStarterSetHoldMs;
                return true;
            }
            return false;
        }

        private void BeginScopedJoin(WorldClientSession s, long baselineTick)
        {
            RevokeScopedAtomicIntentRoute(s);
            Economy.ObserveScopedPrivateJoin();
            s.ScopedJoin = new ScopedJoinKey(_scopedRunId, s.SessionId, s.SubscriptionId,
                Database.WorldEpoch, baselineTick, Database.LastOperationId, Database.DomainRevision);
            s.ScopedCoveredOperation = s.ScopedJoin.OpId;
            s.ScopedCoveredRevision = s.ScopedJoin.DomainRevision;
            s.ScopedFence = null;
            s.ScopedFenceBoatSet = 0;
            s.DeferredScopedSceneReady = null;
            s.ScopedGrantSent = false;
            s.ScopedResnapshotSent = false;
            s.ScopedQueueBytes = 0;
            _transport.SendToPeer(s.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered,
                ScopedAuthorityWire.Key(ScopedAuthorityOp.JoinBegin, s.ScopedJoin));
        }

        // Split join scope identity (immutable per join) from journal proof so an
        // unproven write settles via one in-place refresh at JoinApplied rather than
        // restarting the scene load.
        private bool VerifyScopedJoinScope(WorldClientSession s) => RequiresScopedAuthorityV1 &&
            s.ScopedJoin.IsValid && s.ScopedJoin.Run == _scopedRunId && s.ScopedJoin.Session == s.SessionId &&
            s.ScopedJoin.Subscription == s.SubscriptionId && s.ScopedJoin.WorldEpoch == Database.WorldEpoch;

        private bool TryProveScopedJoinJournal(WorldClientSession s) =>
            Economy.TryAdvanceScopedPrivateJoinCut(s.PlayerId, ref s.ScopedCoveredOperation, ref s.ScopedCoveredRevision);

        private bool VerifyScopedBootstrapReady(WorldClientSession s, ClientBootstrapReadyMsg ready)
        {
            if (!RequiresScopedAuthorityV1) return true;
            if (NativeLampSocketRuntime && !s.NativeLampModeConfirmed) return false;
            if (s.ScopedResnapshotSent || ready.SessionId != s.ScopedJoin.Session ||
                ready.AppliedBaselineTick != s.ScopedJoin.Tick) return false;
            if (!VerifyScopedJoinScope(s))
            {
                RequestScopedResnapshot(s, "bootstrap-cut");
                return false;
            }
            TryProveScopedJoinJournal(s);
            return true;
        }

        private bool PublishScopedJoinFence(WorldClientSession s, uint interactive, uint market, uint bulk)
        {
            if (!RequiresScopedAuthorityV1) return true;
            if (s.ScopedResnapshotSent || !VerifyScopedJoinScope(s))
            {
                RequestScopedResnapshot(s, "fence-cut");
                return false;
            }
            TryProveScopedJoinJournal(s);
            var fence = new ScopedJoinFence(s.ScopedJoin, s.Routing.BubbleId, s.Routing.BubbleEpoch, interactive, market, bulk);
            if (!fence.IsValid)
            {
                RequestScopedResnapshot(s, "fence-route");
                return false;
            }
            if (NativeLampSocketRuntime && !SendNativeLampBaseline(s, fence.Bubble, fence.Epoch))
            {
                RequestScopedResnapshot(s, "native-lamp-baseline");
                return false;
            }
            s.ScopedFence = fence;
            s.ScopedFenceBoatSet = CurrentBoatSetRevision(fence.Bubble);
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinFence, fence));
            return true;
        }

        private uint CurrentBoatSetRevision(uint bubbleId) =>
            Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble) ? bubble.BoatSetRevision : 0u;

        // The guest loaded one exact set of hulls. Members may come and go meanwhile, boats may not.
        private bool ScopedFenceRouteUnchanged(WorldClientSession s, ScopedJoinFence fence) =>
            s.Routing.BubbleId == fence.Bubble && s.Routing.BubbleEpoch == fence.Epoch &&
            s.ScopedFenceBoatSet == CurrentBoatSetRevision(fence.Bubble);

        private void RequestScopedResnapshot(WorldClientSession s, string cause)
        {
            if (s.ScopedResnapshotSent || s.ScopedGrantSent || !s.ScopedJoin.IsValid) return;
            s.ScopedResnapshotSent = true;
            Storage.Performance.RecordScopedResnapshot(cause);
            s.ScopedJoinItems = null;
            s.DeferredScopedSceneReady = null;
            EmitLog("[ScopedJoin] Resnapshot cause=" + cause + " phase=" + s.Stage +
                " cut=" + s.ScopedCoveredOperation + "/" + s.ScopedCoveredRevision +
                " head=" + Database.LastOperationId + "/" + Database.DomainRevision +
                " fenceEpoch=" + (s.ScopedFence?.Epoch ?? 0u) + " currentEpoch=" + s.Routing.BubbleEpoch);
            s.CatchUpQueue.Clear();
            s.ScopedQueueBytes = 0;
            // Do not open a second bootstrap over Unity's in-progress scene load:
            // a new cold attempt obtains a fresh subscription and full baseline.
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                ScopedAuthorityWire.Key(ScopedAuthorityOp.Resnapshot, s.ScopedJoin));
        }

        internal void CompleteJoinAdmission(WorldClientSession session, long logicNowMs)
        {
            bool firstAdmission = session.JoinedPlayingAtMs == 0;
            bool wasPlaying = session.Stage == PeerJoinStage.Playing;
            session.Stage = PeerJoinStage.Playing;
            RegisterQuarantinePeer(session);
            session.ScopedJoinItems = null;
            session.Routing.IsPlaying = true;
            if (!wasPlaying && session.PendingTransportConnectedTimestamp is long connected &&
                _sessionsById.TryGetValue(session.SessionId, out var current) && ReferenceEquals(session, current))
            {
                session.PendingTransportConnectedTimestamp = null;
                Storage.Performance.RecordConnectToPlaying(connected, Storage.Performance.ConnectionTimestamp());
            }
            RefreshScopedAtomicIntentRoute(session);
            session.JoinedPlayingAtMs = logicNowMs;
            // Stored scene hulls are absent from the bootstrap but present in the Unity scene.
            foreach (var stored in Database.Vessels.Values)
                if (stored.IsStored && !stored.IsDynamicClone)
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                            BoatIndex = stored.BoatIndex,
                            VesselId = stored.VesselId,
                            OwnerCrewId = stored.OwnerCrewId,
                            ErrorReason = "stored",
                            Succeeded = true
                        });
            StepClustering(logicNowMs, forceRun: true);
            SyncCurrentDeckFenceStatesToSession(session);
            // The first verified join can replace a provisional route while
            // clustering, before any Playing data can enter this dispatch.
            // That is not a revocation of a previously usable unbound lane.
            if (firstAdmission && AtomicMissionStageConfigured && session.AtomicBoundMissionBindNonce == Guid.Empty)
                session.StagedFreightScopeWasRevoked = false;
            CompleteCatchUpPlayingJoinExternal(session, logicNowMs);
            TellCarriedGuest(session.PlayerId, session.SessionId);
        }

        private bool TryHandleScopedAuthorityPacket(WorldClientSession s, byte channel, DeliveryMethod method,
            ArraySegment<byte> payload)
        {
            if (payload.Array == null || payload.Count < 2) return false;
            // Peek the subtype before the generic BubbleControlEnvelope decoder;
            // unrecognized core envelopes may never fall through to mod relay.
            int offset = payload.Offset;
            ushort op = (ushort)(payload.Array[offset] | (payload.Array[offset + 1] << 8));
            if (!ScopedAuthorityWire.IsScoped(op)) return false;
            if (!RequiresScopedAuthorityV1 || !ScopedAuthorityWire.FromClient(op) ||
                channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered ||
                s.Stage == PeerJoinStage.Connected || !s.ScopedJoin.IsValid ||
                payload.Count > ScopedAuthorityWire.LeaseBytes + 6)
            {
                RejectedByDirectionGateCount++;
                return true;
            }
            var reader = new LiteNetLib.Utils.NetDataReader(payload.Array, offset, offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) is BubbleControlEnvelopeMsg env) ||
                !reader.EndOfData)
            {
                RejectedByDirectionGateCount++;
                return true;
            }
            if ((ScopedAuthorityOp)op == ScopedAuthorityOp.JoinApplied)
                HandleScopedJoinApplied(s, env);
            else
                HandleScopedLeaseReady(s, env);
            return true;
        }

        private void HandleScopedJoinApplied(WorldClientSession s, BubbleControlEnvelopeMsg env)
        {
            if (s.ScopedResnapshotSent || !s.ScopedFence.HasValue ||
                !ScopedAuthorityWire.TryFence(env, out var applied) || !s.ScopedFence.Value.Equals(applied))
                return;
            if (s.ScopedGrantSent)
            {
                // Receipt retry cannot re-run admission or unlock a new lease.
                // A suspended Embedded publication needn't drop an already-playing guest.
                if (ContinueEmbeddedReadyJoin(s, disconnectOnDeny: false)) SendScopedLiveGrant(s, applied);
                return;
            }
            if (s.Stage != PeerJoinStage.WaitingCatchUpAck) return;
            if (!VerifyScopedJoinScope(s))
            {
                RequestScopedResnapshot(s, "applied-cut");
                return;
            }
            if (!ScopedFenceRouteUnchanged(s, applied))
            {
                RequestScopedResnapshot(s, "applied-route");
                return;
            }
            // A missing or incorrect ACK for the *current* cut may be retried.
            // A replaced cut is not recoverable that way, so check scope first.
            if (NativeLampSocketRuntime && !HasAppliedNativeLampScope(s)) return;
            if (!ContinueEmbeddedReadyJoin(s)) return;
            if (TryProveScopedJoinJournal(s))
            {
                s.ScopedGrantSent = true;
                SendScopedLiveGrant(s, applied);
                CompleteJoinAdmission(s, CurrentLogicMs());
                return;
            }
            SendScopedJoinRefresh(s, applied);
        }

        private void SendScopedLiveGrant(WorldClientSession s, ScopedJoinFence fence) =>
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                ScopedAuthorityWire.Fence(ScopedAuthorityOp.LiveGranted, fence));
    }
}
