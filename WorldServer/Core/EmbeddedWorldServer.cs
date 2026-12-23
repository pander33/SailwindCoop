using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public struct EmbeddedServerPacket
    {
        public byte Channel;
        public DeliveryMethod Method;
        public MsgType Type;
        public byte[] Payload;

        public INetMessage ReadMessage()
        {
            byte[] buf = Payload ?? Array.Empty<byte>();
            var reader = new NetDataReader(buf, 0, buf.Length);
            return Protocol.ReadBody(Type, reader);
        }
    }

    public struct EmbeddedDisconnectInfo
    {
        public bool Disconnected;
        public RejectReason Reason;
        public string Detail;
    }

    /// <summary>
    /// In-process transport bridge allowing the hosting game or smoke harnesses to drive WorldServerHost
    /// directly on the same process without sockets, while preserving byte-exact LiteNetLib framing.
    /// </summary>
    public sealed class EmbeddedWorldServer : IWorldServerTransport, IDisposable
    {
        private readonly Dictionary<uint, Queue<EmbeddedServerPacket>> _outbound = new Dictionary<uint, Queue<EmbeddedServerPacket>>();
        private readonly Dictionary<uint, EmbeddedDisconnectInfo> _disconnects = new Dictionary<uint, EmbeddedDisconnectInfo>();
        private uint _nextSessionId = 1;
        private bool _disposed;

        public WorldServerHost Host { get; }

        public EmbeddedWorldServer(string worldDir, ServerConfig overrideConfig = null)
        {
            Host = new WorldServerHost(worldDir, this, overrideConfig);
        }

        public uint ConnectLocalPeer(string endpoint = "inproc:local")
        {
            uint sessionId = _nextSessionId++;
            if (_nextSessionId == 0) _nextSessionId = 1;
            _outbound[sessionId] = new Queue<EmbeddedServerPacket>();
            _disconnects.Remove(sessionId);
            Host.OnPeerConnected(sessionId, endpoint);
            return sessionId;
        }

        public void DisconnectLocalPeer(uint sessionId, string reason = "local-disconnect")
        {
            Host.OnPeerDisconnected(sessionId, reason);
            _disconnects[sessionId] = new EmbeddedDisconnectInfo
            {
                Disconnected = true,
                Reason = RejectReason.None,
                Detail = reason ?? "",
            };
        }

        public void DeliverFromPeer(uint sessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (msg == null || _disposed) return;
            var w = new NetDataWriter();
            msg.Serialize(w);
            byte[] copy = w.CopyData();
            Host.OnPacketReceived(sessionId, channel, method, msg.Type, new ArraySegment<byte>(copy, 0, copy.Length));
        }

        public void DeliverRawFromPeer(uint sessionId, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        {
            if (_disposed) return;
            Host.OnPacketReceived(sessionId, channel, method, type, payload);
        }

        public bool TryDequeueToPeer(uint sessionId, out EmbeddedServerPacket packet)
        {
            if (_outbound.TryGetValue(sessionId, out Queue<EmbeddedServerPacket> q) && q.Count > 0)
            {
                packet = q.Dequeue();
                return true;
            }
            packet = default(EmbeddedServerPacket);
            return false;
        }

        public int PendingPacketCount(uint sessionId) =>
            _outbound.TryGetValue(sessionId, out Queue<EmbeddedServerPacket> q) ? q.Count : 0;

        public bool IsPeerDisconnected(uint sessionId, out RejectReason reason, out string detail)
        {
            if (_disconnects.TryGetValue(sessionId, out EmbeddedDisconnectInfo info) && info.Disconnected)
            {
                reason = info.Reason;
                detail = info.Detail;
                return true;
            }
            reason = RejectReason.None;
            detail = "";
            return false;
        }

        public void Tick(long nowMs) => Host.Tick(nowMs);

        public void DrainAndSave() => Host.DrainAndSave();

        void IWorldServerTransport.SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (msg == null || !_outbound.TryGetValue(peerSessionId, out Queue<EmbeddedServerPacket> q))
                return;
            var w = new NetDataWriter();
            msg.Serialize(w);
            byte resolvedChannel = channel < PeerExt.ChannelCount ? channel : PeerExt.ChannelFor(msg.Type);
            q.Enqueue(new EmbeddedServerPacket
            {
                Channel = resolvedChannel,
                Method = method,
                Type = msg.Type,
                Payload = w.CopyData(),
            });
        }

        void IWorldServerTransport.SendRawEnvelope(
            uint peerSessionId,
            byte channel,
            DeliveryMethod method,
            uint bubbleId,
            uint bubbleEpoch,
            uint senderNetId,
            MsgType innerType,
            ArraySegment<byte> innerPayload)
        {
            if (!_outbound.TryGetValue(peerSessionId, out Queue<EmbeddedServerPacket> q))
                return;
            var w = new NetDataWriter();
            w.Put(bubbleId);
            w.Put(bubbleEpoch);
            w.Put(senderNetId);
            w.Put((byte)innerType);
            w.Put(innerPayload.Count);
            if (innerPayload.Count > 0 && innerPayload.Array != null)
                w.Put(innerPayload.Array, innerPayload.Offset, innerPayload.Count);

            byte resolvedChannel = channel < PeerExt.ChannelCount ? channel : PeerExt.InteractiveChannel;
            q.Enqueue(new EmbeddedServerPacket
            {
                Channel = resolvedChannel,
                Method = method,
                Type = MsgType.RelayStampedEnvelope,
                Payload = w.CopyData(),
            });
        }

        void IWorldServerTransport.SendRawDirect(
            uint peerSessionId,
            byte channel,
            DeliveryMethod method,
            MsgType msgType,
            ArraySegment<byte> payload)
        {
            if (!_outbound.TryGetValue(peerSessionId, out Queue<EmbeddedServerPacket> q))
                return;
            byte[] copy = payload.Count > 0 && payload.Array != null ? new byte[payload.Count] : Array.Empty<byte>();
            if (copy.Length > 0)
                Buffer.BlockCopy(payload.Array, payload.Offset, copy, 0, copy.Length);

            byte resolvedChannel = channel < PeerExt.ChannelCount ? channel : PeerExt.ChannelFor(msgType);
            q.Enqueue(new EmbeddedServerPacket
            {
                Channel = resolvedChannel,
                Method = method,
                Type = msgType,
                Payload = copy,
            });
        }

        void IWorldServerTransport.DisconnectPeer(uint peerSessionId, RejectReason reason, string detail)
        {
            if (reason != RejectReason.None && _outbound.TryGetValue(peerSessionId, out Queue<EmbeddedServerPacket> q))
            {
                var rej = new RejectMsg
                {
                    Reason = reason,
                    Detail = detail ?? "",
                };
                var w = new NetDataWriter();
                rej.Serialize(w);
                q.Enqueue(new EmbeddedServerPacket
                {
                    Channel = PeerExt.InteractiveChannel,
                    Method = DeliveryMethod.ReliableOrdered,
                    Type = MsgType.Reject,
                    Payload = w.CopyData(),
                });
            }

            _disconnects[peerSessionId] = new EmbeddedDisconnectInfo
            {
                Disconnected = true,
                Reason = reason,
                Detail = detail ?? "",
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Host?.Dispose();
            _outbound.Clear();
            _disconnects.Clear();
        }
    }
}
