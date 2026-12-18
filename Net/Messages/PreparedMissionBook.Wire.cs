using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal sealed partial class PreparedMissionBook
    {
        internal static WorldAdminEnvelopeMsg Project(ulong worldEpoch, Guid viewer, uint subscription, byte[] body)
        {
            var wire = new NetDataWriter();
            wire.Put(worldEpoch);
            BubbleWire.PutGuid(wire, viewer);
            wire.Put(subscription);
            BubbleWire.PutBytesInt(wire, body, MaxBytes);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.PreparedMissionHistory, Payload = wire.CopyData() };
        }

        internal static PreparedMissionBook ReadProjection(byte[] payload, ulong worldEpoch, Guid viewer, uint subscription)
        {
            if (payload == null || payload.Length > MaxBytes + 32 || payload.Length < 32) return null;
            var wire = new NetDataReader(payload);
            if (wire.GetULong() != worldEpoch || BubbleWire.ReadGuid(wire) != viewer || wire.GetUInt() != subscription)
                return null;
            byte[] body = BubbleWire.ReadBytesInt(wire, MaxBytes);
            if (!wire.EndOfData) throw new InvalidDataException("Trailing private mission history payload.");
            return Decode(body);
        }
    }
}
