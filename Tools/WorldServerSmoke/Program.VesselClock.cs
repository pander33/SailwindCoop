using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestVesselClockRegressions(string tempRoot)
    {
        Test("Late dock and missing rope survive the checkpoint packet, restart and explicit unmoor",
            () => TestDelayedMooring(tempRoot));
        foreach (int tps in new[] { 20, 30, 60 })
            Test("Dedicated clock: 24 hours in 3000 seconds at " + tps + " TPS", () =>
            {
                string name = "clock-day-" + tps;
                using var host = new WorldServerHost(Path.Combine(tempRoot, name), new NullTransport(),
                    new ServerConfig { WorldId = name, Port = 0, UseRealStarterWorld = false,
                        TicksPerSecond = tps, PauseWhenEmpty = false, CheckpointIntervalSeconds = 4000 });
                var db = host.Database;
                db.TimeOfDay = 0f;
                int day = db.GameDay;
                long start = host.ClockMs;
                double maxError = 0d;
                for (int i = 1; i <= 3000 * tps; i++)
                {
                    host.Tick(start + i * 1000L / tps);
                    double elapsed = (db.GameDay - day) * 24d + db.TimeOfDay;
                    maxError = Math.Max(maxError, Math.Abs(i / (125d * tps) - elapsed));
                }
                Assert(maxError < 0.000002 && db.GameDay == day + 1 && db.TimeOfDay < 0.000002f,
                    "max error " + maxError + "h, end day " + db.GameDay + " hour " + db.TimeOfDay);
                db.TimeOfDay = 12f;
                host.Tick(start + 3000100);
                Assert(Math.Abs(db.TimeOfDay - 12d - 1d / (125d * tps)) < 0.000001,
                    "admin time override was lost");
            });
    }

    private static void TestDelayedMooring(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "late-dock");
        var cfg = new ServerConfig { WorldId = "late-dock", Port = 0, UseRealStarterWorld = false };
        Guid vessel;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var v = host.Database.AddStarterVessel(10, new Vector3(1000f, 0f, -2000f));
            vessel = v.VesselId;
            host.OnPeerConnected(1, "localhost");
            var peers = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
                .GetField("_sessionsById", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
            var peer = peers[1];
            peer.Stage = PeerJoinStage.Playing;
            peer.NetId = 22;
            peer.Routing.BubbleId = v.AssignedBubbleId = 5;
            peer.Routing.BubbleEpoch = 7;
            peer.Routing.IsBubbleLeader = peer.Routing.IsPlaying = true;
            peer.PlayerId = Guid.NewGuid();
            host.Database.GetOrCreatePlayer(peer.PlayerId, "Skipper", "");
            var bubble = new ActiveBubble { BubbleId = 5, BubbleEpoch = 7, LeaderNetId = 22 };
            bubble.SimulatedBoatIndices.Add(v.BoatIndex);
            bubble.MemberNetIds.Add(peer.NetId);
            ((IDictionary<uint, ActiveBubble>)host.Clusterer.CurrentBubbles)[5] = bubble;

            var saved = new MooringLinkDto { IsActive = true, MooringIndex = 2,
                TargetDockId = 7, SpringLength = 4.25f, TargetRealPos = new Vector3(1005f, 1f, -2002f) };
            var ledger = new MooringRecovery();
            ledger.Replace(new[] { saved });
            float retry = 1f;
            for (int second = 1; second <= 24; second++)
            {
                if (retry <= second) retry += ledger.NextRetryDelay();
                var capture = new List<MooringLinkDto>();
                if (second % 2 == 0)
                    capture.Add(new MooringLinkDto { IsActive = true, MooringIndex = 2, TargetDockId = 99 });
                ledger.MergeInto(capture);
                var cp = new BubbleCheckpointMsg { BubbleId = 5, BubbleEpoch = 7, Tick = second * 1000L,
                    Vessels = new[] { new VesselCheckpointDto { VesselId = vessel, BoatIndex = v.BoatIndex,
                        RealPos = v.RealPos, Generation = v.Generation, Moorings = capture.ToArray() } } };
                var writer = new NetDataWriter();
                cp.Serialize(writer);
                host.OnPacketReceived(1, PeerExt.ChannelFor(cp.Type), DeliveryMethod.ReliableOrdered,
                    cp.Type, new ArraySegment<byte>(writer.CopyData()));
                Assert(v.LastCheckpointTick == cp.Tick && v.Moorings.Single().TargetDockId == 7,
                    "lost pending dock in checkpoint at second " + second);
            }
            Assert(retry == 25f && ledger.TryGetValue(2, out var link) && link == saved, "late target no longer retryable");
            host.ExecuteAdminCommand("save");
        }
        using var restarted = new WorldServerHost(world, new NullTransport(), cfg);
        var links = restarted.Database.Vessels[vessel].Moorings;
        Assert(links.Single().TargetDockId == 7 && links[0].SpringLength == 4.25f, "saved link not restored");
        var recovered = new MooringRecovery();
        recovered.Replace(links.ToArray());
        recovered.Remove(2);
        var unmoored = new List<MooringLinkDto>();
        recovered.MergeInto(unmoored);
        Assert(unmoored.Count == 0, "explicit unmoor retained an old link");
    }
}
