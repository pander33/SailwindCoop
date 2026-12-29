using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNpcRouting(string tempRoot)
    {
        int cursor = 0;
        var seen = new HashSet<int>();
        for (int step = 0; step < 5; step++)
            for (int i = 0; i < 40; i++) seen.Add(NpcBoatRouting.NextSlot(ref cursor, 163));
        Assert(seen.Count == 163 && seen.Contains(162) && NpcBoatRouting.NextSlot(ref cursor, 0) == -1,
            "a 40-slot urgent cap cannot starve the high end of a 163-slot catalogue");

        // Exercise the same live packer as NpcBoatSync at every boundary,
        // including exactly full urgent packets at 16/32 and 1 slot of slack.
        var livePacket = new List<NpcBoatStateMsg.Entry>();
        for (int moving = 0; moving <= NpcBoatRouting.LiveUrgentLimit; moving++)
        for (int parked = 0; parked <= NpcBoatRouting.LiveKeepaliveLimit; parked++)
        {
            var urgent = Enumerable.Range(0, moving).Select(i => new NpcBoatStateMsg.Entry { Index = (ushort)i }).ToArray();
            var dormant = Enumerable.Range(100, parked).Select(i => new NpcBoatStateMsg.Entry { Index = (ushort)i }).ToArray();
            var delivered = new List<ushort>();
            int packets = 0;
            for (int offset = 0; ;)
            {
                int count = NpcBoatRouting.FillLivePacket(urgent, dormant, offset, livePacket);
                if (count == 0) break;
                Assert(count <= NpcBoatStateMsg.MaxPerPacket, "live NPC datagram exceeded wire limit");
                packets++;
                delivered.AddRange(livePacket.Select(row => row.Index));
                offset += count;
            }
            Assert(packets <= NpcBoatRouting.MaxLivePackets &&
                delivered.SequenceEqual(urgent.Concat(dormant).Select(row => row.Index)),
                $"live budget lost NPC refreshes: {moving} moving, {parked} parked");
        }

        var transport = new ModApiSmokeTransport();
        var config = new ServerConfig { WorldId = "npc-route", Port = 0, PinFirstClientMods = false, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(tempRoot, "npc-route"), transport, config);
        var sessions = new Dictionary<uint, uint>();
        uint Join(uint sid, bool stamped)
        {
            uint netId = AuthenticateModClient(host, transport, sid, IdentityCrypto.GenerateIdentity(), "Npc " + sid, null,
                out bool denied, extraMode: stamped ? HelloExtMsg.ModeFlagStampedNpcBoats : (byte)0);
            Assert(!denied && netId != 0, "NPC fixture player joined");
            sessions[netId] = sid;
            Assert(transport.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg ack && ack.Mode == 1 &&
                ((ack.ServerFlags & (uint)HelloExtServerFlags.StampedNpcBoats) != 0) == stamped),
                "NPC stamping acknowledged only for opting-in peers");
            return netId;
        }
        byte[] Bytes(INetMessage msg)
        {
            var w = new NetDataWriter();
            msg.Serialize(w);
            return w.CopyData();
        }

        uint a = Join(71, true);
        uint b = Join(72, true);
        uint legacy = Join(73, false);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a));
        Assert(bubble.MemberNetIds.Contains(b) && bubble.MemberNetIds.Contains(legacy) && bubble.LeaderNetId != legacy,
            "all parties co-located and a stamped peer leads the fixture bubble");
        uint leader = bubble.LeaderNetId, watcher = leader == a ? b : a;
        var row = new NpcBoatStateMsg.Entry
        {
            Index = 143, RealPos = new Vector3(150, 2, 173), Rot = Quaternion.identity, RealVel = new Vector3(2f, 0, 0),
            TargetIndex = 5, DockIndex = -1, ParkedTimer = 4
        };
        var state = new NpcBoatStateMsg { Tick = host.CurrentLogicMsExternal(), MotionRate = 8f, Boats = new[] { row } };
        var body = Bytes(state);
        var packet = new RelayStampedEnvelopeMsg
        {
            BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, InnerMsgType = MsgType.NpcBoatState,
            TrueSenderNetId = leader, InnerPayload = body,
        };
        bool IsNpc(INetMessage msg) => msg is NpcBoatStateMsg ||
            msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.NpcBoatState;

        transport.Sent.Clear();
        SendModWireMsg(host, sessions[leader], state); // negotiated producer cannot strip provenance
        SendModWireMsg(host, sessions[watcher], packet);
        packet.BubbleEpoch++;
        SendModWireMsg(host, sessions[leader], packet);
        packet.BubbleEpoch = bubble.BubbleEpoch;
        packet.TrueSenderNetId = watcher;
        SendModWireMsg(host, sessions[leader], packet);
        packet.TrueSenderNetId = leader;
        var bad = row; bad.Rot.x = float.NaN;
        packet.InnerPayload = Bytes(new NpcBoatStateMsg { Tick = 2, Boats = new[] { bad } });
        SendModWireMsg(host, sessions[leader], packet);
        Assert(!transport.Sent.Any(p => IsNpc(p.Msg)), "reject stale epoch, loose modern packets, follower, forged publisher and malformed bodies");

        packet.InnerPayload = body;
        SendModWireMsg(host, sessions[leader], packet);
        var modern = transport.Sent.Single(p => p.SessionId == sessions[watcher] && IsNpc(p.Msg));
        var old = transport.Sent.Single(p => p.SessionId == sessions[legacy] && IsNpc(p.Msg));
        Assert(modern.Msg is RelayStampedEnvelopeMsg stamp &&
            NpcBoatRouting.MatchesRoute(stamp, bubble.BubbleId, bubble.BubbleEpoch, leader) &&
            NpcBoatRouting.ReadBody(new ArraySegment<byte>(stamp.InnerPayload)).Boats[0].Index == 143 &&
            old.Msg is NpcBoatStateMsg oldPose && oldPose.Boats[0].Index == 143,
            "one authoritative pose reaches stamped and legacy recipients on their correct wire lanes");
        Assert(!transport.Sent.Any(p => p.SessionId == sessions[leader] && IsNpc(p.Msg)), "never echo to publisher");

        transport.Sent.Clear();
        uint late = Join(74, true);
        var replay = transport.Sent.Single(p => p.SessionId == sessions[late] && IsNpc(p.Msg));
        var after = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(late));
        Assert(replay.Method == DeliveryMethod.ReliableOrdered && replay.Msg is RelayStampedEnvelopeMsg ready &&
            NpcBoatRouting.MatchesRoute(ready, after.BubbleId, after.BubbleEpoch, after.LeaderNetId) &&
            NpcBoatRouting.ReadBody(new ArraySegment<byte>(ready.InnerPayload)).Tick == state.Tick &&
            NpcBoatRouting.ReadBody(new ArraySegment<byte>(ready.InnerPayload)).MotionRate == 8f &&
            NpcBoatRouting.ReadBody(new ArraySegment<byte>(ready.InnerPayload)).Boats.Single().RealVel.x == 2f,
            "actually ready late join gets ordered current-leader baseline without inventing capture time");

        Assert(after.BubbleEpoch == packet.BubbleEpoch,
            "a newly ready member keeps the current authority epoch");
        ForceSameLeaderNewRoute(host, host.Sessions.ById[sessions[leader]]);
        after = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(late));
        Assert(after.BubbleId != packet.BubbleId || after.BubbleEpoch != packet.BubbleEpoch,
            "a real route change advances the sender's route without changing the sender");
        transport.Sent.Clear();
        SendModWireMsg(host, sessions[leader], packet);
        Assert(!transport.Sent.Any(p => IsNpc(p.Msg)),
            "even the current leader cannot inject a frame captured under the previous assignment");
        packet.BubbleId = after.BubbleId;
        packet.BubbleEpoch = after.BubbleEpoch;
        SendModWireMsg(host, sessions[leader], packet);
        Assert(transport.Sent.Any(p => p.SessionId == sessions[late] && IsNpc(p.Msg) &&
            p.Method == DeliveryMethod.ReliableOrdered), "a new epoch's immediate reliable baseline reaches the actual late joiner");

        Assert(NpcBoatRouting.IsRecentCaptureTick(0, 100, 5000, 15000) &&
            !NpcBoatRouting.IsRecentCaptureTick(0, 5001, 5000, 15000), "zero capture tick is valid near startup, not timeless");
        host.Tick(host.CurrentLogicMsExternal() + 7200);
        after = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(late));
        packet.BubbleId = after.BubbleId;
        packet.BubbleEpoch = after.BubbleEpoch;
        row.Index = 144; // No newer pose exists for this slot to hide a stale acceptance.
        packet.InnerPayload = Bytes(new NpcBoatStateMsg { Tick = state.Tick, Boats = new[] { row } });
        transport.Sent.Clear();
        SendModWireMsg(host, sessions[leader], packet);
        Assert(!transport.Sent.Any(p => IsNpc(p.Msg)), "old capture may not enter cache under a fresh receive time");

        long captureNow = host.CurrentLogicMsExternal();
        row.Index = 145;
        packet.InnerPayload = Bytes(new NpcBoatStateMsg { Tick = captureNow, Boats = new[] { row } });
        SendModWireMsg(host, sessions[leader], packet);
        row.Index = 146;
        packet.InnerPayload = Bytes(new NpcBoatStateMsg { Tick = captureNow - 3000, Boats = new[] { row } });
        SendModWireMsg(host, sessions[leader], packet);
        Assert(transport.Sent.Count(p => p.SessionId == sessions[late] && IsNpc(p.Msg)) == 2,
            "a legitimate out-of-order capture for another NPC still relays");
        host.Tick(captureNow + 2600);
        transport.Sent.Clear();
        uint timeLate = Join(76, true);
        var replayed = transport.Sent.Where(p => p.SessionId == sessions[timeLate] && IsNpc(p.Msg))
            .SelectMany(p => NpcBoatRouting.ReadBody(new ArraySegment<byte>(((RelayStampedEnvelopeMsg)p.Msg).InnerPayload)).Boats)
            .Select(x => x.Index).ToArray();
        Assert(replayed.SequenceEqual(new ushort[] { 145 }),
            "replay only fresh captures, rather than a slot whose receive time remains within the retention window");

        Dictionary<string, object> Metrics() =>
            (Dictionary<string, object>)host.BuildPanelStatusObject("running", 0, 0L, "fixture")["serverPerformance"];
        var beforeSwap = Metrics();
        Assert((int)beforeSwap["npcCachedSlots"] == 3 && (int)beforeSwap["npcFreshSlots"] == 1 &&
            (long)beforeSwap["npcOldestReceiveAgeMs"] >= 7000L && (long)beforeSwap["npcOldestCaptureAgeMs"] >= 7000L,
            "telemetry must distinguish stalled NPC slots from eligible baseline captures");

        host.OnPeerDisconnected(sessions[leader], "npc-test-replacement");
        var replacement = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(watcher));
        Assert(replacement.LeaderNetId != leader, "authority changed");
        Assert(!NpcBoatRouting.MatchesRoute((RelayStampedEnvelopeMsg)replay.Msg,
            replacement.BubbleId, replacement.BubbleEpoch, replacement.LeaderNetId),
            "an in-flight old envelope cannot bind after actual handoff");
        transport.Sent.Clear();
        uint newcomer = Join(75, true);
        Assert(!transport.Sent.Any(p => p.SessionId == sessions[newcomer] && IsNpc(p.Msg)),
            "new follower does not replay the departed leader's NPCs");
        Assert((int)Metrics()["npcCachedSlots"] == 0, "NPC age telemetry must retire with the old producer");
        var active = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(newcomer));
        Assert(host.Sessions.ByNetId[active.LeaderNetId].SupportsStampedNpcBoats, "replacement is a stamped producer");
        packet.BubbleId = active.BubbleId;
        packet.BubbleEpoch = active.BubbleEpoch;
        packet.TrueSenderNetId = active.LeaderNetId;
        row.Index = 153;
        row.RealPos = new Vector3(9f, 4f, 2f);
        packet.InnerPayload = Bytes(new NpcBoatStateMsg { Tick = host.CurrentLogicMsExternal(), MotionRate = .5f, Boats = new[] { row } });
        SendModWireMsg(host, sessions[active.LeaderNetId], packet);
        Assert(transport.Sent.Any(p => p.SessionId == sessions[newcomer] && p.Msg is RelayStampedEnvelopeMsg live &&
            NpcBoatRouting.MatchesRoute(live, active.BubbleId, active.BubbleEpoch, active.LeaderNetId)),
            "replacement produces in the new scope without waiting for the retired source");
        transport.Sent.Clear();
        uint rejoin = Join(77, true);
        var rejoined = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(rejoin));
        var rebuilt = transport.Sent.Single(p => p.SessionId == sessions[rejoin] && IsNpc(p.Msg));
        Assert(rebuilt.Method == DeliveryMethod.ReliableOrdered && rebuilt.Msg is RelayStampedEnvelopeMsg frame &&
            NpcBoatRouting.MatchesRoute(frame, rejoined.BubbleId, rejoined.BubbleEpoch, active.LeaderNetId) &&
            NpcBoatRouting.ReadBody(new ArraySegment<byte>(frame.InnerPayload)).Boats.Single().Index == row.Index &&
            NpcBoatRouting.ReadBody(new ArraySegment<byte>(frame.InnerPayload)).MotionRate == .5f,
            "a new ready follower sees only the replacement leader's baseline");
        TestNpcLegacyPublisher(tempRoot);
        TestNpcLiveLease();
        TestNpcFrameBudget(tempRoot);
    }

    private static void TestNpcLiveLease()
    {
        const int slots = 163, hz = 5, idleBudget = NpcBoatRouting.LiveKeepaliveLimit;
        float limit = NpcBoatRouting.SlotLeaseSeconds(slots, idleBudget, hz);
        var batch = new List<NpcBoatStateMsg.Entry>();
        foreach (int moving in new[] { 16, 32 })
        {
            var urgent = Enumerable.Range(0, moving).Select(i => new NpcBoatStateMsg.Entry { Index = (ushort)i }).ToArray();
            var idle = new List<NpcBoatStateMsg.Entry>(idleBudget);
            var silence = new float[slots];
            var updates = new int[slots];
            int cursor = 0;
            for (int step = 0; step < Math.Ceiling(2 * limit * hz); step++)
            {
                idle.Clear();
                while (idle.Count < idleBudget)
                {
                    int slot = NpcBoatRouting.NextSlot(ref cursor, slots);
                    if (slot >= moving) idle.Add(new NpcBoatStateMsg.Entry { Index = (ushort)slot });
                }
                for (int offset = 0; NpcBoatRouting.FillLivePacket(urgent, idle, offset, batch) != 0; offset += batch.Count)
                    foreach (var e in batch) { updates[e.Index]++; silence[e.Index] = 0f; }
                for (int i = moving; i < slots; i++)
                    Assert(!NpcBoatRouting.AdvanceLease(ref silence[i], 1f / hz, false, limit),
                        "a full movement packet starved an idle native slot beyond its lease");
            }
            Assert(updates.Skip(moving).All(n => n > 1), "dormant slots continue refreshing beyond two lease windows");
        }
    }

    private static void TestNpcFrameBudget(string tempRoot)
    {
        int prepared = 0;
        foreach (int recipients in new[] { 2, 8, 16, 32 })
        {
            var sink = new PerfWireSink();
            using var host = FanoutHost(tempRoot, sink, recipients, out var group, out var leader);
            leader.Routing.IsBubbleLeader = true;
            host.Sessions.ById.Add(leader.SessionId, leader);
            foreach (var peer in host.Sessions.ByNetId.Values)
            {
                peer.Routing.BubbleEpoch = group.BubbleEpoch;
                peer.SupportsStampedNpcBoats = true;
            }
            var state = new NpcBoatStateMsg
            {
                Tick = host.CurrentLogicMsExternal(),
                Boats = Enumerable.Range(0, NpcBoatStateMsg.MaxPerPacket).Select(i =>
                    new NpcBoatStateMsg.Entry { Index = (ushort)i, Rot = Quaternion.identity }).ToArray(),
            };
            var wire = Protocol.Write(state).CopyData();
            var stamped = Protocol.Write(new RelayStampedEnvelopeMsg
            {
                BubbleId = group.BubbleId, BubbleEpoch = group.BubbleEpoch, TrueSenderNetId = leader.NetId,
                InnerMsgType = MsgType.NpcBoatState, InnerPayload = wire.Skip(1).ToArray(),
            }).CopyData();
            sink.Capture = new List<(uint, byte, DeliveryMethod, byte[])>();
            void Route(DeliveryMethod mode) => host.OnPacketReceived(leader.SessionId, PeerExt.InteractiveChannel,
                mode, MsgType.RelayStampedEnvelope, new ArraySegment<byte>(stamped, 1, stamped.Length - 1));
            Route(DeliveryMethod.Unreliable);
            Assert(sink.Sends == recipients && sink.Bytes == recipients * stamped.Length &&
                sink.Capture.All(p => p.Session != leader.SessionId && p.Channel == PeerExt.ChannelFor(MsgType.NpcBoatState) &&
                    p.Method == DeliveryMethod.Unreliable && p.Bytes.SequenceEqual(stamped)), "identical verified NPC wire fanout");
            Console.WriteLine($"NPC recipients={recipients} frames={sink.Frames} sends={sink.Sends} bytes={sink.Bytes}");
            prepared += (int)sink.Frames;
            var legacy = host.Sessions.ByNetId[3];
            legacy.SupportsStampedNpcBoats = false;
            sink.Capture.Clear();
            sink.Frames = 0;
            Route(DeliveryMethod.ReliableOrdered);
            Assert(sink.Capture.Count == recipients && sink.Capture.All(p => p.Method == DeliveryMethod.ReliableOrdered &&
                p.Bytes.SequenceEqual(p.Session == legacy.SessionId ? wire : stamped)), "mixed NPC baseline keeps the legacy direct lane");
            prepared += (int)sink.Frames;
        }
        Assert(prepared == 12, "one encoded frame per eligible wire lane, independent of recipient count");
    }

    private static void TestNpcLegacyPublisher(string tempRoot)
    {
        var transport = new ModApiSmokeTransport();
        var config = new ServerConfig { WorldId = "npc-legacy-publisher", Port = 0, PinFirstClientMods = false, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(tempRoot, "npc-legacy-publisher"), transport, config);
        uint Join(uint sid, bool stamped)
        {
            uint netId = AuthenticateModClient(host, transport, sid, IdentityCrypto.GenerateIdentity(), "Npc " + sid, null,
                out bool denied, extraMode: stamped ? HelloExtMsg.ModeFlagStampedNpcBoats : (byte)0);
            Assert(!denied && netId != 0, "legacy producer fixture ready");
            return netId;
        }
        uint first = Join(81, false);
        uint second = Join(82, false);
        uint modern = Join(83, true);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(modern));
        Assert(bubble.MemberNetIds.Contains(first) && bubble.MemberNetIds.Contains(second) &&
            (bubble.LeaderNetId == first || bubble.LeaderNetId == second), "legacy producer leads this fixture");

        transport.Sent.Clear();
        var pose = new NpcBoatStateMsg.Entry { Index = 17, RealPos = new Vector3(10, 0, 30), Rot = Quaternion.identity };
        uint leaderSession = bubble.LeaderNetId == first ? 81u : 82u;
        uint oldFollowerSession = leaderSession == 81u ? 82u : 81u;
        SendModWireMsg(host, leaderSession, new NpcBoatStateMsg { Tick = host.CurrentLogicMsExternal(), Boats = new[] { pose } });
        Assert(transport.Sent.Any(x => x.SessionId == oldFollowerSession && x.Msg is NpcBoatStateMsg) &&
            !transport.Sent.Any(x => x.SessionId == 83 && (x.Msg is NpcBoatStateMsg || x.Msg is RelayStampedEnvelopeMsg)),
            "legacy observers retain their direct stream; a modern observer never gets an authoritative stamp on unverified IDs");
        transport.Sent.Clear();
        Join(84, true);
        Join(85, false);
        Assert(!transport.Sent.Any(x => x.SessionId == 84 && (x.Msg is NpcBoatStateMsg || x.Msg is RelayStampedEnvelopeMsg)) &&
            transport.Sent.Any(x => x.SessionId == 85 && x.Method == DeliveryMethod.ReliableOrdered && x.Msg is NpcBoatStateMsg),
            "late join carries the same producer proof policy as live NPC fanout");
    }
}
