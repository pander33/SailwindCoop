using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestScopedItemStreamRouting(string root)
    {
        var cfg = new ServerConfig { WorldId = "scoped-instrument-test", Port = 0, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        uint Join(uint sid, bool wantsScope)
        {
            uint id = AuthenticateModClient(host, tx, sid, IdentityCrypto.GenerateIdentity(), "Scope " + sid, null,
                out bool denied, coreFeatures: wantsScope ? HelloExtClientFeatures.ScopedItemStreamsV1 : HelloExtClientFeatures.None);
            Assert(!denied && id != 0, "instrument fixture joined");
            // Decode the actual wire records rather than just inspecting the emitted models.
            bool Ack(byte mode) => tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>()
                .Where(a => a.Mode == mode).Select(a => (HelloExtAckMsg)DecodeScoped(a)).Single().ScopedItemStreamsV1;
            Assert(Ack(0) && Ack(1) == wantsScope, "only an offered and echoed capability activates the new route");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = id, Frame = CoordFrame.World,
                Pos = host.Database.DefaultSpawnPos, Rot = Quaternion.identity });
            return id;
        }
        uint a = Join(80, true), b = Join(81, true), c = Join(82, true), legacy = Join(83, false);
        long step = host.ClockMs + 10000;
        host.Tick(step);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a));
        Assert(new[] { a, b, c, legacy }.All(x => bubble.MemberNetIds.Contains(x)) &&
            bubble.LeaderNetId != legacy, "both negotiated and legacy peers joined a modern-led bubble");
        uint Sid(uint id) => host.Sessions.ByNetId[id].SessionId;
        void Scoped(uint sid, uint sender, uint epoch, INetMessage inner, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            var bytes = new NetDataWriter();
            Assert(ScopedItemStreams.TryWrite(bytes, bubble.BubbleId, epoch, sender, inner), "scoped wire serialized");
            host.OnPacketReceived(sid, PeerExt.InteractiveChannel, method, MsgType.RelayStampedEnvelope,
                new ArraySegment<byte>(bytes.Data, 1, bytes.Length - 1));
        }
        var settled = new InstrumentStateMsg { InstanceId = 35, PrefabIndex = 51, Revision = 8, Final = true, Limit = 0f };
        var request = new InstrumentRequestMsg { InstanceId = 35, PrefabIndex = 51, Final = true, ParentRevision = 1 };
        bool IsItem(INetMessage msg) => msg != null && (ScopedItemStreams.IsStream(msg.Type) ||
            msg is RelayStampedEnvelopeMsg env && ScopedItemStreams.IsStream(env.InnerMsgType));
        uint originalLeader = bubble.LeaderNetId, originalScope = bubble.BubbleEpoch;
        uint follower = new[] { a, b, c }.First(x => x != originalLeader);
        tx.Sent.Clear();
        SendModWireMsg(host, Sid(originalLeader), settled);
        Scoped(Sid(follower), follower, originalScope, settled);
        Scoped(Sid(originalLeader), follower, originalScope, settled);
        Scoped(Sid(originalLeader), originalLeader, originalScope + 1u, settled);
        Scoped(Sid(follower), follower, originalScope + 1u, request);
        Assert(!tx.Sent.Any(p => IsItem(p.Msg)), "raw downgrade, epoch mismatch, spoof and wrong route role are not relayed");
        Scoped(Sid(follower), follower, originalScope, request);
        var forwarded = tx.Sent.Single(p => IsItem(p.Msg));
        Assert(forwarded.SessionId == Sid(originalLeader) && forwarded.Method == DeliveryMethod.ReliableOrdered &&
            forwarded.Msg is RelayStampedEnvelopeMsg req && req.TrueSenderNetId == follower &&
            req.InnerMsgType == MsgType.InstrumentRequest, "a final request keeps its authenticated owner and reliable delivery");

        tx.Sent.Clear(); // No unreliable poses have been sent: an observer sees only the settled state.
        Scoped(Sid(originalLeader), originalLeader, originalScope, settled);
        var relayed = tx.Sent.Where(p => IsItem(p.Msg)).ToArray();
        Assert(relayed.Length == 3 && relayed.All(p => p.Method == DeliveryMethod.ReliableOrdered) &&
            relayed.Count(p => p.SessionId == Sid(legacy) && p.Msg is InstrumentStateMsg s && s.Final) == 1,
            "the final state is reliable and legacy observers receive the unchanged body");
        var old = (RelayStampedEnvelopeMsg)relayed.First(p => p.Msg is RelayStampedEnvelopeMsg).Msg;
        Assert(relayed.Count(p => p.Msg is RelayStampedEnvelopeMsg env &&
            ScopedItemStreams.IsCurrentState(env, bubble.BubbleId, originalScope, originalLeader) &&
            Protocol.ReadBody(env.InnerMsgType, new NetDataReader(env.InnerPayload)) is InstrumentStateMsg s && s.Final) == 2,
            "negotiated observers receive a reliable, route-bound final state");

        uint departed = Sid(originalLeader);
        host.OnPeerDisconnected(departed, "fixture producer handover");
        host.Tick(step + 10000L);
        bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(follower));
        Assert(bubble.LeaderNetId != originalLeader && bubble.LeaderNetId != legacy &&
            (bubble.BubbleId != old.BubbleId || bubble.BubbleEpoch != old.BubbleEpoch),
            "fixture elected a replacement with an independent route epoch");
        Assert(!ScopedItemStreams.IsCurrentState(old, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId),
            "an in-flight state already received from the departed producer cannot cross the new assignment");
        tx.Sent.Clear();
        Scoped(departed, originalLeader, originalScope, settled);
        uint newLeader = bubble.LeaderNetId;
        Scoped(Sid(newLeader), newLeader, originalScope, settled);
        Assert(!tx.Sent.Any(p => IsItem(p.Msg)), "the old sender and old route cannot publish after handover");
        Scoped(Sid(newLeader), newLeader, bubble.BubbleEpoch, settled);
        Assert(tx.Sent.Count(p => IsItem(p.Msg)) == 2 && tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env &&
            ScopedItemStreams.IsCurrentState(env, bubble.BubbleId, bubble.BubbleEpoch, newLeader)),
            "replacement authority publishes reliably to its modern and legacy observers");
    }

    private static INetMessage DecodeScoped(INetMessage msg)
    {
        var writer = new NetDataWriter();
        msg.Serialize(writer);
        return Protocol.ReadBody(msg.Type, new NetDataReader(writer.CopyData()));
    }
}
