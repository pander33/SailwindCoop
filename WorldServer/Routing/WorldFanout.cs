using System;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Optional transport fast path. Consume the writer synchronously, without modifying it.
    // The writer is owned by a single fan-out, never by a static or pooled scratch buffer.
    internal interface IWorldFrameTransport
    {
        void SendFrame(uint sessionId, byte channel, DeliveryMethod method, MsgType type,
            NetDataWriter frame, bool firstRecipient);
    }

    /// <summary>
    /// Stack-local, lazy frame for one synchronous broadcast. Only identical wire bodies may share it.
    /// No eligible recipients => no serialization. Filtering and MTU decisions stay per recipient.
    /// </summary>
    internal struct WorldFanout
    {
        private readonly IWorldServerTransport _transport;
        private readonly IWorldFrameTransport _frames;
        private readonly INetMessage _message;
        private readonly MsgType _type;
        private readonly ArraySegment<byte> _raw;
        private NetDataWriter _frame;
        private bool _failed;

        internal WorldFanout(IWorldServerTransport transport, INetMessage message)
            : this(transport, message.Type, default)
        {
            _message = message;
        }

        internal WorldFanout(IWorldServerTransport transport, MsgType type, ArraySegment<byte> raw)
        {
            _transport = transport;
            // Keep the normal per-peer ModManifest rejection path intact.
            _frames = type == MsgType.ModManifest ? null : transport as IWorldFrameTransport;
            _message = null;
            _type = type;
            _raw = raw;
            _frame = null;
            _failed = false;
        }

        internal void Send(uint sessionId, byte channel, DeliveryMethod method)
        {
            if (_frames == null)
            {
                if (_message != null) _transport.SendToPeer(sessionId, channel, method, _message);
                else _transport.SendRawDirect(sessionId, channel, method, _type, _raw);
                return;
            }

            bool first = _frame == null;
            if (first)
            {
                if (_failed) return;
                try
                {
                    if (_message != null)
                    {
                        _frame = Protocol.Write(_message);
                    }
                    else
                    {
                        if (_raw.Count > BubbleWire.MaxEnvelopeBytes) return;
                        var writer = new NetDataWriter(true, _raw.Count + 1);
                        writer.Put((byte)_type);
                        if (_raw.Count > 0) writer.Put(_raw.Array, _raw.Offset, _raw.Count);
                        _frame = writer;
                    }
                }
                catch
                {
                    // Same isolation as SendToPeer, without retrying a broken serializer per peer.
                    _failed = true;
                    return;
                }
            }
            _frames.SendFrame(sessionId, channel, method, _type, _frame, first);
        }
    }

    /// <summary>Per-type application bytes (including type), not UDP bytes. Read on the owner thread.</summary>
    public struct WorldTrafficCounters
    {
        public long FramesPrepared;
        public long SentPackets;
        public long SentBytes;
        public long ReceivedPackets;
        public long ReceivedBytes;
    }
}
