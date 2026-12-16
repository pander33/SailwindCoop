using System;
using SailwindCoop.WorldServer;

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
}
