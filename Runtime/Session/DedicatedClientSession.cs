using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BepInEx;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public enum DedicatedClientState : byte
    {
        Idle = 0,
        Connecting = 1,
        Handshaking = 2,
        FetchingTemplate = 3,
        LoadingBootstrap = 4,
        WaitingCatchUp = 5,
        Playing = 6,
        Failed = 7,
        WaitingSpawnSelection = 8,
        CheckingMods = 9,
        WaitingLiveGrant = 10,
    }

    /// <summary>
    /// Client session controller for connecting directly to standalone SailwindCoop.Server
    /// instances over LiteNetLib 4 channels, synthesizing bootstrap state into slot6.save,
    /// and driving local Bubble Authority / Handover / FarBoat / Crest slewing modules.
    /// </summary>
    public sealed partial class DedicatedClientSession : INetEventListener, IDisposable
    {
        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        private readonly CrestWaterSync _crestWater;
        private readonly NetClock _clock;

        private NetManager _net;
        private SecureClientLogin _secure;
        private NetPeer _serverPeer;
        private ClientIdentity _identity;
        private int _coopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
        private string _playerName = "Player";
        private string _avatar = "";
        private string _passcode = "";
        private string _lastKnownTemplateSha = "";
        private uint _subscriptionId;
        private uint _maxBarrierSeq;
        private readonly HashSet<uint> _receivedBarrierSeqs = new HashSet<uint>();
        private readonly DedicatedJoinAttempt _joinAttempt = new DedicatedJoinAttempt(() => Time.realtimeSinceStartup);
        private bool _joinCommitted;
        internal long JoinTicket => _joinAttempt.Ticket;
        internal byte[] ServerPublicKey => _secure?.ServerPublicKey;
        // Asked before anything about the player is sent. False stops the login.
        internal Func<byte[], bool> ServerKeyGate;
        internal bool SecureLoginFailed { get; private set; }
        internal bool WorldChangedDuringJoin { get; private set; }
        internal long NextJoinTicket => _joinAttempt.NextTicket;
        internal bool IsCurrentJoin(long ticket) => _joinAttempt.IsCurrent(ticket);
        internal void NotifyWorldSceneStarted(long ticket) => _joinAttempt.SceneStarted(ticket);
        internal void MissingScenePrefab(long ticket, int slot)
        {
            if (IsCurrentJoin(ticket))
                EndLink("missing-scene-prefab", "Item prefab #" + slot +
                    " did not load. Check the required mods and their assets, then retry.");
        }
        internal void NativeBootstrapLoadFailed(long ticket, string detail)
        {
            if (IsCurrentJoin(ticket)) EndLink("native-bootstrap-load-failed", detail);
        }
        internal bool IsApplyingJoinCatchUp(NetPeer peer) =>
            _joinAttempt.IsApplyingCatchUp && (!SupportsScopedAuthorityV1 || _projectingScopedJoin) &&
            State == DedicatedClientState.Playing && IsServerPeer(peer);
        internal Action<DedicatedJoinResult> OnJoinFinished;

        private void ReportJoinResult(DedicatedJoinResult? result)
        {
            if (!result.HasValue) return;
            var ended = result.Value;
            if (OnJoinFinished != null)
                OnJoinFinished(ended);
            else if (ended.Outcome == DedicatedJoinOutcome.ReloadRequired)
                OnFastReconnectFallbackRequired?.Invoke(ended.Detail);
            else if (ended.Outcome == DedicatedJoinOutcome.Failed || ended.Outcome == DedicatedJoinOutcome.TimedOut)
                OnDisconnected?.Invoke(ended.Detail);
        }

        // All pre-ready terminal signals go through the same gate, including
        // engine timeouts when the link is still alive. A failure after a
        // completed join is a distinct, established-session disconnect.
        private void EndLink(string stopReason, string detail, DedicatedJoinOutcome outcome = DedicatedJoinOutcome.Failed,
            bool preserveHouseScene = false, bool preserveRelayLoss = false, Func<bool> finishDrainedGuest = null)
        {
            if (_stopping || _disposed || (!_joinAttempt.Pending && !IsActive)) return;
            bool failed = outcome != DedicatedJoinOutcome.ReloadRequired;
            if (failed) LastError = detail;
            var join = _joinAttempt.End(JoinTicket, outcome, detail);
            try { StopCore(stopReason, failed, preserveHouseScene, preserveRelayLoss); }
            finally
            {
                if (join.HasValue) ReportJoinResult(join);
                else if (finishDrainedGuest?.Invoke() != true) OnDisconnected?.Invoke(detail);
            }
        }

        private bool ConnectFailed(string stopReason, string detail)
        {
            EndLink(stopReason, detail);
            return false;
        }
        private long _helloSendLocalTick;
        private float _timeSyncTimer;
        private readonly TimeSyncMsg _periodicTimeSync = new TimeSyncMsg();
        private readonly DedicatedLinkProbeWindow _linkProbes = new DedicatedLinkProbeWindow();
        internal DedicatedProbeStatus LinkProbeStatus => _linkProbes.Status;
        private float _characterSyncTimer;
        private bool _offeredNativeShelfCheckout;
        private ModCapabilityEntry[] _cachedCapabilities;
        private bool _stopping;
        private bool _disposed;

        private struct PendingModBaseline
        {
            public MsgType Type;
            public INetMessage Message;
            public NetPeer Peer;
            public byte Channel;
        }
        private readonly List<PendingModBaseline> _pendingModBaselines = new List<PendingModBaseline>();
        private bool _economyAuthorityReceived;
        private bool _characterOnDisconnect;

        public ClientBootstrapSynthesizer Bootstrap { get; }
        public BubbleClientController Bubbles { get; }
        public VesselHandoverClient Handovers { get; }
        public FarBoatRenderer FarBoats { get; }
        public DedicatedModuleRegistry Modules { get; }
        public ClientItemLedger ItemLedger { get; }
        internal string LocalPlayerName => _playerName;
        public CrestPhaseSlewer WaveSlewer { get; }

        public DedicatedClientState State { get; private set; } = DedicatedClientState.Idle;
        internal readonly ClientAcceptanceTelemetry Telemetry = new ClientAcceptanceTelemetry();
        public bool IsActive => State != DedicatedClientState.Idle && State != DedicatedClientState.Failed;
        public bool IsConnected => _serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected;
        public bool IsServerPeer(NetPeer peer) => peer != null && ReferenceEquals(peer, _serverPeer);
        public bool ReceivingUnreliable { get; private set; }
        public int LatencyMs { get; private set; }
        private string _lastSocketError = "";
        private CoopLog.Repeat _socketFailures;
        public float SilenceMs => _serverPeer != null ? _serverPeer.TimeSinceLastPacket : 0f;

        // Raw LiteNetLib diagnostics: ACK gaps and sent datagrams are not a UDP loss ratio.
        public bool SampleTrafficStats(out long sent, out long lost)
        {
            if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
            {
                sent = _serverPeer.Statistics.PacketsSent;
                lost = _serverPeer.Statistics.PacketLoss;
                return true;
            }
            sent = 0L;
            lost = 0L;
            return false;
        }
        public string Host { get; private set; } = "";
        public int Port { get; private set; }
        public string WorldId { get; private set; } = "";
        public ulong WorldEpoch { get; private set; }
        internal string TemplateSha256 => _lastKnownTemplateSha;
        public ulong SessionId { get; private set; }
        public uint AssignedNetId { get; private set; }
        public Guid PlayerId { get; private set; }
        public long ServerTick { get; private set; }
        // ServerTick is the last handshake/time-sync observation. Pose samples,
        // handovers and checkpoints must share the advancing NetClock timeline.
        internal long CurrentStreamTick => _clock != null ? _clock.ServerTick : ServerTick;
        public bool SupportsTradeBookQuotes { get; private set; }
        public bool SupportsCrestVisual { get; private set; }
        internal bool SupportsCrestAtomicFollowerClock { get; private set; }
        internal bool SupportsCargoStorageAge { get; private set; }
        internal bool SupportsAuthoritativeCargoCarrierFees { get; private set; }
        internal bool SupportsStampedBoatState { get; private set; }
        internal bool SupportsStampedNpcBoats { get; private set; }
        internal bool SupportsDeckHandoverFence { get; private set; }
        internal bool SupportsAtomicStarterSet { get; private set; }
        internal bool SupportsBubbleModProducers { get; private set; }
        internal bool SupportsCrewPreparedMissionDelivery { get; private set; }
        internal bool SupportsReleasedMissionDelivery { get; private set; }
        internal bool SupportsWorldContentScrollPresentation { get; private set; }
        private bool _offeredWorldContentScrollPresentation;
        internal bool SupportsPreparedMissionReputationFence { get; private set; }
        internal bool NoMissionDeadline { get; private set; }
        internal bool SupportsBoundMissionCargo { get; private set; }
        internal bool SupportsCanonicalMissionAcceptV1 { get; private set; }
        private bool _offeredAtomicMissionOffice;
        internal bool SupportsAtomicMissionOffice => SupportsCanonicalMissionAcceptV1 && _offeredAtomicMissionOffice;
        internal bool SupportsAtomicNativeShipyard { get; private set; }
        internal bool SupportsLegacyRefitReceipts { get; private set; }
        private bool _offeredLegacyRefitReceipts;
        private bool _offeredAtomicNativeShipyard, _offeredNativeShipyardLeaseContinuity;
        private bool _nativeShipyardLeaseContinuity;
        internal bool SupportsDedicatedCaulk { get; private set; }
        private ulong? _preparedMissionPortMask;
        internal bool HasMissionPortPolicy => _preparedMissionPortMask.HasValue;
        internal bool CanPrepareMissionPorts(int origin, int destination) =>
            _preparedMissionPortMask.HasValue && MissionPortPolicy.Allows(_preparedMissionPortMask.Value, origin, destination);
        private ulong _appliedMissionReputationGeneration;
        internal bool SupportsVanillaWarehouseStockFence { get; private set; }
        internal bool SupportsVanillaWarehouseCheckout { get; private set; }
        internal bool SupportsAuthoritativeCargoTrade { get; private set; }
        internal bool SupportsCargoPriceGrid { get; private set; }
        internal bool SupportsAtomicCargoCredit { get; private set; }
        internal bool SupportsNativeCargoQuotes { get; private set; }
        internal bool SupportsCreditPayoff => SupportsNativeCargoQuotes && SupportsAtomicCargoCredit &&
            (EffectiveModFeatures & ModFeatures.EconomyCreditPayoff124) != 0;
        internal bool SupportsVerifiedCargoCondition { get; private set; }
        internal DedicatedCargoTradeModule CargoTrade { get; }
        internal DedicatedCarrierModule Carrier { get; }
        public bool AllowSteamFriendJoin { get; private set; }
        public ModFeatures EffectiveModFeatures { get; private set; }
        public string ServerPublicEndpoint { get; private set; } = "";
        public bool IsEconomyAuthority { get; private set; }
        // Active only while an Embedded Steam Relay tunnel is bound; ordinary UDP sessions report false / 0.
        public bool OverSteam => HasBoundEmbeddedRelay;
        public ulong SteamHostId => HasBoundEmbeddedRelay ? _embeddedRelayTarget.Account : 0UL;
        public bool SkipDiskStageForLocalHost
        {
            get => Bootstrap.SkipDiskStage;
            set => Bootstrap.SkipDiskStage = value;
        }
        internal bool IsLocalEmbeddedOwner { get; set; }
        public SpawnGrantMsg PendingSpawnGrant { get; private set; }
        internal VesselLifecycleStateMsg PendingPanelLanding;
        private uint _playerPoseEpoch;
        internal uint PlayerPoseEpoch
        {
            get => _playerPoseEpoch;
            set
            {
                if (PendingPanelLanding != null && (value == 0 || value != _playerPoseEpoch))
                {
                    PendingPanelLanding = null;
                    VesselRelocationRunner.Cancel();
                }
                _playerPoseEpoch = value;
            }
        }
        public SpawnOptionsMsg PendingSpawnOptions { get; private set; }
        public LegacyGuestReadResult PendingLegacyProfile { get; private set; }
        public LegacyProfileDecision PendingLegacyDecision { get; private set; }
        public bool NeedsLegacyProfileDecision =>
            State == DedicatedClientState.WaitingSpawnSelection &&
            PendingSpawnOptions != null &&
            PendingLegacyDecision == LegacyProfileDecision.Undecided;
        public CrewRosterStateMsg LatestCrewRoster { get; private set; }
        private float _nextVesselRosterRequestAt;
        public event Action<CrewRosterStateMsg> OnCrewRosterUpdated;
        public event Action<bool> OnEconomyAuthorityChanged;
        public string LastError { get; private set; } = "";
        internal string LastDisconnectReason { get; private set; } = "";
        public RejectReason LastRejectReason { get; private set; } = RejectReason.None;
        // Session-only: never store a remote admin token in preferences, bookmarks or logs.
        internal string EnteredAdminToken { get; set; } = "";
        public string LastAdminCommandResult { get; private set; } = "";
        internal DedicatedAdminReplyHistory AdminReplies { get; } = new DedicatedAdminReplyHistory();
        public int LastAdminResultVersion { get; private set; }
        public bool InPlaceReconnectMode { get; private set; }
        public string InPlaceExpectedWorldId { get; private set; } = "";
        public Guid InPlaceExpectedPlayerId { get; private set; }
        private string _inPlaceExpectedTemplateSha = "";
        private ulong _inPlaceExpectedWorldEpoch;
        private double _inPlaceDisconnectedAt;

        public Action<MsgType, INetMessage, NetPeer> OnGameMessage;
        public Action<int, SpawnGrantMsg> OnWorldLoadRequested;
        public Action<DedicatedClientSession> OnInPlaceReconnectCompleted;
        public Action<string> OnFastReconnectFallbackRequired;
        public Action<string> OnDisconnected;
        internal bool RetryableTransportFailure { get; private set; }
        public Action<string> OnAdminCommandResult;
        public Action<ModManifestMsg> OnModManifestReceived;
        private ModManifestReceiver _manifestReceiver;
#if !THUNDERSTORE
        public Action<ModFileChunkMsg> OnModFileChunkReceived;
        public Action<ModFileEndMsg> OnModFileEndReceived;
#endif

        public void ArmInPlaceReconnect(string expectedWorldId, Guid expectedPlayerId, string expectedTemplateSha,
            ulong expectedWorldEpoch, double disconnectedAt)
        {
            InPlaceReconnectMode = true;
            InPlaceExpectedWorldId = expectedWorldId ?? "";
            InPlaceExpectedPlayerId = expectedPlayerId;
            _inPlaceExpectedTemplateSha = expectedTemplateSha ?? "";
            _inPlaceExpectedWorldEpoch = expectedWorldEpoch;
            _inPlaceDisconnectedAt = disconnectedAt;
            if (_joinAttempt.Pending)
                Telemetry.MarkJoinReconnect(JoinTicket);
        }

        internal CoopSessionContext AuthorityInternal => _authority;
        internal CrestWaterSync CrestWaterInternal => _crestWater;
        internal void RaiseGameMessageInternal(MsgType type, INetMessage msg, NetPeer peer)
            => OnGameMessage?.Invoke(type, msg, peer);

        public DedicatedClientSession(CoopSessionContext authority, BoatSync boats, CrestWaterSync crestWater, NetClock clock = null)
        {
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
            _boats = boats;
            _crestWater = crestWater;
            _clock = clock;

            Bootstrap = new ClientBootstrapSynthesizer { NativeProjectionError = CheckNativeProjection };
            Bubbles = new BubbleClientController(_authority, _boats, this);
            Handovers = new VesselHandoverClient(_authority, _boats, Bubbles);
            FarBoats = new FarBoatRenderer(_authority, Bubbles.Lifecycle);
            WaveSlewer = new CrestPhaseSlewer(clock);
            Modules = new DedicatedModuleRegistry(msg => Plugin.Logger?.LogWarning(msg));
            ItemLedger = new ClientItemLedger();

            Modules.Register(new WaveSlewerDedicatedModule(this));
            Modules.Register(new FarBoatsDedicatedModule(this));
            Modules.Register(new HandoversDedicatedModule(this));
            Modules.Register(new BubblesDedicatedModule(this));
            CargoTrade = new DedicatedCargoTradeModule(this);
            Modules.Register(CargoTrade);
            Carrier = new DedicatedCarrierModule(this);
            Modules.Register(Carrier);
        }

        public bool Connect(string host, int port, string playerName, string avatar, int coopSlot, string passcode = "")
        {
            Stop("reconnect", failed: false, preserveHouseScene: !IsActive);
            ClearEmbeddedRelayHistory();
            _joinAttempt.Begin();
            RetryableTransportFailure = false;
            LastRejectReason = RejectReason.None;
            LastDisconnectReason = "";

            if (!JoinPreferences.TryNormalizeHost(host?.Trim(), out host) || port < 1 || port > 65535)
                return ConnectFailed("invalid-address", "Enter a valid host address and port (1..65535).");

            if (!IsolatedUnityQa.AllowsEndpoint(host))
                return ConnectFailed("private-fixture-address", "This private QA client only connects to 127.0.0.1.");
            return ConnectCore(host.Trim(), port, playerName, avatar, coopSlot, passcode);
        }

        // Kept as a compatibility surface; standalone servers listen on UDP, not Steam relay.
        public bool ConnectSteam(ulong hostSteamId, string playerName, string avatar, int coopSlot, string passcode = "")
            => false;

        private bool ConnectCore(
            string host,
            int port,
            string playerName,
            string avatar,
            int coopSlot,
            string passcode)
        {
            try
            {
                EnsureIdentityLoaded();
            }
            catch (Exception e)
            {
                return ConnectFailed("client-identity-error", "Could not load client identity: " + e.Message);
            }

            Host = host;
            Port = port;
            ReleaseSteamInvite();
            string trimmedName = string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim();
            _playerName = trimmedName.Length > 128 ? trimmedName.Substring(0, 128) : trimmedName;
            string rawAvatar = avatar ?? "";
            _avatar = rawAvatar.Length > BubbleWire.MaxAvatarChars ? "npc:auto" : rawAvatar;
            // A guest must never stage a remote save in a vanilla slot. The in-place
            // embedded owner is the only caller that keeps its current world on disk.
            _coopSlot = IsLocalEmbeddedOwner && SkipDiskStageForLocalHost
                ? CoopSettingsLogic.ClampSaveSlot(coopSlot)
                : CoopSettingsLogic.DedicatedCoopSaveSlot;
            _passcode = passcode ?? "";
            if (!BetterFishingCompat.TryPrepareCoop(out string betterFishingError))
                return ConnectFailed("better-fishing-not-ready", betterFishingError);
            if (!RadRefinementsCompat.TryPrepareCoop(out string radError))
                return ConnectFailed("rad-refinements-not-ready", radError);
            _cachedCapabilities = CollectCapabilitiesWithRuntimeFlags();
            ResetPerConnectSessionFields();

            _secure = new SecureClientLogin();
            _net = new NetManager(this, _secure.Layer)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 15,
                DisconnectTimeout = 45000,
                AutoRecycle = false,
                UnconnectedMessagesEnabled = false,
                EnableStatistics = true,
            };

            // Only a failed UDP start/dial or an unexpected disconnect is a
            // transport retry. A failed world projection cannot reuse the scene.
            RetryableTransportFailure = true;
            try
            {
                bool socketStarted;
                if (IsolatedUnityQa.FixtureBuild)
                {
                    _net.IPv6Enabled = false;
                    socketStarted = _net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);
                }
                else socketStarted = _net.Start();
                if (!socketStarted)
                    return ConnectFailed("socket-start-failed", "Could not start UDP client socket.");
                State = DedicatedClientState.Connecting;
                _serverPeer = IsolatedUnityQa.FixtureBuild
                    ? _net.Connect(new IPEndPoint(IPAddress.Loopback, Port), LiteNetLibWorldTransport.ConnectionKey)
                    : _net.Connect(Host, Port, LiteNetLibWorldTransport.ConnectionKey);
            }
            catch (Exception e)
            {
                return ConnectFailed("socket-connect-failed", "Could not initiate connection: " + e.Message);
            }
            if (_serverPeer == null)
                return ConnectFailed("connect-returned-null", "Could not initiate connection to " + Host + ":" + Port + ".");

            RetryableTransportFailure = false;
            Telemetry.BeginJoinAttempt(JoinTicket, IsLocalEmbeddedOwner, InPlaceReconnectMode);
            Plugin.Logger?.LogInfo("[Dedicated] Connecting to " + Host + ":" + Port + " as " + _playerName);
            return true;
        }

        public void PollAndTick(float dt)
        {
            if (_disposed) return;
            if (IsActive && !LocalInstanceSlot.IsActiveOwnerLease(Bootstrap.ProfileLease))
            {
                EndLink("profile-unavailable", LocalInstanceSlot.ProfileUnavailable);
                return;
            }
            long ticket = JoinTicket;
            PollNativeConsumption();
            if (ticket != JoinTicket) return;

            _linkProbes.BeginPoll(_clock?.LocalTick ?? 0L, JoinTicket, SessionId,
                _clock != null && _joinCommitted && State == DedicatedClientState.Playing && IsConnected &&
                GameState.playing && !GameState.currentlyLoading && CoopBehaviour.Instance?.LinkWarningsSuspended != true);
            PumpEmbeddedRelay();
            if (ticket != JoinTicket || !IsActive) return;
            if (_net != null && _net.IsRunning)
                _net.PollEvents();
            if (ticket == JoinTicket) PumpEmbeddedRelay();

            if (ticket != JoinTicket || !IsActive) return;
            string expired = _joinAttempt.DeadlineFailure();
            if (expired != null)
            {
                EndLink("join-timeout", expired, DedicatedJoinOutcome.TimedOut, preserveHouseScene: InPlaceReconnectMode);
                return;
            }
            if(SupportsAdminWorkbenchV1 && HasPublishedWorldSession && _bodyPresentationTicket!=JoinTicket &&
                SendWorkbenchEnvelope(AdminBodyFlightWire.PeerHello())) _bodyPresentationTicket=JoinTicket;
            TickAdminWeather();
            TickAdminSupport();
            TickAdminPlayerMove();
            TickAdminDirectTeleport();
            TickAdminDeckTeleport();
            if(ticket!=JoinTicket||!IsActive)return;
            TickItemTemplates();
            if (ticket != JoinTicket || !IsActive) return;
            TickGiveVesselWitness();
            TickSteamInvite();
            TickNativeRescue();
            TickHandTransfer();
            if (ticket != JoinTicket || !IsActive) return;
            TickPreparedMissionBook();
            TickNativeShelfCheckout();
            if (_pendingShelf != null && !IsCurrentShelfClick(_pendingShelf)) CancelPendingShelf();

            if (dt > 0f)
            {
                Modules.TickFrame(dt);

                if (ticket == JoinTicket && HasPublishedWorldSession)
                {
                    TickNativeOnsenPurchase(dt);
                    TickNativeWater();
                    _timeSyncTimer += dt;
                    if (_timeSyncTimer >= 1f)
                    {
                        _timeSyncTimer = 0f;
                        _periodicTimeSync.ClientSendTick = _clock != null
                            ? _clock.LocalTick : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        Send(_periodicTimeSync, DeliveryMethod.Unreliable);
                    }
                    _characterSyncTimer += dt;
                    if (_characterSyncTimer >= 12f || TryPlanMushroomSample())
                    {
                        _characterSyncTimer = 0f;
                        FlushCharacterState(force: false);
                    }
                }
            }
        }

        public void TickFixed(float dt)
        {
            if (_disposed || !HasPublishedWorldSession || dt <= 0f)
                return;
            Modules.TickFixed(dt);
        }

        internal void PollNetworkOnce()
        {
            if (!_stopping && _net != null)
                _net.PollEvents();
        }

        // Bounded main-thread wait for the last messages of a session that is about to stop.
        internal void WaitForQueuedSends()
        {
            if (!_stopping && _net != null && IsConnected) WaitForQueuedSends(_net, _serverPeer);
        }

        internal static void WaitForQueuedSends(NetManager net, NetPeer peer)
        {
            // A message leaves the queue before its datagram is written, so always allow a second pass.
            for (int pass = 0; pass < 6; pass++)
            {
                net.TriggerUpdate();
                System.Threading.Thread.Sleep(10);
                if (pass > 0 && peer.GetPacketsCountInReliableQueue(PeerExt.InteractiveChannel, true) == 0) return;
            }
        }

        internal void FlushToServerNow(out BubbleCheckpointMsg checkpoint, out PlayerCharacterStateMsg charState, bool forceCharacter = true)
        {
            checkpoint = null;
            charState = null;
            if (!HasPublishedWorldSession || !IsConnected)
                return;
            if (Bubbles != null)
            {
                long tick = _clock != null ? _clock.ServerTick : ServerTick;
                Bubbles.SendCheckpointNow(tick, Send, out checkpoint);
            }
            charState = SendCharacterStateAndReturn(forceCharacter);
        }

        internal void FlushBubbleCheckpointNow()
        {
            if (!HasPublishedWorldSession || !IsConnected || Bubbles == null)
                return;
            long tick = _clock != null ? _clock.ServerTick : ServerTick;
            Bubbles.SendCheckpointNow(tick, Send);
        }

        public void FlushCharacterState(bool force = false)
        {
            _ = SendCharacterStateAndReturn(force);
        }

        private PlayerCharacterStateMsg SendCharacterStateAndReturn(bool force)
        {
            var msg = CaptureCharacterState(force);
            try
            {
                if (msg != null)
                {
                    if (SupportsNativeConsumption)
                    {
                        if (SendNativeConsumptionEnvelope(NativeConsumptionWire.EncodeSample(msg)))
                            ObserveMushroomSampleSent(msg);
                    }
                    else Send(msg, DeliveryMethod.ReliableOrdered);
                }
                return msg;
            }
            catch { return null; }
        }

        internal bool CanProjectFreightPenalty => SupportsBoundMissionCargo && SupportsCrewPreparedMissionDelivery &&
            SupportsPreparedMissionReputationFence && _appliedMissionReputationGeneration != 0 &&
            PlayerReputation.GetSaveData()?.Length == CrewMissionStateMsg.NativeReputationRegions;

        internal bool ApplyPreparedMissionReputation(ulong generation, int[] regions)
        {
            if (!SupportsPreparedMissionReputationFence || generation <= _appliedMissionReputationGeneration ||
                regions == null || regions.Length != CrewMissionStateMsg.NativeReputationRegions)
                return false;
            try
            {
                // Sailwind 1.0.2 PlayerReputation.Init allocates exactly four native
                // slots. Do not copy the wider eight-slot character wire vector.
                var local = PlayerReputation.GetSaveData();
                if (local == null || local.Length != regions.Length) return false;
                for (int i = 0; i < regions.Length; i++)
                {
                    if (local[i] == regions[i]) continue;
                    PlayerReputation.LoadReputation((int[])regions.Clone());
                    break;
                }
                _appliedMissionReputationGeneration = generation;
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Dedicated] Prepared mission reputation projection: " + ex.Message);
                return false;
            }
        }

        private PlayerCharacterStateMsg CaptureCharacterState(bool force, bool departing = false)
        {
            if (!IsConnected || !_joinCommitted || State != DedicatedClientState.Playing || !GameState.playing ||
                GameState.currentlyLoading || _nativeRecoveryHeld || _pendingMushroomOperation != 0)
                return null;
            if (!force && GameState.recovering)
                return null;
            try
            {
                var msg = new PlayerCharacterStateMsg
                {
                    Food = PlayerNeeds.food,
                    FoodDebt = PlayerNeeds.foodDebt,
                    Water = PlayerNeeds.water,
                    Sleep = PlayerNeeds.sleep,
                    SleepDebt = PlayerNeeds.sleepDebt,
                    Vitamins = Mathf.Max(0.01f, PlayerNeeds.vitamins),
                    Protein = Mathf.Max(0.01f, PlayerNeeds.protein),
                    Alcohol = PlayerNeeds.alcohol,
                    TobaccoWhite = PlayerTobacco.instance != null ? PlayerTobacco.instance.white : 0f,
                    TobaccoGreen = PlayerTobacco.instance != null ? PlayerTobacco.instance.green : 0f,
                    TobaccoBlack = PlayerTobacco.instance != null ? PlayerTobacco.instance.black : 0f,
                    TobaccoBrown = PlayerTobacco.instance != null ? PlayerTobacco.instance.brown : 0f,
                    LastVisitedPort = GameState.lastVisitedPort != null ? (short)GameState.lastVisitedPort.portIndex : (short)-1,
                };
                int[] rep = null;
                try { rep = PlayerReputation.GetSaveData(); } catch { }
                if (rep != null)
                {
                    for (int i = 0; i < rep.Length && i < PlayerCharacterStateMsg.ReputationSlotCount; i++)
                        msg.Reputation[i] = rep[i];
                    if (SupportsPreparedMissionReputationFence && rep.Length == CrewMissionStateMsg.NativeReputationRegions)
                        msg.ReputationGeneration = _appliedMissionReputationGeneration;
                }
                StampNativeConsumption(msg, departing);
                return msg;
            }
            catch { return null; }
        }

        public void Send(INetMessage msg, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (msg == null || _serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected ||
                !CanSendScopedMessage(msg) || ItemSync.Instance?.BlockHandoverItemMessage(msg) == true) return;
            if (msg is SpawnObjectMsg spawn && spawn.Kind == (byte)NetObjKind.Item && spawn.InstanceId > 0 &&
                !CanPublishPrefab(spawn.PrefabIndex)) return;
            if (msg is ItemStateMsg state && state.InstanceId > 0 && !CanPublishPrefab(state.PrefabIndex)) return;
            if (TrySendScopedItemStream(msg, method) || TrySendNativeRescueSample(msg, method) || TrySendScopedPose(msg, method)) return;
            if (msg is ModStateWriteMsg modWrite && modWrite.WriteMode == ModStateWriteMode.DurableWalTransaction &&
                modWrite.ClientRequestGuid != Guid.Empty && modWrite.Ops != null && modWrite.Ops.Length > 0)
                Telemetry.BeginOperation(modWrite.ClientRequestGuid);
            PeerExt.Send(_serverPeer, msg, method);
            if (msg is WorldAdminEnvelopeMsg water && water.SubType == NativeWaterCommitWire.IntentSubtype &&
                NativeWaterCommitWire.TryIntent(water, out var intent))
                LastSentNativeWaterIntent = intent;
#if EMBEDDED_OWNER_UNITY_QA
            if (method == DeliveryMethod.ReliableOrdered && State == DedicatedClientState.CheckingMods &&
                IsServerPeer(PrivateQaIncomingManifestPeer) && msg is ModSyncResultMsg mods &&
                mods.Decision == ModSyncDecision.Proceed)
                _privateQaProceedSendReturned = true;
#endif
            // The one-shot handshake uses a different message, so it remains
            // an RTT sample without entering the gameplay reply window.
            if (method == DeliveryMethod.Unreliable && _clock != null && ReferenceEquals(msg, _periodicTimeSync))
                _linkProbes.RecordQueued(JoinTicket, SessionId, _periodicTimeSync.ClientSendTick);
        }

        // A queued native cargo spawn is not an authoritative acknowledgement.
        // Report whether this exact reliable packet was dispatched, rather than
        // marking it sent when the ordinary void Send skipped a blocked deck.
        internal bool TrySendBoundFreightSpawn(SpawnObjectMsg msg)
        {
            if (msg == null || !CanPublishPrefab(msg.PrefabIndex) || msg.FreightId == Guid.Empty || !SupportsBoundMissionCargo ||
                !HasPublishedWorldSession || !IsConnected || !CanSendScopedMessage(msg) ||
                ItemSync.Instance?.BlockHandoverItemMessage(msg) == true) return false;
            PeerExt.Send(_serverPeer, msg, DeliveryMethod.ReliableOrdered);
            return true;
        }

        // A QueryId wait is opened only after this exact cut has queued its reliable
        // request. This is a local dispatch result, not a server acknowledgement.
        internal bool TrySendSwapLureSlotQuery(in SwapLureQueryCut expected)
        {
            if (!HasPublishedWorldSession || !IsConnected || !ReferenceEquals(CoopBehaviour.Instance?.Dedicated, this) ||
                AssignedNetId == 0 || !SwapLureWire.ValidId(expected.Rod) || _authority?.HasBubbleAssignment != true)
                return false;
            var current = new SwapLureQueryCut(SessionId, JoinTicket, WorldEpoch,
                _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, expected.Rod);
            if (!current.Equals(expected)) return false;
            var msg = new ModPacketReliableMsg
            {
                RoutingTarget = ModRoutingTarget.ToWorldServer, ModId = SwapLureWire.ModId,
                MessageId = SwapLureWire.QueryId, PeerNetId = AssignedNetId, BubbleEpoch = expected.BubbleEpoch,
                Payload = SwapLureWire.WrapIngress(expected.Bubble, expected.BubbleEpoch, BitConverter.GetBytes(expected.Rod))
            };
            if (!CanSendScopedMessage(msg) || ItemSync.Instance?.BlockHandoverItemMessage(msg) == true) return false;
            PeerExt.Send(_serverPeer, msg, DeliveryMethod.ReliableOrdered);
            return true;
        }
        internal bool CanSendReliableItemState(ItemStateMsg state, ulong expectedSession, long expectedTicket,
            uint expectedBubble, uint expectedEpoch)
        {
            if (state == null || state.InstanceId <= 0 || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected)
                return false;
            if (State != DedicatedClientState.Playing || SessionId != expectedSession || JoinTicket != expectedTicket ||
                _authority == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader ||
                _authority.ActiveBubbleId != expectedBubble || _authority.ActiveBubbleEpoch != expectedEpoch)
                return false;
            if (SupportsScopedItemStreams && ScopedItemStreams.IsStream(MsgType.ItemState) && !_joinCommitted)
                return false;
            return CanPublishPrefab(state.PrefabIndex) &&
                   CanSendScopedMessage(state) &&
                   ItemSync.Instance?.BlockHandoverItemMessage(state) != true;
        }

        internal bool TrySendReliableItemState(ItemStateMsg state, ulong expectedSession, long expectedTicket,
            uint expectedBubble, uint expectedEpoch)
        {
            if (!CanSendReliableItemState(state, expectedSession, expectedTicket, expectedBubble, expectedEpoch))
                return false;
            try
            {
                if (SupportsScopedItemStreams && ScopedItemStreams.IsStream(MsgType.ItemState))
                {
                    var writer = _scopedItemStreamOut ?? (_scopedItemStreamOut = new NetDataWriter());
                    if (!ScopedItemStreams.TryWrite(writer, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, AssignedNetId, state))
                        return false;
                    if (_serverPeer.SendWritten(writer, DeliveryMethod.ReliableOrdered))
                        PeerExt.ReportOversized(MsgType.RelayStampedEnvelope, writer.Length);
                    return true;
                }
                PeerExt.Send(_serverPeer, state, DeliveryMethod.ReliableOrdered);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal bool SendWalletTransfer(MoneyTransferMsg msg) => msg != null &&
            HasPublishedWorldSession && IsConnected && CanSendScopedMessage(msg) &&
            _serverPeer.SendDedicatedWalletTransfer(msg);

        internal bool SendOfficeWages(WorldAdminEnvelopeMsg msg) => SendMarketEnvelope(msg);

        internal bool SendMarketEnvelope(WorldAdminEnvelopeMsg msg)
        {
            if (msg == null || _serverPeer?.ConnectionState != ConnectionState.Connected ||
                !CanSendScopedMessage(msg)) return false;
            // Market observations, wallet deltas and their requests use one reliable ordered lane.
            _serverPeer.Send(Protocol.WriteShared(msg), PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, msg.Payload.Length + 7);
            return true;
        }

        public bool SendAdminCommand(WorldAdminSubType subType, string arg = "", string adminToken = "")
        {
            if (!HasPublishedWorldSession || !IsConnected || AdminReplies.CommandPending)
                return false;

            string safeToken = (adminToken ?? "").Replace("\r", "").Replace("\n", "").Trim();
            string body = "token:" + safeToken + "\n" + (arg ?? "");
            byte[] payload = Encoding.UTF8.GetBytes(body);
            if (payload.Length > BubbleWire.MaxEnvelopeBytes)
                return false;

            var envelope = new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)subType,
                Payload = payload,
            };
            if (_serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected ||
                !CanSendScopedMessage(envelope))
                return false;

            Send(envelope, DeliveryMethod.ReliableOrdered);
            return AdminReplies.TryBeginCommand(Time.unscaledTime, subType == WorldAdminSubType.PauseToggle);
        }

        public void Stop(string reason, bool failed = false, bool preserveHouseScene = false)
        {
            if (_stopping) return;
            var join = _joinAttempt.End(JoinTicket, DedicatedJoinOutcome.Cancelled, reason);
            try { StopCore(reason, failed, preserveHouseScene); }
            finally { ReportJoinResult(join); }
        }

        private void StopCore(string reason, bool failed, bool preserveHouseScene, bool preserveRelayLoss = false)
        {
            if (_stopping) return;
#if EMBEDDED_OWNER_UNITY_QA
            RetirePreparedPrivateQaGuestIdentity();
#endif
            // A raw transport drop may bypass the rescue timeout/rejoin branch.
            // Never reuse an avatar that could still stand on the pre-commit support.
            if (_nativeRecoveryHeld && _nativeRescue != null && _nativeRescue.Ticket != Guid.Empty)
            {
                CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
                preserveHouseScene = false;
            }
            _stopping = true;
            _manifestReceiver = null;
            EnteredAdminToken = "";
            LastAdminCommandResult = "";
            AdminReplies.Clear();
            ResetAdminWorkbench();
            bool resetHouseScene = !SkipDiskStageForLocalHost && !InPlaceReconnectMode;
            VirtualCrewLocalBinding departingCrew = null;
            try
            {
                // Capture while the old captain is identifiable, before any scoped state or endpoint is reset.
                departingCrew = VirtualCrewCompat.BeforeDedicatedStop(this);
                ReleaseSteamInvite();
                // Keep the recovery fence until the terminal packet is captured. Resetting
                // now would send a pre-commit avatar without a stamp on raw transport loss.
                ResetScopedJoin();
                SupportsTradeBookQuotes = false;
                SupportsCrestAtomicFollowerClock = false;
                SupportsAuthoritativeCargoTrade = false;
                _preparedMissionPortMask = null;
                NoMissionDeadline = SupportsBoundMissionCargo = SupportsPreparedMissionReputationFence = SupportsCanonicalMissionAcceptV1 = false;
                _appliedMissionReputationGeneration = 0;
                ResetPreparedMissionBook();
                SupportsReleasedMissionDelivery = SupportsCrewPreparedMissionDelivery = false;
                SupportsWorldContentScrollPresentation = _offeredWorldContentScrollPresentation = false;
                SupportsVanillaWarehouseStockFence = SupportsVanillaWarehouseCheckout = false;
                SupportsAtomicStarterSet = false;
                SupportsVerifiedCargoCondition = SupportsStampedBoatState = SupportsStampedNpcBoats = SupportsDeckHandoverFence = SupportsBubbleModProducers = SupportsVanillaExchange = false;
                SupportsExactMoneyOffers = SupportsHandTransfers = SupportsDedicatedCaulk = false;
                _pendingExchange = null;
                ResetNativeOnsen();
            ResetNativeWater();
                ResetShelfReservations();
                _offeredNativeShelfCheckout = false;
                SupportsAuthoritativeCargoCarrierFees = SupportsCargoStorageAge = false;
                SupportsAtomicCargoCredit = SupportsCargoPriceGrid = SupportsNativeCargoQuotes = false;
                AllowSteamFriendJoin = false;

                if (_net != null)
                {
                    bool terminalSent = false;
                    try
                    {
                        if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                        {
                            var terminal = !failed && _characterOnDisconnect
                                ? CaptureCharacterState(force: true, departing: true) : null;
                            if (terminal != null)
                            {
                                // LiteNetLib sends its disconnect packet immediately. A
                                // queued application message can vanish when Stop closes.
                                if (SupportsNativeRescueV2) StampNativeRescueCharacter(terminal);
                                _serverPeer.Disconnect(CharacterDepartureWire.Write(terminal));
                                terminalSent = true;
                            }
                        }
                    }
                    catch { }
                    if (!terminalSent)
                    {
                        try
                        {
                            if (IsConnected)
                            {
                                FlushCharacterState(force: true);
                                Send(new DisconnectMsg { Reason = reason ?? "disconnect" }, DeliveryMethod.ReliableOrdered);
                            }
                        }
                        catch { }
                    }
                    if (_net.IsRunning) _net.Stop(sendDisconnectMessages: !terminalSent);
                    _net = null;
                }
                StopEmbeddedRelayOnSessionTeardown(preserveRelayLoss);
                Telemetry.AbandonJoinAttempt(JoinTicket);
                Telemetry.MarkAllActiveOperationsUncertain();
                ResetNativeRescueClient();
                ResetHandTransfer();
                ResetScopedItemStreams();
                ResetNativeConsumption();
                _characterOnDisconnect = false;
                _joinCommitted = false;
                _linkProbes.Reset();
                _serverPeer = null;
                _passcode = "";

                Bootstrap.Reset();
                InPlaceReconnectMode = false;
                InPlaceExpectedWorldId = "";
                InPlaceExpectedPlayerId = Guid.Empty;
                _inPlaceExpectedTemplateSha = "";
                _inPlaceExpectedWorldEpoch = 0UL;
                _inPlaceDisconnectedAt = 0.0;
                if (!preserveHouseScene)
                    HouseOwnershipSync.Clear(resetScene: resetHouseScene);
                Modules.TeardownAll();
                ItemLedger.Clear();
                _boats?.Clear();
                _crestWater?.Clear();
                _authority.Reset();
                _clock?.Reset();

                WorldId = "";
                WorldEpoch = 0UL;
                _lastKnownTemplateSha = "";
                SessionId = 0UL;
                PlayerPoseEpoch = 0;
                AssignedNetId = 0u;
                ServerTick = 0L;
                PendingSpawnGrant = null;
                PendingSpawnOptions = null;
                PendingLegacyProfile = null;
                PendingLegacyDecision = LegacyProfileDecision.NotApplicable;
                LatestCrewRoster = null;
                ItemOwnership.Clear();
                IsEconomyAuthority = false;
                _economyAuthorityReceived = false;
                _subscriptionId = 0u;
                _maxBarrierSeq = 0u;
                _receivedBarrierSeqs.Clear();
                _pendingModBaselines.Clear();
                EffectiveModFeatures = ModFeatures.None;
                ServerPublicEndpoint = "";
                LatencyMs = 0;
                _lastSocketError = "";
                _socketFailures = default;
                ReceivingUnreliable = false;

            }
            finally
            {
                // Invalidate the sender even if a cleanup hook throws. Its
                // transport callbacks must not report a second terminal event.
                State = failed ? DedicatedClientState.Failed : DedicatedClientState.Idle;
                try { VirtualCrewCompat.AfterDedicatedStop(departingCrew); }
                finally { _stopping = false; }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
#if EMBEDDED_OWNER_UNITY_QA
            RetirePreparedPrivateQaGuestIdentity();
#endif
            try { Stop("dispose", failed: false); }
            finally { ClearEmbeddedRelayHistory(); }
        }

        private void ResetPerConnectSessionFields()
        {
            _manifestReceiver = null;
            // A new connection has no negotiated grant, even if the previous cleanup was interrupted.
            SecureLoginFailed = false;
            WorldChangedDuringJoin = false;
            EffectiveModFeatures = ModFeatures.None;
            WorldId = "";
            WorldEpoch = 0UL;
            SessionId = 0UL;
            PlayerPoseEpoch = 0;
            AssignedNetId = 0u;
            ResetScopedItemStreams();
            ServerTick = 0L;
            SupportsCrestAtomicFollowerClock = false;
            SupportsTradeBookQuotes = false;
            SupportsAuthoritativeCargoTrade = false;
            _preparedMissionPortMask = null;
            NoMissionDeadline = SupportsBoundMissionCargo = SupportsPreparedMissionReputationFence = SupportsCanonicalMissionAcceptV1 = false;
            _appliedMissionReputationGeneration = 0;
            ResetPreparedMissionBook();
            SupportsReleasedMissionDelivery = SupportsCrewPreparedMissionDelivery = false;
            SupportsWorldContentScrollPresentation = _offeredWorldContentScrollPresentation = false;
            SupportsVanillaWarehouseStockFence = SupportsVanillaWarehouseCheckout = false;
            SupportsAtomicStarterSet = false;
            SupportsVerifiedCargoCondition = SupportsStampedBoatState = SupportsStampedNpcBoats = SupportsDeckHandoverFence = SupportsBubbleModProducers = SupportsVanillaExchange = false;
            SupportsExactMoneyOffers = SupportsHandTransfers = SupportsDedicatedCaulk = false;
            ResetNativeConsumption();
            _pendingExchange = null;
            ResetNativeOnsen();
            ResetNativeWater();
            ResetShelfReservations();
            _offeredNativeShelfCheckout = false;
            SupportsAuthoritativeCargoCarrierFees = SupportsCargoStorageAge = false;
            SupportsAtomicCargoCredit = SupportsCargoPriceGrid = SupportsNativeCargoQuotes = false;
            AllowSteamFriendJoin = false;
            PendingSpawnGrant = null;
            PendingSpawnOptions = null;
            PendingLegacyProfile = null;
            PendingLegacyDecision = LegacyProfileDecision.NotApplicable;
            LatestCrewRoster = null;
            _nextVesselRosterRequestAt = 0f;
            ItemOwnership.Clear();
            ItemLedger.Clear();
            _subscriptionId = 0u;
            _maxBarrierSeq = 0u;
            _timeSyncTimer = 0f;
            _linkProbes.Reset();
            _characterSyncTimer = 0f;
            LastError = "";
            LastAdminCommandResult = "";
            IsEconomyAuthority = false;
            _economyAuthorityReceived = false;

            Bootstrap.Reset();
            NetTrafficStats.Reset();
        }

        public void InvalidateIdentity()
        {
            if (IsActive) return;
#if EMBEDDED_OWNER_UNITY_QA
            RetirePreparedPrivateQaGuestIdentity();
#endif
            _identity = null;
            PlayerId = Guid.Empty;
        }

        public bool TryGetCurrentSlotPlayerId(out Guid playerId)
        {
            lock (LocalInstanceSlot.Gate)
            {
                playerId = Guid.Empty;
                var lease = LocalInstanceSlot.ReadActiveOwnerLease();
                if (lease == null || (_identity != null && Bootstrap.ProfileLease != null && Bootstrap.ProfileLease != lease))
                    return false;
                if (_identity != null && _identity.PlayerId != Guid.Empty
#if EMBEDDED_OWNER_UNITY_QA
                    && !HasPreparedPrivateQaGuestIdentity
#endif
                    )
                {
                    playerId = _identity.PlayerId;
                    return true;
                }
                string path = ResolveIdentityKeyPath(out _);
                return IdentityCrypto.TryReadKeyFilePlayerId(path, out playerId);
            }
        }

        private static string ResolveIdentityKeyPath(out string fileName)
        {
            string baseDir = !string.IsNullOrWhiteSpace(CoopPaths.ProfileRoot) ? CoopPaths.ProfileRoot : Path.GetTempPath();
            int slot = LocalInstanceSlot.CurrentSlot;
            fileName = LocalInstanceSlot.FormatSlotFileName("coop_identity.key", slot);
            return Path.Combine(baseDir, "SailwindCoop", fileName);
        }

        private void EnsureIdentityLoaded()
        {
#if EMBEDDED_OWNER_UNITY_QA
            // A pre-Connect observation must not supply a past signing key
            // to the normal path if its on-disk primary changed meanwhile.
            RetirePreparedPrivateQaGuestIdentity();
#endif
            lock (LocalInstanceSlot.Gate)
            {
                var lease = LocalInstanceSlot.ReadActiveOwnerLease();
                if (lease == null || (_identity != null && Bootstrap.ProfileLease != null && Bootstrap.ProfileLease != lease))
                    throw new InvalidOperationException(LocalInstanceSlot.ProfileUnavailable);
                Bootstrap.BindProfile(lease);
                if (_identity != null) return;
                string path = ResolveIdentityKeyPath(out string fileName);
#if EMBEDDED_OWNER_UNITY_QA
                _identity = LoadPrivateQaIdentityWithOrigin(CoopPaths.ProfileRoot, path, out var origin);
#else
                _identity = IdentityCrypto.LoadOrCreateKeyFile(path);
#endif
                PlayerId = _identity.PlayerId;
#if EMBEDDED_OWNER_UNITY_QA
                ObservePrivateQaGuestCache(CoopPaths.ProfileRoot, origin);
#endif
                if (LocalInstanceSlot.CurrentSlot > 0)
                    Plugin.Logger.LogInfo("[DedicatedClient] Multi-instance slot " + LocalInstanceSlot.CurrentSlot + ": using identity " + fileName);
            }
        }

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            if (_stopping || State != DedicatedClientState.Connecting || !IsServerPeer(peer)) return;
            State = DedicatedClientState.Handshaking;
            _helloSendLocalTick = _clock != null ? _clock.LocalTick : 0L;
            Modules.NotifyConnected();

            Send(SecureClientLogin.FirstHello(), DeliveryMethod.ReliableOrdered);
        }

        // False when the message is consumed or the login has ended.
        private bool ReceiveSecureLogin(NetPeer peer, INetMessage msg)
        {
            string failure = _secure.Receive(peer, msg, ServerKeyGate, out var reply);
            if (failure == null)
            {
                if (reply != null) Send(reply, DeliveryMethod.ReliableOrdered);
                return !(msg is SecureOfferMsg);
            }
            SecureLoginFailed = true;
            EndLink(failure, failure == SecureClientLogin.ServerKeyRefused
                ? "The key of this server could not be verified against known_servers.txt." : "Could not establish a secure connection to this server.");
            return false;
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_stopping || !IsActive || !IsServerPeer(peer)) return;
            var payload = TryReadDisconnectPayload(disconnectInfo);
            var finishDrain = disconnectInfo.Reason == DisconnectReason.RemoteConnectionClose
                ? CaptureWorldServerDrainDeparture(peer, payload) : null;
            if (string.IsNullOrEmpty(LastError))
                LastError = "Disconnected from dedicated server (" + disconnectInfo.Reason + ").";
            bool preserveHouseScene = (_joinCommitted || InPlaceReconnectMode) &&
                LastRejectReason == RejectReason.None && string.IsNullOrEmpty(LastDisconnectReason) &&
                disconnectInfo.Reason != DisconnectReason.RemoteConnectionClose;
            RetryableTransportFailure = preserveHouseScene && disconnectInfo.Reason != DisconnectReason.ConnectionRejected;
            EndLink("peer-disconnected:" + disconnectInfo.Reason, LastError, preserveHouseScene: preserveHouseScene,
                finishDrainedGuest: finishDrain);
        }

        private DisconnectMsg TryReadDisconnectPayload(DisconnectInfo info)
        {
            try
            {
                var data = info.AdditionalData;
                if (data == null || data.EndOfData) return null;
                MsgType type = Protocol.PeekType(data);
                if (type == MsgType.Reject && Protocol.ReadBody(type, data) is RejectMsg rej)
                {
                    LastRejectReason = rej.Reason;
                    string detail = string.IsNullOrEmpty(rej.Detail) ? rej.Reason.ToString() : rej.Detail;
                    LastError = "Rejected (" + rej.Reason + "): " + detail;
                }
                else if (type == MsgType.Disconnect && Protocol.ReadBody(type, data) is DisconnectMsg disc && !string.IsNullOrEmpty(disc.Reason))
                {
                    LastDisconnectReason = LastError = disc.Reason;
                    if (data.EndOfData) return disc;
                }
            }
            catch { }
            return null;
        }

        // Reserved numbers of the removed Classic mode. They have no codec and must not enter the join mailbox.
        private static bool IsRetiredHostInput(MsgType type) =>
            type == MsgType.SaveSnapshotBegin || type == MsgType.SaveSnapshotChunk ||
            type == MsgType.SaveSnapshotEnd || type == MsgType.ClientWorldLoaded || type == MsgType.PauseRequest;

        private static bool IsModWorldOperationReceiptLane(byte channel, DeliveryMethod method) =>
            channel == PeerExt.InteractiveChannel && method == DeliveryMethod.ReliableOrdered;

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            bool prevUnreliable = ReceivingUnreliable;
            ReceivingUnreliable = deliveryMethod == DeliveryMethod.Unreliable;
            try
            {
                if (_stopping || !IsActive || !IsServerPeer(peer) || reader.AvailableBytes < 1) return;
                MsgType type = Protocol.PeekType(reader);
                if (IsRetiredHostInput(type)) return; // Do not decode or buffer this on any lane.
                if (SupportsStampedBoatState && type == MsgType.BoatState) return;
                if (type == MsgType.AnchorState || (SupportsScopedItemStreams && ScopedItemStreams.IsStream(type))) return;
                if (SupportsScopedAuthorityV1 && type == MsgType.VesselHandoverFreeze &&
                    (channelNumber != PeerExt.InteractiveChannel || deliveryMethod != DeliveryMethod.ReliableOrdered)) return;
                int packetBytes = reader.AvailableBytes + 1;
                NetTrafficStats.RecordRecv(type, packetBytes);
                INetMessage msg = Protocol.ReadBody(type, reader);
                if (msg == null || !ReceiveSecureLogin(peer, msg)) return;
                if (msg is ItemRequestMsg scrollPresentation && scrollPresentation.Action == ItemAction.ScrollPresentation)
                {
                    if (!SupportsWorldContentScrollPresentation || !reader.EndOfData || scrollPresentation.IsInteraction ||
                        !IsServerPeer(peer) || channelNumber != PeerExt.InteractiveChannel || deliveryMethod != DeliveryMethod.ReliableOrdered) return;
                    HandleWorldContentScrollPresentationPacket(scrollPresentation, peer, channelNumber, deliveryMethod, packetBytes);
                    return; // Direct server-only presentation, never a generic gameplay or peer command.
                }
                if (msg is DisconnectMsg drain && drain.Reason == DisconnectMsg.WorldServerDrainReason &&
                    reader.EndOfData && channelNumber == PeerExt.InteractiveChannel && deliveryMethod == DeliveryMethod.ReliableOrdered)
                {
                    var finishDrain = CaptureWorldServerDrainDeparture(peer, drain);
                    LastDisconnectReason = LastError = drain.Reason;
                    EndLink("server-disconnected", LastError, finishDrainedGuest: finishDrain);
                    return;
                }
                // Keep the transaction result on the same ordered interactive lane as its writer.
                if (msg is ModPacketReliableMsg lurePacket && lurePacket.ModId == SwapLureWire.ModId &&
                    (!IsServerPeer(peer) || !IsModWorldOperationReceiptLane(channelNumber, deliveryMethod))) return;
                if (msg is ModPacketReliableMsg operationPacket &&
                    operationPacket.MessageId == ModWorldOperationWire.ResponseId &&
                    SailwindCoop.ModApi.ModApiRuntime.IsWorldOperationMessage(operationPacket.ModId, operationPacket.MessageId) &&
                    !IsModWorldOperationReceiptLane(channelNumber, deliveryMethod)) return;
                if (msg is OperationReceiptMsg opReceipt && opReceipt.ClientRequestGuid != Guid.Empty)
                    Telemetry.CompleteOperation(opReceipt.ClientRequestGuid, opReceipt.Status);
                if(msg is WorldAdminEnvelopeMsg move&&AdminPlayerMoveControl.IsSubtype(move.SubType)){
                    if(IsServerPeer(peer)&&reader.EndOfData&&channelNumber==PeerExt.InteractiveChannel&&deliveryMethod==DeliveryMethod.ReliableOrdered&&SupportsAdminWorkbenchV1&&HasPublishedWorldSession)
                        ReceiveAdminPlayerMove(move);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg deck&&AdminDeckTeleportWire.IsSubtype(deck.SubType)){
                    if(deck.SubType!=AdminDeckTeleportWire.AckSubtype&&deck.SubType!=AdminDeckTeleportWire.DrainSubtype&&IsServerPeer(peer)&&reader.EndOfData&&
                        channelNumber==PeerExt.InteractiveChannel&&deliveryMethod==DeliveryMethod.ReliableOrdered&&SupportsAdminWorkbenchV1&&HasPublishedWorldSession)
                        ReceiveDeckTeleport(deck);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg direct&&AdminPlayerTeleportWire.IsSubtype(direct.SubType)){
                    if(direct.SubType!=AdminPlayerTeleportWire.AckSubtype&&IsServerPeer(peer)&&reader.EndOfData&&
                        channelNumber==PeerExt.InteractiveChannel&&deliveryMethod==DeliveryMethod.ReliableOrdered&&SupportsAdminWorkbenchV1&&HasPublishedWorldSession)
                        ReceiveDirectTeleport(direct);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg support && support.SubType==AdminSupportWire.Subtype)
                {
                    if(IsServerPeer(peer)&&reader.EndOfData&&channelNumber==PeerExt.InteractiveChannel&&deliveryMethod==DeliveryMethod.ReliableOrdered&&
                        SupportsAdminWorkbenchV1&&HasPublishedWorldSession) ReceiveAdminSupport(support);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg supportReport && supportReport.SubType==SupportReportWire.Subtype)
                {
                    if(IsServerPeer(peer)&&reader.EndOfData&&channelNumber==PeerExt.InteractiveChannel&&deliveryMethod==DeliveryMethod.ReliableOrdered&&
                        SupportsAdminWorkbenchV1&&HasPublishedWorldSession) ReceiveSupportReport(supportReport);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg vault && vault.SubType==AdminQuarantineWire.ProjectionSubtype)
                {
                    if(SupportsAdminQuarantine && reader.EndOfData && channelNumber==PeerExt.InteractiveChannel &&
                        deliveryMethod==DeliveryMethod.ReliableOrdered) ReceiveAdminQuarantineProjection(vault,peer);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg edge&&(edge.SubType==AdminBodyFlightWire.MarketFence||edge.SubType==AdminBodyFlightWire.Released||edge.SubType==AdminBodyFlightWire.ReleaseRequest))
                {
                    if(IsServerPeer(peer)&&reader.EndOfData&&deliveryMethod==DeliveryMethod.ReliableOrdered&&SupportsAdminWorkbenchV1&&HasPublishedWorldSession&&
                        (edge.SubType==AdminBodyFlightWire.MarketFence&&channelNumber==PeerExt.MarketChannel||
                        edge.SubType==AdminBodyFlightWire.Released&&channelNumber==PeerExt.InteractiveChannel))
                        CoopBehaviour.Instance?.ConfirmAdminBodyControl(this,edge);
                    return;
                }
                if(msg is WorldAdminEnvelopeMsg bodyReturn && bodyReturn.SubType==AdminBodyFlightWire.ReturnNotice)
                {
                    if(IsServerPeer(peer)&&reader.EndOfData&&channelNumber==PeerExt.InteractiveChannel&&deliveryMethod==DeliveryMethod.ReliableOrdered&&
                        SupportsAdminWorkbenchV1&&HasPublishedWorldSession&&bodyReturn.Payload?.Length==16)
                        CoopBehaviour.Instance?.ReturnAdminBodyFlight(this,new Guid(bodyReturn.Payload));
                    return;
                }
                if (msg is WorldAdminEnvelopeMsg workbench && AdminWorkbenchWire.IsSubtype(workbench.SubType))
                {
                    if (workbench.SubType == AdminWorkbenchWire.ReplySubtype && reader.EndOfData &&
                        channelNumber == PeerExt.InteractiveChannel && deliveryMethod == DeliveryMethod.ReliableOrdered &&
                        SupportsAdminWorkbenchV1 && HasPublishedWorldSession)
                    {
                        if(!ReceiveGiveVesselWitness(workbench)) AdminWorkbench.Receive(workbench);
                    }
                    return; // Separate typed lane, not the legacy F8 reply history or replay buffers.
                }
                if (msg is WorldAdminEnvelopeMsg weather && weather.SubType == AdminWeatherWire.DirectiveSubtype)
                {
                    if (reader.EndOfData && channelNumber == PeerExt.InteractiveChannel &&
                        deliveryMethod == DeliveryMethod.ReliableOrdered)
                        ReceiveAdminWeatherDirective(weather);
                    return;
                }
                if (msg is WorldAdminEnvelopeMsg chartMsg && chartMsg.SubType == DeckChartWire.Subtype)
                {
                    if (DeckCharts && channelNumber == PeerExt.MarketChannel && deliveryMethod == DeliveryMethod.ReliableOrdered)
                    {
                        if (State == DedicatedClientState.Playing && _joinCommitted)
                        {
                            if (DeckChartWire.Read(chartMsg, out var chart))
                                ChartSync.Instance?.ReceiveDeckChart(chart);
                        }
                        else if (SupportsScopedAuthorityV1 && !_joinCommitted && _joinAttempt.Pending)
                        {
                            HandleScopedPacket(type, msg, peer, channelNumber, deliveryMethod, packetBytes);
                        }
                    }
                    return;
                }
                if (msg is WorldAdminEnvelopeMsg water && water.SubType >= NativeWaterCommitWire.IntentSubtype &&
                    water.SubType <= NativeWaterCommitWire.DetachedSubtype)
                {
                    byte lane = water.SubType == NativeWaterCommitWire.IntentSubtype ? PeerExt.InteractiveChannel : PeerExt.MarketChannel;
                    bool joinEndpoint = !_joinCommitted && water.SubType == NativeWaterCommitWire.DetachedSubtype &&
                        channelNumber == PeerExt.InteractiveChannel;
                    if (!RequiresAtomicNativeWater || deliveryMethod != DeliveryMethod.ReliableOrdered ||
                        (channelNumber != lane && !joinEndpoint) || water.SubType == NativeWaterCommitWire.ProposalSubtype)
                        return;
                    if (!_joinCommitted && SupportsScopedAuthorityV1 && _joinAttempt.Pending)
                    {
                        // A playing peer's water receipts can pass the bulk refresh on either live lane.
                        HandleScopedPacket(type, msg, peer, channelNumber, deliveryMethod, packetBytes);
                        return;
                    }
                    if (!joinEndpoint) ReceiveNativeWater(water);
                    return;
                }
                if (msg is WorldAdminEnvelopeMsg yard && yard.SubType == ShipyardOrderWire.ReplySubtype)
                {
                    if (SupportsAtomicNativeShipyard && deliveryMethod == DeliveryMethod.ReliableOrdered &&
                        ShipyardOrderWire.TryReply(yard, out var projection) && projection.Epoch == WorldEpoch)
                    {
                        if (channelNumber == PeerExt.MarketChannel)
                            ShipyardSync.Instance?.OnAtomicShipyardReply(projection);
                        else if (_nativeShipyardLeaseContinuity && _joinCommitted &&
                            State == DedicatedClientState.Playing && channelNumber == PeerExt.InteractiveChannel &&
                            projection.Result == ShipyardOrderResult.Projection &&
                            _authority.TryGetActiveScopedLease(projection.Boat, out var paidHolder) &&
                            (paidHolder.Generation == projection.Generation || paidHolder.Generation == projection.Generation - 1u))
                            ShipyardSync.Instance?.OnAtomicShipyardAuthorityProjection(projection, paidHolder);
                    }
                    return;
                }
                if (msg is WorldAdminEnvelopeMsg history && history.SubType == (ushort)WorldAdminSubType.PreparedMissionHistory)
                {
                    if (channelNumber == PeerExt.MarketChannel && deliveryMethod == DeliveryMethod.ReliableOrdered)
                        ReceivePreparedMissionBook(history.Payload);
                    return;
                }
                // Before the scoped join buffer, so adapters know their status when the world is applied.
                if (msg is BubbleControlEnvelopeMsg statuses && statuses.SubType == (ushort)ModBubbleControlSubType.ModWorldStatusList)
                {
                    if (deliveryMethod == DeliveryMethod.ReliableOrdered && ModScopeWire.TryReadStatusList(statuses.Payload, out var statusRows))
                        ModApi.ModSyncOwnership.SetStatuses(statusRows);
                    return;
                }
                if (msg is BubbleControlEnvelopeMsg owner && owner.SubType == (ushort)ModBubbleControlSubType.ScopeAuthorityChanged)
                {
                    if (deliveryMethod == DeliveryMethod.ReliableOrdered) ModApi.ModApiRuntime.OnScopeAuthorityMessage(owner.Payload);
                    return;
                }
                if (msg is ModStateDeltaMsg modDelta)
                    ObserveMissionPortPolicy(modDelta, peer, channelNumber, deliveryMethod);
                if (!HandleNativeShelfCheckoutPacket(msg, channelNumber, deliveryMethod) &&
                    !HandleNativeConsumptionPacket(msg, peer, channelNumber, deliveryMethod) &&
                    !HandleHandTransferPacket(msg, peer, channelNumber, deliveryMethod) &&
                    !HandleNativeRescuePacket(msg, peer, channelNumber, deliveryMethod) &&
                    !HandleScopedPacket(type, msg, peer, channelNumber, deliveryMethod, packetBytes))
                    HandleMessage(type, msg, peer);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Dedicated] Packet handling failed: " + e.Message);
            }
            finally
            {
                ReceivingUnreliable = prevUnreliable;
                reader.Recycle();
            }
        }

        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            if (_stopping || !IsServerPeer(peer)) return;
            LatencyMs = Math.Max(0, latency);
            // A successful ping supersedes transient socket errors, not a server rejection.
            if (_lastSocketError.Length != 0 && LastError == _lastSocketError) LastError = "";
            _lastSocketError = "";
        }

        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            if (_stopping || !IsActive || socketError == SocketError.Success) return;
            if (string.IsNullOrEmpty(LastError) || LastError == _lastSocketError)
                LastError = _lastSocketError = "Dedicated network error: " + socketError;
            Plugin.Logger?.ReportError("[Dedicated] Network error", socketError, ref _socketFailures);
        }

        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();
    }
}
