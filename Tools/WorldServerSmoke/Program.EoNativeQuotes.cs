using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestEoNativeQuotes(string temp, bool current = false)
    {
        const string assembly = CargoPriceGridProvider.ReleasedEoDigest;
        const string settings = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string world = Path.Combine(temp, current ? "eo-native-quote-107" : "eo-native-quote");
        Directory.CreateDirectory(world);
        string file = Path.Combine(world, CargoTradeCatalog.FileName);
        // Synthetic integer observations only: tests the real host entry path,
        // not the EO binary's quote arithmetic in Unity.
        string rows = string.Join(",", Enumerable.Range(0, 61).Select(i =>
            $@"{{""Stock"":{i},""Buy"":{100-i},""Sell"":{90-i}}}"));
        string json = @"{""Format"":1,""GameBuild"":""27229928"",""GameVersion"":""1.0.2"",
            ""AssemblySha256"":""" + CargoPriceGridProvider.GameAssemblyDigest + @""",
            ""Provider"":{""Kind"":""NativeQuotesV2"",""FxDay"":5,""ModGuid"":""DogEggz.EconomyOverhaul"",""ModVersion"":""1.2.4"",
            ""AssemblySha256"":""" + assembly + @""",""SettingsSha256"":""" + settings + @"""},
            ""PriceCap"":100,""PositivePriceMult"":0.2,""NegativePriceMult"":0.1,""FX"":[1,1,1,1],
            ""Ports"":[{""PortId"":0,""Currency"":0,""X"":-43635,""Y"":3,""Z"":-44085,
            ""SpawnX"":-43635,""SpawnY"":4,""SpawnZ"":-44085,""Qx"":0,""Qy"":0,""Qz"":0,""Qw"":1,
            ""WarehouseX"":-43634,""WarehouseY"":3,""WarehouseZ"":-44085,
            ""TriggerX"":-43634,""TriggerY"":3,""TriggerZ"":-44085,""TriggerSizeX"":12,""TriggerSizeY"":10,""TriggerSizeZ"":10,
            ""Goods"":[{""Good"":10,""Prefab"":10,""Production"":30,""PurchaseLimit"":0,""BasePrice"":200,""Variation"":1,
            ""Amount"":8,""Health"":1,""MinAmount"":8,""MinHealth"":1,""Buyable"":true,
            ""PriceSteps"":[" + rows + @"]}]}]}";
        string released = json;
        string gameVersion = current ? "1.0.7" : "1.0.2";
        if (current)
            json = json.Replace("27229928", "27660374").Replace("1.0.2", gameVersion)
                .Replace(SailwindBuildProfile.Assembly102, SailwindBuildProfile.Assembly107)
                .Replace("NativeQuotesV2", "NativeQuotes107V1");
        File.WriteAllText(file, json);
        if (current)
        {
            foreach (var invalid in new[] {
                json.Replace("NativeQuotes107V1", "NativeQuotesV2"),
                released.Replace("NativeQuotesV2", "NativeQuotes107V1"),
                json.Replace(assembly, ModCatalog.EconomyOverhaul133Digest),
                json.Replace("1.2.4", "1.3.3"),
                json.Replace("27660374", "27456040"),
            })
            {
                string mixed = Path.Combine(world, "unqualified.json");
                File.WriteAllText(mixed, invalid);
                bool denied = false;
                try { CargoTradeCatalog.Read(mixed); } catch (InvalidDataException) { denied = true; }
                Assert(denied, "a different release pair or relabelled old catalog is never a 1.0.7 native reference");
            }
        }
        var catalog = CargoTradeCatalog.Read(file);
        string conflicting = Path.Combine(world, "credit-cannot-use-native.json");
        File.WriteAllText(conflicting, json.Insert(1, @"""CargoCredit"":{},"));
        bool creditRejected = false;
        try { CargoTradeCatalog.Read(conflicting); }
        catch (InvalidDataException ex) { creditRejected = ex.Message.Contains("Format 2"); }
        Assert(creditRejected, "native quote catalog cannot enable atomic credit with an unproved or legacy profile");
        foreach (string candidate in current ? Array.Empty<string>() : new[] {
            json.Replace("27229928", "27456040"), json.Replace("1.0.2", "1.0.3"),
            json.Replace(SailwindBuildProfile.Assembly102, SailwindBuildProfile.Assembly103),
            json.Replace("27229928", "27456040").Replace("1.0.2", "1.0.3")
                .Replace(SailwindBuildProfile.Assembly102, SailwindBuildProfile.Assembly103),
            json.Replace(@"""Format"":1", @"""Format"":""SailwindCargoAssetAuditV1""")
        })
        {
            File.WriteAllText(conflicting, candidate);
            bool excluded = false;
            try { CargoTradeCatalog.Read(conflicting); }
            catch (InvalidDataException ex)
            {
                excluded = ex.Message.Contains("Unsupported cargo catalog format") ||
                    ex.Message.Contains("Native quotes require Sailwind 1.0.2");
            }
            Assert(excluded, "mixed native source or static audit cannot replace an EO quote catalog");
        }
        var port = catalog.Ports[0];
        var settingsConfig = new ServerConfig { WorldId = "eo-native-quote", Port = 0, ShareMods = false,
            AuthoritativeCargoTrade = true, UseRealStarterWorld = false };
        var client = IdentityCrypto.GenerateIdentity();
        var legacy = IdentityCrypto.GenerateIdentity();
        const ModFeatures common = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.EconomyCargoCondition124;
        var caps = new[] { new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
            Version = CargoPriceGridProvider.EconomyOverhaulVersion, FeatureFlags = (ulong)common } };
        byte mode = HelloExtMsg.ModeFlagCargoTrade | HelloExtMsg.ModeFlagCargoPriceGrid;
        var transport = new ModApiSmokeTransport();
        uint[] bought;
        using (var host = new WorldServerHost(world, transport, settingsConfig))
        {
            AuthenticateModClient(host, transport, 70, legacy, "Only V1", null, out bool rejected, caps, mode, gameVersion, assembly, settings);
            Assert(rejected, "a legacy EO grid client cannot enter a native checkout catalog");
            caps[0].FeatureFlags |= (ulong)ModFeatures.EconomyNativeQuotes124;
            if (current)
            {
                var oldPeer = IdentityCrypto.GenerateIdentity();
                AuthenticateModClient(host, transport, 73, oldPeer, "Other source", null, out rejected, caps, mode, gameVersion, ModCatalog.EconomyOverhaul133Digest, settings);
                Assert(rejected, "current catalog does not accept a mismatched native price source even with the feature bit");
            }
            uint id = AuthenticateModClient(host, transport, 71, client, "Buyer", null, out rejected, caps, mode, gameVersion, assembly, settings);
            Assert(!rejected && transport.Sent.Any(s => s.SessionId == 71 && s.Msg is HelloExtAckMsg m &&
                (m.ServerFlags & (uint)HelloExtServerFlags.EconomyNativeQuotes124) != 0 &&
                (m.ServerFlags & (uint)HelloExtServerFlags.AtomicCargoCredit) == 0), "opt-in native checkout is not credit authority");
            SendModWireMsg(host, 71, new PlayerStateMsg { NetId = id, Frame = CoordFrame.World, Pos = port.Anchor, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[client.PlayerId], out _);
            wallet[0] = 10000;
            host.WriteEmbeddedCheckpoint();
            transport.Sent.Clear();
            var buy = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 20 } } };
            var spoofedLoan = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0, Borrow = true,
                Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } } };
            SendModWireMsg(host, 71, spoofedLoan);
            var rejectedLoan = transport.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(rejectedLoan.Code != CargoTxCode.Ok && wallet[0] == 10000, "native checkout rejects the optional finance trailer");
            transport.Sent.Clear();
            CargoTradeQuoteMsg quote;
            if (current)
            {
                int itemsBefore=host.Database.Items.Count;
                ulong opBefore=host.Database.LastOperationId;
                uint stockBefore=host.QueryAuthoritativeCargoMarket(new MarketQueryMsg{PortId=0}).PortRevision;
                SendModWireMsg(host,71,buy);
                var noLayout=transport.Sent.Where(p=>p.SessionId==71).Select(p=>p.Msg).OfType<CargoTradeQuoteMsg>().Single();
                Assert(noLayout.Code==CargoTxCode.Rejected && noLayout.Detail==CargoTxWire.BulkPlacementRefusal &&
                    wallet[0]==10000 && host.Database.Items.Count==itemsBefore && host.Database.LastOperationId==opBefore &&
                    host.QueryAuthoritativeCargoMarket(new MarketQueryMsg{PortId=0}).PortRevision==stockBefore,
                    "the actual NativeQuotes107V1 negotiated connection may not settle a naked bulk request");
                transport.Sent.Clear();
                SendModWireMsg(host, 71, new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                    Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } } });
                var single = transport.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
                Assert(single.Code == CargoTxCode.Ok && single.NetCost == 70 && wallet[0] == 10000, "1.0.7 wire quote observes an individual order without spending");
                // Exercise arithmetic/durability only. Twenty actual positions need their own warehouse proof.
                quote = host.Economy.QuoteCargo(catalog, client.PlayerId, port.Anchor, buy, 1000);
            }
            else
            {
                SendModWireMsg(host, 71, buy);
                quote = transport.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            }
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == 1590 && wallet[0] == 10000,
                "whole native basket quotes successive stock tiers without spending");
            var commit = new CargoTradeCommitMsg { RequestId = buy.RequestId, QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch };
            CargoTradeReceiptMsg receipt;
            if (current) receipt = host.Economy.CommitCargo(catalog, client.PlayerId, port.Anchor, commit, 1100, out _, out _, out _);
            else
            {
                SendModWireMsg(host, 71, commit);
                receipt = transport.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single();
            }
            bought = receipt.GrantedIds;
            Assert(receipt.Code == CargoTxCode.Ok && bought.Length == 20 && wallet[0] == 8410,
                "server commits one receipt for all twenty bought units");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new ModApiSmokeTransport(), settingsConfig))
        {
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[client.PlayerId], out _);
            Assert(wallet[0] == 8410 && host.Economy.CargoMarketSnapshot(catalog, new MarketQueryMsg { PortId = 0 })
                .Goods.Single().Supply == 10, "bulk grant and wallet replay from WAL");
            var lines = bought.Select(id =>
            {
                var item = host.Database.Items[id];
                item.LocalPos = port.Warehouse;
                item.ExtraValues = new EoCargoCondition(100, 0, 0, 0).Append(item.ExtraValues);
                return new CargoSellLine { ItemId = id, Revision = item.ItemRevision };
            }).ToArray();
            var sale = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0, Sales = lines };
            var quote = host.Economy.QuoteCargo(catalog, client.PlayerId, port.Anchor, sale, 2000);
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == -1410, "bulk sale prices per sequential pre-sale stock");
            var one = host.Database.Items[bought[0]];
            one.ItemRevision++;
            var stale = host.Economy.CommitCargo(catalog, client.PlayerId, port.Anchor, new CargoTradeCommitMsg
            { RequestId = sale.RequestId, QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch }, 2100, out bool change, out _, out _);
            Assert(!change && stale.Code != CargoTxCode.Ok && wallet[0] == 8410, "one stale cargo row rejects the complete batch");
            lines[0].Revision = one.ItemRevision;
            sale.RequestId = Guid.NewGuid();
            quote = host.Economy.QuoteCargo(catalog, client.PlayerId, port.Anchor, sale, 2200);
            var commit = new CargoTradeCommitMsg { RequestId = sale.RequestId, QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch };
            var receipt = host.Economy.CommitCargo(catalog, client.PlayerId, port.Anchor, commit, 2300, out change, out _, out _);
            Assert(change && receipt.SoldIds.Length == 20 && wallet[0] == 9820, "complete bulk sale returns one server credit");
            var retry = host.Economy.CommitCargo(catalog, client.PlayerId, port.Anchor, commit, 2400, out change, out _, out _);
            Assert(!change && retry.SoldIds.SequenceEqual(bought) && wallet[0] == 9820, "duplicating the commit cannot repeat a bulk credit");
        }
    }
}
