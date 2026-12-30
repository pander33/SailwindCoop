using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void CheckPriorCargoQuoteReader(string binary, CargoTradeQuoteMsg plain, CargoTradeQuoteMsg upgraded)
    {
        // Load both the actual old parser and its own transport library; no server or Unity process.
        var ctx = new System.Runtime.Loader.AssemblyLoadContext("old-cargo-quote", isCollectible:true);
        try
        {
            var oldWire = ctx.LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(binary), "LiteNetLib.dll")).GetType("LiteNetLib.Utils.NetDataReader", true);
            var oldQuote = ctx.LoadFromAssemblyPath(Path.GetFullPath(binary)).GetType("SailwindCoop.Net.CargoTradeQuoteMsg", true);
            object Read(CargoTradeQuoteMsg q)
            {
                var w = new LiteNetLib.Utils.NetDataWriter(); q.Serialize(w);
                var target = Activator.CreateInstance(oldQuote);
                oldQuote.GetMethod("Deserialize").Invoke(target,new[] { Activator.CreateInstance(oldWire,new object[]{w.CopyData()}) });
                return target;
            }
            var value=Read(plain);
            Assert((int)oldQuote.GetField("NetCost").GetValue(value)==plain.NetCost, "old client must read an ordinary peer's exact quote");
            bool refused=false;
            try { Read(upgraded); } catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is FormatException) { refused=true; }
            Assert(refused,"old reader rejects an erroneously targeted extension; per-peer filtering is necessary");
        }
        finally { ctx.Unload(); }
    }

    private static void TestNativeCargoCredit(string temp, bool standalone = false, bool batch = false, bool batchSale = false, bool mixedSale = false, bool viaSingleLoans = false, bool placement = false)
    {
        const string assembly = CargoPriceGridProvider.ReleasedEoDigest;
        const string settings = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string world = Path.Combine(temp, placement ? "native-witness-poses" : batch ? (viaSingleLoans ? "native-original-singles-to-bulk-sale" : mixedSale ? "native-batch-mixed-sale" : batchSale ? "native-batch-pledge-sale" : "native-batch-loan") : standalone ? "native-payoff" : "native-cargo-credit");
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
        if (batch) json = json.Replace(@"""Buy"":6000", @"""Buy"":2600");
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
        if (batch) cfg.DurableCommandWorld = true;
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
        byte[] stock = null;
        settle = null; settleOp = 0;

        var server = new WorldServerHost(world, tx, cfg);
        try
        {
            const HelloExtClientFeatures fence = HelloExtClientFeatures.CreditNativeMissionFence;
            AuthenticateModClient(server, tx, 80, first, "Legacy", null, out bool rejected, new[] { cap }, mode, "1.0.2", assembly, settings, fence);
            Assert(rejected, "native checkout plus old fixed credit support alone is not admitted");
            cap.FeatureFlags |= (ulong)ModFeatures.EconomyNativeCredit124;
            if (viaSingleLoans) cap.FeatureFlags |= (ulong)ModFeatures.CargoUnitReceiptV1;
            if (standalone) cap.FeatureFlags |= (ulong)ModFeatures.EconomyCreditPayoff124;
            AuthenticateModClient(server, tx, 84, first, "Without mission safeguard", null, out rejected, new[] { cap }, mode, "1.0.2", assembly, settings,
                (HelloExtClientFeatures)(1u << 3)); // adjacent DeckHandoverFence bit, not mission readiness
            Assert(rejected, "an older client must not enter a profile in which native mission payouts are unavailable");
            uint a = AuthenticateModClient(server, tx, 81, first, "Borrower", null, out rejected, new[] { cap }, mode, "1.0.2", assembly, settings, fence);
            Assert(!rejected && tx.Sent.Any(s=>s.SessionId==81 && s.Msg is HelloExtAckMsg m && m.Mode==1 &&
                ((HelloExtServerFlags)m.ServerFlags & (HelloExtServerFlags.EconomyNativeQuotes124 | HelloExtServerFlags.AtomicCargoCredit)) ==
                    (HelloExtServerFlags.EconomyNativeQuotes124 | HelloExtServerFlags.AtomicCargoCredit) &&
                (((ModFeatures)m.EffectiveModFeatures) & ModFeatures.EconomyNativeCredit124) != 0),
                "native prices and canonical credit are explicitly co-negotiated");
            Assert(tx.Sent.Any(s=>s.SessionId==81 && s.Msg is HelloExtAckMsg m &&
                (((ModFeatures)m.EffectiveModFeatures & ModFeatures.EconomyCreditPayoff124) != 0) == standalone),
                "standalone payoff is negotiated for this peer only");
            cap = new ModCapabilityEntry { Guid = cap.Guid, Version = cap.Version,
                FeatureFlags = cap.FeatureFlags & ~(ulong)(ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1) };
            uint b = AuthenticateModClient(server, tx, 82, second, "Other", null, out rejected, new[] { cap }, mode,
                "1.0.2", assembly, settings, fence | (HelloExtClientFeatures)(1u << 3));
            Assert(!rejected, "further native credit peers join without rewriting provider pin");
            Assert(tx.Sent.Any(s=>s.SessionId==82 && s.Msg is HelloExtAckMsg m &&
                ((ModFeatures)m.EffectiveModFeatures & ModFeatures.EconomyCreditPayoff124) == 0),
                "payoff is not inherited from the first player's pin");
            SendModWireMsg(server, 81, new PlayerStateMsg { NetId = a, Frame = CoordFrame.World, Pos = port.Anchor, Rot = Quaternion.identity });
            SendModWireMsg(server, 82, new PlayerStateMsg { NetId = b, Frame = CoordFrame.World, Pos = port.Anchor, Rot = Quaternion.identity });
            server.Tick(server.ClockMs + 500L);
            Wallet(server, first)[0] = Wallet(server, second)[0] = 10000;
            var actor = server.Database.Players[first.PlayerId];
            if (placement)
            {
                actor.Reputation[0] = 300; server.Database.Players[second.PlayerId].Reputation[0] = 300;
                var borrower=server.Sessions.ByNetId[a]; var other=server.Sessions.ByNetId[b];
                var bubble=server.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(a));
                var source=server.Sessions.ByNetId[bubble.LeaderNetId]; var follower = source == borrower ? other : borrower;
                long Now()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var order=Buy(true,2);
                // Current renderer must supply BOTH actual poses. This fixture supplies measured-like data to the
                // server seam; it is deliberately not a certificate for any released Unity solver.
                var pos0=port.Warehouse+new Vector3(-1,0,0); var pos1=port.Warehouse+new Vector3(1,0,0);
                var turn=new Quaternion(0,1,0,0);
                var rows=new[]{new WarehouseUnitPose(0,10,pos0,Quaternion.identity),new WarehouseUnitPose(1,10,pos1,turn)};
                WarehouseDelivery Witness(WorldClientSession s, WarehouseUnitPose[] poses, CargoDeliveryRoute route=CargoDeliveryRoute.Warehouse) =>
                    server.QualifyWarehouseDelivery(s,borrower,server.Database.WorldEpoch,bubble.BubbleId,bubble.BubbleEpoch,order,route,poses,Now());
                var none=Array.Empty<WarehouseUnitPose>(); var duplicate=new[]{rows[0],new WarehouseUnitPose(1,10,pos0,turn)};
                Assert(Witness(follower,rows)==null && Witness(source,none)==null && Witness(source,duplicate)==null &&
                    Witness(source,rows,CargoDeliveryRoute.HiredCarrier)==null && Witness(source,new[]{rows[1],rows[0]})==null &&
                    Witness(source,new[]{rows[0],new WarehouseUnitPose(1,10,new Vector3(float.NaN,0,0),turn)})==null &&
                    Witness(source,new[]{rows[0],new WarehouseUnitPose(1,10,port.Warehouse+new Vector3(200,0,0),turn)})==null &&
                    Witness(source,new[]{rows[0],new WarehouseUnitPose(1,10,pos1,default)})==null,"not current renderer, stale/missing rows, carrier, bad positions or rotation were accepted");
                bool NewGuard(string version,int count)=>WorldServerHost.RequiresNativeWarehouseProof(version,true,count);
                Assert(NewGuard("1.0.7",2) && NewGuard("1.0.7",20) && !NewGuard("1.0.7",1) && !NewGuard("1.0.2",20),"new pool must not inherit historical same-spawn multi-buy");
                var live=(CargoTradeCatalog)typeof(WorldServerHost).GetField("_cargoTradeCatalog",System.Reflection.BindingFlags.NonPublic|
                    System.Reflection.BindingFlags.Instance).GetValue(server);
                // Isolate just the wire guard on this older pricing fixture; do not qualify or enable any 1.0.7 prices here.
                int initialItems=server.Database.Items.Count; ulong initialOp=server.Database.LastOperationId;
                string originalVersion=live.GameVersion; live.GameVersion="1.0.7";
                try
                {
                    tx.Sent.Clear(); SendModWireMsg(server,81,Buy(false,2));
                    var blocked=tx.Sent.Select(x=>x.Msg).OfType<CargoTradeQuoteMsg>().Single();
                    Assert(blocked.Code==CargoTxCode.Rejected && blocked.Detail==CargoTxWire.BulkPlacementRefusal &&
                        Wallet(server,first)[0]==10000 && server.Database.Items.Count==initialItems && server.Database.LastOperationId==initialOp,
                        "ordinary modern packet may not issue stacked crates or charge: "+blocked.Code+" / "+blocked.Detail);
                }
                finally { live.GameVersion=originalVersion; }
                var lease=Witness(source,rows);
                // Repeated previews can reuse the same request and native positions, but not the financial quote.
                var quote1=server.QuoteSurveyedWarehouse(borrower,lease,order,Now());
                var quote2=server.QuoteSurveyedWarehouse(borrower,lease,order,Now());
                Assert(quote1.Code==CargoTxCode.Ok && quote2.Code==CargoTxCode.Ok && quote1.QuoteId!=quote2.QuoteId,
                    "same logical request may receive a new financial quote");
                Assert(!lease.Confirm(source,order.RequestId,quote1.QuoteId,rows,Now()),
                    "a delayed layout measured for the first quote must not validate its replacement");
                void DeniedWithoutSettlement(CargoTradeQuoteMsg stale)
                {
                    tx.Sent.Clear(); SendModWireMsg(server,81,Confirm(server,stale));
                    var receipt=tx.Sent.Select(x=>x.Msg).OfType<CargoTradeReceiptMsg>().Single();
                    var snap=server.QueryAuthoritativeCargoMarket(new MarketQueryMsg{PortId=order.PortId});
                    Assert(receipt.Code!=CargoTxCode.Ok && Wallet(server,first)[0]==10000 &&
                        server.Database.Items.Count==initialItems && server.Database.LastOperationId==initialOp &&
                        snap.PortRevision==stale.PortRevision,"rejected layout must not change wallet, items, stock revision or WAL");
                }
                DeniedWithoutSettlement(quote2);
                // Correct identity means the actual live buyer session, not a second representation of the same player.
                var oldBuyer=new WorldClientSession{PlayerId=borrower.PlayerId};
                oldBuyer.Routing.RealPos=borrower.Routing.RealPos;
                Assert(server.QuoteSurveyedWarehouse(oldBuyer,lease,order,Now()).Code!=CargoTxCode.Ok,
                    "a disconnected buyer session cannot replace the original session by sharing its player identity");
                var beforeMove=server.QuoteSurveyedWarehouse(borrower,lease,order,Now());
                Assert(lease.Confirm(source,order.RequestId,beforeMove.QuoteId,rows,Now()),"original physical scene is ready");
                source.AwaitingPanelLanding=true;
                Assert(Witness(source,rows)==null && !lease.Confirm(source,order.RequestId,beforeMove.QuoteId,rows,Now()),
                    "while the renderer is relocating, the previous scene cannot attest a new layout");
                source.AwaitingPanelLanding=false;
                borrower.AdvancePlayerPoseEpoch();
                Assert(!lease.Confirm(source,order.RequestId,beforeMove.QuoteId,rows,Now()),
                    "returning in the same bubble after a player relocation still changes the purchase scene");
                DeniedWithoutSettlement(beforeMove);
                // Simulate the other real peer shopping: the renderer and shopper have independent teleport epochs.
                foreach (var mover in new[]{source,follower})
                {
                    var remote=Buy(false,2);
                    var observed=server.QualifyWarehouseDelivery(source,follower,server.Database.WorldEpoch,bubble.BubbleId,
                        bubble.BubbleEpoch,remote,CargoDeliveryRoute.Warehouse,rows,Now());
                    var held=server.QuoteSurveyedWarehouse(follower,observed,remote,Now());
                    Assert(held.Code==CargoTxCode.Ok && observed.Confirm(source,remote.RequestId,held.QuoteId,rows,Now()),
                        "the current simulator can witness a different authenticated shopper");
                    mover.AdvancePlayerPoseEpoch();
                    Assert(!observed.Confirm(source,remote.RequestId,held.QuoteId,rows,Now()),
                        "neither the renderer nor the shopper can carry evidence across its own scene epoch");
                }
                lease=Witness(source,rows);
                Assert(lease!=null && server.QuoteSurveyedWarehouse(borrower,lease,order,Now()).Code==CargoTxCode.Ok &&
                    server.QuoteSurveyedWarehouse(other,lease,order,Now()).Code!=CargoTxCode.Ok,"request belongs to the authenticated buyer and market");
                var originalCredit = order.Borrow; order.Borrow = false;
                Assert(server.QuoteSurveyedWarehouse(borrower,lease,order,Now()).Code!=CargoTxCode.Ok,"a cash action cannot reuse credit placement");
                order.Borrow = originalCredit;
                var unconfirmed=server.QuoteSurveyedWarehouse(borrower,lease,order,Now());
                SendModWireMsg(server,81,Confirm(server,unconfirmed));
                Assert(tx.Sent.Select(x=>x.Msg).OfType<CargoTradeReceiptMsg>().Last().Code!=CargoTxCode.Ok && Wallet(server,first)[0]==10000,
                    "cannot commit unconfirmed native geometry");
                order.RequestId=Guid.NewGuid(); lease=Witness(source,rows);
                Assert(!lease.Confirm(source,order.RequestId,Guid.Empty,rows,Now()),"initial observation cannot count as a post-quote physical recheck");
                var q=server.QuoteSurveyedWarehouse(borrower,lease,order,Now());
                Assert(!lease.Confirm(follower,order.RequestId,q.QuoteId,rows,Now()) && !lease.Confirm(source,order.RequestId,q.QuoteId,duplicate,Now()),
                    "recheck must not switch renderer or layout");
                Assert(q.Code==CargoTxCode.Ok && !lease.Confirm(source,order.RequestId,q.QuoteId,rows,Now()+31000) && lease.Confirm(source,order.RequestId,q.QuoteId,rows,Now()),"fresh complete native layout required");
                uint originalSubscription=source.SubscriptionId; source.SubscriptionId++;
                Assert(!lease.Confirm(source,order.RequestId,q.QuoteId,rows,Now()),"a replacement subscription cannot retain old evidence");
                source.SubscriptionId=originalSubscription;
                Assert(lease.Confirm(source,order.RequestId,q.QuoteId,rows,Now()),"fresh proof re-established in the original fixture session");
                var wrongEpoch=server.QualifyWarehouseDelivery(source,borrower,server.Database.WorldEpoch,bubble.BubbleId,
                    bubble.BubbleEpoch+1,order,CargoDeliveryRoute.Warehouse,rows,Now());
                Assert(wrongEpoch==null,"same player in a different simulation lease cannot authorize this world operation");
                server.Database.Items[999]=new ItemRecord{ItemId=999,PrefabIndex=10,Placement=ItemPlacementKind.WorldShore,LocalPos=pos0};
                SendModWireMsg(server,81,Confirm(server,q));
                Assert(tx.Sent.Select(x=>x.Msg).OfType<CargoTradeReceiptMsg>().Last().Code!=CargoTxCode.Ok && Wallet(server,first)[0]==10000,
                    "a new occupant invalidates the old geometry without charging");
                server.Database.Items.Remove(999);
                order.RequestId=Guid.NewGuid(); lease=Witness(source,rows); q=server.QuoteSurveyedWarehouse(borrower,lease,order,Now());
                Assert(q.Code==CargoTxCode.Ok && lease.Confirm(source,order.RequestId,q.QuoteId,rows,Now()),"fresh proof after changed occupancy");
                var commit=Confirm(server,q);
                bool foreignApplied;
                var staleSession=server.Economy.CommitCargo(live,first.PlayerId,borrower.Routing.RealPos,commit,Now(),
                    out foreignApplied,out _,out _,server.ModCompat,buyerSession:oldBuyer);
                Assert(!foreignApplied && staleSession.Code!=CargoTxCode.Ok && Wallet(server,first)[0]==10000 &&
                    server.Database.Items.Count==initialItems && server.Database.LastOperationId==initialOp,
                    "an obsolete session cannot settle or consume a live buyer's confirmed reservation");
                Assert(!lease.Confirm(source,order.RequestId,quote1.QuoteId,rows,Now()) &&
                    !lease.Confirm(source,Guid.NewGuid(),q.QuoteId,rows,Now()),"late or unrelated observations must not revoke the current confirmation");
                tx.Sent.Clear(); SendModWireMsg(server,81,commit);
                var result=tx.Sent.Select(x=>x.Msg).OfType<CargoTradeReceiptMsg>().Single();
                Assert(result.Code==CargoTxCode.Ok && result.GrantedIds.Length==2 && result.GrantedIds[0]!=result.GrantedIds[1] &&
                    Wallet(server,first)[0]==9799, "one two-crate loan commit and exact wallet");
                uint firstId=result.GrantedIds[0], secondId=result.GrantedIds[1];
                void Poses()
                {
                    Assert(server.Database.Items[firstId].LocalPos.Equals(pos0) && server.Database.Items[secondId].LocalPos.Equals(pos1) &&
                        server.Database.Items[secondId].LocalRot.Equals(turn) && server.Economy.IsCargoCreditCollateral(firstId) &&
                        server.Economy.IsCargoCreditCollateral(secondId), "separate persistent poses, IDs and collateral");
                }
                Poses(); tx.Sent.Clear(); SendModWireMsg(server,81,commit);
                Assert(tx.Sent.Select(x=>x.Msg).OfType<CargoTradeReceiptMsg>().Single().OperationId==result.OperationId &&
                    Wallet(server,first)[0]==9799,"duplicate confirmation may neither reissue items nor repay twice");
                server.SimulateCrashDispose(); server=new WorldServerHost(world,new ModApiSmokeTransport(),cfg); Poses();
                Assert(server.Economy.CargoStatus(first.PlayerId,commit.WorldEpoch,commit.RequestId).OperationId==result.OperationId &&
                    Wallet(server,first)[0]==9799,"cold state uses canonical items and the original financial receipt");
                return;
            }
            if (batch)
            {
                void CopyFixture(string target)
                {
                    foreach (string from in Directory.EnumerateFiles(world, "*", SearchOption.AllDirectories))
                    {
                        if (Path.GetFileName(from) == "world.lock") continue;
                        string to = Path.Combine(target, Path.GetRelativePath(world, from));
                        Directory.CreateDirectory(Path.GetDirectoryName(to)); File.Copy(from, to);
                    }
                }
                actor.Reputation[0] = 300;
                server.Database.Players[second.PlayerId].Reputation[0] = 300;
                server.WriteEmbeddedCheckpoint();
                string old = Environment.GetEnvironmentVariable("SAILWIND_BULK_CREDIT_BASELINE_DLL");
                if (!string.IsNullOrEmpty(old))
                {
                    string control = world + "-before";
                    CopyFixture(control);
                    Assert(RunOldServer(old, out string baseline, "--inspect-world-json", control, "--no-pause") == 0,
                        "the actual old binary can inspect the identical unpromoted provider: " + baseline);
                }
                if (viaSingleLoans)
                {
                    bool Fenced() => (DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(world)) &
                        DurableWorldFeatures.CargoBatchCreditV1) != 0;
                    var ids = new uint[2];
                    for (int i = 0; i < ids.Length; i++)
                    {
                        var single = Buy(true);
                        SendModWireMsg(server,81,single);
                        var quoteOne = tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Last();
                        Assert(quoteOne.Code == CargoTxCode.Ok && quoteOne.NetCost == (i == 0 ? 0 : 201), "old single-loan admission remains available");
                        SendModWireMsg(server,81,Confirm(server,quoteOne));
                        var receiptOne = tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Last();
                        Assert(receiptOne.Code == CargoTxCode.Ok && receiptOne.ChangedCredit && receiptOne.GrantedIds.Length == 1, "one legacy loan");
                        ids[i] = receiptOne.GrantedIds[0];
                        var crate = server.Database.Items[ids[i]];
                        crate.LocalPos = port.Warehouse;
                        crate.ExtraValues = new EoCargoCondition(100,0,0,0).Append(crate.ExtraValues);
                    }
                    Assert(!Fenced() && ids.Distinct().Count() == 2 && ids.All(server.Economy.IsCargoCreditCollateral) &&
                        Wallet(server,first)[0] == 9799, "two single checkouts still use the legacy layout");
                    var sale = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = port.Id, Currency = port.Currency,
                        Sales = ids.Select(id => new CargoSellLine { ItemId = id, Revision = server.Database.Items[id].ItemRevision }).ToArray() };
                    SendModWireMsg(server,82,sale);
                    Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Last().Code != CargoTxCode.Ok, "other player cannot sell either lien");
                    sale.RequestId = Guid.NewGuid(); SendModWireMsg(server,81,sale);
                    var bulkSaleQuote = tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Last();
                    Assert(bulkSaleQuote.Code == CargoTxCode.Ok && bulkSaleQuote.NetCost == -5501 && !Fenced(), "merely quoting the sale does not elect a new layout");
                    Assert(bulkSaleQuote.UnitTerms.Length == 2 && bulkSaleQuote.TryMerchandiseTotal(out int gross) && gross == 14000,
                        "server did not quote the individual financed crates for the opted-in client");
                    for (int i = 0; i < 2; i++)
                    {
                        var unit = bulkSaleQuote.UnitTerms[i];
                        Assert(unit.ItemId == ids[i] && unit.Good == 10 && unit.Price == 7000 &&
                            unit.Principal == (i == 0 ? 2600 : 2399) && unit.Interest == (i == 0 ? 1820 : 1680),
                            "per-crate market gross, principal and interest follow exact sold IDs");
                    }
                    var probe=Buy(true); tx.Sent.Clear(); SendModWireMsg(server,82,probe);
                    var legacy=tx.Sent.Select(p=>p.Msg).OfType<CargoTradeQuoteMsg>().Single();
                    Assert(legacy.Code==CargoTxCode.Ok && legacy.UnitTerms.Length==0, "an older second peer never borrows the first peer's receipt capability");
                    if (!string.IsNullOrEmpty(old)) CheckPriorCargoQuoteReader(old, legacy, bulkSaleQuote);
                    var accept = Confirm(server,bulkSaleQuote);
                    SendModWireMsg(server,81,accept);
                    var sold = tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Last();
                    Assert(sold.Code == CargoTxCode.Ok && sold.SoldIds.SequenceEqual(ids) && sold.ChangedCredit && Fenced() &&
                        !ids.Any(server.Economy.IsCargoCreditCollateral) && Wallet(server,first)[0] == 15300,
                        "the first operation electing CB1 can be the sale of two existing singly financed crates");
                    tx.Sent.Clear(); SendModWireMsg(server,81,accept);
                    Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single().OperationId == sold.OperationId &&
                        Wallet(server,first)[0] == 15300, "wire repeat of the sale settles neither debt twice");
                    server.SimulateCrashDispose();
                    server = new WorldServerHost(world,new ModApiSmokeTransport(),cfg);
                    var receiptAfterRestart = server.Economy.CargoStatus(first.PlayerId,accept.WorldEpoch,accept.RequestId);
                    Assert(receiptAfterRestart.OperationId == sold.OperationId && receiptAfterRestart.SoldIds.SequenceEqual(ids) &&
                        !string.IsNullOrEmpty(sold.Detail) && sold.Detail == receiptAfterRestart.Detail &&
                        Wallet(server,first)[0] == 15300 && Wallet(server,second)[0] == 10000 &&
                        !ids.Any(server.Economy.IsCargoCreditCollateral), "cold replay handles legacy v3 + v3 + persisted v6 sale");
                    return;
                }
                var promoteCredit = server.Economy.FenceBulkCargoCredit;
                server.Economy.FenceBulkCargoCredit = _ => throw new IOException("fixture cannot persist marker");
                var beforeFunds = Wallet(server, first)[0];
                var beforeOp = server.Database.LastOperationId;
                var deniedOrder = Buy(true, 2);
                SendModWireMsg(server,81,deniedOrder);
                var wireRefusal = tx.Sent.Select(p => p.Msg).OfType<CargoTradeQuoteMsg>().Last();
                Assert(wireRefusal.Code == CargoTxCode.Rejected && wireRefusal.Detail.Contains("placement") &&
                    server.Database.LastOperationId == beforeOp && Wallet(server,first)[0] == beforeFunds,
                    "the network must reject bulk credit before pricing or spawning without placement evidence");
                // The rest tests the candidate accounting service, not an enabled physical bulk purchase.
                CargoTradeQuoteMsg Candidate(ClientIdentity who, CargoTradeQuoteRequestMsg order) =>
                    server.Economy.QuoteCargo(catalog, who.PlayerId, port.Anchor, order, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                var unfenced = Candidate(first, deniedOrder);
                SendModWireMsg(server,81,Confirm(server,unfenced));
                Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Last().Code == CargoTxCode.Busy &&
                    server.Database.LastOperationId == beforeOp && Wallet(server, first)[0] == beforeFunds &&
                    server.Economy.CargoCreditCollateral().Length == 0,
                    "failed marker makes zero changes to wallet, stock, WAL or collateral");
                server.Economy.FenceBulkCargoCredit = promoteCredit;
                var batchOrder = Buy(true, 2);
                var otherOrder = Buy(true, 2);
                Assert(Candidate(first, Buy(true, 3)).Code != CargoTxCode.Ok, "no partial loan when third unit has no remaining credit");
                var q = Candidate(first, batchOrder);
                Assert(q.Code == CargoTxCode.Ok && q.NetCost == 201, "two different native loan principals should be quoted as one order: " + q.Detail);
                var otherQ = Candidate(second, otherOrder);
                var batchCommit = Confirm(server,q);
                tx.Sent.Clear();
                SendModWireMsg(server, 81, batchCommit);
                var saved = tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single();
                Assert(saved.Code == CargoTxCode.Ok && saved.ChangedCredit && saved.GrantedIds.Distinct().Count() == 2 &&
                    saved.GrantedIds.All(server.Economy.IsCargoCreditCollateral) && Wallet(server, first)[0] == 9799,
                    "two separately identified collateral grants and precise aggregate debit");
                SendModWireMsg(server, 82, Confirm(server,otherQ));
                Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Last().Code != CargoTxCode.Ok &&
                    Wallet(server, second)[0] == 10000, "stale competing batch never debited");
                tx.Sent.Clear();
                SendModWireMsg(server, 81, batchCommit);
                Assert(tx.Sent.Select(p => p.Msg).OfType<CargoTradeReceiptMsg>().Single().OperationId == saved.OperationId &&
                    Wallet(server, first)[0] == 9799, "retry never issues either collateral again");
                server.SimulateCrashDispose();
                if (!string.IsNullOrEmpty(old))
                {
                    var before = M4FileSnapshot(world);
                    Assert(RunOldServer(old, out string output, "--inspect-world-json", world, "--no-pause") != 0 &&
                        ChangedFiles(world,before).Length == 0, "pre-batch server refuses promoted world without touching it: " + output);
                    Console.WriteLine("Old reader CB1: ordinary provider accepted; promoted provider refused without writes. " + output.Trim());
                }
                var exportConfig = new ServerConfig { WorldId = cfg.WorldId, ImportOwnerPlayerId = first.PlayerId };
                string portable = world + "-lossy.json";
                var beforePortable = M4FileSnapshot(world);
                foreach (Guid owner in new[] { Guid.Empty, first.PlayerId })
                {
                    bool refused = false;
                    try { SailwindCoop.Server.PortableWorldTransferCli.WriteCopy(world, portable, exportConfig, owner); }
                    catch (InvalidDataException ex) { refused = ex.Message.Contains("bulk cargo credit"); }
                    Assert(refused && !File.Exists(portable) && ChangedFiles(world,beforePortable).Length == 0,
                        "portable export cannot silently turn collateral into unencumbered cargo (including before checkpoint)");
                }
                string unfencedCopy = world + "-without-credit-marker";
                CopyFixture(unfencedCopy);
                string marker = Path.Combine(unfencedCopy, CheckpointWriter.DurableCommandArchiveMarker);
                string stamp = File.ReadAllText(marker);
                Assert(stamp.Contains("CB1\n"), "physical checkout marker carried the batch feature");
                File.WriteAllText(marker, stamp.Replace("CB1\n", ""));
                var beforeBrokenReplay = M4FileSnapshot(unfencedCopy);
                bool brokenRejected = false;
                try { WalJournal.ScanReadOnly(unfencedCopy, 0, out _); }
                catch (InvalidDataException ex) { brokenRejected = ex.Message.Contains("CargoBatchCreditV1"); }
                Assert(brokenRejected && ChangedFiles(unfencedCopy, beforeBrokenReplay).Length == 0,
                    "current reader refuses stranded v6 records even when checkpoint predates their promotion");
                server = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
                var recoveredBatch = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, batchCommit, 4000, out bool applied, out _, out _);
                Assert(!applied && recoveredBatch.OperationId == saved.OperationId && recoveredBatch.GrantedIds.SequenceEqual(saved.GrantedIds) &&
                    Wallet(server, first)[0] == 9799, "restart already knows exact settled batch");
                if (batchSale)
                {
                    uint[] sellIds = saved.GrantedIds;
                    if (mixedSale)
                    {
                        var regularQuote = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Buy(false), 4030);
                        var regular = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, Confirm(server,regularQuote), 4031, out applied, out _, out _);
                        Assert(applied && regular.Code == CargoTxCode.Ok && !regular.ChangedCredit && regular.GrantedIds.Length == 1,
                            "full-price crate has no collateral row");
                        // Deliberately put the ordinary crate first: release decisions cannot rely on array position or a common amount.
                        sellIds = new[] { regular.GrantedIds[0], saved.GrantedIds[0] };
                    }
                    int beforeSale = mixedSale ? 7199 : 9799, afterSale = mixedSale ? 16779 : 15300;
                    foreach (uint id in sellIds)
                    {
                        var crate = server.Database.Items[id]; crate.LocalPos = port.Warehouse;
                        crate.ExtraValues = new EoCargoCondition(100, 0, 0, 0).Append(crate.ExtraValues);
                    }
                    var sellAll = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = port.Id, Currency = port.Currency,
                        Sales = sellIds.Select(id => new CargoSellLine { ItemId = id, Revision = server.Database.Items[id].ItemRevision }).ToArray() };
                    Assert(server.Economy.QuoteCargo(catalog, second.PlayerId, port.Anchor, sellAll, 4050).Code != CargoTxCode.Ok,
                        "cannot settle another borrower's basket");
                    var offer = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, sellAll, 4051);
                    Assert(offer.Code == CargoTxCode.Ok && offer.NetCost == beforeSale - afterSale, "both sales must settle their individual loans in one quote: " + offer.Detail);
                    var accept = Confirm(server, offer);
                    var last = server.Database.Items[sellIds[1]];
                    last.Nailed = true;
                    var denied = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, accept, 4052, out applied, out _, out _);
                    Assert(!applied && denied.Code != CargoTxCode.Ok && saved.GrantedIds.All(server.Economy.IsCargoCreditCollateral) &&
                        Wallet(server, first)[0] == beforeSale, "no partial surrender if the last crate changed");
                    last.Nailed = false; sellAll.RequestId = Guid.NewGuid();
                    offer = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, sellAll, 4053);
                    accept = Confirm(server, offer);
                    var paidAll = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, accept, 4054, out applied, out _, out _);
                    Assert(applied && paidAll.Code == CargoTxCode.Ok && paidAll.ChangedCredit && paidAll.SoldIds.SequenceEqual(sellIds) &&
                        !sellIds.Any(server.Economy.IsCargoCreditCollateral) && Wallet(server, first)[0] == afterSale,
                        "precise per-item release and one canonical net deposit");
                    server.SimulateCrashDispose();
                    server = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
                    var replayedSale = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, accept, 4100, out applied, out _, out _);
                    Assert(!applied && replayedSale.OperationId == paidAll.OperationId && Wallet(server, first)[0] == afterSale &&
                        !string.IsNullOrEmpty(paidAll.Detail) && replayedSale.Detail == paidAll.Detail &&
                        !sellIds.Any(server.Economy.IsCargoCreditCollateral) &&
                        sellIds.All(id => server.Database.Items[id].Placement == ItemPlacementKind.Tombstone) &&
                        server.Economy.IsCargoCreditCollateral(saved.GrantedIds[1]) == mixedSale,
                        "cold restart preserves the exact settled and outstanding debts, tombstones, wallet and one receipt");
                    if (!string.IsNullOrEmpty(old))
                    {
                        server.WriteEmbeddedCheckpoint();
                        string checkpointed = world + "-committed-checkpoint";
                        CopyFixture(checkpointed);
                        var before = M4FileSnapshot(checkpointed);
                        Assert(RunOldServer(old, out string output, "--inspect-world-json", checkpointed, "--no-pause") != 0 &&
                            ChangedFiles(checkpointed, before).Length == 0, "pre-batch server rejects the completed checkpoint too: " + output);
                    }
                    return;
                }
                for (int i = 0; i < saved.GrantedIds.Length; i++)
                {
                    var id = saved.GrantedIds[i];
                    var item = server.Database.Items[id]; item.LocalPos = port.Warehouse;
                    var payoff = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = -1, Currency = byte.MaxValue, PayoffItemId = id };
                    Assert(server.Economy.QuoteCargo(catalog, second.PlayerId, port.Anchor, payoff, 4100+i).Code != CargoTxCode.Ok,
                        "second player is not the borrower");
                    var due = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, payoff, 4200+i);
                    Assert(due.Code == CargoTxCode.Ok && due.NetCost == (i == 0 ? 4420 : 4079),
                        "each original crate retains its precise principal and rounded interest: " + due.NetCost);
                    var paid = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, Confirm(server,due), 4300+i, out applied, out _, out _);
                    Assert(applied && paid.Code == CargoTxCode.Ok && !server.Economy.IsCargoCreditCollateral(id),
                        "repaying one crate releases only its own debt");
                }
                Assert(Wallet(server, first)[0] == 1300 && Wallet(server, second)[0] == 10000, "final borrower and other wallet exact");
                return;
            }
            actor.Reputation[0] = 299;
            server.Database.Players[second.PlayerId].Reputation[0] = 300;
            // A normal client character snapshot is not the world's reputation ledger in a credit world.
            SendModWireMsg(server, 81, new PlayerCharacterStateMsg { Food = 60, Reputation = new[] { 300, 0, 0 } });
            Assert(actor.Reputation[0] == 299 && actor.Food == 60 &&
                server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Buy(true), 500).Code != CargoTxCode.Ok,
                "native admission reads canonical points, not synced character values");
            actor.Reputation[0] = 300;
            // Legacy earnings are replaced by server receipts in this profile; a negative ordinary expense still applies.
            tx.Sent.Clear();
            SendModWireMsg(server, 81, new WalletDeltaMsg { Seq = 1, Delta = new[] { 1, 0, 0, 0 } });
            Assert(Wallet(server, first)[0] == 10000 && tx.Sent.Any(s => s.SessionId == 81 && s.Msg is GameplayNoticeMsg),
                "noncanonical earnings are not recorded and actor sees a notice");
            Assert(tx.Sent.Any(s=>s.SessionId==81 && s.Msg is WalletStateMsg m &&
                m.AckSeq == 1 && m.Currency[0] == 10000), "rejected earnings reconcile the optimistic balance and clear the actor's pending delta");
            Wallet(server, first)[1] = 100;
            tx.Sent.Clear();
            SendModWireMsg(server, 81, new WalletDeltaMsg { Seq = 2, Delta = new[] { 1, -1, 0, 0 } });
            Assert(tx.Sent.Any(s=>s.SessionId==81 && s.Msg is WalletStateMsg m &&
                m.AckSeq == 2 && m.Currency[0] == 10000 && m.Currency[1] == 99) && Wallet(server, first)[1] == 99,
                "mixed delta reconciles blocked income without rolling back ordinary expenses");
            var crew = server.Database.Crews[actor.CrewId];
            var priorMission = new MissionEntry { MissionIndex = 0, OriginPort = 0, DestinationPort = 1, GoodCount = 1,
                GoodPrefabIndex = 10, TotalPrice = 120, DueDay = 20 };
            var finished = priorMission;
            finished.DeliveredGoods = 1;
            crew.SavedMissions.Add(priorMission);
            tx.Sent.Clear();
            SendModWireMsg(server, 81, new MissionDeliverMsg { InstanceId = 2, PrefabIndex = 10, PortIndex = 1 });
            Assert(tx.Sent.Any(s=>s.SessionId==81 && s.Msg is GameplayNoticeMsg n && n.Detail.Contains("Native missions")) &&
                !tx.Sent.Any(s=>s.Msg is MissionDeliverMsg), "native delivery is refused before forwarding to bubble authority");
            SendModWireMsg(server, 81, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = 0,
                Op = CrewMissionOp.DeliverCargo, BaseMissions = new[] { priorMission }, Missions = new[] { finished },
                DeliveredIncrement = 1, MissionCompleted = true, RewardAmount = 120 });
            Assert(crew.SavedMissions.Single().DeliveredGoods == 0,
                "delivery refusal preserves the journal and does not record an unpaid completion");
            SendModWireMsg(server, 81, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = 0,
                Op = CrewMissionOp.AbandonSlot, BaseMissions = new[] { priorMission } });
            Assert(crew.SavedMissions.Count == 0, "preexisting native missions can still be abandoned");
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
            if (standalone)
            {
                CargoTradeQuoteRequestMsg Pay() => new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(),
                    PortId = -1, Currency = byte.MaxValue, PayoffItemId = collateral };
                var item = server.Database.Items[collateral];
                item.LocalPos = port.Warehouse;
                item.Health = 0.4f; // not eligible for sale; no price/condition evidence needed
                stock = server.Database.Sidecars["cargo.v1.stock.0"].ToArray();
                var paid = server.Database.Sidecars["cargo.v1.pricegrid.items"].ToArray();
                server.WriteEmbeddedCheckpoint();
                tx.Sent.Clear();
                SendModWireMsg(server, 82, Pay());
                Assert(tx.Sent.Any(s=>s.SessionId==82 && s.Msg is CargoTradeQuoteMsg m &&
                    m.Code == CargoTxCode.Rejected && m.Detail.Contains("negotiated")), "unnegotiated payment refused");
                Assert(server.Economy.QuoteCargo(catalog, second.PlayerId, port.Anchor, Pay(), 600).Code != CargoTxCode.Ok &&
                    server.Economy.QuoteCargo(catalog, first.PlayerId, Vector3.zero, Pay(), 600).Code != CargoTxCode.Ok,
                    "only present borrower can request repayment");
                var stale = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Pay(), 610);
                Assert(stale.Code == CargoTxCode.Ok && stale.NetCost == 8499, "damaged collateral can be repaid intact");
                Wallet(server, first)[0]--;
                var denied = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, Confirm(server, stale), 615,
                    out bool changed, out _, out _);
                Assert(!changed && denied.Code == CargoTxCode.StaleQuote, "wallet change invalidates payoff");
                Wallet(server, first)[0] = 8498;
                Assert(server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Pay(), 620).Code != CargoTxCode.Ok,
                    "no overdraft for payoff");
                Wallet(server, first)[0] = 8999;
                stale = server.Economy.QuoteCargo(catalog, first.PlayerId, port.Anchor, Pay(), 625);
                item.LocalPos = Vector3.zero;
                denied = server.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, Confirm(server, stale), 630,
                    out changed, out _, out _);
                Assert(!changed && denied.Code == CargoTxCode.Rejected && server.Economy.IsCargoCreditCollateral(collateral),
                    "crate must remain in the warehouse at confirmation");
                item.LocalPos = port.Warehouse;
                uint revision = item.ItemRevision;
                tx.Sent.Clear();
                SendModWireMsg(server, 81, Pay());
                var pay = tx.Sent.Where(s=>s.SessionId==81).Select(s=>s.Msg).OfType<CargoTradeQuoteMsg>().Single();
                Assert(pay.Code == CargoTxCode.Ok && pay.NetCost == 8499 && pay.Detail.Contains("4999") &&
                    pay.Detail.Contains("3500") && Wallet(server, first)[0] == 8999, "quote displays both components before debit");
                settle = Confirm(server, pay);
                SendModWireMsg(server, 81, settle);
                var result = tx.Sent.Where(s=>s.SessionId==81).Select(s=>s.Msg).OfType<CargoTradeReceiptMsg>().Single();
                settleOp = result.OperationId;
                Assert(result.Code == CargoTxCode.Ok && result.NetCost == 8499 && settleOp > borrowOp &&
                    Wallet(server, first)[0] == 500 && Wallet(server, second)[0] == 10000 &&
                    tx.Sent.Any(s=>s.SessionId==82 && s.Msg is FinancedCargoMsg m && m.InstanceIds.Length == 0) &&
                    !tx.Sent.Any(s=>s.Msg is DespawnObjectMsg || s.Msg is MarketSnapshotMsg) &&
                    result.SoldIds.Length == 0 && result.GrantedIds.Length == 0 &&
                    !server.Economy.IsCargoCreditCollateral(collateral) && ReferenceEquals(item, server.Database.Items[collateral]) &&
                    item.ItemRevision == revision && item.Health == 0.4f &&
                    stock.SequenceEqual(server.Database.Sidecars["cargo.v1.stock.0"]) &&
                    paid.SequenceEqual(server.Database.Sidecars["cargo.v1.pricegrid.items"]),
                    "standalone debit and public release without cargo, condition, stock or paid index changes");
            }
        }
        finally { server.SimulateCrashDispose(); }

        if (standalone)
        {
            using var restored = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
            var duplicate = restored.Economy.CommitCargo(catalog, first.PlayerId, port.Anchor, settle, 1150,
                out bool debited, out _, out _);
            Assert(!debited && duplicate.OperationId == settleOp && Wallet(restored, first)[0] == 500 &&
                !restored.Economy.IsCargoCreditCollateral(collateral) && restored.Database.Items[collateral].Health == 0.4f &&
                restored.Database.Items[collateral].Placement == ItemPlacementKind.WorldShore &&
                restored.Database.Items[collateral].OwnerPlayerId == first.PlayerId &&
                stock.SequenceEqual(restored.Database.Sidecars["cargo.v1.stock.0"]) &&
                restored.Economy.CargoStatus(first.PlayerId, restored.Database.WorldEpoch, settle.RequestId).OperationId == settleOp,
                "standalone WAL replay, duplicate confirmation and journal status preserve precise debit and damaged cargo");
            return;
        }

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
