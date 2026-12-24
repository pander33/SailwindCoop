using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Money is journaled at once, so an item that was bought or sold must be too: a crash before the
    // next checkpoint must not keep one half of the trade.
    private static void TestItemsSurviveCrash(string root)
    {
        var cfg = new ServerConfig
        {
            WorldId = "item-durability", Port = 0, UseRealStarterWorld = true, CheckpointIntervalSeconds = 3600,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };
        var dir = Path.Combine(root, cfg.WorldId);
        SpawnSelectMsg Pick(SpawnOptionsMsg menu)
        {
            var o = menu.Options.First(x => x.Kind == 0 && x.Region == 0);
            return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = o.Region, VesselId = o.VesselId };
        }
        System.Guid buyer;
        using (var wire = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(wire.Start("127.0.0.1", 0, 16), "UDP bind");
            int port = wire.BoundPort;
            using var host = new WorldServerHost(dir, wire, cfg);
            using var a = new TestUdpClient();
            using var b = new TestUdpClient();
            JoinInteractiveClient(host, port, cfg, a, "Alpha", Pick);
            JoinInteractiveClient(host, port, cfg, b, "Bravo", Pick, a);
            PumpUntilAll(() => host.PlayingCount == 2, 5000, host, a, b);
            ActiveBubble bubble = host.Clusterer.CurrentBubbles.Values.Single();
            var leader = a.AssignedNetId == bubble.LeaderNetId ? a : b;
            var follower = leader == a ? b : a;
            ushort boat = bubble.SimulatedBoatIndices.First();
            Assert(host.Sessions.TryGetByNetId(follower.AssignedNetId, out var followerSession), "follower session");
            buyer = followerSession.PlayerId;

            SpawnObjectMsg Item(int id, bool purchased) => new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = 55, Revision = 1,
                Frame = CoordFrame.Boat, BoatIndex = boat, Pos = new Vector3(1, 2, 0),
                Rot = Quaternion.identity, Sold = true, Health = 81, Amount = 1,
                Purchased = purchased, AuthorRequester = follower.AssignedNetId, AuthorRequestId = (uint)id
            };

            // Sold later: already part of a checkpoint.
            leader.Send(Item(4300, false));
            PumpUntilAll(() => host.Database.Items.ContainsKey(4300), 5000, host, a, b);
            Assert(host.TryBeginPeriodicCheckpoint(), "checkpoint starts");
            host.Storage.CompletePeriodicCheckpoint();

            leader.Send(Item(4301, true));   // bought, personal
            leader.Send(Item(4302, false));  // bought food or a caught fish: no owner
            leader.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 4300 });
            PumpUntilAll(() => host.Database.Items.ContainsKey(4302) &&
                host.Database.Items[4300].Placement == ItemPlacementKind.Tombstone, 5000, host, a, b);
            host.SimulateCrashDispose();
        }
        using var reload = new WorldServerHost(dir, new NullTransport(), cfg);
        Assert(reload.Database.Items.TryGetValue(4301, out var bought) && bought.PrefabIndex == 55 &&
            bought.OwnerPlayerId == buyer && bought.Placement == ItemPlacementKind.VesselDeck,
            "a purchase made just before a crash is still there and still the buyer's");
        Assert(reload.Database.Items.TryGetValue(4302, out var food) && food.AccessMode == ItemAccessMode.Public,
            "an unowned new item survives the crash too");
        Assert(reload.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
            "a sold item does not come back after a crash");
        Assert(reload.Database.NextItemId > 4302, "journaled ids are never issued again");
    }
}
