using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Private fixture-only envelope. Ordinary ItemState and MissionDeliver
    // are unchanged; their decoded and authoritative paths are reused.
    internal static class AtomicLeaderMissionProofWire
    {
        internal const ushort Subtype = 0x6846;
        private const byte Version = 1;
        private const int Prefix = 22, EnvelopeHeader = 6, MaxBody = 1024;
        internal enum Phase : byte { Hand = 1, Loose, Port }

        internal readonly struct Stamp
        {
            internal readonly Guid Route;
            internal readonly Phase Step;
            internal readonly uint Revision;
            internal Stamp(Guid route, Phase step, uint revision) { Route = route; Step = step; Revision = revision; }
            internal bool Valid => Route != Guid.Empty && Step >= Phase.Hand && Step <= Phase.Port && Revision != 0;
        }

        internal static bool Claims(ArraySegment<byte> body) => body.Array != null && body.Count >= 2 &&
            (ushort)(body.Array[body.Offset] | body.Array[body.Offset + 1] << 8) == Subtype;

        internal static WorldAdminEnvelopeMsg Pack(Stamp stamp, INetMessage native)
        {
            if (!stamp.Valid || (stamp.Step == Phase.Port ? !(native is MissionDeliverMsg) :
                !(native is ItemStateMsg state) || state.Revision != stamp.Revision)) return null;
            var w = new NetDataWriter();
            w.Put(Version); BubbleWire.PutGuid(w, stamp.Route); w.Put((byte)stamp.Step); w.Put(stamp.Revision);
            native.Serialize(w);
            if (w.Length <= Prefix || w.Length > Prefix + MaxBody) return null;
            return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = w.CopyData() };
        }

        internal static bool TryUnwrap(ArraySegment<byte> envelope, out Stamp stamp, out MsgType type, out ArraySegment<byte> body)
        {
            stamp = default; type = default; body = default;
            if (!Claims(envelope) || envelope.Count <= EnvelopeHeader + Prefix ||
                envelope.Count > EnvelopeHeader + Prefix + MaxBody) return false;
            try
            {
                var r = new NetDataReader(envelope.Array, envelope.Offset + 2, envelope.Offset + envelope.Count);
                if (r.GetInt() != envelope.Count - EnvelopeHeader || r.GetByte() != Version) return false;
                var decoded = new Stamp(BubbleWire.ReadGuid(r), (Phase)r.GetByte(), r.GetUInt());
                if (!decoded.Valid) return false;
                stamp = decoded;
                type = stamp.Step == Phase.Port ? MsgType.MissionDeliver : MsgType.ItemState;
                body = new ArraySegment<byte>(envelope.Array, envelope.Offset + EnvelopeHeader + Prefix,
                    envelope.Count - EnvelopeHeader - Prefix);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is IndexOutOfRangeException) { return false; }
        }
    }
}
