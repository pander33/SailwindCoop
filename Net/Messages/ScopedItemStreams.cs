using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Only these six gameplay messages use this optional route contract.
    // Their existing bodies and the existing RSE envelope stay byte-for-byte compatible.
    // Old producers send raw bodies; the server can attest their current connection
    // and role, but cannot recover the emission epoch of a raw packet from a retained leader.
    internal static class ScopedItemStreams
    {
        private const int TypeOffset = 3 * sizeof(uint);
        private const int HeaderBytes = TypeOffset + sizeof(byte) + sizeof(int);
        private const int MaxBodyBytes = 8192; // The largest ordinary body is a 128-mark chart chunk.

        internal static bool IsRequest(MsgType type) =>
            type == MsgType.InstrumentRequest || type == MsgType.OrbRequest || type == MsgType.ChartRequest;
        internal static bool IsState(MsgType type) =>
            type == MsgType.InstrumentState || type == MsgType.OrbState || type == MsgType.ChartState;
        internal static bool IsStream(MsgType type) => IsRequest(type) || IsState(type);

        internal static bool ClaimsStream(ArraySegment<byte> wire) =>
            wire.Array != null && wire.Count > TypeOffset && IsStream((MsgType)wire.Array[wire.Offset + TypeOffset]);

        internal static bool TryUnwrap(ArraySegment<byte> wire, out uint bubble, out uint epoch, out uint sender,
            out MsgType kind, out ArraySegment<byte> body)
        {
            bubble = epoch = sender = 0; kind = default; body = default;
            if (wire.Array == null || wire.Count <= HeaderBytes || wire.Count > HeaderBytes + MaxBodyBytes)
                return false;
            var r = new NetDataReader(wire.Array, wire.Offset, wire.Offset + wire.Count);
            bubble = r.GetUInt(); epoch = r.GetUInt(); sender = r.GetUInt();
            kind = (MsgType)r.GetByte();
            int length = r.GetInt();
            if (bubble == 0 || epoch == 0 || sender == 0 || !IsStream(kind) || length != wire.Count - HeaderBytes)
                return false;
            body = new ArraySegment<byte>(wire.Array, wire.Offset + HeaderBytes, length);
            return true;
        }

        internal static bool TryWrite(NetDataWriter writer, uint bubble, uint epoch, uint sender, INetMessage msg)
        {
            if (bubble == 0 || epoch == 0 || sender == 0 || !IsStream(msg.Type)) return false;
            var written = Protocol.WriteShared(msg);
            int length = written.Length - 1;
            if (length <= 0 || length > MaxBodyBytes) return false;
            writer.Reset();
            writer.Put((byte)MsgType.RelayStampedEnvelope);
            writer.Put(bubble); writer.Put(epoch); writer.Put(sender);
            writer.Put((byte)msg.Type); writer.Put(length);
            writer.Put(written.Data, 1, length);
            return true;
        }

        internal static bool IsCurrentState(RelayStampedEnvelopeMsg env, uint bubble, uint epoch, uint leader) =>
            bubble != 0 && epoch != 0 && leader != 0 &&
            env.BubbleId == bubble && env.BubbleEpoch == epoch && env.TrueSenderNetId == leader &&
            IsState(env.InnerMsgType) && env.InnerPayload != null && env.InnerPayload.Length > 0 &&
            env.InnerPayload.Length <= MaxBodyBytes;
    }
}
