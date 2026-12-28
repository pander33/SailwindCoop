using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestBubbleEpochFollowsLeader()
    {
        var clusterer = new BubbleClusterer();
        ClusterPlayerInput Player(uint id) => new ClusterPlayerInput { NetId = id, PlayerId = Guid.NewGuid(), RttP95Ms = 20 };
        ClusterVesselInput Boat(ushort index, float x) =>
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = index, RealPos = new Vector3(x, 0, 0) };
        var a = Player(2);
        var b = Player(3);
        var home = Boat(1, 0);
        var visitor = Boat(2, 5000);
        long now = 0;
        ClusterStepResult Step(params ClusterPlayerInput[] players) => clusterer.Step(now += 250, players, new[] { home, visitor });

        var alone = Step(a).Bubbles.Single();
        uint epoch = alone.BubbleEpoch, boats = alone.BoatSetRevision;
        Assert(alone.LeaderNetId == 2, "the first player leads");

        var joined = Step(a, b);
        Assert(joined.Transitions.Single().Reason == BubbleAssignReason.MemberChange &&
            joined.Transitions[0].MemberNetIds.SequenceEqual(new[] { 2u, 3u }), "a join is still announced to the whole bubble");
        Assert(joined.Transitions[0].BubbleEpoch == epoch && joined.Bubbles.Single().BubbleEpoch == epoch &&
            joined.Bubbles[0].BoatSetRevision == boats, "a join keeps the authority epoch and the boat list");

        visitor.RealPos = Vector3.zero;
        var entered = Step(a, b);
        Assert(entered.Transitions.Single().SimulatedBoatIndices.SequenceEqual(new ushort[] { 1, 2 }), "the entering boat is announced");
        Assert(entered.Bubbles.Single().BubbleEpoch == epoch, "an entering boat keeps the authority epoch");
        uint withVisitor = entered.Bubbles[0].BoatSetRevision;
        Assert(withVisitor != boats, "an entering boat changes the boat list revision");

        var left = Step(a);
        Assert(left.Transitions.Count == 1 && left.Bubbles.Single().BubbleEpoch == epoch &&
            left.Bubbles[0].BoatSetRevision == withVisitor, "a departing member keeps the authority epoch");
        Assert(Step(a).Transitions.Count == 0, "an unchanged bubble announces nothing");

        a.DegradedHost = true;
        var failover = Step(a, b);
        Assert(failover.Bubbles.Single().LeaderNetId == 3 && failover.Bubbles[0].BubbleEpoch == epoch + 1,
            "a new leader starts a new authority epoch");
        Assert(failover.Bubbles[0].BoatSetRevision == withVisitor, "a new leader does not change the boat list");
    }

    private static void TestNewcomerDoesNotTakeLead()
    {
        long hold = BubbleClusterer.LeaderChallengeHoldMs;
        Guid crew = Guid.NewGuid();
        // Three of the newcomer's boats are worth 75 points, more than the sticky bonus.
        var boats = Enumerable.Range(1, 3).Select(i => new ClusterVesselInput
            { VesselId = Guid.NewGuid(), BoatIndex = (ushort)i, OwnerCrewId = crew }).ToArray();
        uint LeadAfterHold(float incumbentRtt, float newcomerRtt)
        {
            var clusterer = new BubbleClusterer();
            var incumbent = new ClusterPlayerInput { NetId = 2, PlayerId = Guid.NewGuid(), RttP95Ms = incumbentRtt };
            var newcomer = new ClusterPlayerInput { NetId = 3, PlayerId = Guid.NewGuid(), RttP95Ms = newcomerRtt, CrewId = crew };
            uint Lead(long now, params ClusterPlayerInput[] players) => clusterer.Step(now, players, boats).Bubbles.Single().LeaderNetId;
            Assert(Lead(0, incumbent) == 2, "the first player leads");
            Assert(Lead(1000, incumbent, newcomer) == 2 && Lead(1000 + hold - 250, incumbent, newcomer) == 2,
                "nobody takes a present leader's role before the hold ends");
            return Lead(1000 + hold, incumbent, newcomer);
        }

        Assert(LeadAfterHold(120, 5) == 2, "a player with a working link keeps the role against a faster newcomer with three boats");
        Assert(LeadAfterHold(299, 5) == 2, "a link just above the poor threshold still keeps the role");
        Assert(LeadAfterHold(400, 350) == 2, "a slightly better link is not worth a transfer");
        Assert(LeadAfterHold(400, 20) == 3, "a leader with a poor link gives way to a clearly better one");
        Assert(LeadAfterHold(400, float.NaN) == 2, "non-finite challenger telemetry cannot replace a leader");

        // Shipyard preview protects both sides from score-only replacement even when the leader's link is poor.
        Assert(LeaderElection.SelectChallenger(new[]
        {
            new LeaderCandidate { NetId = 2, RttP95Ms = 450, IsCurrentLeader = true, InShipyardPreview = true },
            new LeaderCandidate { NetId = 3, RttP95Ms = 15 },
        }, 2u) == 0u, "a leader in shipyard preview is not challenged on link score");
        Assert(LeaderElection.SelectChallenger(new[]
        {
            new LeaderCandidate { NetId = 2, RttP95Ms = 450, IsCurrentLeader = true },
            new LeaderCandidate { NetId = 3, RttP95Ms = 15, InShipyardPreview = true },
        }, 2u) == 0u, "a challenger in shipyard preview is not pulled into leadership");
    }

    // Everything the bubble tests need from one scoped world: a leader who holds the hull's lease.
    private static ScopedLease AcquireScopedLease(WorldServerHost host, CapturingTransport wire, uint sid, ushort boat)
    {
        bool Match(BubbleControlEnvelopeMsg e) => ScopedAuthorityWire.TryLease(e, out var l) && l.Boat == boat;
        for (int i = 0; i < 12 && !ScopedSent(wire, sid, ScopedAuthorityOp.LeasePrepare).Any(Match); i++) host.Tick(host.ClockMs + 250L);
        ScopedAuthorityWire.TryLease(ScopedSent(wire, sid, ScopedAuthorityOp.LeasePrepare).Last(Match), out var lease);
        ScopedSend(host, sid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(host.Sessions.ById[sid], boat), "session " + sid + " owns boat " + boat);
        return lease;
    }

    private static ScopedJoinKey JoinScopedWorld(WorldServerHost host, ServerConfig cfg, CapturingTransport wire, uint sid,
        Vector3 pos, VesselRecord ship = null)
    {
        var key = ScopedBegin(host, cfg, wire, sid, pos, ship);
        ScopedSceneReady(host, key);
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
        Assert(host.Sessions.ById[sid].Stage == PeerJoinStage.Playing, "session " + sid + " plays");
        return key;
    }

    private static WorldServerHost StartContinuityWorld(string root, string id, CapturingTransport wire, out ServerConfig cfg)
    {
        cfg = new ServerConfig { WorldId = id, Port = 0, RequireScopedAuthorityV1 = true, CheckpointIntervalSeconds = 3600 };
        var host = new WorldServerHost(Path.Combine(root, id), wire, cfg);
        host.Database.Vessels.Clear();
        return host;
    }

    private static void TestJoinKeepsScopedLease(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartContinuityWorld(root, "leader-continuity-join", wire, out var cfg);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        var lease = AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        int Freezes() => wire.Sent.Count(p => p.Msg is VesselHandoverFreezeMsg);
        int Prepares() => ScopedSent(wire, 90, ScopedAuthorityOp.LeasePrepare).Length;
        int freezes = Freezes(), prepares = Prepares();

        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single();
        Assert(bubble.MemberNetIds.Count == 2 && bubble.LeaderNetId == host.Sessions.ById[90].NetId, "both share the first player's bubble");
        Assert(Freezes() == freezes && Prepares() == prepares && !host.Handovers.HasActiveHandover(ship.BoatIndex),
            "a join must not freeze or hand over the leader's hull");
        var roster = wire.Sent.Where(p => p.SessionId == 90).Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();
        Assert(roster.MemberNetIds.Length == 2 && roster.BubbleEpoch == lease.Epoch && roster.PendingHandoverBoatIndices.Length == 0,
            "the leader learns the new member under its current lease");

        void Pose(int x) => ScopedSend(host, 90, new BubbleCheckpointMsg
        {
            BubbleId = lease.Bubble, BubbleEpoch = lease.Epoch, Tick = 30000L + x,
            Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex,
                Generation = ship.Generation, RealPos = new Vector3(x, 0, 10), Rot = Quaternion.identity } },
        }, PeerExt.BulkStateChannel, new[] { new ScopedPoseStamp(lease) });
        Pose(14);
        Assert(ship.RealPos.x == 14, "the original lease still publishes after the join");

        host.OnPeerDisconnected(91, "guest left");
        host.Tick(host.ClockMs + 500L);
        Pose(18);
        Assert(ship.RealPos.x == 18 && Freezes() == freezes && Prepares() == prepares, "a departure does not interrupt the leader either");
    }

    private static void TestEnteringBoatHandsOverAlone(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartContinuityWorld(root, "leader-continuity-boat", wire, out var cfg);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var visitor = host.Database.AddStarterVessel(102, new Vector3(9000, 0, 10));
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        var lease = AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        int freezes = wire.Sent.Count(p => p.Msg is VesselHandoverFreezeMsg);
        int Prepares(ushort boat) => ScopedSent(wire, 90, ScopedAuthorityOp.LeasePrepare)
            .Count(e => ScopedAuthorityWire.TryLease(e, out var l) && l.Boat == boat);
        int prepares = Prepares(ship.BoatIndex);

        visitor.RealPos = new Vector3(40, 0, 10);
        host.StepClustering(host.ClockMs + 500L, forceRun: true);
        var entered = AcquireScopedLease(host, wire, 90, visitor.BoatIndex);
        Assert(entered.Epoch == lease.Epoch && entered.Transfer != lease.Transfer, "the entering hull gets its own transfer on the same route");
        Assert(wire.Sent.Count(p => p.Msg is VesselHandoverFreezeMsg) == freezes && Prepares(ship.BoatIndex) == prepares &&
            host.CanPublishScopedVessel(host.Sessions.ById[90], ship.BoatIndex), "the hull already simulated here is left alone");

        // Leave and come back on the same epoch: the first visit's grant must not count for the second.
        visitor.RealPos = new Vector3(9000, 0, 10);
        host.StepClustering(host.ClockMs + 20000L, forceRun: true);
        host.StepClustering(host.ClockMs + 40000L, forceRun: true);
        Assert(!host.CanPublishScopedVessel(host.Sessions.ById[90], visitor.BoatIndex), "a hull that left has no writer here");
        visitor.RealPos = new Vector3(40, 0, 10);
        host.StepClustering(host.ClockMs + 41000L, forceRun: true);
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, entered));
        Assert(!host.CanPublishScopedVessel(host.Sessions.ById[90], visitor.BoatIndex), "the old grant is refused after a return");
    }

    private static void TestJoinFenceFollowsBoats(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartContinuityWorld(root, "leader-continuity-fence", wire, out var cfg);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var visitor = host.Database.AddStarterVessel(102, new Vector3(9000, 0, 10));
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);

        JoinScopedWorld(host, cfg, wire, 92, ship.RealPos, ship);
        var steady = ScopedBegin(host, cfg, wire, 91, ship.RealPos, ship);
        ScopedSceneReady(host, steady);
        var steadyFence = ScopedFence(wire, steady);
        host.OnPeerDisconnected(92, "another guest left");
        host.StepClustering(host.ClockMs + 250L, forceRun: true);
        ScopedSend(host, 91, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, steadyFence));
        Assert(ScopedSent(wire, 91, ScopedAuthorityOp.Resnapshot).Length == 0 && host.Sessions.ById[91].Stage == PeerJoinStage.Playing,
            "another player's departure does not restart a loading guest");

        var moved = ScopedBegin(host, cfg, wire, 93, ship.RealPos, ship);
        ScopedSceneReady(host, moved);
        var movedFence = ScopedFence(wire, moved);
        visitor.RealPos = new Vector3(40, 0, 10);
        host.StepClustering(host.ClockMs + 500L, forceRun: true);
        ScopedSend(host, 93, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, movedFence));
        Assert(ScopedSent(wire, 93, ScopedAuthorityOp.Resnapshot).Length == 1 && host.Sessions.ById[93].Stage != PeerJoinStage.Playing,
            "a boat that entered during the load still needs a fresh snapshot");
    }

    // Moves a live leader onto a fresh bubble ID and strictly higher epoch without letting another player take
    // over in between, so tests of real route turnover can exercise same-leader self-freeze directly.
    private static void ForceSameLeaderNewRoute(WorldServerHost host, WorldClientSession leader)
    {
        uint oldBubbleId = leader.Routing.BubbleId;
        var oldBubble = host.Clusterer.CurrentBubbles[oldBubbleId];
        uint oldEpoch = oldBubble.BubbleEpoch;
        int count = oldBubble.MemberNetIds.Count + oldBubble.SimulatedBoatIndices.Count + 1;
        long now = host.CurrentLogicMsExternal();
        var dummies = new WorldClientSession[count];
        uint baseId = 990_000u;
        while (host.SessionsByIdInternal.ContainsKey(baseId) || host.SessionsByNetIdInternal.ContainsKey(baseId))
            baseId += 100u;
        var farPos = leader.Routing.RealPos + new Vector3(15000f, 0f, 0f);
        for (int i = 0; i < count; i++)
        {
            uint id = baseId + (uint)i;
            var dummy = new WorldClientSession
            {
                SessionId = id,
                NetId = id,
                PlayerId = Guid.NewGuid(),
                PlayerName = "route-mover-" + i,
                Stage = PeerJoinStage.Playing,
                AwaitingPanelLanding = true,
            };
            dummy.Routing.RealPos = farPos;
            dummies[i] = dummy;
            host.SessionsByIdInternal[id] = dummy;
            host.SessionsByNetIdInternal[id] = dummy;
        }
        host.StepClustering(now, forceRun: true);
        uint dummyBubbleId = dummies[0].Routing.BubbleId;
        Assert(dummyBubbleId != 0u && dummyBubbleId != oldBubbleId, "route mover forms a distinct bubble");
        host.Clusterer.CurrentBubbles[dummyBubbleId].BubbleEpoch = Math.Max(1u, oldEpoch);
        for (int i = 0; i < count; i++) dummies[i].Routing.RealPos = leader.Routing.RealPos;
        host.StepClustering(now, forceRun: true);
        for (int i = 0; i < count; i++)
        {
            host.SessionsByIdInternal.Remove(dummies[i].SessionId);
            host.SessionsByNetIdInternal.Remove(dummies[i].NetId);
        }
        host.StepClustering(now, forceRun: true);
        Assert(leader.Routing.BubbleId == dummyBubbleId && leader.Routing.BubbleEpoch > oldEpoch &&
            leader.Routing.IsBubbleLeader, "leader moved onto a fresh route and epoch");
    }

    private static void TestLampBaselineSkipsMemberChangeButFollowsBoatEntry(string root)
    {
        const string worldId = "leader-continuity-lamp-boats";
        string world = Path.Combine(root, worldId);
        var features = DurableWorldFeatures.NativeLampSocketsV1;
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(features);
            seed.EnsureTemplate();
            var db = WorldDatabase.CreateDefault(worldId);
            db.InitializeDurableCommandWorld(features);
            seed.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        var cfg = new ServerConfig { WorldId = worldId, RequireScopedAuthorityV1 = true, DurableCommandWorld = true, Port = 0 };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg, prelockedCheckpoints: null, qualifyNativeLampLayoutForTests: true);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(10, new Vector3(20, 0, 20));
        var visitor = host.Database.AddStarterVessel(11, new Vector3(9000, 0, 20));
        var visitor2 = host.Database.AddStarterVessel(12, new Vector3(9500, 0, 20));
        var visitor3 = host.Database.AddStarterVessel(13, new Vector3(9800, 0, 20));
        var visitorHook = new ItemRecord
        {
            ItemId = 5001, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck,
            Nailed = true, VesselId = visitor.VesselId, LocalPos = Vector3.zero,
        };
        var visitorLamp = new ItemRecord
        {
            ItemId = 5002, PrefabIndex = 110, Placement = ItemPlacementKind.Fixture,
            VesselId = visitor.VesselId, ParentItemId = visitorHook.ItemId, NativeSocket = NativeSocketKind.VanillaLamp,
            ItemRevision = 2, LifecycleRevision = 2, LocalPos = Vector3.zero,
        };
        host.Database.Items[visitorHook.ItemId] = visitorHook;
        host.Database.Items[visitorLamp.ItemId] = visitorLamp;

        var ackedLampCount = new Dictionary<uint, int>();
        BubbleControlEnvelopeMsg[] AllLampDeliveries(uint sid)
        {
            var peer = host.Sessions.ById[sid];
            return wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Where(e => NativeLampSocketWire.TryDelivery(e, true, peer.ScopedJoin, peer.Routing.BubbleId,
                    peer.Routing.BubbleEpoch, out _, out _, out _, out _)).ToArray();
        }
        void AckNextLamp(uint sid)
        {
            var peer = host.Sessions.ById[sid];
            var all = AllLampDeliveries(sid);
            ackedLampCount.TryGetValue(sid, out int done);
            Assert(done < all.Length, "expected an unacknowledged lamp baseline for session " + sid);
            NativeLampSocketWire.TryDelivery(all[done], true, peer.ScopedJoin, peer.Routing.BubbleId,
                peer.Routing.BubbleEpoch, out ulong cut, out _, out _, out _);
            ackedLampCount[sid] = done + 1;
            ScopedSend(host, sid, NativeLampSocketWire.BaselineApplied(peer.ScopedJoin,
                peer.Routing.BubbleId, peer.Routing.BubbleEpoch, cut), PeerExt.InteractiveChannel);
        }
        void AckAllPendingLamps(uint sid)
        {
            ackedLampCount.TryGetValue(sid, out int done);
            int total = AllLampDeliveries(sid).Length;
            while (done < total) { AckNextLamp(sid); done++; }
        }

        ScopedJoinKey JoinLampPeer(uint sid)
        {
            ScopedHello(host, cfg, wire, sid, IdentityCrypto.GenerateIdentity(),
                ScopedTestFeatures | HelloExtClientFeatures.NativeLampSocketsV1, requiresScope: true);
            var id = host.Sessions.ById[sid].PlayerId;
            host.Database.Players[id].SupportKind = SupportAnchorKind.Shore;
            host.Database.Players[id].SupportPos = ship.RealPos;
            ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var key), "join begin");
            ScopedSend(host, sid, NativeLampSocketWire.Mode(key, confirmed: true), PeerExt.InteractiveChannel);
            ScopedSceneReady(host, key);
            var fence = ScopedFence(wire, key);
            AckAllPendingLamps(sid);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            return key;
        }

        int LampSnapshots(uint sid) => AllLampDeliveries(sid).Length;

        JoinLampPeer(90);
        host.Tick(100);
        var shipOffer = ScopedSent(wire, 90, ScopedAuthorityOp.LeasePrepare)
            .Last(e => ScopedAuthorityWire.TryLease(e, out var l) && l.Boat == ship.BoatIndex);
        Assert(ScopedAuthorityWire.TryLease(shipOffer, out var shipLease), "ship lease offer");
        AckAllPendingLamps(90);
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, shipLease));
        var leader = host.Sessions.ById[90];
        Assert(host.CanPublishScopedVessel(leader, ship.BoatIndex), "leader owns ship");

        int leaderBaselinesBeforeJoin = LampSnapshots(90);
        JoinLampPeer(91);
        host.Tick(350);
        Assert(LampSnapshots(90) == leaderBaselinesBeforeJoin && host.CanPublishScopedVessel(leader, ship.BoatIndex),
            "follower join does not resend lamp baseline to the existing leader");

        // Now visitor boat enters at the exact same (bubble, epoch, LastOperationId).
        ulong cutBeforeEntry = host.Database.LastOperationId;
        visitor.RealPos = new Vector3(40, 0, 20);
        host.StepClustering(host.ClockMs + 500L, forceRun: true);
        host.Tick(host.ClockMs + 750L);
        Assert(host.Database.LastOperationId == cutBeforeEntry && leader.Routing.BubbleEpoch == shipLease.Epoch,
            "boat entry kept both the authority epoch and the WAL cut");
        Assert(LampSnapshots(90) > leaderBaselinesBeforeJoin, "entering boat sends a fresh lamp baseline on the same epoch and cut");
        var visitorOffer = ScopedSent(wire, 90, ScopedAuthorityOp.LeasePrepare)
            .Last(e => ScopedAuthorityWire.TryLease(e, out var l) && l.Boat == visitor.BoatIndex);
        ScopedAuthorityWire.TryLease(visitorOffer, out var visitorLease);
        // Before ACKing the new boat-set baseline, LeaseReady for the entering boat must be refused.
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, visitorLease));
        Assert(!host.CanPublishScopedVessel(leader, visitor.BoatIndex),
            "unacknowledged entering-boat lamp baseline blocks its lease even at the same cut and epoch");
        // Verify the latest baseline includes the visitor's lamp, then ACK and grant.
        var latestDelivery = wire.Sent.Where(p => p.SessionId == 90).Select(p => p.Msg)
            .OfType<BubbleControlEnvelopeMsg>().Last(e => NativeLampSocketWire.TryDelivery(e, true,
                leader.ScopedJoin, leader.Routing.BubbleId, leader.Routing.BubbleEpoch,
                out _, out _, out _, out _));
        NativeLampSocketWire.TryDelivery(latestDelivery, true, leader.ScopedJoin,
            leader.Routing.BubbleId, leader.Routing.BubbleEpoch, out _, out _, out _, out var rows);
        Assert(rows.Any(r => r.Item == visitorLamp.ItemId && r.Hook == visitorHook.ItemId),
            "the same-epoch entering-boat baseline carries the visitor's attached lamp");
        AckAllPendingLamps(90);
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, visitorLease));
        Assert(host.CanPublishScopedVessel(leader, visitor.BoatIndex) && host.CanPublishScopedVessel(leader, ship.BoatIndex),
            "acking the new boat-set baseline admits the entering boat without disturbing the original hull");

        // Back-to-back boat entries at the exact same (bubble, epoch, cut): a stale ACK from an earlier
        // boat-set baseline must not prematurely acknowledge the newer boat-set baseline.
        visitor2.RealPos = new Vector3(50, 0, 20);
        host.StepClustering(host.ClockMs + 1000L, forceRun: true); // boat-set baseline #1 (visitor2 entered)
        visitor3.RealPos = new Vector3(60, 0, 20);
        host.StepClustering(host.ClockMs + 1250L, forceRun: true); // boat-set baseline #2 (visitor3 entered, same cut!)
        host.Tick(host.ClockMs + 1500L);
        Assert(host.Database.LastOperationId == cutBeforeEntry && leader.Routing.BubbleEpoch == shipLease.Epoch,
            "back-to-back boat-set changes still keep the authority epoch and WAL cut");
        var visitor3Offer = ScopedSent(wire, 90, ScopedAuthorityOp.LeasePrepare)
            .Last(e => ScopedAuthorityWire.TryLease(e, out var l) && l.Boat == visitor3.BoatIndex);
        ScopedAuthorityWire.TryLease(visitor3Offer, out var visitor3Lease);
        // First ACK corresponds to the earlier (now stale) boat-set baseline; must NOT admit visitor3.
        AckNextLamp(90);
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, visitor3Lease));
        Assert(!host.CanPublishScopedVessel(leader, visitor3.BoatIndex),
            "stale same-cut baseline ACK from an earlier boat set must not admit a newer boat set");
        // Second ACK corresponds to the current boat-set baseline; must now admit visitor3.
        AckNextLamp(90);
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, visitor3Lease));
        Assert(host.CanPublishScopedVessel(leader, visitor3.BoatIndex),
            "acknowledging the current boat-set baseline admits the third entering boat");
    }

    private static void TestCrestPrewarmVisualReemitsOnEqualEpochMemberChange(string root)
    {
        var config = new ServerConfig { WorldId = "leader-continuity-crest-prewarm", Port = 0, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, "leader-continuity-crest-prewarm"), tx, config);
        host.Database.Vessels.Clear();
        var homeShip = host.Database.AddStarterVessel(10, Vector3.zero);
        var srcShip = host.Database.AddStarterVessel(20, new Vector3(1700f, 0f, 0f));

        uint JoinVisual(uint sid, VesselRecord vessel, string name)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var profile = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            profile.SupportKind = SupportAnchorKind.Vessel;
            profile.SupportVesselId = vessel.VesselId;
            profile.SupportBoatIndex = vessel.BoatIndex;
            profile.SupportPos = Vector3.zero;
            uint netId = AuthenticateModClient(host, tx, sid, id, name, null,
                out bool denied, extraMode: HelloExtMsg.ModeFlagCrestVisual,
                coreFeatures: HelloExtClientFeatures.CrestAtomicFollowerClock);
            Assert(!denied && netId != 0u, name + " admitted");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex, Rot = Quaternion.identity });
            return netId;
        }

        long now = 1000L;
        host.Tick(now);
        uint homeNet = JoinVisual(80u, homeShip, "HomeLeader");
        uint srcNet = JoinVisual(81u, srcShip, "SourceLeader");
        host.Tick(now += 500L);
        var homeBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.LeaderNetId == homeNet);
        var srcBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.LeaderNetId == srcNet);
        uint homeEpoch = homeBubble.BubbleEpoch;

        // Source leader sends one fresh CrestPrewarmVisual sample; home leader receives it on prewarm.
        long sampleTick = host.CurrentLogicMsExternal();
        SendModWireMsg(host, 81u, new CrestPrewarmVisualMsg
        {
            SourceBubble = srcBubble.BubbleId, SourceEpoch = srcBubble.BubbleEpoch, SourceLeader = srcNet,
            ServerTick = sampleTick, OceanTime = 5000f, Rate = 1f,
            Sets = Enumerable.Range(1, CrestPrewarmVisualMsg.SetCount)
                .Select(n => new CrestPrewarmVisualMsg.Set { Layout = (uint)n, Active = true,
                    Phases = new[] { 0.1f, 0.2f }, Weight = 0.5f }).ToArray(),
        });
        tx.Sent.Clear();
        host.StepClustering(now += 250L, forceRun: true);
        Assert(tx.Sent.Any(p => p.SessionId == 80u && p.Msg is CrestPrewarmVisualMsg v &&
            v.ReceiverBubble == homeBubble.BubbleId && v.ReceiverEpoch == homeEpoch && v.ServerTick == sampleTick),
            "initial CrestPrewarmVisual reaches the prewarming leader");

        // Now a follower joins HomeLeader's bubble under the SAME epoch. HomeLeader's client clears
        // WaveSlewer on BubbleAssign, so the server must re-emit the active CrestPrewarmVisual even at the same tick & epoch.
        tx.Sent.Clear();
        JoinVisual(82u, homeShip, "HomeFollower");
        host.StepClustering(now += 250L, forceRun: true);
        var updatedHome = host.Clusterer.CurrentBubbles[homeBubble.BubbleId];
        Assert(updatedHome.BubbleEpoch == homeEpoch && updatedHome.MemberNetIds.Count == 2,
            "follower joined home bubble at the same authority epoch");
        Assert(tx.Sent.Any(p => p.SessionId == 80u && p.Msg is CrestPrewarmVisualMsg v &&
            v.ReceiverBubble == homeBubble.BubbleId && v.ReceiverEpoch == homeEpoch && v.ServerTick == sampleTick),
            "equal-epoch member join re-emits active CrestPrewarmVisual so the leader's WaveSlewer is restored");
    }
}
