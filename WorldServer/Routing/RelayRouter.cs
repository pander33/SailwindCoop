using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace SailwindCoop.WorldServer
{
    public interface IWorldServerTransport
    {
        void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg);
        void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method,
                             uint bubbleId, uint bubbleEpoch, uint senderNetId,
                             MsgType innerType, ArraySegment<byte> innerPayload);
        void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method,
                           MsgType msgType, ArraySegment<byte> payload);
        void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail);
    }

    public sealed class PeerEndpointInfo
    {
        public uint PeerSessionId;
        public uint NetId;
        public uint BubbleId;
        public uint BubbleEpoch;
        public bool IsPlaying;
        public bool IsBubbleLeader;
        internal bool SupportsStampedBoatState;
        internal bool SupportsScopedItemStreams;
        public Vector3 RealPos;
        public readonly HashSet<ushort> HorizonBoats = new HashSet<ushort>();
    }

    /// <summary>
    /// Routes bubble-scoped simulation streams, stamps RelayStampedEnvelope requests to
    /// BubbleLeader with server-verified TrueSenderNetId, and distance-filters VoiceData
    /// without decoding audio or loading physics colliders.
    /// </summary>
    public sealed class RelayRouter
    {
        public const float NormalVoiceRangeMeters = 70f;
        public const float ShoutVoiceRangeMeters = 135f;

        private readonly IWorldServerTransport _transport;

        public long LeaderRequestsForwarded { get; private set; }
        public long BroadcastPacketsRelayed { get; private set; }
        public long VoicePacketsRelayed { get; private set; }
        public long VoicePacketsFilteredOut { get; private set; }
        public long DroppedInvalidAuthority { get; private set; }
        public long FarBoatRelayed { get; private set; }

        public RelayRouter(IWorldServerTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        public bool ForwardToBubbleLeader(
            PeerEndpointInfo sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, PeerEndpointInfo> peersByNetId,
            MsgType innerType,
            ArraySegment<byte> innerPayload,
            DeliveryMethod method)
        {
            if (sender == null || bubble == null || peersByNetId == null ||
                sender.BubbleId == 0 || sender.BubbleId != bubble.BubbleId ||
                bubble.LeaderNetId == 0u || sender.NetId == bubble.LeaderNetId)
            {
                DroppedInvalidAuthority++;
                return false;
            }

            if (!peersByNetId.TryGetValue(bubble.LeaderNetId, out PeerEndpointInfo leaderPeer) || !leaderPeer.IsPlaying)
            {
                DroppedInvalidAuthority++;
                return false;
            }

            byte channel = PeerExt.ChannelFor(innerType);
            _transport.SendRawEnvelope(
                leaderPeer.PeerSessionId,
                channel,
                method,
                bubble.BubbleId,
                bubble.BubbleEpoch,
                sender.NetId,
                innerType,
                innerPayload);

            LeaderRequestsForwarded++;
            return true;
        }

        private static bool IsPeerPersonalBroadcast(MsgType type)
        {
            switch (type)
            {
                case MsgType.PlayerState:
                case MsgType.BeltState:
                case MsgType.CrewNote:
                case MsgType.PlayerSound:
                case MsgType.ChartCursor:
                    return true;
                default:
                    return false;
            }
        }

        public int RelayBubbleBroadcast(
            PeerEndpointInfo sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, PeerEndpointInfo> peersByNetId,
            MsgType msgType,
            ArraySegment<byte> payload,
            DeliveryMethod method,
            uint excludeNetId = 0u)
            => RelayBubbleBroadcast(sender, bubble, peersByNetId, msgType, payload, method, excludeNetId, null);

        internal int RelayBubbleBroadcast(
            PeerEndpointInfo sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, PeerEndpointInfo> peersByNetId,
            MsgType msgType,
            ArraySegment<byte> payload,
            DeliveryMethod method,
            uint excludeNetId,
            Func<PeerEndpointInfo, bool> stampFor)
        {
            if (sender == null || bubble == null || peersByNetId == null ||
                sender.BubbleId == 0 || sender.BubbleId != bubble.BubbleId)
            {
                DroppedInvalidAuthority++;
                return 0;
            }

            if (bubble.LeaderNetId != sender.NetId && !IsPeerPersonalBroadcast(msgType))
            {
                // Non-leaders or stale peers cannot inject authoritative BubbleMembers state.
                DroppedInvalidAuthority++;
                return 0;
            }

            byte channel = PeerExt.ChannelFor(msgType);
            var broadcast = new WorldFanout(_transport, msgType, payload);
            int sent = 0;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint targetNetId = bubble.MemberNetIds[i];
                if (targetNetId == sender.NetId || (excludeNetId != 0u && targetNetId == excludeNetId)) continue;
                if (!peersByNetId.TryGetValue(targetNetId, out PeerEndpointInfo member) || !member.IsPlaying) continue;
                if (member.BubbleId != bubble.BubbleId) continue;

                if (stampFor != null && stampFor(member))
                {
                    if (member.BubbleEpoch != bubble.BubbleEpoch) continue;
                    _transport.SendRawEnvelope(member.PeerSessionId, channel, method, bubble.BubbleId,
                        bubble.BubbleEpoch, sender.NetId, msgType, payload);
                }
                else broadcast.Send(member.PeerSessionId, channel, method);
                sent++;
            }

            BroadcastPacketsRelayed += sent;
            return sent;
        }

        public int RelayVoice(
            PeerEndpointInfo sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, PeerEndpointInfo> peersByNetId,
            ArraySegment<byte> rawPayload)
        {
            if (sender == null || bubble == null || peersByNetId == null ||
                sender.BubbleId == 0 || sender.BubbleId != bubble.BubbleId ||
                rawPayload.Array == null || rawPayload.Count < 8)
            {
                VoicePacketsFilteredOut++;
                return 0;
            }

            var reader = new NetDataReader(rawPayload.Array, rawPayload.Offset, rawPayload.Offset + rawPayload.Count);
            VoiceDataMsg voice = Protocol.ReadBody(MsgType.VoiceData, reader) as VoiceDataMsg;
            if (voice == null)
            {
                DroppedInvalidAuthority++;
                return 0;
            }

            // Stamp authentic sender NetId to prevent speaker spoofing.
            voice.SpeakerNetId = sender.NetId;
            bool isShout = (voice.Flags & (byte)VoiceFlags.Shout) != 0;
            bool isEndMarker = (voice.Flags & (byte)VoiceFlags.EndOfBurst) != 0 && voice.Length == 0;
            float maxDist = (isShout ? ShoutVoiceRangeMeters : NormalVoiceRangeMeters) + (isEndMarker ? 15f : 0f);
            float maxDistSq = maxDist * maxDist;
            var broadcast = new WorldFanout(_transport, voice);

            int sent = 0;
            int droppedDistance = 0;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint targetNetId = bubble.MemberNetIds[i];
                if (targetNetId == sender.NetId) continue;
                if (!peersByNetId.TryGetValue(targetNetId, out PeerEndpointInfo member) || !member.IsPlaying)
                {
                    droppedDistance++;
                    continue;
                }
                if (member.BubbleId != bubble.BubbleId ||
                    (member.RealPos - sender.RealPos).sqrMagnitude > maxDistSq)
                {
                    droppedDistance++;
                    continue;
                }

                broadcast.Send(member.PeerSessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
                sent++;
            }

            VoicePacketsRelayed += sent;
            VoicePacketsFilteredOut += droppedDistance;
            return sent;
        }

        public int RelayFarBoatState(
            ushort boatIndex,
            PeerEndpointInfo sender,
            IReadOnlyList<ActiveBubble> allBubbles,
            IReadOnlyDictionary<uint, PeerEndpointInfo> peersByNetId,
            ArraySegment<byte> payload)
        {
            if (sender == null || allBubbles == null || peersByNetId == null) return 0;

            var broadcast = new WorldFanout(_transport, MsgType.FarBoatState, payload);
            int sent = 0;
            for (int b = 0; b < allBubbles.Count; b++)
            {
                ActiveBubble bubble = allBubbles[b];
                if (bubble.BubbleId == sender.BubbleId) continue;
                if (!bubble.HorizonBoatIndices.Contains(boatIndex)) continue;

                for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                {
                    uint targetNetId = bubble.MemberNetIds[m];
                    if (!peersByNetId.TryGetValue(targetNetId, out PeerEndpointInfo member) || !member.IsPlaying)
                        continue;

                    broadcast.Send(member.PeerSessionId, PeerExt.BulkStateChannel, DeliveryMethod.Unreliable);
                    sent++;
                }
            }

            FarBoatRelayed += sent;
            return sent;
        }
    }

    public sealed partial class LiteNetLibWorldTransport : IWorldServerTransport, IWorldFrameTransport, ISecureWorldTransport, INetEventListener, IDisposable
    {
        public const string ConnectionKey = "sailwind_coop";

        private readonly Stopwatch _secureClock = Stopwatch.StartNew();
        private readonly SecurePacketLayer _secureLayer;
        private ServerIdentity _identity;

        // Every published server sets the key players remember. Without it the key lives as long as the transport.
        internal ServerIdentity Identity
        {
            get => _identity ?? (_identity = ServerIdentity.CreateTemporary());
            set => _identity = value;
        }

        SecureOfferMsg ISecureWorldTransport.CreateOffer(string worldId, byte[] challenge, out byte[] ephemeralPrivate) =>
            Identity.CreateOffer(worldId, challenge, _secureClock.ElapsedMilliseconds, out ephemeralPrivate);

        bool ISecureWorldTransport.InstallSession(uint sessionId, SecureSession session)
        {
            if (_disposed || !_peersById.TryGetValue(sessionId, out NetPeer peer)) return false;
            _secureLayer.Install(peer, session);
            return true;
        }

        bool ISecureWorldTransport.IsConfirmed(uint sessionId) =>
            _peersById.TryGetValue(sessionId, out NetPeer peer) && _secureLayer.IsConfirmed(peer);

        private readonly NetManager _net;
        private readonly WorldTrafficCounters[] _traffic = new WorldTrafficCounters[256];
        public WorldTrafficCounters GetTraffic(MsgType type) => _traffic[(byte)type];
        // UDP payload totals as the socket saw them: protocol headers, encryption and resends included.
        internal NetStatistics WireStatistics => _net.Statistics;
        private readonly Dictionary<uint, NetPeer> _peersById = new Dictionary<uint, NetPeer>();
        private readonly Dictionary<int, uint> _peerIdsByLiteId = new Dictionary<int, uint>();
        private readonly Dictionary<int, long> _pendingAcceptTicks = new Dictionary<int, long>();
        private uint _nextSessionId = 1;
        private bool _disposed;

        public event Action<uint, string> PeerConnected;
        public event Action<uint, string> PeerDisconnected;
        internal event Action<uint, PlayerCharacterStateMsg> PeerDepartingWithCharacter;
        public event Action<uint, byte, DeliveryMethod, MsgType, ArraySegment<byte>> PacketReceived;
        public event Action<uint, int> PeerLatencyUpdated;
        internal event Action<uint, int, int, long, long> PeerLinkSampled;

        public int BoundPort => _net.LocalPort;
        public int PeerCount => _peersById.Count;
        private bool _everBound;
        private bool RecordBind(bool started)
        {
            _everBound |= started;
            return started;
        }

        internal bool IsIdleUnboundCandidate => !_everBound && !_disposed && !_net.IsRunning && _net.LocalPort == 0 &&
            _nextSessionId == 1 && _peersById.Count == 0 && _pendingAcceptTicks.Count == 0;
        public Func<LanHost> LanHostProvider { get; set; }

        public LiteNetLibWorldTransport(int updateTimeMs = 15, int disconnectTimeoutMs = 45000, int mtuOverride = 0)
        {
            _secureLayer = new SecurePacketLayer(true, () => _secureClock.ElapsedMilliseconds);
            _net = new NetManager(this, _secureLayer)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = updateTimeMs,
                DisconnectTimeout = disconnectTimeoutMs,
                AutoRecycle = false,
                EnableStatistics = true,
                UnconnectedMessagesEnabled = true,
                BroadcastReceiveEnabled = true,
            };
            if (mtuOverride > 0)
                _net.MtuOverride = mtuOverride;
        }

        private bool _paidFixtureLoopback;
        internal bool IsBoundToPaidFixtureLoopback => _paidFixtureLoopback && !_disposed && _net.IsRunning;

        internal bool StartPaidFixtureLoopback(int port)
        {
            if (HasOwnerLoopback) return false;
#if EMBEDDED_OWNER_UNITY_QA
            if (_unityOwnerQuarantineSelected) return false;
#endif
            if (_disposed || _net.IsRunning || _paidFixtureLoopback) return false;
            _maxClients = 2;
            _net.IPv6Enabled = false;
            _net.UnconnectedMessagesEnabled = false;
            _net.BroadcastReceiveEnabled = false;
            _paidFixtureLoopback = RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port));
            return _paidFixtureLoopback;
        }

        public bool Start(string bindAddress, int port, int maxClients)
        {
            if (HasOwnerLoopback) return false;
#if EMBEDDED_OWNER_UNITY_QA
            if (_unityOwnerQuarantineSelected) return false;
#endif
            if (_paidFixtureLoopback) return false;
            _maxClients = Math.Max(1, maxClients);
            string trimmed = bindAddress != null ? bindAddress.Trim() : "";
            if (string.IsNullOrEmpty(trimmed) ||
                string.Equals(trimmed, "0.0.0.0", StringComparison.Ordinal) ||
                string.Equals(trimmed, "::", StringComparison.Ordinal))
            {
                _net.IPv6Enabled = Socket.OSSupportsIPv6;
                return RecordBind(_net.Start(IPAddress.Any, IPAddress.IPv6Any, port));
            }

            if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                _net.IPv6Enabled = Socket.OSSupportsIPv6;
                return RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port));
            }

            if (!IPAddress.TryParse(trimmed, out IPAddress parsed))
                return false;

            if (parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any))
            {
                _net.IPv6Enabled = Socket.OSSupportsIPv6;
                return RecordBind(_net.Start(IPAddress.Any, IPAddress.IPv6Any, port));
            }

            if (IPAddress.IsLoopback(parsed))
            {
                _net.IPv6Enabled = Socket.OSSupportsIPv6;
                return RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port));
            }

            if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (!Socket.OSSupportsIPv6) return false;
                _net.IPv6Enabled = true;
                return RecordBind(_net.Start(IPAddress.Loopback, parsed, port));
            }

            _net.IPv6Enabled = false;
            return RecordBind(_net.Start(parsed, IPAddress.IPv6Loopback, port));
        }

        private int _maxClients = 32;

        public void PollEvents()
        {
            if (!_disposed && _net.IsRunning)
            {
#if HEADLESS_SERVER
                OwnerAuthFixture?.PollExpiry();
#endif
#if EMBEDDED_OWNER_UNITY_QA
                _unityOwnerQuarantine?.PollExpiry();
#endif
                _net.PollEvents();
#if EMBEDDED_OWNER_UNITY_QA
                _unityOwnerQuarantine?.PollExpiry();
#endif
#if HEADLESS_SERVER
                OwnerAuthFixture?.PollExpiry();
#endif
            }
        }

        internal bool IsRelaySession(uint peerSessionId) =>
            !_disposed && _embeddedAdmission != null && _embeddedAdmission.IsRelaySeat(peerSessionId);

        internal int GetReliableQueueCount(uint peerSessionId, byte channel, bool ordered = true)
        {
            if (_disposed || !_peersById.TryGetValue(peerSessionId, out NetPeer peer) || peer == null || peer.ConnectionState != ConnectionState.Connected)
                return 0;
            try { return peer.GetPacketsCountInReliableQueue(channel, ordered); }
            catch { return 0; }
        }

        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (msg == null || !_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            try
            {
                var w = new NetDataWriter();
                w.Put((byte)msg.Type);
                msg.Serialize(w);
                if (msg.Type == MsgType.ModManifest && w.Length > MaxModManifestWireBytes)
                {
                    DisconnectPeer(peerSessionId, RejectReason.ModVersionMismatch,
                        "The server mod catalog exceeds the transfer limit. Ask the administrator to reduce the catalog.");
                    return;
                }
                _traffic[(byte)msg.Type].FramesPrepared++;
                SendChecked(peer, w, msg.Type, channel, method
#if EMBEDDED_OWNER_UNITY_QA
                    , msg.Type == MsgType.ModManifest && method == DeliveryMethod.ReliableOrdered &&
                        channel == PeerExt.InteractiveChannel ? _unityQaOffers?.FindArm(peer, peerSessionId, msg) : null
#endif
                    );
            }
            catch (Exception ex)
            {
                // Serialization/transport faults on a single peer must not crash the server loop.
                if (_reportedSendFaults.Add(msg.Type))
                    Console.WriteLine("[Net] " + msg.Type + " was not sent: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private readonly HashSet<MsgType> _reportedSendFaults = new HashSet<MsgType>(); // one line per type

        public void SendRawEnvelope(
            uint peerSessionId,
            byte channel,
            DeliveryMethod method,
            uint bubbleId,
            uint bubbleEpoch,
            uint senderNetId,
            MsgType innerType,
            ArraySegment<byte> innerPayload)
        {
            if (innerPayload.Count < 0 || innerPayload.Count > BubbleWire.MaxEnvelopeBytes) return;
            if (!_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            var w = new NetDataWriter();
            w.Put((byte)MsgType.RelayStampedEnvelope);
            w.Put(bubbleId);
            w.Put(bubbleEpoch);
            w.Put(senderNetId);
            w.Put((byte)innerType);
            w.Put(innerPayload.Count);
            if (innerPayload.Count > 0 && innerPayload.Array != null)
                w.Put(innerPayload.Array, innerPayload.Offset, innerPayload.Count);
            _traffic[(byte)MsgType.RelayStampedEnvelope].FramesPrepared++;
            SendChecked(peer, w, MsgType.RelayStampedEnvelope, channel, method);
        }

        public void SendRawDirect(
            uint peerSessionId,
            byte channel,
            DeliveryMethod method,
            MsgType msgType,
            ArraySegment<byte> payload)
        {
            if (payload.Count < 0 || payload.Count > BubbleWire.MaxEnvelopeBytes) return;
            if (!_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            var w = new NetDataWriter();
            w.Put((byte)msgType);
            if (payload.Count > 0 && payload.Array != null)
                w.Put(payload.Array, payload.Offset, payload.Count);
            _traffic[(byte)msgType].FramesPrepared++;
            SendChecked(peer, w, msgType, channel, method);
        }

        private const int MaxModManifestWireBytes = 4 * 1024 * 1024;

        void IWorldFrameTransport.SendFrame(uint sessionId, byte channel, DeliveryMethod method, MsgType type,
            NetDataWriter frame, bool firstRecipient)
        {
            if (firstRecipient) _traffic[(byte)type].FramesPrepared++;
            if (_peersById.TryGetValue(sessionId, out NetPeer peer))
                SendChecked(peer, frame, type, channel, method);
        }

        private void SendChecked(NetPeer peer, NetDataWriter writer, MsgType msgType, byte preferredChannel, DeliveryMethod method
#if EMBEDDED_OWNER_UNITY_QA
            , SailwindCoop.Runtime.EmbeddedUnityOfferRecorder.Arm qaOffer = null
#endif
            )
        {
            if (peer == null || peer.ConnectionState != ConnectionState.Connected || writer == null) return;
            int maxBytes = BubbleWire.MaxEnvelopeBytes;
            if (method == DeliveryMethod.ReliableOrdered)
            {
                if (msgType == MsgType.ModManifest) maxBytes = MaxModManifestWireBytes;
                else if (msgType == MsgType.CrewRosterState) maxBytes = CrewRosterStateMsg.MaxWireBytes;
                else if (msgType == MsgType.VesselLifecycleState) maxBytes = VesselLifecycleStateMsg.MaxWireBytes;
            }
            if (writer.Length > maxBytes) return;
            try
            {
                int maxSingle = peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable);
                if (msgType == MsgType.VoiceData && writer.Length > maxSingle)
                    return;

                byte channel = PeerExt.ChannelForSend(msgType, writer.Length, maxSingle, method, out DeliveryMethod actualMethod, out bool upgraded);
                if (!upgraded && preferredChannel < PeerExt.ChannelCount)
                    channel = preferredChannel;
                peer.Send(writer, channel, actualMethod);
                _traffic[(byte)msgType].SentPackets++;
                _traffic[(byte)msgType].SentBytes += writer.Length;
#if EMBEDDED_OWNER_UNITY_QA
                if (qaOffer != null && msgType == MsgType.ModManifest && actualMethod == DeliveryMethod.ReliableOrdered &&
                    channel == PeerExt.InteractiveChannel)
                    _unityQaOffers?.ObserveSendReturned(qaOffer, peer, writer.Data, writer.Length);
#endif
            }
            catch
            {
                // Transient peer disconnect or MTU socket race must not throw out of the server loop.
            }
        }

        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail)
        {
            if (!_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            NetDataWriter shutdownWriter = null;
            string safeDetail = detail ?? "";
            if (safeDetail.Length > 240) safeDetail = safeDetail.Substring(0, 240);
            if (reason != RejectReason.None)
            {
                var rej = new RejectMsg
                {
                    Reason = reason,
                    Detail = safeDetail,
                };
                SendToPeer(peerSessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, rej);
                shutdownWriter = Protocol.Write(rej);
            }
            else if (!string.IsNullOrWhiteSpace(safeDetail))
            {
                var disc = new DisconnectMsg { Reason = safeDetail };
                SendToPeer(peerSessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, disc);
                shutdownWriter = Protocol.Write(disc);
            }
            try
            {
                if (shutdownWriter != null) peer.Disconnect(shutdownWriter);
                else peer.Disconnect();
            }
            catch { }
        }

        private void PrunePendingAccepts()
        {
            if (_pendingAcceptTicks.Count == 0) return;
            int now = Environment.TickCount;
            List<int> expired = null;
            foreach (var kv in _pendingAcceptTicks)
            {
                if (unchecked((uint)(now - kv.Value)) > 15000u)
                    (expired ?? (expired = new List<int>())).Add(kv.Key);
            }
            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    _pendingAcceptTicks.Remove(expired[i]);
                    ForgetEmbeddedPendingSeat(expired[i]);
                }
            }
        }

        void INetEventListener.OnConnectionRequest(ConnectionRequest request)
        {
#if EMBEDDED_OWNER_UNITY_QA
            if (_unityOwnerQuarantineSelected)
            {
                if (_unityOwnerQuarantine == null) request.Reject();
                else _unityOwnerQuarantine.HandleConnectionRequest(request);
                return;
            }
#endif
#if HEADLESS_SERVER
            if (OwnerAuthFixture != null)
            {
                string privateData = "";
                try { privateData = request.Data?.GetString(64); } catch { }
                if (!OwnerAuthFixture.ConnectData.TryHandle(request, privateData)) request.Reject();
                return;
            }
#endif
            PrunePendingAccepts();
            if (HasOwnerLoopback && _embeddedAdmission == null &&
                !IPAddress.Loopback.Equals(request.RemoteEndPoint.Address))
            {
                request.Reject();
                return;
            }
            int inflight = Math.Max(_peersById.Count, _net.ConnectedPeersCount) + _pendingAcceptTicks.Count;
            if (_embeddedAdmission == null &&
                (_peersById.Count >= _maxClients || _net.ConnectedPeersCount >= _maxClients || inflight >= _maxClients + 8))
            {
                request.Reject(Protocol.Write(new RejectMsg
                {
                    Reason = RejectReason.ServerFull,
                    Detail = "Server is full.",
                }));
                return;
            }
            string incomingKey = "";
            try { incomingKey = request.Data != null ? request.Data.GetString(64) : ""; }
            catch { incomingKey = ""; }

            if (string.Equals(incomingKey, ConnectionKey, StringComparison.Ordinal))
            {
                EmbeddedGuestAdmission.Seat seat = null;
                if (_embeddedAdmission != null)
                {
                    var remote = request.RemoteEndPoint;
                    var decision = _embeddedAdmission.TryReserve(remote.Address, remote.Port, out seat);
                    bool carrierFull = Math.Max(_peersById.Count, _net.ConnectedPeersCount) >= _embeddedAdmission.PhysicalCeiling;
                    if (decision != EmbeddedGuestAdmission.Admission.Reserved || carrierFull)
                    {
                        _embeddedAdmission.Release(seat);
                        bool full = carrierFull || decision == EmbeddedGuestAdmission.Admission.Full;
                        request.Reject(Protocol.Write(new RejectMsg
                        {
                            Reason = full ? RejectReason.ServerFull : RejectReason.SessionLocked,
                            Detail = full ? "Server is full." : "Wait for the hosted owner to finish joining.",
                        }));
                        return;
                    }
                }
                try
                {
                    NetPeer accepted = request.Accept();
                    if (accepted != null)
                    {
                        if (seat != null && !TryHoldEmbeddedAcceptedSeat(accepted, seat))
                            accepted.Disconnect();
                        else
                        {
                            _pendingAcceptTicks[accepted.Id] = Environment.TickCount;
                            seat = null; // the exact successfully owned pending peer is now responsible
                        }
                    }
                }
                finally { if (seat != null) _embeddedAdmission.Release(seat); }
                return;
            }

            request.Reject();
        }

        // IPv6 needs the brackets: without them the port reads as part of the address.
        internal static string FormatEndpoint(IPEndPoint remote) =>
            (remote.Address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + remote.Address + "]" : remote.Address.ToString()) +
            ":" + remote.Port;

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            bool observesAcceptance = _embeddedAdmission != null;
#if EMBEDDED_OWNER_UNITY_QA
            observesAcceptance = true;
#endif
            long acceptanceStamp = 0;
            bool hadAcceptance = observesAcceptance && _pendingAcceptTicks.TryGetValue(peer.Id, out acceptanceStamp);
            if (_embeddedAdmission != null &&
                (!IsOriginalEmbeddedDisconnect(peer) || _peerIdsByLiteId.ContainsKey(peer.Id))) return;
            _pendingAcceptTicks.Remove(peer.Id);
            uint id = _nextSessionId++;
            if (_nextSessionId == 0) _nextSessionId = 1;
#if EMBEDDED_OWNER_UNITY_QA
            if (_unityOwnerQuarantineSelected)
            {
                if (_unityOwnerQuarantine == null) peer.Disconnect();
                else _unityOwnerQuarantine.ObserveConnected(peer, id);
                return;
            }
#endif
#if HEADLESS_SERVER
            if (OwnerAuthFixture != null && !OwnerAuthFixture.TryClaim(peer, id))
            {
                peer.Disconnect();
                return;
            }
#endif
            if (_embeddedAdmission != null && !TryMapEmbeddedAcceptedSeat(peer, id, hadAcceptance, acceptanceStamp))
            {
                peer.Disconnect();
                return;
            }
            _peersById[id] = peer;
            _peerIdsByLiteId[peer.Id] = id;
#if EMBEDDED_OWNER_UNITY_QA
            try { PeerConnected?.Invoke(id, FormatEndpoint(peer)); }
            catch
            {
                ForgetUnityQaGuestUnmappedPeer(peer);
                throw;
            }
            CompleteUnityQaGuestStockMapping(peer, id, hadAcceptance, acceptanceStamp);
#else
            PeerConnected?.Invoke(id, FormatEndpoint(peer));
#endif
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            _secureLayer.Retire(peer);
            var data = disconnectInfo.AdditionalData;
            bool hasPacket = data != null && !data.IsNull;
            try
            {
#if EMBEDDED_OWNER_UNITY_QA
                if (_unityOwnerQuarantineSelected)
                {
                    _unityOwnerQuarantine?.ObserveDisconnected(peer);
                    return;
                }
#endif
                if (_embeddedAdmission != null && !IsOriginalEmbeddedDisconnect(peer)) return;
                _pendingAcceptTicks.Remove(peer.Id);
                ForgetEmbeddedPendingSeat(peer.Id);
#if EMBEDDED_OWNER_UNITY_QA
                ForgetUnityQaGuestUnmappedPeer(peer);
#endif
                if (!_peerIdsByLiteId.TryGetValue(peer.Id, out uint id))
                {
#if HEADLESS_SERVER
                    OwnerAuthFixture?.Cleanup(peer, 0);
#endif
                    return;
                }
#if HEADLESS_SERVER
                OwnerAuthFixture?.Cleanup(peer, id);
#endif
#if EMBEDDED_OWNER_UNITY_QA
                _unityQaOffers?.ObserveDisconnected(peer);
                ForgetUnityQaGuestMapping(peer, id);
#endif
                _peerIdsByLiteId.Remove(peer.Id);
                _peersById.Remove(id);
                try
                {
                    if (disconnectInfo.Reason == DisconnectReason.RemoteConnectionClose &&
                        CharacterDepartureWire.TryRead(data, out var finalState))
                        PeerDepartingWithCharacter?.Invoke(id, finalState);
                }
                finally
                {
                    try { PeerDisconnected?.Invoke(id, disconnectInfo.Reason.ToString()); }
                    finally { _embeddedAdmission?.ReleaseOrdinarySession(id); }
                }
            }
            finally
            {
                // With AutoRecycle off, a packet-backed event is ours, even if its payload is empty.
                // Events without a packet are recycled by LiteNetLib itself.
                if (hasPacket) data.Recycle();
            }
        }

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            try
            {
#if EMBEDDED_OWNER_UNITY_QA
                if (_unityOwnerQuarantineSelected) return; // No application dispatch on this private listener.
#endif
                if (!_peerIdsByLiteId.TryGetValue(peer.Id, out uint sessionId) || reader.AvailableBytes < 1)
                    return;
                if (_embeddedAdmission != null && !IsOriginalEmbeddedReceive(peer, sessionId)) return;

#if HEADLESS_SERVER
                if (OwnerAuthFixture != null && !OwnerAuthFixture.ConnectData.CanReceiveFromAcceptedPeer(peer, sessionId))
                    return; // stale queue after retirement, even before LiteNetLib emits disconnect
#endif
                MsgType type = (MsgType)reader.GetByte();
#if HEADLESS_SERVER
                if (OwnerAuthFixture != null && !EmbeddedOwnerAuthFixture.AllowsSetupMessage(type))
                    return;
#endif
                int offset = reader.Position;
                int count = reader.AvailableBytes;
                if (count > BubbleWire.MaxEnvelopeBytes)
                    return;
                _traffic[(byte)type].ReceivedPackets++;
                _traffic[(byte)type].ReceivedBytes += count + 1;
                byte[] copy = count > 0 ? new byte[count] : Array.Empty<byte>();
                if (count > 0) Buffer.BlockCopy(reader.RawData, offset, copy, 0, count);
                PacketReceived?.Invoke(sessionId, channelNumber, deliveryMethod, type, new ArraySegment<byte>(copy, 0, count));
            }
            catch
            {
                // Malformed packet or dispatch fault must not terminate LiteNetLib PollEvents().
            }
            finally
            {
                reader.Recycle();
            }
        }

        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            if (!_peerIdsByLiteId.TryGetValue(peer.Id, out uint id))
                return;
            int averageRtt = peer.RoundTripTime;
            PeerLatencyUpdated?.Invoke(id, averageRtt);
            // The callback reports the latest pong RTT halved, while RoundTripTime is smoothed.
            int sampleRtt = Math.Min(2500, Math.Max(0, latency)) * 2;
            PeerLinkSampled?.Invoke(id, averageRtt, sampleRtt, peer.Statistics.PacketsSent, peer.Statistics.PacketLoss);
        }

        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        private long _lanReplyWindowTickMs;
        private int _lanRepliesInWindow;

        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            try
            {
#if EMBEDDED_OWNER_UNITY_QA
                if (_unityOwnerQuarantineSelected) return;
#endif
                if (LanHostProvider == null || !LanBeacon.IsQuery(reader))
                    return;

                long nowMs = Environment.TickCount;
                if (unchecked((uint)(nowMs - _lanReplyWindowTickMs)) >= 1000u)
                {
                    _lanReplyWindowTickMs = nowMs;
                    _lanRepliesInWindow = 0;
                }
                if (++_lanRepliesInWindow > 64)
                    return;

                LanHost host = LanHostProvider();
                if (host != null)
                {
                    var w = new NetDataWriter();
                    LanBeacon.WriteReply(w, host);
                    _net.SendUnconnectedMessage(w, remoteEndPoint);
                }
            }
            catch { }
            finally
            {
                reader.Recycle();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            LanHostProvider = null;
            _embeddedAdmission?.Close();
            _embeddedAdmissionPending?.Clear();
#if EMBEDDED_OWNER_UNITY_QA
            try
            {
                CloseUnityQaGuestObservation();
                CloseUnityQaOfferRecorder();
                _unityOwnerQuarantine?.Close();
            }
            finally
            {
                try { if (_net.IsRunning) _net.Stop(); }
                finally
                {
                    _pendingAcceptTicks.Clear();
                    _peersById.Clear();
                    _peerIdsByLiteId.Clear();
                }
            }
#else
#if HEADLESS_SERVER
            OwnerAuthFixture?.ConnectData.CloseGeneration();
            OwnerAuthFixture = null;
#endif
            if (_net.IsRunning) _net.Stop();
            _pendingAcceptTicks.Clear();
            _peersById.Clear();
            _peerIdsByLiteId.Clear();
#endif
        }
    }
}
