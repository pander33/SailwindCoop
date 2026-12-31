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
        TestCheckpointBetweenTradeLegs(root);
        TestPurchasesSurviveCrash(root);
        TestSalesSurviveCrash(root, moneyFirst: false);
        TestSalesSurviveCrash(root, moneyFirst: true);
        TestGroupedTrade(root, false);
        TestGroupedTrade(root, true);
        TestImmediateResale(root);
        TestResaleBeforeBuyerPayment(root, false);
        TestResaleBeforeBuyerPayment(root, true);
        TestCommittedSnapshotAndRejection(root);
        TestTradeRevisionConflict(root);
        foreach (bool owned in new[] { false, true })
            foreach (int order in new[] { 0, 1, 2 })
                TestIndependentRemoval(root, owned, order);
    }

    private static void TestNativeCrewBookReceipts(string root)
    {
        Guid captain=Guid.Empty,confirmed=Guid.Empty,denied=Guid.Empty;int start=0;
        CrashDurabilityWorld(root,"crew-book-receipts",w=>{
            captain=w.FollowerId;start=DurableMoney(w.Host,captain);
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId,out var session),"captain session");
            session.EffectiveModApis=new[]{new NegotiatedModApiEntry{ModId=VirtualCrewPayrollWire.Mod,NegotiatedFlags=VirtualCrewPayrollWire.Flag}};
            w.Spawn(4300,w.Follower,purchased:true,trade:true);
            var paid=w.SendTrade(w.Follower,1,-2,4300);confirmed=paid.TradeId;
            w.Wait(()=>w.Follower.ReceivedWallets.Any(s=>s.AckSeq==1) &&
                w.Follower.ReceivedReceipts.Any(r=>r.ClientRequestGuid==confirmed));
            var proof=w.Follower.ReceivedReceipts.Single(r=>r.ClientRequestGuid==confirmed);
            Assert(proof.OperationId!=0 && proof.Status==(byte)OperationReceiptStatus.DuplicateCached &&
                DurableMoney(w.Host,captain)==start-2, "balance backed by an actual committed ledger row");
            Assert(!w.Leader.ReceivedReceipts.Any(r=>r.ClientRequestGuid==confirmed),"receipt crossed owner");
            // The next ordinary purchase is declined because the captain has
            // insufficient funds; the existing balance and ledger remain authoritative.
            w.Spawn(4301,w.Follower,purchased:true,trade:true);
            int price=DurableMoney(w.Host,captain)+1;
            var bad=w.SendTrade(w.Follower,2,-price,4301);denied=bad.TradeId;
            w.Wait(()=>w.Follower.ReceivedWallets.Any(s=>s.AckSeq==2));
            Assert(!w.Follower.ReceivedReceipts.Any(r=>r.ClientRequestGuid==denied)&&DurableMoney(w.Host,captain)==start-2,
                "a refused payment received its own positive proof");
        },h=>{
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(h.Economy.TryGetExternalCachedReceipt(captain,confirmed,now,out _,out ushort kind)&&kind==(ushort)WalOpKind.WalletDelta &&
                !h.Economy.TryGetExternalCachedReceipt(captain,denied,now,out _) &&
                DurableMoney(h,captain)==start-2,"proof did not survive replay or false receipt was persisted");
        });
    }

    private static void TestCheckpointBetweenTradeLegs(string root)
    {
        Guid actor = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "checkpoint-between-trade-legs", w =>
        {
            actor = w.FollowerId;
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Pay(w.Follower, 1, -2, 4300);
            w.Spawn(4301, w.Follower, purchased: true);
            w.Checkpoint();
            balance = DurableMoney(w.Host, actor);
            w.Remove(4300, trade: true);
            w.Remove(4301);
            w.Spawn(4302, w.Follower, purchased: true, trade: true);
            w.Spawn(4303, w.Follower, purchased: true);
            w.Spawn(4304, w.Follower, beltSlot: 2, trade: true);
            w.Checkpoint();
            Assert(w.Gone(4300) && w.Has(4302), "checkpoint leaves the live projection intact");
        }, h =>
        {
            Assert(DurableMoney(h, actor) == balance &&
                h.Database.Items[4300].Placement == ItemPlacementKind.VesselDeck &&
                !h.Database.Items.ContainsKey(4302), "checkpoint must preserve unpaid sale and omit unpaid purchase");
            Assert(!h.Database.Items.ContainsKey(4304) && h.Database.Players[actor].BeltItemIds[2] == 0,
                "a pending purchase cannot leave a dangling belt slot");
            Assert(h.Database.Items[4301].Placement == ItemPlacementKind.Tombstone &&
                h.Database.Items[4303].Placement == ItemPlacementKind.VesselDeck, "independent changes survive checkpoint");
        }, reopen: true);
    }

    private static void TestTradeRevisionConflict(string root)
    {
        Guid player = Guid.Empty;
        int before = 0;
        CrashDurabilityWorld(root, "trade-revision", w =>
        {
            player = w.FollowerId;
            before = DurableMoney(w.Host, player);
            w.Spawn(4300, w.Follower);
            w.Checkpoint();
            w.Remove(4300, trade: true);
            var row = w.Host.Database.Items[4300];
            uint revision = row.LifecycleRevision;
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "seller");
            WalletDeltaMsg message;
            using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind == (ushort)WalOpKind.WalletDelta) row.LifecycleRevision++;
            }))
            {
                message = w.SendTrade(w.Follower, 1, 5, 4300);
                w.Wait(() => session.LastWalletDeltaSeq == 1);
            }
            Assert(row.LifecycleRevision == revision + 1 && DurableMoney(w.Host, player) == before,
                "nested revision change rejects the trade");
            row.LifecycleRevision = revision;
            message.Seq = 2;
            w.Follower.Send(message);
            w.Wait(() => session.LastWalletDeltaSeq == 2);
            Assert(DurableMoney(w.Host, player) == before, "retry cannot reverse an acknowledged rejection");
            w.Checkpoint();
        }, h => Assert(DurableMoney(h, player) == before &&
            h.Database.Items[4300].Placement == ItemPlacementKind.VesselDeck, "rejected trade has no WAL effects"));
    }

    private static void TestGroupedTrade(string root, bool complete)
    {
        Guid player = Guid.Empty;
        WalletDeltaMsg trade = null;
        int before = 0;
        CrashDurabilityWorld(root, "group-trade-" + complete, w =>
        {
            player = w.FollowerId;
            before = DurableMoney(w.Host, player);
            w.Spawn(4300, w.Follower, purchased: true);
            w.Spawn(4301, w.Follower, purchased: true);
            w.Checkpoint();
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "seller");
            trade = w.SendTrade(w.Follower, 1, 7, 4300, 4301);
            trade.Seq = 2;
            w.Follower.Send(trade);
            w.Follower.Send(new WalletDeltaMsg { Seq = 3, Delta = new[] { -1, 0, 0, 0 } });
            w.Wait(() => session.LastQueuedWalletSeq == 3);
            w.Checkpoint();
            w.Remove(4300, trade: true);
            w.Checkpoint();
            Assert(session.LastWalletDeltaSeq == 0 && DurableMoney(w.Host, player) == before,
                "partial sale blocks duplicate and later ordinary debit");
            if (!complete) return;
            w.Remove(4301, trade: true);
            w.Wait(() => session.LastWalletDeltaSeq == 3);
            Assert(DurableMoney(w.Host, player) == before + 6, "group credited once");
        }, h =>
        {
            foreach (uint id in new uint[] { 4300, 4301 })
                Assert((h.Database.Items[id].Placement == ItemPlacementKind.Tombstone) == complete,
                    "group recovered atomically");
            Assert(DurableMoney(h, player) == before + (complete ? 6 : 0), "group balance");
            ulong cut = h.Database.LastOperationId;
            var fresh = new WorldClientSession { PlayerId = player };
            bool resolved = h.TryCompleteTrade(fresh, trade, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out bool applied, out _);
            Assert(resolved == complete && applied == complete && h.Database.LastOperationId == cut &&
                DurableMoney(h, player) == before + (complete ? 6 : 0), "only committed keys survive restart");
        }, reopen: true);
    }

    private static void TestImmediateResale(string root)
    {
        Guid player = Guid.Empty;
        int before = 0;
        CrashDurabilityWorld(root, "immediate-resale", w =>
        {
            player = w.FollowerId;
            before = DurableMoney(w.Host, player);
            w.Checkpoint();
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Remove(4300, trade: true);
            w.Checkpoint();
            w.SendTrade(w.Follower, 1, -2, 4300);
            w.Wait(() => DurableMoney(w.Host, player) == before - 2);
            w.Checkpoint();
            w.SendTrade(w.Follower, 2, 5, 4300);
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "buyer");
            w.Wait(() => session.LastWalletDeltaSeq == 2);
            Assert(DurableMoney(w.Host, player) == before + 3, "resale must retain purchase debit");
        }, h => Assert(DurableMoney(h, player) == before + 3 &&
            h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone, "resale replay"), reopen: true);
    }

    private static void TestResaleBeforeBuyerPayment(string root, bool paid)
    {
        Guid buyer = Guid.Empty, seller = Guid.Empty;
        int buyerBefore = 0, sellerBefore = 0;
        CrashDurabilityWorld(root, "resale-before-payment-" + paid, w =>
        {
            buyer = w.FollowerId;
            seller = w.LeaderId;
            buyerBefore = DurableMoney(w.Host, buyer);
            sellerBefore = DurableMoney(w.Host, seller);
            w.Checkpoint();
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Remove(4300, trade: true);
            Assert(w.Host.Sessions.TryGetByNetId(w.Leader.AssignedNetId, out var session), "seller session");
            w.SendTrade(w.Leader, 1, 5, 4300);
            w.Wait(() => session.LastQueuedWalletSeq == 1);
            Assert(session.LastWalletDeltaSeq == 0 && DurableMoney(w.Host, seller) == sellerBefore,
                "a second player cannot receive sale proceeds before the purchase commits");
            w.Checkpoint();
            if (!paid) return;
            w.Pay(w.Follower, 1, -2, 4300);
            w.Wait(() => session.LastWalletDeltaSeq == 1);
        }, h =>
        {
            Assert(DurableMoney(h, buyer) == buyerBefore - (paid ? 2 : 0) &&
                DurableMoney(h, seller) == sellerBefore + (paid ? 5 : 0), "both wallets recover in purchase order");
            Assert(paid ? h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone :
                !h.Database.Items.ContainsKey(4300), "no resale of an unpaid item after restart");
        }, reopen: true);
    }

    private static void TestIndependentRemoval(string root, bool owned, int order)
    {
        Guid seller = Guid.Empty;
        int before = 0;
        CrashDurabilityWorld(root, $"independent-sale-{owned}-{order}", w =>
        {
            seller = w.FollowerId;
            w.Spawn(4300, w.Follower, purchased: owned);
            w.Spawn(4307, w.Leader, purchased: owned);
            if (owned)
                Assert(w.Host.Database.Items[4300].OwnerPlayerId == seller &&
                    w.Host.Database.Items[4307].OwnerPlayerId == w.LeaderId, "different owners");
            before = DurableMoney(w.Host, seller);
            w.Checkpoint();
            if (order == 1) w.SendTrade(w.Follower, 1, 5, 4300);
            w.Remove(4307); // ingredient consumed locally, not sold
            Assert(DurableMoney(w.Host, seller) == before, "unrelated consumption cannot release payment");
            if (order != 0) w.Remove(4300);
            if (order == 2) w.SendTrade(w.Follower, 1, 5, 4300);
            if (order != 0) w.Wait(() => DurableMoney(w.Host, seller) == before + 5);
        }, h =>
        {
            Assert(h.Database.Items[4307].Placement == ItemPlacementKind.VesselDeck,
                $"sale must not journal unrelated consumption (owned={owned}, order={order})");
            Assert((h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone) == (order != 0) &&
                DurableMoney(h, seller) == before + (order == 0 ? 0 : 5), "exact payment and sold item");
        }, reopen: true);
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

        internal void Spawn(int id, TestUdpClient author, bool purchased = false, int crate = 0, float amount = 1, int beltSlot = -1, bool trade = false)
        {
            Leader.Send(new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = 55, Revision = 1,
                Frame = CoordFrame.Boat, BoatIndex = Boat, Pos = new Vector3(1, 2, 0),
                Rot = Quaternion.identity, Sold = true, Health = 81, Amount = amount, CrateId = crate, Purchased = purchased, WalletTrade = trade,
                InventorySlot = beltSlot, HolderNetId = beltSlot < 0 ? 0u : author.AssignedNetId,
                AuthorRequester = author == Leader ? 0u : author.AssignedNetId, AuthorRequestId = author == Leader ? 0u : (uint)id
            });
            Wait(() => Has(id));
        }

        internal void Remove(int id, bool trade = false)
        {
            Leader.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id, WalletTrade = trade });
            Wait(() => Gone(id));
        }

        internal WalletDeltaMsg SendTrade(TestUdpClient client, uint seq, int amount, params uint[] ids)
        {
            var message = new WalletDeltaMsg
            {
                Seq = seq, Delta = new[] { amount, 0, 0, 0 }, Sale = amount > 0,
                TradeId = Guid.NewGuid(), TradeItems = ids
            };
            client.Send(message);
            return message;
        }

        internal void Pay(TestUdpClient client, uint seq, int amount, params uint[] ids)
        {
            Guid player = client == Leader ? LeaderId : FollowerId;
            int before = DurableMoney(Host, player);
            SendTrade(client, seq, amount, ids);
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
            w.Pay(w.Follower, 1, -1, 4301);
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
            w.Pay(w.Follower, 2, -1, 4302);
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

    private static void TestSoldClonePaint(string root)
    {
        Guid sold = Guid.Empty, kept = Guid.Empty, stored = Guid.Empty;
        string Prefix(Guid id) => "vessel:" + id.ToString("N");
        string[] Parts = { " hull", " cabin", " trim" };
        void Check(WorldServerHost host)
        {
            var paint = host.ModCompat.BuildBaselineMessages(ModFeatures.BoatColors)
                .Select(x => x.Message).OfType<BoatColorStateMsg>().ToDictionary(x => x.Key);
            Assert(!host.Database.Vessels.ContainsKey(sold) && host.Database.Vessels.ContainsKey(kept),
                "only the sold clone should be gone");
            Assert(host.Database.Vessels[stored].IsStored, "stored hull must not be deleted");
            foreach (string part in Parts)
            {
                Assert(!paint.ContainsKey(Prefix(sold) + part), "sold clone's color survives: " + part);
                Assert(paint[Prefix(kept) + part].G == 1, "same-model survivor must keep its own color");
                Assert(paint[Prefix(stored) + part].B == 1, "stored hull must retain color for restoration");
            }
            Assert(paint["BOAT dhow small (10) hull"].R == 0.25f, "stock paint must be untouched");
            using var sidecar = new BinaryReader(new MemoryStream(
                host.Database.Sidecars[ServerModCompatCoordinator.SidecarBoatColors]));
            sidecar.ReadUInt32();
            var persisted = new HashSet<string>();
            int count = sidecar.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                persisted.Add(sidecar.ReadString());
                for (int c = 0; c < 4; c++) sidecar.ReadSingle();
            }
            Assert(persisted.SetEquals(paint.Keys), "the persisted paint sidecar must match the baseline");
        }
        CrashDurabilityWorld(root, "sold-clone-paint", w =>
        {
            var h = w.Host;
            var seller = w.FollowerId;
            var money = h.Economy.ResolveActiveWallet(h.Database.Players[seller], out _);
            money[3] = 10000;
            var port = WorldPortCatalog.Ports.First();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 10030, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var a, out var error), "sold clone purchase: " + error);
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 10040, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var b, out error), "kept clone purchase: " + error);
            sold = a.VesselId;
            kept = b.VesselId;
            var starter = h.Database.Vessels.Values.First(v => v.IsStarterVessel &&
                !v.HasLeftStarterHarbour && !v.IsStored && v.OwnerCrewId != Guid.Empty);
            stored = starter.VesselId;
            Assert(h.Economy.StoreIdleStarterVessel(stored, now + 1, out _), "fixture store");
            var sender = new ModCompatSenderContext { SessionId = 1, NetId = 2,
                PlayerId = seller, IsPlaying = true, ModFeatures = ModFeatures.BoatColors };
            void Paint(string key, float r, float g, float blue)
            {
                Assert(h.ModCompat.HandleModMessage(new BoatColorStateMsg { Key = key, R = r, G = g, B = blue, A = 1 },
                    sender, null, null), "fixture paint");
            }
            foreach (string part in Parts)
            {
                Paint(Prefix(sold) + part, 1, 0, 0);
                Paint(Prefix(kept) + part, 0, 1, 0);
                Paint(Prefix(stored) + part, 0, 0, 1);
            }
            Paint("BOAT dhow small (10) hull", 0.25f, 0, 0);
            w.Checkpoint();
            w.Follower.Send(new CrewActionRequestMsg { Action = CrewActionKind.SellVessel,
                TargetBoatIndex = a.BoatIndex, TargetVesselId = sold });
            w.Wait(() => w.Follower.ReceivedLifecycles.Any(m =>
                m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.VesselId == sold && m.Succeeded));
            Assert(!h.ModCompat.HandleModMessage(new BoatColorStateMsg { Key = Prefix(sold) + " hull", R = 1, A = 1 },
                sender, null, null), "late paint cannot recreate the palette of a sold hull");
            Check(h);
        }, Check, reopen: true);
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
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 10030, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var vessel, out var error), "fixture purchase: " + error);
            w.Checkpoint();
            ulong before = h.Database.LastOperationId;
            bool inside = false, nested = false;
            bool Sell(out int refund) => h.Economy.SellCrewVessel(seller, vessel.VesselId, 10030,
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
        }, h => Assert(!h.Database.VesselByBoatIndex.ContainsKey(10030) &&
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
                bool owned = house ? db.OwnedHouses.ContainsKey(203) : db.VesselByBoatIndex.ContainsKey(10030);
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
                    h.Economy.PurchaseCloneVessel(buyer, 10, 10030, 100, new Vector3(130, 0, 180),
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
            w.Pay(w.Leader, 1, -1, 4305, 4307);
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
            w.Pay(w.Follower, 1, -1, 4301, 4302, 4303);
            int before = DurableMoney(w.Host, buyer);
            w.SendTrade(w.Follower, 2, -1, 4304);
            w.Spawn(4304, w.Follower); // the payment went ahead of the item
            w.Wait(() => DurableMoney(w.Host, buyer) == before - 1);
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
            int before = DurableMoney(w.Host, seller);
            if (moneyFirst) w.SendTrade(w.Follower, 1, 5, 4300);
            w.Remove(4300, trade: true);
            w.Checkpoint();
            if (!moneyFirst) w.SendTrade(w.Follower, 1, 5, 4300);
            w.Wait(() => DurableMoney(w.Host, seller) == before + 5);
            money = DurableMoney(w.Host, seller);
        }, host =>
        {
            Assert(DurableMoney(host, seller) == money, "the price survives");
            Assert(host.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
                "a sold item does not come back next to its price");
        });
    }

    private static void TestCommittedSnapshotAndRejection(string root)
    {
        var db = new WorldDatabase();
        var offlineId = Guid.NewGuid();
        var offline = new PlayerRecord { PlayerId = offlineId, Name = "Offline", CurrentNetId = 0 };
        offline.BeltItemIds[1] = 6001;
        db.Players[offlineId] = offline;

        // 1. Unpaid purchase hook + child lantern hanging on it + belt slot pointing to unpaid item.
        var hook = new ItemRecord
        {
            ItemId = 6001, PrefabIndex = 90, Placement = ItemPlacementKind.VesselDeck,
            IsSold = true, UnpaidPurchase = true,
        };
        var lantern = new ItemRecord
        {
            ItemId = 6002, PrefabIndex = 91, Placement = ItemPlacementKind.Fixture,
            ParentItemId = 6001, NativeSocket = NativeSocketKind.VanillaLamp,
            LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = new Vector3(10, 2, 10), IsSold = true,
        };
        // 2. Unpaid sale whose BeforeSale was in an offline player's hand.
        var beforeHand = new ItemRecord
        {
            ItemId = 6003, PrefabIndex = 55, Placement = ItemPlacementKind.PlayerHand,
            HolderPlayerId = offlineId, LastConfirmedKind = SupportAnchorKind.Shore,
            LastConfirmedPos = new Vector3(12, 2, 12), IsSold = true,
        };
        var soldTombstone = new ItemRecord
        {
            ItemId = 6003, PrefabIndex = 55, Placement = ItemPlacementKind.Tombstone,
            BeforeSale = beforeHand, IsSold = true,
        };
        db.Items[6001] = hook;
        db.Items[6002] = lantern;
        db.Items[6003] = soldTombstone;

        // 3. BeforeSale with tombstone parent or deleted vessel is safely detached in CloneCommittedSnapshot.
        var deadParent = new ItemRecord { ItemId = 6004, PrefabIndex = 90, Placement = ItemPlacementKind.Tombstone, IsSold = true };
        var beforeDeletedVessel = new ItemRecord
        {
            ItemId = 6005, PrefabIndex = 55, Placement = ItemPlacementKind.VesselDeck,
            VesselId = Guid.NewGuid(), ParentItemId = 6004,
            LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = new Vector3(14, 2, 14), IsSold = true,
        };
        db.Items[6004] = deadParent;
        db.Items[6005] = new ItemRecord
        {
            ItemId = 6005, PrefabIndex = 55, Placement = ItemPlacementKind.Tombstone,
            BeforeSale = beforeDeletedVessel, IsSold = true,
        };

        var committed = db.CloneCommittedSnapshot();
        Assert(!committed.Items.ContainsKey(6001), "CloneCommittedSnapshot omits unpaid purchase");
        Assert(committed.Players[offlineId].BeltItemIds[1] == 0u, "CloneCommittedSnapshot clears unpaid belt slot");
        Assert(committed.Items.TryGetValue(6002, out var child) && child.ParentItemId == 0 &&
            child.NativeSocket == NativeSocketKind.None && child.Placement == ItemPlacementKind.WorldShore,
            "CloneCommittedSnapshot detaches children of omitted unpaid parents");
        Assert(committed.Items.TryGetValue(6003, out var restored) && restored.Placement == ItemPlacementKind.WorldShore &&
            restored.HolderPlayerId == Guid.Empty && restored.BeforeSale == null,
            "CloneCommittedSnapshot restores BeforeSale and releases offline PlayerHand");
        Assert(committed.Items.TryGetValue(6005, out var detached) && detached.ParentItemId == 0 &&
            detached.Placement == ItemPlacementKind.WorldShore && detached.VesselId == Guid.Empty,
            "CloneCommittedSnapshot detaches BeforeSale from tombstoned parents and missing vessels");

        // 4. Terminal buy rejection checks eligibility, clears BeforeSale, and blocks free-money resale.
        using var host = new WorldServerHost(Path.Combine(root, "retire-unpaid"), new CapturingTransport(),
            new ServerConfig { WorldId = "retire-unpaid", Port = 0 });
        var buyerId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        var buyerSess = new WorldClientSession { SessionId = 1, NetId = 2, PlayerId = buyerId, Stage = PeerJoinStage.Playing };
        buyerSess.Routing.BubbleId = 1;
        var strangerSess = new WorldClientSession { SessionId = 2, NetId = 3, PlayerId = strangerId, Stage = PeerJoinStage.Playing };
        strangerSess.Routing.BubbleId = 2;
        host.Database.Players[buyerId] = new PlayerRecord { PlayerId = buyerId, Name = "Buyer", CurrentNetId = 2 };
        host.Database.Players[strangerId] = new PlayerRecord { PlayerId = strangerId, Name = "Stranger", CurrentNetId = 3 };
        var unpaidBeforeSale = new ItemRecord
        {
            ItemId = 7001, PrefabIndex = 55, Placement = ItemPlacementKind.WorldShore,
            OwnerPlayerId = buyerId, IsSold = true, UnpaidPurchase = true, LifecycleRevision = 1,
        };
        var unpaidRow = new ItemRecord
        {
            ItemId = 7001, PrefabIndex = 55, Placement = ItemPlacementKind.Tombstone,
            OwnerPlayerId = buyerId, IsSold = true, UnpaidPurchase = true, BeforeSale = unpaidBeforeSale, LifecycleRevision = 2,
        };
        host.Database.Items[7001] = unpaidRow;
        var bubble = new ActiveBubble { BubbleId = 1, BubbleEpoch = 1, LeaderNetId = 2 };
        bubble.MemberNetIds.Add(2);
        var observe = typeof(WorldServerHost).GetMethod("ObserveTradeItem",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        observe.Invoke(host, new object[] { bubble, 7001u, false, nowMs });
        observe.Invoke(host, new object[] { bubble, 7001u, true, nowMs });
        var fakePayment = new WalletDeltaMsg
        {
            Seq = 1, Delta = new[] { -5, 0, 0, 0 }, TradeId = Guid.NewGuid(), TradeItems = new uint[] { 7001 }, Sale = false,
        };
        host.RetireRejectedUnpaidPurchase(strangerSess, fakePayment, nowMs);
        Assert(unpaidRow.UnpaidPurchase && unpaidRow.BeforeSale != null,
            "An ineligible stranger cannot retire another player's unpaid purchase");
        host.RetireRejectedUnpaidPurchase(buyerSess, fakePayment, nowMs);
        Assert(!unpaidRow.UnpaidPurchase && unpaidRow.BeforeSale == null,
            "RetireRejectedUnpaidPurchase clears UnpaidPurchase and BeforeSale for the eligible buyer");
        var saleAttempt = new WalletDeltaMsg
        {
            Seq = 2, Delta = new[] { 5, 0, 0, 0 }, TradeId = Guid.NewGuid(), TradeItems = new uint[] { 7001 }, Sale = true,
        };
        Assert(!host.TryCompleteTrade(buyerSess, saleAttempt, nowMs, out bool saleApplied, out _) && !saleApplied,
            "Sale evidence is purged on buy retirement so rapid resale cannot mint free money");
    }
}
