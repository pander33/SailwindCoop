using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static StarterItemTemplate[] TestStarterTemplates() =>
        Enumerable.Range(1, 9).Select(i => new StarterItemTemplate
        {
            PrefabIndex = 49, BoatLocalPos = new Vector3(i, 1, 0), BoatLocalRot = Quaternion.identity,
            Amount = 1, Health = 100 - i
        }).ToArray();

    // Leader election scores live ping. On a busy machine a jitter spike hands the bubble to the other
    // client, and whatever the test still sends as the old leader is refused. Without server pings
    // both links score the same and the current leader stays.
    private static void HoldLeaderElection(LiteNetLibWorldTransport wire) =>
        ((NetManager)typeof(LiteNetLibWorldTransport).GetField("_net",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(wire)).PingInterval = int.MaxValue;

    private static void TestStarterSetReconnect(string root, bool ordinaryDeckSpawn = false)
    {
        var cfg = new ServerConfig
        {
            WorldId = ordinaryDeckSpawn ? "deck-reconnect" : "starter-reconnect", Port = 0, UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };
        var dir = Path.Combine(root, cfg.WorldId);
        SpawnSelectMsg Pick(SpawnOptionsMsg menu)
        {
            var o = menu.Options.First(x => x.Kind == 0 && x.Region == 0);
            return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = o.Region, VesselId = o.VesselId };
        }
        JoinBootstrapData ReceivedWorld(TestUdpClient client)
        {
            var header = client.ReceivedAll.OfType<JoinBootstrapBeginMsg>().Single();
            var bytes = client.ReceivedAll.OfType<JoinBootstrapChunkMsg>().OrderBy(x => x.ChunkIndex)
                .SelectMany(x => x.Data).ToArray();
            return JoinBootstrapCodec.Decode(bytes.Length == header.RawBytes ? bytes : SaveCompression.Unpack(bytes, header.RawBytes));
        }
        uint[] expected;
        using (var wire = new LiteNetLibWorldTransport(10, 10000))
        {
            HoldLeaderElection(wire);
            Assert(wire.Start("127.0.0.1", 0, 16), "starter UDP bind");
            int port = wire.BoundPort;
            using var host = new WorldServerHost(dir, wire, cfg);
            using var a = new TestUdpClient { PendingCoreFeatures = HelloExtClientFeatures.AtomicStarterSetV1 };
            using var b = new TestUdpClient { PendingCoreFeatures = HelloExtClientFeatures.AtomicStarterSetV1 };
            JoinInteractiveClient(host, port, cfg, a, "Alpha", Pick);
            JoinInteractiveClient(host, port, cfg, b, "Bravo", Pick, a);
            PumpUntilAll(() => host.PlayingCount == 2, 5000, host, a, b);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single();
            var leader = a.AssignedNetId == bubble.LeaderNetId ? a : b;
            Assert(leader.ReceivedAll.OfType<HelloExtAckMsg>().Any(x => x.Mode == 1 && x.AtomicStarterSetV1),
                "server advertises atomic claims");
            var boats = host.Database.Vessels.Values.Where(v => v.StarterSetPending).ToArray();
            Assert(boats.Length == 2, "two starter boats");
            foreach (var boat in boats)
            {
                var claim = new CrewActionRequestMsg
                {
                    Action = CrewActionKind.ClaimStarterSet, TargetVesselId = boat.VesselId,
                    TargetBoatIndex = boat.BoatIndex, StarterItems = TestStarterTemplates()
                };
                host.Handovers.BeginHandover(boat.BoatIndex, boat.VesselId, bubble.BubbleId, bubble.BubbleEpoch,
                    leader == a ? b.AssignedNetId : a.AssignedNetId, leader.AssignedNetId, host.ClockMs);
                leader.Send(claim);
                PumpAllClients(host, new[] { a, b }, 30);
                Assert(boat.StarterSetPending && !host.Database.Items.Values.Any(x => x.VesselId == boat.VesselId),
                    "frozen deck must leave the entire claim retryable");
                Assert(host.Handovers.CancelBoat(boat.BoatIndex), "release test handover");
                leader.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterSet,
                    TargetVesselId = boat.VesselId, TargetBoatIndex = boat.BoatIndex });
                var invalid = TestStarterTemplates();
                invalid[8].Health = float.NaN;
                claim.StarterItems = invalid;
                leader.Send(claim);
                PumpAllClients(host, new[] { a, b }, 30);
                Assert(boat.StarterSetPending && !host.Database.Items.Values.Any(x => x.VesselId == boat.VesselId),
                    "missing or malformed template rows cannot grant a partial kit");
                claim.StarterItems = TestStarterTemplates();
                leader.Send(claim);
                leader.Send(claim);
                int Count(TestUdpClient peer) => peer.ReceivedAll.OfType<SpawnObjectMsg>()
                    .Count(x => x.IsSnapshot && x.IsBaselineItem && x.StarterItem && x.BoatIndex == boat.BoatIndex);
                PumpUntilAll(() => Count(a) >= 9 && Count(b) >= 9 &&
                    leader.ReceivedLifecycles.Any(x => x.Kind == VesselLifecycleStateMsg.KindStarterSetGranted &&
                        x.VesselId == boat.VesselId), 5000, host, a, b);
                var deck = host.Database.Items.Values.Where(x => x.VesselId == boat.VesselId).ToArray();
                Assert(!boat.StarterSetPending && deck.Length == 9 && Count(a) == 9 && Count(b) == 9 &&
                    deck.All(x => x.Placement == ItemPlacementKind.VesselDeck && x.LastConfirmedVesselId == boat.VesselId &&
                        x.OwnerPlayerId == boat.OriginalOwnerPlayerId && x.AccessMode == ItemAccessMode.Personal &&
                        x.Health == 100 - x.LocalPos.x), "one complete personal set per boat");
            }
            expected = host.Database.Items.Keys.OrderBy(x => x).ToArray();
            Assert(expected.Length == 18, "exactly two sets");
            if (ordinaryDeckSpawn)
            {
                var boat = boats[0];
                var extra = new SpawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item, InstanceId = 4100, PrefabIndex = 55, Revision = 1,
                    Frame = CoordFrame.Boat, BoatIndex = boat.BoatIndex, Pos = new Vector3(1, 2, 0),
                    Rot = Quaternion.identity, Sold = true, Health = 81, Amount = 1
                };
                host.Handovers.BeginHandover(boat.BoatIndex, boat.VesselId, bubble.BubbleId, bubble.BubbleEpoch,
                    leader == a ? b.AssignedNetId : a.AssignedNetId, leader.AssignedNetId, host.ClockMs);
                leader.Send(extra);
                PumpAllClients(host, new[] { a, b }, 30);
                Assert(!host.Database.Items.ContainsKey(4100), "no new item during freeze");
                Assert(host.Handovers.CancelBoat(boat.BoatIndex), "release extra deck freeze");
                extra.IsSnapshot = true;
                leader.Send(extra);
                PumpAllClients(host, new[] { a, b }, 30);
                Assert(!host.Database.Items.ContainsKey(4100), "a manifest alone cannot create a durable item");
                extra.IsSnapshot = false;
                leader.Send(extra);
                PumpUntilAll(() => host.Database.Items.ContainsKey(4100), 5000, host, a, b);
                extra.IsSnapshot = true;
                extra.Health = 15;
                leader.Send(extra);
                PumpAllClients(host, new[] { a, b }, 30);
                Assert(host.Database.Items[4100].VesselId == boat.VesselId && host.Database.Items[4100].Health == 81,
                    "later manifests cannot overwrite the resumed creation");
                expected = expected.Append(4100u).ToArray();
            }
            a.Peer.Disconnect();
            b.Peer.Disconnect();
            PumpUntilAll(() => host.PlayingCount == 0, 5000, host, a, b);
            using var ra = new TestUdpClient(a.Identity);
            using var rb = new TestUdpClient(b.Identity);
            JoinReturningClient(host, port, cfg, ra, "Alpha");
            JoinReturningClient(host, port, cfg, rb, "Bravo", ra);
            foreach (var peer in new[] { ra, rb })
            {
                var world = ReceivedWorld(peer);
                Assert(world.Items.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(expected) &&
                    world.Vessels.All(v => !v.StarterSetPending), "both wire bootstraps contain the original items");
            }
            if (!ordinaryDeckSpawn) host.SimulateCrashDispose();
        }
        using (var replay = new WorldServerHost(dir, new NullTransport(), cfg))
            Assert(replay.Database.Items.Keys.OrderBy(x => x).SequenceEqual(expected) &&
                replay.Database.Vessels.Values.All(v => !v.StarterSetPending) &&
                replay.Database.NextItemId > expected.Last(), "WAL replay restores grants and advances allocation");
        using var reload = new WorldServerHost(dir, new NullTransport(), cfg);
        Assert(reload.Database.Items.Keys.OrderBy(x => x).SequenceEqual(expected), "checkpoint preserves starter ids");
    }
}
