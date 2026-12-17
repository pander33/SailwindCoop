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
        Test("Scoped private-reputation journal checks startup, bounded continuity, revision and viewer", TestScopedPrivateReputationWindow);
        Test("Scoped joins absorb real steady private reputation traffic but resnapshot related or unknown durable writes",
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
            GameBuild = challenge.NativeRescueV2 ? NativeRecoveryCatalog.CompatibleGameVersion : "",
            NativeRescueGameAssembly = challenge.NativeRescueV2 ? NativeRecoveryCatalog.GameAssemblyDigest : "",
            NativeRescueSceneDigest = challenge.NativeRescueV2 ? NativeRecoveryCatalog.GameSceneDigest : "",
            AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, identity.PublicKey, challenge.ChallengeOrAck)),
            CachedTemplateSha256 = host.Checkpoints.TemplateSha256
        });
    }

    private static ScopedJoinKey ScopedBegin(WorldServerHost host, ServerConfig cfg, CapturingTransport wire,
        uint sid, Vector3 pos, VesselRecord ship = null, bool nativeRescue = false)
    {
        var id = IdentityCrypto.GenerateIdentity();
        var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Scoped test skipper", "npc:auto|scoped");
        p.SupportKind = ship == null ? SupportAnchorKind.Shore : SupportAnchorKind.Vessel;
        p.SupportPos = pos;
        p.SupportVesselId = ship?.VesselId ?? Guid.Empty;
        p.SupportBoatIndex = ship?.BoatIndex ?? (ushort)0;
        p.HasCompletedInitialSpawn = true;
        var features = nativeRescue ? ScopedTestFeatures | HelloExtClientFeatures.NativeRescueV2 : ScopedTestFeatures;
        ScopedHello(host, cfg, wire, sid, id, features, requiresScope: true);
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
            BubbleId = scope.Bubble, BubbleEpoch = scope.Epoch, Tick = Math.Max(10000L, scope.SampleTick) + x,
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
        var selfFreeze = wire.Sent.Where(p => p.SessionId == 50).Select(p => p.Msg)
            .OfType<VesselHandoverFreezeMsg>().Last();
        Assert(selfFreeze.NewLeaderNetId == s.NetId && selfFreeze.NewEpoch != lease.Epoch &&
            selfFreeze.BoatIndices.Contains(ship.BoatIndex), "same holder must Final its running vessel on roster turnover");
        int freezeIndex = wire.Sent.FindIndex(p => p.SessionId == 50 && ReferenceEquals(p.Msg, selfFreeze));
        int assignmentIndex = wire.Sent.FindIndex(p => p.SessionId == 50 && p.Msg is BubbleAssignMsg a && a.BubbleEpoch == selfFreeze.NewEpoch);
        Assert(freezeIndex >= 0 && freezeIndex < assignmentIndex,
            "freeze precedes the replacement assignment on the same interactive lane");
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var beforeFinal) &&
            beforeFinal.HandoverId == selfFreeze.HandoverId && beforeFinal.ScopedContinuingSource.HasValue,
            "a live-body source stays exact across join and leave before Final");
        BubbleControlEnvelopeMsg[] CurrentPrepares() => ScopedSent(wire, 50, ScopedAuthorityOp.LeasePrepare)
            .Where(e => ScopedAuthorityWire.TryLease(e, out var l) &&
                l.Boat == lease.Boat && l.Transfer == selfFreeze.HandoverId).ToArray();
        int prepareCount = CurrentPrepares().Length;
        VesselHandoverSnapshotMsg Final(long tick, int x) => new VesselHandoverSnapshotMsg
        {
            HandoverId = selfFreeze.HandoverId, NewEpoch = selfFreeze.NewEpoch,
            BoatIndex = lease.Boat, Generation = lease.Generation, Tick = tick,
            RealPos = new Vector3(x, 0, 10), Rot = Quaternion.identity,
        };
        ScopedSend(host, 50, Final(10, 20)); // Validly routed but behind the accepted pose clock.
        host.Tick(host.ClockMs + 3600);
        host.Tick(host.ClockMs + 5500);
        int freezeCount = wire.Sent.Where(p => p.SessionId == 50).Select(p => p.Msg)
            .OfType<VesselHandoverFreezeMsg>().Count(f => f.HandoverId == selfFreeze.HandoverId);
        int afterTimeout = CurrentPrepares().Length;
        Assert(afterTimeout == prepareCount && ship.RealPos.x == 22 &&
            !host.CanPublishScopedVessel(s, ship.BoatIndex) && freezeCount == 2,
            "missing fresh Final retries only once and never stages an old pose: " +
            "Freeze=" + freezeCount + " Prepare=" + prepareCount + "->" + afterTimeout + " X=" + ship.RealPos.x);
        ScopedSend(host, 50, Final(20000, 37));
        Assert(CurrentPrepares().Length == prepareCount + 1 &&
            wire.Sent.Where(p => p.SessionId == 50).Select(p => p.Msg).OfType<VesselHandoverSnapshotMsg>()
                .Single(x => x.HandoverId == selfFreeze.HandoverId).RealPos.x == 37 &&
            ship.RealPos.x == 22, "the newer Final is staged without early canonical mutation");
        var reoffer = CurrentPrepares().Last();
        Assert(ScopedAuthorityWire.TryLease(reoffer, out var fresh) && fresh.Holder.Equals(lease.Holder) &&
            fresh.Vessel == lease.Vessel && fresh.Generation == lease.Generation && fresh.Epoch != lease.Epoch &&
            fresh.Transfer != lease.Transfer, "same holder and vessel can only reopen with a different lease");
        ScopedSend(host, 50, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, fresh));
        Assert(host.CanPublishScopedVessel(s, ship.BoatIndex) && ship.RealPos.x == 37,
            "same holder resumes at its confirmed Final and never at the older persisted pose");
        ScopedSend(host, 50, Sample(fresh, 24), stamps: current);
        Assert(ship.RealPos.x == 37, "stale transfer stays invalid even with current body epoch and larger tick");
        ScopedSend(host, 50, Sample(fresh, 25), stamps: new[] { new ScopedPoseStamp(fresh) });
        Assert(ship.RealPos.x == 25, "only new transfer owns the same vessel");
    }

    private static void TestScopedPrivateReputationWindow()
    {
        var recent = new ScopedPrivateReputationJournal();
        var viewer = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert(recent.CanAdvance(viewer, 0, 1, 0, 1) &&
            !recent.CanAdvance(Guid.Empty, 0, 1, 0, 1), "unchanged startup is tied to a known recipient");
        Assert(!recent.CanAdvance(viewer, 0, 1, 0, 2) &&
            !recent.CanAdvance(viewer, 1, 2, 0, 1), "generation drift and a reversed WAL head fail closed");
        Assert(!recent.CanAdvance(viewer, ulong.MaxValue - 1, uint.MaxValue, ulong.MaxValue, 0),
            "revision wrap is not a continuous generation proof");

        ulong baseOp = 5000;
        uint baseRev = 400;
        var cap = ScopedPrivateReputationJournal.Capacity;
        for (int i = 1; i <= cap; i++)
            recent.Record(baseOp + (ulong)i, baseRev + (uint)i, other);
        Assert(recent.CanAdvance(viewer, baseOp, baseRev, baseOp + (ulong)cap, baseRev + (uint)cap),
            "the whole bounded window is allowed when every link is proven");
        recent.Record(baseOp + (ulong)cap + 1, baseRev + (uint)cap + 1, other);
        Assert(!recent.CanAdvance(viewer, baseOp, baseRev, baseOp + (ulong)cap + 1, baseRev + (uint)cap + 1),
            "an overwritten origin is no longer provable");
        Assert(recent.CanAdvance(viewer, baseOp + 1, baseRev + 1, baseOp + (ulong)cap + 1, baseRev + (uint)cap + 1),
            "already-covered cursors may move through a ring wrap");
        Assert(!recent.CanAdvance(viewer, baseOp + 1, baseRev + 2, baseOp + 2, baseRev + 3),
            "matching operation alone cannot stand in for matching domain revision");

        var mixed = new ScopedPrivateReputationJournal();
        mixed.Record(11, 11, other);
        mixed.Record(13, 13, other);
        Assert(!mixed.CanAdvance(viewer, 10, 10, 13, 13), "an unknown gap is never skipped");
        mixed.Record(12, 12, viewer);
        Assert(!mixed.CanAdvance(viewer, 10, 10, 13, 13), "a related recognized write still requires projection");
        Assert(mixed.CanAdvance(Guid.NewGuid(), 10, 10, 13, 13), "coverage is per recipient, not per global epoch");
    }

    private static void TestScopedSlowCut(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "scoped-slow-cut", Port = 0, RequireScopedAuthorityV1 = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        uint producerSid = 58;
        var producerKey = ScopedBegin(host, cfg, wire, producerSid, new Vector3(9000, 0, 9000));
        ScopedSceneReady(host, producerKey);
        ScopedSend(host, producerSid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, producerKey)));
        Assert(host.Sessions.TryGetBySessionId(producerSid, out var producer) &&
            producer.Stage == PeerJoinStage.Playing, "writer is a real authenticated playing peer");

        long logic = 0;
        int reputation = 0;
        void WriteOtherProfile()
        {
            logic += 2200;
            host.Tick(logic);
            ulong previous = host.Database.LastOperationId;
            var state = new PlayerCharacterStateMsg();
            state.Reputation[0] = ++reputation;
            ScopedSend(host, producerSid, state);
            Assert(host.Database.Players[producer.PlayerId].Reputation[0] == reputation &&
                host.Database.LastOperationId == previous + 1,
                "accepted character packet must commit exactly one durable private operation");
        }

        // Even a teammate's profile reputation isn't in this player's JBOT,
        // roster, wallet, port market or mission projection.
        var key = ScopedBegin(host, cfg, wire, 60, new Vector3(25, 0, 25));
        Assert(host.Sessions.TryGetBySessionId(60, out var joining) &&
            host.Database.Players[joining.PlayerId].CrewId == host.Database.Players[producer.PlayerId].CrewId,
            "fixture must exercise same-crew private state");
        for (int i = 0; i < 6; i++) WriteOtherProfile();
        Assert(!joining.ScopedGrantSent && joining.Stage == PeerJoinStage.LoadingBootstrap,
            "irrelevant writes do not bypass the Unity scene gate");
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        for (int i = 0; i < 5; i++) WriteOtherProfile();
        Assert(!joining.ScopedGrantSent && joining.Stage == PeerJoinStage.WaitingCatchUpAck,
            "irrelevant writes do not bypass exact applied-barrier proof");
        ScopedSend(host, 60, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        Assert(ScopedSent(wire, 60, ScopedAuthorityOp.Resnapshot).Length == 0 &&
            ScopedSent(wire, 60, ScopedAuthorityOp.LiveGranted).Length == 1 &&
            joining.ScopedCoveredOperation == host.Database.LastOperationId &&
            joining.ScopedCoveredRevision == host.Database.DomainRevision &&
            joining.ScopedJoin.Equals(key),
            "invisible prefix can advance the server proof without changing the advertised scope cut");

        // A genuine wallet operation has not been proven invisible, even from
        // the same producer. Replaying a known private record after it cannot
        // hide the revision gap in front of it.
        var mixed = ScopedBegin(host, cfg, wire, 61, new Vector3(18000, 0, 18000));
        WriteOtherProfile();
        ulong beforeWallet = host.Database.LastOperationId;
        ScopedSend(host, producerSid, new WalletDeltaMsg { Seq = 0x80000001u, Delta = new[] { 10, 0, 0, 0 } });
        Assert(host.Database.LastOperationId == beforeWallet + 1, "wallet traffic must perform a genuine committed operation");
        WriteOtherProfile();
        ScopedSceneReady(host, mixed);
        Assert(ScopedSent(wire, 61, ScopedAuthorityOp.Resnapshot).Length == 1 &&
            ScopedSent(wire, 61, ScopedAuthorityOp.LiveGranted).Length == 0, "an unknown mixed cut is still closed");
        host.OnPeerDisconnected(61, "smoke-fresh-snapshot");

        var own = ScopedBegin(host, cfg, wire, 62, new Vector3(23000, 0, 23000));
        ScopedSceneReady(host, own);
        var ownFence = ScopedFence(wire, own);
        Assert(host.Sessions.TryGetBySessionId(62, out var ownJoiner), "joiner has a verified profile");
        Assert(host.Economy.SyncPlayerReputation(ownJoiner.PlayerId, new[] { 50, 0, 0, 0 }, 40000),
            "durable write to the joining profile after the fence");
        WriteOtherProfile();
        ScopedSend(host, 62, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ownFence));
        Assert(ScopedSent(wire, 62, ScopedAuthorityOp.Resnapshot).Length == 1 &&
            ScopedSent(wire, 62, ScopedAuthorityOp.LiveGranted).Length == 0,
            "visible own profile does not have post-cut native projection proof");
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
