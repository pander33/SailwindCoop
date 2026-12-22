using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestScopedFurstMate(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "scoped-furstmate", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var position = new Vector3(20, 0, 20);
        var supported = new[]
        {
            new ModCapabilityEntry { Guid = "com.roy.furstmate", Version = "0.9.6", FeatureFlags = (ulong)ModFeatures.FurstMate },
        };

        PetStateMsg[] Baseline(uint sid) => wire.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<PetStateMsg>().ToArray();
        WorldClientSession Join(uint sid, ClientIdentity identity, bool hasMod)
        {
            var key = ScopedBegin(host, cfg, wire, sid, position,
                extraFeatures: HelloExtClientFeatures.BubbleModProducers, reuseIdentity: identity,
                capabilities: hasMod ? supported : null);
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) && s.Stage == PeerJoinStage.Playing &&
                s.ScopedGrantSent && ((s.ModFeatures & ModFeatures.FurstMate) != 0) == hasMod,
                "the ordinary scoped join keeps only the declared existing pet capability");
            return s;
        }

        // Stable identity here belongs only to the fixture; no installed mod or API capability is changed.
        var identities = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var first = Join(91, identities[0], hasMod: true);
        Assert(Baseline(first.SessionId).Length == 0, "a fresh world does not invent a pet snapshot");
        var second = Join(92, identities[1], hasMod: true);
        var unmodded = Join(93, IdentityCrypto.GenerateIdentity(), hasMod: false);
        Assert(first.Routing.BubbleId != 0 && first.Routing.BubbleId == second.Routing.BubbleId &&
            unmodded.Routing.BubbleId == first.Routing.BubbleId, "supported and unmodded guests are in the same scope");
        var simulator = first.Routing.IsBubbleLeader ? first : second;
        var guest = simulator == first ? second : first;
        var guestIdentity = simulator == first ? identities[1] : identities[0];

        byte[] Frame(byte tag, Action<BinaryWriter> payload)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(tag);
            writer.Write(100L);
            payload(writer);
            writer.Flush();
            return stream.ToArray();
        }

        byte[] purchaseWorld = Frame(7, w => w.Write(Guid.NewGuid().ToByteArray()));
        byte[] world = Frame(1, w =>
        {
            w.Write(""); // homes
            w.Write(""); w.Write("0"); w.Write(4f); w.Write(0); // dog
            w.Write(""); w.Write("0"); w.Write(0f); w.Write(false); w.Write(false); // cat
            w.Write(0); w.Write(-1); w.Write(0); w.Write(0f); w.Write(1f); // bird
        });
        wire.Sent.Clear();
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = purchaseWorld });
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = world });
        Assert(Baseline(guest.SessionId).Any(msg => msg.Data.SequenceEqual(purchaseWorld)) &&
            Baseline(guest.SessionId).Any(msg => msg.Data.SequenceEqual(world)) &&
            Baseline(unmodded.SessionId).Length == 0, "WorldServer sends the existing pet baselines only to negotiated peers");

        wire.Sent.Clear();
        ScopedSend(host, guest.SessionId, new PetRequestMsg { Data = Frame(12, w => w.Write((byte)0)) });
        var request = wire.Sent.Single(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.PetRequest);
        var stamped = (RelayStampedEnvelopeMsg)request.Msg;
        Assert(request.SessionId == simulator.SessionId && stamped.TrueSenderNetId == guest.NetId &&
            stamped.BubbleId == guest.Routing.BubbleId && stamped.BubbleEpoch == guest.Routing.BubbleEpoch &&
            request.Method == DeliveryMethod.ReliableOrdered, "pet action goes once to the current scoped simulator");

        host.OnPeerDisconnected(guest.SessionId, "fixture guest left");
        wire.Sent.Clear();
        var rejoined = Join(94, guestIdentity, hasMod: true);
        Assert(rejoined.PlayerId == guest.PlayerId && rejoined.SessionId != guest.SessionId,
            "the guest uses normal re-admission, not a local save transfer");
        Assert(Baseline(rejoined.SessionId).Any(msg => msg.Data.SequenceEqual(purchaseWorld)) &&
            Baseline(rejoined.SessionId).Any(msg => msg.Data.SequenceEqual(world)) &&
            Baseline(unmodded.SessionId).Length == 0,
            "the rejoined guest receives the original identity and world snapshots without a Classic direct send");
    }
}
