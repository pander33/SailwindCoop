using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunScopedAuthorityTests(string tempRoot)
    {
        Test("Scoped join barrier requires all exact reliable lane prefixes; roster alone never opens local hull",
            TestScopedBarrierAndRoster);
        Test("Scoped required world refuses legacy clients; default world stays legacy",
            () => TestScopedNegotiation(tempRoot));
        Test("Scoped admission and vessel lease are separate authenticated grants; previous scope samples stay stale",
            () => TestScopedJoinAndLease(tempRoot));
        Test("Scoped experimental join resnapshots concurrent durable writes before and after the barrier",
            () => TestScopedSlowCut(tempRoot));
        Test("Scoped lease preparation retries once, then expires without enabling a writer", TestScopedPrepareTimeout);
    }

    private static void TestScopedBarrierAndRoster()
    {
        var key = new ScopedJoinKey(Guid.NewGuid(), 7, 9, 1, 0, 0, 1);
        var fence = new ScopedJoinFence(key, 1, 3, 10, 11, 12);
        var env = ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinFence, fence);
        Assert(env.Payload.Length == ScopedAuthorityWire.FenceBytes &&
            ScopedAuthorityWire.TryFence(env, out var decoded) && decoded.Equals(fence), "must preserve the exact cut");
        Assert(!ScopedAuthorityWire.IsScoped(208), "adjacent typed service remains separately negotiated");
        var latch = new ScopedJoinBarrierLatch();
        Assert(latch.Record(2, 9, 2, 12), "bulk may cross interactive");
        Assert(!latch.Record(0, 9, 1, 11) && !latch.Record(1, 8, 1, 11), "wrong lane or subscription");
        Assert(latch.Record(1, 9, 1, 11) && !latch.IsComplete(fence) && latch.AfterMarker(1),
            "market post-marker data stays outside the applied cut");
        Assert(!latch.Record(1, 9, 1, 13) && latch.Record(0, 9, 0, 10) && latch.IsComplete(fence),
            "last exact prefix, never merely a larger number");
        Assert(!ScopedAuthorityWire.WithinMailbox(4, ScopedAuthorityWire.MaxQueuedBytes - 5, 6, 10),
            "bound catch-up memory before receiving excess");

        var lease = new ScopedLease(key, Guid.NewGuid(), 19, 3, 1, 3, 15, 20);
        var leaseEnv = ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseGranted, lease);
        Assert(leaseEnv.Payload.Length == ScopedAuthorityWire.LeaseBytes &&
            ScopedAuthorityWire.TryLease(leaseEnv, out var read) && lease.Equals(read), "typed lease round trip");
        leaseEnv.Payload = leaseEnv.Payload.Concat(new byte[] { 1 }).ToArray();
        Assert(!ScopedAuthorityWire.TryLease(leaseEnv, out _), "lease trailing extension needs its own negotiation");

        var ctx = new CoopSessionContext();
        void Assign(uint epoch, ushort[] pending)
        {
            ctx.ApplyBubbleAssign(1, epoch, 7, 7, new ushort[] { 19 }, Array.Empty<ushort>(), true);
            ctx.ConfigureScopedLeases(true, pending);
        }
        var local = new LocalScopedVesselLease(lease.Vessel, lease.Boat, lease.Generation, lease.Bubble, lease.Epoch, lease.Transfer);
        Assign(3, new ushort[] { 19 });
        Assign(3, Array.Empty<ushort>()); // Grant arrived but Unity has not consumed it yet.
        Assert(!ctx.SimulatesBoat(19) && ctx.DrivesRemoteBoat(19), "empty roster can't release staged hull");
        ctx.RecordActivatedScopedLease(local);
        Assign(3, Array.Empty<ushort>());
        Assert(ctx.SimulatesBoat(19) && !ctx.DrivesRemoteBoat(19), "only consumed exact Grant opens physics");
        Assign(4, Array.Empty<ushort>());
        ctx.RecordActivatedScopedLease(local);
        Assert(!ctx.SimulatesBoat(19), "same holder and hull, stale epoch cannot reopen physics");
    }

    private static readonly HelloExtClientFeatures ScopedTestFeatures =
        HelloExtClientFeatures.ScopedAuthorityV1 | HelloExtClientFeatures.DeckHandoverFence;

    private static void ScopedSend(WorldServerHost host, uint sid, INetMessage msg, byte? channel = null,
        ScopedPoseStamp[] stamps = null)
    {
        var writer = new NetDataWriter();
        msg.Serialize(writer);
        if (stamps != null) ScopedPoseStamp.Append(writer, stamps);
        host.OnPacketReceived(sid, channel ?? PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered,
            msg.Type, new ArraySegment<byte>(writer.CopyData()));
    }

    private static void ScopedHello(WorldServerHost host, ServerConfig cfg, CapturingTransport wire,
        uint sid, ClientIdentity identity, HelloExtClientFeatures features, bool requiresScope)
    {
        host.OnPeerConnected(sid, "127.0.0.1:" + (8000 + sid));
        ScopedSend(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = cfg.WorldId,
            PlayerName = "Scoped test skipper", IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
        });
        var challenge = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 0);
        Assert(((challenge.ServerFlags & (uint)HelloExtServerFlags.ScopedAuthorityV1) != 0u) == requiresScope,
            "server advertises only the configured negotiated lane");
        ScopedSend(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = cfg.WorldId,
            PlayerName = "Scoped test skipper", IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
            CoreFeatures = features,
            AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, identity.PublicKey, challenge.ChallengeOrAck)),
            CachedTemplateSha256 = host.Checkpoints.TemplateSha256
        });
    }

    private static ScopedJoinKey ScopedBegin(WorldServerHost host, ServerConfig cfg, CapturingTransport wire,
        uint sid, Vector3 pos, VesselRecord ship = null)
    {
        var id = IdentityCrypto.GenerateIdentity();
        var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Scoped test skipper", "npc:auto|scoped");
        p.SupportKind = ship == null ? SupportAnchorKind.Shore : SupportAnchorKind.Vessel;
        p.SupportPos = pos;
        p.SupportVesselId = ship?.VesselId ?? Guid.Empty;
        p.SupportBoatIndex = ship?.BoatIndex ?? (ushort)0;
        p.HasCompletedInitialSpawn = true;
        ScopedHello(host, cfg, wire, sid, id, ScopedTestFeatures, requiresScope: true);
        ScopedSend(host, sid, new TemplateRequestMsg
        {
            TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1,
        });
        var begin = wire.Sent.Single(x => x.SessionId == sid && x.Msg is BubbleControlEnvelopeMsg e &&
            e.SubType == (ushort)ScopedAuthorityOp.JoinBegin);
        Assert(begin.Channel == PeerExt.BulkStateChannel && ScopedAuthorityWire.TryKey((BubbleControlEnvelopeMsg)begin.Msg, out _),
            "typed scope precedes cold baseline on the same lane");
        ScopedAuthorityWire.TryKey((BubbleControlEnvelopeMsg)begin.Msg, out var key);
        Assert(key.Session == sid && key.WorldEpoch == host.Database.WorldEpoch, "authenticated peer/subscription known");
        return key;
    }

    private static void ScopedSceneReady(WorldServerHost host, ScopedJoinKey key) =>
        ScopedSend(host, key.Session, new ClientBootstrapReadyMsg
        {
            SessionId = key.Session, AppliedBaselineTick = key.Tick, SceneLoadOk = true
        });

    private static BubbleControlEnvelopeMsg[] ScopedSent(CapturingTransport wire, uint sid, ScopedAuthorityOp op) =>
        wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Where(e => e.SubType == (ushort)op).ToArray();

    private static ScopedJoinFence ScopedFence(CapturingTransport wire, ScopedJoinKey key)
    {
        var env = ScopedSent(wire, key.Session, ScopedAuthorityOp.JoinFence).Single();
        ScopedAuthorityWire.TryFence(env, out var fence);
        var barriers = wire.Sent.Where(p => p.SessionId == key.Session && p.Msg is CatchUpBarrierMsg).ToArray();
        Assert(barriers.Length == 3 && barriers.All(p => p.Channel == ((CatchUpBarrierMsg)p.Msg).ChannelIndex &&
            ((CatchUpBarrierMsg)p.Msg).SubscriptionId == key.Subscription), "three independent reliable lane prefixes");
        var spawn = wire.Sent.Where(p => p.SessionId == key.Session).Select(p => p.Msg).OfType<SpawnGrantMsg>().Single();
        Assert(fence.Key.Equals(key) && fence.MatchesSpawn(spawn.BubbleId, spawn.BubbleEpoch, spawn.CatchUpBarrierSeq),
            "spawn grant and applied fence bind the same immutable prefix");
        return fence;
    }

    private static void TestScopedNegotiation(string root)
    {
        var wire = new CapturingTransport();
        var old = IdentityCrypto.GenerateIdentity();
        var required = new ServerConfig { WorldId = "scoped-required", Port = 0, RequireScopedAuthorityV1 = true };
        using (var host = new WorldServerHost(Path.Combine(root, required.WorldId), wire, required))
        {
            ScopedHello(host, required, wire, 40, old, HelloExtClientFeatures.None, requiresScope: true);
            Assert(!host.Sessions.TryGetBySessionId(40, out _) && !host.Database.Players.ContainsKey(old.PlayerId),
                "legacy peer rejected before actor persistence/admission");
        }

        wire.Sent.Clear();
        var legacy = new ServerConfig { WorldId = "scoped-default", Port = 0 };
        using (var host = new WorldServerHost(Path.Combine(root, legacy.WorldId), wire, legacy))
        {
            var p = host.Database.GetOrCreatePlayer(old.PlayerId, "Vanilla compatibility", "npc:auto|old");
            p.HasCompletedInitialSpawn = true;
            ScopedHello(host, legacy, wire, 41, old, ScopedTestFeatures, requiresScope: false);
            ScopedSend(host, 41, new TemplateRequestMsg
            { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var end = wire.Sent.Select(p => p.Msg).OfType<JoinBootstrapEndMsg>().Single();
            ScopedSend(host, 41, new ClientBootstrapReadyMsg { SessionId = 41, AppliedBaselineTick = end.BaselineTick, SceneLoadOk = true });
            var last = wire.Sent.Select(p => p.Msg).OfType<CatchUpBarrierMsg>().Last();
            ScopedSend(host, 41, new CatchUpAckMsg { SubscriptionId = last.SubscriptionId, LastSeq = last.Seq });
            Assert(!wire.Sent.Any(p => p.Msg is BubbleControlEnvelopeMsg e && ScopedAuthorityWire.IsScoped(e.SubType)) &&
                host.Sessions.TryGetBySessionId(41, out var s) && s.Stage == PeerJoinStage.Playing,
                "new client on default server keeps legacy transport and admission");
        }
    }

    private static void TestScopedJoinAndLease(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "scoped-admission", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var key = ScopedBegin(host, cfg, wire, 50, ship.RealPos, ship);
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        Assert(host.Sessions.TryGetBySessionId(50, out var s) && s.Stage == PeerJoinStage.WaitingCatchUpAck &&
            !s.Routing.IsBubbleLeader, "scene-ready is not live or eligible to lead");

        ScopedSend(host, 50, new CatchUpAckMsg { SubscriptionId = key.Subscription, LastSeq = fence.Bulk });
        var wrong = new ScopedJoinFence(key, fence.Bubble, fence.Epoch, fence.Interactive, fence.Market, fence.Bulk + 1);
        ScopedSend(host, 50, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, wrong));
        var applied = ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence);
        ScopedSend(host, 50, applied, PeerExt.MarketChannel);
        Assert(s.Stage == PeerJoinStage.WaitingCatchUpAck, "legacy ACK, other lane and inexact applied cut cannot admit");

        ScopedSend(host, 50, applied);
        Assert(s.Stage == PeerJoinStage.Playing && ScopedSent(wire, 50, ScopedAuthorityOp.LiveGranted).Length == 1 &&
            !host.CanPublishScopedVessel(s, ship.BoatIndex), "live connection is not a vessel lease");
        ScopedSend(host, 50, applied);
        Assert(ScopedSent(wire, 50, ScopedAuthorityOp.LiveGranted).Length == 2, "repeat exact receipt is idempotent");
        host.Tick(100);
        var offer = ScopedSent(wire, 50, ScopedAuthorityOp.LeasePrepare).LastOrDefault();
        Assert(ScopedAuthorityWire.TryLease(offer, out var lease) && lease.Vessel == ship.VesselId &&
            lease.Generation == ship.Generation, "canonical offer binds the actual vessel instance");

        ScopedSend(host, 50, new VesselHandoverCommitMsg { BoatIndex = lease.Boat, NewEpoch = lease.Epoch, HandoverId = lease.Transfer });
        Assert(!host.CanPublishScopedVessel(s, ship.BoatIndex), "untyped previous handover path remains closed");
        var stale = new ScopedLease(lease.Holder, lease.Vessel, lease.Boat, lease.Generation + 1,
            lease.Bubble, lease.Epoch, lease.Transfer, lease.SampleTick);
        ScopedSend(host, 50, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, stale));
        Assert(ScopedSent(wire, 50, ScopedAuthorityOp.LeaseGranted).Length == 0, "another vessel generation is not ready");
        var unrelated = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Unrelated buyer", "npc:auto|other");
        Assert(host.Economy.SyncPlayerReputation(unrelated.PlayerId, new[] {2, 3, 1, 0}, 10000),
            "real unrelated durable write during lease prepare");
        var ready = ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease);
        ScopedSend(host, 50, ready);
        ScopedSend(host, 50, ready);
        Assert(host.CanPublishScopedVessel(s, ship.BoatIndex) &&
            ScopedSent(wire, 50, ScopedAuthorityOp.LeaseGranted).Length == 2, "fresh lease grant, repeat sends current decision");

        BubbleCheckpointMsg Sample(ScopedLease scope, int x) => new BubbleCheckpointMsg
        {
            BubbleId = scope.Bubble, BubbleEpoch = scope.Epoch, Tick = 10000 + x,
            Vessels = new[] { new VesselCheckpointDto
            {
                VesselId = ship.VesselId, BoatIndex = ship.BoatIndex, Generation = ship.Generation,
                RealPos = new Vector3(x, 0, 10), Rot = Quaternion.identity
            } }
        };
        var current = new[] { new ScopedPoseStamp(lease) };
        ScopedSend(host, 50, Sample(lease, 21));
        Assert(ship.RealPos.x != 21, "legacy pose has no negotiated transfer proof");
        ScopedSend(host, 50, Sample(lease, 22), stamps: current);
        Assert(ship.RealPos.x == 22, "stamped current checkpoint reaches the canonical pose path");

        var follower = ScopedBegin(host, cfg, wire, 51, ship.RealPos, ship);
        ScopedSceneReady(host, follower); // Adds a visible member without replacing the elected holder.
        Assert(!host.CanPublishScopedVessel(s, ship.BoatIndex), "changed route epoch invalidates even the same holder");
        ScopedSend(host, 50, Sample(lease, 23), stamps: current);
        Assert(ship.RealPos.x == 22, "delayed pose cannot write while the vessel is preparing");

        host.OnPeerDisconnected(51, "follower cancelled");
        host.Tick(150);
        var reoffer = ScopedSent(wire, 50, ScopedAuthorityOp.LeasePrepare).Last();
        Assert(ScopedAuthorityWire.TryLease(reoffer, out var fresh) && fresh.Holder.Equals(lease.Holder) &&
            fresh.Vessel == lease.Vessel && fresh.Generation == lease.Generation && fresh.Epoch != lease.Epoch &&
            fresh.Transfer != lease.Transfer, "same holder and vessel can only reopen with a different lease");
        ScopedSend(host, 50, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, fresh));
        Assert(host.CanPublishScopedVessel(s, ship.BoatIndex), "fresh exact transfer grants after the roster cycles");
        ScopedSend(host, 50, Sample(fresh, 24), stamps: current);
        Assert(ship.RealPos.x == 22, "stale transfer stays invalid even with current body epoch and larger tick");
        ScopedSend(host, 50, Sample(fresh, 25), stamps: new[] { new ScopedPoseStamp(fresh) });
        Assert(ship.RealPos.x == 25, "only new transfer owns the same vessel");
    }

    private static void TestScopedSlowCut(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "scoped-slow-cut", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var producer = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Other crew", "");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint sid = (uint)(60 + attempt);
            var key = ScopedBegin(host, cfg, wire, sid, new Vector3(25 + 5000 * attempt, 0, 25));
            if (attempt == 1) ScopedSceneReady(host, key);
            Assert(host.Sessions.TryGetBySessionId(sid, out var joining), "scope has a joined actor");
            // Mutate both an unrelated profile and the exact joining profile
            // across attempts: neither is silently treated as a covered delta.
            Guid changed = attempt == 1 ? joining.PlayerId : producer.PlayerId;
            Assert(host.Economy.SyncPlayerReputation(changed, new[] { 3 + attempt, 1, 0, 0 },
                10000 + attempt * 10000), "durable write while scene/catch-up is pending");
            if (attempt == 1)
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            else ScopedSceneReady(host, key);
            Assert(ScopedSent(wire, sid, ScopedAuthorityOp.Resnapshot).Length == 1 &&
                ScopedSent(wire, sid, ScopedAuthorityOp.LiveGranted).Length == 0,
                "no false grant for an unproven durable cut (including sustained writes)");
            host.OnPeerDisconnected(sid, "smoke-fresh-snapshot");
        }
    }

    private static void TestScopedPrepareTimeout()
    {
        var c = new HandoverCoordinator();
        var db = new WorldDatabase();
        var ship = db.AddStarterVessel(101, Vector3.zero);
        c.BeginHandover(ship.BoatIndex, ship.VesselId, 9, 1, 0, 5, 10);
        Assert(c.PollScopedTimeouts(11, 1500, db, out var expired).Count == 1 && expired.Count == 0,
            "canonical fallback offered to first holder");
        Assert(c.PollScopedTimeouts(8011, 1500, db, out expired).Count == 1 && expired.Count == 0,
            "one retry can be delivered during the same fixed deadline");
        Assert(c.PollScopedTimeouts(9011, 1500, db, out expired).Count == 0 && expired.Count == 0,
            "no retry loop");
        Assert(c.PollScopedTimeouts(15011, 1500, db, out expired).Count == 0 && expired.Count == 1 &&
            !c.HasActiveHandover(ship.BoatIndex), "expired offer releases dependency without granting authority");
    }
}
