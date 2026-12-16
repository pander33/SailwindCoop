using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void WriteTradeBackupFixture(string catalogFile)
    {
        // Synthetic fixture for transactions only. Production requires the
        // separately exported installed-game catalog and pinned version.
        File.WriteAllText(catalogFile, @"{""Format"":1,""GameBuild"":""fixture"",""GameVersion"":""fixture1"",
            ""AssemblySha256"":""0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"",
            ""PriceCap"":100,""PositivePriceMult"":0.2,""NegativePriceMult"":0.1,""FX"":[1,1,1,1],
            ""Ports"":[{""PortId"":0,""Currency"":0,""X"":-43635,""Y"":3,""Z"":-44085,
            ""SpawnX"":-43635,""SpawnY"":4,""SpawnZ"":-44085,""Qx"":0,""Qy"":0,""Qz"":0,""Qw"":1,
            ""WarehouseX"":-43634,""WarehouseY"":3,""WarehouseZ"":-44085,
            ""TriggerX"":-43634,""TriggerY"":3,""TriggerZ"":-44085,
            ""TriggerSizeX"":12,""TriggerSizeY"":10,""TriggerSizeZ"":10,
            ""Goods"":[
            {""Good"":10,""Prefab"":10,""Production"":25,""PurchaseLimit"":0,""BasePrice"":200,""Variation"":1,
            ""Amount"":8,""Health"":1,""MinAmount"":8,""MinHealth"":0,""Buyable"":true},
            {""Good"":11,""Prefab"":11,""Production"":15,""PurchaseLimit"":0,""BasePrice"":300,""Variation"":1,
            ""Amount"":8,""Health"":1,""MinAmount"":8,""MinHealth"":0,""Buyable"":true}]}]}");
    }

    private static void TestCargoCheckoutRoute(string temp)
    {
        string world = Path.Combine(temp, "cargo-checkout");
        Directory.CreateDirectory(world);
        string catalogFile = Path.Combine(world, CargoTradeCatalog.FileName);
        WriteTradeBackupFixture(catalogFile);
        var config = new ServerConfig { WorldId = "cargo-smoke", Port = 0, ShareMods = false,
            AuthoritativeCargoTrade = true, UseRealStarterWorld = false };
        string restored = Path.Combine(temp, "cargo-existing-world");
        using (var old = new WorldServerHost(restored, new ModApiSmokeTransport(),
            new ServerConfig { Port = 0, WorldId = "cargo-existing", UseRealStarterWorld = false, ShareMods = false }))
            old.WriteEmbeddedCheckpoint();
        File.Copy(catalogFile, Path.Combine(restored, CargoTradeCatalog.FileName));
        var existingConfig = new ServerConfig { Port = 0, WorldId = "cargo-existing", UseRealStarterWorld = false, ShareMods = false,
            AuthoritativeCargoTrade = true };
        try
        {
            using var refused = new WorldServerHost(restored, new ModApiSmokeTransport(), existingConfig);
            throw new Exception("Existing world activated without explicit stock reseed approval.");
        }
        catch (InvalidDataException ex)
        {
            Assert(ex.Message.Contains("AllowCargoMarketReseed"), "requires explicit existing-world reseed");
        }
        existingConfig.AllowCargoMarketReseed = true;
        using (var activation = new WorldServerHost(restored, new ModApiSmokeTransport(), existingConfig))
            Assert(activation.CargoTradeActive, "approved reseed pins catalog");
        existingConfig.AllowCargoMarketReseed = false;
        using (var reopened = new WorldServerHost(restored, new ModApiSmokeTransport(), existingConfig))
            Assert(reopened.CargoTradeActive, "no repeat reseed needed");
        existingConfig.AuthoritativeCargoTrade = false;
        try
        {
            using var refused = new WorldServerHost(restored, new ModApiSmokeTransport(), existingConfig);
            throw new Exception("Existing pinned market silently downgraded.");
        }
        catch (InvalidDataException ex)
        {
            Assert(ex.Message.Contains("pre-migration backup"), "catalog feature cannot be silently disabled");
        }
        var client = IdentityCrypto.GenerateIdentity();
        var observer = IdentityCrypto.GenerateIdentity();
        var catalog = CargoTradeCatalog.Read(catalogFile);
        var position = catalog.Ports[0].Anchor;
        var sold = new ItemRecord { ItemId = 45, PrefabIndex = 11, Amount = 8, Health = 1,
            LocalPos = catalog.Ports[0].Warehouse, LastConfirmedPos = catalog.Ports[0].Warehouse,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = client.PlayerId };
        var order = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
            Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 2 } },
            Sales = new[] { new CargoSellLine { ItemId = sold.ItemId, Revision = sold.ItemRevision } } };
        CargoTradeCommitMsg confirm;
        CargoTradeReceiptMsg receipt;
        int balanceAfter;
        Guid crewId = Guid.NewGuid();
        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, config))
        {
            AuthenticateModClient(host, transport, 69, client, "Old client", null, out bool rejected);
            Assert(rejected, "legacy client cannot enter an authoritative cargo world");
            uint buyer = AuthenticateModClient(host, transport, 70, client, "Buyer", null, out rejected,
                extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected && transport.Sent.Where(s => s.SessionId == 70).Select(s => s.Msg)
                .OfType<HelloExtAckMsg>().Any(m => m.Mode != 0 &&
                    (m.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoTrade) != 0), "cargo capability advertised");
            uint peer = AuthenticateModClient(host, transport, 71, observer, "Observer", null, out rejected,
                extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected, "second client admitted");
            SendModWireMsg(host, 70, new PlayerStateMsg { NetId = buyer, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            SendModWireMsg(host, 71, new PlayerStateMsg { NetId = peer, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var player = host.Database.Players[client.PlayerId];
            var crew = new CrewRecord { CrewId = crewId, IsExplicitTeam = true,
                UseSharedTreasury = true, Treasury = new[] { 2000, 0, 0, 0 } };
            crew.MemberPlayerIds.Add(player.PlayerId);
            player.CrewId = crewId;
            host.Database.Crews.Add(crewId, crew);
            host.Database.Items[sold.ItemId] = sold;
            host.WriteEmbeddedCheckpoint();

            transport.Sent.Clear();
            SendModWireMsg(host, 71, order);
            Assert(transport.Sent.Where(s => s.SessionId == 71).Select(s => s.Msg)
                .OfType<CargoTradeQuoteMsg>().Single().Code == CargoTxCode.Rejected,
                "physical access does not confer sale rights");
            sold.LocalPos = catalog.Ports[0].Warehouse + new Vector3(10, 0, 0);
            SendModWireMsg(host, 70, order);
            Assert(transport.Sent.Where(p => p.SessionId == 70).Select(s => s.Msg)
                .OfType<CargoTradeQuoteMsg>().Single().Code == CargoTxCode.Rejected,
                "nearby cargo outside the warehouse trigger does not qualify");
            sold.LocalPos = catalog.Ports[0].Warehouse;
            // Cart IDs and market IDs are different namespaces, even if the
            // values match. Non-strict vanilla checkout cannot sell storage.
            foreach (string storage in new[] { "inv:100", "inv:104", "parent:201", "parent:201;inv:100" })
            {
                sold.SceneKey = storage;
                transport.Sent.Clear();
                SendModWireMsg(host, 70, order);
                Assert(transport.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single().Code == CargoTxCode.Rejected,
                    "nonstrict merchant cannot buy cargo stored in " + storage);
            }
            // The vanilla import format keeps a house/scene attachment in
            // SceneKey. Generic pose/spawn messages do not prove a withdrawal.
            sold.SceneKey = sold.LastConfirmedSceneKey = "parent:201";
            uint leader = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(buyer)).LeaderNetId;
            uint leaderSession = leader == buyer ? 70u : 71u;
            SendModWireMsg(host, leaderSession, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item,
                InstanceId = (int)sold.ItemId, PrefabIndex = sold.PrefabIndex, Sold = true,
                Pos = sold.LocalPos, Rot = Quaternion.identity, Frame = CoordFrame.World,
                Amount = sold.Amount, Health = sold.Health, Revision = sold.ItemRevision });
            var pose = new ItemStateMsg { InstanceId = (int)sold.ItemId, PrefabIndex = sold.PrefabIndex, Sold = true,
                Pos = sold.LocalPos, Rot = Quaternion.identity, Frame = CoordFrame.World,
                Amount = sold.Amount, Health = sold.Health, Revision = sold.ItemRevision + 1 };
            SendModWireMsg(host, leaderSession, pose);
            Assert(sold.SceneKey == "parent:201" && sold.LastConfirmedSceneKey == "parent:201",
                "ordinary world spawn/pose cannot erase an imported scene-storage scope");
            transport.Sent.Clear();
            SendModWireMsg(host, 70, order);
            Assert(transport.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single().Code == CargoTxCode.Rejected,
                "anchored house cargo remains ineligible after pose replay");
            pose.HolderNetId = buyer;
            SendModWireMsg(host, leaderSession, pose);
            Assert(sold.Placement == ItemPlacementKind.PlayerHand && sold.HolderPlayerId == player.PlayerId &&
                sold.SceneKey == "" && sold.LastConfirmedSceneKey == "",
                "validated pickup releases old scene anchor and clears the stored fallback");
            pose.HolderNetId = 0;
            pose.Revision++;
            SendModWireMsg(host, leaderSession, pose);
            Assert(sold.Placement == ItemPlacementKind.WorldShore && sold.SceneKey == "",
                "player can put withdrawn cargo down on the warehouse floor");
            order.Sales = new[] { new CargoSellLine { ItemId = sold.ItemId, Revision = sold.ItemRevision } };
            sold.SceneKey = "Port_0"; // ordinary world scene labels are not storage
            var moved = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = order.PortId,
                Currency = order.Currency, Sales = order.Sales, Buys = order.Buys };
            transport.Sent.Clear();
            SendModWireMsg(host, 70, moved);
            var movableQuote = transport.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(movableQuote.Code == CargoTxCode.Ok, "loose warehouse cargo is still quotable");
            var beforeStorage = host.Database.LastOperationId;
            sold.SceneKey = "inv:100";
            SendModWireMsg(host, 70, new CargoTradeCommitMsg { RequestId = moved.RequestId,
                QuoteId = movableQuote.QuoteId, WorldEpoch = host.Database.WorldEpoch });
            Assert(transport.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single().Code == CargoTxCode.Rejected &&
                host.Database.LastOperationId == beforeStorage && crew.Treasury[0] == 2000 &&
                sold.Placement == ItemPlacementKind.WorldShore,
                "moving to storage invalidates an existing quote without settling the item or wallet");
            sold.SceneKey = "Port_0";
            transport.Sent.Clear();
            SendModWireMsg(host, 70, order);
            var quote = transport.Sent.Where(p => p.SessionId == 70).Select(s => s.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(quote.Code == CargoTxCode.Ok && quote.PortRevision == 1 && crew.Treasury[0] == 2000,
                "quote has not mutated wallet or cargo");
            confirm = new CargoTradeCommitMsg { RequestId = order.RequestId, QuoteId = quote.QuoteId,
                WorldEpoch = host.Database.WorldEpoch };
            var other = host.Database.Players[observer.PlayerId];
            host.Economy.ResolveActiveWallet(other, out _)[0] = 1000;
            var competing = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } } };
            SendModWireMsg(host, 71, competing);
            var prior = transport.Sent.Where(s => s.SessionId == 71).Select(s => s.Msg)
                .OfType<CargoTradeQuoteMsg>().Last();
            Assert(prior.Code == CargoTxCode.Ok && prior.PortRevision == 1, "concurrent actor sees same stock revision");
            ulong before = host.Database.LastOperationId;
            SendModWireMsg(host, 70, confirm);
            receipt = transport.Sent.Where(p => p.SessionId == 70).Select(s => s.Msg).OfType<CargoTradeReceiptMsg>().Single();
            balanceAfter = 2000 - quote.NetCost;
            Assert(receipt.Code == CargoTxCode.Ok && receipt.GrantedIds.Length == 2 &&
                receipt.SoldIds.SequenceEqual(new uint[] { sold.ItemId }) && receipt.PortRevision == 2 &&
                host.Database.LastOperationId == before + 1 && crew.Treasury[0] == balanceAfter, "one durable settlement");
            Assert(transport.Sent.Any(s => s.SessionId == 71 && s.Msg is DespawnObjectMsg remove && remove.InstanceId == sold.ItemId) &&
                transport.Sent.Where(s => s.SessionId == 71).Select(s => s.Msg).OfType<SpawnObjectMsg>()
                    .Count(s => receipt.GrantedIds.Contains((uint)s.InstanceId) && s.Sold && s.PrefabIndex == 10) == 2,
                "observer sees one projection per affected item");
            SendModWireMsg(host, 71, new CargoTradeCommitMsg { RequestId = competing.RequestId,
                QuoteId = prior.QuoteId, WorldEpoch = confirm.WorldEpoch });
            Assert(transport.Sent.Where(s => s.SessionId == 71).Select(s => s.Msg).OfType<CargoTradeReceiptMsg>()
                .Single().Code == CargoTxCode.StaleQuote && host.Database.LastOperationId == before + 1 &&
                host.Economy.ResolveActiveWallet(other, out _)[0] == 1000, "stale quote cannot apply after stock changed");
            transport.Sent.Clear();
            SendModWireMsg(host, 70, confirm);
            Assert(transport.Sent.Select(s => s.Msg).OfType<CargoTradeReceiptMsg>().Single().OperationId == receipt.OperationId &&
                !transport.Sent.Any(s => s.Msg is SpawnObjectMsg || s.Msg is DespawnObjectMsg) && crew.Treasury[0] == balanceAfter,
                "retry only returns prior receipt");
            transport.Sent.Clear();
            SendModWireMsg(host, 71, new MarketQueryMsg { PortId = 0 });
            var market = transport.Sent.Where(s => s.SessionId == 71).Select(s => s.Msg).OfType<MarketSnapshotMsg>().Single();
            Assert(market.PortRevision == 2 && market.Goods.Single(g => g.GoodId == 10).Supply == 23 &&
                market.Goods.Single(g => g.GoodId == 11).Supply == 16, "canonical market stock updates together");

            // No checkpoint after purchase: restart must recover wallet, stock,
            // receipt and item records from that single committed WAL entry.
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var reopened = new WorldServerHost(world, transport, config))
        {
            Assert(reopened.Database.Crews[crewId].Treasury[0] == balanceAfter &&
                reopened.Database.Items[sold.ItemId].Placement == ItemPlacementKind.Tombstone &&
                receipt.GrantedIds.All(id => reopened.Database.Items[id].Amount == 8), "WAL restores all cargo facts");
            AuthenticateModClient(reopened, transport, 70, client, "Buyer", null, out bool rejected,
                extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected, "buyer rejoins");
            SendModWireMsg(reopened, 70, new CargoTradeStatusMsg { RequestId = order.RequestId, WorldEpoch = confirm.WorldEpoch });
            var found = transport.Sent.Where(s => s.SessionId == 70).Select(s => s.Msg).OfType<CargoTradeReceiptMsg>().Last();
            Assert(found.OperationId == receipt.OperationId && found.GrantedIds.SequenceEqual(receipt.GrantedIds),
                "authoritative status after restart");
            reopened.WriteEmbeddedCheckpoint();
        }
        using (var reopened = new WorldServerHost(world, new ModApiSmokeTransport(), config))
        {
            Assert(!reopened.Receipts.TryGet(client.PlayerId, order.RequestId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 25 * 3600000L, out _),
                "ordinary short-lived receipt cache does not retain this trade");
            var found = reopened.Economy.CargoStatus(client.PlayerId, confirm.WorldEpoch, order.RequestId);
            Assert(found.OperationId == receipt.OperationId &&
                reopened.Economy.CargoStatus(client.PlayerId, confirm.WorldEpoch + 1, order.RequestId).Code == CargoTxCode.Conflict,
                "durable index after checkpoint independent of the cache and world epoch");
        }
    }
}
