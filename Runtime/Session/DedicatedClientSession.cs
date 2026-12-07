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
        private bool _stopping;
        private bool _disposed;

        public ClientBootstrapSynthesizer Bootstrap { get; }
        public BubbleClientController Bubbles { get; }
        public VesselHandoverClient Handovers { get; }
        public FarBoatRenderer FarBoats { get; }
        public CrestPhaseSlewer WaveSlewer { get; }

        public DedicatedClientState State { get; private set; } = DedicatedClientState.Idle;
        public bool IsActive => State != DedicatedClientState.Idle && State != DedicatedClientState.Failed;
        public bool IsConnected => _serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected;
        public bool IsServerPeer(NetPeer peer) => peer != null && ReferenceEquals(peer, _serverPeer);
        public string Host { get; private set; } = "";
        public int Port { get; private set; }
        public string WorldId { get; private set; } = "";
        public ulong SessionId { get; private set; }
        public uint AssignedNetId { get; private set; }
        public Guid PlayerId { get; private set; }
        public long ServerTick { get; private set; }
        public bool AllowSteamFriendJoin { get; private set; }
        public SpawnGrantMsg PendingSpawnGrant { get; private set; }
        public string LastError { get; private set; } = "";

        public Action<MsgType, INetMessage, NetPeer> OnGameMessage;
        public Action<int, SpawnGrantMsg> OnWorldLoadRequested;
        public Action<string> OnDisconnected;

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
        }

        public bool Connect(string host, int port, string playerName, string avatar, int coopSlot, string passcode = "")
        {
            if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535)
            {
                LastError = "Enter a valid host address and port (1..65535).";
                State = DedicatedClientState.Failed;
                return false;
            }

            Stop("reconnect", failed: false);

            EnsureIdentityLoaded();
            Host = host.Trim();
            Port = port;
            _playerName = string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim();
            _avatar = avatar ?? "";
            _coopSlot = CoopSettingsLogic.ClampSaveSlot(coopSlot);
            _passcode = passcode ?? "";
            WorldId = "";
            SessionId = 0UL;
            AssignedNetId = 0u;
            ServerTick = 0L;
            AllowSteamFriendJoin = false;
            PendingSpawnGrant = null;
            _subscriptionId = 0u;
            _maxBarrierSeq = 0u;
            _timeSyncTimer = 0f;
            LastError = "";

            Bootstrap.Reset();

            _net = new NetManager(this)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 15,
                DisconnectTimeout = 15000,
                AutoRecycle = false,
                UnconnectedMessagesEnabled = false,
            };

            if (!_net.Start())
            {
                LastError = "Could not start UDP client socket.";
                State = DedicatedClientState.Failed;
                _net = null;
                return false;
            }

            _stopping = false;
            State = DedicatedClientState.Connecting;
            _serverPeer = _net.Connect(Host, Port, LiteNetLibWorldTransport.ConnectionKey);
            if (_serverPeer == null)
            {
                Stop("connect returned null", failed: true);
                LastError = "Could not initiate connection to " + Host + ":" + Port + ".";
                return false;
            }

            Plugin.Logger?.LogInfo("[Dedicated] Connecting to " + Host + ":" + Port + " as " + _playerName);
            return true;
        }

        public void PollAndTick(float dt)
        {
            if (_disposed) return;

            if (_net != null && _net.IsRunning)
                _net.PollEvents();

            if (!IsActive) return;

            if (dt > 0f)
            {
                WaveSlewer.Tick(dt, _crestWater);
                FarBoats.Tick(dt);
                Handovers.Tick(dt, ServerTick);

                if (State == DedicatedClientState.Playing)
                {
                    Bubbles.Tick(dt, ServerTick, Send);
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
                }
            }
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
            if (State != DedicatedClientState.WaitingCatchUp && State != DedicatedClientState.LoadingBootstrap)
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

            State = DedicatedClientState.Playing;
            Plugin.Logger?.LogInfo("[Dedicated] Scene ready; CatchUpAck sent (Sub=" + subId + ", NetId=" + AssignedNetId + ")");
        }

        public void Send(INetMessage msg, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (msg == null || _serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected)
                return;
            PeerExt.Send(_serverPeer, msg, method);
        }

        public void Stop(string reason, bool failed = false)
        {
            if (_stopping) return;
            _stopping = true;
            try
            {
                if (AllowSteamFriendJoin && SteamLink.Ready)
                    SteamLink.PublishDedicatedServer("", 0, false);
                AllowSteamFriendJoin = false;

                if (_net != null)
                {
                    try
                    {
                        if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                            Send(new DisconnectMsg { Reason = reason ?? "disconnect" }, DeliveryMethod.ReliableOrdered);
                    }
                    catch { }
                    if (_net.IsRunning) _net.Stop();
                    _net = null;
                }
                _serverPeer = null;

                Bootstrap.Reset();
                Bubbles.Clear();
                Handovers.Clear();
                FarBoats.Clear();
                WaveSlewer.Clear();
                _boats?.Clear();
                _crestWater?.Clear();
                _authority.Reset();
                _clock?.Reset();

                WorldId = "";
                SessionId = 0UL;
                AssignedNetId = 0u;
                ServerTick = 0L;
                PendingSpawnGrant = null;
                _subscriptionId = 0u;
                _maxBarrierSeq = 0u;
                _receivedBarrierSeqs.Clear();
                _worldSceneLoaded = false;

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

        private void EnsureIdentityLoaded()
        {
            if (_identity != null) return;
            string path = Path.Combine(Paths.ConfigPath, "SailwindCoop", "coop_identity.key");
            _identity = IdentityCrypto.LoadOrCreateKeyFile(path);
            PlayerId = _identity.PlayerId;
        }

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            _serverPeer = peer;
            State = DedicatedClientState.Handshaking;
            _sentCachedSha = "";
            _helloSendLocalTick = _clock != null ? _clock.LocalTick : 0L;

            Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = "",
                PlayerName = _playerName,
                Avatar = _avatar,
                IdentityPubKey = _identity.PublicKey,
                GameBuild = Application.version ?? "",
            }, DeliveryMethod.ReliableOrdered);
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_stopping || !IsActive) return;
            if (string.IsNullOrEmpty(LastError))
                LastError = "Disconnected from dedicated server (" + disconnectInfo.Reason + ").";
            string msg = LastError;
            Stop("peer-disconnected:" + disconnectInfo.Reason, failed: true);
            OnDisconnected?.Invoke(msg);
        }

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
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
                reader.Recycle();
            }
        }

        private void HandleMessage(MsgType type, INetMessage msg, NetPeer peer)
        {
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

                        Send(new HelloExtMsg
                        {
                            ProtocolVersion = Protocol.Version,
                            RequestedMode = 1,
                            WorldId = ack.WorldId,
                            PlayerName = _playerName,
                            Avatar = _avatar,
                            IdentityPubKey = _identity.PublicKey,
                            AuthSignature = sig,
                            SteamTicketOpt = string.IsNullOrEmpty(_passcode) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(_passcode),
                            CachedTemplateSha256 = _sentCachedSha,
                            GameBuild = Application.version ?? "",
                        }, DeliveryMethod.ReliableOrdered);
                        break;
                    }

                    WorldId = ack.WorldId ?? "";
                    SessionId = ack.SessionId;
                    AssignedNetId = ack.AssignedNetId;
                    PlayerId = ack.PlayerId;
                    _clock?.OnReply(_helloSendLocalTick, ack.ServerTick);
                    ServerTick = _clock != null ? _clock.ServerTick : ack.ServerTick;
                    AllowSteamFriendJoin = (ack.ServerFlags & (uint)HelloExtServerFlags.AllowSteamFriendJoin) != 0u;
                    _lastKnownTemplateSha = ack.TemplateSha256 ?? "";

                    Bootstrap.OnHelloExtAck(ack, Send, _sentCachedSha);
                    State = Bootstrap.TemplateReady ? DedicatedClientState.LoadingBootstrap : DedicatedClientState.FetchingTemplate;

                    Send(new TimeSyncMsg
                    {
                        IsReply = false,
                        ClientSendTick = _clock != null ? _clock.LocalTick : 0L,
                    }, DeliveryMethod.Unreliable);

                    if (AllowSteamFriendJoin && SteamLink.Ready && !string.IsNullOrEmpty(Host) && Port > 0)
                        SteamLink.PublishDedicatedServer(Host, Port, true);
                    break;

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
                    if (Bootstrap.OnJoinBootstrapEnd(jbEnd, _coopSlot, Send))
                    {
                        Bubbles.RegisterBootstrapVessels(Bootstrap.LastBootstrap);
                        State = DedicatedClientState.WaitingCatchUp;
                    }
                    else
                    {
                        LastError = string.IsNullOrEmpty(Bootstrap.LastError) ? "Failed to initialize dedicated world bootstrap." : Bootstrap.LastError;
                        Stop("bootstrap-failed", failed: true);
                        OnDisconnected?.Invoke(LastError);
                    }
                    break;

                case BubbleAssignMsg assign:
                    Bubbles.OnBubbleAssign(assign, AssignedNetId, isDedicatedClient: true);
                    break;

                case BubblePrewarmMsg prewarm:
                    Bubbles.RegisterPrewarmVessels(prewarm.IncomingVessels);
                    WaveSlewer.BeginPrewarm(prewarm);
                    break;

                case VesselHandoverFreezeMsg freeze:
                    Handovers.OnFreeze(freeze, ServerTick, Send);
                    break;

                case VesselHandoverSnapshotMsg snap:
                    Handovers.OnSnapshot(snap, Send);
                    break;

                case VesselHandoverCommitMsg commit:
                    Handovers.OnCommit(commit);
                    break;

                case FarBoatStateMsg farBoat:
                    FarBoats.OnFarBoatState(farBoat);
                    break;

                case CatchUpBarrierMsg barrier:
                    _subscriptionId = barrier.SubscriptionId;
                    _receivedBarrierSeqs.Add(barrier.Seq);
                    if (barrier.Seq > _maxBarrierSeq) _maxBarrierSeq = barrier.Seq;
                    TryCompleteCatchUp();
                    break;

                case SpawnGrantMsg spawnGrant:
                    PendingSpawnGrant = spawnGrant;
                    if (GameState.playing && !GameState.currentlyLoading)
                        NotifyWorldSceneLoaded();
                    else
                        OnWorldLoadRequested?.Invoke(_coopSlot, spawnGrant);
                    break;

                case RelayStampedEnvelopeMsg env:
                    Bubbles.TryDispatchEnvelope(env, (innerType, innerMsg, _) => OnGameMessage?.Invoke(innerType, innerMsg, peer));
                    break;

                case TimeSyncMsg tSync:
                    if (tSync.IsReply && _clock != null)
                        _clock.OnReply(tSync.ClientSendTick, tSync.ServerTick);
                    ServerTick = _clock != null ? _clock.ServerTick : tSync.ServerTick;
                    break;

                case RejectMsg reject:
                    LastError = string.IsNullOrEmpty(reject.Detail) ? "Rejected by dedicated server (" + reject.Reason + ")." : reject.Detail;
                    Stop("rejected:" + reject.Reason, failed: true);
                    OnDisconnected?.Invoke(LastError);
                    break;

                default:
                    OnGameMessage?.Invoke(type, msg, peer);
                    break;
            }
        }

        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();
    }
}
