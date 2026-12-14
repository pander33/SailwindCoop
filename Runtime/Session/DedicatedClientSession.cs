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
    }

    /// <summary>
    /// Client session controller for connecting directly to standalone SailwindCoop.Server
    /// instances over LiteNetLib 4 channels, synthesizing bootstrap state into slot6.save,
    /// and driving local Bubble Authority / Handover / FarBoat / Crest slewing modules.
    /// </summary>
    public sealed class DedicatedClientSession : INetEventListener, IDisposable
    {
        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        private readonly CrestWaterSync _crestWater;
        private readonly NetClock _clock;

        private NetManager _net;
        private NetPeer _serverPeer;
        private ClientIdentity _identity;
        private int _coopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
        private string _playerName = "Player";
        private string _avatar = "";
        private string _passcode = "";
        private string _sentCachedSha = "";
        private string _lastKnownTemplateSha = "";
        private uint _subscriptionId;
        private uint _maxBarrierSeq;
        private readonly HashSet<uint> _receivedBarrierSeqs = new HashSet<uint>();
        private bool _worldSceneLoaded;
        private long _helloSendLocalTick;
        private float _timeSyncTimer;
        private float _characterSyncTimer;
        private DatagramTunnel _tunnel;
        private bool _ownsSteamClientRelay;
        private bool _publishedDedicatedServer;
        private ulong _steamHostId;
        private ModCapabilityEntry[] _cachedCapabilities;
        private bool _stopping;
        private bool _disposed;

        private struct PendingModBaseline
        {
            public MsgType Type;
            public INetMessage Message;
            public NetPeer Peer;
        }
        private readonly List<PendingModBaseline> _pendingModBaselines = new List<PendingModBaseline>();
        private bool _economyAuthorityReceived;

        public ClientBootstrapSynthesizer Bootstrap { get; }
        public BubbleClientController Bubbles { get; }
        public VesselHandoverClient Handovers { get; }
        public FarBoatRenderer FarBoats { get; }
        public DedicatedModuleRegistry Modules { get; }
        public ClientItemLedger ItemLedger { get; }
        internal string LocalPlayerName => _playerName;
        public CrestPhaseSlewer WaveSlewer { get; }

        public DedicatedClientState State { get; private set; } = DedicatedClientState.Idle;
        public bool IsActive => State != DedicatedClientState.Idle && State != DedicatedClientState.Failed;
        public bool IsConnected => _serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected;
        public bool IsServerPeer(NetPeer peer) => peer != null && ReferenceEquals(peer, _serverPeer);
        public bool ReceivingUnreliable { get; private set; }
        public float SilenceMs => _serverPeer != null ? _serverPeer.TimeSinceLastPacket : 0f;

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
        internal string TemplateSha256 => _lastKnownTemplateSha;
        public ulong SessionId { get; private set; }
        public uint AssignedNetId { get; private set; }
        public Guid PlayerId { get; private set; }
        public long ServerTick { get; private set; }
        public bool SupportsTradeBookQuotes { get; private set; }
        public bool AllowSteamFriendJoin { get; private set; }
        public ModFeatures EffectiveModFeatures { get; private set; }
        public string ServerPublicEndpoint { get; private set; } = "";
        public bool IsEconomyAuthority { get; private set; }
        public bool OverSteam => _tunnel != null && _ownsSteamClientRelay;
        public ulong SteamHostId => _steamHostId;
        public bool SkipDiskStageForLocalHost
        {
            get => Bootstrap.SkipDiskStage;
            set => Bootstrap.SkipDiskStage = value;
        }
        internal bool IsLocalEmbeddedOwner { get; set; }
        public SpawnGrantMsg PendingSpawnGrant { get; private set; }
        public SpawnOptionsMsg PendingSpawnOptions { get; private set; }
        public CrewRosterStateMsg LatestCrewRoster { get; private set; }
        private float _nextVesselRosterRequestAt;
        public event Action<CrewRosterStateMsg> OnCrewRosterUpdated;
        public event Action<bool> OnEconomyAuthorityChanged;
        public string LastError { get; private set; } = "";
        internal string LastDisconnectReason { get; private set; } = "";
        public RejectReason LastRejectReason { get; private set; } = RejectReason.None;
        public string LastAdminCommandResult { get; private set; } = "";
        public int LastAdminResultVersion { get; private set; }
        public bool InPlaceReconnectMode { get; private set; }
        public string InPlaceExpectedWorldId { get; private set; } = "";
        public Guid InPlaceExpectedPlayerId { get; private set; }
        private string _inPlaceExpectedTemplateSha = "";
        private double _inPlaceDisconnectedAt;

        public Action<MsgType, INetMessage, NetPeer> OnGameMessage;
        public Action<int, SpawnGrantMsg> OnWorldLoadRequested;
        public Action<DedicatedClientSession> OnInPlaceReconnectCompleted;
        public Action<string> OnFastReconnectFallbackRequired;
        public Action<string> OnDisconnected;
        public Action<string> OnAdminCommandResult;
#if !THUNDERSTORE
        public Action<ModManifestMsg> OnModManifestReceived;
        public Action<ModFileChunkMsg> OnModFileChunkReceived;
        public Action<ModFileEndMsg> OnModFileEndReceived;
#endif

        public void ArmInPlaceReconnect(string expectedWorldId, Guid expectedPlayerId, string expectedTemplateSha, double disconnectedAt)
        {
            InPlaceReconnectMode = true;
            InPlaceExpectedWorldId = expectedWorldId ?? "";
            InPlaceExpectedPlayerId = expectedPlayerId;
            _inPlaceExpectedTemplateSha = expectedTemplateSha ?? "";
            _inPlaceDisconnectedAt = disconnectedAt;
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

            Bootstrap = new ClientBootstrapSynthesizer();
            Bubbles = new BubbleClientController(_authority, _boats);
            Handovers = new VesselHandoverClient(_authority, _boats, Bubbles);
            FarBoats = new FarBoatRenderer(_authority);
            WaveSlewer = new CrestPhaseSlewer();
            Modules = new DedicatedModuleRegistry(msg => Plugin.Logger?.LogWarning(msg));
            ItemLedger = new ClientItemLedger();

            Modules.Register(new WaveSlewerDedicatedModule(this));
            Modules.Register(new FarBoatsDedicatedModule(this));
            Modules.Register(new HandoversDedicatedModule(this));
            Modules.Register(new BubblesDedicatedModule(this));
        }

        public bool Connect(string host, int port, string playerName, string avatar, int coopSlot, string passcode = "")
        {
            Stop("reconnect", failed: false, preserveHouseScene: !IsActive);
            LastRejectReason = RejectReason.None;
            LastDisconnectReason = "";

            if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535)
            {
                LastError = "Enter a valid host address and port (1..65535).";
                State = DedicatedClientState.Failed;
                return false;
            }

            return ConnectCore(
                host.Trim(),
                port,
                playerName,
                avatar,
                coopSlot,
                passcode,
                tunnel: null,
                steamHostId: 0UL,
                overSteam: false);
        }

        public bool ConnectSteam(ulong hostSteamId, string playerName, string avatar, int coopSlot, string passcode = "")
        {
            Stop("reconnect", failed: false, preserveHouseScene: !IsActive);
            LastRejectReason = RejectReason.None;
            LastDisconnectReason = "";

            if (hostSteamId == 0UL)
            {
                LastError = "Enter a valid host Steam ID.";
                State = DedicatedClientState.Failed;
                return false;
            }

            IDatagramRelay relay = SteamLink.OpenClient(hostSteamId);
            if (relay == null)
            {
                string err = SteamLink.Error;
                LastError = string.IsNullOrEmpty(err) ? "Steam could not open a connection to the host." : err;
                State = DedicatedClientState.Failed;
                return false;
            }

            DatagramTunnel tunnel = null;
            int loopbackPort = 0;
            try
            {
                tunnel = new DatagramTunnel(relay);
                loopbackPort = tunnel.StartClient(hostSteamId);
                if (loopbackPort < 1 || loopbackPort > 65535)
                    throw new InvalidOperationException("DatagramTunnel returned an invalid loopback port.");
            }
            catch (Exception e)
            {
                if (tunnel != null)
                {
                    try { tunnel.Stop(); } catch { }
                }
                try { SteamLink.CloseRelay(); } catch { }
                LastError = "Could not open Steam tunnel: " + e.Message;
                State = DedicatedClientState.Failed;
                return false;
            }

            return ConnectCore(
                "127.0.0.1",
                loopbackPort,
                playerName,
                avatar,
                coopSlot,
                passcode,
                tunnel: tunnel,
                steamHostId: hostSteamId,
                overSteam: true);
        }

        private bool ConnectCore(
            string host,
            int port,
            string playerName,
            string avatar,
            int coopSlot,
            string passcode,
            DatagramTunnel tunnel,
            ulong steamHostId,
            bool overSteam)
        {
            try
            {
                EnsureIdentityLoaded();
            }
            catch (Exception e)
            {
                if (tunnel != null)
                {
                    try { tunnel.Stop(); } catch { }
                }
                if (overSteam)
                {
                    try { SteamLink.CloseRelay(); } catch { }
                }
                LastError = "Could not load client identity: " + e.Message;
                State = DedicatedClientState.Failed;
                return false;
            }

            Host = host;
            Port = port;
            _tunnel = tunnel;
            _ownsSteamClientRelay = overSteam;
            _steamHostId = steamHostId;
            _publishedDedicatedServer = false;
            string trimmedName = string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim();
            _playerName = trimmedName.Length > 128 ? trimmedName.Substring(0, 128) : trimmedName;
            string rawAvatar = avatar ?? "";
            _avatar = rawAvatar.Length > BubbleWire.MaxAvatarChars ? "npc:auto" : rawAvatar;
            _coopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
            _passcode = passcode ?? "";
            _cachedCapabilities = CollectCapabilitiesWithRuntimeFlags();
            WorldId = "";
            SessionId = 0UL;
            AssignedNetId = 0u;
            ServerTick = 0L;
            SupportsTradeBookQuotes = false;
            AllowSteamFriendJoin = false;
            PendingSpawnGrant = null;
            PendingSpawnOptions = null;
            LatestCrewRoster = null;
            _nextVesselRosterRequestAt = 0f;
            ItemOwnership.Clear();
            ItemLedger.Clear();
            _subscriptionId = 0u;
            _maxBarrierSeq = 0u;
            _timeSyncTimer = 0f;
            _characterSyncTimer = 0f;
            LastError = "";
            LastAdminCommandResult = "";
            IsEconomyAuthority = false;
            _economyAuthorityReceived = false;

            Bootstrap.Reset();

            _net = new NetManager(this)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 15,
                DisconnectTimeout = 45000,
                AutoRecycle = false,
                UnconnectedMessagesEnabled = false,
                EnableStatistics = true,
            };

            if (overSteam)
            {
                _net.MtuOverride = 1150;
                _net.ReconnectDelay = 500;
                _net.MaxConnectAttempts = 60;
            }

            if (!_net.Start())
            {
                Stop("socket-start-failed", failed: true);
                LastError = "Could not start UDP client socket.";
                return false;
            }

            _stopping = false;
            State = DedicatedClientState.Connecting;
            _serverPeer = _net.Connect(Host, Port, LiteNetLibWorldTransport.ConnectionKey);
            if (_serverPeer == null)
            {
                Stop("connect returned null", failed: true);
                LastError = overSteam
                    ? "Could not initiate Steam tunnel connection to " + steamHostId + "."
                    : "Could not initiate connection to " + Host + ":" + Port + ".";
                return false;
            }

            Plugin.Logger?.LogInfo(overSteam
                ? "[Dedicated] Connecting over Steam to " + steamHostId + " via 127.0.0.1:" + Port + " as " + _playerName
                : "[Dedicated] Connecting to " + Host + ":" + Port + " as " + _playerName);
            return true;
        }

        public void PollAndTick(float dt)
        {
            if (_disposed) return;

            if (OverSteam)
            {
                try { SteamLink.Tick(); } catch { }
                if (State == DedicatedClientState.Connecting && SteamLink.FailureIsFinal)
                {
                    string failure = SteamLink.TakeFailure();
                    LastError = string.IsNullOrEmpty(failure) ? "Steam could not reach the dedicated host." : failure;
                    Stop("steam-unreachable", failed: true);
                    OnDisconnected?.Invoke(LastError);
                    return;
                }
            }

            if (_net != null && _net.IsRunning)
                _net.PollEvents();

            if (!IsActive) return;

            if (dt > 0f)
            {
                Modules.TickFrame(dt);

                if (State == DedicatedClientState.Playing)
                {
                    _timeSyncTimer += dt;
                    if (_timeSyncTimer >= 1f)
                    {
                        _timeSyncTimer = 0f;
                        Send(new TimeSyncMsg
                        {
                            IsReply = false,
                            ClientSendTick = _clock != null ? _clock.LocalTick : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }, DeliveryMethod.Unreliable);
                    }
                    _characterSyncTimer += dt;
                    if (_characterSyncTimer >= 12f)
                    {
                        _characterSyncTimer = 0f;
                        FlushCharacterState(force: false);
                    }
                }
            }
        }

        public void TickFixed(float dt)
        {
            if (_disposed || State != DedicatedClientState.Playing || dt <= 0f)
                return;
            Modules.TickFixed(dt);
        }

        public void NotifyWorldSceneLoaded()
        {
            if (State != DedicatedClientState.WaitingCatchUp && State != DedicatedClientState.LoadingBootstrap)
                return;

            _worldSceneLoaded = true;
            TryCompleteCatchUp();
        }

        private void TryCompleteCatchUp()
        {
            if (State != DedicatedClientState.WaitingCatchUp)
                return;
            if (!_worldSceneLoaded || PendingSpawnGrant == null)
                return;

            uint[] requiredBarriers = PendingSpawnGrant.CatchUpBarrierSeq;
            if (requiredBarriers != null)
            {
                for (int i = 0; i < requiredBarriers.Length; i++)
                {
                    if (!_receivedBarrierSeqs.Contains(requiredBarriers[i]))
                        return;
                }
            }

            uint subId = _subscriptionId != 0u ? _subscriptionId : 1u;
            Send(new CatchUpAckMsg
            {
                SubscriptionId = subId,
                LastSeq = _maxBarrierSeq,
            }, DeliveryMethod.ReliableOrdered);

            bool wasInPlace = InPlaceReconnectMode;
            InPlaceReconnectMode = false;
            InPlaceExpectedWorldId = "";
            InPlaceExpectedPlayerId = Guid.Empty;
            _inPlaceExpectedTemplateSha = "";
            _inPlaceDisconnectedAt = 0.0;
            State = DedicatedClientState.Playing;
            if (wasInPlace && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                DynamicBoatCloneManager.ReconcileAllMooringsAndAnchorsInPlace(Bootstrap.LastBootstrap.Vessels);
            else if (!wasInPlace && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                DynamicBoatCloneManager.HideConflictingUnownedStarterVanillaVessels(Bootstrap.LastBootstrap.Vessels);
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop != null && coop.Items != null)
                coop.Items.FlushDeferredDedicatedBeltConsumes();
            Guid bootstrapCrewId = LatestCrewRoster != null
                ? LatestCrewRoster.CrewId
                : (Bootstrap.LastBootstrap != null && Bootstrap.LastBootstrap.Player != null ? Bootstrap.LastBootstrap.Player.CrewId : Guid.Empty);
            HouseOwnershipSync.ApplyFromBootstrap(Bootstrap.LastBootstrap, bootstrapCrewId);
            Bubbles.ApplyBootstrapSailState();
            Bubbles.ProcessPendingColdWakeups();
            if (wasInPlace)
                OnInPlaceReconnectCompleted?.Invoke(this);

            SailwindCoop.ModApi.ModApiRuntime.SeedDedicatedBootstrapVessels(Bootstrap.LastBootstrap);
            PendingModBaseline[] pendingAfter = null;
            if (_pendingModBaselines.Count > 0)
            {
                pendingAfter = _pendingModBaselines.ToArray();
                _pendingModBaselines.Clear();
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    PendingModBaseline b = pendingAfter[i];
                    if (b.Type == MsgType.ModStateBaseline &&
                        b.Message is ModStateBaselineMsg bMsg &&
                        bMsg.Reason == ModBaselineReason.WorldJoin)
                    {
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    PendingModBaseline b = pendingAfter[i];
                    if ((b.Type == MsgType.ModStateBaseline &&
                         !(b.Message is ModStateBaselineMsg bMsg && bMsg.Reason == ModBaselineReason.WorldJoin)) ||
                        b.Type == MsgType.ModStateDelta)
                    {
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
            }

            Plugin.Logger?.LogInfo("[Dedicated] Scene ready; CatchUpAck sent (Sub=" + subId + ", NetId=" + AssignedNetId + ")");
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedCatchUpComplete(WorldId, AssignedNetId, PlayerId, Bootstrap.LastBootstrap);
            Modules.NotifyWorldLoaded();

            if (pendingAfter != null)
            {
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    PendingModBaseline b = pendingAfter[i];
                    if (b.Message is ItemOwnershipMsg ownership)
                    {
                        ItemOwnership.Apply(ownership);
                        if (ownership.ItemId > 0u)
                            ItemLedger.TryUpdateOwnership(ownership.ItemId, ownership.Owner, ownership.Mode);
                    }
                    else if (b.Type != MsgType.ModStateBaseline && b.Type != MsgType.ModStateDelta)
                    {
                        if (b.Message is SpawnObjectMsg spPending && spPending.Kind == (byte)NetObjKind.Item && spPending.InstanceId > 0)
                            ItemLedger.TryAcceptSnapshot((uint)spPending.InstanceId, spPending.Revision, spPending.BoatIndex, (uint)Math.Max(0, spPending.CrateId), spPending.IsBaselineItem, explicitRestore: spPending.IsSnapshot && spPending.IsBaselineItem);
                        else if (b.Message is DespawnObjectMsg dsoPending && dsoPending.Kind == (byte)NetObjKind.Item && dsoPending.InstanceId > 0)
                            ItemLedger.MarkTombstone((uint)dsoPending.InstanceId);
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
            }
        }

        internal void PollNetworkOnce()
        {
            if (!_stopping && _net != null)
                _net.PollEvents();
        }

        internal void FlushToServerNow(out BubbleCheckpointMsg checkpoint, out PlayerCharacterStateMsg charState, bool forceCharacter = true)
        {
            checkpoint = null;
            charState = null;
            if (State != DedicatedClientState.Playing || !IsConnected)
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
            if (State != DedicatedClientState.Playing || !IsConnected || Bubbles == null)
                return;
            long tick = _clock != null ? _clock.ServerTick : ServerTick;
            Bubbles.SendCheckpointNow(tick, Send);
        }

        private static void ApplyBootstrapPlayerInPlace(PlayerRecord player)
        {
            if (player == null) return;
            try
            {
                PlayerNeeds.food = SanitizeNeed(player.Food, PlayerNeeds.food, 0f, 100f);
                PlayerNeeds.foodDebt = SanitizeNeed(player.FoodDebt, PlayerNeeds.foodDebt, 0.01f, 100f);
                PlayerNeeds.water = SanitizeNeed(player.Water, PlayerNeeds.water, 0f, 100f);
                PlayerNeeds.sleep = SanitizeNeed(player.Sleep, PlayerNeeds.sleep, 0f, 100f);
                PlayerNeeds.sleepDebt = SanitizeNeed(player.SleepDebt, PlayerNeeds.sleepDebt, 0.01f, 100f);
                PlayerNeeds.vitamins = player.HasCompletedInitialSpawn
                    ? Mathf.Max(0.01f, SanitizeNeed(player.Vitamins, 100f, 0.01f, 100f))
                    : SanitizeNeed(player.Vitamins > 0f ? player.Vitamins : 100f, 100f, 0.01f, 100f);
                PlayerNeeds.protein = player.HasCompletedInitialSpawn
                    ? Mathf.Max(0.01f, SanitizeNeed(player.Protein, 100f, 0.01f, 100f))
                    : SanitizeNeed(player.Protein > 0f ? player.Protein : 100f, 100f, 0.01f, 100f);
                PlayerNeeds.alcohol = SanitizeNeed(player.Alcohol, PlayerNeeds.alcohol, 0f, 100f);

                if (PlayerTobacco.instance != null)
                {
                    PlayerTobacco.instance.white = SanitizeNeed(player.Tobacco, PlayerTobacco.instance.white, 0f, 100f);
                    PlayerTobacco.instance.green = SanitizeNeed(player.TobaccoGreen, PlayerTobacco.instance.green, 0f, 100f);
                    PlayerTobacco.instance.black = SanitizeNeed(player.TobaccoBlack, PlayerTobacco.instance.black, 0f, 100f);
                    PlayerTobacco.instance.brown = SanitizeNeed(player.TobaccoBrown, PlayerTobacco.instance.brown, 0f, 100f);
                }

                if (player.Currencies != null && player.Currencies.Length > 0)
                {
                    if (PlayerGold.currency == null || PlayerGold.currency.Length < 4)
                        PlayerGold.currency = new int[4];
                    Array.Copy(player.Currencies, PlayerGold.currency, Math.Min(PlayerGold.currency.Length, player.Currencies.Length));
                    GameState.currentCurrency = Mathf.Clamp(player.CurrentCurrency, 0, PlayerGold.currency.Length - 1);
                }

                if (player.Reputation != null && player.Reputation.Length > 0)
                {
                    int[] existingRep = null;
                    try { existingRep = PlayerReputation.GetSaveData(); } catch { }
                    int repLen = existingRep != null && existingRep.Length > 0 ? existingRep.Length : 4;
                    int[] rep = new int[repLen];
                    Array.Copy(player.Reputation, rep, Math.Min(repLen, player.Reputation.Length));
                    try { PlayerReputation.LoadReputation(rep); } catch { }
                }

                if (global::Port.ports != null)
                {
                    GameState.lastVisitedPort = (player.LastVisitedPort >= 0 && player.LastVisitedPort < global::Port.ports.Length)
                        ? global::Port.ports[player.LastVisitedPort]
                        : null;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Dedicated] ApplyBootstrapPlayerInPlace failed: " + e.Message);
            }
        }

        private static float SanitizeNeed(float value, float fallback, float min, float max)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return Mathf.Clamp(float.IsNaN(fallback) || float.IsInfinity(fallback) ? min : fallback, min, max);
            return Mathf.Clamp(value, min, max);
        }

        public void FlushCharacterState(bool force = false)
        {
            _ = SendCharacterStateAndReturn(force);
        }

        private PlayerCharacterStateMsg SendCharacterStateAndReturn(bool force)
        {
            if (!IsConnected || State != DedicatedClientState.Playing || !GameState.playing || GameState.currentlyLoading)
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
                }
                Send(msg, DeliveryMethod.ReliableOrdered);
                return msg;
            }
            catch { return null; }
        }

        public void Send(INetMessage msg, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (msg == null || _serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected)
                return;
            PeerExt.Send(_serverPeer, msg, method);
        }

        public bool SendAdminCommand(WorldAdminSubType subType, string arg = "", string adminToken = "")
        {
            if (!IsConnected)
                return false;

            string safeToken = (adminToken ?? "").Replace("\r", "").Replace("\n", "").Trim();
            string body = "token:" + safeToken + "\n" + (arg ?? "");
            byte[] payload = Encoding.UTF8.GetBytes(body);
            if (payload.Length > BubbleWire.MaxEnvelopeBytes)
                return false;

            Send(new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)subType,
                Payload = payload,
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        public void Stop(string reason, bool failed = false, bool preserveHouseScene = false)
        {
            if (_stopping) return;
            _stopping = true;
            bool resetHouseScene = !SkipDiskStageForLocalHost && !InPlaceReconnectMode;
            try
            {
                if (_publishedDedicatedServer && SteamLink.Ready)
                    SteamLink.PublishDedicatedServer("", 0, false);
                _publishedDedicatedServer = false;
                SupportsTradeBookQuotes = false;
                AllowSteamFriendJoin = false;

                if (_net != null)
                {
                    try
                    {
                        if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                        {
                            FlushCharacterState(force: true);
                            Send(new DisconnectMsg { Reason = reason ?? "disconnect" }, DeliveryMethod.ReliableOrdered);
                        }
                    }
                    catch { }
                    if (_net.IsRunning) _net.Stop();
                    _net = null;
                }
                _serverPeer = null;

                if (_tunnel != null)
                {
                    try { _tunnel.Stop(); } catch { }
                    _tunnel = null;
                }
                if (_ownsSteamClientRelay)
                {
                    _ownsSteamClientRelay = false;
                    _steamHostId = 0UL;
                    try { SteamLink.CloseRelay(); } catch { }
                }
                else
                {
                    _steamHostId = 0UL;
                }

                Bootstrap.Reset();
                InPlaceReconnectMode = false;
                InPlaceExpectedWorldId = "";
                InPlaceExpectedPlayerId = Guid.Empty;
                _inPlaceExpectedTemplateSha = "";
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
                _lastKnownTemplateSha = "";
                SessionId = 0UL;
                AssignedNetId = 0u;
                ServerTick = 0L;
                PendingSpawnGrant = null;
                PendingSpawnOptions = null;
                LatestCrewRoster = null;
                ItemOwnership.Clear();
                IsEconomyAuthority = false;
                _economyAuthorityReceived = false;
                _subscriptionId = 0u;
                _maxBarrierSeq = 0u;
                _receivedBarrierSeqs.Clear();
                _pendingModBaselines.Clear();
                _worldSceneLoaded = false;
                EffectiveModFeatures = ModFeatures.None;
                ServerPublicEndpoint = "";
                IsEconomyAuthority = false;
                ReceivingUnreliable = false;

                State = failed ? DedicatedClientState.Failed : DedicatedClientState.Idle;
            }
            finally
            {
                _stopping = false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop("dispose", failed: false);
        }

        public void InvalidateIdentity()
        {
            if (IsActive) return;
            _identity = null;
            PlayerId = Guid.Empty;
        }

        public bool TryGetCurrentSlotPlayerId(out Guid playerId)
        {
            if (_identity != null && _identity.PlayerId != Guid.Empty)
            {
                playerId = _identity.PlayerId;
                return true;
            }
            string path = ResolveIdentityKeyPath(out _);
            return IdentityCrypto.TryReadKeyFilePlayerId(path, out playerId);
        }

        private static string ResolveIdentityKeyPath(out string fileName)
        {
            string baseDir = !string.IsNullOrWhiteSpace(Paths.ConfigPath) ? Paths.ConfigPath : Path.GetTempPath();
            int slot = LocalInstanceSlot.CurrentSlot;
            fileName = LocalInstanceSlot.FormatSlotFileName("coop_identity.key", slot);
            return Path.Combine(baseDir, "SailwindCoop", fileName);
        }

        private void EnsureIdentityLoaded()
        {
            if (_identity != null) return;
            string path = ResolveIdentityKeyPath(out string fileName);
            _identity = IdentityCrypto.LoadOrCreateKeyFile(path);
            PlayerId = _identity.PlayerId;
            if (LocalInstanceSlot.CurrentSlot > 0)
                Plugin.Logger.LogInfo("[DedicatedClient] Multi-instance slot " + LocalInstanceSlot.CurrentSlot + ": using identity " + fileName);
        }

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            _serverPeer = peer;
            State = DedicatedClientState.Handshaking;
            _sentCachedSha = "";
            _helloSendLocalTick = _clock != null ? _clock.LocalTick : 0L;
            Modules.NotifyConnected();

            Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = "",
                PlayerName = _playerName,
                Avatar = _avatar,
                IdentityPubKey = _identity.PublicKey,
                Capabilities = GetLocalCapabilities(),
                GameBuild = Application.version ?? "",
                SupportsInteractiveSpawn = true,
            }, DeliveryMethod.ReliableOrdered);
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_stopping || !IsActive) return;
            TryReadDisconnectPayload(disconnectInfo);
            if (string.IsNullOrEmpty(LastError))
                LastError = "Disconnected from dedicated server (" + disconnectInfo.Reason + ").";
            string msg = LastError;
            bool preserveHouseScene = _worldSceneLoaded && LastRejectReason == RejectReason.None &&
                string.IsNullOrEmpty(LastDisconnectReason) && disconnectInfo.Reason != DisconnectReason.RemoteConnectionClose;
            Stop("peer-disconnected:" + disconnectInfo.Reason, failed: true, preserveHouseScene: preserveHouseScene);
            OnDisconnected?.Invoke(msg);
        }

        private void TryReadDisconnectPayload(DisconnectInfo info)
        {
            try
            {
                var data = info.AdditionalData;
                if (data == null || data.EndOfData) return;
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
                }
            }
            catch { }
        }

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            bool prevUnreliable = ReceivingUnreliable;
            ReceivingUnreliable = deliveryMethod == DeliveryMethod.Unreliable;
            try
            {
                if (reader.AvailableBytes < 1) return;
                MsgType type = Protocol.PeekType(reader);
                INetMessage msg = Protocol.ReadBody(type, reader);
                if (msg == null) return;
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

        private void HandleMessage(MsgType type, INetMessage msg, NetPeer peer)
        {
            if (Modules.TryDispatchPacket(type, msg, peer))
                return;

            switch (msg)
            {
                case HelloExtAckMsg ack:
                    if (ack.Mode == 0)
                    {
                        if (string.IsNullOrEmpty(ack.WorldId) || ack.ChallengeOrAck == null || ack.ChallengeOrAck.Length != 32)
                        {
                            LastError = "Dedicated server returned an invalid handshake challenge.";
                            Stop("invalid-challenge", failed: true);
                            OnDisconnected?.Invoke(LastError);
                            break;
                        }
                        if (InPlaceReconnectMode &&
                            !string.Equals(ack.WorldId ?? "", InPlaceExpectedWorldId, StringComparison.Ordinal))
                        {
                            Stop("fast-reconnect-world-mismatch", failed: false);
                            OnFastReconnectFallbackRequired?.Invoke("Dedicated server world changed; reloading to rejoin.");
                            break;
                        }

                        WorldId = ack.WorldId;
                        _lastKnownTemplateSha = ack.TemplateSha256 ?? "";
                        _sentCachedSha = Bootstrap.HasCachedTemplate(_lastKnownTemplateSha, out _) ? _lastKnownTemplateSha : "";
                        _helloSendLocalTick = _clock != null ? _clock.LocalTick : 0L;

                        byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(
                            Protocol.Version,
                            ack.WorldId,
                            _identity.PublicKey,
                            ack.ChallengeOrAck);
                        byte[] sig = IdentityCrypto.Sign(_identity.PrivateKey, hash);

                        byte requestedMode = 1;
#if !THUNDERSTORE
                        if (!InPlaceReconnectMode && !SkipDiskStageForLocalHost && !IsLocalEmbeddedOwner)
                            requestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck);
#endif
                        Send(new HelloExtMsg
                        {
                            ProtocolVersion = Protocol.Version,
                            RequestedMode = requestedMode,
                            WorldId = ack.WorldId,
                            PlayerName = _playerName,
                            Avatar = _avatar,
                            IdentityPubKey = _identity.PublicKey,
                            AuthSignature = sig,
                            SteamTicketOpt = string.IsNullOrEmpty(_passcode) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(_passcode),
                            CachedTemplateSha256 = _sentCachedSha,
                            Capabilities = GetLocalCapabilities(),
                            ClientModApis = SailwindCoop.ModApi.ModApiRuntime.BuildHandshakeRecords(),
                            GameBuild = Application.version ?? "",
                            SupportsInteractiveSpawn = true,
                        }, DeliveryMethod.ReliableOrdered);
                        break;
                    }

                    WorldId = ack.WorldId ?? "";
                    SessionId = ack.SessionId;
                    AssignedNetId = ack.AssignedNetId;
                    PlayerId = ack.PlayerId;
                    if (InPlaceReconnectMode)
                    {
                        if (!string.Equals(WorldId, InPlaceExpectedWorldId, StringComparison.Ordinal) ||
                            PlayerId != InPlaceExpectedPlayerId ||
                            !FastReconnectPolicy.DedicatedTemplateMatches(_inPlaceExpectedTemplateSha, ack.TemplateSha256))
                        {
                            Stop("fast-reconnect-baseline-mismatch", failed: false);
                            OnFastReconnectFallbackRequired?.Invoke("Dedicated server world, template, or identity changed. Reloading to rejoin.");
                            break;
                        }
                    }
                    _clock?.OnReply(_helloSendLocalTick, ack.ServerTick);
                    ServerTick = _clock != null ? _clock.ServerTick : ack.ServerTick;
                    SupportsTradeBookQuotes = (ack.ServerFlags & (uint)HelloExtServerFlags.TradeBookQuotes) != 0;
                    AllowSteamFriendJoin = (ack.ServerFlags & (uint)HelloExtServerFlags.AllowSteamFriendJoin) != 0u;
                    EffectiveModFeatures = (ModFeatures)ack.EffectiveModFeatures;
                    ServerPublicEndpoint = (ack.PublicEndpoint ?? "").Trim();
                    _lastKnownTemplateSha = ack.TemplateSha256 ?? "";

                    try
                    {
                        CoopBehaviour coopInst = CoopBehaviour.Instance;
                        CoopNet hostNet = coopInst != null ? coopInst.Net : null;
                        if (hostNet != null)
                            hostNet.HostModFeatures = EffectiveModFeatures;
                    }
                    catch { }

                    Bootstrap.OnHelloExtAck(ack, Send, _sentCachedSha);
                    SailwindCoop.ModApi.ModApiRuntime.OnDedicatedHandshakeAck(ack.EffectiveModApis, AssignedNetId, PlayerId);
                    State = Bootstrap.TemplateReady ? DedicatedClientState.LoadingBootstrap : DedicatedClientState.FetchingTemplate;

                    Send(new TimeSyncMsg
                    {
                        IsReply = false,
                        ClientSendTick = _clock != null ? _clock.LocalTick : 0L,
                    }, DeliveryMethod.Unreliable);

                    if (AllowSteamFriendJoin && !OverSteam && !SkipDiskStageForLocalHost && SteamLink.Ready)
                    {
                        string advHost = Host;
                        int advPort = Port;
                        if (TryParsePublicEndpoint(ServerPublicEndpoint, Port, out string pubHost, out int pubPort))
                        {
                            advHost = pubHost;
                            advPort = pubPort;
                        }
                        if (!string.IsNullOrEmpty(advHost) && advPort > 0 && !IsLoopbackHost(advHost))
                        {
                            _publishedDedicatedServer = true;
                            SteamLink.PublishDedicatedServer(advHost, advPort, true);
                        }
                    }
                    break;

#if !THUNDERSTORE
                case ModManifestMsg modManifest:
                    if (State != DedicatedClientState.Handshaking)
                        break;
                    State = DedicatedClientState.CheckingMods;
                    if (OnModManifestReceived != null)
                        OnModManifestReceived(modManifest);
                    else
                        Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed }, DeliveryMethod.ReliableOrdered);
                    break;

                case ModFileChunkMsg modChunk:
                    if (State == DedicatedClientState.CheckingMods)
                        OnModFileChunkReceived?.Invoke(modChunk);
                    break;

                case ModFileEndMsg modEnd:
                    if (State == DedicatedClientState.CheckingMods)
                        OnModFileEndReceived?.Invoke(modEnd);
                    break;
#endif

                case TemplateChunkMsg tChunk:
                    Bootstrap.OnTemplateChunk(tChunk);
                    break;

                case TemplateEndMsg tEnd:
                    if (State != DedicatedClientState.FetchingTemplate)
                        break;
                    Bootstrap.OnTemplateEnd(tEnd);
                    if (!string.IsNullOrEmpty(Bootstrap.LastError) || !Bootstrap.TemplateReady)
                    {
                        LastError = string.IsNullOrEmpty(Bootstrap.LastError) ? "Failed to verify world template." : Bootstrap.LastError;
                        Stop("template-failed", failed: true);
                        OnDisconnected?.Invoke(LastError);
                    }
                    else
                    {
                        State = DedicatedClientState.LoadingBootstrap;
                        Send(new TemplateRequestMsg
                        {
                            TemplateSha256 = string.IsNullOrEmpty(_lastKnownTemplateSha) ? (tEnd.TemplateSha256 ?? "") : _lastKnownTemplateSha,
                            ResumeChunkIndex = -1,
                        }, DeliveryMethod.ReliableOrdered);
                    }
                    break;

                case SpawnOptionsMsg spawnOpts:
                    if (InPlaceReconnectMode)
                    {
                        Stop("fast-reconnect-spawn-choice", failed: false);
                        OnFastReconnectFallbackRequired?.Invoke("Character requires spawn selection; reloading to rejoin.");
                        break;
                    }
                    PendingSpawnOptions = spawnOpts;
                    State = DedicatedClientState.WaitingSpawnSelection;
                    break;

                case ItemOwnershipMsg ownership when State != DedicatedClientState.LoadingBootstrap && State != DedicatedClientState.WaitingCatchUp:
                    ItemOwnership.Apply(ownership);
                    if (ownership.ItemId > 0u)
                        ItemLedger.TryUpdateOwnership(ownership.ItemId, ownership.Owner, ownership.Mode);
                    break;
                case GameplayNoticeMsg inviteNotice when inviteNotice.Kind == GameplayNoticeKind.CrewInviteSent:
                    CoopBehaviour.Instance?.ShowToast(inviteNotice.Detail, 4f);
                    break;
                case CrewRosterStateMsg crewRoster:
                {
                    CrewRosterStateMsg prevRoster = LatestCrewRoster;
                    LatestCrewRoster = crewRoster;
                    ItemOwnership.RememberRoster(crewRoster);
                    if (prevRoster == null || prevRoster.CrewId != crewRoster.CrewId ||
                        prevRoster.OwnershipPolicy != crewRoster.OwnershipPolicy)
                    {
                        if (prevRoster == null || prevRoster.CrewId != crewRoster.CrewId)
                            ItemOwnership.RefreshMissionBindings();
                        ItemOwnership.Refresh();
                    }
                    HouseOwnershipSync.ApplyFromCrewRoster(crewRoster.CrewId);
                    NotifyCrewRosterTransitions(prevRoster, crewRoster);
                    OnCrewRosterUpdated?.Invoke(crewRoster);
                    break;
                }

                case JoinBootstrapBeginMsg jbBegin:
                    if (!Bootstrap.TemplateReady)
                    {
                        LastError = "Dedicated server sent world bootstrap before template was ready.";
                        Stop("bootstrap-without-template", failed: true);
                        OnDisconnected?.Invoke(LastError);
                        break;
                    }
                    State = DedicatedClientState.LoadingBootstrap;
                    Bootstrap.OnJoinBootstrapBegin(jbBegin);
                    break;

                case JoinBootstrapChunkMsg jbChunk:
                    if (!Bootstrap.TemplateReady)
                        break;
                    Bootstrap.OnJoinBootstrapChunk(jbChunk);
                    break;

                case JoinBootstrapEndMsg jbEnd:
                    if (!Bootstrap.TemplateReady)
                    {
                        LastError = "Dedicated server finished world bootstrap before template was ready.";
                        Stop("bootstrap-without-template", failed: true);
                        OnDisconnected?.Invoke(LastError);
                        break;
                    }
                    if (InPlaceReconnectMode && (!GameState.playing || GameState.currentlyLoading ||
                        GameState.currentShipyard != null || GameState.recovering ||
                        !FastReconnectPolicy.IsOfflineWindowOpen(Time.realtimeSinceStartup - _inPlaceDisconnectedAt)))
                    {
                        Stop("fast-reconnect-unsafe-state", failed: false);
                        OnFastReconnectFallbackRequired?.Invoke("The loaded scene is no longer eligible for fast reconnect. Reloading the world.");
                        break;
                    }
                    if (Bootstrap.OnJoinBootstrapEnd(jbEnd, _coopSlot, Send, SkipDiskStageForLocalHost || InPlaceReconnectMode))
                    {
                        // Install once before catch-up, including embedded hosts that skip disk staging.
                        if (Bootstrap.LastBootstrap != null)
                        {
                            ItemLedger.Clear();
                            var boatByVesselId = new Dictionary<Guid, ushort>();
                            if (Bootstrap.LastBootstrap.Vessels != null)
                            {
                                foreach (var v in Bootstrap.LastBootstrap.Vessels)
                                    if (v != null && v.VesselId != Guid.Empty) boatByVesselId[v.VesselId] = v.BoatIndex;
                            }
                            if (Bootstrap.LastBootstrap.Items != null)
                            {
                                foreach (var item in Bootstrap.LastBootstrap.Items)
                                {
                                    if (item == null || item.ItemId == 0u) continue;
                                    if (item.Placement == ItemPlacementKind.Tombstone)
                                    {
                                        ItemLedger.MarkTombstone(item.ItemId, item.ItemRevision);
                                        continue;
                                    }
                                    ItemOwnership.Seed(item);
                                    ushort itemBoat = item.VesselId != Guid.Empty && boatByVesselId.TryGetValue(item.VesselId, out ushort bi) ? bi : (ushort)0;
                                    ItemLedger.TryAcceptSnapshot(item.ItemId, item.ItemRevision, itemBoat, item.ParentItemId, isBaseline: true, explicitRestore: true);
                                    Guid ownerId = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId;
                                    ItemLedger.TryUpdateOwnership(item.ItemId, ownerId, (byte)item.AccessMode);
                                }
                            }
                        }
                        if (InPlaceReconnectMode && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                        {
                            DynamicBoatCloneManager.ReconcileClonesInPlace(Bootstrap.LastBootstrap.Vessels);
                            DynamicBoatCloneManager.ReconcileVanillaVesselsInPlace(Bootstrap.LastBootstrap.Vessels);
                            ApplyBootstrapPlayerInPlace(Bootstrap.LastBootstrap.Player);
                            Runtime.CoopBehaviour coopInst = Runtime.CoopBehaviour.Instance;
                            if (coopInst != null && coopInst.Items != null)
                            {
                                coopInst.Items.ReconcileDedicatedBootstrapItemsInPlace(
                                    Bootstrap.LastBootstrap.Items,
                                    Bootstrap.LastBootstrap.Vessels,
                                    PlayerId);
                            }
                        }
                        Bubbles.RegisterBootstrapVessels(Bootstrap.LastBootstrap);
                        State = DedicatedClientState.WaitingCatchUp;
                        TryCompleteCatchUp();
                    }
                    else
                    {
                        LastError = string.IsNullOrEmpty(Bootstrap.LastError) ? "Failed to initialize dedicated world bootstrap." : Bootstrap.LastError;
                        Stop("bootstrap-failed", failed: true);
                        OnDisconnected?.Invoke(LastError);
                    }
                    break;

                case CatchUpBarrierMsg barrier:
                    _subscriptionId = barrier.SubscriptionId;
                    _receivedBarrierSeqs.Add(barrier.Seq);
                    if (barrier.Seq > _maxBarrierSeq) _maxBarrierSeq = barrier.Seq;
                    TryCompleteCatchUp();
                    break;

                case SpawnGrantMsg spawnGrant:
                    PendingSpawnGrant = spawnGrant;
                    if (State == DedicatedClientState.Playing)
                    {
                        if (GameState.playing &&
                            !GameState.currentlyLoading &&
                            spawnGrant.SupportKind == (byte)SupportAnchorKind.Vessel &&
                            spawnGrant.BoatIndex > 0)
                        {
                            CoopBehaviour coop = CoopBehaviour.Instance;
                            if (coop != null && coop.Teleport != null)
                                coop.Teleport.RequestTargetBoat(spawnGrant.BoatIndex, spawnGrant.PosePos);
                        }
                        break;
                    }
                    if (InPlaceReconnectMode && GameState.playing && !GameState.currentlyLoading)
                        NotifyWorldSceneLoaded();
                    else
                        OnWorldLoadRequested?.Invoke(_coopSlot, spawnGrant);
                    break;

                case TimeSyncMsg tSync:
                    if (tSync.IsReply && _clock != null)
                        _clock.OnReply(tSync.ClientSendTick, tSync.ServerTick);
                    ServerTick = _clock != null ? _clock.ServerTick : tSync.ServerTick;
                    break;

                case WorldAdminEnvelopeMsg adminReply:
                    if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.EconomyAuthority)
                    {
                        bool nextEcoAuth = adminReply.Payload != null && adminReply.Payload.Length > 0 && adminReply.Payload[0] != 0;
                        bool changed = !_economyAuthorityReceived || nextEcoAuth != IsEconomyAuthority;
                        _economyAuthorityReceived = true;
                        IsEconomyAuthority = nextEcoAuth;
                        if (changed)
                            OnEconomyAuthorityChanged?.Invoke(nextEcoAuth);
                        break;
                    }
                    string replyText = adminReply.Payload != null && adminReply.Payload.Length > 0
                        ? Encoding.UTF8.GetString(adminReply.Payload)
                        : "";
                    LastAdminCommandResult = replyText;
                    LastAdminResultVersion++;
                    Plugin.Logger?.LogInfo("[Dedicated] Admin (" + (WorldAdminSubType)adminReply.SubType + "): " + replyText);
                    OnAdminCommandResult?.Invoke(replyText);
                    break;

                case DisconnectMsg disconnect:
                    LastDisconnectReason = string.IsNullOrWhiteSpace(disconnect.Reason)
                        ? "Dedicated server closed the session." : disconnect.Reason;
                    LastError = LastDisconnectReason;
                    Stop("server-disconnected", failed: true);
                    OnDisconnected?.Invoke(LastError);
                    break;

                case RejectMsg reject:
                    LastRejectReason = reject.Reason;
                    LastError = string.IsNullOrEmpty(reject.Detail) ? "Rejected by dedicated server (" + reject.Reason + ")." : reject.Detail;
                    Stop("rejected:" + reject.Reason, failed: true);
                    OnDisconnected?.Invoke(LastError);
                    break;

                default:
                    if ((State == DedicatedClientState.LoadingBootstrap ||
                         State == DedicatedClientState.WaitingCatchUp) &&
                        (ServerModCompatCoordinator.IsHandledMsgType(type) ||
                         type == MsgType.SpawnObject ||
                         msg is ItemOwnershipMsg ||
                         type == MsgType.DespawnObject ||
                         type == MsgType.ModStateBaseline ||
                         type == MsgType.ModStateDelta ||
                         type == MsgType.OperationReceipt ||
                         type == MsgType.VesselLifecycleState ||
                         type == MsgType.SleepState))
                    {
                        if (_pendingModBaselines.Count < 4096)
                        {
                            _pendingModBaselines.Add(new PendingModBaseline
                            {
                                Type = type,
                                Message = msg,
                                Peer = peer,
                            });
                        }
                        else
                        {
                            LastError = "Too many world updates during loading. Reconnect for a fresh snapshot.";
                            Stop("catch-up-overflow", failed: true);
                            OnDisconnected?.Invoke(LastError);
                        }
                        break;
                    }
                    if (_authority.HasBubbleAssignment && !IsAcceptedBubblePeerMessage(msg))
                        break;
                    if (msg is SpawnObjectMsg sp && sp.Kind == (byte)NetObjKind.Item && sp.InstanceId > 0)
                    {
                        bool explicitRestore = sp.IsSnapshot && sp.IsBaselineItem;
                        if (!ItemLedger.TryAcceptSnapshot((uint)sp.InstanceId, sp.Revision, sp.BoatIndex, (uint)Math.Max(0, sp.CrateId), sp.IsBaselineItem, explicitRestore: explicitRestore) &&
                            explicitRestore)
                            break;
                    }
                    else if (msg is DespawnObjectMsg dso && dso.Kind == (byte)NetObjKind.Item && dso.InstanceId > 0)
                        ItemLedger.MarkTombstone((uint)dso.InstanceId);
                    OnGameMessage?.Invoke(type, msg, peer);
                    break;
            }
        }

        private bool IsAcceptedBubblePeerMessage(INetMessage msg)
        {
            switch (msg)
            {
                case PlayerStateMsg ps: return Bubbles.HasMember(ps.NetId);
                case BeltStateMsg bs: return Bubbles.HasMember(bs.NetId);
                case PlayerSoundMsg snd: return Bubbles.HasMember(snd.ActorNetId);
                case ChartCursorMsg cc: return Bubbles.HasMember(cc.ActorNetId);
                case CrewNoteMsg cn: return Bubbles.HasMember(cn.Actor);
                case VoiceDataMsg vd: return Bubbles.HasMember(vd.SpeakerNetId);
                default: return true;
            }
        }

        private ModCapabilityEntry[] GetLocalCapabilities()
        {
            if (_cachedCapabilities == null)
                _cachedCapabilities = CollectCapabilitiesWithRuntimeFlags();
            return _cachedCapabilities;
        }

        private static ModCapabilityEntry[] CollectCapabilitiesWithRuntimeFlags()
        {
            return DedicatedModCapabilities.CollectLocalCapabilities(null, ResolveLiveRuntimeFeatureFlags);
        }

        private static ulong ResolveLiveRuntimeFeatureFlags(string guid, ulong baseFlags)
        {
            try
            {
                if (string.Equals(guid, EconomyOverhaulCompat.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    if (!EconomyOverhaulCompat.Present) return 0UL;
                    if (EconomyOverhaulCompat.TradeSalesOn)
                        baseFlags |= (ulong)ModFeatures.EconomyTradeSales;
                    if (EconomyOverhaulCompat.MarketsOn)
                        baseFlags |= (ulong)ModFeatures.SharedMarkets;
                }
                else if (string.Equals(guid, BetterStovesCompat.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    return BetterStovesCompat.SyncEnabled ? (ulong)BetterStovesCompat.Feature : 0UL;
                }
                else if (string.Equals(guid, WorldContentCompat.BetterPortsGuid, StringComparison.OrdinalIgnoreCase))
                {
                    return BetterPortsDockSync.Ready ? (ulong)ModFeatures.BetterPorts : 0UL;
                }
                else if (string.Equals(guid, RadioCompat.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    return RadioCompat.Ready ? (ulong)ModFeatures.SailwindRadio : 0UL;
                }
                else if (string.Equals(guid, CustomPaintingsCompat.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    return CustomPaintingsCompat.Ready ? (ulong)ModFeatures.CustomPaintings : 0UL;
                }
            }
            catch { }
            return baseFlags;
        }

        private static bool TryParsePublicEndpoint(string rawEndpoint, int fallbackPort, out string host, out int port)
        {
            host = "";
            port = fallbackPort;
            if (string.IsNullOrWhiteSpace(rawEndpoint)) return false;
            string s = rawEndpoint.Trim();
            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 1) return false;
                host = s.Substring(1, close - 1).Trim();
                if (close + 1 < s.Length && s[close + 1] == ':')
                {
                    if (int.TryParse(s.Substring(close + 2).Trim(), out int p) && p > 0 && p <= 65535)
                        port = p;
                }
                return !string.IsNullOrEmpty(host);
            }
            int colon = s.IndexOf(':');
            if (colon > 0 && colon == s.LastIndexOf(':'))
            {
                host = s.Substring(0, colon).Trim();
                if (int.TryParse(s.Substring(colon + 1).Trim(), out int p) && p > 0 && p <= 65535)
                    port = p;
                return !string.IsNullOrEmpty(host);
            }
            host = s;
            return !string.IsNullOrEmpty(host);
        }

        private static bool IsLoopbackHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return false;
            string trimmed = host.Trim();
            if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
                return true;
            return IPAddress.TryParse(trimmed, out IPAddress ip) &&
                   (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any));
        }

        public string ResolveOnlinePlayerName(uint netId)
        {
            if (netId == 0u) return null;
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null) return null;
            if (roster.OnlinePlayers != null)
            {
                for (int i = 0; i < roster.OnlinePlayers.Length; i++)
                {
                    if (roster.OnlinePlayers[i] != null &&
                        roster.OnlinePlayers[i].NetId == netId &&
                        !string.IsNullOrEmpty(roster.OnlinePlayers[i].Name))
                    {
                        return roster.OnlinePlayers[i].Name;
                    }
                }
            }
            if (roster.Members != null)
            {
                for (int i = 0; i < roster.Members.Length; i++)
                {
                    if (roster.Members[i] != null &&
                        roster.Members[i].OnlineNetId == netId &&
                        !string.IsNullOrEmpty(roster.Members[i].Name))
                    {
                        return roster.Members[i].Name;
                    }
                }
            }
            return null;
        }

        private static void NotifyCrewRosterTransitions(CrewRosterStateMsg prev, CrewRosterStateMsg next)
        {
            if (next == null) return;
            if (next.PendingInvites != null)
            {
                for (int i = 0; i < next.PendingInvites.Length; i++)
                {
                    CrewInviteDto inv = next.PendingInvites[i];
                    if (inv == null) continue;
                    bool alreadyKnown = false;
                    if (prev?.PendingInvites != null)
                    {
                        for (int j = 0; j < prev.PendingInvites.Length; j++)
                        {
                            if (prev.PendingInvites[j] != null && prev.PendingInvites[j].InviteId == inv.InviteId)
                            {
                                alreadyKnown = true;
                                break;
                            }
                        }
                    }
                    if (!alreadyKnown)
                    {
                        string fromName = string.IsNullOrEmpty(inv.FromPlayerName) ? "Captain" : inv.FromPlayerName;
                        string crewTitle = string.IsNullOrEmpty(inv.CrewName) ? "Crew" : inv.CrewName;
                        CoopBehaviour coop = CoopBehaviour.Instance;
                        if (coop != null)
                            coop.ShowToast("Crew invite from " + fromName + " for \"" + crewTitle + "\". Check F8 -> Crew or Esc -> Co-op.", 7f);
                    }
                }
            }

            if (prev == null) return;

            CoopBehaviour toastCoop = CoopBehaviour.Instance;
            if (toastCoop == null) return;

            if (prev.CrewId != next.CrewId)
            {
                if (next.IsSoloCrew)
                    toastCoop.ShowToast("Returned to solo crew.", 5f);
                else
                    toastCoop.ShowToast("Joined crew \"" + (string.IsNullOrEmpty(next.CrewName) ? "Crew" : next.CrewName) + "\"." +
                        (prev.IsSoloCrew && prev.SoloMissions > 0 ? " Solo missions cancelled." : ""), 5f);
            }
            else if (next.LocalPlayerId != Guid.Empty &&
                     prev.LeaderPlayerId != next.LeaderPlayerId &&
                     next.LeaderPlayerId == next.LocalPlayerId &&
                     !next.IsSoloCrew)
            {
                toastCoop.ShowToast("You are now the leader of \"" + (string.IsNullOrEmpty(next.CrewName) ? "Crew" : next.CrewName) + "\".", 5f);
            }
            else if (prev.UseSharedTreasury != next.UseSharedTreasury && !next.IsSoloCrew)
            {
                toastCoop.ShowToast(next.UseSharedTreasury
                    ? "Crew treasury mode set to Shared."
                    : "Crew treasury mode set to Personal.", 5f);
            }
        }

        internal bool SelectSpawnOption(SpawnOptionDto opt)
        {
            if (opt == null || State != DedicatedClientState.WaitingSpawnSelection)
                return false;
            PendingSpawnOptions = null;
            State = DedicatedClientState.LoadingBootstrap;
            Send(new SpawnSelectMsg
            {
                OptionId = opt.OptionId,
                Kind = opt.Kind,
                Region = opt.Region,
                VesselId = opt.VesselId,
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        internal void SendCrewAction(CrewActionRequestMsg msg)
        {
            if (msg == null || State != DedicatedClientState.Playing)
                return;
            Send(msg, DeliveryMethod.ReliableOrdered);
        }

        internal bool IsLeaderInSameCrew()
        {
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null || roster.CrewMode == 1)
                return true;
            if (_authority.IsBubbleLeader)
                return true;
            uint leaderNetId = _authority.LeaderNetId;
            if (leaderNetId == 0u || roster.Members == null)
                return false;
            for (int i = 0; i < roster.Members.Length; i++)
            {
                CrewMemberDto m = roster.Members[i];
                if (m != null && m.Online && m.OnlineNetId == leaderNetId)
                    return true;
            }
            return false;
        }

        internal bool TryGetBoatOwner(ushort boatIndex, out BoatCrewOwnerDto owner)
        {
            owner = null;
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null || roster.BoatOwners == null || boatIndex == 0 || boatIndex == BoatLocator.NoBoat)
                return false;
            BoatLocator.TryGetVesselRoot(boatIndex, out ushort rootIndex, out _);
            for (int i = 0; i < roster.BoatOwners.Length; i++)
            {
                BoatCrewOwnerDto candidate = roster.BoatOwners[i];
                if (candidate == null) continue;
                if (candidate.BoatIndex == boatIndex)
                {
                    owner = candidate;
                    return true;
                }
                if (rootIndex != BoatLocator.NoBoat && candidate.BoatIndex == rootIndex) owner = candidate;
            }
            return owner != null;
        }

        internal bool CanInteractWithBoat(ushort boatIndex)
        {
            CrewRosterStateMsg roster = LatestCrewRoster;
            if (roster == null || roster.CrewMode == 1)
                return true;
            if (!TryGetBoatOwner(boatIndex, out BoatCrewOwnerDto owner))
            {
                if (!roster.LockVesselsToCrew ||
                    !BoatLocator.TryGetVesselRoot(boatIndex, out ushort rootIndex, out bool purchased) || !purchased)
                    return true;
                if (State == DedicatedClientState.Playing && Time.unscaledTime >= _nextVesselRosterRequestAt)
                {
                    _nextVesselRosterRequestAt = Time.unscaledTime + 1.5f;
                    SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.RequestVesselRoster, TargetBoatIndex = rootIndex });
                }
                return false;
            }
            if (owner.PrivateControls) return owner.IsPersonalOwner;
            if (!roster.LockVesselsToCrew || owner.OwnerCrewId == Guid.Empty)
                return true;
            return owner.OwnerCrewId == roster.CrewId;
        }

        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();
    }
}
