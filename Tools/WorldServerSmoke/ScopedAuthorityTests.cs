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
        Test("Canonical Dedicated water receipt contract rejects previous clients before profile/bootstrap",
            () => TestCanonicalNativeWaterAdmission(tempRoot));
        Test("Scoped join barrier requires all exact reliable lane prefixes; roster alone never opens local hull",
            TestScopedBarrierAndRoster);
        Test("Scoped required world refuses legacy clients; default world stays legacy",
            () => TestScopedNegotiation(tempRoot));
        Test("Paid vessel grant opens the deck once after its first authenticated pose",
            () => TestPaidDeckUnfence(tempRoot));
        Test("Scoped admission and vessel lease are separate authenticated grants; previous scope samples stay stale",
            () => TestScopedJoinAndLease(tempRoot));
        Test("Scoped trapdoor click reaches the simulator; quick target and quiet snapshot reach only its crew",
            () => TestScopedDeckInteractions(tempRoot));
        Test("Dirt surface requests and chunks follow the current simulator across admission, rejoin and handover",
            () => TestScopedDirtSurface(tempRoot));
        Test("FurstMate uses the negotiated scoped baseline and skips unmodded peers across rejoin",
            () => TestScopedFurstMate(tempRoot));
        Test("FurstMate purchase world is pinned across independent simulators", () => TestFurstMatePurchaseWorldAuthority(tempRoot, false));
        Test("FurstMate purchase status never fabricates a refund across simulator changes", () => TestFurstMatePurchaseWorldAuthority(tempRoot, true));
        Test("Scoped private-reputation journal checks startup, bounded continuity, revision and viewer", TestScopedPrivateReputationWindow);
        Test("Scoped joins absorb real steady private reputation traffic but resnapshot related or unknown durable writes",
            () => TestScopedSlowCut(tempRoot));
        Test("Scoped interactive spawn admits a second sailor before the live simulator claims starter supplies",
            () => TestScopedStarterSetDuringInteractiveJoin(tempRoot));
        Test("Starter items survive two UDP clients leaving, rejoining and WAL replay",
            () => TestStarterSetReconnect(tempRoot));
        Test("Ordinary deck creation after handover survives both UDP rejoins and checkpoint",
            () => TestStarterSetReconnect(tempRoot, ordinaryDeckSpawn: true));
        Test("Scoped join crosses only an authenticated deferred solo profile with identical projected state",
            () => TestScopedConcurrentProfileCreation(tempRoot));
        Test("Dedicated UDP overlaps two first spawns without replacing the active scoped cut",
            () => TestScopedOverlappingFirstSpawn(tempRoot));
        Test("Dedicated UDP keeps a first selection through a slow active fence without mutating its cut",
            () => TestScopedOverlappingFirstSpawn(tempRoot, slow: true));
        Test("Three first selections survive two slow, progressing Dedicated UDP joins",
            () => TestScopedOverlappingFirstSpawn(tempRoot, three: true));
        Test("A returning Dedicated UDP peer restores its stored boat behind an already queued first spawn",
            () => TestScopedOverlappingFirstSpawn(tempRoot, returning: true));
        Test("An idle boat restore does not write ahead of an active Dedicated UDP baseline without a queued spawn",
            () => TestScopedOverlappingFirstSpawn(tempRoot, returning: true, activeCutOnly: true));
        Test("An applicable owner import does not write ahead of an active Dedicated UDP baseline",
            () => TestScopedOverlappingFirstSpawn(tempRoot, returning: true, activeCutOnly: true, importOwner: true));
        Test("Isolated scoped UDP fixture overlaps two automatic first spawns without replacing the active cut",
            () => TestScopedOverlappingFirstSpawn(tempRoot, automatic: true));
        Test("Returning Dedicated UDP peers serialize final admission before changing the bubble epoch",
            () => TestScopedOverlappingFinalFence(tempRoot));
        Test("Three returning Dedicated UDP peers survive two slow final fences",
            () => TestScopedOverlappingFinalFence(tempRoot, three: true));
        Test("A queued Dedicated UDP ready has a separate finite budget that retries cannot extend",
            () => TestScopedOverlappingFinalFence(tempRoot, expire: true));
        Test("Scoped join waits for the whole scene load the client allows itself, and no longer",
            () => TestScopedSlowSceneLoad(tempRoot));
        Test("Bad link stand: loses requests or replies on command and routes a reconnect anew", TestBadLinkProxy);
        Test("Scoped join survives refused mod operations of another player", () => TestScopedJoinDuringModRefusals(tempRoot));
        Test("Scoped lease preparation retries once, then expires without enabling a writer", TestScopedPrepareTimeout);
        Test("Sole bubble leader keeps healthy boat active when a second parked boat times out",
            () => TestSoleLeaderKeepsHealthyBoatWhenParkedBoatTimesOut(tempRoot));
        Test("Two players do not pass the bubble back and forth over a boat neither can prepare",
            () => TestUnpreparedBoatMovesLeadOnce(tempRoot));
        Test("A boat's last simulator is frozen even if the next leader failed that boat before",
            () => TestBackoffKeepsFinalPose(tempRoot));
        foreach (string state in new[] { "degraded", "relocating", "yielding" })
            Test("An unprepared boat does not hand the bubble to a " + state + " player",
                () => TestUnpreparedBoatIgnoresUnfitLeader(tempRoot, state));
        Test("A waiting boat does not make a leader in shipyard preview look degraded", () => TestWaitingBoatExpectsNoCheckpoint(tempRoot));
        Test("An unprepared boat leaves the leader's other transfer in progress", () => TestUnpreparedBoatKeepsPendingTransfer(tempRoot));
        Test("A refit ends the wait for an unprepared boat", () => TestRefitClearsBoatBackoff(tempRoot));
        Test("A late exact Ready reopens the boat; another transfer's Ready does not", () => TestLateReadyReopensBoat(tempRoot));
        Test("Yielding leader immediately reclaims healthy boat if successor disconnects while broken boat waits",
            () => TestYieldedLeaderRecoversOnSuccessorDisconnect(tempRoot));
        Test("Three players pass an unprepared boat to the third candidate instead of bouncing back to the first",
            () => TestThreePlayerUnpreparedBoatReachesThirdCandidate(tempRoot));
        Test("A recovered player can retake the only boat its leader keeps failing", () => TestRecoveredPlayerRetakesBoat(tempRoot));
        Test("Repeated prepare timeouts back off exponentially, suppress log spam, record diagnostics and reset on late Ready", () => TestPrepareTimeoutBackoffAndDiagnostics(tempRoot));
        Test("Scoped prepare failover preserves the departing transfer's original live hull", () => TestScopedYieldRetainsLiveSource(tempRoot));
        Test("Scoped prepare failover rejects a stale Final after the first snapshot was forwarded",
            () => TestScopedYieldRetainsLiveSource(tempRoot, forwarded: true));
        Test("Scoped prepare failover keeps the original live hull when a connected receiver times out",
            () => TestScopedYieldRetainsLiveSource(tempRoot, forwarded: true, timeout: true));
        Test("Scoped prepare failover requests the real writer when a cold fallback was offered but never granted",
            () => TestScopedYieldRetainsLiveSource(tempRoot, coldOffered: true));
        Test("Scoped prepare failover falls back to DB if an unanswered source still cannot answer Freeze",
            () => TestScopedUnansweredFreezeFallsBackInsteadOfLocking(tempRoot, coldOffered: false));
        Test("Scoped prepare failover falls back to DB after cold-offered unanswered Freeze",
            () => TestScopedUnansweredFreezeFallsBackInsteadOfLocking(tempRoot, coldOffered: true));
        Test("Scoped prepare failover never sends repeated Freezes to a former holder who left the bubble",
            () => TestScopedDepartedSourceDoesNotReceiveRepeatedFreezes(tempRoot));
        Test("Scoped prepare failover keeps a valid offer when only its source departs",
            () => TestScopedFailoverCanFinishAuthorizedOffer(tempRoot));
        foreach (var why in new[] { "offline", "rejoin", "refit", "canonical", "same-tick-pose" })
            Test("Scoped prepare failover ignores superseded live source: " + why, () => TestScopedFailoverColdBoundary(tempRoot, why));
        foreach (var why in new[] { "cancel", "refit", "replacement", "disconnect" })
            Test("Scoped prepare failover retires deferred writer on " + why, () => TestScopedFailoverRetiresWitness(tempRoot, why));
        Test("Scoped manifests distinguish an exact deck limit from an omitted tail row", () => TestScopedDeckLimit(tempRoot));
        Test("Scoped continuing transfer has a hard Final deadline and a finite fresh recovery", TestScopedFinalDeadline);
        Test("Scoped UDP handover fences controls and stale pose across reacquisition and source disconnect",
            () => TestScopedUdpRecovery(tempRoot));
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
        var local = new LocalScopedVesselLease(lease.Vessel, lease.Boat, lease.Generation, lease.Bubble, lease.Epoch,
            lease.Transfer, lease.SampleTick);
        var wrongTransfer = new ScopedLease(key, lease.Vessel, lease.Boat, lease.Generation, lease.Bubble, lease.Epoch,
            lease.Transfer + 1, lease.SampleTick);
        var wrongCut = new ScopedLease(key, lease.Vessel, lease.Boat, lease.Generation, lease.Bubble, lease.Epoch,
            lease.Transfer, lease.SampleTick + 1);
        Assert(NativeFittingProjection.MatchesLease(local, lease, key) &&
            !NativeFittingProjection.MatchesLease(local, lease, default) &&
            !NativeFittingProjection.MatchesLease(local, wrongTransfer, key) &&
            !NativeFittingProjection.MatchesLease(local, wrongCut, key),
            "lamp and wall probes match the activated local grant, not a boxed wire type or a different cut");
        Assign(3, new ushort[] { 19 });
        Assign(3, Array.Empty<ushort>()); // Grant arrived but Unity has not consumed it yet.
        Assert(!ctx.SimulatesBoat(19) && ctx.DrivesRemoteBoat(19), "empty roster can't release staged hull");
        ctx.RecordActivatedScopedLease(local);
        Assign(3, Array.Empty<ushort>());
        Assert(ctx.SimulatesBoat(19) && !ctx.DrivesRemoteBoat(19), "only consumed exact Grant opens physics");
        var anotherSource = new LocalScopedVesselLease(lease.Vessel, lease.Boat, lease.Generation, lease.Bubble,
            lease.Epoch, lease.Transfer + 1, lease.SampleTick);
        var anotherSample = new LocalScopedVesselLease(lease.Vessel, lease.Boat, lease.Generation, lease.Bubble,
            lease.Epoch, lease.Transfer, lease.SampleTick + 1);
        Assert(ctx.TryMatchPaidShipyardLease(local, lease.Generation + 1, out bool paidAlreadyInstalled) &&
            !paidAlreadyInstalled && !ctx.TryMatchPaidShipyardLease(anotherSource, lease.Generation + 1, out _) &&
            !ctx.TryMatchPaidShipyardLease(anotherSample, lease.Generation + 1, out _),
            "queued shipyard cut waits on the authentic source, not a different transfer or freeze sample");
        Assert(!ctx.TryAdvancePaidShipyardLease(19, Guid.NewGuid(), lease.Generation + 1) &&
            !ctx.TryAdvancePaidShipyardLease(19, lease.Vessel, lease.Generation + 2) &&
            ctx.TryAdvancePaidShipyardLease(19, lease.Vessel, lease.Generation + 1) &&
            ctx.TryGetActiveScopedLease(19, out var current) && current.Transfer == lease.Transfer &&
            current.SampleTick == lease.SampleTick && current.Generation == lease.Generation + 1 && ctx.SimulatesBoat(19) &&
            !ctx.TryAdvancePaidShipyardLease(19, lease.Vessel, lease.Generation + 1),
            "paid successor advances an exact live client grant once, with the original physical transfer");
        Assert(ctx.TryMatchPaidShipyardLease(local, lease.Generation + 1, out paidAlreadyInstalled) && paidAlreadyInstalled,
            "the queued exact cut recognizes its already-installed successor without repairing twice");
        var follower = new CoopSessionContext();
        follower.ApplyBubbleAssign(1, 3, 7, 8, Array.Empty<ushort>(), new ushort[] { 19 }, true);
        follower.ConfigureScopedLeases(true, Array.Empty<ushort>());
        Assert(!follower.TryAdvancePaidShipyardLease(19, lease.Vessel, lease.Generation + 1),
            "the same paid generation cannot silently grant authority to a follower");
        Assign(4, Array.Empty<ushort>());
        ctx.RecordActivatedScopedLease(local);
        Assert(!ctx.SimulatesBoat(19) && !ctx.TryMatchPaidShipyardLease(local, lease.Generation + 1, out _),
            "same holder and hull, stale epoch cannot reopen physics or project queued paid scalars");
        var reacquired = new LocalScopedVesselLease(local.Vessel, local.Boat, lease.Generation + 1,
            local.Bubble, 4, local.Transfer + 1, local.SampleTick + 20);
        var wrongHull = new LocalScopedVesselLease(Guid.NewGuid(), local.Boat, reacquired.Generation,
            reacquired.Bubble, reacquired.Epoch, reacquired.Transfer, reacquired.SampleTick);
        var regressed = new LocalScopedVesselLease(local.Vessel, local.Boat, lease.Generation,
            reacquired.Bubble, reacquired.Epoch, reacquired.Transfer, reacquired.SampleTick);
        ctx.RecordActivatedScopedLease(reacquired);
        Assert(reacquired.SupersedesPaidShipyardSource(local, lease.Generation + 1) &&
            !anotherSource.SupersedesPaidShipyardSource(local, lease.Generation + 1) &&
            !wrongHull.SupersedesPaidShipyardSource(local, lease.Generation + 1) &&
            !regressed.SupersedesPaidShipyardSource(local, lease.Generation + 1) &&
            ctx.TryMatchPaidShipyardLease(reacquired, lease.Generation + 2, out bool secondAlreadyInstalled) &&
            !secondAlreadyInstalled,
            "a newly activated exact grant can carry a second paid cut before the original outgoing witness expires");
    }

    private static readonly HelloExtClientFeatures ScopedTestFeatures =
        HelloExtClientFeatures.ScopedAuthorityV1 | HelloExtClientFeatures.DeckHandoverFence;

    private static void ScopedSend(WorldServerHost host, uint sid, INetMessage msg, byte? channel = null,
        ScopedPoseStamp[] stamps = null)
    {
        StampFixturePose(msg);
        var writer = new NetDataWriter();
        msg.Serialize(writer);
        if (stamps != null) ScopedPoseStamp.Append(writer, stamps);
        host.OnPacketReceived(sid, channel ?? PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered,
            msg.Type, new ArraySegment<byte>(writer.CopyData()));
    }

    private static void ScopedHello(WorldServerHost host, ServerConfig cfg, CapturingTransport wire,
        uint sid, ClientIdentity identity, HelloExtClientFeatures features, bool requiresScope, string gameVersion = null, bool interactiveSpawn = false,
        ModRegistrationRecord[] modApis = null, ModCapabilityEntry[] capabilities = null, bool paidFixture = false, bool workbench = false, bool largeWorld = false)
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
            CoreFeatures = features, ClientModApis = modApis ?? Array.Empty<ModRegistrationRecord>(),
            Capabilities = capabilities ?? Array.Empty<ModCapabilityEntry>(),
            NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract,
            LargeWorldBootstrap = largeWorld && (challenge.EffectiveModFeatures & HelloExtMsg.LargeWorldOffer) != 0,
            NativeDomains = paidFixture ? NativeDomainContract.All : default,
            CompleteNativeConsumption = paidFixture, DeckCharts = paidFixture, AdminWorkbenchV1=workbench&&challenge.AdminWorkbenchV1,
            SupportsInteractiveSpawn = interactiveSpawn,
            GameBuild = challenge.NativeRescueV2 ? NativeRecoveryCatalog.CompatibleGameVersion : gameVersion ??
                ((features & HelloExtClientFeatures.DedicatedCaulkV1) != 0 ? "1.0.5" : ""),
            NativeCaulkCatalogDigest = (features & HelloExtClientFeatures.DedicatedCaulkV1) != 0 ?
                NativeCaulkCatalog.ContractDigest : "",
            NativeRescueGameAssembly = challenge.NativeRescueV2 ? NativeRecoveryCatalog.GameAssemblyDigest : "",
            NativeRescueSceneDigest = challenge.NativeRescueV2 ? NativeRecoveryCatalog.GameSceneDigest : "",
            AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, identity.PublicKey, challenge.ChallengeOrAck)),
            CachedTemplateSha256 = host.Checkpoints.TemplateSha256
        });
    }

    private static ScopedJoinKey ScopedBegin(WorldServerHost host, ServerConfig cfg, CapturingTransport wire,
        uint sid, Vector3 pos, VesselRecord ship = null, bool nativeRescue = false, Action<PlayerRecord> prepare = null,
        HelloExtClientFeatures extraFeatures = HelloExtClientFeatures.None, ModRegistrationRecord[] modApis = null,
        ClientIdentity reuseIdentity = null, ModCapabilityEntry[] capabilities = null, bool workbench = false)
    {
        var id = reuseIdentity ?? IdentityCrypto.GenerateIdentity();
        var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Scoped test skipper", "npc:auto|scoped");
        p.SupportKind = ship == null ? SupportAnchorKind.Shore : SupportAnchorKind.Vessel;
        p.SupportPos = pos;
        p.SupportVesselId = ship?.VesselId ?? Guid.Empty;
        p.SupportBoatIndex = ship?.BoatIndex ?? (ushort)0;
        p.HasCompletedInitialSpawn = true;
        prepare?.Invoke(p);
        var features = nativeRescue ? ScopedTestFeatures | HelloExtClientFeatures.NativeRescueV2 : ScopedTestFeatures;
        if (cfg.AtomicNativeWater) features |= HelloExtClientFeatures.AtomicNativeWaterV1;
        if (cfg.AtomicNativeShipyard) features |= HelloExtClientFeatures.AtomicNativeShipyardV1;
        ScopedHello(host, cfg, wire, sid, id, features | extraFeatures, requiresScope: true,
            gameVersion: cfg.AtomicNativeWater || cfg.AtomicNativeShipyard ? "1.0.4" : null, modApis: modApis, capabilities: capabilities, workbench:workbench);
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
            var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
            p.SupportKind = SupportAnchorKind.Vessel;
            p.SupportVesselId = ship.VesselId;
            p.SupportBoatIndex = ship.BoatIndex;
            p.SupportPos = ship.RealPos;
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
            var leader = host.Sessions.ById[41];
            int admissionUnfences = DeckUnfences(wire, 41, ship, leader.Routing.BubbleId, leader.Routing.BubbleEpoch);
            Assert(admissionUnfences == 1, "legacy admission snapshots the already open deck");
            var freeze = host.Handovers.BeginHandover(ship.BoatIndex, ship.VesselId, leader.Routing.BubbleId,
                leader.Routing.BubbleEpoch, 0, leader.NetId, 10);
            host.Handovers.PollTimeouts(20, 5, host.Database);
            var commit = new VesselHandoverCommitMsg { BoatIndex = ship.BoatIndex, NewEpoch = freeze.NewEpoch,
                HandoverId = freeze.HandoverId };
            ScopedSend(host, 41, commit);
            ScopedSend(host, 41, commit);
            Assert(DeckUnfences(wire, 41, ship, leader.Routing.BubbleId, freeze.NewEpoch) == admissionUnfences + 1,
                "legacy commit opens the deck exactly once");
        }
    }

    private static int DeckUnfences(CapturingTransport wire, uint session, VesselRecord ship, uint bubble, uint epoch) =>
        wire.Sent.Count(p => p.SessionId == session && p.Channel == PeerExt.InteractiveChannel &&
            p.Msg is BubbleControlEnvelopeMsg env && DeckFenceWire.TryReadFenceState(env, out var f) &&
            !f.Fenced && f.BoatIndex == ship.BoatIndex && f.Generation == ship.Generation &&
            f.BubbleId == bubble && f.BubbleEpoch == epoch);

    private static void TestPaidDeckUnfence(string root)
    {
        var cfg = PaidWireFixtureConfig();
        string path = Path.Combine(root, "paid-deck-fence");
        Guid vessel = PreparePaidWireFixture(path, cfg, realStarter: false);
        var wire = new CapturingTransport { AllowsPaidVesselFixture = true };
        using var host = new WorldServerHost(path, wire, cfg, prelockedCheckpoints: null,
            qualifyStagedPaidVesselLayoutForTests: true, qualifyPaidVesselWireForTests: true);
        const uint sid = 142;
        var id = IdentityCrypto.GenerateIdentity();
        var ship = host.Database.Vessels[vessel];
        var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Scoped test skipper", "npc:auto|scoped");
        player.HasCompletedInitialSpawn = true;
        player.SupportPos = ship.RealPos;
        player.SupportKind = SupportAnchorKind.Vessel;
        player.SupportVesselId = vessel;
        player.SupportBoatIndex = ship.BoatIndex;
        ScopedHello(host, cfg, wire, sid, id, ScopedTestFeatures | HelloExtClientFeatures.AtomicNativeWaterV1 |
            HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.NativeConsumptionV1 |
            HelloExtClientFeatures.AtomicStarterSetV1 | HelloExtClientFeatures.ScopedItemStreamsV1 |
            HelloExtClientFeatures.ExactMoneyOffers, true, "1.0.5", interactiveSpawn: true, paidFixture: true);
        ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).SingleOrDefault(), out var key),
            "paid join: " + string.Join(", ", wire.Sent.Select(p => p.Msg is RejectMsg r ? r.Detail : p.Msg.Type.ToString())));
        ScopedSceneReady(host, key);
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
        long now = host.ClockMs;
        for (int i = 1; i <= 6; i++) host.Tick(now + i * 50L);
        var envelope = wire.Sent.Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Single(e => e.SubType == PaidVesselProofWire.OfferSubtype);
        Assert(PaidVesselProofWire.TryOffer(envelope, out var offer), "paid offer");
        var lease = offer.Cut.Lease;
        var snap = wire.Sent.Select(p => p.Msg).OfType<VesselHandoverSnapshotMsg>().Single(lease.MatchesSnapshot);
        var sample = new VesselCheckpointDto { VesselId = vessel, BoatIndex = lease.Boat, Generation = lease.Generation,
            RealPos = snap.RealPos, Rot = snap.Rot, LinearVel = snap.LinearVel, AngularVel = snap.AngularVel,
            Damage = snap.Damage, Moorings = snap.Moorings };
        ScopedSend(host, sid, PaidVesselProofWire.PackBodyApplied(offer.Cut, 5000, offer.Canonical));
        var proof = PaidVesselProofWire.PackCheckpoint(offer.Cut, 5001, sample);
        ScopedSend(host, sid, proof);
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 1 &&
            DeckUnfences(wire, sid, ship, lease.Bubble, lease.Epoch) == 0, "paid grant waits for activation");
        int WriterCuts() => wire.Sent.Count(p => p.SessionId == sid && p.Msg is BubbleControlEnvelopeMsg d &&
            DeckFenceWire.TryReadFenceState(d, out var f) && f.BoatIndex == lease.Boat &&
            f.BubbleId == lease.Bubble && f.BubbleEpoch == lease.Epoch && f.Generation == lease.Generation &&
            f.AuthorityTransfer == lease.Transfer && p.Method == DeliveryMethod.ReliableOrdered);
        int announced = WriterCuts();
        Assert(announced == 1, "paid writer route announced on the reliable cut before any hull pose");
        ScopedSend(host, sid, proof);
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 2 &&
            WriterCuts() == announced, "pending paid proof replay reissues only the grant, not the current cut");
        void Pose() => ScopedSend(host, sid, new BoatStateMsg { BoatIndex = lease.Boat, Tick = 5002,
            RealPos = snap.RealPos, Rot = snap.Rot }, stamps: new[] { new ScopedPoseStamp(lease) });
        Pose();
        Assert(DeckUnfences(wire, sid, ship, lease.Bubble, lease.Epoch) == 1, "paid pose opens deck");
        ScopedSend(host, sid, proof);
        Pose();
        Assert(DeckUnfences(wire, sid, ship, lease.Bubble, lease.Epoch) == 1 && WriterCuts() == announced + 1 &&
            ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 3,
            "paid repeat cannot re-arm deck and still reissues the exact grant");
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
        var admission = wire.Sent.Where(p => p.SessionId == 50 && p.Channel == PeerExt.InteractiveChannel)
            .Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>().ToList();
        int grantIndex = admission.FindIndex(e => e.SubType == (ushort)ScopedAuthorityOp.LiveGranted);
        Assert(grantIndex >= 0 && admission.Skip(grantIndex + 1).Any(e =>
            DeckFenceWire.TryReadFenceState(e, out var state) && state.BoatIndex == ship.BoatIndex &&
            state.BubbleId == s.Routing.BubbleId && state.BubbleEpoch == s.Routing.BubbleEpoch && state.Fenced),
            "admission sends the current closed deck after LiveGranted on the interactive lane");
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
        Assert(host.CanPublishScopedVessel(s, ship.BoatIndex), "a visible member keeps the same leader's lease");
        ScopedSend(host, 50, Sample(lease, 23), stamps: current);
        Assert(ship.RealPos.x == 23, "same leader keeps publishing after a follower enters");

        host.OnPeerDisconnected(51, "follower cancelled");
        ForceSameLeaderNewRoute(host, s);
        Assert(!host.CanPublishScopedVessel(s, ship.BoatIndex), "changed route epoch invalidates even the same holder");
        ScopedSend(host, 50, Sample(lease, 24), stamps: current);
        Assert(ship.RealPos.x == 23, "delayed pose cannot write while the vessel is preparing");

        var selfFreeze = wire.Sent.Where(p => p.SessionId == 50).Select(p => p.Msg)
            .OfType<VesselHandoverFreezeMsg>().Last();
        Assert(selfFreeze.NewLeaderNetId == s.NetId && selfFreeze.NewEpoch != lease.Epoch &&
            selfFreeze.BoatIndices.Contains(ship.BoatIndex), "same holder must Final its running vessel on route turnover");
        int freezeIndex = wire.Sent.FindIndex(p => p.SessionId == 50 && ReferenceEquals(p.Msg, selfFreeze));
        int assignmentIndex = wire.Sent.FindIndex(p => p.SessionId == 50 && p.Msg is BubbleAssignMsg a && a.BubbleEpoch == selfFreeze.NewEpoch);
        Assert(freezeIndex >= 0 && freezeIndex < assignmentIndex,
            "freeze precedes the replacement assignment on the same interactive lane");
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var beforeFinal) &&
            beforeFinal.HandoverId == selfFreeze.HandoverId && beforeFinal.ScopedContinuingSource.HasValue,
            "a live-body source stays exact across a route move before Final");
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
        Assert(afterTimeout == prepareCount && ship.RealPos.x == 23 &&
            !host.CanPublishScopedVessel(s, ship.BoatIndex) && freezeCount == 2,
            "missing fresh Final retries only once and never stages an old pose: " +
            "Freeze=" + freezeCount + " Prepare=" + prepareCount + "->" + afterTimeout + " X=" + ship.RealPos.x);
        ScopedSend(host, 50, Final(20000, 37));
        Assert(CurrentPrepares().Length == prepareCount + 1 &&
            wire.Sent.Where(p => p.SessionId == 50).Select(p => p.Msg).OfType<VesselHandoverSnapshotMsg>()
                .Single(x => x.HandoverId == selfFreeze.HandoverId).RealPos.x == 37 &&
            ship.RealPos.x == 23, "the newer Final is staged without early canonical mutation");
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

    private static void TestScopedStarterSetDuringInteractiveJoin(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "scoped-starter-claim", Port = 0, RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = true, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);

        ScopedJoinKey SelectSpawn(uint sid)
        {
            ScopedHello(host, cfg, wire, sid, IdentityCrypto.GenerateIdentity(), ScopedTestFeatures | HelloExtClientFeatures.AtomicStarterSetV1,
                requiresScope: true, interactiveSpawn: true);
            ScopedSend(host, sid, new TemplateRequestMsg
            { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var opt = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<SpawnOptionsMsg>()
                .Single().Options.First(o => o.Kind == 0 && o.Region == 0);
            ScopedSend(host, sid, new SpawnSelectMsg
            { OptionId = opt.OptionId, Kind = opt.Kind, Region = opt.Region, VesselId = opt.VesselId });
            var begin = ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single();
            Assert(ScopedAuthorityWire.TryKey(begin, out var key), "spawn choice has opened an exact scoped cut");
            return key;
        }

        void ApplyJoin(ScopedJoinKey key)
        {
            var fence = ScopedFence(wire, key);
            ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(host.Sessions.TryGetBySessionId(key.Session, out var peer) && peer.Stage == PeerJoinStage.Playing &&
                ScopedSent(wire, key.Session, ScopedAuthorityOp.LiveGranted).Length == 1,
                "exact grant promotes the staged player without skipping fences");
        }

        var first = SelectSpawn(56);
        ScopedSceneReady(host, first);
        ApplyJoin(first);
        var starter = host.Database.Vessels.Values.Single(v => v.StarterSetPending);
        var claim = new CrewActionRequestMsg
        { Action = CrewActionKind.ClaimStarterSet, TargetVesselId = starter.VesselId,
            TargetBoatIndex = starter.BoatIndex, StarterItems = TestStarterTemplates() };

        host.Tick(100);
        ScopedSend(host, first.Session, claim);
        Assert(starter.StarterSetPending, "a live grant alone does not permit a deck grant");
        var offer = ScopedSent(wire, first.Session, ScopedAuthorityOp.LeasePrepare).Last();
        Assert(ScopedAuthorityWire.TryLease(offer, out var lease) && lease.Vessel == starter.VesselId,
            "first starter boat lease");
        ScopedSend(host, first.Session, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(ScopedSent(wire, first.Session, ScopedAuthorityOp.LeaseGranted).Length == 1, "starter boat leased");

        var second = SelectSpawn(57);
        Assert(host.Database.LastOperationId == second.OpId, "second spawn is committed before the cut");
        int Grants() => wire.Sent.Where(p => p.SessionId == first.Session).Select(p => p.Msg)
            .OfType<VesselLifecycleStateMsg>().Count(m => m.Kind == VesselLifecycleStateMsg.KindStarterSetGranted);
        void AssertDeferred()
        {
            ScopedSend(host, first.Session, claim);
            Assert(starter.StarterSetPending && host.Database.LastOperationId == second.OpId && Grants() == 0 &&
                ScopedSent(wire, second.Session, ScopedAuthorityOp.Resnapshot).Length == 0,
                "automatic request must neither alter the manifest nor grant supplies during the join cut");
        }
        AssertDeferred(); // Exact live ordering: select spawn, then earlier joiner's automatic request.
        ScopedSceneReady(host, second);
        AssertDeferred(); // The cut remains guarded while waiting for JoinApplied as well.
        ApplyJoin(second);
        Assert(!wire.Sent.Any(p => p.SessionId == first.Session && p.Msg is VesselHandoverFreezeMsg),
            "second sailor admission keeps the existing leader's lease without freezing");
        ScopedSend(host, first.Session, claim);
        Assert(!starter.StarterSetPending && host.Database.LastOperationId == second.OpId + 1 && Grants() == 1,
            "existing simulator retry claims after admission, exactly once");
        ScopedSend(host, first.Session, claim);
        Assert(Grants() == 1 && host.Database.LastOperationId == second.OpId + 1,
            "duplicate claim cannot grant another set");
    }

    private static void TestScopedConcurrentProfileCreation(string root)
    {
        void Run(string mode, bool observeCrews, bool bypassAuthentication, bool allow)
        {
            var wire = new CapturingTransport();
            var cfg = new ServerConfig
            {
                WorldId = "scoped-profile-" + mode + "-" + observeCrews + "-" + bypassAuthentication, Port = 0,
                RequireScopedAuthorityV1 = true, CrewMode = mode, UseRealStarterWorld = true,
                SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
            };
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
            host.Tick(50);
            var first = ScopedBegin(host, cfg, wire, 61, host.Database.DefaultSpawnPos, prepare: p =>
            {
                var ship = host.Database.Vessels.Values.Single();
                var belt = host.Database.AllocateItemId();
                host.Database.Items[belt] = new ItemRecord
                { ItemId = belt, PrefabIndex = 54, Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = p.PlayerId };
                var deck = host.Database.AllocateItemId();
                host.Database.Items[deck] = new ItemRecord
                { ItemId = deck, PrefabIndex = 54, Placement = ItemPlacementKind.VesselDeck, VesselId = ship.VesselId };
                host.Database.OwnedHouses[201] = p.CrewId;
            });
            Assert(host.Sessions.TryGetBySessionId(first.Session, out var viewer), "viewer identity is authenticated");
            byte[] Snapshot()
            {
                var bootstrap = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(viewer.PlayerId, first.Tick));
                Assert(bootstrap.Items.Count(i => !CoopGuideScrollPolicy.IsGuide(i.PrefabIndex, i.Amount)) == 2 && bootstrap.Vessels.Count == 1 &&
                    bootstrap.AllPurchasedHouses.Contains((ushort)201), "fixture exercises populated belt, deck, vessel and house state");
                bootstrap.DomainRevision = first.DomainRevision; // compare domain content, not the monotonic counter
                return JoinBootstrapCodec.Encode(bootstrap);
            }
            byte[] Roster() => Protocol.WriteShared(host.BuildCrewRosterStateMsg(viewer.PlayerId)).CopyData();

            var before = Snapshot();
            var roster = Roster();
            var id = IdentityCrypto.GenerateIdentity();
            int callbacks = 0;
            using var observer = observeCrews
                ? host.Events.Subscribe<SailwindCoop.Server.Contracts.PlayerCrewChangedEvent>(_ => callbacks++)
                : null;
            if (bypassAuthentication)
                host.Economy.EnsurePlayerCreated(id.PlayerId, "direct profile", "", 1000, deferStarterGrant: true);
            else
                ScopedHello(host, cfg, wire, 62, id, ScopedTestFeatures, requiresScope: true, interactiveSpawn: true);

            Assert(host.Database.LastOperationId == first.OpId + 1 &&
                host.Database.Players.TryGetValue(id.PlayerId, out var created) && !created.HasCompletedInitialSpawn &&
                !created.StarterBoatGranted && created.Currencies.All(c => c == 0),
                "exactly one zero-funded profile operation, before any spawn selection");
            if (observeCrews) Assert(callbacks == 1, "the server observer ran and the operation is not private");
            if (mode == ServerConfig.CrewModeSoloTeams)
                Assert(Snapshot().SequenceEqual(before) && Roster().SequenceEqual(roster),
                    "the existing recipient sees identical serialized wallet, crew roster, and complete vessel, house and item projection");
            else
                Assert(!Roster().SequenceEqual(roster), "a new member of the global roster is not invisible");

            ScopedSceneReady(host, first);
            var fence = ScopedFence(wire, first);
            ScopedSend(host, first.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            if (!allow)
            {
                var refreshes = ScopedSent(wire, first.Session, ScopedAuthorityOp.JoinRefresh);
                var grants = ScopedSent(wire, first.Session, ScopedAuthorityOp.LiveGranted);
                Assert(ScopedSent(wire, first.Session, ScopedAuthorityOp.Resnapshot).Length == 0 &&
                    refreshes.Length == 1 && ScopedAuthorityWire.TryFence(refreshes[0], out var refreshFence) &&
                    grants.Length == 1 && ScopedAuthorityWire.TryFence(grants[0], out var grantedFence) &&
                    grantedFence.Equals(refreshFence) && viewer.Stage == PeerJoinStage.Playing,
                    "shared, plugin-visible or direct profile edits must settle via one refresh and admit");
                var refreshed = JoinBootstrapCodec.Decode(ExtractRefreshBootstrapRaw(wire, first.Session, expectedBootstrapIndex: 1));
                Assert(refreshed.DomainRevision == host.Database.DomainRevision,
                    "refresh snapshot must contain the committed domain revision");
                if (mode == ServerConfig.CrewModeSingleCrew)
                {
                    var sentRoster = wire.Sent.Where(p => p.SessionId == first.Session).Select(p => p.Msg)
                        .OfType<CrewRosterStateMsg>().LastOrDefault();
                    Assert(sentRoster != null && sentRoster.Members.Any(m => m.PlayerId == id.PlayerId),
                        "shared-crew refresh admission must include the newly created teammate in the roster");
                }
                return;
            }
            Assert(ScopedSent(wire, first.Session, ScopedAuthorityOp.Resnapshot).Length == 0 &&
                ScopedSent(wire, first.Session, ScopedAuthorityOp.JoinRefresh).Length == 0 &&
                ScopedSent(wire, first.Session, ScopedAuthorityOp.LiveGranted).Length == 1,
                "the unchanged cut admits the first player despite the second player's authenticated private profile");
        }

        Run(ServerConfig.CrewModeSoloTeams, observeCrews: false, bypassAuthentication: false, allow: true);
        Run(ServerConfig.CrewModeSingleCrew, observeCrews: false, bypassAuthentication: false, allow: false);
        Run(ServerConfig.CrewModeSoloTeams, observeCrews: true, bypassAuthentication: false, allow: false);
        Run(ServerConfig.CrewModeSoloTeams, observeCrews: false, bypassAuthentication: true, allow: false);
    }

    private static void TestScopedPrivateReputationWindow()
    {
        var recent = new ScopedPrivateJoinJournal();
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
        var cap = ScopedPrivateJoinJournal.Capacity;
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

        var mixed = new ScopedPrivateJoinJournal();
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
        // hide the revision gap in front of it, so admission sends one refresh
        // containing the wallet write instead of restarting the load.
        var mixed = ScopedBegin(host, cfg, wire, 61, new Vector3(18000, 0, 18000));
        WriteOtherProfile();
        ulong beforeWallet = host.Database.LastOperationId;
        int treasuryBefore = host.Economy.ResolveActiveWallet(host.Database.Players[producer.PlayerId], out _)[0];
        ScopedSend(host, producerSid, new WalletDeltaMsg { Seq = 0x80000001u, Delta = new[] { 10, 0, 0, 0 } });
        Assert(host.Database.LastOperationId == beforeWallet + 1, "wallet traffic must perform a genuine committed operation");
        WriteOtherProfile();
        ScopedSceneReady(host, mixed);
        var mixedFence = ScopedFence(wire, mixed);
        ScopedSend(host, 61, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, mixedFence));
        Assert(ScopedSent(wire, 61, ScopedAuthorityOp.Resnapshot).Length == 0 &&
            ScopedSent(wire, 61, ScopedAuthorityOp.JoinRefresh).Length == 1 &&
            ScopedSent(wire, 61, ScopedAuthorityOp.LiveGranted).Length == 1 &&
            host.Sessions.ById[61].Stage == PeerJoinStage.Playing,
            "an unknown mixed cut must settle with one refresh and admission");
        var mixedRefresh = JoinBootstrapCodec.Decode(ExtractRefreshBootstrapRaw(wire, 61, expectedBootstrapIndex: 1));
        Assert(mixedRefresh.Player.Currencies[0] == treasuryBefore + 10,
            "the mixed-cut refresh must contain the committed wallet delta");
        host.OnPeerDisconnected(61, "smoke-fresh-snapshot");

        var own = ScopedBegin(host, cfg, wire, 62, new Vector3(23000, 0, 23000));
        ScopedSceneReady(host, own);
        var ownFence = ScopedFence(wire, own);
        Assert(host.Sessions.TryGetBySessionId(62, out var ownJoiner), "joiner has a verified profile");
        Assert(host.Economy.SyncPlayerReputation(ownJoiner.PlayerId, new[] { 50, 0, 0, 0 }, 40000),
            "durable write to the joining profile after the fence");
        WriteOtherProfile();
        ScopedSend(host, 62, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ownFence));
        Assert(ScopedSent(wire, 62, ScopedAuthorityOp.Resnapshot).Length == 0 &&
            ScopedSent(wire, 62, ScopedAuthorityOp.JoinRefresh).Length == 1 &&
            ScopedSent(wire, 62, ScopedAuthorityOp.LiveGranted).Length == 1 &&
            ownJoiner.Stage == PeerJoinStage.Playing,
            "visible own profile change must settle with one refresh and admission");
        var ownRefresh = JoinBootstrapCodec.Decode(ExtractRefreshBootstrapRaw(wire, 62, expectedBootstrapIndex: 1));
        Assert(ownRefresh.Player.Reputation[0] == 50,
            "the own-profile refresh must contain the committed reputation write");
    }

    private static void TestScopedFinalDeadline()
    {
        var c = new HandoverCoordinator();
        var db = new WorldDatabase();
        var boat = db.AddStarterVessel(101, new Vector3(12, 0, 3));
        var key = new ScopedJoinKey(Guid.NewGuid(), 7, 9, 1, 0, 0, 1);
        var source = new ScopedLease(key, boat.VesselId, boat.BoatIndex, boat.Generation, 3, 1, 9, 20);
        var freeze = c.BeginScopedHandover(boat.BoatIndex, boat.VesselId, 3, 2, 7, 7, 100, source);
        long deadline = 100 + HandoverCoordinator.ScopedFinalTimeoutMs;
        Assert(c.TakeScopedFreshFinalRetries(1600, 1500).Count() == 1 &&
            !c.TakeScopedFreshFinalRetries(1700, 1500).Any(), "one retry inside the same Final window");
        var late = new VesselHandoverSnapshotMsg { HandoverId = freeze.HandoverId, NewEpoch = 2,
            BoatIndex = boat.BoatIndex, Generation = boat.Generation, Tick = 50, Rot = Quaternion.identity };
        Assert(!c.OnSnapshotReceived(7, late, deadline, out _, out _),
            "network receive before timeout polling must not extend an expired transfer");
        Assert(c.PollScopedTimeouts(deadline, 1500, db, out var expired).Count == 0 && expired.Count == 1 &&
            expired[0].ScopedRetired && c.HasActiveHandover(boat.BoatIndex), "retire but keep the exact live-body fence");
        Assert(c.PollScopedTimeouts(deadline * 4, 1500, db, out expired).Count == 0 && expired.Count == 0 &&
            !c.TakeScopedFreshFinalRetries(deadline * 4, 1500).Any(), "one terminal decision, no retry loop");
        c.CancelBoat(boat.BoatIndex);
        c.BeginHandover(boat.BoatIndex, boat.VesselId, 3, 3, 7, 8, 100);
        Assert(c.PollTimeouts(1600, 1500, db).Single().Value.RealPos.x == 12,
            "legacy mode retains its own canonical fallback");
    }

    private static void TestScopedUdpRecovery(string root)
    {
        // Real LiteNetLib sockets and the signed Dedicated join. Advance only
        // server logic deadlines; there is no wall-clock sleep for lease expiry.
        RunScopedUdpRecovery(root, loseFinal: true);
        RunScopedUdpRecovery(root, loseFinal: false);
        RunScopedUdpRecovery(root, loseFinal: false, standardDefaults: true);
    }

    private static void RunScopedUdpRecovery(string root, bool loseFinal, bool standardDefaults = false)
    {
        var cfg = new ServerConfig { WorldId = standardDefaults ? Guid.NewGuid().ToString("N") : loseFinal ? "udp-scoped-final" : "udp-scoped-ready",
            Port = 0, RequireScopedAuthorityV1 = !standardDefaults, CrewMode = ServerConfig.CrewModeSingleCrew };
        using var udp = new LiteNetLibWorldTransport(10, 10000);
        Assert(udp.Start("127.0.0.1", 0, 4), "scoped loopback server must bind an ephemeral port");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), udp, cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: standardDefaults);
        var features = ScopedTestFeatures;
        string gameBuild = "";
        if (standardDefaults)
        {
            features |= HelloExtClientFeatures.NativeConsumptionV1 | HelloExtClientFeatures.AtomicNativeWaterV1 |
                HelloExtClientFeatures.ExactMoneyOffers | HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1;
            gameBuild = "1.0.4";
            Assert(!cfg.RequireScopedAuthorityV1 && !cfg.AtomicNativeWater && cfg.DurableHandTransfersV1 == null,
                "standard UDP fixture negotiates with no feature flags in config");
        }
        using var a = new TestUdpClient { PendingCompleteNativeConsumption = standardDefaults, PendingDeckCharts = standardDefaults, PendingCoreFeatures = features, PendingGameBuild = gameBuild };
        using var b = new TestUdpClient { PendingCompleteNativeConsumption = standardDefaults, PendingDeckCharts = standardDefaults, PendingCoreFeatures = features, PendingGameBuild = gameBuild };
        var clients = new[] { a, b };
        // Isolate this vessel from seeded starter ports. A second unserved
        // hull would independently expire and legitimately elect a new leader.
        const float waterZ = 25000f;
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, waterZ));
        foreach (var client in clients)
        {
            var p = host.Database.GetOrCreatePlayer(client.Identity.PlayerId, "Skipper", "npc:auto|scoped");
            p.SupportKind = SupportAnchorKind.Vessel;
            p.SupportVesselId = ship.VesselId;
            p.SupportBoatIndex = ship.BoatIndex;
            p.SupportPos = ship.RealPos;
            p.HasCompletedInitialSpawn = true;
            client.Connect(udp.BoundPort, cfg.WorldId, "Skipper");
        }
        void Wait(Func<bool> done, string reason)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                if (sw.ElapsedMilliseconds > 5000)
                    throw new TimeoutException("Scoped UDP " + reason + " (playing=" + host.PlayingCount +
                        ", leader=" + a.LeaderNetId + ", epoch=" + a.BubbleEpoch + ", stage=" +
                        (host.Handovers.TryGetActive(ship.BoatIndex, out var h) ? h.Stage.ToString() : "none") + ").");
                PumpAllClients(host, clients, 1);
            }
        }
        BubbleControlEnvelopeMsg[] Events(TestUdpClient client, ScopedAuthorityOp op) =>
            client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == (ushort)op).ToArray();
        void Join(TestUdpClient client, string name)
        {
            Wait(() => client.Peer?.ConnectionState == ConnectionState.Connected, "connect");
            client.SendHello(cfg.WorldId, name, host.Checkpoints.TemplateSha256);
            Wait(() => client.BootstrapEnds == 1 && Events(client, ScopedAuthorityOp.JoinBegin).Length == 1, "bootstrap");
            if (standardDefaults)
            {
                var ack = client.ReceivedAll.OfType<HelloExtAckMsg>().Single(m => m.Mode == 1);
                Assert(ack.HasCurrentNativeWaterContract && ack.NativeConsumptionV1 && ack.HandTransfersV1,
                    "confirmed standard dedicated join negotiates all native modes");
            }
            Assert(ScopedAuthorityWire.TryKey(Events(client, ScopedAuthorityOp.JoinBegin).Single(), out var key), "scope key");
            client.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
            Wait(() => client.CatchUpBarriers == 3 && Events(client, ScopedAuthorityOp.JoinFence).Length == 1, "fence");
            Assert(ScopedAuthorityWire.TryFence(Events(client, ScopedAuthorityOp.JoinFence).Single(), out var fence) &&
                key.Equals(fence.Key), "exact signed join key");
            client.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Wait(() => Events(client, ScopedAuthorityOp.LiveGranted).Length != 0, "live grant");
        }
        ScopedLease Prepare(TestUdpClient client, uint transfer = 0)
        {
            bool Match(BubbleControlEnvelopeMsg e) => ScopedAuthorityWire.TryLease(e, out var l) &&
                l.Boat == ship.BoatIndex && (transfer == 0 || l.Transfer == transfer);
            Wait(() => Events(client, ScopedAuthorityOp.LeasePrepare).Any(Match), "prepare " + transfer);
            ScopedAuthorityWire.TryLease(Events(client, ScopedAuthorityOp.LeasePrepare).Last(Match), out var lease);
            Wait(() => client.ReceivedAll.OfType<VesselHandoverSnapshotMsg>().Any(lease.MatchesSnapshot), "snapshot");
            return lease;
        }
        void Grant(TestUdpClient client, ScopedLease lease)
        {
            client.Send(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
            Wait(() => Events(client, ScopedAuthorityOp.LeaseGranted).Any(e =>
                ScopedAuthorityWire.TryLease(e, out var current) && current.Equals(lease)), "lease grant");
        }
        VesselHandoverFreezeMsg Freeze(uint after)
        {
            bool Match(VesselHandoverFreezeMsg f) => f.HandoverId > after && f.BoatIndices.Contains(ship.BoatIndex);
            Wait(() => a.ReceivedAll.OfType<VesselHandoverFreezeMsg>().Any(Match), "fresh freeze");
            return a.ReceivedAll.OfType<VesselHandoverFreezeMsg>().Last(Match);
        }
        void Final(VesselHandoverFreezeMsg f, int x) => a.Send(new VesselHandoverSnapshotMsg
        {
            HandoverId = f.HandoverId, NewEpoch = f.NewEpoch, Generation = ship.Generation, BoatIndex = ship.BoatIndex,
            Tick = 20000L + x, RealPos = new Vector3(x, 0, waterZ), Rot = Quaternion.identity
        });
        void Steer(uint request, uint generation) => b.Send(new SteerRequestMsg
        {
            BoatIndex = ship.BoatIndex, Generation = generation, RequestId = request, Input = 0.3f
        });
        int SteeringCount() => a.StampedEnvelopes.Count(e => e.InnerMsgType == MsgType.SteerRequest &&
            e.TrueSenderNetId == b.AssignedNetId);
        void Refit(uint request, uint generation, bool baseline = false) => b.Send(new RefitRequestMsg
        {
            BoatIndex = ship.BoatIndex, Generation = generation, RequestId = request, Baseline = baseline
        });
        bool RefitReceived(uint request) => a.StampedEnvelopes.Any(e => e.InnerMsgType == MsgType.RefitRequest &&
            e.TrueSenderNetId == b.AssignedNetId &&
            Protocol.ReadBody(e.InnerMsgType, new NetDataReader(e.InnerPayload)) is RefitRequestMsg r && r.RequestId == request);
        void Pose(TestUdpClient client, ScopedLease scope, int x)
        {
            var check = new BubbleCheckpointMsg
            {
                BubbleId = scope.Bubble, BubbleEpoch = scope.Epoch, Tick = 30000L + x,
                Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex,
                    Generation = ship.Generation, RealPos = new Vector3(x, 0, waterZ), Rot = Quaternion.identity } }
            };
            var writer = Protocol.WriteShared(check);
            ScopedPoseStamp.Append(writer, new[] { new ScopedPoseStamp(scope) });
            client.Peer.SendWritten(writer, DeliveryMethod.ReliableOrdered);
        }

        Join(a, "Skipper A");
        var original = Prepare(a);
        Grant(a, original);
        Assert(host.Sessions.TryGetBySessionId(original.Holder.Session, out var source) &&
            host.CanPublishScopedVessel(source, ship.BoatIndex), "first holder acquired the hull");
        Join(b, "Skipper B");
        PumpAllClients(host, clients, 6);
        Assert(host.CanPublishScopedVessel(source, ship.BoatIndex) &&
            !a.ReceivedAll.OfType<VesselHandoverFreezeMsg>().Any(f => f.HandoverId > original.Transfer),
            "follower join keeps the leader's lease without freezing");
        ForceSameLeaderNewRoute(host, source);
        var first = Freeze(original.Transfer);
        Assert(first.NewLeaderNetId == a.AssignedNetId && !host.CanPublishScopedVessel(source, ship.BoatIndex),
            "same holder must Final again after a route change");
        Steer(1, ship.Generation);
        Refit(101, ship.Generation);
        Refit(102, 0, baseline: true);
        Wait(() => RefitReceived(102), "read-only refit preview during freeze");
        Assert(!RefitReceived(101), "a pending handover must reject a mutating refit before forwarding it");
        Pose(a, original, 32);
        ScopedLease stale = default;
        if (!loseFinal)
        {
            Final(first, 20);
            stale = Prepare(a, first.HandoverId);
        }
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var blocked) &&
            blocked.HandoverId == first.HandoverId && blocked.ScopedContinuingSource.HasValue, "retained source");
        host.Tick(loseFinal ? blocked.StartedAtMs + HandoverCoordinator.ScopedFinalTimeoutMs + 1 :
            blocked.SnapshotAtMs + HandoverCoordinator.ScopedPrepareTimeoutMs + 1);
        var retry = Freeze(first.HandoverId);
        Assert(retry.NewEpoch == first.NewEpoch && ship.RealPos.x == 10 &&
            !host.CanPublishScopedVessel(source, ship.BoatIndex), "new transfer, no cold regrant: loseFinal=" + loseFinal +
            " route " + first.NewLeaderNetId + ":" + first.NewEpoch + " -> " + retry.NewLeaderNetId + ":" + retry.NewEpoch +
            ", x=" + ship.RealPos.x + ", source=" + source.NetId + ", transfer=" + first.HandoverId + ">" + retry.HandoverId +
            ", active=" + host.CanPublishScopedVessel(source, ship.BoatIndex));
        if (loseFinal) Final(first, 45);
        else a.Send(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, stale));
        Final(retry, 24);
        var fresh = Prepare(a, retry.HandoverId);
        Assert(fresh.Transfer != first.HandoverId && ship.RealPos.x == 10, "late Final/Ready cannot commit");
        if (loseFinal)
        {
            Assert(b.ReceivedAll.OfType<BubbleAssignMsg>().Any(m =>
                m.FencedBoatIndices != null && m.FencedBoatIndices.Contains(ship.BoatIndex)),
                "member must receive FencedBoatIndices during scoped handover freeze");
            void FrozenItem(ItemAction action, uint request) => b.Send(new ItemRequestMsg
            {
                InstanceId = 5555, PrefabIndex = 43, Sold = true,
                RequestId = request, KnownRevision = 1, Tick = host.Database.ServerTick,
                IsInteraction = action == ItemAction.Drop, Frame = CoordFrame.Boat, BoatIndex = ship.BoatIndex,
                InventorySlot = -1, Rot = Quaternion.identity, Action = action,
            });
            FrozenItem(ItemAction.Pose, 776);
            FrozenItem(ItemAction.AltHeld, 776);
            FrozenItem(ItemAction.Drop, 777);
            Wait(() => b.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Any(e =>
                DeckFenceWire.TryReadItemRequestRejected(e, out var reject) && reject.BoatIndex == ship.BoatIndex &&
                reject.InstanceId == 5555 && reject.RequestId == 777 && reject.Action == ItemAction.Drop &&
                reject.BubbleId == fresh.Bubble && reject.BubbleEpoch == fresh.Epoch && reject.Reason == ItemRejectReason.HandoverFence),
                "frozen non-belt item drop must emit correlated ItemRequestRejected");
            Assert(!b.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Any(e =>
                DeckFenceWire.TryReadItemRequestRejected(e, out var reject) && reject.RequestId == 776),
                "continuous frames cannot cancel the last discrete interaction");

            var follower = host.SessionsByNetIdInternal[b.AssignedNetId];
            Assert(follower.AboardBoatIndex == ship.BoatIndex, "follower is aboard the fenced hull");
            var player = host.Database.Players[b.Identity.PlayerId];
            var beltItem = new ItemRecord
            {
                ItemId = 8812, PrefabIndex = 43, ItemRevision = 2,
                HolderPlayerId = player.PlayerId, SlotKey = 2, IsSold = true, Placement = ItemPlacementKind.PlayerBelt,
            };
            host.Database.Items[beltItem.ItemId] = beltItem;
            player.BeltItemIds[beltItem.SlotKey] = beltItem.ItemId;
            void Belt(ItemAction action, uint request) => b.Send(new ItemRequestMsg
            {
                InstanceId = (int)beltItem.ItemId, PrefabIndex = beltItem.PrefabIndex, Sold = true,
                RequestId = request, KnownRevision = beltItem.ItemRevision, Tick = host.Database.ServerTick,
                IsInteraction = true, Frame = CoordFrame.Boat, BoatIndex = ship.BoatIndex,
                InventorySlot = -1, Rot = Quaternion.identity, Action = action,
            });
            RelayStampedEnvelopeMsg[] BeltRelays() => a.StampedEnvelopes.Where(e =>
                e.InnerMsgType == MsgType.ItemRequest && e.TrueSenderNetId == b.AssignedNetId).ToArray();

            Belt(ItemAction.Inventory, 301);
            Belt(ItemAction.Pickup, 302);
            Belt(ItemAction.Drop, 303);
            Wait(() => follower.BeltWithdrawal?.Drop != null, "exact belt sequence queued, not routed through the freeze");
            Assert(BeltRelays().Length == 0 && beltItem.Placement == ItemPlacementKind.PlayerBelt,
                "capturing a belt request never opens or changes custody");
            int FenceStates(bool fenced) => b.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Count(e =>
                DeckFenceWire.TryReadFenceState(e, out var frame) && frame.BoatIndex == ship.BoatIndex &&
                frame.BubbleId == fresh.Bubble && frame.BubbleEpoch == fresh.Epoch &&
                frame.Generation == fresh.Generation && frame.Fenced == fenced);
            int Unfences() => FenceStates(false);
            Grant(a, fresh);
            Assert(ship.RealPos.x == 24 && host.CanPublishScopedVessel(source, ship.BoatIndex), "exact new Final committed");
            // Exercise the admission snapshot on the existing route. Adding a third
            // peer would itself change the epoch and restart the handover.
            int closed = FenceStates(true);
            uint nextBarrier = follower.NextBarrierSeq;
            host.SyncCurrentDeckFenceStatesToSession(follower);
            Wait(() => FenceStates(true) > closed, "admitted member stays fenced until the first stamped pose");
            Pose(a, original, 32);
            PumpAllClients(host, clients, 6);
            Assert(Unfences() == 0 && BeltRelays().Length == 0 && follower.BeltWithdrawal?.Drop != null,
                "server grant and a stale pose cannot replay before Unity activated the same new scope");
            Refit(103, ship.Generation + 1);
            Refit(104, ship.Generation);
            Steer(2, ship.Generation + 1);
            Steer(3, ship.Generation);
            Wait(() => SteeringCount() != 0, "current wheel request");
            Assert(!RefitReceived(103) && RefitReceived(104), "only a current-generation refit reaches the granted holder");
            Pose(a, fresh, 25);
            Wait(() => Unfences() == 1, "member unfenced after the first validated pose");
            Wait(() => ship.RealPos.x == 25 && BeltRelays().Length == 3, "fresh checkpoint and exact belt replay");
            var actions = new[] { ItemAction.Inventory, ItemAction.Pickup, ItemAction.Drop };
            var relays = BeltRelays();
            for (int i = 0; i < relays.Length; i++)
            {
                var msg = (ItemRequestMsg)Protocol.ReadBody(relays[i].InnerMsgType, new NetDataReader(relays[i].InnerPayload));
                Assert(msg.Action == actions[i] && msg.RequestId == 301u + i && msg.InstanceId == beltItem.ItemId,
                    "exact item, order and request survive the scoped transition");
            }
            int restoreIndex = a.ReceivedAll.FindIndex(m => m is SpawnObjectMsg spawn && spawn.InstanceId == beltItem.ItemId);
            Assert(restoreIndex >= 0 && a.ReceivedAll.IndexOf(relays[0]) > restoreIndex && follower.BeltWithdrawal == null,
                "direct replica precedes the original requests and the pointer is retired");
            Pose(a, fresh, 25);
            Pose(a, original, 50);
            Steer(4, ship.Generation);
            Wait(() => SteeringCount() >= 2, "subsequent wheel request");
            PumpAllClients(host, clients, 5);
            Assert(Unfences() == 1 && SteeringCount() == 2 && ship.RealPos.x == 25 && BeltRelays().Length == 3,
                "only active controls, only current pose, no duplicate belt replay");
            host.SyncCurrentDeckFenceStatesToSession(follower);
            Wait(() => Unfences() == 2, "admitted member receives an already open deck without another pose");
            Assert(follower.NextBarrierSeq == nextBarrier && follower.CatchUpQueue.Count == 0,
                "deck snapshots must not allocate or queue new catch-up barriers");
        }
        else
        {
            Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var last), "second offer pending");
            host.Tick(last.SnapshotAtMs + HandoverCoordinator.ScopedPrepareTimeoutMs + 1);
            Wait(() => a.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Detail.Contains("Disconnect and rejoin")),
                "terminal notice");
            a.Send(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, fresh));
            host.Tick(last.SnapshotAtMs + 4 * HandoverCoordinator.ScopedPrepareTimeoutMs);
            PumpAllClients(host, clients, 5);
            Assert(last.ScopedRetired && ship.RealPos.x == 10 && !host.CanPublishScopedVessel(source, ship.BoatIndex) &&
                SteeringCount() == 0 && !a.ReceivedAll.OfType<VesselHandoverFreezeMsg>().Any(f => f.HandoverId > retry.HandoverId),
                "no hidden loop or fallback on a live body");
        }
        a.Net.DisconnectPeer(a.Peer);
        Wait(() => host.PlayingCount == 1, "source disconnect");
        var successor = Prepare(b);
        Grant(b, successor);
        Pose(b, successor, 27);
        Wait(() => ship.RealPos.x == 27, "successor checkpoint");
        Assert(successor.Holder.Session != original.Holder.Session && successor.Transfer != fresh.Transfer,
            "new simulator must obtain its own grant after the source leaves");
    }

    private static void TestScopedDeckLimit(string root)
    {
        var config = new ServerConfig { WorldId = "scoped-deck-boundary", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), new CapturingTransport(), config);
        var vessel = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        void Add(uint id, ItemPlacementKind placement)
        {
            host.Database.Items[id] = new ItemRecord
            {
                ItemId = id, PrefabIndex = 43, VesselId = vessel.VesselId,
                Placement = placement, LocalRot = Quaternion.identity,
            };
        }

        const uint first = 999000;
        for (uint id = first; id < first + VesselManifestDto.MaxItems; id++) Add(id, ItemPlacementKind.VesselDeck);
        var exact = host.BuildVesselManifest(vessel, out bool truncated);
        Assert(!truncated && exact.DeckItems.Length == VesselManifestDto.MaxItems,
            "a full manifest containing every deck row is a valid preparation basis");
        uint tail = first + VesselManifestDto.MaxItems;
        Add(tail, ItemPlacementKind.Container);
        host.BuildVesselManifest(vessel, out truncated);
        Assert(!truncated, "an extra item not placed directly on the deck consumes no deck slots");
        Add(tail, ItemPlacementKind.VesselDeck);
        var overflow = host.BuildVesselManifest(vessel, out truncated);
        Assert(truncated && exact.DeckItems.Select(x => x.ItemId).SequenceEqual(overflow.DeckItems.Select(x => x.ItemId)),
            "appending a deck row leaves an identical transmitted prefix but makes the offer unsafe");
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

    private static void TestSoleLeaderKeepsHealthyBoatWhenParkedBoatTimesOut(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "scoped-sole-leader-isolation", Port = 0, RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = true,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var ownShip = host.Database.Vessels.Values.Single();
        var parked = host.Database.AddStarterVessel(10060, ownShip.RealPos + new Vector3(250f, 0f, 0f));

        var key = ScopedBegin(host, cfg, wire, 91, ownShip.RealPos, ownShip);
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        host.Tick(200);
        host.Tick(2000);

        Assert(host.Sessions.TryGetBySessionId(key.Session, out var skipper), "sole leader session exists");
        var offers = ScopedSent(wire, key.Session, ScopedAuthorityOp.LeasePrepare)
            .Select(e => { ScopedAuthorityWire.TryLease(e, out var l); return l; }).ToList();
        var ownOffer = offers.Single(l => l.Boat == ownShip.BoatIndex);
        Assert(offers.Any(l => l.Boat == parked.BoatIndex), "nearby parked boat was also offered");

        // Skipper prepares and confirms their own healthy ship, while ignoring the broken parked ship.
        ScopedSend(host, key.Session, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, ownOffer));
        Assert(host.CanPublishScopedVessel(skipper, ownShip.BoatIndex), "healthy ship is actively leased");

        Assert(host.Handovers.TryGetActive(parked.BoatIndex, out var blocked), "parked boat handover is pending");
        long afterTimeout = blocked.SnapshotAtMs + HandoverCoordinator.ScopedPrepareTimeoutMs + 100;
        host.Tick(afterTimeout);
        Assert(host.CanPublishScopedVessel(skipper, ownShip.BoatIndex),
            "sole leader must keep simulating their own healthy ship when another boat times out");
        Assert(skipper.ScopedLeaseBackoffUntilMs <= afterTimeout,
            "session-wide leader backoff must not strip the sole leader's other active boats");
        Assert(skipper.IsScopedBoatBackedOff(parked, afterTimeout),
            "the timed-out boat receives a per-boat cooldown");
        Assert(!host.Handovers.HasActiveHandover(parked.BoatIndex),
            "the timed-out boat does not immediately restart handover during cooldown");
    }

    // The host clock is real time. World time only jumps ahead of it when a tick asks for a later moment.
    private static void Advance(WorldServerHost host, long ms) => host.Tick(host.CurrentLogicMsExternal() + ms);

    private static WorldServerHost StartTwoBoatWorld(string root, string id, CapturingTransport wire, out ServerConfig cfg,
        out VesselRecord healthy, out VesselRecord broken)
    {
        var host = StartContinuityWorld(root, id, wire, out cfg);
        host.Tick(50);
        healthy = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        broken = host.Database.AddStarterVessel(10060, new Vector3(40, 0, 10));
        return host;
    }

    // Ticks until the pending preparation of this boat expires. Returns its transfer.
    private static PendingHandover ExpirePreparation(WorldServerHost host, VesselRecord boat, Action eachTick = null)
    {
        for (int i = 0; i < 20 && !(host.Handovers.TryGetActive(boat.BoatIndex, out var p) && p.ScopedOffer.HasValue); i++)
            Advance(host, 250L);
        Assert(host.Handovers.TryGetActive(boat.BoatIndex, out var offered) && offered.ScopedOffer.HasValue, "the boat is offered");
        while (host.Handovers.TryGetActive(boat.BoatIndex, out var current) && ReferenceEquals(current, offered))
        {
            Assert(host.CurrentLogicMsExternal() - offered.SnapshotAtMs <= HandoverCoordinator.ScopedPrepareTimeoutMs + 1000L, "the preparation expires");
            Advance(host, 250L);
            eachTick?.Invoke();
        }
        return offered;
    }

    private static void FailBoat(WorldClientSession session, VesselRecord boat, long until) =>
        session.ScopedBoatFailures[boat.BoatIndex] = new WorldClientSession.ScopedBoatFailure
        {
            Offer = new ScopedLease(session.ScopedJoin, boat.VesselId, boat.BoatIndex, boat.Generation, 1, 1, 1, 0),
            RetryAtMs = until, Unprepared = true,
        };

    private static void TestUnpreparedBoatMovesLeadOnce(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-unprepared-pair", wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos, healthy);
        var sessions = new[] { host.Sessions.ById[90], host.Sessions.ById[91] };
        uint first = sessions[0].NetId, second = sessions[1].NetId;
        uint Leader() => host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId;
        Assert(Leader() == first && host.Handovers.HasActiveHandover(broken.BoatIndex), "the first player leads and prepares the second boat");

        var leaders = new System.Collections.Generic.List<uint> { first };
        int seen = 0, brokenOffers = 0;
        long end = host.CurrentLogicMsExternal() + 240_000L, lastLive = 0;
        while (host.CurrentLogicMsExternal() < end)
        {
            Advance(host, 250L);
            if (Leader() != leaders.Last()) leaders.Add(Leader());
            // Both clients load the healthy boat at once and never manage the other one.
            for (; seen < wire.Sent.Count; seen++)
            {
                if (!(wire.Sent[seen].Msg is BubbleControlEnvelopeMsg e) || e.SubType != (ushort)ScopedAuthorityOp.LeasePrepare ||
                    !ScopedAuthorityWire.TryLease(e, out var offer)) continue;
                if (offer.Boat == broken.BoatIndex) brokenOffers++;
                else ScopedSend(host, wire.Sent[seen].SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, offer));
            }
            if (sessions.Any(s => host.CanPublishScopedVessel(s, healthy.BoatIndex))) lastLive = host.CurrentLogicMsExternal();
            Assert(lastLive == 0 || host.CurrentLogicMsExternal() - lastLive <= 5000L, "the healthy boat stays simulated");
        }
        Assert(leaders.SequenceEqual(new[] { first, second }),
            "the other player gets one chance and then keeps the bubble: " + string.Join(",", leaders));
        Assert(host.CanPublishScopedVessel(sessions[1], healthy.BoatIndex), "the healthy boat is still leased");
        Assert(brokenOffers >= 6, "the leader keeps retrying the unprepared boat: " + brokenOffers);
    }

    private static void TestBackoffKeepsFinalPose(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartContinuityWorld(root, "scoped-backoff-final", wire, out var cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        var holder = host.Sessions.ById[90];
        var next = host.Sessions.ById[91];
        FailBoat(next, ship, long.MaxValue);
        FailBoat(holder, ship, long.MaxValue);
        holder.ScopedLeaseBackoffUntilMs = long.MaxValue;
        for (int i = 0; i < 8 && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId != next.NetId; i++) Advance(host, 250L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == next.NetId, "the other player leads now");
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var transfer) && transfer.OldLeaderNetId == holder.NetId &&
            wire.Sent.Any(p => p.SessionId == 90 && p.Msg is VesselHandoverFreezeMsg f && f.HandoverId == transfer.HandoverId),
            "the previous simulator must be asked for the live boat's last pose");
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = transfer.HandoverId, NewEpoch = transfer.NewEpoch,
            BoatIndex = ship.BoatIndex, Generation = ship.Generation, Tick = 20000, RealPos = new Vector3(33, 0, 10), Rot = Quaternion.identity });
        AcquireScopedLease(host, wire, 91, ship.BoatIndex);
        Assert(ship.RealPos.x == 33, "the last pose is kept");
        Assert(holder.ScopedBoatFailures.Count == 0 && next.ScopedBoatFailures.Count == 0, "a granted boat has no failures left for anyone");
    }

    private static void TestUnpreparedBoatIgnoresUnfitLeader(string root, string state)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-unfit-" + state, wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos, healthy);
        var leader = host.Sessions.ById[90];
        var other = host.Sessions.ById[91];
        leader.AdminBodyFlightReceiver = true; // Otherwise the election cancels a yield nobody can take over.
        if (state == "relocating") other.AdminDeckTravelFence = true;
        else if (state == "yielding") other.AdminBodyYieldUntil = long.MaxValue;
        else
            for (int i = 0; i < 2; i++) // Then silent: heartbeat loss.
            {
                Advance(host, 1000L);
                ScopedSend(host, 91, new TimeSyncMsg { ClientSendTick = host.CurrentLogicMsExternal() }, PeerExt.InteractiveChannel);
            }
        ExpirePreparation(host, broken);
        Assert(state != "degraded" || other.DegradedHost, "the other player is really degraded");
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == leader.NetId &&
            leader.ScopedLeaseBackoffUntilMs == 0 && host.CanPublishScopedVessel(leader, healthy.BoatIndex),
            "a " + state + " player is no alternative, so the leader keeps the healthy boat");
        Assert(leader.IsScopedBoatBackedOff(broken, host.CurrentLogicMsExternal()), "only the unprepared boat waits");
    }

    private static void TestWaitingBoatExpectsNoCheckpoint(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-waiting-preview", wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        var lease = AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        var leader = host.Sessions.ById[90];
        ExpirePreparation(host, broken);
        void Second(bool checkpoint, bool preview)
        {
            Advance(host, 1000L);
            ScopedSend(host, 90, new TimeSyncMsg { ClientSendTick = host.CurrentLogicMsExternal() }, PeerExt.InteractiveChannel);
            if (checkpoint)
                ScopedSend(host, 90, new BubbleCheckpointMsg { BubbleId = lease.Bubble, BubbleEpoch = lease.Epoch, Tick = host.CurrentLogicMsExternal(),
                    Vessels = new[] { new VesselCheckpointDto { VesselId = healthy.VesselId, BoatIndex = healthy.BoatIndex,
                        Generation = healthy.Generation, RealPos = healthy.RealPos, Rot = Quaternion.identity } } },
                    PeerExt.BulkStateChannel, new[] { new ScopedPoseStamp(lease) });
            if (preview)
                ScopedSend(host, 90, ShipyardPreviewWire.Encode(lease.Bubble, lease.Epoch, healthy.BoatIndex), PeerExt.InteractiveChannel);
        }
        long applied = leader.BubbleCheckpointsApplied;
        for (int i = 0; i < 3; i++) Second(checkpoint: true, preview: false);
        Assert(leader.BubbleCheckpointsApplied == applied + 3, "the checkpoint cadence is established");
        for (int i = 0; i < 12; i++)
        {
            Second(checkpoint: false, preview: true);
            Advance(host, 250L);
            Assert(leader.IsScopedBoatBackedOff(broken, host.CurrentLogicMsExternal()) && !host.Handovers.HasActiveHandover(broken.BoatIndex),
                "the second boat still waits");
            Assert(!leader.DegradedHost, "nobody can send checkpoints for a boat without a lease, second " + i);
        }
        // Without the preview the healthy boat is expected again.
        ScopedSend(host, 90, ShipyardPreviewWire.Encode(lease.Bubble, lease.Epoch, 0), PeerExt.InteractiveChannel);
        for (int i = 0; i < 8; i++) Second(checkpoint: false, preview: false);
        Assert(leader.DegradedHost, "a silent leader of a leased boat is still detected");
    }

    private static void TestUnpreparedBoatKeepsPendingTransfer(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartContinuityWorld(root, "scoped-pending-pair", wire, out var cfg);
        host.Tick(50);
        var broken = host.Database.AddStarterVessel(10060, new Vector3(40, 0, 10));
        JoinScopedWorld(host, cfg, wire, 90, broken.RealPos, broken);
        var leader = host.Sessions.ById[90];
        for (int i = 0; i < 32; i++) Advance(host, 250L);
        var arriving = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        Advance(host, 300L);
        Assert(host.Handovers.TryGetActive(arriving.BoatIndex, out var pending), "the second boat is being prepared");
        ExpirePreparation(host, broken);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == leader.NetId &&
            host.Handovers.TryGetActive(arriving.BoatIndex, out var still) && ReferenceEquals(still, pending),
            "the unexpired transfer to the same leader survives the other boat's timeout");
        AcquireScopedLease(host, wire, 90, arriving.BoatIndex);
    }

    private static void TestRefitClearsBoatBackoff(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-refit-backoff", wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        ExpirePreparation(host, broken);
        Advance(host, 1000L);
        Assert(!host.Handovers.HasActiveHandover(broken.BoatIndex), "the boat waits");
        broken.Generation++;
        Advance(host, 300L);
        Assert(host.Handovers.HasActiveHandover(broken.BoatIndex), "the new hull was never offered, so it does not wait");
        var lease = AcquireScopedLease(host, wire, 90, broken.BoatIndex);
        Assert(lease.Generation == broken.Generation && host.CanPublishScopedVessel(host.Sessions.ById[90], healthy.BoatIndex),
            "the refitted boat is simulated together with the first one");
    }

    private static void TestLateReadyReopensBoat(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-late-ready", wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        var leader = host.Sessions.ById[90];
        var late = ExpirePreparation(host, broken).ScopedOffer.Value;
        var foreign = new ScopedLease(late.Holder, late.Vessel, late.Boat, late.Generation, late.Bubble, late.Epoch,
            late.Transfer + 100, late.SampleTick);
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, foreign));
        Assert(leader.IsScopedBoatBackedOff(broken, host.CurrentLogicMsExternal()) && !host.Handovers.HasActiveHandover(broken.BoatIndex),
            "a Ready of another transfer proves nothing");
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, late));
        Assert(!host.CanPublishScopedVessel(leader, broken.BoatIndex), "the expired transfer itself is never granted");
        Assert(!leader.IsScopedBoatBackedOff(broken, host.CurrentLogicMsExternal()) &&
            host.Handovers.TryGetActive(broken.BoatIndex, out var again) && again.HandoverId != late.Transfer,
            "the client can load the boat after all, so it is offered again at once");
        Advance(host, 250L);
        var lease = AcquireScopedLease(host, wire, 90, broken.BoatIndex);
        Assert(lease.Transfer != late.Transfer && host.CanPublishScopedVessel(leader, healthy.BoatIndex), "both boats are simulated");
    }

    private static void TestYieldedLeaderRecoversOnSuccessorDisconnect(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-yield-disconnect", wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos, healthy);
        var first = host.Sessions.ById[90];
        var second = host.Sessions.ById[91];

        ExpirePreparation(host, broken);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == second.NetId,
            "second player takes over after first fails broken boat");

        // Second disconnects right away (well inside the 30s per-boat backoff window).
        Advance(host, 1000L);
        host.OnPeerDisconnected(91u, "disconnect");
        Advance(host, 250L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == first.NetId,
            "first player immediately leads again when successor disconnects instead of freezing the bubble for 30s");
        Assert(first.IsScopedBoatBackedOff(broken, host.CurrentLogicMsExternal()) &&
            !host.Handovers.HasActiveHandover(broken.BoatIndex),
            "broken boat still respects the first player's 30s per-boat cooldown");
        Assert(host.Handovers.TryGetActive(healthy.BoatIndex, out var returning) &&
            returning.OldLeaderNetId == first.NetId, "returning live captain is asked for a fresh Final");
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = returning.HandoverId, NewEpoch = returning.NewEpoch,
            BoatIndex = healthy.BoatIndex, Generation = healthy.Generation, Tick = 19999,
            RealPos = new Vector3(32, 0, 10), Rot = Quaternion.identity });
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        Assert(host.CanPublishScopedVessel(first, healthy.BoatIndex) && healthy.RealPos.x == 32,
            "healthy boat resumes immediately at its actual position under the returning sole leader");
    }

    private static void TestThreePlayerUnpreparedBoatReachesThirdCandidate(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-three-player-unprepared", wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos, healthy);
        var first = host.Sessions.ById[90];
        var second = host.Sessions.ById[91];

        // First fails broken boat and yields to second.
        ExpirePreparation(host, broken);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == second.NetId, "second takes over from first");
        // Second also fails broken boat while only first and second are present (keeps bubble).
        ExpirePreparation(host, broken);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == second.NetId, "second keeps bubble when first already failed");

        // Wait past first's 30s cooldown, then a fresh third player joins with worse ping than first.
        Advance(host, 31_000L);
        JoinScopedWorld(host, cfg, wire, 92, healthy.RealPos, healthy);
        var third = host.Sessions.ById[92];
        third.PingMs = 150;
        first.PingMs = 10;

        // Second fails broken boat again; handoff must go to third (who never failed broken), not back to first.
        ExpirePreparation(host, broken);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == third.NetId,
            "third player must receive the handoff instead of bouncing back to first who already failed the hull");
    }

    private static void TestRecoveredPlayerRetakesBoat(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartContinuityWorld(root, "scoped-recovered-retake", wire, out var cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(10060, new Vector3(40, 0, 10));
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        var first = host.Sessions.ById[90];
        var second = host.Sessions.ById[91];
        uint Leader() => host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId;

        // The first player misses one preparation. Yielding drops its offer, so no late Ready can ever clear the failure.
        ExpirePreparation(host, ship);
        Assert(Leader() == second.NetId, "the second player gets the only boat");
        // The second player can never load the hull. The first one is healthy again.
        int seen = wire.Sent.Count;
        long started = host.CurrentLogicMsExternal(), firstBackAt = 0;
        while (!host.CanPublishScopedVessel(first, ship.BoatIndex) && host.CurrentLogicMsExternal() - started < 240_000L)
        {
            Advance(host, 250L);
            if (firstBackAt == 0 && Leader() == first.NetId) firstBackAt = host.CurrentLogicMsExternal();
            for (; seen < wire.Sent.Count; seen++)
                if (wire.Sent[seen].SessionId == 90 && wire.Sent[seen].Msg is BubbleControlEnvelopeMsg e &&
                    e.SubType == (ushort)ScopedAuthorityOp.LeasePrepare && ScopedAuthorityWire.TryLease(e, out var offer))
                    ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, offer));
        }
        Assert(host.CanPublishScopedVessel(first, ship.BoatIndex),
            "one missed preparation must not lock a healthy player out while the leader keeps failing the only boat");
        Assert(firstBackAt - started >= 15_000L, "the second player still gets its whole preparation time");
        Assert(first.ScopedBoatFailures.Count == 0 && second.ScopedBoatFailures.Count == 0, "the grant clears every failure");
    }

    private static void TestPrepareTimeoutBackoffAndDiagnostics(string root)
    {
        var wire = new CapturingTransport();
        string diagFile = Path.Combine(root, "scoped-backoff-diag", "diagnostics.jsonl");
        var logs = new System.Collections.Generic.List<string>();
        using var host = StartTwoBoatWorld(root, "scoped-backoff-diag", wire, out var cfg, out var healthy, out var broken);
        host.Diagnostics = new WorldEventHistory(diagFile, null);
        host.LogSink = msg => logs.Add(msg);
        try
        {
            JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
            AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
            var leader = host.Sessions.ById[90];

            // Attempt 1 -> 30s backoff, logged once.
            // A spoofed LeaseReady from another session must not pollute candidate diagnostics.
            JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos + new Vector3(5000f, 0f, 0f), null);
            Assert(host.Handovers.TryGetActive(broken.BoatIndex, out var active1) && active1.ScopedOffer.HasValue, "attempt 1 active offer");
            var spoof = active1.ScopedOffer.Value;
            ScopedSend(host, 91, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, spoof));
            var firstOffer = ExpirePreparation(host, broken);
            Assert(!firstOffer.AnyReadyReceived && string.IsNullOrEmpty(firstOffer.LastReadyReject),
                "spoofed LeaseReady from another session must not pollute candidate diagnostics");
            Assert(leader.TryGetScopedBoatFailure(broken, out var f1) && f1.ConsecutiveTimeouts == 1, "attempt 1 recorded");
            long b1 = f1.RetryAtMs - host.CurrentLogicMsExternal();
            Assert(b1 >= 29_000L && b1 <= 31_000L, "first backoff is 30s, got " + b1);
            int timeoutLogs1 = logs.Count(l => l.Contains("Scoped vessel preparation timed out for boat #" + broken.BoatIndex));
            Assert(timeoutLogs1 == 1, "first timeout is logged once, got " + timeoutLogs1);

            // Attempt 2 -> 60s backoff, suppressed in logs within 5-minute window.
            Advance(host, 30_500L);
            var secondOffer = ExpirePreparation(host, broken);
            Assert(leader.TryGetScopedBoatFailure(broken, out var f2) && f2.ConsecutiveTimeouts == 2, "attempt 2 recorded");
            long b2 = f2.RetryAtMs - host.CurrentLogicMsExternal();
            Assert(b2 >= 59_000L && b2 <= 61_000L, "second backoff is 60s, got " + b2);
            int timeoutLogs2 = logs.Count(l => l.Contains("Scoped vessel preparation timed out for boat #" + broken.BoatIndex));
            Assert(timeoutLogs2 == 1 && f2.SuppressedLogCount == 1, "second timeout is suppressed in log");

            // Attempt 3 -> 120s backoff, still suppressed (<300s since first log).
            Advance(host, 60_500L);
            var thirdOffer = ExpirePreparation(host, broken);
            Assert(leader.TryGetScopedBoatFailure(broken, out var f3) && f3.ConsecutiveTimeouts == 3, "attempt 3 recorded");
            long b3 = f3.RetryAtMs - host.CurrentLogicMsExternal();
            Assert(b3 >= 119_000L && b3 <= 121_000L, "third backoff is 120s, got " + b3);
            Assert(f3.SuppressedLogCount == 2, "third timeout still suppressed within 5-minute window");

            // Attempt 4 -> 240s backoff, still suppressed (~225s since first log).
            Advance(host, 120_500L);
            var fourthOffer = ExpirePreparation(host, broken);
            Assert(leader.TryGetScopedBoatFailure(broken, out var f4) && f4.ConsecutiveTimeouts == 4, "attempt 4 recorded");
            long b4 = f4.RetryAtMs - host.CurrentLogicMsExternal();
            Assert(b4 >= 239_000L && b4 <= 241_000L, "fourth backoff is 240s, got " + b4);

            // Attempt 5 -> capped at 300s backoff, >= 300s elapsed since first log -> logs again with suppressed count.
            Advance(host, 240_500L);
            var fifthOffer = ExpirePreparation(host, broken);
            Assert(leader.TryGetScopedBoatFailure(broken, out var f5) && f5.ConsecutiveTimeouts == 5, "attempt 5 recorded");
            long b5 = f5.RetryAtMs - host.CurrentLogicMsExternal();
            Assert(b5 >= 299_000L && b5 <= 301_000L, "fifth backoff is capped at 300s, got " + b5);
            Assert(host.CanPublishScopedVessel(leader, healthy.BoatIndex), "healthy boat stays actively leased throughout");
            int timeoutLogs5 = logs.Count(l => l.Contains("Scoped vessel preparation timed out for boat #" + broken.BoatIndex));
            Assert(timeoutLogs5 == 2 && logs.Any(l => l.Contains("suppressed=3")),
                "5-minute repeat interval un-suppresses timeout log with suppressed=3, got count=" + timeoutLogs5);

            // Exact late Ready clears backoff and resets consecutive counter.
            Assert(fifthOffer.ScopedOffer.HasValue, "fifth offer carries scoped lease");
            ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, fifthOffer.ScopedOffer.Value));
            Assert(leader.TryGetScopedBoatFailure(broken, out var cleared) && !cleared.Unprepared && cleared.ConsecutiveTimeouts == 0,
                "exact late Ready resets consecutive timeouts and clears unprepared state");

            host.TickDiagnostics(host.ClockMs + 6000L);
            var rows = HistoryRows(diagFile).Where(r => SimpleJson.GetString(r, "kind", "") == "boat_prepare_timeout").ToArray();
            Assert(rows.Length == 2, "diagnostics recorded first and un-suppressed 5-minute rows: " + rows.Length);
            Assert(SimpleJson.GetString(rows[0], "dispatch", "") == "sent" &&
                Convert.ToInt32(rows[0]["attempts"]) == 1 &&
                Convert.ToInt32(rows[0]["backoffSec"]) == 30 &&
                Convert.ToUInt32(rows[0]["transfer"]) == firstOffer.HandoverId,
                "first diagnostics row carries dispatch status, transfer, attempts and backoff");
            Assert(Convert.ToInt32(rows[1]["attempts"]) == 5 &&
                Convert.ToInt32(rows[1]["backoffSec"]) == 300 &&
                Convert.ToInt32(rows[1]["suppressed"]) == 3,
                "second diagnostics row carries capped backoffSec=300 and suppressed=3");
        }
        finally { host.Dispose(); }
    }
}
