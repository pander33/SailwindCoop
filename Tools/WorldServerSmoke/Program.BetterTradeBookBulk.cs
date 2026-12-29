using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestBetterTradeBookWarehouse(string temp)
    {
        string world = Path.Combine(temp, "btb-atomic-bulk");
        Directory.CreateDirectory(world);
        string file = Path.Combine(world, CargoTradeCatalog.FileName);
        WriteTradeBackupFixture(file);
        var config = new ServerConfig { WorldId = "btb-bulk", Port = 0, ShareMods = false, AuthoritativeCargoTrade = true, UseRealStarterWorld = false };
        var first = IdentityCrypto.GenerateIdentity();
        var second = IdentityCrypto.GenerateIdentity();
        var point = CargoTradeCatalog.Read(file).Ports[0].Anchor;
        var mod = new[] { new ModCapabilityEntry { Guid = "DogEggz.BetterTradeBook", Version = "1.0.1", FeatureFlags = (ulong)ModFeatures.BetterTradeBook } };
        var order = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0, Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 20 } } };
        var peerOrder = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0, Buys = order.Buys };
        var tx = new ModApiSmokeTransport();
        CargoTradeReceiptMsg receipt;
        CargoTradeCommitMsg commit;
        int balance;
        using (var host = new WorldServerHost(world, tx, config))
        {
            uint a = AuthenticateModClient(host, tx, 80, first, "A", null, out bool rejected, capabilities: mod, extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected, "first bulk client admitted");
            uint b = AuthenticateModClient(host, tx, 81, second, "B", null, out rejected, capabilities: mod, extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected, "second bulk client admitted");
            SendModWireMsg(host, 80, new PlayerStateMsg { NetId = a, Frame = CoordFrame.World, Pos = point, Rot = Quaternion.identity });
            SendModWireMsg(host, 81, new PlayerStateMsg { NetId = b, Frame = CoordFrame.World, Pos = point, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _);
            wallet[0] = 100000;
            host.Economy.ResolveActiveWallet(host.Database.Players[second.PlayerId], out _)[0] = 100000;
            host.WriteEmbeddedCheckpoint();
            var tooMany = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0, Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 21 } } };
            SendModWireMsg(host, 80, tooMany);
            Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Last().Code != CargoTxCode.Ok, "quantity 21 rejected without charging");
            SendModWireMsg(host, 80, order);
            var quote = tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Last();
            Assert(quote.Code == CargoTxCode.Rejected && quote.Detail.Contains("placement") && wallet[0] == 100000,
                "the live wire must never create twenty overlapping crates without placement evidence");
            // Exercise the underlying accounting service in isolation; a real client cannot get these quote IDs from the wire.
            var fixtureCatalog = CargoTradeCatalog.Read(file);
            quote = host.Economy.QuoteCargo(fixtureCatalog, first.PlayerId, point, order, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var otherQuote = host.Economy.QuoteCargo(fixtureCatalog, second.PlayerId, point, peerOrder, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert(otherQuote.Code == CargoTxCode.Ok && otherQuote.NetCost == quote.NetCost && quote.NetCost > 0, "previews share the same stock; no debit");
            commit = new CargoTradeCommitMsg { RequestId = order.RequestId, QuoteId = quote.QuoteId, WorldEpoch = host.Database.WorldEpoch };
            SendModWireMsg(host, 80, commit);
            receipt = tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Last();
            balance = 100000 - quote.NetCost;
            Assert(receipt.Code == CargoTxCode.Ok && receipt.GrantedIds.Distinct().Count() == 20 && wallet[0] == balance, "all twenty canonical IDs, one debit");
            SendModWireMsg(host, 81, new CargoTradeCommitMsg { RequestId = peerOrder.RequestId, QuoteId = otherQuote.QuoteId, WorldEpoch = host.Database.WorldEpoch });
            Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Last().Code != CargoTxCode.Ok &&
                host.Economy.ResolveActiveWallet(host.Database.Players[second.PlayerId], out _)[0] == 100000, "a stale competing batch cannot partially settle");
            tx.Sent.Clear();
            SendModWireMsg(host, 80, commit);
            Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single().GrantedIds.SequenceEqual(receipt.GrantedIds) &&
                !tx.Sent.Any(p => p.Msg is SpawnObjectMsg) && wallet[0] == balance, "one purchase if acknowledgment is lost");
            host.SimulateCrashDispose();
        }
        tx = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, tx, config))
        {
            Assert(host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _)[0] == balance &&
                receipt.GrantedIds.All(id => host.Database.Items.ContainsKey(id)), "restart restores all twenty and exactly one debit");
            var status = host.Economy.CargoStatus(first.PlayerId, commit.WorldEpoch, order.RequestId);
            Assert(status.GrantedIds.SequenceEqual(receipt.GrantedIds) && status.OperationId == receipt.OperationId, "restart returns same receipt");
            uint alice = AuthenticateModClient(host, tx, 80, first, "A", null, out bool rejected, capabilities: mod, extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected, "first bulk seller rejoined");
            uint bob = AuthenticateModClient(host, tx, 81, second, "B", null, out rejected, capabilities: mod, extraMode: HelloExtMsg.ModeFlagCargoTrade, gameVersion: "fixture1");
            Assert(!rejected, "second bulk seller rejoined");
            SendModWireMsg(host,80,new PlayerStateMsg { NetId = alice, Frame = CoordFrame.World, Pos = point, Rot = Quaternion.identity });
            SendModWireMsg(host,81,new PlayerStateMsg { NetId = bob, Frame = CoordFrame.World, Pos = point, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            CargoTradeQuoteMsg SaleQuote(uint session, CargoTradeQuoteRequestMsg request)
            {
                tx.Sent.Clear(); SendModWireMsg(host,session,request);
                return tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Single();
            }
            var sale = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                Sales = receipt.GrantedIds.Select(id => new CargoSellLine { ItemId = id, Revision = host.Database.Items[id].ItemRevision }).ToArray() };
            Assert(SaleQuote(81,sale).Code != CargoTxCode.Ok,
                "physical proximity does not give ownership of another player's twenty crates");
            var sellQuote = SaleQuote(80,sale);
            Assert(sellQuote.Code == CargoTxCode.Ok && sellQuote.NetCost < 0, "bulk sale with twenty exact identities");
            var last = host.Database.Items[receipt.GrantedIds.Last()];
            last.Nailed = true;
            CargoTradeReceiptMsg ConfirmSale(CargoTradeQuoteMsg q, out bool applied)
            {
                ulong before = host.Database.LastOperationId;
                tx.Sent.Clear(); SendModWireMsg(host,80,new CargoTradeCommitMsg { RequestId = q.RequestId, QuoteId = q.QuoteId, WorldEpoch = commit.WorldEpoch });
                applied = host.Database.LastOperationId != before;
                return tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single();
            }
            ConfirmSale(sellQuote,out bool applied);
            Assert(!applied && receipt.GrantedIds.All(id => host.Database.Items[id].Placement != ItemPlacementKind.Tombstone) &&
                host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _)[0] == balance, "one changed crate cancels the entire sale");
            last.Nailed = false; sale.RequestId = Guid.NewGuid();
            var valid = SaleQuote(80,sale);
            var sold = ConfirmSale(valid,out applied);
            Assert(applied && sold.Code == CargoTxCode.Ok && sold.SoldIds.SequenceEqual(receipt.GrantedIds) &&
                host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _)[0] == balance - valid.NetCost,
                "one server-priced credit for twenty exact items");
            ConfirmSale(valid,out applied);
            Assert(!applied && host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _)[0] == balance - valid.NetCost,
                "lost sale acknowledgment does not credit twice");
        }
    }
}
