using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // --network-perf: real role/recipient filtering and encoding, no socket or UDP stack.
    // For the original checkout, source-link this file with PERF_BASELINE defined:
    // only the optional encoded-transport interface and the expected frame count differ.
    private sealed class PerfWireSink : IWorldServerTransport
#if !PERF_BASELINE
        , IWorldFrameTransport
#endif
    {
        public long Frames, Sends, Bytes;
        public List<(uint Session, byte Channel, DeliveryMethod Method, byte[] Bytes)> Capture;

        public void SendToPeer(uint id, byte channel, DeliveryMethod method, INetMessage msg)
        {
            // Same fresh writer, type byte and Serialize as the unoptimized LiteNetLib transport.
            Record(id, channel, method, Protocol.Write(msg), true);
        }

        public void SendRawDirect(uint id, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> body)
        {
            var w = new NetDataWriter();
            w.Put((byte)type);
            if (body.Count > 0) w.Put(body.Array, body.Offset, body.Count);
            Record(id, channel, method, w, true);
        }

#if !PERF_BASELINE
        public void SendFrame(uint id, byte channel, DeliveryMethod method, MsgType type, NetDataWriter frame, bool first)
            => Record(id, channel, method, frame, first);
#endif
        private void Record(uint id, byte channel, DeliveryMethod method, NetDataWriter frame, bool first)
        {
            if (first) Frames++;
            Sends++;
            Bytes += frame.Length;
            if (Capture != null) Capture.Add((id, channel, method, frame.CopyData()));
        }

        public void SendRawEnvelope(uint id, byte channel, DeliveryMethod method, uint bubble, uint epoch,
            uint sender, MsgType type, ArraySegment<byte> payload)
        {
            var w = new NetDataWriter();
            w.Put((byte)MsgType.RelayStampedEnvelope);
            w.Put(bubble);
            w.Put(epoch);
            w.Put(sender);
            w.Put((byte)type);
            w.Put(payload.Count);
            if (payload.Count > 0) w.Put(payload.Array, payload.Offset, payload.Count);
            Record(id, channel, method, w, true);
        }
        public void DisconnectPeer(uint id, RejectReason reason, string detail) { }
    }

    private static PlayerStateMsg FanoutPose() => new PlayerStateMsg
    {
        NetId = 2, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Tick = 123456,
        Pos = new Vector3(15, 2, 6), Vel = new Vector3(1, 0, 0), Rot = Quaternion.identity,
        HeadRot = Quaternion.identity, HasLocalAnim = true, MoveSpeed = 1f
    };

    private static WorldServerHost FanoutHost(string tempRoot, PerfWireSink sink, int recipients,
        out ActiveBubble group, out WorldClientSession sender)
    {
        var cfg = new ServerConfig { WorldId = "fanout-perf", Port = 0, UseRealStarterWorld = false };
        var host = new WorldServerHost(Path.Combine(tempRoot, Guid.NewGuid().ToString("N")), sink, cfg);
        group = new ActiveBubble { BubbleId = 3, LeaderNetId = 2, BubbleEpoch = 1 };
        ((IDictionary<uint, ActiveBubble>)host.Clusterer.CurrentBubbles)[group.BubbleId] = group;
        for (uint id = 2; id <= recipients + 2; id++)
        {
            var s = new WorldClientSession { NetId = id, SessionId = 10 + id, Stage = PeerJoinStage.Playing };
            s.Routing.NetId = id;
            s.Routing.PeerSessionId = s.SessionId;
            s.Routing.BubbleId = group.BubbleId;
            s.Routing.IsPlaying = true;
            group.MemberNetIds.Add(id);
            host.Sessions.ByNetId.Add(id, s);
        }
        sender = host.Sessions.ByNetId[2];
        sink.Sends = sink.Bytes = sink.Frames = 0;
        return host;
    }

    private static void VerifyNetworkFanout(string tempRoot)
    {
        var sink = new PerfWireSink();
        using var host = FanoutHost(tempRoot, sink, 3, out var group, out var sender);
        sink.Capture = new List<(uint, byte, DeliveryMethod, byte[])>();
        var peers = host.Sessions.ByNetId.ToDictionary(kv => kv.Key, kv => kv.Value.Routing);
        var pose = FanoutPose();
        var expected = Protocol.Write(pose).CopyData();
        void Check(string label, byte[] bytes, byte channel, DeliveryMethod method)
        {
            Assert(sink.Capture.Count == 2 && sink.Capture[0].Session == 13 && sink.Capture[1].Session == 15,
                label + ": sender/ineligible excluded, recipients remain in order");
            Assert(sink.Capture.All(p => p.Channel == channel && p.Method == method && p.Bytes.SequenceEqual(bytes)),
                label + ": wire bytes/channel/method unchanged");
#if PERF_BASELINE
            Assert(sink.Frames == 2, label + ": baseline reserializes for each recipient");
#else
            Assert(sink.Frames == 1, label + ": exactly one prepared frame");
#endif
            sink.Capture.Clear();
            sink.Frames = 0;
        }

        host.Sessions.ByNetId[4].Stage = PeerJoinStage.LoadingBootstrap;
        host.BroadcastWithinBubbleInternal(sender, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, pose);
        Check("poses", expected, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
        var body = new ArraySegment<byte>(expected, 1, expected.Length - 1);
        host.Router.RelayBubbleBroadcast(sender.Routing, group, peers, pose.Type, body,
            DeliveryMethod.ReliableOrdered, excludeNetId: 4);
        Check("raw body with offset", expected, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);

        peers[4].RealPos = new Vector3(150, 0, 0);
        var voice = new VoiceDataMsg { Sequence = 1, Length = 2 };
        voice.Buffer[0] = 15;
        voice.Buffer[1] = 19;
        var source = Protocol.Write(voice).CopyData();
        host.Router.RelayVoice(sender.Routing, group, peers, new ArraySegment<byte>(source, 1, source.Length - 1));
        voice.SpeakerNetId = sender.NetId;
        Check("voice stamp and range", Protocol.Write(voice).CopyData(), PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);

        group.MemberNetIds.Clear();
        group.MemberNetIds.Add(sender.NetId);
        host.BroadcastWithinBubbleInternal(sender, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, pose);
        Assert(sink.Capture.Count == 0 && sink.Frames == 0, "empty audience");
    }

    private static void RunNetworkPerf(string tempRoot)
    {
        VerifyNetworkFanout(tempRoot);
        const int trials = 9;
        foreach (int recipients in new[] { 1, 4, 8, 16 })
        {
            var sink = new PerfWireSink();
            using var host = FanoutHost(tempRoot, sink, recipients, out _, out var sender);
            var pose = FanoutPose();
            int wireBytes = Protocol.Write(pose).Length;
            int iterations = 160000 / recipients;
            void Run(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    pose.Tick++;
                    host.BroadcastWithinBubbleInternal(sender, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, pose);
                }
            }

            Run(20000);
            var ns = new double[trials];
            var allocation = new double[trials];
            int gen0 = 0;
            for (int t = 0; t < trials; t++)
            {
                sink.Bytes = sink.Sends = sink.Frames = 0;
                long bytes0 = GC.GetAllocatedBytesForCurrentThread();
                int gc0 = GC.CollectionCount(0);
                long started = Stopwatch.GetTimestamp();
                Run(iterations);
                long elapsed = Stopwatch.GetTimestamp() - started;
                gen0 += GC.CollectionCount(0) - gc0;
                allocation[t] = (GC.GetAllocatedBytesForCurrentThread() - bytes0) / (double)iterations;
                ns[t] = elapsed * (1e9 / Stopwatch.Frequency) / iterations;
                Assert(sink.Sends == (long)recipients * iterations && sink.Bytes == sink.Sends * wireBytes,
                    "same number of application bytes and sends");
#if PERF_BASELINE
                Assert(sink.Frames == sink.Sends, "baseline frame count");
#else
                Assert(sink.Frames == iterations, "one encoding per broadcast");
#endif
            }
            Array.Sort(ns);
            Array.Sort(allocation);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "FANOUT recipients={0} samples={1} broadcasts/sample={2} ns/broadcast.median={3:F1} min={4:F1} max={5:F1} B/broadcast={6:F1} frames/broadcast={7} bytes/recipient={8} gen0.total={9}",
                recipients, trials, iterations, ns[trials / 2], ns[0], ns[trials - 1], allocation[trials / 2],
                sink.Frames / iterations, wireBytes, gen0));
        }
    }
}
