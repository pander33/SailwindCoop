using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{

    private static void TestLiveWarehouseNativeSpawn(string root)
    {
        const int serpentIsle = 14;
        const uint peer = 61, previousItem = 250;
        var historicalAnchor = new Vector3(39614.9336f, 1.96999991f, -37909.293f);
        // Steam 27456040: Port 14's market Transform.position plus the world Vector3.up
        // in IslandMarket.SpawnGood. This tilted market distinguishes it from transform.up.
        var nativeDrop = new Vector3(39615.5f, 2.97000003f, -37908.4688f);
        var config = new ServerConfig { WorldId = "live-warehouse-native-spawn", Port = 0, UseRealStarterWorld = false,
            VanillaWarehouseCheckout = true, CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        string directory = Path.Combine(root, config.WorldId);
        var port = VanillaWarehouse102.Create().Ports[serpentIsle];
        Assert(port.Anchor.Equals(historicalAnchor) && port.ContainsSaleCargo(historicalAnchor) &&
            port.ContainsSaleCargo(nativeDrop), "checkout anchor and trigger footprint are unchanged");

        var trader = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        var host = new WorldServerHost(directory, tx, config);
        uint granted;
        try
        {
            uint netId = AuthenticateModClient(host, tx, peer, trader, "Serpent Isle trader", null, out bool rejected,
                gameVersion: "1.0.3", coreFeatures: HelloExtClientFeatures.VanillaWarehouseCheckout);
            Assert(!rejected, "the surveyed 1.0.3 checkout is admitted");
            SendModWireMsg(host, peer, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = historicalAnchor, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500);
            host.Database.Players[trader.PlayerId].Currencies[port.Currency] = 10000;
            host.Database.Items.Add(previousItem, new ItemRecord { ItemId = previousItem, PrefabIndex = 1,
                LocalPos = historicalAnchor, LastConfirmedPos = historicalAnchor });
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());

            SendModWireMsg(host, peer, new EconomyStateMsg { VanillaStock = true, HasFx = true,
                Rates = new[] { 1d, 2d, 3d, 4d },
                Ports = new[] { new MarketPort { Port = serpentIsle, Supply = new[] { 0f, 5f }, Bonus = float.NaN } } });
            SendModWireMsg(host, peer, new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = serpentIsle,
                Currency = port.Currency, Buys = new[] { new CargoBuyLine { Good = 1, Quantity = 1 } } });
            var quote = tx.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(quote.Code == CargoTxCode.Ok, "quote accepted at the existing merchant anchor: " + quote.Detail);
            SendModWireMsg(host, peer, new CargoTradeCommitMsg { RequestId = quote.RequestId,
                QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch });
            var receipt = tx.Sent.Where(p => p.SessionId == peer).Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single();
            Assert(receipt.Code == CargoTxCode.Ok, "purchase committed: " + receipt.Detail);
            granted = receipt.GrantedIds.Single();
            var purchased = host.Database.Items[granted];
            Assert(purchased.Placement == ItemPlacementKind.WorldShore && purchased.LocalPos.Equals(nativeDrop) &&
                purchased.LastConfirmedPos.Equals(nativeDrop) && purchased.LocalRot.Equals(port.Rotation),
                "only a new warehouse purchase uses the native world-up spawn without changing rotation");
            Assert(host.Database.Items[previousItem].LocalPos.Equals(historicalAnchor), "existing cargo was not moved");
        }
        finally { host.SimulateCrashDispose(); }

        using var restored = new WorldServerHost(directory, new ModApiSmokeTransport(), config);
        Assert(restored.ReplayedWalRecords == 1 && restored.Database.Items[granted].LocalPos.Equals(nativeDrop) &&
            restored.Database.Items[previousItem].LocalPos.Equals(historicalAnchor),
            "checkpoint and WAL preserve both the original and the corrected coordinates");
    }

    private static void TestLiveWarehouse(string root)
    {
        var config = new ServerConfig { WorldId = "live-warehouse", Port = 0, UseRealStarterWorld = false,
            VanillaWarehouseCheckout = true, CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var trader = IdentityCrypto.GenerateIdentity();
        var mate = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        string dir = Path.Combine(root, config.WorldId);
        var host = new WorldServerHost(dir, tx, config);
        var profile = VanillaWarehouse102.Create();
        var port = profile.Ports[0];
        Assert(profile.Ports.Count == 32 && profile.Ports.Values.All(p => p.Goods.Count == 62 &&
            !p.Goods.ContainsKey(45) && !p.Goods.ContainsKey(51) && p.ContainsSaleCargo(p.Spawn)),
            "surveyed warehouse scope and real sale volumes");
        string export = Environment.GetEnvironmentVariable("SAILWINDCOOP_WAREHOUSE_SURVEY");
        if (!string.IsNullOrEmpty(export))
        {
            var survey = CargoTradeCatalog.Read(export);
            Assert(string.Equals(survey.Digest, profile.Digest, StringComparison.OrdinalIgnoreCase), "exact 1.0.2 survey");
            foreach (var row in survey.Ports.Values)
            {
                var actual = profile.Ports[row.Id];
                Assert(row.Currency == actual.Currency && row.AllowsConversion == actual.AllowsConversion &&
                    // Format 1 retains its historical anchor and pickup metadata. Only live checkout moves new spawns.
                    row.Anchor.Equals(actual.Anchor) && row.Spawn.Equals(actual.Anchor) && row.TriggerCenter.Equals(actual.TriggerCenter) &&
                    row.TriggerHalfSize.Equals(actual.TriggerHalfSize) && row.Rotation.Equals(actual.Rotation) &&
                    row.Warehouse.Equals(actual.Warehouse), "survey geometry at port " + row.Id);
                foreach (var good in row.Goods.Values)
                {
                    var item = actual.Goods[good.Id];
                    Assert(item.CanBuy == good.CanBuy && item.PurchaseLimit == good.PurchaseLimit &&
                        item.Prefab == good.Prefab && item.Amount == good.Amount && item.MinAmount == good.MinAmount &&
                        item.Health == good.Health && item.MinHealth == good.MinHealth && item.BasePrice == good.BasePrice &&
                        item.Variation == good.Variation && row.PriceCap == actual.PriceCap &&
                        row.Positive == actual.Positive && row.Negative == actual.Negative, "immutable item facts");
                }
            }
        }
        Assert(!profile.Ports[1].AllowsConversion && port.AllowsConversion &&
            profile.Ports[22].Currency == 1 && !port.Goods[64].CanBuy && profile.Ports[33].Goods[64].CanBuy,
            "actual conversion and origin restrictions, including Laguna");
        uint Join(uint sid, ClientIdentity identity, string game = "1.0.2")
        {
            uint net = AuthenticateModClient(host, tx, sid, identity, "Trader " + sid, null, out bool rejected,
                gameVersion: game, coreFeatures: HelloExtClientFeatures.VanillaWarehouseCheckout);
            Assert(!rejected && tx.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a &&
                a.Mode != 0 && (a.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseCheckout) != 0 &&
                (a.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoTrade) == 0), "opt-in route only");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = port.Anchor, Rot = Quaternion.identity });
            return net;
        }
        CargoTradeQuoteMsg Quote(uint sid, byte currency, ItemRecord sale = null, int good = 1)
        {
            tx.Sent.Clear();
            var order = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = currency };
            if (sale == null) order.Buys = new[] { new CargoBuyLine { Good = good, Quantity = 1 } };
            else order.Sales = new[] { new CargoSellLine { ItemId = sale.ItemId, Revision = sale.ItemRevision } };
            SendModWireMsg(host, sid, order);
            return tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
        }
        CargoTradeReceiptMsg Commit(uint sid, CargoTradeQuoteMsg quote)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sid, new CargoTradeCommitMsg { RequestId = quote.RequestId,
                QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch });
            return tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single();
        }
        void CheckWarehouseV5(ulong before, CargoTradeQuoteMsg quote, CargoTradeReceiptMsg receipt,
            int balance, ItemRecord item, bool sale, uint saleInputRevision = 0)
        {
            WalJournal.ScanReadOnly(dir, before, out var frames);
            var frame = frames.Single();
            var intent = new CargoTradeQuoteRequestMsg { RequestId = quote.RequestId, PortId = 0, Currency = 1 };
            if (sale) intent.Sales = new[] { new CargoSellLine { ItemId = item.ItemId, Revision = saleInputRevision } };
            else intent.Buys = new[] { new CargoBuyLine { Good = 1, Quantity = 1 } };
            var wire = new NetDataWriter();
            intent.Serialize(wire);
            byte[] request = wire.CopyData();
            var stock = host.Database.Sidecars[ServerModCompatCoordinator.SidecarMarket];
            var expected = WalFactsCodec.EncodeFacts(w =>
            {
                w.Write((byte)16); w.Write((byte)5);
                w.Write(quote.QuoteId.ToByteArray()); w.Write(Guid.Empty.ToByteArray());
                w.Write(balance); w.Write((byte)1); w.Write(0);
                w.Write((ushort)request.Length); w.Write(request);
                w.Write(stock.Length); w.Write(stock);
                w.Write((byte)(sale ? 1 : 0));
                if (sale) WorldDatabase.WriteItem(w, item, 7);
                w.Write((byte)(sale ? 0 : 1));
                if (!sale) WorldDatabase.WriteItem(w, item, 7);
            });
            var projection = new NetDataWriter();
            receipt.Serialize(projection);
            Assert(frame.OpKind == (ushort)WalOpKind.CargoCheckout && frame.PlayerId == trader.PlayerId &&
                frame.ClientRequestGuid == quote.RequestId && frame.OperationId == receipt.OperationId &&
                frame.Facts.SequenceEqual(expected) && frame.Receipt.SequenceEqual(projection.CopyData()),
                "existing V5 warehouse facts and receipt bytes are unchanged");
            Assert(tx.Sent.First().Msg is EconomyStateMsg &&
                tx.Sent.Last().Msg is CargoTradeReceiptMsg, "stock fanout precedes the submitter receipt");
        }
        CargoTradeQuoteMsg winner;
        uint id;
        int balance;
        try
        {
            AuthenticateModClient(host, tx, 63, IdentityCrypto.GenerateIdentity(), "Legacy", null, out bool legacy);
            AuthenticateModClient(host, tx, 64, IdentityCrypto.GenerateIdentity(), "Modded", null, out bool modded,
                gameVersion: "1.0.2", coreFeatures: HelloExtClientFeatures.VanillaWarehouseCheckout,
                capabilities: new[] { new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
                    Version = "1.2.4", FeatureFlags = (ulong)(ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets) } });
            AuthenticateModClient(host, tx, 65, IdentityCrypto.GenerateIdentity(), "Auto-seller", null, out bool automatic,
                gameVersion: "1.0.2", coreFeatures: HelloExtClientFeatures.VanillaWarehouseCheckout,
                capabilities: new[] { new ModCapabilityEntry { Guid = "com.zorkinian.virtualcrew",
                    Version = "1.0", FeatureFlags = (ulong)ModFeatures.VirtualCrewTrade } });
            AuthenticateModClient(host, tx, 66, IdentityCrypto.GenerateIdentity(), "Unproved", null, out bool unknown,
                gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.VanillaWarehouseCheckout);
            AuthenticateModClient(host, tx, 67, IdentityCrypto.GenerateIdentity(), "No Hook", null, out bool noHook,
                gameVersion: "1.0.3");
            Assert(legacy && modded && automatic && unknown && noHook,
                "alternate market writers, unqualified versions and missing capabilities cannot enter protected checkout");
            var authority = Join(61, trader);
            var peer = Join(62, mate, "1.0.3");
            host.Tick(host.ClockMs + 500);
            int[] wallet = host.Database.Players[trader.PlayerId].Currencies;
            int[] other = host.Database.Players[mate.PlayerId].Currencies;
            wallet[0] = other[0] = wallet[1] = other[1] = 10000;
            Assert(Quote(61, 0).Code != CargoTxCode.Ok, "cannot quote initial Production or Rates");
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            var stock = new float[65];
            stock[1] = -15;
            stock[64] = 10;
            var baseline = new EconomyStateMsg { VanillaStock = true, HasFx = true, Rates = new[] { 1d, 2d, 3d, 4d },
                Ports = new[] { new MarketPort { Port = 0, Supply = stock, Bonus = float.NaN },
                    new MarketPort { Port = 1, Supply = new[] { 0f, 4f }, Bonus = float.NaN } } };
            SendModWireMsg(host, 61, baseline);
            Assert(Quote(61, 0, good: 64).Code == CargoTxCode.Rejected &&
                Quote(61, 0, good: 51).Code == CargoTxCode.Rejected, "wrong origin and unsupported free good");
            var first = Quote(61, 1);
            Assert(first.Code == CargoTxCode.Ok, "confirmed live stock should quote: " + first.Detail);
            host.ModCompat.SetPrimaryEconomyLeader(peer);
            Assert(Commit(61, first).Code != CargoTxCode.Ok && wallet[1] == 10000, "writer changed before confirmation");
            host.ModCompat.SetPrimaryEconomyLeader(authority);
            first = Quote(61, 1);
            wallet[1]--;
            Assert(Commit(61, first).Code != CargoTxCode.Ok && wallet[1] == 9999, "wallet changed before confirmation");
            wallet[1]++;
            winner = Quote(61, 1);
            var second = Quote(62, 0);
            Assert(winner.Code == CargoTxCode.Ok && second.Code == CargoTxCode.Ok &&
                winner.NetCost == Math.Ceiling(second.NetCost * 2f * 1.01f) && second.NetCost > 0,
                "same last unit quoted using live local and converted prices");
            ulong before = host.Database.LastOperationId;
            var receipt = Commit(61, winner);
            Assert(receipt.Code == CargoTxCode.Ok && receipt.GrantedIds.Length == 1 &&
                host.Database.LastOperationId == before + 1, "one durable checkout: " + receipt.Detail);
            id = receipt.GrantedIds.Single();
            balance = 10000 - winner.NetCost;
            Assert(wallet[1] == balance && host.Database.Items[id].PrefabIndex == 1 &&
                tx.Sent.Count(p => p.Msg is EconomyStateMsg view && view.MarketRevision == 2 &&
                    view.Ports.Single().Supply[1] == -16f) == 2, "one debit, one crate and both players receive the stock");
            CheckWarehouseV5(before, winner, receipt, balance, host.Database.Items[id], sale: false);
            Assert(Commit(62, second).Code != CargoTxCode.Ok && other[0] == 10000 &&
                host.Database.LastOperationId == before + 1, "another buyer cannot spend the same unit");
            Assert(Commit(61, winner).GrantedIds.Single() == id && wallet[1] == balance &&
                !tx.Sent.Any(p => p.Msg is SpawnObjectMsg), "duplicate confirmation cannot re-grant");
            baseline.MarketRevision = 1;
            SendModWireMsg(host, 61, baseline);
            Assert(Quote(62, 0).Code != CargoTxCode.Ok, "old writer observation cannot resurrect the last unit");
            WalJournal.ScanReadOnly(dir, before, out var frames);
            Assert(frames.Single().Facts[1] == 5, "distinct negotiated warehouse checkout facts");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(dir, tx, config);
        int final;
        try
        {
            Join(61, trader, "1.0.3");
            host.Tick(host.ClockMs + 500);
            var wallet = host.Database.Players[trader.PlayerId].Currencies;
            Assert(host.ReplayedWalRecords == 1 && wallet[1] == balance &&
                host.ModCompat.TryWarehouseStock(profile.Ports[1], 1, 0, out float supply, out _, out uint revision) &&
                supply == 4 && revision == 2 && Commit(61, winner).GrantedIds.Single() == id &&
                Quote(61, 1).Code != CargoTxCode.Ok, "complete market, wallet, item and receipt replay without prior seed checkpoint");
            var cargo = host.Database.Items[id];
            var price = Quote(61, 1, cargo);
            Assert(price.Code == CargoTxCode.Ok && price.NetCost < 0, "paid cargo is sellable: " + price.Detail);
            final = balance - price.NetCost;
            ulong before = host.Database.LastOperationId;
            uint saleInputRevision = cargo.ItemRevision;
            var receipt = Commit(61, price);
            CheckWarehouseV5(before, price, receipt, final, host.Database.Items[id], sale: true, saleInputRevision: saleInputRevision);
            Assert(receipt.SoldIds.Single() == id && wallet[1] == final &&
                host.Database.Items[id].Placement == ItemPlacementKind.Tombstone &&
                Quote(61, 1, cargo).Code != CargoTxCode.Ok &&
                Quote(61, 1).Code == CargoTxCode.Ok, "one sale retires cargo and replenishes stock exactly once");
        }
        finally { host.SimulateCrashDispose(); }
        using var restored = new WorldServerHost(dir, new ModApiSmokeTransport(), config);
        Assert(restored.Database.Items[id].Placement == ItemPlacementKind.Tombstone &&
            restored.Database.Players[trader.PlayerId].Currencies[1] == final &&
            restored.ModCompat.TryWarehouseStock(port, 1, 1, out var left, out _, out var rev) &&
            left == -15 && rev == 3, "sale survives crash with credit, retirement and market in agreement");
    }
}
