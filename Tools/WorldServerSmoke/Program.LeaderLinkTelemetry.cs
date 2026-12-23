using System;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestLeaderLinkTelemetry()
    {
        var link = new LeaderLinkMeasurements();
        link.ReadTransport(1000, 27, out float p95, out float jitter, out float loss);
        Assert(p95 == 27 && jitter == 2f && loss == 0f, "No samples should retain the previous fallback");
        link.RecordTransportSample(1000, 20, 100, 4);
        link.RecordTransportSample(2000, 140, 200, 34);
        link.RecordTransportSample(3000, 30, 300, 44);
        link.ReadTransport(3000, 27, out p95, out jitter, out loss);
        Assert(p95 == 140 && jitter == 115 && Math.Abs(loss - 0.2f) < 0.0001f,
            "RTT percentile, consecutive-sample jitter and transport loss must use real rolling measurements");

        var poorIncumbent = new LeaderCandidate
        {
            NetId = 2, IsCurrentLeader = true, RttP95Ms = p95, JitterMs = jitter, LossRate = loss,
        };
        var goodGuest = new LeaderCandidate { NetId = 3, RttP95Ms = 80, JitterMs = 2 };
        Assert(LeaderElection.SelectLeader(new[] { poorIncumbent, goodGuest }) == 3,
            "Sustained network quality difference should overcome the sticky bonus");
        for (int i = 0; i < 32; i++)
            link.RecordTransportSample(4000 + i * 1000, 20, i + 1, 0);
        link.ReadTransport(35000, 27, out p95, out jitter, out loss);
        Assert(p95 == 20 && jitter == 0 && loss == 0, "Capped window should discard old spikes and tolerate counter resets");
        link.ReadTransport(81000, 27, out p95, out jitter, out loss);
        Assert(p95 == 27 && jitter == 2f && loss == 0, "Old measurements should no longer affect election");

        var heartbeat = new LeaderLinkMeasurements();
        heartbeat.RecordHeartbeat(1000);
        Assert(!heartbeat.IsDegraded(9000, false, false, 1, 1), "A new peer has no observed cadence to miss");
        heartbeat.RecordHeartbeat(9000);
        heartbeat.RecordHeartbeat(10000);
        Assert(heartbeat.IsDegraded(15000, false, false, 1, 1), "Missed established application heartbeat should demote");
        heartbeat.RecordHeartbeat(15100);
        Assert(!heartbeat.IsDegraded(15200, false, false, 1, 1), "Heartbeat arrival should recover availability");

        var checkpoint = new LeaderLinkMeasurements();
        checkpoint.RecordCheckpoint(1, 2, 1000);
        checkpoint.RecordCheckpoint(1, 2, 2500);
        Assert(!checkpoint.IsDegraded(8499, false, true, 1, 2), "Allow multiple normal checkpoint intervals");
        Assert(checkpoint.IsDegraded(8500, false, true, 1, 2), "Missed established vessel checkpoint should demote");
        Assert(checkpoint.IsDegraded(9000, false, false, 1, 3) &&
               !checkpoint.IsDegraded(18500, false, false, 1, 3), "Hold the stale leader out briefly after a switch");
        checkpoint.RecordCheckpoint(1, 3, 19000);
        checkpoint.RecordCheckpoint(1, 3, 20500);
        Assert(!checkpoint.IsDegraded(28000, true, true, 1, 3) &&
               !checkpoint.IsDegraded(29000, false, true, 1, 3), "Paused world must not create checkpoint debt");
        checkpoint.RecordCheckpoint(1, 3, 30000);
        checkpoint.RecordCheckpoint(1, 3, 31500);
        Assert(!checkpoint.IsDegraded(41000, false, true, 1, 4), "New epoch must establish a new cadence");

        poorIncumbent.RttP95Ms = 1;
        poorIncumbent.JitterMs = 0;
        poorIncumbent.LossRate = 0;
        goodGuest.IsLoadingOrTeleporting = true;
        poorIncumbent.DegradedHost = true;
        Assert(LeaderElection.SelectLeader(new[] { goodGuest, poorIncumbent }) == 2,
            "A degraded player who can simulate should outrank a candidate still loading");
        goodGuest.IsLoadingOrTeleporting = false;
        Assert(LeaderElection.SelectLeader(new[] { goodGuest, poorIncumbent }) == 3,
            "Any available healthy candidate should outrank a stale, otherwise faster leader");
        goodGuest = new LeaderCandidate { NetId = 3, RttP95Ms = 20 };
        var tied = new LeaderCandidate { NetId = 4, RttP95Ms = 20 };
        Assert(LeaderElection.SelectLeader(new[] { tied, goodGuest }) == 3 &&
               LeaderElection.SelectLeader(new[] { goodGuest, tied }) == 3, "Ties must use stable NetId order");
    }

    private static void TestSteadyBubbleLeader()
    {
        var clusterer = new BubbleClusterer();
        var vessels = new[] { new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1 } };
        ClusterPlayerInput Player(uint id, float rtt) => new ClusterPlayerInput { NetId = id, PlayerId = Guid.NewGuid(), RttP95Ms = rtt };
        var good = Player(2, 20);
        var other = Player(3, 30);
        uint Lead(long now, params ClusterPlayerInput[] players) => clusterer.Step(now, players, vessels).Bubbles.Single().LeaderNetId;

        Assert(Lead(0, good, other) == 2, "the better link leads a new bubble");
        good.RttP95Ms = 400;
        long hold = BubbleClusterer.LeaderChallengeHoldMs;
        Assert(hold >= 45000, "one spike must leave the link window before it can move the lead");
        Assert(Lead(1000, good, other) == 2 && Lead(1000 + hold - 250, good, other) == 2, "a worse link alone does not move the lead at once");
        good.RttP95Ms = 20;
        Assert(Lead(1000 + hold, good, other) == 2, "a link that recovered in time keeps the lead");
        good.RttP95Ms = 400;
        long again = 2000 + hold;
        Assert(Lead(again, good, other) == 2 && Lead(again + hold - 250, good, other) == 2, "recovery starts the wait again");
        Assert(Lead(again + hold, good, other) == 3, "a link that stays worse gives the lead away");
        good.RttP95Ms = 20;
        other.RttP95Ms = 400;
        Assert(Lead(again + hold + 250, good, other) == 3, "the new leader has the same protection");

        long now = again + hold + 500;
        other.DegradedHost = true;
        Assert(Lead(now, good, other) == 2, "a silent leader is replaced at once");
        other.DegradedHost = false;
        good.IsLoadingOrTeleporting = true;
        Assert(Lead(now + 250, good, other) == 3, "a loading leader is replaced at once");
        good.IsLoadingOrTeleporting = false;
        Assert(Lead(now + 500, good) == 2, "a leader who left is replaced at once");

        good.RttP95Ms = 400;
        var guest = Player(4, 20);
        guest.RealPos = new Vector3(5000, 0, 0);
        Assert(clusterer.Step(now + 750, new[] { good, guest }, vessels).Bubbles.Count == 2, "two bubbles");
        guest.RealPos = Vector3.zero;
        Assert(Lead(now + 1000, good, guest) == 4, "a merge picks the better of its two leaders at once");
    }
}
