#if !PERF_BASELINE
using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void VerifyBootstrapFrameParity()
    {
        const uint sessionId = 29;
        foreach (int chunkSize in new[] { 1024, 32768, 65536 })
        {
            var packed = new byte[2 * chunkSize + 17];
            new Random(139).NextBytes(packed);
            var sink = new PerfWireSink { Capture = new List<(uint, byte, DeliveryMethod, byte[])>() };
            var retaining = new CapturingTransport();
            WorldServerHost.SendBootstrapChunks(sink, sessionId, packed, chunkSize, 3);
            WorldServerHost.SendBootstrapChunks(retaining, sessionId, packed, chunkSize, 3);
            Assert(sink.Frames == 3 && sink.Capture.Count == 3 && retaining.Sent.Count == 3, "missing bootstrap chunk");
            for (int i = 0; i < 3; i++)
            {
                var chunk = sink.Capture[i];
                var reader = new NetDataReader(chunk.Bytes);
                int start = i * chunkSize;
                int length = Math.Min(packed.Length - start, chunkSize);
                Assert(chunk.Session == sessionId && chunk.Channel == PeerExt.BulkStateChannel &&
                    chunk.Method == DeliveryMethod.ReliableOrdered && reader.GetByte() == (byte)MsgType.JoinBootstrapChunk &&
                    reader.GetULong() == sessionId && reader.GetInt() == i && reader.GetInt() == length &&
                    reader.AvailableBytes == length, "bootstrap wire header or order changed");
                var original = packed.Skip(start).Take(length);
                var captured = (JoinBootstrapChunkMsg)retaining.Sent[i].Msg;
                Assert(chunk.Bytes.Skip(chunk.Bytes.Length - length).SequenceEqual(original) &&
                    captured.Data.SequenceEqual(original) && captured.ChunkIndex == i && captured.SessionId == sessionId,
                    "bootstrap payload was aliased or altered");
            }
        }
    }
}
#endif
