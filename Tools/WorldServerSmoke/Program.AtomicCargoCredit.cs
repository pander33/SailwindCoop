using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAtomicCargoCredit(string temp)
    {
        const string assembly = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string settings = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string world = Path.Combine(temp, "cargo-credit");
        Directory.CreateDirectory(world);
        string file = Path.Combine(world, CargoTradeCatalog.FileName);
        // Synthetic terms and stock for transaction tests, not shipped EO values.
        string json = @"{""Format"":1,""GameBuild"":""fixture"",""GameVersion"":""fixture1"",
            ""AssemblySha256"":""" + assembly + @""",
            ""Provider"":{""Kind"":""PriceGridV1"",""ModGuid"":""DogEggz.EconomyOverhaul"",""ModVersion"":""1.2.4"",
            ""MultiMarket"":true,""AssemblySha256"":""" + assembly + @""",""SettingsSha256"":""" + settings + @"""},
            ""CargoCredit"":{""Format"":1,""Ports"":[{""PortId"":0,""MinimumReputation"":10,""MaximumReputation"":1000,
            ""CreditUnits"":80,""Interest"":0.25}]},
            ""PriceCap"":100,""PositivePriceMult"":0.2,""NegativePriceMult"":0.1,""FX"":[1,1,1,1],
            ""Ports"":[{""PortId"":0,""Currency"":0,""X"":-43635,""Y"":3,""Z"":-44085,
            ""SpawnX"":-43635,""SpawnY"":4,""SpawnZ"":-44085,""Qx"":0,""Qy"":0,""Qz"":0,""Qw"":1,
            ""WarehouseX"":-43634,""WarehouseY"":3,""WarehouseZ"":-44085,
            ""TriggerX"":-43634,""TriggerY"":3,""TriggerZ"":-44085,""TriggerSizeX"":12,""TriggerSizeY"":10,""TriggerSizeZ"":10,
            ""Goods"":[{""Good"":10,""Prefab"":10,""Production"":5,""PurchaseLimit"":0,""BasePrice"":200,""Variation"":1,
            ""Amount"":8,""Health"":1,""MinAmount"":8,""MinHealth"":1,""Buyable"":true,
            ""PriceSteps"":[{""Stock"":3,""Buy"":150,""Sell"":80},{""Stock"":4,""Buy"":140,""Sell"":90},
            {""Stock"":5,""Buy"":120,""Sell"":80},{""Stock"":6,""Buy"":100,""Sell"":60}]}]}]}";
        File.WriteAllText(file, json);
        var catalog = CargoTradeCatalog.Read(file);
        void RefuseCatalog(string content)
        {
            string invalid = Path.Combine(world, "invalid-loan-profile.json");
            File.WriteAllText(invalid, content);
            bool denied = false;
            try { CargoTradeCatalog.Read(invalid); }
            catch (InvalidDataException) { denied = true; }
            Assert(denied, "unknown credit or unproven condition cannot enter a pinned catalog");
        }
        RefuseCatalog(json.Replace(@"""MultiMarket"":true", @"""MultiMarket"":false"));
        RefuseCatalog(json.Replace(@"""Interest"":0.25", @"""Interest"":-1"));
        RefuseCatalog(json.Replace(@"""MinimumReputation"":10", @"""MinimumReputation"":0"));
        var cfg = new ServerConfig { WorldId = "atomic-credit", Port = 0, ShareMods = false, AuthoritativeCargoTrade = true,
            UseRealStarterWorld = false, PinFirstClientMods = false };
        var first = IdentityCrypto.GenerateIdentity();
        var second = IdentityCrypto.GenerateIdentity();
        const ModFeatures support = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.EconomyCargoCondition124;
        var cap = new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
            Version = "1.2.4", FeatureFlags = (ulong)support };
        byte mode = HelloExtMsg.ModeFlagCargoTrade | HelloExtMsg.ModeFlagCargoPriceGrid;
        var transport = new ModApiSmokeTransport();
        var position = catalog.Ports[0].Anchor;
        var request = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0, Borrow = true,
            Buys = new[] { new CargoBuyLine { Good = 10, Quantity = 1 } } };
        int Wallet(WorldServerHost worldHost, ClientIdentity identity) =>
            worldHost.Economy.ResolveActiveWallet(worldHost.Database.Players[identity.PlayerId], out _)[0];
        CargoTradeCommitMsg Confirm(WorldServerHost worldHost, CargoTradeQuoteMsg reply) => new CargoTradeCommitMsg
            { RequestId = reply.RequestId, QuoteId = reply.QuoteId, WorldEpoch = worldHost.Database.WorldEpoch };

        var host = new WorldServerHost(world, transport, cfg);
        uint id;
        CargoTradeCommitMsg open, close;
        ulong openOp, closeOp;
        try
        {
            AuthenticateModClient(host, transport, 81, first, "Legacy", null, out bool rejected, new[] { cap }, mode, "fixture1", assembly, settings);
            Assert(rejected, "credit cohort requires exact protocol capability");
            cap.FeatureFlags |= (ulong)ModFeatures.AtomicCargoCredit124;
            uint n = AuthenticateModClient(host, transport, 82, first, "Borrower", null, out rejected, new[] { cap }, mode,
                "fixture1", assembly, settings, HelloExtClientFeatures.CreditNativeMissionFence);
            Assert(!rejected && transport.Sent.Any(s=>s.SessionId==82 && s.Msg is HelloExtAckMsg m && m.Mode==1 &&
                (m.ServerFlags & (uint)HelloExtServerFlags.AtomicCargoCredit)!=0), "credit adapter negotiated");
            uint peer = AuthenticateModClient(host, transport, 83, second, "Other", null, out rejected,
                new[] { cap }, mode, "fixture1", assembly, settings, HelloExtClientFeatures.CreditNativeMissionFence);
            Assert(!rejected, "second borrower can join");
            SendModWireMsg(host, 82, new PlayerStateMsg { NetId = n, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            SendModWireMsg(host, 83, new PlayerStateMsg { NetId = peer, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            foreach (var player in host.Database.Players.Values)
                host.Economy.ResolveActiveWallet(player, out _)[0] = 1000;
            Assert(host.Economy.QuoteCargo(catalog, first.PlayerId, position, request, 999).Code != CargoTxCode.Ok,
                "low reputation cannot borrow");
            host.Database.Players[first.PlayerId].Reputation[0] = 20;
            host.Database.Players[second.PlayerId].Reputation[0] = 20;
            host.WriteEmbeddedCheckpoint(); // later loan must be recovered from WAL alone

            transport.Sent.Clear();
            SendModWireMsg(host, 82, request);
            var quote = transport.Sent.Where(s=>s.SessionId==82).Select(s=>s.Msg).OfType<CargoTradeQuoteMsg>().Single();
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == 40 && quote.Detail.Contains("100"), "server computes down payment and total debt");
            open = Confirm(host, quote);
            SendModWireMsg(host, 82, open);
            var receipt = transport.Sent.Where(s=>s.SessionId==82).Select(s=>s.Msg).OfType<CargoTradeReceiptMsg>().Single();
            id = receipt.GrantedIds.Single(); openOp = receipt.OperationId;
            Assert(Wallet(host, first) == 960 && Wallet(host, second) == 1000 && host.Economy.IsCargoCreditCollateral(id) &&
                transport.Sent.Any(s=>s.SessionId==83 && s.Msg is FinancedCargoMsg m && m.InstanceIds.Contains((int)id)),
                "wallet, loan, cargo and public block committed together");
            transport.Sent.Clear();
            SendModWireMsg(host, 83, new ItemRequestMsg { Action = ItemAction.Unseal, InstanceId = (int)id,
                IsInteraction = true, RequestId = 1, KnownRevision = 1, PrefabIndex = 10, Rot = Quaternion.identity });
            SendModWireMsg(host, 82, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)id });
            Assert(host.Database.Items[id].Placement == ItemPlacementKind.WorldShore && host.Economy.IsCargoCreditCollateral(id),
                "ordinary bubble removal does not retire financed cargo");
            request.RequestId = Guid.NewGuid();
            Assert(host.Economy.QuoteCargo(catalog, first.PlayerId, position, request, 1010).Code != CargoTxCode.Ok &&
                host.Economy.QuoteCargo(catalog, second.PlayerId, position, request, 1010).Code == CargoTxCode.Ok,
                "credit limit reserved per player");
        }
        finally { host.SimulateCrashDispose(); }

        host = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
        try
        {
            var receipt = host.Economy.CommitCargo(catalog, first.PlayerId, position, open,
                2000, out bool applied, out _, out _);
            Assert(!applied && receipt.OperationId == openOp && host.ReplayedWalRecords > 0 &&
                host.Economy.IsCargoCreditCollateral(id) && Wallet(host, first) == 960, "WAL replay restores open credit and same receipt");
            var crate = host.Database.Items[id];
            crate.LocalPos = catalog.Ports[0].Warehouse;
            crate.ExtraValues = new EoCargoCondition(100, 0, 0, 0).Append(crate.ExtraValues);
            var sale = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = 0, Currency = 0,
                Sales = new[] { new CargoSellLine { ItemId = id, Revision = crate.ItemRevision } } };
            Assert(!host.Economy.CanSellCargo(host.Database.Players[first.PlayerId], crate) &&
                host.Economy.QuoteCargo(catalog, second.PlayerId, position, sale, 2001).Code != CargoTxCode.Ok,
                "ordinary checkout and foreign collateral settlement denied");
            ulong operation = host.Database.LastOperationId;
            foreach (string storage in new[] { "inv:100", "inv:101", "parent:123" })
            {
                crate.SceneKey = storage;
                Assert(host.Economy.QuoteCargo(catalog, first.PlayerId, position, sale, 2001).Code != CargoTxCode.Ok &&
                    host.Database.LastOperationId == operation && host.Economy.IsCargoCreditCollateral(id),
                    "stored cargo cannot settle in the warehouse even at the exact position");
            }
            crate.SceneKey = "";
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _);
            wallet[0] = 5;
            Assert(host.Economy.QuoteCargo(catalog, first.PlayerId, position, sale, 2001).Code != CargoTxCode.Ok &&
                crate.Placement == ItemPlacementKind.WorldShore && host.Economy.IsCargoCreditCollateral(id),
                "shortfall cannot overdraw or release the collateral");
            wallet[0] = 960;
            var quote = host.Economy.QuoteCargo(catalog, first.PlayerId, position, sale, 2001);
            Assert(quote.Code == CargoTxCode.Ok && quote.NetCost == 10, "same-origin sale computes the exact shortfall");
            close = Confirm(host, quote);
            crate.SceneKey = "inv:100"; // moves into storage after the quote, before the second click
            var moved = host.Economy.CommitCargo(catalog, first.PlayerId, position, close,
                2009, out applied, out _, out _);
            Assert(!applied && moved.Code != CargoTxCode.Ok && host.Database.LastOperationId == operation &&
                Wallet(host, first) == 960 && host.Economy.IsCargoCreditCollateral(id), "commit rechecks warehouse placement before settling");
            crate.SceneKey = "";
            quote = host.Economy.QuoteCargo(catalog, first.PlayerId, position, sale, 2010);
            close = Confirm(host, quote);
            receipt = host.Economy.CommitCargo(catalog, first.PlayerId, position, close,
                2010, out applied, out _, out _);
            closeOp = receipt.OperationId;
            Assert(applied && receipt.SoldIds.Single() == id && Wallet(host, first) == 950 &&
                !host.Economy.IsCargoCreditCollateral(id), "repays and retires collateral atomically");
        }
        finally { host.SimulateCrashDispose(); }
        using var again = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
        var retry = again.Economy.CommitCargo(catalog, first.PlayerId, position, close, 2020, out bool reapplied, out _, out _);
        Assert(!reapplied && retry.OperationId == closeOp && Wallet(again, first) == 950 && Wallet(again, second) == 1000 &&
            again.Database.Items[id].Placement == ItemPlacementKind.Tombstone &&
            !again.Economy.IsCargoCreditCollateral(id), "WAL replay and duplicate confirmation do not debit twice");
    }
}
