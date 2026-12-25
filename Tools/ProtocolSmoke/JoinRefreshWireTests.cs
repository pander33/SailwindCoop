using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

internal static class JoinRefreshWireTests
{
    internal static void Run(List<string> failures)
    {
        ushort refreshOp = (ushort)ScopedAuthorityOp.JoinRefresh;
        if (refreshOp != 212)
            failures.Add("JoinRefresh op must be 212 (free above 208..211).");
        if (!ScopedAuthorityWire.IsScoped(refreshOp))
            failures.Add("ScopedAuthorityWire.IsScoped must include JoinRefresh.");
        if (ScopedAuthorityWire.FromClient(refreshOp))
            failures.Add("JoinRefresh is server-to-client only.");

        foreach (ushort taken in new ushort[] { 208, 209, 210, 211 })
        {
            if (ScopedAuthorityWire.IsScoped(taken))
                failures.Add("ScopedAuthorityWire.IsScoped must not swallow subtype " + taken + ".");
        }

        var key = new ScopedJoinKey(Guid.NewGuid(), 7, 11, 3, 250, 99, 100);
        var fence = new ScopedJoinFence(key, 4, 2, 10, 11, 12);
        var env = ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinRefresh, fence);
        if (env.SubType != refreshOp || env.Payload.Length != ScopedAuthorityWire.FenceBytes)
            failures.Add("JoinRefresh envelope subtype or payload size mismatch.");

        var packet = Protocol.Write(env).CopyData();
        var reader = new NetDataReader(packet, 1, packet.Length);
        if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) is BubbleControlEnvelopeMsg decoded) ||
            !reader.EndOfData || decoded.SubType != refreshOp ||
            !ScopedAuthorityWire.TryFence(decoded, out var readFence) || !readFence.Equals(fence))
        {
            failures.Add("JoinRefresh did not round-trip ScopedJoinFence cleanly.");
        }

        var truncated = new BubbleControlEnvelopeMsg { SubType = refreshOp, Payload = env.Payload.Take(env.Payload.Length - 1).ToArray() };
        if (ScopedAuthorityWire.TryFence(truncated, out _))
            failures.Add("Truncated JoinRefresh payload must be rejected.");

        var oversized = new BubbleControlEnvelopeMsg { SubType = refreshOp, Payload = env.Payload.Concat(new byte[] { 0 }).ToArray() };
        if (ScopedAuthorityWire.TryFence(oversized, out _))
            failures.Add("Oversized JoinRefresh payload must be rejected.");

        var badFence = new ScopedJoinFence(key, 4, 2, 10, 10, 12);
        var badEnv = ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinRefresh, badFence);
        if (ScopedAuthorityWire.TryFence(badEnv, out _))
            failures.Add("Invalid JoinRefresh fence with duplicate barriers must be rejected.");
    }
}
