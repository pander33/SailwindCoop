using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestFormerLeaderItems(string root)
    {
        var cfg = new ServerConfig
        {
            WorldId = "former-leader-items", Port = 0, UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };
        var dir = Path.Combine(root, cfg.WorldId);
        SpawnSelectMsg Pick(SpawnOptionsMsg menu)
        {
            var o = menu.Options.First(x => x.Kind == 0 && x.Region == 0);
            return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = o.Region, VesselId = o.VesselId };
        }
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
            ActiveBubble Bubble() => host.Clusterer.CurrentBubbles.Values.Single();
            var former = a.AssignedNetId == Bubble().LeaderNetId ? a : b;
            var leader = former == a ? b : a;
            ushort boat = Bubble().SimulatedBoatIndices.First();
            Assert(host.Sessions.TryGetByNetId(former.AssignedNetId, out var formerSession), "former leader session");

            SpawnObjectMsg Item(int id) => new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = 55, Revision = 1,
                Frame = CoordFrame.Boat, BoatIndex = boat, Pos = new Vector3(1, 2, 0),
                Rot = Quaternion.identity, Sold = true, Health = 81, Amount = 1
            };
            SpawnObjectMsg[] Seen(TestUdpClient peer, int id) => peer.ReceivedAll.OfType<SpawnObjectMsg>().Where(x => x.InstanceId == id).ToArray();

            // Two heartbeats and then silence: the server replaces this leader without waiting.
            formerSession.LeaderLink.RecordHeartbeat(1);
            formerSession.LeaderLink.RecordHeartbeat(2);
            PumpUntilAll(() => Bubble().LeaderNetId == leader.AssignedNetId, 10000, host, a, b);

            // The former leader has not seen its demotion yet, and the deck is changing hands.
            Assert(host.Handovers.HasActiveHandover(boat), "the deck is still being handed over");
            var late = Item(4100);
            former.Send(late);
            former.Send(late);
            // The contents arrive before their crate, and one more item is gone again before the deck is free.
            var inside = Item(4090);
            inside.CrateId = 4091;
            former.Send(inside);
            former.Send(Item(4091));
            former.Send(Item(4092));
            former.Send(Item(4093));
            former.Send(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = 4092, PrefabIndex = 55 });
            former.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 4093 });
            PumpAllClients(host, new[] { a, b }, 30);
            Assert(host.Handovers.HasActiveHandover(boat) && !host.Database.Items.ContainsKey(4100), "no new item on a frozen deck");
            foreach (ushort index in Bubble().SimulatedBoatIndices) host.Handovers.CancelBoat(index); // these clients never confirm it
            PumpUntilAll(() => Seen(leader, 4100).Length > 0, 5000, host, a, b);
            late.Health = 15;
            former.Send(late);
            PumpAllClients(host, new[] { a, b }, 30);
            var row = host.Database.Items[4100];
            Assert(row.Placement == ItemPlacementKind.VesselDeck && row.Health == 81, "the item is created once with its first state");
            Assert(Seen(leader, 4100).Length == 1 && Seen(leader, 4100)[0].IsSnapshot && Seen(leader, 4100)[0].IsBaselineItem,
                "the new leader learns the item once, in the form a leader accepts");
            Assert(Seen(former, 4100).Length == 0, "the creator already has the item");
            Assert(host.Database.Items.TryGetValue(4090, out var content) && content.ParentItemId == 4091 && content.Placement == ItemPlacementKind.Container,
                "the contents wait for their crate");
            int Heard(int id) => leader.ReceivedAll.FindIndex(x => x is SpawnObjectMsg s && s.InstanceId == id);
            Assert(Heard(4091) >= 0 && Heard(4091) < Heard(4090), "the new leader hears about the crate first");
            Assert(!host.Database.Items.ContainsKey(4092) && !host.Database.Items.ContainsKey(4093), "an item removed while it waited must not appear");

            var held = Item(4101);
            held.HolderNetId = former.AssignedNetId;
            former.Send(held);
            PumpUntilAll(() => Seen(leader, 4101).Length > 0, 5000, host, a, b);
            Assert(host.Database.Items[4101].Placement == ItemPlacementKind.PlayerHand && Seen(leader, 4101).Length == 1 &&
                PublicHandSnapshot.IsSnapshot(Seen(leader, 4101)[0]) && Seen(leader, 4101)[0].HolderNetId == former.AssignedNetId,
                "an item in the creator's hand stays there");

            var own = Item(4102);
            own.AuthorRequester = leader.AssignedNetId;
            own.AuthorRequestId = 7;
            former.Send(own);
            PumpUntilAll(() => former.ReceivedAll.OfType<DespawnObjectMsg>().Any(x => x.InstanceId == 4102), 5000, host, a, b);
            Assert(!host.Database.Items.ContainsKey(4102) && Seen(leader, 4102).Length == 0,
                "the new leader publishes its own item, the copy made for it is withdrawn");

            var manifest = Item(4103);
            manifest.IsSnapshot = true;
            former.Send(manifest);
            PumpAllClients(host, new[] { a, b }, 30);
            Assert(!host.Database.Items.ContainsKey(4103), "a late manifest cannot create an item");

            formerSession.LostLeaderAtMs -= 60000;
            former.Send(Item(4104));
            PumpAllClients(host, new[] { a, b }, 30);
            Assert(!host.Database.Items.ContainsKey(4104), "an ordinary member still cannot create items");
        }
        using var reload = new WorldServerHost(dir, new NullTransport(), cfg);
        Assert(reload.Database.Items.TryGetValue(4100, out var kept) && kept.Placement == ItemPlacementKind.VesselDeck,
            "the item survives a restart");
    }
}
