using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public enum Role { None, Host, Client }

    public enum LinkState { Idle, Connecting, Handshaking, Connected, Rejected, Failed }

    /// <summary>Per-peer session info the host keeps for each connected client.</summary>
    public sealed class PeerSession
    {
        public NetPeer Peer;
        public bool HandshakeDone;
        public uint PlayerNetId;
        public string PlayerName = "";
        public string PlayerGuid = "";
        public string ClientWorldId = "";
        public string ModVersion = "";
        public string GameBuild = "";
        public string SelectedAvatar = ""; // NPC appearance wire key chosen by this player
        public string VoiceKey = "";
        public ModFeatures ModFeatures;
        public MemberJoinState JoinState = MemberJoinState.Handshaking;
        public int BoatIndex = -1;
        public bool Kicked;
        public long ReliablePacketsSent;
        /// <summary>SteamID64 of a player who came over the Steam transport; 0 for a LAN player.</summary>
        public ulong SteamId;
        public long SteamGeneration;
    }

    public sealed class SessionMemberInfo
    {
        public uint NetId;
        public string Name = "";
        public bool IsHost;
        public MemberJoinState State;
        public int PingMs = -1;
        public int BoatIndex = -1;
        public string ModVersion = "";
        public string VoiceKey = "";
    }

    /// <summary>
    /// Transport + session layer (F1/F5). Wraps LiteNetLib, drives the Hello
    /// handshake and TimeSync, and routes decoded gameplay messages to a callback.
    /// Pure transport/session here — no game-object access (that lives in Sync/).
    ///
    /// All public methods are expected to be called from the Unity main thread;
    /// <see cref="PollEvents"/> must run every frame (F5).
    /// </summary>
    public sealed partial class CoopNet
    {
        // Connection key gates wrong builds out at the LiteNetLib layer too.
        private static string ConnKey => Protocol.P2PConnectionKeyPrefix + Protocol.Version;

        private readonly Action<string> _log;
        private readonly EventBasedNetListener _listener = new EventBasedNetListener();
        private NetManager _net;

        public Role Role { get; private set; } = Role.None;
        public LinkState State { get; private set; } = LinkState.Idle;
        public string LastError { get; private set; } = "";
        public string LastDisconnectReason { get; private set; } = "";
        public bool AcceptingClients { get; private set; } = true;
        public bool HasConnectedSuccessfully { get; private set; }

        /// <summary>This machine's own player NetId (host = 1, client = assigned by host).</summary>
        public uint MyNetId { get; private set; } = NetRegistry.HostPlayerNetId;

        public readonly NetClock Clock = new NetClock();
        public readonly NetRegistry Registry = new NetRegistry();

        // Host: connected client sessions, keyed by peer id. Client: single host peer.
        private readonly Dictionary<int, PeerSession> _sessions = new Dictionary<int, PeerSession>();
        private readonly Dictionary<int, long> _pendingPeerDropGenerations = new Dictionary<int, long>();
        private readonly Dictionary<uint, string> _playerNames = new Dictionary<uint, string>();
        private NetPeer _hostPeer;            // client side: the host
        private DatagramTunnel _tunnel;       // Steam transport: carries this session's datagrams
        private LagRelay _lag;                // Debug link simulation: the tunnel ends in a delaying UDP relay
        private bool _steamFriendsOnly;       // Steam host: Steam friends only, the LAN port refuses everyone
        private bool _steamAdvertised;        // Steam host: the session is shown in friends' menus
        // A Steam route can go quiet for longer than a LAN link while Steam switches relays.
        private const int SteamDisconnectTimeoutMs = 12000;
        private long _lastTimeSyncTick;
        private long _hostReliableSent;
        private readonly long[] _pingProbeTicks = new long[8];
        private readonly bool[] _pingProbeAcked = new bool[8];
        private int _pingProbeCursor;
        private long _pingProbesEvaluated;
        private long _pingProbesLost;
        private SessionMemberInfo[] _roster = new SessionMemberInfo[0];
        private int _rosterRevision;
        private int _hostBoatIndex = -1;

        // Identity supplied by the runtime layer.
        public string ModVersion = "0.0.1";
        public string GameBuild = "";
        /// <summary>Set when the remote peer identified itself as a Dedicated/Bubble WorldServer during a P2P connect attempt.</summary>
        public bool RedirectToDedicated { get; private set; }
        public Func<string> WorldIdProvider = () => "";   // host's save identity ("" = unknown)
        public Func<bool> SuppressClientGameplaySend;
        public string PlayerName = "Player";
        public string PlayerGuid = "";
        public string GetPlayerGuid(uint netId)
        {
            if (netId == MyNetId) return PlayerGuid;
            foreach (var session in _sessions.Values)
                if (session.PlayerNetId == netId) return session.PlayerGuid;
            return "";
        }
        public string GetPeerGameBuild(uint netId)
        {
            if (netId == MyNetId) return ModVersions.SanitizeWireToken(GameBuild, 64);
            if (Role == Role.Host && netId != 0)
            {
                foreach (var session in _sessions.Values)
                    if (session.HandshakeDone && session.PlayerNetId == netId)
                        return session.GameBuild ?? "";
            }
            return "";
        }
        public bool TryGetPeerWorldId(uint netId, out string worldId)
        {
            if (Role == Role.Host && netId != 0)
            {
                foreach (var session in _sessions.Values)
                {
                    if (session.HandshakeDone && session.PlayerNetId == netId)
                    {
                        worldId = session.ClientWorldId ?? "";
                        return true;
                    }
                }
            }
            worldId = "";
            return false;
        }
        public bool CanPeerExchangeItems(NetPeer peer)
        {
            if (Role != Role.Host || peer == null || !_sessions.TryGetValue(peer.Id, out var session) || !session.HandshakeDone)
                return false;
            return session.JoinState == MemberJoinState.ReceivingWorld ||
                   session.JoinState == MemberJoinState.LoadingWorld ||
                   session.JoinState == MemberJoinState.Ready;
        }
        /// <summary>Host: true when a participant that joined earlier (the host first) presents the same
        /// PlayerGuid, as two copies started from one install folder do.</summary>
        public bool SharesPlayerGuid(uint netId)
        {
            string guid = GetPlayerGuid(netId);
            if (string.IsNullOrEmpty(guid) || netId == MyNetId) return false;
            if (guid == PlayerGuid) return true;
            foreach (var session in _sessions.Values)
                if (session.HandshakeDone && session.PlayerNetId < netId && session.PlayerGuid == guid) return true;
            return false;
        }

        // Server (host) tuning, supplied by the runtime layer from config.
        public int MaxClients = 10;
        public int DisconnectTimeoutMs = 5000;
        public int UpdateTimeMs = 15;
        public int PingIntervalMs = 1000;

        // Connection tuning (host bind + client connect), supplied by the runtime layer from config.
        public string ListenIp = "0.0.0.0";   // host: interface to bind ("0.0.0.0"/empty = all)
        public int ConnectAttempts = 10;       // client: connect packets before giving up
        public int ReconnectDelayMs = 500;     // client: delay between connect attempts

        // Raised for non-session gameplay messages (Stage 1+). (type, message, fromPeer)
        public event Action<MsgType, INetMessage, NetPeer> OnGameMessage;
        // Raised when a client finishes handshake on the host (host side) — for spawn bookkeeping.
        public event Action<PeerSession> OnClientReady;
        // Raised on the client when its own handshake is accepted.
        public event Action<HelloAckMsg> OnAccepted;
        // Raised when a remote player leaves (host side, with the leaver's NetId).
        public event Action<uint> OnPlayerLeft;
        // Raised on a client when another player is no longer in the host's roster.
        public event Action<uint> OnMemberGone;
        public event Action OnRosterChanged;
        public event Action<GameplayNoticeMsg> OnGameplayNotice;

        public CoopNet(Action<string> log)
        {
            _log = log ?? (_ => { });
            _listener.ConnectionRequestEvent += OnConnectionRequest;
            _listener.PeerConnectedEvent += OnPeerConnected;
            _listener.PeerDisconnectedEvent += OnPeerDisconnected;
            _listener.NetworkReceiveEvent += OnNetworkReceive;
            _listener.NetworkErrorEvent += OnNetworkError;
            _listener.NetworkReceiveUnconnectedEvent += OnLanQuery;
        }

        /// <summary>Host: answer machines of the local network that look for a game (config Server/AnnounceOnLan).</summary>
        public bool AnnounceOnLan = true;
        private ulong _lanSessionId;
        private long _lanWindowTick;
        private int _lanReplies;
        private const int LanRepliesPerSecond = 20;

        /// <summary>
        /// Host: a machine on the local network asks who hosts a game. The answer is what the join
        /// screen shows: name, crew size, whether the session is open, and the protocol and mod
        /// version, so a player with another build sees the host and why it cannot join. A host that
        /// admits Steam friends only keeps its LAN port closed and does not answer.
        /// </summary>
        private void OnLanQuery(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type)
        {
            try
            {
                if (Role != Role.Host || _net == null || !AnnounceOnLan || SteamFriendsOnly) return;
                if (!LanBeacon.IsQuery(reader)) return;
                // The port may be reachable from outside the LAN: never more than a few small answers.
                long now = Clock.LocalTick;
                if (now - _lanWindowTick >= 1000) { _lanWindowTick = now; _lanReplies = 0; }
                if (++_lanReplies > LanRepliesPerSecond) return;
                int players = 1;
                foreach (PeerSession session in _sessions.Values) if (session.HandshakeDone) players++;
                var w = new NetDataWriter();
                LanBeacon.WriteReply(w, new LanHost
                {
                    SessionId = _lanSessionId,
                    ProtocolVersion = Protocol.Version,
                    ModVersion = ModVersion,
                    HostName = PlayerName,
                    Players = players,
                    MaxPlayers = Math.Max(1, MaxClients) + 1,
                    Accepting = AcceptingClients,
                });
                _net.SendUnconnectedMessage(w, remote);
            }
            catch (Exception e) { _log("[CoopNet] LAN query: " + e.Message); }
        }

        public int PeerCount => _sessions.Count;
        /// <summary>The session's datagrams also travel over Steam (host) or only over Steam (client).</summary>
        public bool OverSteam => _tunnel != null && _lag == null;
        /// <summary>Steam host: only Steam friends are admitted, and nobody through the LAN port.</summary>
        public bool SteamFriendsOnly => Role == Role.Host && OverSteam && _steamFriendsOnly;
        /// <summary>Client: this session's datagrams pass through the Debug link simulation.</summary>
        public bool LinkSimulated => _lag != null;
        /// <summary>Client: who we are joining, for messages — an address or a Steam name.</summary>
        public string HostLabel { get; private set; } = "";
        public string TransportStatus => !OverSteam ? "" :
            "steam out=" + _tunnel.SentToRelay + " in=" + _tunnel.ReceivedFromRelay +
            (Role == Role.Host ? " links=" + _tunnel.LinkCount : "") +
            (string.IsNullOrEmpty(_tunnel.LastError) ? "" : " err=" + _tunnel.LastError);
        public double RttMs => Clock.RttMs;

        public double WorstRttMs
        {
            get
            {
                if (Role == Role.Client) return Clock.HasSample ? Clock.RttMs : 0.0;
                if (Role != Role.Host) return 0.0;
                double worst = 0.0;
                foreach (var s in _sessions.Values)
                {
                    if (!s.HandshakeDone || s.JoinState != MemberJoinState.Ready || s.Peer == null) continue;
                    if (s.Peer.RoundTripTime > worst) worst = s.Peer.RoundTripTime;
                }
                return worst;
            }
        }

        public float WorstSilenceMs(out string label)
        {
            label = "";
            if (Role == Role.Client)
            {
                label = "host";
                return State == LinkState.Connected && _hostPeer != null ? _hostPeer.TimeSinceLastPacket : 0f;
            }
            if (Role != Role.Host) return 0f;
            float worst = 0f;
            foreach (var s in _sessions.Values)
            {
                if (!s.HandshakeDone || s.JoinState != MemberJoinState.Ready || s.Peer == null) continue;
                float silence = s.Peer.TimeSinceLastPacket;
                if (silence > worst || worst == 0f)
                {
                    worst = silence;
                    label = string.IsNullOrWhiteSpace(s.PlayerName) ? "guest" : s.PlayerName.Trim();
                }
            }
            return worst;
        }

        public int ReadyPeerCount
        {
            get
            {
                if (Role == Role.Client)
                    return State == LinkState.Connected && _hostPeer != null ? 1 : 0;
                if (Role != Role.Host) return 0;
                int count = 0;
                foreach (var s in _sessions.Values)
                {
                    if (s.HandshakeDone && s.JoinState == MemberJoinState.Ready && s.Peer != null) count++;
                }
                return count;
            }
        }

        public void SampleTrafficStats(out long packetsSent, out long packetsLost, out int peerSetKey)
        {
            packetsSent = 0;
            packetsLost = 0;
            peerSetKey = 0;
            if (Role == Role.Client)
            {
                if (_hostPeer != null)
                {
                    peerSetKey = _hostPeer.Id + 1;
                    packetsSent = _pingProbesEvaluated + _hostReliableSent;
                    packetsLost = _pingProbesLost + _hostPeer.Statistics.PacketLoss;
                }
                return;
            }
            if (Role != Role.Host) return;
            int key = 1;
            foreach (var s in _sessions.Values)
            {
                if (!s.HandshakeDone || s.JoinState != MemberJoinState.Ready || s.Peer == null) continue;
                unchecked { key = (key * 397) ^ (int)s.PlayerNetId; }
                packetsSent += s.ReliablePacketsSent;
                packetsLost += s.Peer.Statistics.PacketLoss;
            }
            peerSetKey = key;
        }
        public SessionMemberInfo[] RosterSnapshot => (SessionMemberInfo[])_roster.Clone();
        internal SessionMemberInfo[] RosterRaw => _roster;
        public bool IsMemberReady(uint netId)
        {
            var roster = _roster;
            for (int i = 0; i < roster.Length; i++)
                if (roster[i].NetId == netId) return roster[i].State == MemberJoinState.Ready;
            return false;
        }
        /// <summary>The latest mod version in the session when it is later than this machine's, else "".</summary>
        public string NewerModVersion { get; private set; } = "";
        /// <summary>Name of the member who runs <see cref="NewerModVersion"/>.</summary>
        public string NewerModVersionHolder { get; private set; } = "";

        public string GetPlayerName(uint netId)
        {
            if (_playerNames.TryGetValue(netId, out string name) && !string.IsNullOrEmpty(name))
                return name;
            if (netId == MyNetId && !string.IsNullOrEmpty(PlayerName))
                return PlayerName;
            return "Player " + netId;
        }

        public uint PlayerNetIdForPeer(NetPeer peer)
        {
            if (peer != null && _sessions.TryGetValue(peer.Id, out var session) && session.HandshakeDone)
                return session.PlayerNetId;
            return 0;
        }

        public bool IsHostPeer(NetPeer peer) => Role == Role.Client && peer != null && peer == _hostPeer;

        public void SetAcceptingClients(bool accepting)
        {
            if (Role != Role.Host || AcceptingClients == accepting) return;
            AcceptingClients = accepting;
            BroadcastRoster();
            BroadcastNotice(accepting ? GameplayNoticeKind.SessionOpened : GameplayNoticeKind.SessionLocked, MyNetId);
        }

        /// <summary>Steam host: change the admission rule of the running session. Players already in stay.</summary>
        public void SetSteamFriendsOnly(bool friendsOnly)
        {
            if (Role != Role.Host || !OverSteam || _steamFriendsOnly == friendsOnly) return;
            _steamFriendsOnly = friendsOnly;
            SteamLink.SetFriendsOnly(friendsOnly);
            _log("[CoopNet] Host admission: " + (friendsOnly ? "Steam friends only, LAN port closed"
                                                             : "anyone, over Steam and on the LAN port"));
        }

        private static string Origin(PeerSession session) => session.SteamId != 0UL ? "Steam " + session.SteamId : "LAN";

        public void SetMemberState(uint netId, MemberJoinState state)
        {
            if (Role != Role.Host) return;
            foreach (PeerSession session in _sessions.Values)
            {
                if (!session.HandshakeDone || session.PlayerNetId != netId) continue;
                if (session.JoinState == state) return;
                session.JoinState = state;
                BroadcastRoster();
                return;
            }
        }

        public void SetMemberBoat(uint netId, int boatIndex)
        {
            if (Role != Role.Host) return;
            foreach (PeerSession session in _sessions.Values)
            {
                if (!session.HandshakeDone || session.PlayerNetId != netId) continue;
                session.BoatIndex = boatIndex;
                return;
            }
        }

        public bool DisconnectPlayer(uint netId, string reason, bool kicked = true)
        {
            if (Role != Role.Host || netId == NetRegistry.HostPlayerNetId) return false;
            foreach (PeerSession session in _sessions.Values)
            {
                if (!session.HandshakeDone || session.PlayerNetId != netId || session.Peer == null) continue;
                var msg = new DisconnectMsg { Reason = string.IsNullOrEmpty(reason) ? "Removed by host" : reason };
                session.Kicked = kicked;
                session.Peer.Send(msg, DeliveryMethod.ReliableOrdered);
                session.Peer.Disconnect(Protocol.Write(msg));
                // A removed Steam player stays out until the host starts a new session.
                if (kicked && session.SteamId != 0UL) SteamLink.Block(session.SteamId);
                return true;
            }
            return false;
        }

        // -----------------------------------------------------------------
        // Lifecycle
        // -----------------------------------------------------------------

        public void StartHost(int port)
        {
            RedirectToDedicated = false;
            Stop();
            NetTrafficStats.Reset();
            _net = NewManager();
            // Only a host hears datagrams from outside a connection: the search of the local network.
            _net.UnconnectedMessagesEnabled = _net.BroadcastReceiveEnabled = AnnounceOnLan;
            byte[] session = Guid.NewGuid().ToByteArray();
            _lanSessionId = BitConverter.ToUInt64(session, 0) | 1UL;
            // Honor ListenIp: a concrete address binds to that interface only; "0.0.0.0"/empty = all.
            bool bindAll = string.IsNullOrEmpty(ListenIp) || ListenIp == "0.0.0.0";
            bool started = bindAll ? _net.Start(port) : _net.Start(ListenIp, "::", port);
            if (!started)
            {
                string error = "Failed to open UDP port " + port +
                               (bindAll ? "" : " on interface " + ListenIp);
                Stop();
                State = LinkState.Failed;
                LastError = error;
                _log("[CoopNet] " + LastError);
                return;
            }
            Role = Role.Host;
            State = LinkState.Connected;   // host is "up" immediately; clients join later
            AcceptingClients = true;
            LastError = "";
            LastDisconnectReason = "";
            MyNetId = NetRegistry.HostPlayerNetId;
            // Host registers its own player as NetId 1.
            Registry.Register(NetRegistry.HostPlayerNetId, NetObjKind.Player, NetRegistry.HostPlayerNetId);
            BroadcastRoster();
            _log("[CoopNet] Host listening on " + (bindAll ? "all interfaces" : ListenIp) +
                 " port " + port + " (protocol " + Protocol.Version + ")");
        }

        /// <summary>
        /// Host over Steam as well as the LAN port: the same LiteNetLib host, plus a tunnel that feeds it
        /// the datagrams of Steam peers through loopback. If Steam is unavailable the LAN host stays up.
        /// </summary>
        public void StartSteamHost(int port, bool friendsOnly)
        {
            StartHost(port);
            if (Role != Role.Host) return;
            IDatagramRelay relay = SteamLink.OpenHost(friendsOnly);
            if (relay == null)
            {
                LastError = SteamLink.Error + " Hosting on the LAN port only.";
                _log("[CoopNet] " + LastError);
                return;
            }
            bool bindAll = string.IsNullOrEmpty(ListenIp) || ListenIp == "0.0.0.0";
            IPAddress local = IPAddress.Loopback;
            if (!bindAll && !IPAddress.TryParse(ListenIp, out local)) local = IPAddress.Loopback;
            _net.MtuOverride = 1150;
            _tunnel = new DatagramTunnel(relay);
            SteamLink.PeerClosed = id =>
            {
                _tunnel?.DropPeer(id);
                DisconnectSteamSessions(id);
            };
            SteamLink.PeerAdmitted = _tunnel.NotifyPeerAdmitted;
            _tunnel.StartHost(new IPEndPoint(local, port));
            _steamFriendsOnly = friendsOnly;
            _steamAdvertised = true;
            _net.DisconnectTimeout = Math.Max(_net.DisconnectTimeout, SteamDisconnectTimeoutMs);
            _log("[CoopNet] Host also reachable over Steam as " + SteamLink.MyId +
                 (friendsOnly ? " (Steam friends only, LAN port closed)" : ""));
        }

        /// <summary>Join a host by Steam id: LiteNetLib connects to a loopback tunnel instead of an address.</summary>
        public void StartSteamClient(ulong hostSteamId)
        {
            Stop();
            IDatagramRelay relay = hostSteamId == 0UL ? null : SteamLink.OpenClient(hostSteamId);
            if (relay == null)
            {
                State = LinkState.Failed;
                LastError = hostSteamId == 0UL ? "Invalid Steam ID" : SteamLink.Error;
                _log("[CoopNet] " + LastError);
                return;
            }
            _tunnel = new DatagramTunnel(relay);
            int port = _tunnel.StartClient(hostSteamId);
            string name = SteamLink.NameOf(hostSteamId);
            // Steam may need many seconds to open a session through NAT or its relays.
            int attempts = Math.Max(ConnectAttempts, 30000 / Math.Max(100, ReconnectDelayMs));
            Connect("127.0.0.1", port, attempts, string.IsNullOrEmpty(name) ? "Steam " + hostSteamId : name);
        }


        public void StartClient(string ip, int port)
        {
            Stop();
            if (LinkSimulation.Enabled)
            {
                // Development: put a delaying, lossy relay between this client and the host.
                LagRelay lag = LagRelay.Open(ip, port, out string lagError);
                if (lag != null)
                {
                    _lag = lag;
                    _tunnel = new DatagramTunnel(lag);
                    int local = _tunnel.StartClient(LagRelay.HostPeer);
                    _log("[CoopNet] Link simulation on: " + ip + ":" + port + " through 127.0.0.1:" + local +
                         " delay=" + LinkSimulation.DelayMs + "ms jitter=" + LinkSimulation.JitterMs +
                         "ms loss=" + LinkSimulation.LossPercent + "%");
                    Connect("127.0.0.1", local, ConnectAttempts, ip);
                    return;
                }
                _log("[CoopNet] Link simulation not started (" + lagError + "), connecting directly");
            }
            Connect(ip, port, ConnectAttempts, ip);
        }

        private void Connect(string ip, int port, int attempts, string hostLabel)
        {
            RedirectToDedicated = false;
            HostLabel = hostLabel ?? "";
            NetTrafficStats.Reset();
            _net = NewManager();
            _net.MaxConnectAttempts = Math.Max(1, attempts);
            if (OverSteam)
            {
                _net.MtuOverride = 1150;
                _net.DisconnectTimeout = Math.Max(_net.DisconnectTimeout, SteamDisconnectTimeoutMs);
            }
            if (!_net.Start())
            {
                Stop();
                State = LinkState.Failed;
                LastError = "Failed to start network manager";
                _log("[CoopNet] " + LastError);
                return;
            }
            Role = Role.Client;
            State = LinkState.Connecting;
            LastError = "";
            LastDisconnectReason = "";
            _log("[CoopNet] Connecting to " + (OverSteam ? HostLabel + " over Steam" : ip + ":" + port) + " ...");
            _net.Connect(ip, port, ConnKey);   // Hello is sent once the peer connects
        }

        public void Stop()
        {
            PeerExt.ReliablePacketSent -= OnReliablePacketSent;
            BoatGenerationBook.Session.Clear();
            if (_net != null)
            {
                if (Role == Role.Host && _sessions.Count > 0)
                {
                    var bye = new DisconnectMsg { Reason = "The host closed the session." };
                    NetDataWriter byeBytes = null;
                    try { byeBytes = Protocol.Write(bye); } catch { }
                    foreach (PeerSession s in _sessions.Values)
                    {
                        if (s.Peer == null || s.Peer.ConnectionState != ConnectionState.Connected) continue;
                        try
                        {
                            s.Peer.Send(bye, DeliveryMethod.ReliableOrdered);
                            if (byeBytes != null) s.Peer.Disconnect(byeBytes);
                            else s.Peer.Disconnect();
                        }
                        catch { }
                    }
                }
                _net.Stop();
                _net = null;
            }
            SteamLink.PeerClosed = null;
            SteamLink.PeerAdmitted = null;
            if (_tunnel != null)
            {
                _tunnel.Stop();
                _tunnel = null;
                if (_lag != null) { _lag.Dispose(); _lag = null; }
                else SteamLink.CloseRelay();
            }
            _steamFriendsOnly = false;
            _steamAdvertised = false;
            _sessions.Clear();
            _pendingPeerDropGenerations.Clear();
            // Names and our own id belong to the session that just ended: leaving them behind made the
            // next session start with stale labels and, on a client, a NetId from the previous host.
            _playerNames.Clear();
            _hostPeer = null;
            _roster = new SessionMemberInfo[0];
            _rosterRevision = 0;
            _lastRosterBroadcastTick = -1L;
            NewerModVersion = "";
            NewerModVersionHolder = "";
            _hostBoatIndex = -1;
            AcceptingClients = true;
            OnRosterChanged?.Invoke();
            MyNetId = NetRegistry.HostPlayerNetId;
            _lastTimeSyncTick = 0;
            _hostReliableSent = 0;
            Array.Clear(_pingProbeTicks, 0, _pingProbeTicks.Length);
            Array.Clear(_pingProbeAcked, 0, _pingProbeAcked.Length);
            _pingProbeCursor = 0;
            _pingProbesEvaluated = 0;
            _pingProbesLost = 0;
            _helloSentTick = 0;
            _hasHelloSentTick = false;
            Registry.Clear();
            Clock.Reset();
            Role = Role.None;
            State = LinkState.Idle;
        }

        private void OnReliablePacketSent(NetPeer peer, int segments)
        {
            if (peer == null || segments <= 0) return;
            if (Role == Role.Client)
            {
                if (ReferenceEquals(peer, _hostPeer)) _hostReliableSent += segments;
                return;
            }
            if (Role == Role.Host && _sessions.TryGetValue(peer.Id, out var s) && ReferenceEquals(s.Peer, peer))
                s.ReliablePacketsSent += segments;
        }

        private NetManager NewManager()
        {
            PeerExt.ReliablePacketSent -= OnReliablePacketSent;
            PeerExt.ReliablePacketSent += OnReliablePacketSent;
            return new NetManager(_listener)
            {
                AutoRecycle = true,
                EnableStatistics = true,
                UpdateTime = Math.Max(1, UpdateTimeMs),
                DisconnectTimeout = Math.Max(1000, DisconnectTimeoutMs),
                PingInterval = Math.Max(100, PingIntervalMs),
                MaxConnectAttempts = Math.Max(1, ConnectAttempts),
                ReconnectDelay = Math.Max(100, ReconnectDelayMs),
                UnconnectedMessagesEnabled = false,
                IPv6Enabled = false,
                ChannelsCount = PeerExt.ChannelCount,
            };
        }

        // -----------------------------------------------------------------
        // Per-frame pump (F5: main thread only)
        // -----------------------------------------------------------------

        public void PollEvents()
        {
            if (_net != null) _net.PollEvents();
            SteamLink.Tick();   // free unless Steam was started
            if (_net == null) return;
            if (OverSteam && TickSteam()) return;

            // Client drives TimeSync at ~3 Hz once connected.
            if (Role == Role.Client && _hostPeer != null && State == LinkState.Connected)
            {
                long now = Clock.LocalTick;
                if (now == 0) now = 1;
                if (now - _lastTimeSyncTick >= 333)
                {
                    _lastTimeSyncTick = now;
                    int slot = _pingProbeCursor & (_pingProbeTicks.Length - 1);
                    if (_pingProbeTicks[slot] != 0)
                    {
                        _pingProbesEvaluated++;
                        if (!_pingProbeAcked[slot]) _pingProbesLost++;
                    }
                    _pingProbeTicks[slot] = now;
                    _pingProbeAcked[slot] = false;
                    _pingProbeCursor++;
                    _outboundTimeSync.IsReply = false;
                    _outboundTimeSync.ClientSendTick = now;
                    _outboundTimeSync.ServerTick = 0;
                    _hostPeer.Send(_outboundTimeSync, DeliveryMethod.Unreliable);
                }
            }
        }

        /// <summary>Steam bookkeeping of a session that runs over Steam. True when the session was ended here.</summary>
        private bool TickSteam()
        {
            if (Role == Role.Host)
            {
                // A locked or full session is not offered to friends as one they can join.
                bool open = AcceptingClients && _sessions.Count < Math.Max(1, MaxClients);
                if (open != _steamAdvertised)
                {
                    _steamAdvertised = open;
                    SteamLink.Advertise(open);
                }
                return false;
            }
            if (Role != Role.Client || State != LinkState.Connecting || !SteamLink.FailureIsFinal) return false;
            // Steam already knows the host cannot answer; the remaining connect attempts would only
            // make the player wait half a minute for the same message.
            string failure = SteamLink.TakeFailure();
            Stop();
            State = LinkState.Failed;
            LastError = string.IsNullOrEmpty(failure) ? "Steam could not reach the host" : failure;
            _log("[CoopNet] " + LastError);
            return true;
        }
    }
}
