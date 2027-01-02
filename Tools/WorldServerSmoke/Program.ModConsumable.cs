using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestModConsumableRoute(string tempRoot)
    {
        var config = new ServerConfig
        {
            WorldId = "consumable-wire", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            RequiredModGuids = new List<string> { ModConsumable.ModGuid },
        };
        var mod = MakeModRec(ModConsumable.ModGuid, ModRequirementPolicy.WorldCritical, ModConsumable.Schema,
            ModConsumable.PrefabFingerprint, ModConsumable.ModVersion);
        mod.ConfigFingerprint = ModConsumable.ConfigFingerprint;
        mod.Flags |= NativeContentAdmission.LiveFlareStock;
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "consumable-wire"), transport, config);
        var position = EconomyEngine.MerchantAnchor(0);
        var vessel = host.Database.AddStarterVessel(10, position);
        var buyer = host.Database.GetOrCreatePlayer(a.PlayerId, "A", "");
        var other = host.Database.GetOrCreatePlayer(b.PlayerId, "B", "");
        buyer.SupportKind = other.SupportKind = SupportAnchorKind.Shore;
        buyer.SupportPos = other.SupportPos = position;
        var first = AuthenticateModClient(host, transport, 70, a, "A", new[] { mod }, out bool rejected);
        Assert(!rejected, "first player admitted");
        var second = AuthenticateModClient(host, transport, 71, b, "B", new[] { mod }, out rejected);
        Assert(!rejected, "second player admitted");
        SendModWireMsg(host, 70, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        SendModWireMsg(host, 71, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        host.Economy.ResolveActiveWallet(buyer, out _)[0] = 250;

        ModConsumable.Reply Submit(uint session, ModConsumable.Request request)
        {
            transport.Sent.Clear();
            SendModWireMsg(host, session, new ModPacketReliableMsg
            {
                RoutingTarget = ModRoutingTarget.ToWorldServer,
                ModId = ModConsumable.ModId, MessageId = ModConsumable.RequestId,
                Payload = ModConsumable.Encode(request)
            });
            var packet = transport.Sent.Where(s => s.SessionId == session).Select(s => s.Msg)
                .OfType<ModPacketReliableMsg>().Single(m => m.MessageId == ModConsumable.ResponseId);
            Assert(ModConsumable.TryRead(packet.Payload, out ModConsumable.Reply reply) && packet.PeerNetId == 1 &&
                reply.Id == request.Id && reply.Success, "server receipt: " + reply?.Reason);
            return reply;
        }
        var buy = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, PrefabIndex = ModConsumable.FirstBox,
            ExpectedAmount = 8, OfferKey = "0:0:-43645.44:2.797:-44054.785" };
        var box = Submit(70, buy);
        Assert(host.Economy.ResolveActiveWallet(buyer, out _)[0] == 170 &&
            transport.Sent.Any(s => s.SessionId == 71 && s.Msg is ShopTakenMsg) &&
            transport.Sent.Any(s => s.SessionId == 71 && s.Msg is SpawnObjectMsg grant &&
                grant.InstanceId == box.GrantedId && grant.HolderNetId == first && grant.Amount == 8) &&
            !transport.Sent.Any(s => s.SessionId == 70 && (s.Msg is SpawnObjectMsg || s.Msg is ShopTakenMsg)),
            "buy announced to observer only");
        Assert(Submit(70, buy).GrantedId == box.GrantedId && !transport.Sent.Any(s => s.SessionId == 71),
            "retry replies privately without another grant");
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first));
        uint leader = bubble.LeaderNetId == first ? 70u : 71u;
        var drop = new ItemStateMsg { InstanceId = (int)box.GrantedId, Revision = 2,
            PrefabIndex = ModConsumable.FirstBox, Amount = 8, Sold = true, Health = 1,
            Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity };
        SendModWireMsg(host, leader, drop);
        Assert(host.Database.Items[box.GrantedId].Placement == ItemPlacementKind.WorldShore,
            "leader drops box on shore");
        var unit = Submit(71, new ModConsumable.Request { Id = Guid.NewGuid(), Op = 2,
            SourceId = box.GrantedId, PrefabIndex = ModConsumable.FirstBox, ExpectedAmount = 8 });
        Assert(transport.Sent.Count(s => s.Msg is SpawnObjectMsg change && change.InstanceId == box.GrantedId &&
                change.Amount == 7 && change.AuthorRequester == second) == 2 &&
            transport.Sent.Any(s => s.SessionId == 70 && s.Msg is SpawnObjectMsg grant &&
                grant.InstanceId == unit.GrantedId && grant.HolderNetId == second && grant.Amount == 1),
            "box delta reaches both peers; new single reaches observer");
        Submit(71, new ModConsumable.Request { Id = Guid.NewGuid(), Op = 3,
            SourceId = unit.GrantedId, PrefabIndex = ModConsumable.FirstUnit, ExpectedAmount = 1 });
        Assert(transport.Sent.Any(s => s.SessionId == 70 && s.Msg is DespawnObjectMsg remove &&
            remove.InstanceId == unit.GrantedId), "consumption reaches observer");
        SendModWireMsg(host, leader, drop);
        Assert(host.Database.Items[box.GrantedId].Amount == 7, "late shore sync cannot restore spent units");
        drop.Frame = CoordFrame.Boat;
        drop.BoatIndex = vessel.BoatIndex;
        drop.Amount = 7;
        drop.Revision = 4;
        WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex, Vector3.zero, Quaternion.identity,
            out drop.Pos, out drop.Rot);
        SendModWireMsg(host, leader, drop);
        Assert(host.Database.Items[box.GrantedId].Placement == ItemPlacementKind.VesselDeck, "move to deck");
        Submit(71, new ModConsumable.Request { Id = Guid.NewGuid(), Op = 2,
            SourceId = box.GrantedId, PrefabIndex = ModConsumable.FirstBox, ExpectedAmount = 7 });
        Assert(transport.Sent.Count(s => s.Msg is SpawnObjectMsg change && change.InstanceId == box.GrantedId &&
            change.Amount == 6 && change.Frame == CoordFrame.Boat && change.BoatIndex == vessel.BoatIndex &&
            change.Pos.sqrMagnitude < 0.001f) == 2, "deck snapshots in body-local coordinates for both clients");
    }

    private static void TestOperatorConsumableDebugSpawn(string tempRoot)
    {
        var mod = MakeModRec(ModConsumable.ModGuid, ModRequirementPolicy.WorldCritical, ModConsumable.Schema,
            ModConsumable.PrefabFingerprint, ModConsumable.ModVersion);
        mod.ConfigFingerprint = ModConsumable.ConfigFingerprint;
        mod.Flags |= NativeContentAdmission.LiveFlareStock;
        var position = EconomyEngine.MerchantAnchor(0);

        ModConsumable.Reply Submit(WorldServerHost host, ModApiSmokeTransport transport, uint session, ModConsumable.Request request)
        {
            transport.Sent.Clear();
            SendModWireMsg(host, session, new ModPacketReliableMsg
            {
                RoutingTarget = ModRoutingTarget.ToWorldServer,
                ModId = ModConsumable.ModId, MessageId = ModConsumable.RequestId,
                Payload = ModConsumable.Encode(request)
            });
            var packet = transport.Sent.Where(s => s.SessionId == session).Select(s => s.Msg)
                .OfType<ModPacketReliableMsg>().Single(m => m.MessageId == ModConsumable.ResponseId);
            Assert(ModConsumable.TryRead(packet.Payload, out ModConsumable.Reply reply) && reply.Id == request.Id,
                "reply codec");
            return reply;
        }

        SpawnObjectMsg FlareSpawn(int id, int prefab, float amount) => new SpawnObjectMsg
        {
            Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = prefab, Frame = CoordFrame.World,
            BoatIndex = 0, Pos = position + new Vector3(0f, 1f, 0f), Rot = Quaternion.identity,
            Vel = Vector3.zero, Amount = amount, Health = 1f, Sold = true, MissionIndex = -1, Revision = 1u,
        };

        // Operator bubble leader: the F8 debug panel's new-item SpawnObject becomes a real server item.
        var admin = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig
        {
            WorldId = "consumable-debug-admin", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            RequiredModGuids = new List<string> { ModConsumable.ModGuid },
            AdminIds = new List<string> { admin.PlayerId.ToString("N") },
        };
        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "consumable-debug-admin"), transport, config))
        {
            host.Database.AddStarterVessel(10, position);
            host.Database.GetOrCreatePlayer(admin.PlayerId, "Admin", "");
            uint netId = AuthenticateModClient(host, transport, 90, admin, "Admin", new[] { mod }, out bool rejected);
            Assert(!rejected, "operator admitted");
            SendModWireMsg(host, 90, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(netId));
            Assert(bubble.LeaderNetId == netId && bubble.LeaderNetId == host.SessionsByIdInternal[90].NetId,
                "operator is bubble leader");

            transport.Sent.Clear();
            SendModWireMsg(host, 90, FlareSpawn(700001, ModConsumable.FirstUnit, 1f));
            Assert(host.Database.Items.TryGetValue(700001u, out ItemRecord single) &&
                single.PrefabIndex == ModConsumable.FirstUnit && single.Amount == 1f && single.IsSold &&
                single.MissionIndex < 0, "F8 single spawn stored as server item");
            var held = new ItemStateMsg
            {
                InstanceId = 700001, PrefabIndex = ModConsumable.FirstUnit, Revision = 2u,
                Frame = CoordFrame.World, BoatIndex = 0, Pos = position + new Vector3(0f, 1f, 0f),
                Rot = Quaternion.identity, Vel = Vector3.zero, HolderNetId = netId, Amount = 1f,
                Health = 1f, Sold = true, CrateId = 0, CargoPort = -1, InventorySlot = -1,
            };
            SendModWireMsg(host, 90, held);
            Assert(single.Placement == ItemPlacementKind.PlayerHand && single.HolderPlayerId == admin.PlayerId,
                "F8 single held on server");
            var use = Submit(host, transport, 90, new ModConsumable.Request
            {
                Id = Guid.NewGuid(), Op = 3, SourceId = 700001, PrefabIndex = ModConsumable.FirstUnit, ExpectedAmount = 1,
            });
            Assert(use.Success && use.GrantedId == 0 && use.Remaining == 0 &&
                host.Database.Items[700001u].Placement == ItemPlacementKind.Tombstone,
                "F8 single launches through consumable validation (success=" + use.Success + " granted=" + use.GrantedId +
                " remaining=" + use.Remaining + " reason='" + use.Reason + "' placement=" +
                host.Database.Items[700001u].Placement + ")");

            SendModWireMsg(host, 90, FlareSpawn(700002, ModConsumable.FirstBox, 8f));
            Assert(host.Database.Items.TryGetValue(700002u, out ItemRecord box) &&
                box.Amount == 8f && box.IsSold, "F8 box spawn keeps all 8 flares");
            var take = Submit(host, transport, 90, new ModConsumable.Request
            {
                Id = Guid.NewGuid(), Op = 2, SourceId = 700002, PrefabIndex = ModConsumable.FirstBox, ExpectedAmount = 8,
            });
            Assert(take.Success && take.GrantedId > 0 && take.Remaining == 7 && host.Database.Items[700002u].Amount == 7f,
                "F8 box yields one flare");

            SendModWireMsg(host, 90, FlareSpawn(700010, ModConsumable.FirstUnit, 8f));
            SendModWireMsg(host, 90, FlareSpawn(700011, ModConsumable.FirstBox, 99f));
            Assert(!host.Database.Items.ContainsKey(700010u) && !host.Database.Items.ContainsKey(700011u),
                "invalid debug spawn quantities are rejected");
        }

        // A non-operator leader cannot mint consumables through the same packet.
        var guest = IdentityCrypto.GenerateIdentity();
        var guestConfig = new ServerConfig
        {
            WorldId = "consumable-debug-guest", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            RequiredModGuids = new List<string> { ModConsumable.ModGuid },
        };
        var guestTransport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "consumable-debug-guest"), guestTransport, guestConfig))
        {
            host.Database.AddStarterVessel(10, position);
            host.Database.GetOrCreatePlayer(guest.PlayerId, "Guest", "");
            uint netId = AuthenticateModClient(host, guestTransport, 91, guest, "Guest", new[] { mod }, out bool rejected);
            Assert(!rejected, "guest admitted");
            SendModWireMsg(host, 91, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            SendModWireMsg(host, 91, FlareSpawn(700005, ModConsumable.FirstUnit, 1f));
            Assert(!host.Database.Items.ContainsKey(700005u), "non-operator F8 consumable spawn rejected");
        }
    }

    private static void TestNonLeaderAdminDebugSpawn(string tempRoot)
    {
        var mod = MakeModRec(ModConsumable.ModGuid, ModRequirementPolicy.WorldCritical, ModConsumable.Schema,
            ModConsumable.PrefabFingerprint, ModConsumable.ModVersion);
        mod.ConfigFingerprint = ModConsumable.ConfigFingerprint;
        mod.Flags |= NativeContentAdmission.LiveFlareStock;
        var position = EconomyEngine.MerchantAnchor(0);
        var config = new ServerConfig
        {
            WorldId = "debug-spawn-non-leader", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            RequiredModGuids = new List<string> { ModConsumable.ModGuid },
            AdminIds = new List<string>(),
        };
        var guestId = IdentityCrypto.GenerateIdentity();
        var adminId = IdentityCrypto.GenerateIdentity();
        var otherId = IdentityCrypto.GenerateIdentity();
        config.AdminIds.Add(adminId.PlayerId.ToString("N"));

        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), transport, config);
        host.Database.AddStarterVessel(10, position);
        var guest = host.Database.GetOrCreatePlayer(guestId.PlayerId, "Leader", "");
        var admin = host.Database.GetOrCreatePlayer(adminId.PlayerId, "AdminMember", "");
        var other = host.Database.GetOrCreatePlayer(otherId.PlayerId, "OtherMember", "");
        guest.SupportKind = admin.SupportKind = other.SupportKind = SupportAnchorKind.Shore;
        guest.SupportPos = admin.SupportPos = other.SupportPos = position;

        uint guestNet = AuthenticateModClient(host, transport, 90, guestId, "Leader", new[] { mod }, out bool rejected);
        Assert(!rejected, "non-operator leader admitted");
        uint adminNet = AuthenticateModClient(host, transport, 91, adminId, "AdminMember", new[] { mod }, out rejected);
        Assert(!rejected, "non-leader admin admitted");
        uint otherNet = AuthenticateModClient(host, transport, 92, otherId, "OtherMember", new[] { mod }, out rejected);
        Assert(!rejected, "other member admitted");
        SendModWireMsg(host, 90, new PlayerStateMsg { NetId = guestNet, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        SendModWireMsg(host, 91, new PlayerStateMsg { NetId = adminNet, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        SendModWireMsg(host, 92, new PlayerStateMsg { NetId = otherNet, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 2000L);

        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(adminNet));
        Assert(bubble.MemberNetIds.Contains(guestNet) && bubble.MemberNetIds.Contains(otherNet),
            "all three players share one bubble");
        Assert(bubble.LeaderNetId != adminNet, "admin must not be the bubble leader for this test");

        SpawnObjectMsg DebugSpawn(int id, int prefab, float amount) => new SpawnObjectMsg
        {
            Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = prefab, Frame = CoordFrame.World,
            BoatIndex = 0, Pos = position + new Vector3(1f, 0.5f, 0f), Rot = Quaternion.identity,
            Vel = Vector3.zero, Amount = amount, Health = 1f, Sold = true, MissionIndex = -1, Revision = 1u,
        };

        // Non-leader admin: F8 single flare, box and an arbitrary item are accepted and replicated to the bubble.
        transport.Sent.Clear();
        SendModWireMsg(host, 91, DebugSpawn(700101, ModConsumable.FirstUnit, 1f));
        Assert(host.Database.Items.TryGetValue(700101u, out ItemRecord single) &&
            single.PrefabIndex == ModConsumable.FirstUnit && single.Amount == 1f && single.IsSold &&
            single.MissionIndex < 0, "non-leader admin F8 single flare stored");
        Assert(transport.Sent.Any(p => p.SessionId == 90 && p.Msg is SpawnObjectMsg s &&
                s.InstanceId == 700101 && s.PrefabIndex == ModConsumable.FirstUnit && s.Amount == 1f &&
                s.IsSnapshot && s.IsBaselineItem) &&
            transport.Sent.Any(p => p.SessionId == 91 && p.Msg is SpawnObjectMsg s &&
                s.InstanceId == 700101 && s.IsSnapshot && s.IsBaselineItem) &&
            transport.Sent.Any(p => p.SessionId == 92 && p.Msg is SpawnObjectMsg s && s.InstanceId == 700101),
            "non-leader admin F8 single flare replicated to leader, sender and members");

        transport.Sent.Clear();
        SendModWireMsg(host, 91, DebugSpawn(700102, ModConsumable.FirstBox, 8f));
        Assert(host.Database.Items.TryGetValue(700102u, out ItemRecord box) &&
            box.PrefabIndex == ModConsumable.FirstBox && box.Amount == 8f && box.IsSold,
            "non-leader admin F8 flare box keeps all 8 units");
        Assert(transport.Sent.Count(p => p.Msg is SpawnObjectMsg s && s.InstanceId == 700102) == 3,
            "non-leader admin F8 flare box replicated to all bubble members");

        transport.Sent.Clear();
        SendModWireMsg(host, 91, DebugSpawn(700103, 80, 1f));
        Assert(host.Database.Items.TryGetValue(700103u, out ItemRecord genericItem) &&
            genericItem.PrefabIndex == 80 && genericItem.Amount == 1f && genericItem.IsSold,
            "non-leader admin F8 generic item stored");
        Assert(transport.Sent.Count(p => p.Msg is SpawnObjectMsg s && s.InstanceId == 700103) == 3,
            "non-leader admin F8 generic item replicated to all bubble members");

        // Invalid debug quantities and attempts to rewrite an existing item are rejected.
        transport.Sent.Clear();
        SendModWireMsg(host, 91, DebugSpawn(700104, ModConsumable.FirstUnit, 8f));
        SendModWireMsg(host, 91, DebugSpawn(700105, ModConsumable.FirstBox, 99f));
        SendModWireMsg(host, 91, DebugSpawn(700101, ModConsumable.FirstUnit, 1f));
        Assert(!host.Database.Items.ContainsKey(700104u) && !host.Database.Items.ContainsKey(700105u),
            "non-leader admin invalid debug quantities rejected");
        Assert(!transport.Sent.Any(p => p.Msg is SpawnObjectMsg), "rejected debug spawns are not broadcast");

        // Non-operators stay rejected even when they are the bubble leader or a plain member.
        transport.Sent.Clear();
        SendModWireMsg(host, 90, DebugSpawn(700106, ModConsumable.FirstUnit, 1f));
        SendModWireMsg(host, 92, DebugSpawn(700107, ModConsumable.FirstUnit, 1f));
        Assert(!host.Database.Items.ContainsKey(700106u) && !host.Database.Items.ContainsKey(700107u),
            "non-operator debug spawn rejected for leader and member");
        Assert(!transport.Sent.Any(p => p.Msg is SpawnObjectMsg), "non-operator debug spawns are not broadcast");
    }

    private static void TestModConsumableTransactions(string tempRoot)
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), crew = Guid.NewGuid();
        WorldDatabase Seed()
        {
            var state = new WorldDatabase();
            state.PrefabAuthority = new WorldPrefabAuthority(state,
                new ServerConfig { RequiredModGuids = new List<string> { ModConsumable.ModGuid } }, null, null, null, null);
            state.Players[a] = new PlayerRecord { PlayerId = a, Currencies = new[] { 110, 0, 0, 0 } };
            state.Players[b] = new PlayerRecord { PlayerId = b, CrewId = crew };
            state.Crews[crew] = new CrewRecord { CrewId = crew, IsExplicitTeam = true,
                UseSharedTreasury = true, Treasury = new[] { 150, 0, 0, 0 } };
            return state;
        }
        var db = Seed();
        var position = EconomyEngine.MerchantAnchor(0);
        const long now = 2200000000000;
        var sale = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, PrefabIndex = ModConsumable.FirstBox,
            ExpectedAmount = 8, OfferKey = "0:0:-43645.44:2.797:-44054.785" };
        Assert(ModConsumable.TryRead(ModConsumable.Encode(sale), out ModConsumable.Request parsed) &&
            parsed.OfferKey == sale.OfferKey, "merchant codec");
        var directory = Path.Combine(tempRoot, "consumable-wal");
        uint id;
        using (var wal = new WalJournal(directory))
        {
            wal.OpenAndScan(0, out _);
            var engine = new EconomyEngine(db, wal, new ReceiptCache());
            var bought = engine.TransactConsumable(a, position, sale, now, out bool applied);
            id = bought.GrantedId;
            Assert(applied && bought.Success && bought.Remaining == 8 && id > 0 &&
                db.Items[id].HolderPlayerId == a && db.Players[a].Currencies[0] == 30, "paid box");
            Assert(ModConsumable.TryRead(ModConsumable.Encode(bought), out ModConsumable.Reply ack) &&
                ack.GrantedId == id && ack.Success, "receipt codec");
            Assert(engine.TransactConsumable(a, position, sale, now, out applied).GrantedId == id && !applied, "single debit");
            Assert(!engine.TransactConsumable(b, position, sale, now + 1, out applied).Success &&
                db.Crews[crew].Treasury[0] == 150, "second player cannot buy the same shelf");
            db.ReleaseDisconnectedPlayerHands(a);
            for (int i = 8; i > 0; i--)
            {
                var take = new ModConsumable.Request { Op = 2, Id = Guid.NewGuid(), PrefabIndex = ModConsumable.FirstBox,
                    SourceId = id, ExpectedAmount = i };
                var unit = engine.TransactConsumable(b, position, take, now + 2, out applied);
                Assert(applied && unit.Success && unit.Remaining == i - 1 && db.Items[id].Amount == i - 1 &&
                    db.Items[unit.GrantedId].OwnerPlayerId == a && db.Items[unit.GrantedId].HolderPlayerId == b,
                    "draw one from another player's available box");
                Assert(!engine.TransactConsumable(a, position, take, now + 3, out applied).Success, "stale box quantity");
                var use = new ModConsumable.Request { Op = 3, Id = Guid.NewGuid(), PrefabIndex = ModConsumable.FirstUnit,
                    SourceId = unit.GrantedId, ExpectedAmount = 1 };
                Assert(!engine.TransactConsumable(a, position, use, now + 4, out applied).Success, "wrong hand");
                Assert(engine.TransactConsumable(b, position, use, now + 5, out applied).Success && applied &&
                    db.Items[unit.GrantedId].Placement == ItemPlacementKind.Tombstone, "consume held item");
                Assert(engine.TransactConsumable(b, position, use, now + 6, out applied).Success && !applied,
                    "cached receipt without second consumption");
            }
            Assert(!engine.TransactConsumable(a, position, new ModConsumable.Request { Op = 2, Id = Guid.NewGuid(),
                PrefabIndex = ModConsumable.FirstBox, SourceId = id, ExpectedAmount = 1 }, now + 7, out _).Success,
                "no ninth item");
            Assert(db.LastOperationId == 17 && db.Items.Count == 9, "no extra mutations");
        }

        // Each merchant sells its own four colours for its regional currency.
        // An unsuccessful purchase cannot lock out the next customer.
        var catalog = Seed();
        using (var wal = new WalJournal(Path.Combine(tempRoot, "consumable-merchants")))
        {
            wal.OpenAndScan(0, out _);
            var engine = new EconomyEngine(catalog, wal, new ReceiptCache());
            var wallet = catalog.Players[a].Currencies;
            var ports = new[] { 0, 9, 15 };
            for (int region = 0; region < ports.Length; region++)
            for (int color = 0; color < 4; color++)
            {
                int port = ports[region];
                var pos = ModConsumable.MerchantAnchor(port);
                var order = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, ExpectedAmount = 8,
                    PrefabIndex = ModConsumable.FirstBox + color,
                    OfferKey = FormattableString.Invariant($"{port}:{color}:{pos.x:R}:{pos.y:R}:{pos.z:R}") };
                wallet[region] = 79;
                Assert(!engine.TransactConsumable(a, pos, order, now, out _).Success && wallet[region] == 79,
                    "insufficient local currency");
                wallet[region] = 80;
                order.Id = Guid.NewGuid();
                Assert(!engine.TransactConsumable(a, Vector3.zero, order, now, out _).Success && wallet[region] == 80,
                    "remote purchase refused");
                order.Id = Guid.NewGuid();
                var result = engine.TransactConsumable(a, pos, order, now, out _);
                Assert(result.Success && wallet[region] == 0 && catalog.Items[result.GrantedId].PrefabIndex == order.PrefabIndex &&
                    catalog.Items[result.GrantedId].Health == 1, "merchant shelf, colour and local currency");
                catalog.ReleaseDisconnectedPlayerHands(a);
            }
            Assert(engine.PendingConsumableShelves(now + 1000).Length == 12 &&
                engine.PendingConsumableShelves(now + ModConsumable.RestockMs).Length == 0, "independent shelf deadlines");
        }

        var recovered = Seed();
        using (var wal = new WalJournal(directory))
        {
            wal.OpenAndScan(0, out var events);
            var engine = new EconomyEngine(recovered, wal, new ReceiptCache());
            Assert(engine.WalTx.ReplayAll(events) == 17 && engine.WalTx.ReplayAll(events) == 0 &&
                recovered.Items[id].Amount == 0 && recovered.Players[a].Currencies[0] == 30 &&
                engine.PendingConsumableShelves(now + 100).Length == 1, "WAL replay");
            Assert(engine.TransactConsumable(a, position, sale, now + 101, out var applied).GrantedId == id &&
                !applied, "no replayed charge");
            var snapshot = new WorldDatabase();
            snapshot.LoadWorldState(recovered.SerializeWorldState());
            Assert(snapshot.Items[id].Amount == 0 && new EconomyEngine(snapshot, wal, new ReceiptCache())
                .PendingConsumableShelves(now + 999).Length == 1, "checkpoint stock and empty box");
            Assert(engine.TransactConsumable(b, position, sale, now + ModConsumable.RestockMs, out applied).Success &&
                applied && recovered.Crews[crew].Treasury[0] == 70 && recovered.Players[b].Currencies[0] == 0,
                "restock and debit shared treasury");
        }
    }
}
