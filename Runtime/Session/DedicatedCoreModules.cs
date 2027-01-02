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
                if (frame.SourceBubble != frame.ReceiverBubble)
                    _session.WaveSlewer.AddVisualTarget(frame, authority, _session.SupportsCrestAtomicFollowerClock);
            });
        }

        public override void OnFrameTick(float dt)
        {
            // Under Protocol 161 unified replay, live bubble-merge wave transitions are handled
            // inside CrestWaterSync.Replay without mutating leader phases or installing TimeProviderCustom.
            if (!CrestWaveClockPatches.Installed)
                _session.WaveSlewer.Tick(dt, _session.CrestWaterInternal);
            if (!_session.SupportsCrestVisual || _session.State != DedicatedClientState.Playing ||
                !_session.AuthorityInternal.IsBubbleLeader || UnityEngine.Time.unscaledTime < _nextCrestSample) return;
            _nextCrestSample = UnityEngine.Time.unscaledTime + 1.5f;
            CrestPrewarmVisualMsg sample = _session.CrestWaterInternal?.CaptureVisualPrewarm(
                _session.AuthorityInternal, _session.AssignedNetId, _session.CurrentStreamTick);
            _session.WaveSlewer.CountCapture(sample != null);
            if (sample != null) _session.Send(sample, DeliveryMethod.ReliableUnordered);
        }

        public override void OnBubbleRoleChanged(uint bubbleId, bool isLeader)
        {
            var authority = _session.AuthorityInternal;
            _session.CrestWaterInternal?.OnBubbleRouteChanged(authority);
            if (!_session.SupportsCrestAtomicFollowerClock || CrestWaveClockPatches.Installed) return;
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
        private const float JoinHitchWindowSec = 3.0f;
        private readonly DedicatedClientSession _session;
        private float _joinHitchWindowRemaining;
        private float _joinHitchMaxFrameMs;
        private int _joinHitchFrames;
        private int _joinHitchMembers;
        private uint _joinHitchBubbleId;
        private uint _joinHitchEpoch;
        private RelayStampedEnvelopeMsg _pendingFutureWaveBase;
        private NetPeer _pendingFutureWaveBasePeer;
        private float _pendingFutureWaveBaseAt;

        private void DeliverStampedCrestSample(RelayStampedEnvelopeMsg env, NetPeer peer)
        {
            byte[] data = env.InnerPayload ?? System.Array.Empty<byte>();
            var reader = new LiteNetLib.Utils.NetDataReader(data, 0, data.Length);
            var sample = Protocol.ReadBody(env.InnerMsgType, reader);
            if (sample != null && reader.AvailableBytes == 0)
                _session.RaiseGameMessageInternal(env.InnerMsgType, sample, peer);
        }

        private void DrainPendingFutureWaveBase(CoopSessionContext authority)
        {
            var env = _pendingFutureWaveBase;
            var peer = _pendingFutureWaveBasePeer;
            float age = UnityEngine.Time.unscaledTime - _pendingFutureWaveBaseAt;
            _pendingFutureWaveBase = null;
            _pendingFutureWaveBasePeer = null;
            _pendingFutureWaveBaseAt = 0f;
            if (env == null || peer == null || age > 2.0f ||
                authority == null || !authority.HasBubbleAssignment || authority.IsBubbleLeader ||
                !CrestWaveRouting.MatchesFollowerRoute(env, authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId))
                return;
            DeliverStampedCrestSample(env, peer);
        }

        public BubblesDedicatedModule(DedicatedClientSession session) => _session = session;
        public override string ModuleId => "core.bubbles";

        internal static bool HasAddedMember(uint[] previous, uint[] next, uint localNetId)
        {
            if (next == null || next.Length == 0) return false;
            for (int i = 0; i < next.Length; i++)
            {
                uint id = next[i];
                if (id == 0u || id == localNetId) continue;
                if (previous == null || System.Array.IndexOf(previous, id) < 0) return true;
            }
            return false;
        }

        private void FlushJoinHitchWindow()
        {
            if (_joinHitchFrames > 0)
            {
                Plugin.Logger?.LogInfo("[Bubble] Join frame window BubbleId=" + _joinHitchBubbleId +
                    " Epoch=" + _joinHitchEpoch + " Members=" + _joinHitchMembers +
                    " MaxFrameMs=" + (int)System.Math.Round(_joinHitchMaxFrameMs) +
                    " Frames=" + _joinHitchFrames);
            }
            _joinHitchWindowRemaining = 0f;
            _joinHitchMaxFrameMs = 0f;
            _joinHitchFrames = 0;
        }

        private void BeginJoinHitchWindow(uint bubbleId, uint epoch, int memberCount)
        {
            if (_joinHitchWindowRemaining > 0f && _joinHitchFrames > 0)
                FlushJoinHitchWindow();
            _joinHitchBubbleId = bubbleId;
            _joinHitchEpoch = epoch;
            _joinHitchMembers = memberCount;
            _joinHitchWindowRemaining = JoinHitchWindowSec;
            _joinHitchMaxFrameMs = 0f;
            _joinHitchFrames = 0;
        }

        private void TickJoinHitchWindow(float dt)
        {
            if (_joinHitchWindowRemaining <= 0f) return;
            float frameSec = dt;
            try
            {
                float unscaled = UnityEngine.Time.unscaledDeltaTime;
                if (unscaled > 0f) frameSec = unscaled;
            }
            catch { }
            if (frameSec < 0f) frameSec = 0f;
            float frameMs = frameSec * 1000f;
            if (frameMs > _joinHitchMaxFrameMs) _joinHitchMaxFrameMs = frameMs;
            _joinHitchFrames++;
            _joinHitchWindowRemaining -= frameSec > 0f ? frameSec : 0.016f;
            if (_joinHitchWindowRemaining <= 0f)
                FlushJoinHitchWindow();
        }

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            router.Register(MsgType.BubbleAssign, (msg, _) =>
            {
                var assign = (BubbleAssignMsg)msg;
                if (_session.SupportsDeckHandoverFence != (assign.PendingHandoverBoatIndices != null) ||
                    _session.SupportsBubbleModProducers != assign.ProducerFeatures.HasValue) return;
                var authority = _session.AuthorityInternal;
                bool hadAssignment = authority.HasBubbleAssignment;
                uint oldBubble = authority.ActiveBubbleId, oldEpoch = authority.ActiveBubbleEpoch, oldLeader = authority.LeaderNetId;
                uint[] oldMembers = _session.Bubbles.CopyMemberNetIds();
                bool promoted = assign.LeaderNetId != 0u && assign.LeaderNetId == _session.AssignedNetId;
                _session.Bubbles.ScopedAuthorityEnabled = _session.SupportsScopedAuthorityV1;
                bool accepted = _session.Bubbles.OnBubbleAssign(assign, _session.AssignedNetId, isDedicatedClient: true);
                // A rejected route must not reach mod callbacks or change the simulated vessel roster.
                if (!accepted) return;
                bool authorityRouteChanged = !hadAssignment || oldBubble != authority.ActiveBubbleId ||
                    oldEpoch != authority.ActiveBubbleEpoch || oldLeader != authority.LeaderNetId;
                _session.InstallAnchorAssignment(assign, authorityRouteChanged);
                if (authorityRouteChanged)
                {
                    _session.WaveSlewer.Clear();
                    CoopBehaviour.Instance?.Items?.OnKeepsakeHandRouteChanged();
                }
                _session.PruneScopedOffers();
                _session.FarBoats.OnAssignment();
                CoopBehaviour.Instance?.Items?.ObserveShoreDropRoute(authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId);
                CoopBehaviour.Instance?.Items?.ObservePublicScrollRoute(authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId);
                bool memberAdded = hadAssignment &&
                    HasAddedMember(oldMembers, assign.MemberNetIds, _session.AssignedNetId);
                if (memberAdded)
                    BeginJoinHitchWindow(authority.ActiveBubbleId, authority.ActiveBubbleEpoch,
                        assign.MemberNetIds != null ? assign.MemberNetIds.Length : 0);
                bool itemProducerChanged = oldBubble != authority.ActiveBubbleId || oldLeader != authority.LeaderNetId;
                bool itemRouteChanged = itemProducerChanged || oldEpoch != authority.ActiveBubbleEpoch;
                if (_session.SupportsScopedItemStreams && authority.HasBubbleAssignment)
                {
                    if (itemRouteChanged)
                    {
                        var coop = CoopBehaviour.Instance;
                        coop?.Items?.OnScopedInstrumentRouteChanged(itemProducerChanged);
                        coop?.WindTotem?.OnScopedOrbRouteChanged(itemProducerChanged, authority.IsBubbleLeader);
                        coop?.Charts?.OnScopedChartRouteChanged(itemProducerChanged, authority.IsBubbleLeader,
                            oldBubble, oldEpoch, authority.ActiveBubbleId, authority.ActiveBubbleEpoch);
                    }
                    else if (memberAdded && authority.IsBubbleLeader)
                    {
                        // Same authority epoch: keep active gates intact; push instrument state for the newcomer.
                        // Charts and wind totem orbs are requested by the newcomer via itemProducerChanged.
                        CoopBehaviour.Instance?.Items?.ResyncInstruments();
                    }
                }
                if (NpcBoatRouting.ProducerChanged(oldBubble, oldLeader, authority.ActiveBubbleId, authority.LeaderNetId))
                {
                    CoopBehaviour.Instance?.NpcBoats?.OnDedicatedProducerChanged();
                    CoopBehaviour.Instance?.Env?.OnDedicatedProducerChanged();
                }
                if (authority.IsBubbleLeader && authority.HasBubbleAssignment &&
                    (authority.ActiveBubbleId != oldBubble || authority.ActiveBubbleEpoch != oldEpoch ||
                     authority.LeaderNetId != oldLeader || memberAdded))
                {
                    CoopBehaviour.Instance?.NpcBoats?.QueueDedicatedBaseline();
                    CoopBehaviour.Instance?.CrestWater?.SendWavePhasesNow();
                }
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
                DrainPendingFutureWaveBase(authority);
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
                if (ScopedItemStreams.IsOriginState(env.InnerMsgType))
                {
                    var authority = _session.AuthorityInternal;
                    if ((env.InnerMsgType != MsgType.AnchorState && !_session.SupportsScopedItemStreams) || !_session.IsServerPeer(peer) ||
                        _session.State != DedicatedClientState.Playing || !authority.HasBubbleAssignment ||
                        authority.IsBubbleLeader || !ScopedItemStreams.IsCurrentState(env, authority.ActiveBubbleId,
                            authority.ActiveBubbleEpoch, authority.LeaderNetId))
                        return;
                    byte[] bytes = env.InnerPayload;
                    var reader = new LiteNetLib.Utils.NetDataReader(bytes, 0, bytes.Length);
                    var itemState = Protocol.ReadBody(env.InnerMsgType, reader);
                    if (itemState is AnchorStateMsg anchor)
                    {
                        anchor.RememberOrigin(env);
                        if (!_session.IsCurrentAnchorWriter(anchor)) return;
                    }
                    if (itemState != null && reader.AvailableBytes == 0)
                        _session.Bubbles.RunWithEnvelopeSender(env.TrueSenderNetId,
                            () => _session.RaiseGameMessageInternal(env.InnerMsgType, itemState, peer));
                    return;
                }
                if (CrestWaveRouting.IsLegacyStream(env.InnerMsgType))
                {
                    var authority = _session.AuthorityInternal;
                    if (!_session.IsServerPeer(peer) || _session.State != DedicatedClientState.Playing)
                        return;
                    if (!authority.HasBubbleAssignment || authority.IsBubbleLeader ||
                        !CrestWaveRouting.MatchesFollowerRoute(env, authority.ActiveBubbleId, authority.ActiveBubbleEpoch, authority.LeaderNetId))
                    {
                        // Channel 2 (WavePhases) can arrive slightly ahead of Channel 0 (BubbleAssign)
                        // on a handover/merge/join. Buffer one fresh base for any other bubble or newer
                        // epoch (BubbleEpoch is per-bubble, not global) and drain on BubbleAssign.
                        if (env.InnerMsgType == MsgType.WavePhases &&
                            env.BubbleId != 0u && env.BubbleEpoch != 0u &&
                            env.TrueSenderNetId != 0u && env.TrueSenderNetId != _session.AssignedNetId &&
                            (!authority.HasBubbleAssignment ||
                             env.BubbleId != authority.ActiveBubbleId ||
                             env.BubbleEpoch > authority.ActiveBubbleEpoch))
                        {
                            _pendingFutureWaveBase = env;
                            _pendingFutureWaveBasePeer = peer;
                            _pendingFutureWaveBaseAt = UnityEngine.Time.unscaledTime;
                        }
                        return;
                    }
                    DeliverStampedCrestSample(env, peer);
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
            TickJoinHitchWindow(dt);
            if (_session.State == DedicatedClientState.Playing)
                _session.Bubbles.Tick(dt, _session.CurrentStreamTick, _session.Send);
        }

        public override void OnTeardown()
        {
            _joinHitchWindowRemaining = 0f;
            _joinHitchMaxFrameMs = 0f;
            _joinHitchFrames = 0;
            _pendingFutureWaveBase = null;
            _pendingFutureWaveBasePeer = null;
            _pendingFutureWaveBaseAt = 0f;
            _session.Bubbles.Clear();
        }
    }
}
