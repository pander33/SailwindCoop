using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestScopedYieldRetainsLiveSource(string root, bool forwarded = false, bool timeout = false, bool coldOffered = false)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-yield-return-" + forwarded + "-" + timeout + "-" + coldOffered, wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        var original = host.Sessions.ById[90];
        var lease = AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos, healthy);
        ExpirePreparation(host, broken);
        Assert(host.Handovers.TryGetActive(healthy.BoatIndex, out var interrupted) && interrupted.OldLeaderNetId == original.NetId,
            "the original holder was asked to freeze for the departing receiver");

        if (forwarded)
        {
            ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = interrupted.HandoverId,
                NewEpoch = interrupted.NewEpoch, BoatIndex = healthy.BoatIndex, Generation = healthy.Generation,
                Tick = 19999, RealPos = new Vector3(31, 0, 10), Rot = Quaternion.identity });
            Assert(interrupted.Stage == HandoverStage.SnapshotForwarded && healthy.RealPos.x == 10,
                "the old Final was offered to its first recipient but never published");
        }
        if (coldOffered)
        {
            for (int n = 0; n < 20 && !interrupted.ScopedOffer.HasValue; n++) Advance(host, 250);
            Assert(interrupted.Stage == HandoverStage.FailedOver && interrupted.ScopedOffer.HasValue,
                "a persisted fallback was offered but never granted");
        }
        // No other session has accepted the writer lease. The original holder may have sailed
        // since its last checkpoint; retargeting its own boat must not silently use the saved X=10.
        if (timeout)
        {
            ExpirePreparation(host, healthy);
            Assert(host.Sessions.ById.ContainsKey(91), "the timed-out recipient is still connected");
        }
        else host.OnPeerDisconnected(91, "left before sending Ready");
        Advance(host, 250);
        Assert(host.Handovers.TryGetActive(healthy.BoatIndex, out var returning) &&
            returning.HandoverId != interrupted.HandoverId && returning.OldLeaderNetId == original.NetId &&
            returning.NewLeaderNetId == original.NetId &&
            (forwarded
                ? returning.ScopedContinuingSource.HasValue && returning.ScopedContinuingSource.Value.Equals(lease)
                : !returning.ScopedContinuingSource.HasValue),
            "a new Freeze requests the actual last source, locking DB fallback only when a real Final was forwarded");
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = interrupted.HandoverId,
            NewEpoch = interrupted.NewEpoch, BoatIndex = healthy.BoatIndex, Generation = healthy.Generation,
            Tick = 20001, RealPos = new Vector3(500, 0, 10), Rot = Quaternion.identity });
        Assert(returning.Stage == HandoverStage.FreezeSent && healthy.RealPos.x == 10,
            "a stale Final cannot overwrite the boat or unlock its newer transfer");
        if (timeout)
        {
            ScopedSend(host, 91, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, interrupted.ScopedOffer.Value));
            Assert(!host.CanPublishScopedVessel(host.Sessions.ById[91], healthy.BoatIndex) &&
                !host.CanPublishScopedVessel(original, healthy.BoatIndex) && healthy.RealPos.x == 10 &&
                returning.Stage == HandoverStage.FreezeSent, "late Ready cannot grant either player or apply the old Final");
        }
        var pos = new Vector3(33, 0, 10);
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = returning.HandoverId,
            NewEpoch = returning.NewEpoch, BoatIndex = healthy.BoatIndex, Generation = healthy.Generation,
            Tick = 20000, RealPos = pos, Rot = Quaternion.identity });
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        Assert(healthy.RealPos.x == 33, "the only live captain resumes the actual frozen position");
    }

    private static void TestScopedFailoverColdBoundary(string root, string changed)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "prepare-cold-" + changed, wire, out var cfg, out var ship, out var broken);
        var identity = IdentityCrypto.GenerateIdentity();
        ScopedJoinKey JoinSource()
        {
            var key = ScopedBegin(host, cfg, wire, 90, ship.RealPos, ship, reuseIdentity: identity);
            ScopedSceneReady(host, key);
            ScopedSend(host, 90, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.ById[90].Stage == PeerJoinStage.Playing, "source joins");
            return key;
        }
        JoinSource();
        var source = host.Sessions.ById[90];
        var old = AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        ExpirePreparation(host, broken);
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var original) && original.OldLeaderNetId == source.NetId, "source initially owns the hull");
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = original.HandoverId,
            NewEpoch = original.NewEpoch, BoatIndex = ship.BoatIndex, Generation = old.Generation, Tick = 19999,
            RealPos = new Vector3(31, 0, 10), Rot = Quaternion.identity });
        Assert(original.ScopedOffer.HasValue && ship.RealPos.x == 10, "a real Final was offered but never committed");
        var oldOffer = original.ScopedOffer.Value;
        if (changed == "refit") ship.Generation++;
        if (changed == "canonical") { ship.RealPos = new Vector3(55, 0, 10); ship.LastCheckpointTick++; }
        if (changed == "same-tick-pose") ship.RealPos = new Vector3(56, 0, 10); // same checkpoint tick, different manifest
        bool left = changed == "offline" || changed == "rejoin";
        if (left)
        {
            host.OnPeerDisconnected(90, "original source left");
            if (changed == "rejoin")
            {
                wire.Sent.RemoveAll(p => p.SessionId == 90);
                var other = JoinSource();
                Assert(!other.Equals(old.Holder), "even the same account and transport id produce a new authenticated join");
            }
            // Either the topology change already retired the offer, or B stays the leader
            // and its preparation expires. An exact late Ready only wakes an ordinary
            // cooldown; it can never grant the retired offer.
            for (int n = 0; n < 80 && host.Handovers.TryGetActive(ship.BoatIndex, out var h) &&
                h.HandoverId == original.HandoverId; n++) Advance(host, 250);
            ScopedSend(host, 91, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, oldOffer));
        }
        else host.OnPeerDisconnected(91, "recipient left before Ready");
        for (int n = 0; n < 144 && !(host.Handovers.TryGetActive(ship.BoatIndex, out var h) &&
            h.HandoverId != original.HandoverId && h.ScopedOffer.HasValue); n++) Advance(host, 250);
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var cold) && cold.HandoverId != original.HandoverId &&
            cold.OldLeaderNetId == 0 && !cold.ScopedContinuingSource.HasValue && cold.ScopedOffer.HasValue,
            "only a new canonical preparation is allowed for " + changed);
        var receiver = host.Sessions.ById.Values.Single(p => p.NetId == cold.NewLeaderNetId);
        Assert(!host.CanPublishScopedVessel(receiver, ship.BoatIndex), "retired Ready did not authorize a writer");
        ScopedSend(host, receiver.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, cold.ScopedOffer.Value));
        Assert(host.CanPublishScopedVessel(receiver, ship.BoatIndex) && ship.RealPos.x == (changed == "canonical" ? 55 : changed == "same-tick-pose" ? 56 : 10) &&
            cold.ScopedOffer.Value.Generation == ship.Generation, "cold cut and current identity committed without old Final");
    }

    private static void TestScopedFailoverCanFinishAuthorizedOffer(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "prepare-valid-after-disconnect", wire, out var cfg, out var ship, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        var source = AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        ExpirePreparation(host, broken);
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var cut) && cut.OldLeaderNetId != 0, "source asked to send the transfer");
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = cut.HandoverId, NewEpoch = cut.NewEpoch,
            BoatIndex = ship.BoatIndex, Generation = source.Generation, Tick = 19999, RealPos = new Vector3(34, 0, 10),
            Rot = Quaternion.identity });
        var offer = cut.ScopedOffer.Value;
        host.OnPeerDisconnected(90, "source left after delivery of its Final");
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var kept) && ReferenceEquals(cut, kept) &&
            kept.ScopedOffer.Value.Equals(offer) && !kept.ScopedOutgoingSource.HasValue, "the current receiver keeps the same valid offer");
        ScopedSend(host, 91, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, offer));
        Assert(host.CanPublishScopedVessel(host.Sessions.ById[91], ship.BoatIndex) && ship.RealPos.x == 34 &&
            !host.Handovers.TryGetUncommittedSource(ship.BoatIndex, null, out _),
            "already forwarded real Final commits to the recipient with no remaining source witness");
    }

    private static void TestScopedFailoverRetiresWitness(string root, string end)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "prepare-retire-" + end, wire, out var cfg, out var ship, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        var source = AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        ExpirePreparation(host, broken);
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var attempt) && attempt.OldLeaderNetId != 0, "live ordinary transfer");
        host.Handovers.RetireUnprepared(attempt);
        var edges = new System.Collections.Generic.List<HardDependencyEdge>();
        host.Handovers.CollectHardDependencyEdges(edges);
        Assert(!host.Handovers.HasActiveHandover(ship.BoatIndex) && !edges.Any(e => e.BoatIndexA == ship.BoatIndex) &&
            host.Handovers.TryGetUncommittedSource(ship.BoatIndex, null, out var witness) && witness.Lease.Equals(source),
            "deferred source has no writer grant, active transfer or hard dependency");
        if (end == "cancel") host.Handovers.CancelBoat(ship.BoatIndex);
        else if (end == "refit") { ship.Generation++; host.Handovers.PurgeMissingVessels(host.Database); }
        else if (end == "disconnect")
        {
            FailBoat(host.Sessions.ById[91], ship, host.CurrentLogicMsExternal() + 30000);
            host.OnPeerDisconnected(90, "deferred writer left with its successor still backed off");
        }
        else host.Handovers.BeginScopedHandover(ship.BoatIndex, ship.VesselId, attempt.NewBubbleId, attempt.NewEpoch,
            0, attempt.NewLeaderNetId, host.CurrentLogicMsExternal(), null);
        Assert(!host.Handovers.TryGetUncommittedSource(ship.BoatIndex, null, out _),
            end + " releases the deferred witness even when no preparation remains");
    }

    private static void TestScopedUnansweredFreezeFallsBackInsteadOfLocking(string root, bool coldOffered)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-unanswered-freeze-" + coldOffered, wire, out var cfg, out var healthy, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, healthy.RealPos, healthy);
        var original = host.Sessions.ById[90];
        AcquireScopedLease(host, wire, 90, healthy.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, healthy.RealPos, healthy);
        ExpirePreparation(host, broken);
        Assert(host.Handovers.TryGetActive(healthy.BoatIndex, out var interrupted) && interrupted.OldLeaderNetId == original.NetId,
            "original holder asked to freeze before receiver departure");
        if (coldOffered)
        {
            for (int n = 0; n < 20 && !interrupted.ScopedOffer.HasValue; n++) Advance(host, 250);
            Assert(interrupted.Stage == HandoverStage.FailedOver && interrupted.ScopedOffer.HasValue,
                "receiver received cold fallback offer after unanswered freeze");
        }
        host.OnPeerDisconnected(91, "receiver disconnected before Ready");
        Advance(host, 250);
        Assert(host.Handovers.TryGetActive(healthy.BoatIndex, out var returning) &&
            returning.OldLeaderNetId == original.NetId && returning.NewLeaderNetId == original.NetId &&
            !returning.ScopedContinuingSource.HasValue,
            "unanswered source is still asked first without disabling DB fallback");
        // Original holder never answers Freeze: must fall back to DB within 1.5 s instead of locking forever.
        for (int n = 0; n < 12 && !returning.ScopedOffer.HasValue; n++) Advance(host, 250);
        Assert(returning.Stage == HandoverStage.FailedOver && returning.ScopedOffer.HasValue,
            "returning holder receives DB fallback offer when Freeze goes unanswered");
        ScopedSend(host, 90, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, returning.ScopedOffer.Value));
        Assert(host.CanPublishScopedVessel(original, healthy.BoatIndex),
            "boat recovers cleanly instead of staying permanently fenced");
    }

    private static void TestScopedDepartedSourceDoesNotReceiveRepeatedFreezes(string root)
    {
        var wire = new CapturingTransport();
        using var host = StartTwoBoatWorld(root, "scoped-departed-source-no-repeat-freeze", wire, out var cfg, out var ship, out var broken);
        JoinScopedWorld(host, cfg, wire, 90, ship.RealPos, ship);
        var original = host.Sessions.ById[90];
        AcquireScopedLease(host, wire, 90, ship.BoatIndex);
        JoinScopedWorld(host, cfg, wire, 91, ship.RealPos, ship);
        ExpirePreparation(host, broken);
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var first) && first.OldLeaderNetId == original.NetId,
            "initial handoff asks original holder to freeze");
        ScopedSend(host, 90, new VesselHandoverSnapshotMsg { HandoverId = first.HandoverId,
            NewEpoch = first.NewEpoch, BoatIndex = ship.BoatIndex, Generation = ship.Generation,
            Tick = 19999, RealPos = new Vector3(31, 0, 10), Rot = Quaternion.identity });
        // Original holder sails far away into a separate bubble while B repeatedly fails to prepare ship.
        original.AboardBoatIndex = 0;
        original.Routing.RealPos = new Vector3(50000, 0, 50000);
        for (int n = 0; n < 120 && original.Routing.BubbleId == host.Sessions.ById[91].Routing.BubbleId; n++)
            Advance(host, 250);
        Assert(original.Routing.BubbleId != host.Sessions.ById[91].Routing.BubbleId,
            "original holder moved into a separate bubble");
        wire.Sent.RemoveAll(p => p.SessionId == 90 && p.Msg is VesselHandoverFreezeMsg);
        for (int n = 0; n < 400; n++) Advance(host, 250); // 100 s across multiple preparation timeouts & retries
        int extraFreezes = wire.Sent.Count(p => p.SessionId == 90 && p.Msg is VesselHandoverFreezeMsg);
        Assert(extraFreezes == 0, "departed holder in another bubble must not receive repeated Freeze requests (got " + extraFreezes + ")");
    }
}
