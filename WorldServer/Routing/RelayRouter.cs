using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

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
                sender.BubbleId == 0 || sender.BubbleId != bubble.BubbleId || bubble.LeaderNetId == 0u)
            {
                DroppedInvalidAuthority++;
                return false;
            }

            if (!peersByNetId.TryGetValue(bubble.LeaderNetId, out PeerEndpointInfo leaderPeer))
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

        public int RelayBubbleBroadcast(
            PeerEndpointInfo sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, PeerEndpointInfo> peersByNetId,
            MsgType msgType,
            ArraySegment<byte> payload,
            DeliveryMethod method)
        {
            if (sender == null || bubble == null || peersByNetId == null ||
                sender.BubbleId == 0 || sender.BubbleId != bubble.BubbleId ||
                bubble.LeaderNetId != sender.NetId)
            {
                // Non-leaders or stale peers cannot inject authoritative BubbleMembers state.
                if (msgType == MsgType.BoatState || msgType == MsgType.ControlState ||
                    msgType == MsgType.AnchorState || msgType == MsgType.MooringState ||
                    msgType == MsgType.BoatDamageState || msgType == MsgType.NpcBoatState)
                {
                    DroppedInvalidAuthority++;
                    return 0;
                }
                if (bubble == null || sender == null || sender.BubbleId == 0 || sender.BubbleId != bubble.BubbleId)
                {
                    DroppedInvalidAuthority++;
                    return 0;
                }
            }

            byte channel = PeerExt.ChannelFor(msgType);
            int sent = 0;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint targetNetId = bubble.MemberNetIds[i];
                if (targetNetId == sender.NetId) continue;
                if (!peersByNetId.TryGetValue(targetNetId, out PeerEndpointInfo member) || !member.IsPlaying) continue;
                if (member.BubbleId != bubble.BubbleId) continue;

                _transport.SendRawDirect(member.PeerSessionId, channel, method, msgType, payload);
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
                rawPayload.Array == null || rawPayload.Count < 9)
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
            float maxDist = isShout ? ShoutVoiceRangeMeters : NormalVoiceRangeMeters;
            float maxDistSq = maxDist * maxDist;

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

                _transport.SendToPeer(member.PeerSessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, voice);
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

                    _transport.SendRawDirect(member.PeerSessionId, PeerExt.BulkStateChannel, DeliveryMethod.Unreliable, MsgType.FarBoatState, payload);
                    sent++;
                }
            }

            FarBoatRelayed += sent;
            return sent;
        }
    }

    public sealed class LiteNetLibWorldTransport : IWorldServerTransport, INetEventListener, IDisposable
    {
        public const string ConnectionKey = "sailwind_coop";

        private readonly NetManager _net;
        private readonly Dictionary<uint, NetPeer> _peersById = new Dictionary<uint, NetPeer>();
        private readonly Dictionary<int, uint> _peerIdsByLiteId = new Dictionary<int, uint>();
        private uint _nextSessionId = 1;
        private bool _disposed;

        public event Action<uint, string> PeerConnected;
        public event Action<uint, string> PeerDisconnected;
        public event Action<uint, byte, DeliveryMethod, MsgType, ArraySegment<byte>> PacketReceived;
        public event Action<uint, int> PeerLatencyUpdated;

        public int BoundPort => _net.LocalPort;
        public int PeerCount => _peersById.Count;

        public LiteNetLibWorldTransport(int updateTimeMs = 15, int disconnectTimeoutMs = 15000)
        {
            _net = new NetManager(this)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = updateTimeMs,
                DisconnectTimeout = disconnectTimeoutMs,
                AutoRecycle = false,
                UnconnectedMessagesEnabled = false,
            };
        }

        public bool Start(string bindAddress, int port, int maxClients)
        {
            _maxClients = Math.Max(1, maxClients);
            IPAddress ipv4 = IPAddress.Any;
            if (!string.IsNullOrWhiteSpace(bindAddress) &&
                !string.Equals(bindAddress, "0.0.0.0", StringComparison.Ordinal) &&
                IPAddress.TryParse(bindAddress.Trim(), out IPAddress parsed))
            {
                ipv4 = parsed;
            }
            return ipv4.AddressFamily == AddressFamily.InterNetworkV6
                ? _net.Start(IPAddress.Any, ipv4, port)
                : _net.Start(ipv4, IPAddress.IPv6Any, port);
        }

        private int _maxClients = 32;

        public void PollEvents()
        {
            if (!_disposed && _net.IsRunning)
                _net.PollEvents();
        }

        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (!_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            var w = new NetDataWriter();
            w.Put((byte)msg.Type);
            msg.Serialize(w);
            byte resolvedChannel = channel < PeerExt.ChannelCount ? channel : PeerExt.ChannelFor(msg.Type);
            peer.Send(w, resolvedChannel, method);
        }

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
            byte resolvedChannel = channel < PeerExt.ChannelCount ? channel : PeerExt.InteractiveChannel;
            peer.Send(w, resolvedChannel, method);
        }

        public void SendRawDirect(
            uint peerSessionId,
            byte channel,
            DeliveryMethod method,
            MsgType msgType,
            ArraySegment<byte> payload)
        {
            if (!_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            var w = new NetDataWriter();
            w.Put((byte)msgType);
            if (payload.Count > 0 && payload.Array != null)
                w.Put(payload.Array, payload.Offset, payload.Count);
            byte resolvedChannel = channel < PeerExt.ChannelCount ? channel : PeerExt.ChannelFor(msgType);
            peer.Send(w, resolvedChannel, method);
        }

        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail)
        {
            if (!_peersById.TryGetValue(peerSessionId, out NetPeer peer)) return;
            if (reason != RejectReason.None)
            {
                SendToPeer(peerSessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new RejectMsg
                {
                    Reason = reason,
                    Detail = detail ?? "",
                });
            }
            peer.Disconnect();
        }

        void INetEventListener.OnConnectionRequest(ConnectionRequest request)
        {
            if (_peersById.Count >= _maxClients)
            {
                request.Reject();
                return;
            }
            request.AcceptIfKey(ConnectionKey);
        }

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            uint id = _nextSessionId++;
            if (_nextSessionId == 0) _nextSessionId = 1;
            _peersById[id] = peer;
            _peerIdsByLiteId[peer.Id] = id;
            PeerConnected?.Invoke(id, peer.Address + ":" + peer.Port);
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_peerIdsByLiteId.TryGetValue(peer.Id, out uint id))
            {
                _peerIdsByLiteId.Remove(peer.Id);
                _peersById.Remove(id);
                PeerDisconnected?.Invoke(id, disconnectInfo.Reason.ToString());
            }
        }

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            try
            {
                if (!_peerIdsByLiteId.TryGetValue(peer.Id, out uint sessionId) || reader.AvailableBytes < 1)
                    return;

                MsgType type = (MsgType)reader.GetByte();
                int offset = reader.Position;
                int count = reader.AvailableBytes;
                byte[] copy = count > 0 ? new byte[count] : Array.Empty<byte>();
                if (count > 0) Buffer.BlockCopy(reader.RawData, offset, copy, 0, count);
                PacketReceived?.Invoke(sessionId, channelNumber, deliveryMethod, type, new ArraySegment<byte>(copy, 0, count));
            }
            finally
            {
                reader.Recycle();
            }
        }

        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            if (_peerIdsByLiteId.TryGetValue(peer.Id, out uint id))
                PeerLatencyUpdated?.Invoke(id, latency);
        }

        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            reader.Recycle();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_net.IsRunning) _net.Stop();
            _peersById.Clear();
            _peerIdsByLiteId.Clear();
        }
    }
}
