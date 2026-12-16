using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeCargoCredit(string temp)
    {
        const string assembly = CargoPriceGridProvider.ReleasedEoDigest;
        const string settings = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string world = Path.Combine(temp, "native-cargo-credit");
        Directory.CreateDirectory(world);
        string file = Path.Combine(world, CargoTradeCatalog.FileName);
        // Synthetic exact-format EO 1.2.4 terms. Near a rounding boundary the
        // float projection would lend 5000, while native double lends 4999.
        string json = @"{""Format"":1,""GameBuild"":""27229928"",""GameVersion"":""1.0.2"",
            ""AssemblySha256"":""" + CargoPriceGridProvider.GameAssemblyDigest + @""",
            ""Provider"":{""Kind"":""NativeQuotesV2"",""FxDay"":5,""ModGuid"":""DogEggz.EconomyOverhaul"",""ModVersion"":""1.2.4"",
            ""AssemblySha256"":""" + assembly + @""",""SettingsSha256"":""" + settings + @"""},
            ""CargoCredit"":{""Format"":2,""Ports"":[{""PortId"":0,""Level"":1,""MinimumReputation"":300,""MaximumReputation"":1199,
            ""CreditUnits"":10000,""Interest"":0.7,""LenderAccount"":0,""LenderCurrency"":0,""FxDay"":5,""SmoothRate"":0.4999999999}]},
            ""PriceCap"":100,""PositivePriceMult"":0.2,""NegativePriceMult"":0.1,""FX"":[0.4999999999,1,1,1],
            ""Ports"":[{""PortId"":0,""Currency"":0,""ReferenceReputation"":1,""X"":-43635,""Y"":3,""Z"":-44085,
            ""SpawnX"":-43635,""SpawnY"":4,""SpawnZ"":-44085,""Qx"":0,""Qy"":0,""Qz"":0,""Qw"":1,
            ""WarehouseX"":-43634,""WarehouseY"":3,""WarehouseZ"":-44085,
            ""TriggerX"":-43634,""TriggerY"":3,""TriggerZ"":-44085,""TriggerSizeX"":12,""TriggerSizeY"":10,""TriggerSizeZ"":10,
            ""Goods"":[{""Good"":10,""Prefab"":10,""Production"":5,""PurchaseLimit"":0,""BasePrice"":6000,""Variation"":1,
            ""Amount"":8,""Health"":1,""MinAmount"":8,""MinHealth"":1,""Buyable"":true,
            ""PriceSteps"":[{""Stock"":2,""Buy"":6000,""Sell"":7000},{""Stock"":3,""Buy"":6000,""Sell"":7000},
            {""Stock"":4,""Buy"":6000,""Sell"":7000},{""Stock"":5,""Buy"":6000,""Sell"":7000},
            {""Stock"":6,""Buy"":6000,""Sell"":7000}]}]}]}";
        foreach (string invalid in new[]
        {
            json.Replace(@"""CreditUnits"":10000", @"""CreditUnits"":10001"),
            json.Replace(@"""Interest"":0.7", @"""Interest"":0.6"),
            json.Replace(@"""MinimumReputation"":300", @"""MinimumReputation"":299"),
            json.Replace(@"""ReferenceReputation"":1", @"""ReferenceReputation"":2"),
            json.Replace(@"""LenderAccount"":0", @"""LenderAccount"":1"),
            json.Replace(@"""SmoothRate"":0.4999999999", @"""SmoothRate"":0.5")
        })
        {
            File.WriteAllText(file, invalid);
            bool refused = false;
            try { CargoTradeCatalog.Read(file); } catch (InvalidDataException) { refused = true; }
            Assert(refused, "native credit mismatched observations cannot be pinned");
        }
        File.WriteAllText(file, json);
        var catalog = CargoTradeCatalog.Read(file);
        Assert(catalog.Credit.Native && catalog.Rates[0] == 0.4999999999d, "double smooth FX preserved");
        var port = catalog.Ports[0];
        var cfg = new ServerConfig { WorldId = "native-cargo-credit", Port = 0, ShareMods = false,
            AuthoritativeCargoTrade = true, UseRealStarterWorld = false, PinFirstClientMods = true };
        var first = IdentityCrypto.GenerateIdentity();
        var second = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        const ModFeatures common = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.EconomyCargoCondition124 |
            ModFeatures.EconomyNativeQuotes124 | ModFeatures.AtomicCargoCredit124;
        var cap = new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
            Version = CargoPriceGridProvider.EconomyOverhaulVersion, FeatureFlags = (ulong)common };
        byte mode = HelloExtMsg.ModeFlagCargoTrade | HelloExtMsg.ModeFlagCargoPriceGrid;
        CargoTradeQuoteRequestMsg Buy(bool borrow, ushort quantity = 1) =>
            new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = port.Id, Currency = port.Currency,
                Borrow = borrow, Buys = new[] { new CargoBuyLine { Good = 10, Quantity = quantity } } };
        CargoTradeCommitMsg Confirm(WorldServerHost host, CargoTradeQuoteMsg reply) =>
            new CargoTradeCommitMsg { RequestId = reply.RequestId, QuoteId = reply.QuoteId, WorldEpoch = host.Database.WorldEpoch };
        int[] Wallet(WorldServerHost host, ClientIdentity who) =>
            host.Economy.ResolveActiveWallet(host.Database.Players[who.PlayerId], out _);
        CargoTradeCommitMsg borrow, settle;
        ulong borrowOp, settleOp;
        uint collateral;

        var server = new WorldServerHost(world, tx, cfg);
        try
        {
            AuthenticateModClient(server, tx, 80, first, "Legacy", null, out bool rejected, new[] { cap }, mode, "1.0.2", assembly, settings);
            Assert(rejected, "native checkout plus old fixed credit support alone is not admitted");
            cap.FeatureFlags |= (ulong)ModFeatures.EconomyNativeCredit124;
            uint a = AuthenticateModClient(server, tx, 81, first, "Borrower", null, out rejected, new[] { cap }, mode, "1.0.2", assembly, settings);
            Assert(!rejected && tx.Sent.Any(s=>s.SessionId==81 && s.Msg is HelloExtAckMsg m && m.Mode==1 &&
                ((HelloExtServerFlags)m.ServerFlags & (HelloExtServerFlags.EconomyNativeQuotes124 | HelloExtServerFlags.AtomicCargoCredit)) ==
                    (HelloExtServerFlags.EconomyNativeQuotes124 | HelloExtServerFlags.AtomicCargoCredit) &&
                (((ModFeatures)m.EffectiveModFeatures) & ModFeatures.EconomyNativeCredit124) != 0),
                "native prices and canonical credit are explicitly co-negotiated");
            uint b = AuthenticateModClient(server, tx, 82, second, "Other", null, out rejected, new[] { cap }, mode, "1.0.2", assembly, settings);
            Assert(!rejected, "further native credit peers join without rewriting provider pin");
            SendModWireMsg(server, 81, new PlayerStateMsg { NetId = a, Frame = CoordFrame.World, Pos = port.Anchor, Rot = Quaternion.identity });
            SendModWireMsg(server, 82, new PlayerStateMsg { NetId = b, Frame = CoordFrame.World, Pos = port.Anchor, Rot = Quaternion.identity });
            server.Tick(server.ClockMs + 500L);
            Wallet(server, first)[0] = Wallet(server, second)[0] = 10000;
            var actor = server.Database.Players[first.PlayerId];
            actor.Reputation[0] = 299;
            server.Database.Players[second.PlayerId].Reputation[0] = 300;
            // A normal client character snapshot is not the world's reputation ledger in a credit world.
            SendModWireMsg(server, 81, new PlayerCharacterStateMsg { Food = 60, Reputation = new[] { 300, 0, 0 } });
            Assert(actor.Reputation[0] == 299 && actor.Food == 60 &&
                server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Buy(true), 500).Code != CargoTxCode.Ok,
                "native admission reads canonical points, not synced character values");
            actor.Reputation[0] = 300;
            // Legacy earnings are replaced by server receipts in this profile; a negative ordinary expense still applies.
            SendModWireMsg(server, 81, new WalletDeltaMsg { Seq = 1, Delta = new[] { 1, 0, 0, 0 } });
            Assert(Wallet(server, first)[0] == 10000 && tx.Sent.Any(s => s.SessionId == 81 && s.Msg is GameplayNoticeMsg),
                "noncanonical earnings are not recorded and actor sees a notice");
            Wallet(server, first)[1] = 100;
            SendModWireMsg(server, 81, new WalletDeltaMsg { Seq = 2, Delta = new[] { 0, -1, 0, 0 } });
            Assert(Wallet(server, first)[1] == 99, "ordinary expenses remain available");
            SendModWireMsg(server, 81, new MissionRewardMsg { Region = 0, Amount = 10, LocalDelivery = true });
            Assert(Wallet(server, first)[0] == 10000, "a native mission display is not a recorded server payout");
            server.WriteEmbeddedCheckpoint();

            Wallet(server, second)[0] = 20000;
            var basket = server.Economy.QuoteCargo(catalog, second.PlayerId, port.Anchor, Buy(false, 2), 510);
            Assert(basket.Code == CargoTxCode.Ok && basket.NetCost == 12000, "regular native bulk pricing stays available");
            Wallet(server, second)[0] = 10000;
            Assert(server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Buy(true, 2), 512).Code != CargoTxCode.Ok,
                "bulk borrow outside verified terms is denied");
            tx.Sent.Clear();
            SendModWireMsg(server, 81, Buy(true));
            var quote = tx.Sent.Where(s=>s.SessionId==81).Select(s=>s.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == 1001 && quote.Detail.Contains("8499"),
                "native double precision and ceiling interest preserved");
            borrow = Confirm(server, quote);
            SendModWireMsg(server, 81, borrow);
            var receipt = tx.Sent.Where(s=>s.SessionId==81).Select(s=>s.Msg).OfType<CargoTradeReceiptMsg>().Single();
            collateral = receipt.GrantedIds.Single(); borrowOp = receipt.OperationId;
            Assert(Wallet(server, first)[0] == 8999 && Wallet(server, second)[0] == 10000 && server.Economy.IsCargoCreditCollateral(collateral),
                "loan debit, crate and collateral share one operation");
            Assert(server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Buy(true), 530).Code != CargoTxCode.Ok &&
                server.Economy.QuoteCargo(catalog, second.PlayerId, port.Anchor, Buy(true), 530).Code == CargoTxCode.Ok,
                "native reservations remain isolated per borrower");
        }
        finally { server.SimulateCrashDispose(); }

        server = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
        try
        {
            var replay = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, borrow, 1000, out bool applied, out _, out _);
            Assert(!applied && replay.OperationId == borrowOp && Wallet(server, first)[0] == 8999,
                "native origination crash recovery and duplicate confirmation do not debit twice");
            var crate = server.Database.Items[collateral];
            crate.LocalPos = port.Warehouse;
            crate.ExtraValues = new EoCargoCondition(100, 0, 0, 0).Append(crate.ExtraValues);
            var sale = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = port.Id, Currency = port.Currency,
                Sales = new[] { new CargoSellLine { ItemId = collateral, Revision = crate.ItemRevision } } };
            Assert(server.Economy.QuoteCargo(catalog, second.PlayerId, port.Anchor, sale, 1010).Code != CargoTxCode.Ok,
                "nonborrower may not settle another player's collateral");
            var saleQuote = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, sale, 1010);
            Assert(saleQuote.Code == CargoTxCode.Ok && saleQuote.NetCost == 1499, "same-origin sale settles exact native shortfall");
            settle = Confirm(server, saleQuote);
            var settled = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, settle, 1020, out applied, out _, out _);
            settleOp = settled.OperationId;
            Assert(applied && settled.SoldIds.Single() == collateral && !server.Economy.IsCargoCreditCollateral(collateral) &&
                Wallet(server, first)[0] == 7500, "native sale, shortfall and release commit once");
        }
        finally { server.SimulateCrashDispose(); }

        using var again = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
        var retry = again.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, settle, 3000, out bool repeated, out _, out _);
        Assert(!repeated && retry.OperationId == settleOp && Wallet(again, first)[0] == 7500 &&
            Wallet(again, second)[0] == 10000 && again.Database.Items[collateral].Placement == ItemPlacementKind.Tombstone &&
            !again.Economy.IsCargoCreditCollateral(collateral), "durable native shortfall/settlement never double charges after restart");
    }
}
