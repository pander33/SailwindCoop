using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public sealed partial class CoopNet
    {
        private long _lastRosterBroadcastTick = -1L;

        public void BroadcastRosterIfChanged(int hostBoatIndex, long keepaliveMs = 10000L)
        {
            if (Role != Role.Host) return;
            if (_lastRosterBroadcastTick >= 0L && Clock.LocalTick - _lastRosterBroadcastTick < keepaliveMs && !IsRosterChanged(hostBoatIndex))
                return;
            BroadcastRoster(hostBoatIndex);
        }

        private bool IsRosterChanged(int hostBoatIndex)
        {
            if (hostBoatIndex != _hostBoatIndex) return true;
            var current = _roster;
            if (current == null || current.Length == 0) return true;
            int expectedCount = 1;
            foreach (PeerSession s in _sessions.Values)
                if (s.HandshakeDone) expectedCount++;
            if (expectedCount != current.Length) return true;

            for (int i = 0; i < current.Length; i++)
            {
                var m = current[i];
                if (m.IsHost)
                {
                    if (m.BoatIndex != hostBoatIndex) return true;
                    continue;
                }
                bool found = false;
                foreach (PeerSession s in _sessions.Values)
                {
                    if (!s.HandshakeDone || s.PlayerNetId != m.NetId) continue;
                    found = true;
                    int rtt = s.Peer == null ? -1 : s.Peer.RoundTripTime;
                    if (s.JoinState != m.State || s.BoatIndex != m.BoatIndex ||
                        (rtt < 0) != (m.PingMs < 0) || (rtt >= 0 && rtt / 15 != m.PingMs / 15))
                        return true;
                    break;
                }
                if (!found) return true;
            }
            return false;
        }

        public void BroadcastRoster(int? hostBoatIndex = null)
        {
            if (Role != Role.Host) return;
            if (hostBoatIndex.HasValue) _hostBoatIndex = hostBoatIndex.Value;
            _lastRosterBroadcastTick = Clock.LocalTick;
            var members = new List<SessionRosterMsg.Member>();
            members.Add(new SessionRosterMsg.Member
            {
                NetId = NetRegistry.HostPlayerNetId,
                Name = PlayerName,
                IsHost = true,
                State = MemberJoinState.Ready,
                PingMs = 0,
                BoatIndex = _hostBoatIndex,
                ModVersion = ModVersion,
                VoiceKey = DeriveVoiceKey(PlayerGuid, NetRegistry.HostPlayerNetId),
            });
            foreach (PeerSession session in _sessions.Values)
            {
                if (!session.HandshakeDone) continue;
                members.Add(new SessionRosterMsg.Member
                {
                    NetId = session.PlayerNetId,
                    Name = session.PlayerName,
                    IsHost = false,
                    State = session.JoinState,
                    PingMs = session.Peer == null ? -1 : session.Peer.RoundTripTime,   // Ping is RTT/2
                    BoatIndex = session.BoatIndex,
                    ModVersion = session.ModVersion,
                    VoiceKey = !string.IsNullOrEmpty(session.VoiceKey)
                        ? session.VoiceKey
                        : DeriveVoiceKey(session.PlayerGuid, session.PlayerNetId),
                });
            }
            members.Sort((a, b) => a.NetId.CompareTo(b.NetId));
            var msg = new SessionRosterMsg
            {
                Revision = ++_rosterRevision,
                AcceptingClients = AcceptingClients,
                Members = members.ToArray(),
            };
            ApplyRoster(msg);
            Broadcast(msg, DeliveryMethod.ReliableOrdered);
        }

        private void HandleSessionRoster(SessionRosterMsg msg)
        {
            if (Role != Role.Client || msg.Revision < _rosterRevision) return;
            ApplyRoster(msg);
        }

        private void ApplyRoster(SessionRosterMsg msg)
        {
            _rosterRevision = msg.Revision;
            AcceptingClients = msg.AcceptingClients;
            var next = new SessionMemberInfo[msg.Members == null ? 0 : msg.Members.Length];
            for (int i = 0; i < next.Length; i++)
            {
                SessionRosterMsg.Member m = msg.Members[i];
                next[i] = new SessionMemberInfo
                {
                    NetId = m.NetId,
                    Name = m.Name ?? "",
                    IsHost = m.IsHost,
                    State = m.State,
                    PingMs = m.PingMs,
                    BoatIndex = m.BoatIndex,
                    ModVersion = m.ModVersion ?? "",
                    VoiceKey = m.VoiceKey ?? "",
                };
                _playerNames[m.NetId] = m.Name ?? "";
            }
            SessionMemberInfo[] previous = _roster;
            _roster = next;
            int newest = ModVersions.NewestAbove(ModVersion, Array.ConvertAll(next, m => m.ModVersion));
            NewerModVersion = newest < 0 ? "" : next[newest].ModVersion;
            NewerModVersionHolder = newest < 0 ? "" : next[newest].Name;
            // A client hears about a leaver only through the roster: OnPlayerLeft is raised on the host.
            if (Role == Role.Client)
                foreach (SessionMemberInfo old in previous)
                    if (old.NetId != MyNetId && Array.FindIndex(next, m => m.NetId == old.NetId) < 0) OnMemberGone?.Invoke(old.NetId);
            OnRosterChanged?.Invoke();
        }

        public void BroadcastNotice(GameplayNoticeKind kind, uint actorNetId, string detail = "")
        {
            if (Role != Role.Host) return;
            var msg = new GameplayNoticeMsg { Kind = kind, ActorNetId = actorNetId, Detail = detail ?? "" };
            OnGameplayNotice?.Invoke(msg);
            Broadcast(msg, DeliveryMethod.ReliableOrdered);
        }

        private void HandleGameplayNotice(GameplayNoticeMsg msg)
        {
            if (Role == Role.Client) OnGameplayNotice?.Invoke(msg);
        }

        // TimeSync (both sides)

        private readonly TimeSyncMsg _outboundTimeSync = new TimeSyncMsg();
        private readonly TimeSyncMsg _outboundTimeSyncReply = new TimeSyncMsg { IsReply = true };

        private void HandleTimeSync(NetPeer peer, TimeSyncMsg ts)
        {
            if (!ts.IsReply)
            {
                if (Role != Role.Host) return;
                // Responder: echo with our clock.
                _outboundTimeSyncReply.ClientSendTick = ts.ClientSendTick;
                _outboundTimeSyncReply.ServerTick = Clock.ServerTick;
                peer.Send(_outboundTimeSyncReply, DeliveryMethod.Unreliable);
            }
            else
            {
                if (!IsHostPeer(peer) || State != LinkState.Connected || ts.ClientSendTick <= 0) return;
                // Accept each outstanding probe once, and only from this connection's host.
                for (int i = 0; i < _pingProbeTicks.Length; i++)
                {
                    if (_pingProbeTicks[i] == ts.ClientSendTick && !_pingProbeAcked[i])
                    {
                        _pingProbeAcked[i] = true;
                        Clock.OnReply(ts.ClientSendTick, ts.ServerTick);
                        return;
                    }
                }
            }
        }

        // Avatar change (both sides)

        /// <summary>Called by the client or host to announce that the local player switched
        /// avatar appearance. The host rebroadcasts to everyone except the originator.</summary>
        public void SendAvatarChange(string bundleFile)
        {
            if (string.IsNullOrWhiteSpace(bundleFile)) return;
            string wire = SanitizeAvatar(bundleFile);
            if (SailwindCoop.Avatar.NpcAppearance.IsAutoKey(wire, out _, out bool hasSeed) && !hasSeed)
                wire = SailwindCoop.Avatar.NpcAppearance.FormatAutoWireKey(PlayerGuid, PlayerName);
            wire = SanitizeAvatar(wire);
            if (string.IsNullOrEmpty(wire)) return;
            var msg = new AvatarChangeMsg { NetId = MyNetId, BundleFile = wire };
            if (Role == Role.Host)
                Broadcast(msg, DeliveryMethod.ReliableOrdered);
            else if (_hostPeer != null)
                _hostPeer.Send(msg, DeliveryMethod.ReliableOrdered);
        }

        private void HandleAvatarChange(NetPeer peer, AvatarChangeMsg msg)
        {
            msg.BundleFile = SanitizeAvatar(msg.BundleFile);
            if (Role == Role.Host)
            {
                if (!_sessions.TryGetValue(peer.Id, out var s) || !s.HandshakeDone ||
                    s.PlayerNetId == 0 || msg.NetId != s.PlayerNetId)
                    return;
                if (SailwindCoop.Avatar.NpcAppearance.IsAutoKey(msg.BundleFile, out _, out bool hasSeed) && !hasSeed)
                    msg.BundleFile = SailwindCoop.Avatar.NpcAppearance.FormatAutoWireKey(s.PlayerGuid, s.PlayerName);
                s.SelectedAvatar = msg.BundleFile ?? "";
                RelayExcept(msg, peer, DeliveryMethod.ReliableOrdered);
            }
            else if (msg.NetId == 0 || msg.NetId == MyNetId)
            {
                return;
            }
            // Both sides: hand the message to the Sync layer so PlayerSync rebuilds the avatar.
            // (The switch above intercepts AvatarChange before the default OnGameMessage branch,
            // so without this explicit forward the change was never applied anywhere.)
            OnGameMessage?.Invoke(MsgType.AvatarChange, msg, peer);
        }

        private static string SanitizeAvatar(string raw)
        {
            return SailwindCoop.Avatar.NpcAppearance.NormalizeNpcSelection(raw);
        }

        // Outbound helpers for Sync layers (Stage 1+).

        private bool ClientGameplaySendSuppressed(MsgType type)
        {
            if (Role != Role.Client || SuppressClientGameplaySend == null || !SuppressClientGameplaySend())
                return false;
            switch (type)
            {
                case MsgType.ModSyncResult:
#if !THUNDERSTORE
                case MsgType.ModFileRequest:
#endif
                case MsgType.ClientWorldLoaded:
                case MsgType.AvatarChange:
                    return false;
                default:
                    return true;
            }
        }

        // Classic LAN signing must not spend an ordered sequence while the
        // normal gameplay route is suppressed. A false result means no enqueue.
        internal bool CanSendClassicLanCart(NetPeer peer) =>
            !OverSteam && State == LinkState.Connected && peer != null &&
            peer.ConnectionState == ConnectionState.Connected &&
            (Role == Role.Host ? CanPeerExchangeItems(peer) :
             IsHostPeer(peer) && !ClientGameplaySendSuppressed(MsgType.WorldAdminEnvelope));

        internal bool TrySendClassicLanCart(NetPeer peer, WorldAdminEnvelopeMsg message)
        {
            if (!CanSendClassicLanCart(peer)) return false;
            peer.Send(message, DeliveryMethod.ReliableOrdered);
            // LiteNetLib has no synchronous enqueue acknowledgement. A route
            // lost during the call makes the result uncertain, never reusable.
            if (peer.ConnectionState != ConnectionState.Connected)
                throw new InvalidOperationException("The LAN cart route changed during send.");
            return true;
        }

        /// <summary>Host: send to every handshaked client. Client: send to host.</summary>
        public void Broadcast(INetMessage msg, DeliveryMethod method)
        {
            if (Role == Role.Host)
            {
                // Written once for all clients, not once per client.
                NetDataWriter writer = null;
                int len = 0;
                bool oversized = false;
                foreach (var s in _sessions.Values)
                {
                    if (!s.HandshakeDone) continue;
                    if (writer == null) { writer = Protocol.WriteShared(msg); len = writer.Length; }
                    oversized |= s.Peer.SendWritten(writer, method);
                }
                if (oversized) PeerExt.ReportOversized(msg.Type, len);
            }
            else if (_hostPeer != null)
            {
                if (msg == null || ClientGameplaySendSuppressed(msg.Type)) return;
                _hostPeer.Send(msg, method);
            }
        }

        /// <summary>Host: the clients that have loaded the world.</summary>
        public uint[] ReadyClientIds()
            => ReadyClientIds(ModFeatures.None);

        public uint[] ReadyClientIds(ModFeatures required)
        {
            var ids = new List<uint>();
            if (Role == Role.Host)
                foreach (var s in _sessions.Values)
                    if (s.HandshakeDone && s.JoinState == MemberJoinState.Ready &&
                        (s.ModFeatures & required) == required) ids.Add(s.PlayerNetId);
            return ids.ToArray();
        }

        /// <summary>Host: send to one client that has loaded the world. False when there is no such client.</summary>
        public bool SendToPlayer(uint netId, INetMessage msg, DeliveryMethod method)
        {
            if (Role != Role.Host) return false;
            foreach (var s in _sessions.Values)
            {
                if (!s.HandshakeDone || s.PlayerNetId != netId || s.JoinState != MemberJoinState.Ready) continue;
                s.Peer.Send(msg, method);
                return true;
            }
            return false;
        }

        internal bool ReadyPlayerSupports(uint netId, ModFeatures required)
        {
            if (Role != Role.Host) return false;
            foreach (var session in _sessions.Values)
                if (session.HandshakeDone && session.JoinState == MemberJoinState.Ready &&
                    session.PlayerNetId == netId && (session.ModFeatures & required) == required) return true;
            return false;
        }

        internal ulong AuthenticatedClassicSteamHost => Role == Role.Client && OverSteam
            ? _tunnel.ClientHostAccount : 0UL;

        internal ulong AuthenticatedClassicSteamId(uint netId)
        {
            if (Role != Role.Host || !OverSteam || netId == 0) return 0;
            foreach (var session in _sessions.Values)
                if (session.HandshakeDone && session.JoinState == MemberJoinState.Ready &&
                    session.PlayerNetId == netId) return session.SteamId;
            return 0;
        }

        internal ModFeatures FeaturesOf(NetPeer peer)
            => Role == Role.Client
                ? (IsHostPeer(peer) ? HostModFeatures : ModFeatures.None)
                : (peer != null && _sessions.TryGetValue(peer.Id, out var session) && session.Peer == peer
                    ? session.ModFeatures : ModFeatures.None);

        internal ModFeatures HostModFeatures { get; set; }

        internal bool HasModPeer(ModFeatures feature)
        {
            foreach (var session in _sessions.Values)
                if (session.HandshakeDone && (session.ModFeatures & feature) == feature) return true;
            return false;
        }

        internal void SetPeerFeatures(NetPeer peer, ModFeatures features)
        {
            if (peer != null && _sessions.TryGetValue(peer.Id, out var session) && session.Peer == peer)
                session.ModFeatures = features;
        }

        internal void SendMod(INetMessage message, ModFeatures feature, DeliveryMethod method, NetPeer except = null)
        {
            if (State != LinkState.Connected) return;
            if (Role == Role.Client)
            {
                if (message == null || ClientGameplaySendSuppressed(message.Type)) return;
                if ((HostModFeatures & feature) == feature) _hostPeer?.Send(message, method);
                return;
            }
            NetDataWriter writer = null;
            int len = 0;
            bool oversized = false;
            foreach (var session in _sessions.Values)
                if (session.HandshakeDone && session.JoinState == MemberJoinState.Ready &&
                    session.Peer != except && (session.ModFeatures & feature) == feature)
                {
                    if (writer == null) { writer = Protocol.WriteShared(message); len = writer.Length; }
                    oversized |= session.Peer.SendWritten(writer, method);
                }
            if (oversized) PeerExt.ReportOversized(message.Type, len);
        }

        /// <summary>Host: sends optional mod data only to clients that can apply it.</summary>
        internal void BroadcastForFeature(ModFeatures feature, INetMessage withMod, INetMessage vanilla)
        {
            NetDataWriter modWriter = null, vanillaWriter = null;
            foreach (var session in _sessions.Values)
            {
                if (!session.HandshakeDone) continue;
                bool supports = (session.ModFeatures & feature) == feature;
                var writer = supports
                    ? modWriter ?? (modWriter = Protocol.Write(withMod))
                    : vanillaWriter ?? (vanillaWriter = Protocol.Write(vanilla));
                session.Peer.SendWritten(writer, DeliveryMethod.ReliableOrdered);
            }
        }

        /// <summary>Host-only: forward a message to every handshaked client except the sender.</summary>
        public void RelayExcept(INetMessage msg, NetPeer except, DeliveryMethod method)
        {
            if (Role != Role.Host) return;
            NetDataWriter writer = null;
            int len = 0;
            bool oversized = false;
            foreach (var s in _sessions.Values)
                if (s.HandshakeDone && s.Peer != except)
                {
                    if (writer == null) { writer = Protocol.WriteShared(msg); len = writer.Length; }
                    oversized |= s.Peer.SendWritten(writer, method);
                }
            if (oversized) PeerExt.ReportOversized(msg.Type, len);
        }

        /// <summary>
        /// Sends or relays one Unreliable message, applying <paramref name="recipientFilter"/> to Ready
        /// clients on the host so distant peers can receive a lower cadence without touching Unity APIs in <c>Net/</c>.
        /// </summary>
        public void SendUnreliableFiltered(INetMessage msg, NetPeer excludePeer, Func<uint, bool> recipientFilter)
        {
            if (msg == null) return;
            if (Role == Role.Client)
            {
                if (ClientGameplaySendSuppressed(msg.Type)) return;
                if (excludePeer == null && _hostPeer != null)
                    _hostPeer.Send(msg, DeliveryMethod.Unreliable);
                return;
            }
            if (Role != Role.Host) return;

            NetDataWriter writer = null;
            int len = 0;
            bool oversized = false;
            foreach (var s in _sessions.Values)
            {
                if (!s.HandshakeDone || s.Peer == null || s.Peer == excludePeer) continue;
                if (s.JoinState == MemberJoinState.Ready && s.PlayerNetId != 0 &&
                    recipientFilter != null && !recipientFilter(s.PlayerNetId))
                    continue;
                if (writer == null) { writer = Protocol.WriteShared(msg); len = writer.Length; }
                oversized |= s.Peer.SendWritten(writer, DeliveryMethod.Unreliable);
            }
            if (oversized) PeerExt.ReportOversized(msg.Type, len);
        }

        /// <summary>Derives an opaque, deterministic mute/volume identifier without exposing PlayerGuid to guests.</summary>
        public static string DeriveVoiceKey(string playerGuid, uint fallbackNetId)
            => VoiceKeyUtil.Derive(playerGuid, fallbackNetId);

        private string DeriveSessionVoiceKey(uint assigned, string playerGuid)
        {
            if (string.IsNullOrWhiteSpace(playerGuid))
                return DeriveVoiceKey("", assigned);

            string trimmed = playerGuid.Trim();
            string hostKey = DeriveVoiceKey(PlayerGuid, NetRegistry.HostPlayerNetId);
            for (int ordinal = 0; ordinal <= MaxClients + 4; ordinal++)
            {
                string raw = ordinal == 0 ? trimmed : (trimmed + "#" + ordinal);
                string candidate = DeriveVoiceKey(raw, assigned);
                if (candidate == hostKey) continue;

                bool inUse = false;
                foreach (var other in _sessions.Values)
                {
                    if (other.HandshakeDone && other.PlayerNetId != assigned && other.VoiceKey == candidate)
                    {
                        inUse = true;
                        break;
                    }
                }
                if (!inUse) return candidate;
            }
            return DeriveVoiceKey("", assigned);
        }

        /// <summary>Host-only: relays one Unreliable voice frame to Ready peers passing an optional spatial filter.</summary>
        public void RelayVoiceToNearbyPeers(VoiceDataMsg msg, NetPeer excludePeer, Func<uint, bool> filter)
        {
            if (Role != Role.Host || msg == null) return;
            NetDataWriter writer = null;
            foreach (var s in _sessions.Values)
            {
                if (s.Peer == null || s.Peer == excludePeer || !s.HandshakeDone ||
                    s.JoinState != MemberJoinState.Ready || s.PlayerNetId == 0)
                    continue;
                if (filter != null && !filter(s.PlayerNetId)) continue;
                if (writer == null) writer = Protocol.WriteShared(msg);
                s.Peer.SendWritten(writer, DeliveryMethod.Unreliable);
            }
        }
    }
}
