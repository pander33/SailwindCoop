using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Negotiated client-to-world-server trailer for simulation samples only.
    // The authenticated connection binds the holder/run; an old sample cannot
    // be revived by re-electing the same peer with a new transfer.
    internal readonly struct ScopedPoseStamp
    {
        internal const int Bytes = 14;
        internal readonly ushort Boat;
        internal readonly uint Generation, Epoch, Transfer;

        internal ScopedPoseStamp(ScopedLease lease)
            : this(lease.Boat, lease.Generation, lease.Epoch, lease.Transfer) { }

        internal ScopedPoseStamp(ushort boat, uint generation, uint epoch, uint transfer)
        {
            Boat = boat; Generation = generation; Epoch = epoch; Transfer = transfer;
        }

        internal bool Matches(ScopedLease lease) => Boat == lease.Boat &&
            Generation == lease.Generation && Epoch == lease.Epoch && Transfer == lease.Transfer;

        internal static bool IsPose(MsgType type) => type == MsgType.BoatState ||
            type == MsgType.FarBoatState || type == MsgType.BubbleCheckpoint;

        internal static void Append(NetDataWriter writer, ScopedPoseStamp[] stamps)
        {
            foreach (var stamp in stamps)
            {
                writer.Put(stamp.Boat); writer.Put(stamp.Generation); writer.Put(stamp.Epoch); writer.Put(stamp.Transfer);
            }
            writer.Put((byte)stamps.Length);
        }

        internal static bool TrySplit(ArraySegment<byte> wire, out ArraySegment<byte> body, out ScopedPoseStamp[] stamps)
        {
            body = default; stamps = null;
            if (wire.Array == null || wire.Count < Bytes + 2) return false;
            int end = wire.Offset + wire.Count;
            int count = wire.Array[end - 1];
            if (count < 1 || count > BubbleCheckpointMsg.MaxVessels || count * Bytes + 1 >= wire.Count) return false;
            int start = end - 1 - Bytes * count;
            body = new ArraySegment<byte>(wire.Array, wire.Offset, start - wire.Offset);
            var reader = new NetDataReader(wire.Array, start, end - 1);
            stamps = new ScopedPoseStamp[count];
            for (int i = 0; i < stamps.Length; i++)
                stamps[i] = new ScopedPoseStamp(reader.GetUShort(), reader.GetUInt(), reader.GetUInt(), reader.GetUInt());
            return reader.EndOfData;
        }
    }
}
