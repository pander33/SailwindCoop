using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunPaidVesselReadinessTests(string root)
    {
        // The full smoke runner invokes the shipyard suite more than once per temporary root.
        string fixtureRoot = Path.Combine(root, "paid-vessel-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Test("Paid vessel proof serializes only after native-instance readback and a later frame", TestPaidBodyProofFlow);
        Test("Private paid body ingress requires the exact body, later authoritative Motion+Details and protected continuation",
            () => TestPaidBodyWireIngress(fixtureRoot));
        Test("Private Unity QA uses only verified isolated roots and the actual numeric loopback socket",
            () => TestPaidFixtureIsolation(Path.Combine(fixtureRoot, "isolation")));
        Test("Paid native body keeps nonzero water through remote interpolation before the later checkpoint",
            TestPaidNonzeroWaterProjection);
        Test("Paid vessel marker commits with the wallet, replays once and survives the checkpoint cut",
            () => TestPaidVesselMarkerStorage(fixtureRoot));
        Test("Paid vessel scope: exact installed cut, bounded retry, restart and current component revision", TestPaidBodyReadiness);
        Test("Paid vessel checkpoint: real scoped candidate; staged grant only after both advancing pose parts",
            () => TestPaidBodyCheckpoint(fixtureRoot));
    }

    private static void TestPaidBodyReadiness()
    {
        Guid run = Guid.NewGuid(), vessel = Guid.NewGuid();
        var marker = new PaidVesselServiceMarker(vessel, 3, 5, 120, 21);
        var state = new PaidVesselReadiness(marker, run);
        var paint = new[] { -1, 1, 2, 3, -1 };
        var cut = new PaidVesselBodyCut(21, paint, 0, 0);
        paint[1] = 9;
        var different = new PaidVesselBodyCut(21, paint, 0, 0);
        ScopedLease Lease(Guid r, uint sid, uint transfer, Guid v) =>
            new ScopedLease(new ScopedJoinKey(r, sid, sid + 10, 3, 22, 7, 5), v, 4, 5, 6, 8, transfer, 999999);
        var a = Lease(run, 1, 17, vessel);
        var b = Lease(run, 2, 18, vessel);
        Assert(!state.TryOffer(Lease(Guid.NewGuid(), 1, 17, vessel), cut, 1, 0, out _) &&
            !state.TryOffer(Lease(run, 1, 17, Guid.NewGuid()), cut, 1, 0, out _) &&
            !state.TryOffer(a, cut, 0, 0, out _) && state.TryOffer(a, cut, 10, 0, out _),
            "stable paid vessel, current run and candidate-clock floor are required");
        // A state recreated from storage cannot inherit any run-local proof.
        var restart = new PaidVesselReadiness(marker, Guid.NewGuid());
        Assert(restart.Stage == PaidVesselStage.WaitingForHolder && !restart.TryOffer(a, cut, 1, 1, out _),
            "server restart retains only the canonical marker");

        Assert(state.Poll(-7) == PaidVesselRetry.None && state.Poll(999) == PaidVesselRetry.None &&
            state.Poll(1000) == PaidVesselRetry.ResendSameCut && state.Poll(900) == PaidVesselRetry.None &&
            state.Poll(2000) == PaidVesselRetry.ResendSameCut && state.Poll(3000) == PaidVesselRetry.RequestFreshCut &&
            state.Poll(99999) == PaidVesselRetry.None, "timeouts cannot mark the candidate ready");
        Assert(!state.TryOffer(a, different, 10, 3000, out _) && state.TryOffer(a, cut, 10, 3000, out _),
            "a resnapshot cannot reinterpret a paid component under the same revision");
        Assert(state.Poll(4000) == PaidVesselRetry.ResendSameCut && state.Poll(5000) == PaidVesselRetry.ResendSameCut &&
            state.Poll(6000) == PaidVesselRetry.Park && !state.TryOffer(a, cut, 10, 7000, out _),
            "one exact route cannot loop issuing fresh snapshots forever");

        var current = new PaidVesselBodyCut(22, paint, .18f, .29f);
        Assert(state.TryOffer(b, current, 1, 7000, out var token), "qualified successor receives latest damage in its own clock");
        Assert(!state.BodyApplied(b, token, 119, current) && !state.BodyApplied(a, token, 120, current) &&
            !state.BodyApplied(b, Guid.NewGuid(), 120, current) && !state.BodyApplied(b, token, 120, cut) &&
            state.BodyApplied(b, token, 120, current) && state.BodyApplied(b, token, 120, current) &&
            state.Stage == PaidVesselStage.AwaitingCheckpoint, "actual body report must name this exact token and paid revision; never grants authority");
        Assert(!state.Retire(a, token) && state.Retire(b, token) && !state.BodyApplied(b, token, 120, current) &&
            !state.TryOffer(a, cut, 1, 8000, out _), "late predecessor status, scope loss, or duplicate repair cannot roll current damage back");
    }

    private static void TestPaidBodyCheckpoint(string root)
    {
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, RequireScopedAuthorityV1 = true };
        var wire = new CapturingTransport();
        string world = Path.Combine(root, "paid-checkpoint-qualification");
        SeedPaidVesselWorld(world, cfg);
        using var host = new WorldServerHost(world, wire, cfg, prelockedCheckpoints: null, qualifyStagedPaidVesselLayoutForTests: true);
        host.Tick(50);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "known harbor");
        Vector3 pier = new Vector3(port.X, 0, port.Z);
        var vessel = host.Database.AddStarterVessel(20, pier);
        var order = PaidVesselOrder(host, vessel);
        PaidVesselReadiness state = null;
        var paid = host.Economy.CommitNativeShipyard(order, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            applied: _ => Assert(host.TryFenceCommittedPaidVessel(vessel.VesselId, out state),
                "Install from the committed paid marker, before releasing the order's writer."));
        Assert(paid.Status == (byte)OperationReceiptStatus.Applied && state != null && state.Marker.PaidOp == paid.OperationId,
            "The staged fence starts from an actual paid outcome.");
        vessel.HullDamage = .18f; vessel.WaterLevel = .12f; // Damage after the repair, at the same paid generation.
        var key = ScopedBegin(host, cfg, wire, 78, pier);
        ScopedSceneReady(host, key);
        ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
        Assert(host.Sessions.TryGetBySessionId(key.Session, out var holder) && holder.Stage == PeerJoinStage.Playing, "joined live scope");
        host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
        host.Tick(100);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire, key.Session, ScopedAuthorityOp.LeasePrepare).LastOrDefault(), out var route) &&
            route.Vessel == vessel.VesselId && !host.CanPublishScopedVessel(holder, route.Boat), "candidate not yet a physics publisher");

        var marker = state.Marker;
        ulong revisionAfterDamage = marker.MaterializationRevision + 1;
        var body = new PaidVesselBodyCut(revisionAfterDamage, vessel.HullColors, vessel.HullDamage, vessel.WaterLevel);
        Assert(host.TryFenceCommittedPaidVessel(vessel.VesselId, out var repeated) &&
            ReferenceEquals(state, repeated), "the canonical publication installs one idempotent fence");
        ScopedSend(host, key.Session, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, route));
        Assert(!host.CanPublishScopedVessel(holder, route.Boat), "ordinary Ready cannot bypass the initial paid fence");
        Assert(state.TryOffer(route, body, 50, 0, out var token), "post-payment snapshot includes the current component revision");
        var dto = new VesselCheckpointDto
        {
            VesselId = route.Vessel, BoatIndex = route.Boat, Generation = route.Generation, RealPos = pier + new Vector3(3, 0, 0),
            LinearVel = new Vector3(.3f, 0, 0), AngularVel = new Vector3(.1f, 0, 0),
            RopeLengths = new[] { .2f, .4f }, Anchor = new AnchorSnapshotDto { Set = true, CurrentLength = 3.5f },
            Damage = new BoatDamageDto { HullDamage = .18f, WaterLevel = .12f, Oakum = .75f }
        };
        var cp = new BubbleCheckpointMsg { BubbleId = route.Bubble, BubbleEpoch = route.Epoch, Tick = 50, Vessels = new[] { dto } };
        bool Accept(byte channel = PeerExt.InteractiveChannel, DeliveryMethod delivery = DeliveryMethod.ReliableOrdered, ulong? revision = null)
            => WorldServerHost.PaidCheckpointApplied.TryAccept(host, state, holder, route, token,
                revision ?? revisionAfterDamage, channel, delivery, cp);
        Vector3 before = vessel.RealPos;
        ulong unpaid = host.Database.LastOperationId;
        bool Body(byte channel = PeerExt.InteractiveChannel, WorldClientSession sender = null) =>
            host.ReceivePaidBodyApplied(state, sender ?? holder, route, token, marker.PaidOp, body, revisionAfterDamage, channel, DeliveryMethod.ReliableOrdered);
        Assert(!Accept() && !Body(PeerExt.MarketChannel) && !Body(sender: new WorldClientSession { SessionId = holder.SessionId }) && Body() &&
            !Accept(PeerExt.MarketChannel) && !Accept(delivery: DeliveryMethod.Sequenced) && !Accept(revision: marker.MaterializationRevision),
            "neither checkpoint-first, wrong ordered lane, nor stale canonical revision can write state");
        cp.SettledItems = new[] { new SettledItemPoseDto { ItemId = 51 } }; Assert(!Accept(), "never accepts unrelated writes"); cp.SettledItems = Array.Empty<SettledItemPoseDto>();
        cp.Tick = 49; Assert(!Accept(), "before producer cut"); cp.Tick = 50;
        dto.Damage.HullDamage = 0f; Assert(!Accept(), "delayed repair must not heal fresh damage"); dto.Damage.HullDamage = .18f;
        dto.RudderInput = float.NaN; Assert(!Accept(), "nonfinite details"); dto.RudderInput = .3f;
        vessel.SuppressPoseUpdatesUntilLogicMs = long.MaxValue; Assert(!Accept(), "suppressed heartbeat is not evidence"); vessel.SuppressPoseUpdatesUntilLogicMs = 0;
        var previousSim = vessel.SimState; vessel.SimState = VesselSimState.Parked; Assert(!Accept(), "parked hull"); vessel.SimState = previousSim;
        Assert(vessel.RealPos.Equals(before) && vessel.HullDamage == .18f && !host.CanPublishScopedVessel(holder, route.Boat) &&
            state.Stage == PaidVesselStage.AwaitingCheckpoint, "all refusals leave both canonical pose and lease untouched");
        Assert(Accept() && !Accept() && !host.Handovers.HasActiveHandover(route.Boat) && host.CanPublishScopedVessel(holder, route.Boat) &&
            state.IsReadyFor(marker, route) && !state.IsReadyFor(new PaidVesselServiceMarker(marker.Vessel, key.WorldEpoch,
                marker.Generation, marker.PaidOp + 1, marker.MaterializationRevision + 1), route) && vessel.LastCheckpointTick == 50 && vessel.RealPos.Equals(dto.RealPos) &&
            vessel.AnchorSet && vessel.RopeLengths.SequenceEqual(dto.RopeLengths), "only actual accepted Motion AND applied Details resolve this candidate");

        // A second candidate-cut on the same live body cannot reuse a generic
        // LeaseReady, the prior checkpoint, or the details-only sample behind Far.
        var far = new FarBoatStateMsg { BoatIndex = route.Boat, Generation = route.Generation, Tick = 80, RealPos = pier + new Vector3(4, 0, 0) };
        ScopedSend(host, key.Session, far, stamps: new[] { new ScopedPoseStamp(route) });
        Assert(vessel.RealPos.Equals(far.RealPos), "verified simulator may send ordinary Far for its ready body");
        Assert(state.Retire(route, token) && state.TryOffer(route, body, 50, 10, out token) &&
            Body(), "body replacement fenced");
        ScopedSend(host, key.Session, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, route));
        Assert(!Accept() && state.Stage == PaidVesselStage.AwaitingCheckpoint, "ordinary Ready and duplicate checkpoint are insufficient");
        var lastPosition = vessel.RealPos;
        far.Tick = 90; far.RealPos = pier + new Vector3(19, 0, 0);
        ScopedSend(host, key.Session, far, stamps: new[] { new ScopedPoseStamp(route) });
        cp.Tick = 91; var priorRudder = vessel.RudderInput; dto.RudderInput = .95f;
        ScopedSend(host, key.Session, cp, stamps: new[] { new ScopedPoseStamp(route) });
        Assert(!host.CanPublishScopedVessel(holder, route.Boat) && vessel.RealPos.Equals(lastPosition) &&
            vessel.RudderInput == priorRudder && vessel.LastCheckpointTick == 50, "generic Far/checkpoint cannot move or control a replacement body");
        cp.Tick = 70;
        Assert(vessel.RealPos.Equals(lastPosition) && !Accept() && vessel.LastCheckpointTick == 50 &&
            state.Stage == PaidVesselStage.AwaitingCheckpoint, "Far and a checkpoint with only advancing details cannot qualify");
        cp.Tick = 81;
        Assert(Accept() && vessel.LastCheckpointTick == 81 && vessel.HullDamage == .18f && vessel.WaterLevel == .12f &&
            host.Database.LastOperationId == unpaid, "fresh full checkpoint settles readiness without another financial operation");

        // A genuine new transfer can reacquire the same NetId and restart that
        // producer's clock. A rejected candidate must not touch the previous head.
        var old = route;
        Assert(state.Retire(old, token), "old body retired");
        host.Handovers.BeginScopedHandover(old.Boat, old.Vessel, old.Bubble, old.Epoch, 0, holder.NetId,
            host.CurrentLogicMsExternal(), null);
        host.Tick(200);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire, key.Session, ScopedAuthorityOp.LeasePrepare).LastOrDefault(), out route) &&
            route.Transfer != old.Transfer && route.Holder.Equals(old.Holder) && !host.CanPublishScopedVessel(holder, route.Boat),
            "same authenticated peer prepared under a new transfer");
        Assert(state.TryOffer(route, body, 2, 200, out token) && Body(), "new transfer gets its own authenticated cut");
        cp.Tick = 1;
        Assert(!Accept() && vessel.LastCheckpointTick == 81 && !host.CanPublishScopedVessel(holder, route.Boat), "rejected first sample does not reset or grant");
        cp.Tick = 2;
        Assert(Accept() && vessel.LastCheckpointTick == 2 && state.IsReadyFor(marker, route) && !state.IsReadyFor(marker, old),
            "only the advancing admitted first sample resets the predecessor's producer clock");

        // A member join keeps the leader's route; a real route change with the old holder still online
        // must reacquire from canonical state, not wait for an inadmissible Final.
        var predecessor = route;
        var newcomer = ScopedBegin(host, cfg, wire, 79, pier);
        ScopedSceneReady(host, newcomer);
        ScopedSend(host, newcomer.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, newcomer)));
        host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
        Assert(holder.Routing.BubbleEpoch == predecessor.Epoch && state.IsReadyFor(marker, predecessor),
            "follower join keeps the paid vessel's active route");
        ForceSameLeaderNewRoute(host, holder);
        host.Tick(300);
        var next = ScopedSent(wire, holder.SessionId, ScopedAuthorityOp.LeasePrepare).LastOrDefault();
        Assert(ScopedAuthorityWire.TryLease(next, out var successor) && successor.Transfer != predecessor.Transfer &&
            successor.Epoch != predecessor.Epoch && host.Handovers.TryGetActive(successor.Boat, out var moving) &&
            moving.Stage == HandoverStage.FailedOver && moving.OldLeaderNetId == 0 && !moving.ScopedContinuingSource.HasValue &&
            !state.IsReadyFor(marker, successor), "real epoch change gets fresh server cut without requesting a predecessor Final");
        ScopedSend(host, holder.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, successor));
        Assert(!host.CanPublishScopedVessel(holder, successor.Boat), "new epoch remains quarantined until its own paid-body proof");
        Assert(state.TryOffer(successor, body, 1, 300, out var oldBodyToken),
            "The old generation can still have an in-flight install before Recover.");

        var destination = pier + new Vector3(30, 0, 0);
        ulong beforeRecover = host.Database.LastOperationId;
        host.Economy.CommitAdminVessel(vessel, "recover", "t6-recover", "fixture", "", destination, pier,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert(vessel.Generation > marker.Generation && vessel.LastPaidServiceGeneration == marker.Generation &&
            vessel.LastPaidServiceOp == marker.PaidOp && vessel.RealPos.Equals(destination) && vessel.HullDamage == .18f &&
            vessel.WaterLevel == 0f, "Recover advances the actual vessel and updates water without rewriting its payment.");
        Assert(host.TryFenceCommittedPaidVessel(vessel.VesselId, out var recovered) &&
            !ReferenceEquals(state, recovered) && recovered.Stage == PaidVesselStage.WaitingForHolder &&
            recovered.Marker.PaidOp == marker.PaidOp && recovered.Marker.Generation == vessel.Generation &&
            !host.CanPublishScopedVessel(holder, successor.Boat) &&
            !host.ReceivePaidBodyApplied(state, holder, successor, oldBodyToken, marker.PaidOp, body,
                revisionAfterDamage, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered),
            "An unfinished paid route rebases to the current vessel generation and invalidates the old body proof.");
        Assert(host.Database.LastOperationId == beforeRecover + 1 &&
            host.Economy.ResolveActiveWallet(host.Database.Players[order.Player], out _)[0] == 4000 - order.Cost,
            "The generation rebase and rejected old body cannot debit or refund again.");
        host.WriteEmbeddedCheckpoint();
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var restored, out _, out _) &&
            restored.Vessels[vessel.VesselId].LastPaidServiceGeneration == marker.Generation &&
            PaidVesselServiceSnapshot.TryCurrentMarker(restored, vessel.VesselId, out var coldMarker) &&
            coldMarker.Same(recovered.Marker) && restored.Vessels[vessel.VesselId].RealPos.Equals(destination),
            "Checkpoint retains both the original paid fact and the later recovered body.");
    }
}
