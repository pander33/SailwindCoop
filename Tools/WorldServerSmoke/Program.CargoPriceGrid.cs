using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCargoPriceGrid(string temp)
    {
        const string assembly = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string settings = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string world = Path.Combine(temp, "cargo-price-grid");
        Directory.CreateDirectory(world);
        string file = Path.Combine(world, CargoTradeCatalog.FileName);
        // Synthetic fixed prices exercise server behavior only; not EO market data.
        string json = @"{""Format"":1,""GameBuild"":""fixture"",""GameVersion"":""fixture1"",
            ""AssemblySha256"":""" + assembly + @""",
            ""Provider"":{""Kind"":""PriceGridV1"",""ModGuid"":""DogEggz.EconomyOverhaul"",""ModVersion"":""1.2.4"",
            ""AssemblySha256"":""" + assembly + @""",""SettingsSha256"":""" + settings + @"""},
            ""PriceCap"":100,""PositivePriceMult"":0.2,""NegativePriceMult"":0.1,""FX"":[1,1,1,1],
            ""Ports"":[{""PortId"":0,""Currency"":0,""X"":-43635,""Y"":3,""Z"":-44085,
            ""SpawnX"":-43635,""SpawnY"":4,""SpawnZ"":-44085,""Qx"":0,""Qy"":0,""Qz"":0,""Qw"":1,
            ""WarehouseX"":-43634,""WarehouseY"":3,""WarehouseZ"":-44085,
            ""TriggerX"":-43634,""TriggerY"":3,""TriggerZ"":-44085,""TriggerSizeX"":12,""TriggerSizeY"":10,""TriggerSizeZ"":10,
            ""Goods"":[{""Good"":10,""Prefab"":10,""Production"":5,""PurchaseLimit"":0,""BasePrice"":200,""Variation"":1,
            ""Amount"":8,""Health"":1,""MinAmount"":8,""MinHealth"":1,""Buyable"":true,
            ""PriceSteps"":[{""Stock"":4,""Buy"":140,""Sell"":90},{""Stock"":5,""Buy"":120,""Sell"":80},{""Stock"":6,""Buy"":100,""Sell"":60}]}]}]}";
        File.WriteAllText(file, json);
        var catalog = CargoTradeCatalog.Read(file);
        string invalid = Path.Combine(world, "gap.json");
        File.WriteAllText(invalid, json.Replace(@"""Stock"":6", @"""Stock"":7"));
        bool failed = false;
        try { CargoTradeCatalog.Read(invalid); }
        catch (InvalidDataException) { failed = true; }
        Assert(failed, "price grid cannot interpolate across missing verified rows");

        // Combine two goods and two markets, retaining the original pilot's
        // narrow contract unless the operator explicitly opts into MultiMarket.
        int begin = json.IndexOf(@"{""PortId"":0", StringComparison.Ordinal);
        int start = json.IndexOf(@"{""Good"":10", StringComparison.Ordinal);
        var secondGood = json.Substring(start, json.Length - 4 - start)
            .Replace(@"""Good"":10", @"""Good"":11").Replace(@"""Prefab"":10", @"""Prefab"":11")
            .Replace(@"""Buy"":120", @"""Buy"":130");
        var destination = json.Substring(begin, json.Length - 2 - begin)
            .Replace(@"""PortId"":0", @"""PortId"":1").Replace("-43635", "-49032").Replace("-43634", "-49031")
            .Replace("-44085", "-42919").Replace(@"""Sell"":80", @"""Sell"":150");
        json = json.Insert(json.Length - 2, "," + destination).Insert(json.Length - 4, "," + secondGood);
        File.WriteAllText(invalid, json);
        failed = false;
        try { CargoTradeCatalog.Read(invalid); }
        catch (InvalidDataException) { failed = true; }
        Assert(failed, "legacy pilot requires one port/good unless explicitly expanded");
        json = json.Replace(@"""Kind"":""PriceGridV1""", @"""Kind"":""PriceGridV1"",""MultiMarket"":true");
        File.WriteAllText(file, json);
        catalog = CargoTradeCatalog.Read(file);

        var config = new ServerConfig { WorldId = "cargo-grid", Port = 0, ShareMods = false,
            AuthoritativeCargoTrade = true, UseRealStarterWorld = false };

        // This is a valid, otherwise pinnable catalog in a fresh directory.
        // The rejected startup must not create even a staging checkpoint, WAL,
        // lock or template, or alter the two existing test fixtures.
        byte[] beforeRejectedBoot = File.ReadAllBytes(file);
        string[] initialEntries = Directory.GetFileSystemEntries(world).OrderBy(x => x).ToArray();
        config.OwnerBoundFinancedCargo = true;
        bool refusedMixedModes = false;
        try { using var conflicts = new WorldServerHost(world, new NullTransport(), config); }
        catch (InvalidDataException e) { refusedMixedModes = e.Message == ServerConfig.IncompatibleCargoModes; }
        Assert(refusedMixedModes, "Mixed owner-bound loans/server checkout must report their native incompatibility");
        Assert(initialEntries.SequenceEqual(Directory.GetFileSystemEntries(world).OrderBy(x => x)) &&
            beforeRejectedBoot.SequenceEqual(File.ReadAllBytes(file)),
            "Rejected mixed modes must not write a catalog pin, checkpoint, WAL, lock or template");
        // Correcting the config should still activate the valid catalog as a
        // fresh pilot in the same directory; no orphan pin or migration needed.
        config.OwnerBoundFinancedCargo = false;
        var client = IdentityCrypto.GenerateIdentity();
        var observer = IdentityCrypto.GenerateIdentity();
        var capabilities = new[] { new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
            Version = CargoPriceGridProvider.EconomyOverhaulVersion, FeatureFlags = (ulong)(ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets) } };
        var oldCapabilities = new[] { capabilities[0] };
        capabilities[0] = new ModCapabilityEntry { Guid = oldCapabilities[0].Guid, Version = oldCapabilities[0].Version,
            FeatureFlags = oldCapabilities[0].FeatureFlags | (ulong)ModFeatures.EconomyCargoCondition124 };
        byte mode = HelloExtMsg.ModeFlagCargoTrade | HelloExtMsg.ModeFlagCargoPriceGrid;
        var transport = new ModApiSmokeTransport();
        var position = catalog.Ports[0].Anchor;
        var buy = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
            Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } } };
        CargoTradeCommitMsg buyCommit;
        uint itemId;
        using (var host = new WorldServerHost(world, transport, config))
        {
            AuthenticateModClient(host, transport, 70, client, "Wrong settings", null, out bool rejected, capabilities, mode,
                "fixture1", assembly, assembly);
            Assert(rejected, "client must match pinned EO DLL and settings");
            AuthenticateModClient(host, transport, 71, client, "Legacy", null, out rejected, capabilities,
                HelloExtMsg.ModeFlagCargoTrade, "fixture1");
            Assert(rejected, "vanilla cargo client does not get pilot authority");
            AuthenticateModClient(host, transport, 74, client, "Old EO adapter", null, out rejected, oldCapabilities, mode,
                "fixture1", assembly, settings);
            Assert(rejected, "multi-market world does not admit a leader that cannot report cargo condition");
            uint buyer = AuthenticateModClient(host, transport, 72, client, "Buyer", null, out rejected, capabilities, mode,
                "fixture1", assembly, settings);
            Assert(!rejected && transport.Sent.Any(s => s.SessionId == 72 && s.Msg is HelloExtAckMsg m && m.Mode == 1 &&
                (m.ServerFlags & (uint)(HelloExtServerFlags.CargoPriceGrid | HelloExtServerFlags.VerifiedCargoCondition)) ==
                    (uint)(HelloExtServerFlags.CargoPriceGrid | HelloExtServerFlags.VerifiedCargoCondition)),
                "matching pilot negotiation advertises world-wide EO cargo authority to clients");
            uint peer = AuthenticateModClient(host, transport, 73, observer, "Observer", null, out rejected, capabilities, mode,
                "fixture1", assembly, settings);
            Assert(!rejected, "second pilot client admitted");
            SendModWireMsg(host, 72, new PlayerStateMsg { NetId = buyer, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            SendModWireMsg(host, 73, new PlayerStateMsg { NetId = peer, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var first = host.Database.Players[client.PlayerId];
            var second = host.Database.Players[observer.PlayerId];
            host.Economy.ResolveActiveWallet(first, out _)[0] = 1000;
            host.Economy.ResolveActiveWallet(second, out _)[0] = 1000;
            host.WriteEmbeddedCheckpoint();

            transport.Sent.Clear();
            SendModWireMsg(host, 72, buy);
            var quote = transport.Sent.Where(p => p.SessionId == 72).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == 120 &&
                host.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 0 }).Goods.Single(g => g.GoodId == 10).CurrentPrice == 120,
                "trade read model matches exact provider buy quote");
            var nextBuy = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } } };
            SendModWireMsg(host, 73, nextBuy);
            var competing = transport.Sent.Where(p => p.SessionId == 73).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(competing.Code == CargoTxCode.Ok && competing.NetCost == 120, "both clients quoted last verified unit");
            buyCommit = new CargoTradeCommitMsg { RequestId = buy.RequestId, QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch };
            SendModWireMsg(host, 72, buyCommit);
            var receipt = transport.Sent.Where(p => p.SessionId == 72).Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single();
            itemId = receipt.GrantedIds.Single();
            Assert(receipt.NetCost == 120 && host.Economy.ResolveActiveWallet(first, out _)[0] == 880 &&
                host.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 0 }).Goods.Single(g => g.GoodId == 10).Supply == 4 &&
                host.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 0 }).Goods.Single(g => g.GoodId == 10).CurrentPrice == MarketGoodsDto.UnavailablePrice &&
                host.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 2 }).Goods.Length == 0,
                "server atomically applies stock/debit; no vanilla price outside pilot");
            SendModWireMsg(host, 73, new MarketQueryMsg { PortId = 0, RequestId = 123 });
            var view = transport.Sent.Where(p => p.SessionId == 73).Select(p => p.Msg).OfType<MarketSnapshotMsg>()
                .Single(x => x.RequestId == 123);
            Assert(view.PortRevision == receipt.PortRevision &&
                view.Goods.Single(x => x.GoodId == 10).CurrentPrice == MarketGoodsDto.UnavailablePrice &&
                view.Goods.Single(x => x.GoodId == 11).CurrentPrice == 130 &&
                host.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 1 }).Goods.Single().Supply == 5,
                "another player's book sees the debit without mutating unrelated goods or ports");
            var book = new CargoMarketView();
            var initial = book.Query(0);
            var old = new MarketSnapshotMsg { PortId = 0, PortRevision = 1, RequestId = initial.RequestId,
                Goods = new[] { new MarketGoodsDto { GoodId = 10, Supply = 5, CurrentPrice = 120 } } };
            var push = new MarketSnapshotMsg { PortId = 0, PortRevision = view.PortRevision, Goods = view.Goods };
            Assert(book.Apply(push) && !book.Apply(old) && book.Find(10).CurrentPrice == MarketGoodsDto.UnavailablePrice &&
                book.Find(11).CurrentPrice == 130, "a late query cannot roll back a newer pushed price or stock");
            var remote = book.Query(1);
            Assert(!book.Loaded && !book.Apply(push) && book.Apply(host.QueryAuthoritativeCargoMarket(remote)) &&
                book.Find(10).Supply == 5 && book.Find(11) == null, "book isolates ports and goods");
            book.Close();
            Assert(!book.Apply(push) && !book.Loaded, "a closed book ignores server pushes");
            var reopening = book.Query(0);
            Assert(!book.Apply(old) && book.Apply(host.QueryAuthoritativeCargoMarket(reopening)),
                "old replies are discarded across close and reopen");
            Assert(!book.Apply(new MarketSnapshotMsg { PortId = 0, PortRevision = view.PortRevision + 1,
                Goods = new[] { view.Goods[0], view.Goods[0] } }) && book.Revision == view.PortRevision,
                "malformed book does not partially mutate stock");
            SendModWireMsg(host, 73, new CargoTradeCommitMsg
            { RequestId = nextBuy.RequestId, QuoteId = competing.QuoteId, WorldEpoch = host.Database.WorldEpoch });
            Assert(transport.Sent.Where(p => p.SessionId == 73).Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single().Code != CargoTxCode.Ok &&
                host.Economy.ResolveActiveWallet(second, out _)[0] == 1000, "competing checkout does not charge for unavailable stock");
            var legacyLeader = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, NetId = buyer,
                ModFeatures = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.EconomicEvents };
            Assert(!host.ModCompat.HandleModMessage(new FinancedCargoMsg { Enabled = true, InstanceIds = Array.Empty<int>() },
                legacyLeader, transport, new[] { legacyLeader }) &&
                !host.ModCompat.HandleModMessage(new EconomyStateMsg { VanillaStock = false },
                    legacyLeader, transport, new[] { legacyLeader }), "legacy EO ledger writes are disabled in this pilot");
            host.SimulateCrashDispose();
        }
        using (var restored = new WorldServerHost(world, new ModApiSmokeTransport(), config))
        {
            var first = restored.Database.Players[client.PlayerId];
            Assert(restored.Economy.CommitCargo(catalog, client.PlayerId, position, buyCommit, 2_000, out bool applied, out _, out _).GrantedIds.Single() == itemId &&
                !applied && restored.Economy.ResolveActiveWallet(first, out _)[0] == 880,
                "paid grant, stock, and duplicate receipt survive journal replay");
            var paid = restored.Database.Items[itemId];
            paid.LocalPos = catalog.Ports[0].Warehouse;
            var sell = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                Sales = new[] { new CargoSellLine { ItemId = itemId, Revision = paid.ItemRevision } } };
            var savedValues = paid.ExtraValues;
            ulong opBeforeConditionCheck = restored.Database.LastOperationId;
            uint revisionBeforeConditionCheck = paid.ItemRevision;
            Assert(restored.Economy.QuoteCargo(catalog, client.PlayerId, position, sell, 1998).Code != CargoTxCode.Ok &&
                restored.Database.LastOperationId == opBeforeConditionCheck && paid.ItemRevision == revisionBeforeConditionCheck &&
                restored.Economy.ResolveActiveWallet(first, out _)[0] == 880 &&
                paid.Placement == ItemPlacementKind.WorldShore,
                "unknown condition cannot get full payout or mutate item, wallet or WAL");
            paid.ExtraValues = new EoCargoCondition(99, 0, 0, 0).Append(savedValues);
            Assert(restored.Economy.QuoteCargo(catalog, client.PlayerId, position, sell, 1999).Code != CargoTxCode.Ok,
                "undamaged vanilla health cannot launder water-damaged EO cargo");
            paid.ExtraValues = new EoCargoCondition(100, 0, 0, 0).Append(savedValues);
            var quote = restored.Economy.QuoteCargo(catalog, client.PlayerId, position, sell, 2000);
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == -90, "EO grid sells at verified pre-trade stock, not vanilla post-trade");
            paid.ExtraValues = savedValues;
            var noCondition = restored.Economy.CommitCargo(catalog, client.PlayerId, position, new CargoTradeCommitMsg
            { RequestId = sell.RequestId, QuoteId = quote.QuoteId, WorldEpoch = restored.Database.WorldEpoch },
                2010, out applied, out _, out _);
            Assert(!applied && noCondition.Code != CargoTxCode.Ok && restored.Database.LastOperationId == opBeforeConditionCheck &&
                restored.Economy.ResolveActiveWallet(first, out _)[0] == 880 &&
                paid.Placement == ItemPlacementKind.WorldShore,
                "commit rechecks condition without any new debit, stock change or item tombstone");
            paid.ExtraValues = new EoCargoCondition(100, 0, 0, 0).Append(savedValues);
            var arrival = catalog.Ports[1];
            paid.LocalPos = arrival.Warehouse;
            sell.PortId = 1;
            sell.RequestId = Guid.NewGuid();
            quote = restored.Economy.QuoteCargo(catalog, client.PlayerId, arrival.Anchor, sell, 2050);
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == -150, "sale uses destination observations");
            var result = restored.Economy.CommitCargo(catalog, client.PlayerId, arrival.Anchor, new CargoTradeCommitMsg
            { RequestId = sell.RequestId, QuoteId = quote.QuoteId, WorldEpoch = restored.Database.WorldEpoch }, 2100, out applied, out _, out _);
            Assert(applied && result.SoldIds.Single() == itemId && restored.Economy.ResolveActiveWallet(first, out _)[0] == 1030,
                "one server credit for previously purchased qualified cargo");
            restored.WriteEmbeddedCheckpoint();
        }
        using (var again = new WorldServerHost(world, new ModApiSmokeTransport(), config))
        {
            Assert(again.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 1 }).Goods.Single().Supply == 6 &&
                again.QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = 0 }).Goods.Single(g => g.GoodId == 10).Supply == 4 &&
                again.Economy.ResolveActiveWallet(again.Database.Players[client.PlayerId], out _)[0] == 1030,
                "independent market revisions and round-trip wallet survive checkpoint");
        }
    }
}
