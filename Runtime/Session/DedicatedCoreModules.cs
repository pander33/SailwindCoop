using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Built-in <see cref="IDedicatedSyncModule"/> adapters wiring WaveSlewer, FarBoats,
    /// Handovers, and Bubbles into <see cref="DedicatedModuleRegistry"/> for unified packet routing,
    /// frame ticking, and reverse-order fault-isolated teardown.
    /// </summary>
    internal sealed class WaveSlewerDedicatedModule : DedicatedSyncModuleBase
    {
        private readonly DedicatedClientSession _session;

        public WaveSlewerDedicatedModule(DedicatedClientSession session) => _session = session;
        public override string ModuleId => "core.wave_slewer";

        private float _nextCrestSample;
        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            router.Register(MsgType.CrestPrewarmVisual, (msg, _) =>
            {
                if (!_session.SupportsCrestVisual || _session.State != DedicatedClientState.Playing) return;
                var frame = (CrestPrewarmVisualMsg)msg;
                var authority = _session.AuthorityInternal;
                if (frame.SourceBubble == frame.ReceiverBubble)
                {
                    if (_session.SupportsCrestAtomicFollowerClock)
                        _session.WaveSlewer.AddFollowerVisualTarget(frame, authority);
                }
                else
                    _session.WaveSlewer.AddVisualTarget(frame, authority, _session.SupportsCrestAtomicFollowerClock);
            });
        }

        public override void OnFrameTick(float dt)
        {
            _session.WaveSlewer.Tick(dt, _session.CrestWaterInternal);
            if (!_session.SupportsCrestVisual || _session.State != DedicatedClientState.Playing ||
                !_session.AuthorityInternal.IsBubbleLeader || UnityEngine.Time.unscaledTime < _nextCrestSample) return;
            _nextCrestSample = UnityEngine.Time.unscaledTime + 1.5f;
            CrestPrewarmVisualMsg sample = _session.CrestWaterInternal?.CaptureVisualPrewarm(
                _session.AuthorityInternal, _session.AssignedNetId, _session.CurrentStreamTick);
            if (sample != null) _session.Send(sample, DeliveryMethod.ReliableUnordered);
        }

        public override void OnBubbleRoleChanged(uint bubbleId, bool isLeader)
        {
            if (!_session.SupportsCrestAtomicFollowerClock) return;
            var authority = _session.AuthorityInternal;
            bool following = authority.HasBubbleAssignment && !authority.IsBubbleLeader;
            _session.CrestWaterInternal?.OnPrimaryWaveSource(following ? authority.ActiveBubbleId : 0u,
                following ? authority.ActiveBubbleEpoch : 0u, following ? authority.LeaderNetId : 0u);
        }

        public override void OnTeardown()
        {
            _nextCrestSample = 0f;
            _session.WaveSlewer.ClearSession();
        }
    }

    internal sealed class FarBoatsDedicatedModule : DedicatedSyncModuleBase
    {
        private readonly DedicatedClientSession _session;

        public FarBoatsDedicatedModule(DedicatedClientSession session) => _session = session;
        public override string ModuleId => "core.far_boats";

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            router.Register(MsgType.FarBoatState, (msg, _) =>
                _session.FarBoats.OnFarBoatState((FarBoatStateMsg)msg));
            router.Register(MsgType.FarBoatVisual, (msg, _) =>
                _session.FarBoats.OnHorizonVisual((FarBoatVisualMsg)msg));
        }

        public override void OnFrameTick(float dt)
            => _session.FarBoats.Tick(dt);

        public override void OnTeardown()
            => _session.FarBoats.Clear();
    }

    internal sealed class HandoversDedicatedModule : DedicatedSyncModuleBase
    {
        private readonly DedicatedClientSession _session;

        public HandoversDedicatedModule(DedicatedClientSession session) => _session = session;
        public override string ModuleId => "core.handovers";

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            router.Register(MsgType.VesselHandoverFreeze, (msg, _) =>
            {
                var freeze = (VesselHandoverFreezeMsg)msg;
                if (_session.SupportsScopedAuthorityV1)
                    SailwindCoop.ModApi.ModApiRuntime.OnDedicatedScopedVesselFreeze(freeze.BoatIndices);
                else
                    SailwindCoop.ModApi.ModApiRuntime.OnBeforeHandoverFreeze(freeze.BoatIndices);
                _session.Handovers.OnFreeze(freeze, _session.CurrentStreamTick, _session.Send);
            });
            router.Register(MsgType.VesselHandoverSnapshot, (msg, _) =>
            {
                if (_session.SupportsScopedAuthorityV1)
                    _session.ReceiveScopedHandoverSnapshot((VesselHandoverSnapshotMsg)msg);
                else
                    _session.Handovers.OnSnapshot((VesselHandoverSnapshotMsg)msg, _session.Send);
            });
            router.Register(MsgType.VesselHandoverCommit, (msg, _) =>
            {
                if (!_session.SupportsScopedAuthorityV1)
                    _session.Handovers.OnCommit((VesselHandoverCommitMsg)msg);
            });
        }

        public override void OnFrameTick(float dt)
        {
            _session.PumpNativeLampProjection();
            _session.Handovers.Tick(dt, _session.CurrentStreamTick);
        }

        public override void OnTeardown()
            => _session.Handovers.Clear();
    }

    internal sealed class BubblesDedicatedModule : DedicatedSyncModuleBase
    {
        private readonly DedicatedClientSession _session;

        public BubblesDedicatedModule(DedicatedClientSession session) => _session = session;
        public override string ModuleId => "core.bubbles";

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            router.Register(MsgType.BubbleAssign, (msg, _) =>
            {
                var assign = (BubbleAssignMsg)msg;
                if (_session.SupportsDeckHandoverFence != (assign.PendingHandoverBoatIndices != null) ||
                    _session.SupportsBubbleModProducers != assign.ProducerFeatures.HasValue) return;
                var authority = _session.AuthorityInternal;
                uint oldBubble = authority.ActiveBubbleId, oldEpoch = authority.ActiveBubbleEpoch, oldLeader = authority.LeaderNetId;
                bool promoted = assign.LeaderNetId != 0u && assign.LeaderNetId == _session.AssignedNetId;
                _session.Bubbles.ScopedAuthorityEnabled = _session.SupportsScopedAuthorityV1;
                if (_session.Bubbles.OnBubbleAssign(assign, _session.AssignedNetId, isDedicatedClient: true) || promoted)
                    _session.WaveSlewer.Clear();
                _session.PruneScopedOffers();
                _session.FarBoats.OnAssignment();
                CoopBehaviour.Instance?.Items?.ObserveShoreDropRoute(authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId);
                CoopBehaviour.Instance?.Items?.ObservePublicScrollRoute(authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId);
                bool itemProducerChanged = oldBubble != authority.ActiveBubbleId || oldLeader != authority.LeaderNetId;
                if (_session.SupportsScopedItemStreams && authority.HasBubbleAssignment &&
                    (itemProducerChanged || oldEpoch != authority.ActiveBubbleEpoch))
                {
                    var coop = CoopBehaviour.Instance;
                    coop?.Items?.OnScopedInstrumentRouteChanged(itemProducerChanged);
                    coop?.WindTotem?.OnScopedOrbRouteChanged(itemProducerChanged, authority.IsBubbleLeader);
                    coop?.Charts?.OnScopedChartRouteChanged(itemProducerChanged, authority.IsBubbleLeader,
                        oldBubble, oldEpoch, authority.ActiveBubbleId, authority.ActiveBubbleEpoch);
                }
                if (NpcBoatRouting.ProducerChanged(oldBubble, oldLeader, authority.ActiveBubbleId, authority.LeaderNetId))
                {
                    CoopBehaviour.Instance?.NpcBoats?.OnDedicatedProducerChanged();
                    CoopBehaviour.Instance?.Env?.OnDedicatedProducerChanged();
                }
                if (authority.IsBubbleLeader && authority.HasBubbleAssignment &&
                    (authority.ActiveBubbleId != oldBubble || authority.ActiveBubbleEpoch != oldEpoch || authority.LeaderNetId != oldLeader))
                    CoopBehaviour.Instance?.NpcBoats?.QueueDedicatedBaseline();
                if (_session.SupportsScopedAuthorityV1)
                    SailwindCoop.ModApi.ModApiRuntime.PruneDedicatedScopedVesselEvents(assign.Reason);
                else
                    SailwindCoop.ModApi.ModApiRuntime.OnDedicatedBubbleAssign(assign, _session.AssignedNetId);
                SailwindCoop.ModApi.ModApiRuntime.OnDedicatedBubbleStateChanged(
                    assign.BubbleId,
                    assign.BubbleEpoch,
                    assign.LeaderNetId,
                    promoted,
                    assign.MemberNetIds,
                    _session.AssignedNetId,
                    assign.Reason.ToString());
                _session.Modules.NotifyBubbleRoleChanged(assign.BubbleId, promoted);
            });
            router.Register(MsgType.BubblePrewarm, (msg, _) =>
            {
                var prewarm = (BubblePrewarmMsg)msg;
                _session.Bubbles.RegisterPrewarmVessels(prewarm.IncomingVessels);
                if (prewarm.IncomingVessels == null ||
                    prewarm.IncomingVessels.Length == 0 ||
                    !_session.AuthorityInternal.HasBubbleAssignment ||
                    !_session.AuthorityInternal.IsBubbleLeader ||
                    (_session.AssignedNetId != 0u && prewarm.TargetLeaderNetId == _session.AssignedNetId))
                {
                    _session.WaveSlewer.Clear();
                }
                else if (prewarm.TargetLeaderNetId != 0u)
                {
                    _session.WaveSlewer.BeginPrewarm(prewarm);
                }
                SailwindCoop.ModApi.ModApiRuntime.OnDedicatedBubblePrewarm(prewarm.IncomingVessels);
            });
            router.Register(MsgType.RelayStampedEnvelope, (msg, peer) =>
            {
                var env = (RelayStampedEnvelopeMsg)msg;
                if (ScopedItemStreams.IsState(env.InnerMsgType))
                {
                    var authority = _session.AuthorityInternal;
                    if (!_session.SupportsScopedItemStreams || !_session.IsServerPeer(peer) ||
                        _session.State != DedicatedClientState.Playing || !authority.HasBubbleAssignment ||
                        authority.IsBubbleLeader || !ScopedItemStreams.IsCurrentState(env, authority.ActiveBubbleId,
                            authority.ActiveBubbleEpoch, authority.LeaderNetId))
                        return;
                    byte[] bytes = env.InnerPayload;
                    var reader = new LiteNetLib.Utils.NetDataReader(bytes, 0, bytes.Length);
                    var itemState = Protocol.ReadBody(env.InnerMsgType, reader);
                    if (itemState != null && reader.AvailableBytes == 0)
                        _session.Bubbles.RunWithEnvelopeSender(env.TrueSenderNetId,
                            () => _session.RaiseGameMessageInternal(env.InnerMsgType, itemState, peer));
                    return;
                }
                if (CrestWaveRouting.IsLegacyStream(env.InnerMsgType))
                {
                    var authority = _session.AuthorityInternal;
                    if (!_session.SupportsCrestAtomicFollowerClock || !_session.IsServerPeer(peer) ||
                        _session.State != DedicatedClientState.Playing || !authority.HasBubbleAssignment || authority.IsBubbleLeader ||
                        !CrestWaveRouting.MatchesFollowerRoute(env, authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId))
                        return;
                    byte[] data = env.InnerPayload ?? System.Array.Empty<byte>();
                    var reader = new LiteNetLib.Utils.NetDataReader(data, 0, data.Length);
                    var sample = Protocol.ReadBody(env.InnerMsgType, reader);
                    if (sample != null && reader.AvailableBytes == 0)
                        _session.RaiseGameMessageInternal(env.InnerMsgType, sample, peer);
                    return;
                }
                if (env.InnerMsgType == MsgType.BoatState)
                {
                    var authority = _session.AuthorityInternal;
                    if (!_session.SupportsStampedBoatState || !_session.IsServerPeer(peer) ||
                        _session.State != DedicatedClientState.Playing || !authority.HasBubbleAssignment ||
                        authority.IsBubbleLeader) return;
                    var pose = BoatStateMsg.ReadCurrentRelay(env, authority.ActiveBubbleId,
                        authority.ActiveBubbleEpoch, authority.LeaderNetId);
                    if (pose != null) _session.RaiseGameMessageInternal(MsgType.BoatState, pose, peer);
                    return;
                }
                if (env.InnerMsgType == MsgType.NpcBoatState)
                {
                    var authority = _session.AuthorityInternal;
                    if (!_session.SupportsStampedNpcBoats || !_session.IsServerPeer(peer) ||
                        !authority.HasBubbleAssignment || authority.IsBubbleLeader ||
                        !NpcBoatRouting.MatchesRoute(env, authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId))
                        return;
                    var state = NpcBoatRouting.ReadBody(new System.ArraySegment<byte>(env.InnerPayload ?? System.Array.Empty<byte>()));
                    if (state != null)
                        _session.Bubbles.RunWithEnvelopeSender(env.TrueSenderNetId,
                            () => _session.RaiseGameMessageInternal(MsgType.NpcBoatState, state, peer));
                    return;
                }
                _session.Bubbles.TryDispatchEnvelope(env, (innerType, innerMsg, _) =>
                    _session.RaiseGameMessageInternal(innerType, innerMsg, peer));
            });
        }

        public override void OnFrameTick(float dt)
        {
            if (_session.State == DedicatedClientState.Playing)
                _session.Bubbles.Tick(dt, _session.CurrentStreamTick, _session.Send);
        }

        public override void OnTeardown()
            => _session.Bubbles.Clear();
    }
}
