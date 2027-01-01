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

    // Real scoped hello and packet ingress, with two independently elected simulators.
    private static void TestFurstMatePurchaseWorldAuthority(string root, bool status)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "pet-purchase-authority-" + status, Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var position = new Vector3(20, 0, 20);
        var supported = new[] { new ModCapabilityEntry { Guid = "com.roy.furstmate", Version = "0.9.6", FeatureFlags = (ulong)ModFeatures.FurstMate } };
        WorldClientSession Join(uint sid, Vector3 pos, ClientIdentity identity = null, bool hasMod = true)
        {
            var key = ScopedBegin(host, cfg, wire, sid, pos,
                extraFeatures: HelloExtClientFeatures.BubbleModProducers,
                reuseIdentity: identity ?? IdentityCrypto.GenerateIdentity(), capabilities: hasMod ? supported : null);
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) && s.Stage == PeerJoinStage.Playing, "pet authority fixture joins");
            return s;
        }

        byte[] Frame(byte tag, Guid world, Guid purchase = default, bool success = false, string result = "")
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(tag); writer.Write(100L); writer.Write(world.ToByteArray());
            if (tag != 7) writer.Write(purchase.ToByteArray());
            if (tag == 15)
            {
                writer.Write(31); writer.Write(0f); writer.Write(0f); writer.Write(0f);
                writer.Write(100); writer.Write(false);
            }
            if (tag == 6) { writer.Write(success); writer.Write(result); }
            writer.Flush(); return stream.ToArray();
        }
        byte[][] Tokens(uint sessionId) => wire.Sent.Where(p => p.SessionId == sessionId).Select(p => p.Msg)
            .OfType<PetStateMsg>().Where(p => p.Data[0] == 7).Select(p => p.Data).ToArray();
        bool Routed(uint sessionId) => wire.Sent.Any(p => p.SessionId == sessionId &&
            p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.PetRequest);
        bool Receipted(uint sessionId) => wire.Sent.Any(p => p.SessionId == sessionId &&
            p.Msg is PetStateMsg ps && ps.Data[0] == 6);

        var ids = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var first = Join(91, position, ids[0]);
        var second = Join(92, position, ids[1]);
        var third = Join(93, position, ids[2]);
        var simulator = new[] { first, second, third }.Single(s => s.Routing.IsBubbleLeader);
        var guest = new[] { first, second, third }.Where(s => s != simulator).OrderByDescending(s => s.NetId).First();
        var other = new[] { first, second, third }.Single(s => s != simulator && s != guest);
        var far = Join(94, new Vector3(9000, 0, 9000));
        Assert(far.Routing.IsBubbleLeader && far.Routing.BubbleId != simulator.Routing.BubbleId, "independent second simulator");
        Guid worldToken = Guid.NewGuid(), wrongToken = Guid.NewGuid();
        byte[] canonical = Frame(7, worldToken);
        wire.Sent.Clear();
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = canonical });

        if (!status)
        {
            Assert(Tokens(simulator.SessionId).Any(p => p.SequenceEqual(canonical)), "first author waits for canonical world confirmation");
            wire.Sent.Clear();
            ScopedSend(host, far.SessionId, new PetStateMsg { Data = Frame(7, wrongToken) });
            Assert(Tokens(far.SessionId).SingleOrDefault()?.SequenceEqual(canonical) == true &&
                !wire.Sent.Any(p => p.Msg is PetStateMsg ps && ps.Data.SequenceEqual(Frame(7, wrongToken))),
                "later/independent legacy author receives the existing token, not another purchase world");
            var reloaded = new ServerModCompatCoordinator(host.Database, cfg);
            Assert(reloaded.BuildBaselineMessages(ModFeatures.FurstMate, 1).Select(p => p.Message).OfType<PetStateMsg>()
                .Single(p => p.Data[0] == 7).Data.SequenceEqual(canonical), "canonical token persists without rewriting it");
            return;
        }

        var unknown = Guid.NewGuid();
        wire.Sent.Clear();
        ScopedSend(host, guest.SessionId, new PetRequestMsg { Data = Frame(18, worldToken, unknown) });
        Assert(!Routed(simulator.SessionId) && !Receipted(guest.SessionId), "unknown/restarted status cannot be converted into a legacy false receipt");
        var buy = Guid.NewGuid();
        ScopedSend(host, guest.SessionId, new PetRequestMsg { Data = Frame(15, worldToken, buy) });
        Assert(Routed(simulator.SessionId), "a real buy is sent to its current simulator");
        wire.Sent.Clear();
        ScopedSend(host, other.SessionId, new PetRequestMsg { Data = Frame(18, worldToken, buy) });
        Assert(!Routed(simulator.SessionId), "another player cannot redirect an existing purchase reply");
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = Frame(6, wrongToken, buy, true, "wrong world") });
        Assert(!Receipted(guest.SessionId), "receipt from a different purchase world cannot settle this buyer");
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = Frame(6, worldToken, buy, true, "bought") });
        Assert(Receipted(guest.SessionId) && !Receipted(other.SessionId), "the genuine success reaches its admitted buyer");
        var buyerIdentity = ids.Single(id => id.PlayerId == guest.PlayerId);
        host.OnPeerDisconnected(guest.SessionId, "buyer rejoins");
        guest = Join(95, position, buyerIdentity);
        Assert(!guest.Routing.IsBubbleLeader && simulator.Routing.IsBubbleLeader, "buyer rejoin keeps original simulator");
        wire.Sent.Clear();
        ScopedSend(host, guest.SessionId, new PetRequestMsg { Data = Frame(18, worldToken, buy) });
        Assert(Routed(simulator.SessionId), "authenticated status recovery still works while the original simulator is authoritative");
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = Frame(6, worldToken, buy, false, "The dog purchase did not reach the host.") });
        Assert(!Receipted(guest.SessionId), "legacy uninformed failure must not refund a completed/unknown purchase");
        wire.Sent.Clear();
        var declined = Guid.NewGuid();
        ScopedSend(host, guest.SessionId, new PetRequestMsg { Data = Frame(15, worldToken, declined) });
        ScopedSend(host, simulator.SessionId, new PetStateMsg { Data = Frame(6, worldToken, declined, false, "The dog is no longer available for this boat.") });
        Assert(Receipted(guest.SessionId), "an actual decline is still delivered");
        wire.Sent.Clear();
        host.OnPeerDisconnected(simulator.SessionId, "simulator replaced");
        host.Tick(host.ClockMs + 2000L);
        Assert(other.Routing.IsBubbleLeader && !guest.Routing.IsBubbleLeader && guest.Routing.BubbleId == other.Routing.BubbleId,
            "fixture replaces leader, keeping original buyer as a follower");
        wire.Sent.Clear();
        ScopedSend(host, guest.SessionId, new PetRequestMsg { Data = Frame(18, worldToken, buy) });
        Assert(!Routed(other.SessionId) && !Receipted(guest.SessionId), "replacement simulator has no proof for the old purchase");

        var vanillaLeader = Join(96, new Vector3(18000, 0, 18000), hasMod: false);
        var moddedFollower = Join(97, new Vector3(18000, 0, 18000));
        Assert(vanillaLeader.Routing.IsBubbleLeader && !moddedFollower.Routing.IsBubbleLeader,
            "an unmodded leader and negotiated follower may join");
        wire.Sent.Clear();
        ScopedSend(host, moddedFollower.SessionId, new PetRequestMsg { Data = Frame(15, worldToken, Guid.NewGuid()) });
        Assert(!Routed(vanillaLeader.SessionId) && !Receipted(moddedFollower.SessionId),
            "an unmodded simulator is not a purchase authority, unknown is not a fabricated failure");
    }
}
