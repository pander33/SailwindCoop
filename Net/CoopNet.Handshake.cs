using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;

namespace SailwindCoop.Net
{
    public sealed partial class CoopNet
    {
        // -----------------------------------------------------------------
        // LiteNetLib callbacks
        // -----------------------------------------------------------------

        private void OnConnectionRequest(ConnectionRequest request)
        {
            if (Role != Role.Host) { request.Reject(); return; }
            // Friends only: the LAN port admits nobody. A Steam player arrives from one of the tunnel's
            // own loopback sockets, and Steam has already checked the friendship.
            ulong reqSteamId = 0UL;
            bool hasTunnelPeer = OverSteam && _tunnel != null &&
                                 _tunnel.TryGetPeer(request.RemoteEndPoint, out reqSteamId, out _);
            if (SteamFriendsOnly && !hasTunnelPeer)
            {
                _log("[CoopNet] Refused LAN connection from " + request.RemoteEndPoint + ": Steam friends only");
                request.Reject(Protocol.Write(new RejectMsg
                {
                    Reason = RejectReason.SessionLocked,
                    Detail = "the host accepts Steam friends only; join over Steam",
                }));
                return;
            }
            if (hasTunnelPeer && reqSteamId != 0UL)
                DisconnectSteamSessions(reqSteamId, request.RemoteEndPoint);
            // Cap concurrent clients per config (Server/MaxClients).
            if (_sessions.Count >= Math.Max(1, MaxClients))
            {
                request.Reject(Protocol.Write(new RejectMsg { Reason = RejectReason.ServerFull, Detail = "the session is full" }));
                return;
            }
            string key = "";
            try { key = request.Data.GetString(); } catch { }
            if (key == ConnKey) { request.Accept(); return; }
            // A build with another protocol number: it cannot play here, and the player has to hear
            // which side must update. The reject travels in the refusal itself, where clients since
            // 0.4.3 already look for it.
            if (TryProtocolOfKey(key, out int theirs))
            {
                string detail = ModVersions.ProtocolMismatch(Protocol.Version, theirs, ModVersion);
                _log("[CoopNet] Refused " + request.RemoteEndPoint + ": " + detail);
                request.Reject(Protocol.Write(new RejectMsg { Reason = RejectReason.ProtocolMismatch, Detail = detail }));
                return;
            }
            request.Reject();
        }

        private static bool TryProtocolOfKey(string key, out int protocol)
        {
            protocol = 0;
            string prefix = Protocol.P2PConnectionKeyPrefix;
            return key != null && key.StartsWith(prefix, StringComparison.Ordinal) &&
                   int.TryParse(key.Substring(prefix.Length), out protocol);
        }

        private long _helloSentTick;
        private bool _hasHelloSentTick;

        private void OnPeerConnected(NetPeer peer)
        {
            if (Role == Role.Client)
            {
                _hostPeer = peer;
                State = LinkState.Handshaking;
                _helloSentTick = Clock.LocalTick;
                _hasHelloSentTick = true;
                string mySelection = "";
                try { mySelection = SailwindCoop.Avatar.AvatarCatalog.WireSelection(PlayerGuid, PlayerName); }
                catch { mySelection = ""; }
                mySelection = SanitizeAvatar(mySelection);
                _log("[CoopNet] Connected, sending Hello (avatar=" + mySelection + ")");
                peer.Send(new HelloMsg
                {
                    ProtocolVersion = Protocol.Version,
                    ModVersion = ModVersion,
                    WorldId = WorldIdProvider(),
                    GameBuild = GameBuild,
                    PlayerName = PlayerName,
                    SelectedAvatar = mySelection,
                    PlayerGuid = PlayerGuid,
                }, DeliveryMethod.ReliableOrdered);
            }
            else // Host
            {
                var session = new PeerSession { Peer = peer };
                if (OverSteam) _tunnel.TryGetPeer(new IPEndPoint(peer.Address, peer.Port), out session.SteamId, out session.SteamGeneration);
                _sessions[peer.Id] = session;
                _log("[CoopNet] Client connected (peer " + peer.Id + ", " + Origin(session) + "), waiting for Hello");
            }
        }

        private void DisconnectSteamSessions(ulong steamId, IPEndPoint exceptEndPoint = null)
        {
            if (Role != Role.Host || steamId == 0UL || _sessions.Count == 0) return;
            List<KeyValuePair<int, PeerSession>> stale = null;
            foreach (var kv in _sessions)
            {
                var s = kv.Value;
                if (s == null || s.SteamId != steamId) continue;
                if (exceptEndPoint != null && s.Peer != null && s.Peer.Port == exceptEndPoint.Port &&
                    Equals(s.Peer.Address, exceptEndPoint.Address))
                    continue;
                (stale ?? (stale = new List<KeyValuePair<int, PeerSession>>())).Add(kv);
            }
            if (stale == null) return;
            for (int i = 0; i < stale.Count; i++)
            {
                int key = stale[i].Key;
                var s = stale[i].Value;
                if (OverSteam && s.SteamId != 0UL) _pendingPeerDropGenerations[key] = s.SteamGeneration;
                _sessions.Remove(key);
                if (s.HandshakeDone)
                {
                    BroadcastNotice(s.Kicked ? GameplayNoticeKind.PlayerKicked : GameplayNoticeKind.PlayerLeft,
                                    s.PlayerNetId);
                    Registry.Remove(s.PlayerNetId);
                    _playerNames.Remove(s.PlayerNetId);
                    OnPlayerLeft?.Invoke(s.PlayerNetId);
                }
                try { s.Peer?.Disconnect(); } catch { }
            }
            BroadcastRoster();
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            if (Role == Role.Host)
            {
                bool hasSavedGen = _pendingPeerDropGenerations.TryGetValue(peer.Id, out long savedGen);
                if (hasSavedGen) _pendingPeerDropGenerations.Remove(peer.Id);
                _sessions.TryGetValue(peer.Id, out var s);
                _sessions.Remove(peer.Id);
                if (s != null && s.HandshakeDone)
                {
                    BroadcastNotice(s.Kicked ? GameplayNoticeKind.PlayerKicked : GameplayNoticeKind.PlayerLeft,
                                    s.PlayerNetId);
                    Registry.Remove(s.PlayerNetId);
                    _playerNames.Remove(s.PlayerNetId);
                    OnPlayerLeft?.Invoke(s.PlayerNetId);
                }
                if (OverSteam && _tunnel != null && info.Reason != DisconnectReason.Reconnect)
                {
                    ulong steamId = s != null ? s.SteamId : 0UL;
                    bool endPointInUse = false;
                    bool steamIdInUse = false;
                    foreach (var other in _sessions.Values)
                    {
                        if (other.Peer != null && peer.Port == other.Peer.Port && Equals(peer.Address, other.Peer.Address))
                            endPointInUse = true;
                        if (steamId != 0UL && other.SteamId == steamId)
                            steamIdInUse = true;
                    }
                    if (s != null)
                    {
                        if (!endPointInUse) _tunnel.DropPeer(new IPEndPoint(peer.Address, peer.Port), s.SteamGeneration);
                        if (steamId != 0UL && !steamIdInUse && !s.Kicked) _tunnel.DropPeer(steamId, s.SteamGeneration);
                    }
                    else if (!endPointInUse)
                    {
                        var ep = new IPEndPoint(peer.Address, peer.Port);
                        if (hasSavedGen) _tunnel.DropPeer(ep, savedGen);
                        else _tunnel.DropPeer(ep);
                    }
                }
                BroadcastRoster();
                _log("[CoopNet] Client disconnected (peer " + peer.Id + "): " + info.Reason);
            }
            else
            {
                // Ignore a late disconnect from a previous attempt's peer. A null _hostPeer means the
                // current attempt failed to connect and must still end as Failed.
                if (_hostPeer != null && _hostPeer != peer) return;
                _hostPeer = null;
                TryReadRejectFromDisconnect(info);
                if (State != LinkState.Rejected)
                {
                    State = LinkState.Failed;
                    LastError = string.IsNullOrEmpty(LastDisconnectReason)
                        ? "Disconnected: " + info.Reason
                        : LastDisconnectReason;
                    // A host that says why it refuses was handled above. One that refuses in silence
                    // is a build up to 0.4.3 with another protocol number, or a full session of one.
                    if (info.Reason == DisconnectReason.ConnectionRejected && string.IsNullOrEmpty(LastDisconnectReason))
                        LastError = "The host refused the connection without a reason. Most likely the host runs " +
                                    "another version of the mod (yours is " + ModVersion + ", protocol " + Protocol.Version +
                                    "): both players need the same one.";
                    // Steam knows why the host could not be reached; "ConnectionFailed" does not.
                    string steamFailure = OverSteam ? SteamLink.TakeFailure() : null;
                    if (!string.IsNullOrEmpty(steamFailure) && string.IsNullOrEmpty(LastDisconnectReason))
                        LastError = steamFailure;
                }
                _log("[CoopNet] Disconnected from host: " + info.Reason);
            }
        }

        /// <summary>The host duplicates a handshake RejectMsg into the disconnect packet (the plain
        /// reliable send may not flush before the shutdown) — recover the reason from there.</summary>
        private void TryReadRejectFromDisconnect(DisconnectInfo info)
        {
            try
            {
                var data = info.AdditionalData;
                if (data == null || data.EndOfData) return;
                MsgType type = Protocol.PeekType(data);
                if (type == MsgType.Reject)
                {
                    if (Protocol.ReadBody(type, data) is RejectMsg rej) HandleReject(rej);
                    return;
                }
                if (type == MsgType.Disconnect && Protocol.ReadBody(type, data) is DisconnectMsg disconnect)
                    LastDisconnectReason = disconnect.Reason;
            }
            catch { }
        }

        private void OnNetworkError(IPEndPoint endPoint, SocketError error)
        {
            LastError = "Network error: " + error;
            _log("[CoopNet] " + LastError + " (" + endPoint + ")");
        }

        private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
        {
            // This runs inside NetManager.PollEvents, i.e. inside CoopBehaviour.Update. An escaping
            // exception (malformed packet, a handler touching a destroyed object) would abort the whole
            // frame's tick, not just this packet — so nothing is allowed out of here.
            try
            {
                ReceivingUnreliable = method == DeliveryMethod.Unreliable;
                DispatchReceive(peer, reader);
            }
            catch (Exception e)
            {
                // A handler that throws usually throws for EVERY packet (a destroyed avatar, a boat that
                // went away). Unthrottled that is ~SnapshotHz x peers full stack traces per second, and
                // the disk I/O alone is the frame hitch this containment exists to avoid.
                //
                // Not routed through _log: that is the gated info sink, so with logging off (the default)
                // a receive path broken for the whole session left no trace at all. ReportError throttles
                // the same way and still writes a bounded number of lines while logging is off.
                Plugin.Logger.ReportError("[CoopNet] Receive handler failed", e, ref _receiveFailures);
            }
            // Packets replayed later from a deferred queue are not "arriving unreliable".
            finally { ReceivingUnreliable = false; }
        }

        private Runtime.CoopLog.Repeat _receiveFailures;
        private int _unknownTypeCount;
        private int _misdirectedCount;

        /// <summary>True while the packet being dispatched arrived Unreliable, i.e. its sender already
        /// tolerates losing it. Deferred queues use it to keep only the newest such snapshot.</summary>
        public bool ReceivingUnreliable { get; private set; }

        private void DispatchReceive(NetPeer peer, NetPacketReader reader)
        {
            MsgType type = Protocol.PeekType(reader);
            bool handshaked;
            if (Role == Role.Host)
            {
                if (!_sessions.TryGetValue(peer.Id, out var session)) return;
                handshaked = session.HandshakeDone;
            }
            else if (Role == Role.Client)
            {
                if (peer != _hostPeer) return;
                handshaked = State == LinkState.Connected;
            }
            else return;
            if (!MessageDirection.Accept(type, Role == Role.Host, handshaked))
            {
                // Not routed through _log: that sink is silent with logging off, and a wrong row in
                // MessageDirection would then look like a feature that simply does nothing.
                // Except a joining client: the host's unreliable snapshots routinely overtake the
                // reliable HelloAck, and dropping those is the expected outcome, not a fault.
                bool joining = Role == Role.Client && !handshaked;
                if (!joining && Plugin.Logger.ShouldReport(ref _misdirectedCount))
                    Plugin.Logger.LogWarning("[CoopNet] role=" + Role + " dropped " + type + " from peer " + peer.Id +
                         " handshaked=" + handshaked + " (occurrence #" + _misdirectedCount + ")");
                return;
            }

            NetTrafficStats.RecordRecv(type, reader.AvailableBytes + 1);
            INetMessage msg = Protocol.ReadBodyPooled(type, reader);
            if (msg == null)
            {
                // ReadBody already reported a malformed payload; only unknown types are news here, and a
                // spoofed/corrupt stream on the port can produce one per datagram.
                if (Plugin.Logger.ShouldReport(ref _unknownTypeCount))
                    _log("[CoopNet] Unknown or unreadable msgType " + (byte)type +
                         " - skipped (occurrence #" + _unknownTypeCount + ")");
                return;
            }

            switch (type)
            {
                case MsgType.Hello: HandleHello(peer, (HelloMsg)msg); break;
                case MsgType.HelloAck: HandleHelloAck((HelloAckMsg)msg); break;
                case MsgType.Reject: HandleReject((RejectMsg)msg); break;
                case MsgType.TimeSync: HandleTimeSync(peer, (TimeSyncMsg)msg); break;
                case MsgType.AvatarChange: HandleAvatarChange(peer, (AvatarChangeMsg)msg); break;
                case MsgType.SessionRoster: HandleSessionRoster((SessionRosterMsg)msg); break;
                case MsgType.GameplayNotice: HandleGameplayNotice((GameplayNoticeMsg)msg); break;
                case MsgType.Disconnect:
                    LastDisconnectReason = ((DisconnectMsg)msg).Reason;
                    _log("[CoopNet] Disconnect: " + LastDisconnectReason);
                    break;
                default:
                    // Gameplay message — hand to the Sync layer (Stage 1+).
                    OnGameMessage?.Invoke(type, msg, peer);
                    break;
            }
        }

        // -----------------------------------------------------------------
        // Handshake (host side)
        // -----------------------------------------------------------------

        private void HandleHello(NetPeer peer, HelloMsg hello)
        {
            if (Role != Role.Host) return;
            if (!_sessions.TryGetValue(peer.Id, out var session)) return;

            RejectReason reason = ValidateHello(hello, out string detail);
            if (reason != RejectReason.None)
            {
                _log("[CoopNet] Rejecting client: " + reason + " " + detail);
                var rej = new RejectMsg { Reason = reason, Detail = detail };
                peer.Send(rej, DeliveryMethod.ReliableOrdered);
                // A reliable send may not flush before the disconnect — duplicate the reason into the
                // disconnect packet itself, which LiteNetLib delivers as part of the shutdown handshake.
                peer.Disconnect(Protocol.Write(rej));
                if (OverSteam && session.SteamId != 0UL) _pendingPeerDropGenerations[peer.Id] = session.SteamGeneration;
                _sessions.Remove(peer.Id);
                return;
            }

            uint assigned = Registry.AllocateId();
            Registry.Register(assigned, NetObjKind.Player, assigned);
            session.HandshakeDone = true;
            session.PlayerNetId = assigned;
            session.PlayerGuid = hello.PlayerGuid;
            session.ClientWorldId = hello.WorldId ?? "";
            session.ModVersion = ModVersions.Clean(hello.ModVersion);
            session.GameBuild = ModVersions.SanitizeWireToken(hello.GameBuild, 64);
            session.PlayerName = string.IsNullOrEmpty(hello.PlayerName) ? ("Player" + assigned) : hello.PlayerName;
            string helloAvatar = SanitizeAvatar(hello.SelectedAvatar);
            if (SailwindCoop.Avatar.NpcAppearance.IsAutoKey(helloAvatar, out _, out bool helloHasSeed) && !helloHasSeed)
                helloAvatar = SailwindCoop.Avatar.NpcAppearance.FormatAutoWireKey(hello.PlayerGuid, session.PlayerName);
            session.SelectedAvatar = helloAvatar;
            session.VoiceKey = DeriveSessionVoiceKey(assigned, session.PlayerGuid);
            session.JoinState = MemberJoinState.Queued;
            _playerNames[assigned] = session.PlayerName;
            _playerNames[NetRegistry.HostPlayerNetId] = PlayerName;

            peer.Send(new HelloAckMsg
            {
                AssignedNetId = assigned,
                ServerTick = Clock.ServerTick,
                HostPlayerName = PlayerName,
            }, DeliveryMethod.ReliableOrdered);

            _log("[CoopNet] Client accepted: " + session.PlayerName + " -> NetId " + assigned +
                 " (" + Origin(session) + ")");
            OnClientReady?.Invoke(session);
            SendKnownAvatarsTo(peer);
            AnnounceAvatarToOthers(session);
            BroadcastRoster();
            BroadcastNotice(GameplayNoticeKind.PlayerJoined, assigned);
        }

        /// <summary>
        /// Host: right after accepting a client, tell it everyone's CURRENT avatar choice —
        /// the host's own and every other connected client's. Without this a selection made
        /// BEFORE the join never reaches the new client (Hello carries only the client's own
        /// choice, and AvatarChange only fires on a change). Reuses the existing AvatarChange
        /// message, so the wire format is unchanged.
        /// </summary>
        private void SendKnownAvatarsTo(NetPeer peer)
        {
            try
            {
                string mine = "";
                try { mine = SailwindCoop.Avatar.AvatarCatalog.WireSelection(PlayerGuid, PlayerName); } catch { }
                mine = SanitizeAvatar(mine);
                if (!string.IsNullOrWhiteSpace(mine))
                    peer.Send(new AvatarChangeMsg { NetId = NetRegistry.HostPlayerNetId, BundleFile = mine },
                              DeliveryMethod.ReliableOrdered);

                foreach (var s in _sessions.Values)
                {
                    if (!s.HandshakeDone || s.Peer == peer) continue;
                    string peerAvatar = SanitizeAvatar(s.SelectedAvatar);
                    if (string.IsNullOrWhiteSpace(peerAvatar)) continue;
                    peer.Send(new AvatarChangeMsg { NetId = s.PlayerNetId, BundleFile = peerAvatar },
                              DeliveryMethod.ReliableOrdered);
                }
                _log("[CoopNet] Sent known avatar selections to peer " + peer.Id +
                     " (host='" + mine + "')");
            }
            catch (Exception e)
            {
                _log("[CoopNet] SendKnownAvatarsTo: " + e.Message);
            }
        }

        /// <summary>
        /// Host: the other half of <see cref="SendKnownAvatarsTo"/> — tell the clients already in
        /// the session which avatar appearance the newly accepted client chose. Hello reaches only
        /// the host, so without this an earlier guest never learns the newcomer's choice.
        /// </summary>
        private void AnnounceAvatarToOthers(PeerSession session)
        {
            try
            {
                string peerAvatar = SanitizeAvatar(session.SelectedAvatar);
                if (string.IsNullOrWhiteSpace(peerAvatar)) return;
                var msg = new AvatarChangeMsg { NetId = session.PlayerNetId, BundleFile = peerAvatar };
                int sent = 0;
                foreach (var s in _sessions.Values)
                {
                    if (!s.HandshakeDone || s.Peer == session.Peer) continue;
                    s.Peer.Send(msg, DeliveryMethod.ReliableOrdered);
                    sent++;
                }
                if (sent > 0)
                    _log("[CoopNet] Announced avatar of NetId " + session.PlayerNetId + " to " + sent +
                         " other client(s)");
            }
            catch (Exception e)
            {
                _log("[CoopNet] AnnounceAvatarToOthers: " + e.Message);
            }
        }

        private RejectReason ValidateHello(HelloMsg h, out string detail)
        {
            detail = "";
            if (h.ProtocolVersion != Protocol.Version)
            {
                detail = ModVersions.ProtocolMismatch(Protocol.Version, h.ProtocolVersion, ModVersion);
                return RejectReason.ProtocolMismatch;
            }
            string hostBuild = ModVersions.SanitizeWireToken(GameBuild, 64);
            string guestBuild = ModVersions.SanitizeWireToken(h.GameBuild, 64);
            if (!ModVersions.SameGameFamily(GameBuild, h.GameBuild))
            {
                detail = "host Sailwind " + (hostBuild.Length == 0 ? "unknown" : hostBuild) +
                    ", guest Sailwind " + (guestBuild.Length == 0 ? "unknown" : guestBuild);
                return RejectReason.GameBuildMismatch;
            }
            if (hostBuild.Length > 0 && guestBuild.Length > 0 &&
                !string.Equals(hostBuild, guestBuild, StringComparison.Ordinal))
                _log("[CoopNet] Client runs Sailwind " + guestBuild + ", host " + hostBuild + ": same release line, accepted");
            // A different mod version is not a reason to refuse: the protocol number alone says whether
            // two builds understand each other (F1). Hosts up to 0.4.2 answered ModVersionMismatch here.
            string hostMod = ModVersions.SanitizeWireToken(ModVersion, ModVersions.MaxLength);
            string guestMod = ModVersions.SanitizeWireToken(h.ModVersion, ModVersions.MaxLength);
            if (hostMod.Length > 0 && guestMod.Length > 0 && hostMod != guestMod)
                _log("[CoopNet] Client runs mod " + guestMod + ", host " + hostMod + ": same protocol, accepted");
            if (!AcceptingClients)
            {
                detail = "the host closed this session to new players";
                return RejectReason.SessionLocked;
            }
            string hostWorld = WorldIdProvider() ?? "";
            // Only enforce when both sides actually know their world (Stage 0 may not).
            if (!string.IsNullOrEmpty(hostWorld) && !string.IsNullOrEmpty(h.WorldId) && h.WorldId != hostWorld)
            {
                detail = "different worlds/saves";
                return RejectReason.WorldMismatch;
            }
            return RejectReason.None;
        }

        // -----------------------------------------------------------------
        // Handshake (client side)
        // -----------------------------------------------------------------

        private void HandleHelloAck(HelloAckMsg ack)
        {
            if (Role != Role.Client) return;
            State = LinkState.Connected;
            LastError = "";
            LastDisconnectReason = "";
            MyNetId = ack.AssignedNetId;
            HasConnectedSuccessfully = true;
            // Seed the clock immediately with the host tick and handshake round trip.
            Clock.OnReply(_hasHelloSentTick ? _helloSentTick : Clock.LocalTick, ack.ServerTick);
            Registry.Register(ack.AssignedNetId, NetObjKind.Player, ack.AssignedNetId);
            Registry.Register(NetRegistry.HostPlayerNetId, NetObjKind.Player, NetRegistry.HostPlayerNetId);
            _playerNames[ack.AssignedNetId] = PlayerName;
            _playerNames[NetRegistry.HostPlayerNetId] = string.IsNullOrEmpty(ack.HostPlayerName) ? "Host" : ack.HostPlayerName;
            _log("[CoopNet] Accepted by host. My NetId=" + ack.AssignedNetId + ", host='" + ack.HostPlayerName + "'");
            OnAccepted?.Invoke(ack);
        }

        private void HandleReject(RejectMsg rej)
        {
            if (Role != Role.Client) return;
            if (rej != null && string.Equals(rej.Detail, Protocol.DedicatedRedirectMarker, StringComparison.Ordinal))
            {
                RedirectToDedicated = true;
                State = LinkState.Rejected;
                LastError = "";
                _log("[CoopNet] Host is a Dedicated/Bubble WorldServer; redirecting client session.");
                return;
            }
            State = LinkState.Rejected;
            string detail = ModVersions.SanitizeWireToken(rej.Detail, 240);
            LastError = rej.Reason == RejectReason.GameBuildMismatch
                ? "Different game versions: " + (detail.Length > 0 ? detail : "unknown") + "."
                : rej.Reason == RejectReason.ProtocolMismatch && detail.Length > 0
                ? "Different mod versions: " + detail + "."
                : "Host rejected: " + rej.Reason + " (" + detail + ")";
            _log("[CoopNet] " + LastError);
        }
    }
}
