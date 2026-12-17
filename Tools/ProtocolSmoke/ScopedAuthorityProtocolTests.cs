using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

internal static class ScopedAuthorityProtocolTests
{
    internal static void Run(List<string> failures)
    {
        var key = new ScopedJoinKey(Guid.NewGuid(), 5, 6, 12, 100, 40, 35);
        var lease = new ScopedLease(key, Guid.NewGuid(), 9, 3, 10, 7, 42, 110);
        var pose = new ScopedPoseStamp(lease);
        var cp = new BubbleCheckpointMsg
        {
            BubbleId = lease.Bubble, BubbleEpoch = lease.Epoch, Tick = 130,
            Vessels = new[] { new VesselCheckpointDto
            {
                VesselId = lease.Vessel, BoatIndex = lease.Boat, Generation = lease.Generation
            } }
        };

        // Embedded's transient grant proof must never leak to the legacy serializer.
        byte[] legacy = Protocol.Write(cp).CopyData();
        cp.ScopedStamps = new[] { pose };
        byte[] defaultWire = Protocol.Write(cp).CopyData();
        if (!legacy.SequenceEqual(defaultWire))
            failures.Add("Legacy/default BubbleCheckpoint serialized the transient scoped grants.");

        // Test actual transport framing: the type byte is outside the payload
        // offset, and the receiving server strips exactly the negotiated trailer.
        var writer = Protocol.Write(cp);
        ScopedPoseStamp.Append(writer, cp.ScopedStamps);
        byte[] scoped = writer.CopyData();
        var wire = new ArraySegment<byte>(scoped, 1, scoped.Length - 1);
        if (!ScopedPoseStamp.TrySplit(wire, out var body, out var stamps) ||
            stamps.Length != 1 || !stamps[0].Matches(lease) || !body.SequenceEqual(legacy.Skip(1)))
        {
            failures.Add("Negotiated checkpoint split did not preserve the exact legacy body and scoped grant.");
            return;
        }
        var reader = new NetDataReader(body.Array, body.Offset, body.Offset + body.Count);
        if (!(Protocol.ReadBody(MsgType.BubbleCheckpoint, reader) is BubbleCheckpointMsg roundTrip) ||
            !reader.EndOfData || roundTrip.Vessels[0].VesselId != lease.Vessel || roundTrip.ScopedStamps != null)
            failures.Add("Relayed checkpoint no longer decodes as the original legacy payload.");
        if (stamps[0].Matches(new ScopedLease(key, lease.Vessel, lease.Boat, lease.Generation,
            lease.Bubble, lease.Epoch, lease.Transfer + 1, lease.SampleTick)))
            failures.Add("Earlier stamp was treated as the replacement grant.");

        scoped[scoped.Length - 1] = BubbleCheckpointMsg.MaxVessels + 1;
        if (ScopedPoseStamp.TrySplit(wire, out _, out _))
            failures.Add("Negotiated codec did not bound the number of vessel stamps.");
    }
}
