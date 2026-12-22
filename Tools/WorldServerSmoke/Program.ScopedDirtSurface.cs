using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestScopedDirtSurface(string root)
    {
        var wire = new CapturingTransport { CaptureEnvelopePayload = true };
        var cfg = new ServerConfig { WorldId = "scoped-dirt-surface", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var deck = new Vector3(20, 0, 20);
        var identities = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };

        var stroke = new DirtRequestMsg { SceneIndex = 33, SurfaceIndex = 2, Action = DirtAction.Stroke,
            RequestId = 19, U = 0.125f, V = 0.875f, ColorPass = true };
        var baseline = new DirtRequestMsg { SceneIndex = 33, SurfaceIndex = 2, Action = DirtAction.Baseline };
        var image = new DirtStateMsg { SceneIndex = 33, SurfaceIndex = 2, Revision = 8, Chunk = 1, Chunks = 2,
            RequestId = 19, Outcome = DirtOutcome.Applied, Png = new byte[] { 2, 4, 8 } };
        bool Dirt(CapturingTransport.CapturedPacket p) => p.Msg is DirtStateMsg ||
            p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.DirtRequest;
        WorldClientSession Join(uint sid, Vector3 pos, ClientIdentity identity)
        {
            var key = ScopedBegin(host, cfg, wire, sid, pos, reuseIdentity: identity);
            ScopedSceneReady(host, key);
            var fence = ScopedFence(wire, key);
            wire.Sent.Clear();
            ScopedSend(host, sid, stroke);
            ScopedSend(host, sid, image);
            Assert(!wire.Sent.Any(Dirt), "a scene-ready client cannot act before committed Playing");
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) && s.Stage == PeerJoinStage.Playing &&
                s.ScopedGrantSent, "normal authenticated and scoped admission");
            return s;
        }

        void Request(WorldClientSession guest, WorldClientSession leader, DirtRequestMsg msg)
        {
            wire.Sent.Clear();
            ScopedSend(host, guest.SessionId, msg);
            var p = wire.Sent.Single(Dirt);
            var e = (RelayStampedEnvelopeMsg)p.Msg;
            var reader = new NetDataReader(e.InnerPayload);
            var r = (DirtRequestMsg)Protocol.ReadBody(MsgType.DirtRequest, reader);
            Assert(p.SessionId == leader.SessionId && e.TrueSenderNetId == guest.NetId &&
                e.BubbleId == leader.Routing.BubbleId && e.BubbleEpoch == leader.Routing.BubbleEpoch &&
                p.Channel == PeerExt.ChannelFor(MsgType.DirtRequest) && p.Method == DeliveryMethod.ReliableOrdered &&
                reader.EndOfData && r.Action == msg.Action && r.SceneIndex == msg.SceneIndex && r.SurfaceIndex == msg.SurfaceIndex &&
                r.RequestId == msg.RequestId && r.U == msg.U && r.V == msg.V && r.ColorPass == msg.ColorPass,
                "only the current simulator gets the stamped request and the unaltered action");
        }

        var crew = Enumerable.Range(0, 3).Select(i => Join((uint)(111 + i), deck, identities[i])).ToArray();
        var outside = Join(114, new Vector3(5000, 0, 5000), IdentityCrypto.GenerateIdentity());
        host.Tick(100);
        var holder = crew.Single(s => s.Routing.IsBubbleLeader);
        var guests = crew.Where(s => s != holder).ToArray();
        Assert(crew.All(s => s.Routing.BubbleId == holder.Routing.BubbleId) &&
            outside.Routing.BubbleId != holder.Routing.BubbleId, "one crew and an unrelated bubble");
        Request(guests[0], holder, stroke);
        image.Requester = guests[0].NetId;
        wire.Sent.Clear();
        ScopedSend(host, guests[0].SessionId, image);
        Assert(!wire.Sent.Any(Dirt), "a follower cannot publish another authoritative surface");
        ScopedSend(host, holder.SessionId, image);
        var delivered = wire.Sent.Where(Dirt).ToArray();
        Assert(delivered.Length == guests.Length && guests.All(g => delivered.Count(p => p.SessionId == g.SessionId) == 1) &&
            delivered.All(p => p.Msg is DirtStateMsg m && m.SceneIndex == image.SceneIndex && m.SurfaceIndex == image.SurfaceIndex &&
                m.Revision == image.Revision && m.Requester == image.Requester && m.RequestId == image.RequestId &&
                m.Chunk == image.Chunk && m.Chunks == image.Chunks && m.Png.SequenceEqual(image.Png) &&
                p.Channel == PeerExt.ChannelFor(MsgType.DirtState) && p.Method == DeliveryMethod.ReliableOrdered),
            "acknowledged texture chunks go once to every member, not the sender or a distant bubble");

        var oldIdentity = identities[System.Array.IndexOf(crew, holder)];
        host.OnPeerDisconnected(holder.SessionId, "fixture simulator exit");
        host.Tick(500);
        var successor = guests.Single(s => s.Routing.IsBubbleLeader);
        var observer = guests.Single(s => s != successor);
        wire.Sent.Clear();
        ScopedSend(host, holder.SessionId, image);
        Assert(!wire.Sent.Any(Dirt), "a retired producer cannot publish another chunk");
        Request(observer, successor, baseline);
        var returned = Join(115, deck, oldIdentity);
        host.Tick(500);
        Assert(returned.PlayerId == holder.PlayerId && returned.SessionId != holder.SessionId,
            "a returning sailor uses ordinary admission under their old identity and a new connection");
        var current = new[] { returned, successor, observer };
        var producer = current.Single(s => s.Routing.IsBubbleLeader);
        Request(current.First(s => s != producer), producer, baseline);
    }
}
