using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Money is journaled at once, so what it paid for must be too. Everything else waits for the checkpoint
    // together with what it came from or went into: otherwise a crash doubles or loses it.
    private static void TestItemsSurviveCrash(string root)
    {
        TestPurchasesSurviveCrash(root);
        TestSalesSurviveCrash(root, moneyFirst: false);
        TestSalesSurviveCrash(root, moneyFirst: true);
    }

    private sealed class DurabilityWorld
    {
        internal WorldServerHost Host;
        internal TestUdpClient Leader, Follower;
        internal Guid LeaderId, FollowerId;
        internal ushort Boat;
        private TestUdpClient[] _clients;

        internal void Attach(WorldServerHost host, TestUdpClient a, TestUdpClient b)
        {
            Host = host;
            _clients = new[] { a, b };
            ActiveBubble bubble = host.Clusterer.CurrentBubbles.Values.Single();
            Leader = a.AssignedNetId == bubble.LeaderNetId ? a : b;
            Follower = Leader == a ? b : a;
            Boat = bubble.SimulatedBoatIndices.First();
            Assert(host.Sessions.TryGetByNetId(Follower.AssignedNetId, out var follower), "follower session");
            Assert(host.Sessions.TryGetByNetId(Leader.AssignedNetId, out var leader), "leader session");
            FollowerId = follower.PlayerId;
            LeaderId = leader.PlayerId;
        }

        internal void Wait(Func<bool> done) => PumpUntilAll(done, 5000, Host, _clients[0], _clients[1]);
        internal bool Has(int id) => Host.Database.Items.ContainsKey((uint)id);
        internal bool Gone(int id) => Host.Database.Items[(uint)id].Placement == ItemPlacementKind.Tombstone;

        internal void Spawn(int id, TestUdpClient author, bool purchased = false, int crate = 0, float amount = 1, int beltSlot = -1)
        {
            Leader.Send(new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = 55, Revision = 1,
                Frame = CoordFrame.Boat, BoatIndex = Boat, Pos = new Vector3(1, 2, 0),
                Rot = Quaternion.identity, Sold = true, Health = 81, Amount = amount, CrateId = crate, Purchased = purchased,
                InventorySlot = beltSlot, HolderNetId = beltSlot < 0 ? 0u : author.AssignedNetId,
                AuthorRequester = author == Leader ? 0u : author.AssignedNetId, AuthorRequestId = author == Leader ? 0u : (uint)id
            });
            Wait(() => Has(id));
        }

        internal void Remove(int id)
        {
            Leader.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id });
            Wait(() => Gone(id));
        }

        internal void Pay(TestUdpClient client, uint seq, int amount)
        {
            Guid player = client == Leader ? LeaderId : FollowerId;
            int before = DurableMoney(Host, player);
            client.Send(new WalletDeltaMsg { Seq = seq, Delta = new[] { amount, 0, 0, 0 } });
            Wait(() => DurableMoney(Host, player) == before + amount);
        }

        internal void Checkpoint()
        {
            Assert(Host.TryBeginPeriodicCheckpoint(), "checkpoint starts");
            Host.Storage.CompletePeriodicCheckpoint();
        }
    }

    private static int DurableMoney(WorldServerHost host, Guid player) =>
        host.Economy.ResolveActiveWallet(host.Database.Players[player], out _)[0];

    // Plays until the server dies, then opens the same world again.
    private static void CrashDurabilityWorld(string root, string name, Action<DurabilityWorld> play,
        Action<WorldServerHost> check, bool reopen = false)
    {
        var cfg = new ServerConfig
        {
            WorldId = name, Port = 0, UseRealStarterWorld = true, CheckpointIntervalSeconds = 3600,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };
        var dir = Path.Combine(root, name);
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
            var world = new DurabilityWorld();
            world.Attach(host, a, b);
            play(world);
            host.SimulateCrashDispose();
        }
        using (var reload = new WorldServerHost(dir, new NullTransport(), cfg))
            check(reload);
        if (reopen)
        {
            using var next = new WorldServerHost(dir, new NullTransport(), cfg);
            check(next);
        }
    }

    private static void TestBeltReplacement(string root)
    {
        Guid buyer = Guid.Empty;
        void Check(WorldServerHost host)
        {
            var db = host.Database;
            var items = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(buyer, 0)).Items;
            bool Occupies(ItemRecord i) => i.Placement == ItemPlacementKind.PlayerBelt &&
                i.HolderPlayerId == buyer && i.SlotKey == 2;
            Assert(db.Players[buyer].BeltItemIds[2] == 4302 && db.Items.Values.Single(Occupies).ItemId == 4302 &&
                items.Single(Occupies).ItemId == 4302, "one consistent belt occupant in storage and bootstrap");
            var old = db.Items[4301];
            Assert(old.HolderPlayerId == Guid.Empty &&
                (old.Placement == ItemPlacementKind.VesselDeck || old.Placement == ItemPlacementKind.WorldShore) &&
                items.Single(i => i.ItemId == 4301).Placement == old.Placement, "previous item survives off the belt");
        }
        CrashDurabilityWorld(root, "belt-replace", w =>
        {
            buyer = w.FollowerId;
            w.Spawn(4301, w.Follower, beltSlot: 2);
            w.Pay(w.Follower, 1, -1);
            w.Checkpoint();
            void Move(uint revision, uint holder, ItemPlacementKind placement)
            {
                w.Leader.Send(new ItemStateMsg
                {
                    InstanceId = 4301, PrefabIndex = 55, Revision = revision, HolderNetId = holder,
                    Requester = w.Follower.AssignedNetId, RequestId = 4303 + revision,
                    Frame = CoordFrame.Boat, BoatIndex = w.Boat, Pos = new Vector3(1, 2, 0),
                    Rot = Quaternion.identity, InventorySlot = -1, Sold = true, Health = 81, Amount = 1, Tick = 100
                });
                w.Wait(() => w.Host.Database.Items[4301].Placement == placement);
            }
            Move(2, w.Follower.AssignedNetId, ItemPlacementKind.PlayerHand);
            Move(3, 0, ItemPlacementKind.VesselDeck);
            w.Spawn(4302, w.Follower, beltSlot: 2);
            w.Pay(w.Follower, 2, -1);
            Check(w.Host);
        }, Check, reopen: true);
    }

    private static void CheckWalletSwitch(WorldServerHost host, Guid actor, Func<bool> tryTrade)
    {
        var player = host.Database.Players[actor];
        var crew = host.Database.Crews[player.CrewId];
        bool wasTeam = crew.IsExplicitTeam, wasShared = crew.UseSharedTreasury;
        int personal = player.Currencies[3], treasury = crew.Treasury[3];
        ulong before = host.Database.LastOperationId;
        bool switched = false;
        try
        {
            // Both accounts can cover the price. Only the identity of the account changes.
            crew.Treasury[3] = personal;
            using var hook = host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind != (ushort)WalOpKind.BoatPurchase) return;
                crew.IsExplicitTeam = crew.UseSharedTreasury = true;
                switched = host.Economy.ResolveActiveWallet(player, out _) == crew.Treasury;
            });
            Assert(!tryTrade() && switched && host.Database.LastOperationId == before &&
                player.Currencies[3] == personal && crew.Treasury[3] == personal,
                "changing from a personal wallet to the treasury must cancel the trade before WAL");
        }
        finally
        {
            crew.Treasury[3] = treasury;
            crew.IsExplicitTeam = wasTeam;
            crew.UseSharedTreasury = wasShared;
        }
    }

    private static void TestNestedSale(string root)
    {
        Guid seller = Guid.Empty;
        int expected = 0;
        CrashDurabilityWorld(root, "nested-sale", w =>
        {
            var h = w.Host;
            seller = w.FollowerId;
            var money = h.Economy.ResolveActiveWallet(h.Database.Players[seller], out _);
            money[3] = 2500;
            var port = WorldPortCatalog.Ports.First();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 1030, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var vessel, out var error), "fixture purchase: " + error);
            w.Checkpoint();
            ulong before = h.Database.LastOperationId;
            bool inside = false, nested = false;
            bool Sell(out int refund) => h.Economy.SellCrewVessel(seller, vessel.VesselId, 1030,
                null, null, now + 1, out _, out refund, out _);
            CheckWalletSwitch(h, seller, () => Sell(out _));
            using var hook = h.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (inside || ev.OpKind != (ushort)WalOpKind.BoatPurchase) return;
                inside = true;
                nested = Sell(out expected);
            });
            bool outer = Sell(out int extra);
            Assert(nested && expected > 0 && !outer && extra == 0 && money[3] == expected &&
                h.Database.LastOperationId == before + 1,
                $"one sale only, nested={nested} outer={outer} refund={expected} actual={money[3]}");
        }, h => Assert(!h.Database.VesselByBoatIndex.ContainsKey(1030) &&
            h.Economy.ResolveActiveWallet(h.Database.Players[seller], out _)[3] == expected,
            "only one refund after replay"));
    }

    private static void TestPurchaseAfterPolicy(string root)
    {
        foreach (bool house in new[] { true, false })
        foreach (bool sufficient in new[] { false, true })
        {
            Guid buyer = Guid.Empty;
            void Check(WorldServerHost h)
            {
                var db = h.Database;
                bool owned = house ? db.OwnedHouses.ContainsKey(203) : db.VesselByBoatIndex.ContainsKey(1030);
                Assert(owned == sufficient && h.Economy.ResolveActiveWallet(db.Players[buyer], out _)[3] ==
                    (sufficient ? 0 : 99), "only successful purchases debit the price and transfer property");
            }
            CrashDurabilityWorld(root, "buy-policy-" + house + sufficient, w =>
            {
                var h = w.Host;
                buyer = w.FollowerId;
                h.Economy.ResolveActiveWallet(h.Database.Players[buyer], out _)[3] = sufficient ? 101 : 100;
                w.Checkpoint();
                ulong before = h.Database.LastOperationId;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                bool Buy() => house ? h.Economy.PurchaseExclusiveHouse(buyer, 203, 100, now, out _) :
                    h.Economy.PurchaseCloneVessel(buyer, 10, 1030, 100, new Vector3(130, 0, 180),
                        Quaternion.identity, now, out _, out _);
                CheckWalletSwitch(h, buyer, Buy);
                using var hook = h.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
                {
                    if (ev.OpKind == (ushort)WalOpKind.BoatPurchase) h.EconomyService.AdjustWallet(buyer, 3, -1);
                });
                bool ok = Buy();
                Assert(ok == sufficient && h.Database.LastOperationId == before + (sufficient ? 2UL : 1UL),
                    "the policy debit always commits, the purchase only with sufficient remaining funds");
                Check(h);
            }, Check);
        }
    }

    private static void TestPurchasesSurviveCrash(string root)
    {
        Guid buyer = Guid.Empty;
        int money = 0;
        CrashDurabilityWorld(root, "durable-buy", w =>
        {
            buyer = w.FollowerId;
            w.Spawn(4305, w.Leader, amount: 12); // a full crate
            w.Spawn(4307, w.Leader);             // an ingredient
            w.Pay(w.Leader, 1, -1);
            w.Checkpoint();

            // The crate is opened: its amount changes and its contents appear. The ingredient goes into a pot.
            w.Leader.Send(new ItemStateMsg
            {
                InstanceId = 4305, PrefabIndex = 55, Revision = 2, Frame = CoordFrame.Boat, BoatIndex = w.Boat,
                Pos = new Vector3(1, 2, 0), Rot = Quaternion.identity, Sold = true, Health = 81, Amount = 0, Tick = 100
            });
            w.Wait(() => w.Host.Database.Items[4305].Amount == 0);
            w.Spawn(4306, w.Leader, crate: 4305);
            w.Remove(4307);

            w.Spawn(4301, w.Follower, purchased: true);
            w.Spawn(4302, w.Follower); // food has no owner
            w.Spawn(4303, w.Follower, beltSlot: 2); // on the belt before it is paid for
            Assert(w.Host.Database.Items[4303].Placement == ItemPlacementKind.PlayerBelt, "the item is on the belt");
            w.Pay(w.Follower, 1, -1);
            w.Pay(w.Follower, 2, -1);
            w.Spawn(4304, w.Follower); // the payment went ahead of the item
            money = DurableMoney(w.Host, buyer);
        }, host =>
        {
            var items = host.Database.Items;
            var wrong = new List<string>();
            void Check(bool ok, string what) { if (!ok) wrong.Add(what); }
            Check(DurableMoney(host, buyer) == money, "the payment survives");
            Check(items.TryGetValue(4301, out var bought) && bought.PrefabIndex == 55 && bought.OwnerPlayerId == buyer &&
                bought.Placement == ItemPlacementKind.VesselDeck, "a paid item is still there and still the buyer's");
            Check(items.TryGetValue(4302, out var food) && food.AccessMode == ItemAccessMode.Public, "paid food survives too");
            Check(items.TryGetValue(4303, out var belt) && belt.Placement == ItemPlacementKind.PlayerBelt &&
                belt.HolderPlayerId == buyer && host.Database.Players[buyer].BeltItemIds[2] == 4303,
                "a paid item on the belt comes back in its slot");
            Check(items.ContainsKey(4304), "an item that arrives after its payment survives");
            Check(items[4305].Amount == 12 && !items.ContainsKey(4306),
                "a crash gives back a full crate without a second copy of its contents");
            Check(items[4307].Placement != ItemPlacementKind.Tombstone, "an ingredient comes back with the pot it went into");
            Check(host.Database.NextItemId > 4304, "journaled ids are never issued again");
            Assert(wrong.Count == 0, "broken after the crash: " + string.Join("; ", wrong));
        });
    }

    private static void TestSalesSurviveCrash(string root, bool moneyFirst)
    {
        Guid seller = Guid.Empty;
        int money = 0;
        CrashDurabilityWorld(root, moneyFirst ? "durable-sell-money" : "durable-sell-item", w =>
        {
            seller = w.FollowerId;
            w.Spawn(4300, w.Leader);
            w.Checkpoint();
            if (moneyFirst) w.Pay(w.Follower, 1, 5);
            w.Remove(4300);
            if (!moneyFirst) w.Pay(w.Follower, 1, 5);
            money = DurableMoney(w.Host, seller);
        }, host =>
        {
            Assert(DurableMoney(host, seller) == money, "the price survives");
            Assert(host.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
                "a sold item does not come back next to its price");
        });
    }
}
