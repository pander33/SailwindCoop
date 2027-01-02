using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void WriteCarrierBackupFixture(string world)
    {
        // Synthetic fixture for the authoritative route; it is not deployed
        // pricing evidence. The parser still verifies the actual native math.
        File.WriteAllText(Path.Combine(world, CargoCarrierFeeCatalog.FileName), @"{
            ""Format"":1,""GameVersion"":""1.0.2"",""GameBuild"":""27229928"",
            ""GameAssemblySha256"":""" + CargoPriceGridProvider.GameAssemblyDigest + @""",
            ""FxMode"":""Vanilla"",""FxDay"":1,""Rates"":[1,1,1,1],""MaximumDays"":30,
            ""Carriers"":[{""CarrierId"":5,""Currency"":0,""X"":-43635,""Y"":3,""Z"":-44085,
            ""Reach"":15,""TransportMultiplier"":1,""StorageMultiplier"":1,""Items"":[
            {""Prefab"":53,""Mass"":4,""Value"":100,""Amount"":1,""Health"":100,""ExactNativeCrate"":false,""ObservedStoreFee"":2,
             ""ObservedWithdrawFees"":{""0"":0,""1"":0,""2"":5,""30"":100}},
            {""Prefab"":54,""Mass"":4,""Value"":100,""Amount"":0,""Health"":100,""ExactNativeCrate"":true,""ObservedStoreFee"":2,
             ""ObservedWithdrawFees"":{""0"":0,""1"":0,""2"":5,""30"":100}}]}]
        }");
    }

    private static void TestManagedCarrierCheckout(string tempRoot)
    {
        foreach (var policy in new[] { ItemOwnershipPolicy.CoopProtected, ItemOwnershipPolicy.StrictPersonal })
            TestManagedCarrierCheckout(tempRoot, policy);
    }

    private static void TestManagedCarrierCheckout(string tempRoot, ItemOwnershipPolicy policy)
    {
        const int prefab = 53, port = 5;
        const uint itemId = 7001, emptyCrateId = 7002;
        string worldId = "carrier-ledger-" + policy;
        string world = Path.Combine(tempRoot, worldId);
        Directory.CreateDirectory(world);
        var anchor = new Vector3(-43635, 3, -44085);
        WriteCarrierBackupFixture(world);
        var config = new ServerConfig { UseRealStarterWorld = false, WorldId = worldId,
            ShareMods = false, Port = 0, AuthoritativeCargoCarrierFees = true, ItemOwnershipPolicy = policy };
        var first = IdentityCrypto.GenerateIdentity();
        var other = IdentityCrypto.GenerateIdentity();
        var distant = IdentityCrypto.GenerateIdentity();
        const HelloExtClientFeatures flags = HelloExtClientFeatures.AuthoritativeCargoCarrierFees |
            HelloExtClientFeatures.CargoStorageAge;
        var transport = new ModApiSmokeTransport();
        CarrierCommitMsg paidStore, paidWithdraw, paidRestow;
        uint storedRevision, removedRevision;
        T Reply<T>(uint sid, Guid request) where T : class, INetMessage => transport.Sent
            .Where(s => s.SessionId == sid).Select(s => s.Msg).OfType<T>().Last(r =>
                (r is CarrierQuoteMsg q && q.RequestId == request) || (r is CarrierReceiptMsg receipt && receipt.RequestId == request));
        CarrierQuoteRequestMsg QuoteInput(WorldServerHost host, ItemRecord item, bool withdraw) => new CarrierQuoteRequestMsg
        {
            RequestId = Guid.NewGuid(), WorldEpoch = host.Database.WorldEpoch, ItemId = item.ItemId,
            ItemRevision = item.ItemRevision, PortId = port, Withdraw = withdraw,
        };
        CarrierCommitMsg Confirm(CarrierQuoteMsg quote, CarrierQuoteRequestMsg input) => new CarrierCommitMsg
        { RequestId = input.RequestId, QuoteId = quote.QuoteId, WorldEpoch = input.WorldEpoch };

        using (var host = new WorldServerHost(world, transport, config))
        {
            uint actor = AuthenticateModClient(host, transport, 70, first, "Payer", null, out bool rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected && transport.Sent.Any(s => s.SessionId == 70 && s.Msg is HelloExtAckMsg ack && ack.Mode == 1 &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoCarrierFees) != 0),
                "negotiated carrier fee support survives authenticated join");
            uint rival = AuthenticateModClient(host, transport, 71, other, "Rival", null, out rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected, "competing actor authenticated");
            uint remote = AuthenticateModClient(host, transport, 73, distant, "Distant", null, out rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected, "distant actor authenticated");
            SendModWireMsg(host, 70, new PlayerStateMsg { NetId = actor, Frame = CoordFrame.World, Pos = anchor, Rot = Quaternion.identity });
            SendModWireMsg(host, 71, new PlayerStateMsg { NetId = rival, Frame = CoordFrame.World, Pos = anchor, Rot = Quaternion.identity });
            SendModWireMsg(host, 73, new PlayerStateMsg { NetId = remote, Frame = CoordFrame.World,
                Pos = anchor + new Vector3(10000f, 0, 0), Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var source = new ItemRecord { ItemId = itemId, PrefabIndex = prefab, LocalPos = anchor, LastConfirmedPos = anchor,
                IsSold = true, Amount = 1, Health = 100, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = other.PlayerId };
            host.Database.Items[itemId] = source;
            var emptyCrate = new ItemRecord { ItemId = emptyCrateId, PrefabIndex = 54, LocalPos = anchor, LastConfirmedPos = anchor,
                IsSold = true, Amount = 0, Health = 100, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = other.PlayerId };
            host.Database.Items[emptyCrateId] = emptyCrate;
            host.Database.NextItemId = emptyCrateId + 1;
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _);
            wallet[0] = 100;
            var ownerBalance = host.Economy.ResolveActiveWallet(host.Database.Players[other.PlayerId], out _);
            ownerBalance[0] = 200;
            host.WriteEmbeddedCheckpoint();
            transport.Sent.Clear();

            // Old moving state never places this cargo in a managed cart for free.
            SendModWireMsg(host, 70, new ItemStateMsg { InstanceId = (int)itemId, PrefabIndex = prefab, Revision = 20,
                Frame = CoordFrame.World, Pos = anchor, Rot = Quaternion.identity, CargoPort = port, Sold = true });
            Assert(host.Database.Items[itemId].ItemRevision == 1 && string.IsNullOrEmpty(source.SceneKey),
                "legacy item frames cannot sneak cargo into the managed cart");
            var crateInput = QuoteInput(host, emptyCrate, withdraw: false);
            SendModWireMsg(host, 70, crateInput);
            var unsealed = Reply<CarrierQuoteMsg>(70, crateInput.RequestId);
            Assert(unsealed.Code == CargoTxCode.Rejected && unsealed.QuoteId == Guid.Empty && wallet[0] == 100 &&
                string.IsNullOrEmpty(emptyCrate.SceneKey), "native empty crates cannot be stored and cannot charge a fee");

            var outside = QuoteInput(host, source, withdraw: false);
            SendModWireMsg(host, 73, outside);
            Assert(Reply<CarrierQuoteMsg>(73, outside.RequestId).Code == CargoTxCode.Rejected,
                "an authenticated but distant actor cannot use the managed carrier");
            var payer = host.Database.Players[first.PlayerId];
            var owner = host.Database.Players[other.PlayerId];
            Assert(host.Economy.OwnershipPolicy == policy &&
                !host.Economy.CanSellCargo(payer, source) && host.Economy.CanSellCargo(owner, source),
                "both protected policy names still enforce the original owner's sale rights");
            source.Placement = ItemPlacementKind.PlayerHand;
            source.HolderPlayerId = other.PlayerId;
            var heldByOther = QuoteInput(host, source, withdraw: false);
            SendModWireMsg(host, 70, heldByOther);
            Assert(Reply<CarrierQuoteMsg>(70, heldByOther.RequestId).Code == CargoTxCode.Rejected &&
                source.HolderPlayerId == other.PlayerId && wallet[0] == 100 && ownerBalance[0] == 200,
                "shared carrier use cannot take a crate from another player's hand");
            source.Placement = ItemPlacementKind.WorldShore;
            source.HolderPlayerId = Guid.Empty;

            // Represent pre-existing authoritative collateral only inside this
            // in-memory fixture. It is not a loan transaction or fixture data to deploy.
            const string collateralSidecar = "cargo.v1.credit";
            using (var buffer = new MemoryStream())
            using (var closedOver = new BinaryWriter(buffer))
            {
                closedOver.Write(itemId);
                closedOver.Write(other.PlayerId.ToByteArray());
                closedOver.Write(0);
                closedOver.Write(42);
                closedOver.Write(8);
                closedOver.Write((byte)0);
                closedOver.Flush();
                host.Database.Sidecars[collateralSidecar] = buffer.ToArray();
            }
            var collateral = QuoteInput(host, source, withdraw: false);
            SendModWireMsg(host, 70, collateral);
            Assert(host.Economy.IsCargoCreditCollateral(itemId) &&
                Reply<CarrierQuoteMsg>(70, collateral.RequestId).Code == CargoTxCode.Rejected &&
                string.IsNullOrEmpty(source.SceneKey) && wallet[0] == 100 && ownerBalance[0] == 200,
                "a financed crate cannot be moved into the cart through the sale-policy alias");
            host.Database.Sidecars.Remove(collateralSidecar);
            // Under CoopProtected/StrictPersonal, another player cannot lock someone else's personal crate into their personal cart.
            var foreignStoreAttempt = QuoteInput(host, source, withdraw: false);
            SendModWireMsg(host, 70, foreignStoreAttempt);
            Assert(Reply<CarrierQuoteMsg>(70, foreignStoreAttempt.RequestId).Code == CargoTxCode.Rejected && wallet[0] == 100,
                "protected policy blocks storing another player's personal cargo into a different player's personal cart");
            // Switch source to Public so both actors may compete to store it into their own personal carts.
            source.AccessMode = ItemAccessMode.Public;
            source.OwnerPlayerId = Guid.Empty;
            var rivalAttempt = QuoteInput(host, source, withdraw: false);
            SendModWireMsg(host, 71, rivalAttempt);
            var competing = Reply<CarrierQuoteMsg>(71, rivalAttempt.RequestId);
            Assert(competing.Code == CargoTxCode.Ok && ownerBalance[0] == 200,
                "nearby actor can independently obtain a competing quote without being charged");
            var input = QuoteInput(host, source, withdraw: false);
            SendModWireMsg(host, 70, input);
            var quote = Reply<CarrierQuoteMsg>(70, input.RequestId);
            Assert(quote.Code == CargoTxCode.Ok && quote.Fee == 2 && wallet[0] == 100 && quote.QuoteId != Guid.Empty,
                "nearby loose native Store is priced without charging on quote");
            paidStore = Confirm(quote, input);
            SendModWireMsg(host, 70, paidStore);
            var storedReceipt = Reply<CarrierReceiptMsg>(70, input.RequestId);
            var stored = host.Database.Items[itemId];
            storedRevision = stored.ItemRevision;
            Assert(storedReceipt.Code == CargoTxCode.Ok && storedReceipt.ItemRevision == storedRevision &&
                storedReceipt.OperationId != 0 && wallet[0] == 98 && WorldServerHost.CargoCarrierIndex(stored) == port &&
                stored.CargoCarrierOwnerPlayerId == first.PlayerId &&
                stored.DaysInStorage == 0 && stored.CargoStorageLastCountedDay == host.Database.GameDay &&
                stored.AccessMode == ItemAccessMode.Public && ownerBalance[0] == 200,
                "depositor stores into personal cart with one debit to own wallet");
            SendModWireMsg(host, 71, Confirm(competing, rivalAttempt));
            Assert(Reply<CarrierReceiptMsg>(71, rivalAttempt.RequestId).Code == CargoTxCode.StaleQuote &&
                ownerBalance[0] == 200 && wallet[0] == 98, "competing quote cannot place or charge a second time");
            Assert(transport.Sent.Any(s => s.SessionId == 70 && s.Msg is CarrierPlacementMsg p &&
                p.Item.InstanceId == itemId && p.Item.CargoPort == port && p.Item.HolderNetId == 0 &&
                p.Item.Revision == storedRevision), "managed store projected directly to actor");
            Assert(!transport.Sent.Any(s => s.SessionId == 71 && s.Msg is CarrierPlacementMsg p &&
                p.Item.InstanceId == itemId && p.Item.CargoPort == port) &&
                transport.Sent.Any(s => s.SessionId == 71 && s.Msg is DespawnObjectMsg d &&
                d.Kind == (byte)NetObjKind.Item && d.InstanceId == itemId),
                "nearby observer receives despawn rather than seeing another player's personal cart item");
            Assert(!transport.Sent.Any(s => s.SessionId == 73 && s.Msg is CarrierPlacementMsg),
                "distant actor receives no out-of-scope carrier placement");
            var rivalWithdraw = QuoteInput(host, stored, withdraw: true);
            SendModWireMsg(host, 71, rivalWithdraw);
            Assert(Reply<CarrierQuoteMsg>(71, rivalWithdraw.RequestId).Code == CargoTxCode.Rejected && ownerBalance[0] == 200,
                "another player cannot withdraw an item from the depositor's personal cart");
            SendModWireMsg(host, 70, paidStore);
            Assert(Reply<CarrierReceiptMsg>(70, input.RequestId).OperationId == storedReceipt.OperationId && wallet[0] == 98,
                "retransmitting a carrier confirmation cannot charge again");
            SendModWireMsg(host, 71, new CarrierStatusMsg { RequestId = paidStore.RequestId, WorldEpoch = paidStore.WorldEpoch });
            Assert(Reply<CarrierReceiptMsg>(71, paidStore.RequestId).Code == CargoTxCode.NotFound,
                "another actor cannot read the stored receipt");

            int day = host.Database.GameDay;
            host.Database.GameDay += 2;
            host.AdvanceCargoStorageAge(day);
            var withdraw = QuoteInput(host, stored, withdraw: true);
            SendModWireMsg(host, 70, withdraw);
            var release = Reply<CarrierQuoteMsg>(70, withdraw.RequestId);
            Assert(release.Code == CargoTxCode.Ok && release.Fee == 5 && wallet[0] == 98,
                "withdrawal uses the server's elapsed days, not a local fee claim");
            var stale = Confirm(release, withdraw);
            host.Database.GameDay++; host.AdvanceCargoStorageAge(day + 2);
            SendModWireMsg(host, 70, stale);
            Assert(Reply<CarrierReceiptMsg>(70, stale.RequestId).Code == CargoTxCode.StaleQuote && wallet[0] == 98,
                "aging after the quote provides no silent reprice or charge");
            withdraw = QuoteInput(host, stored, withdraw: true);
            SendModWireMsg(host, 70, withdraw);
            release = Reply<CarrierQuoteMsg>(70, withdraw.RequestId);
            Assert(release.Code == CargoTxCode.Ok && release.Fee == 10, "new quote uses new elapsed days");
            paidWithdraw = Confirm(release, withdraw);
            SendModWireMsg(host, 70, paidWithdraw);
            var withdrawn = host.Database.Items[itemId];
            removedRevision = withdrawn.ItemRevision;
            Assert(Reply<CarrierReceiptMsg>(70, paidWithdraw.RequestId).Code == CargoTxCode.Ok && wallet[0] == 88 &&
                withdrawn.Placement == ItemPlacementKind.PlayerHand && withdrawn.HolderPlayerId == first.PlayerId &&
                withdrawn.CargoCarrierOwnerPlayerId == Guid.Empty &&
                withdrawn.SceneKey == "" && withdrawn.AccessMode == ItemAccessMode.Public && ownerBalance[0] == 200 &&
                removedRevision > storedRevision, "depositor withdrawal atomically charges the payer and clears cart ownership");
            Assert(transport.Sent.Any(s => s.SessionId == 70 && s.Msg is CarrierPlacementMsg p &&
                p.Item.InstanceId == itemId && p.Item.CargoPort == -1 && p.Item.HolderNetId == actor &&
                p.Item.Revision == removedRevision), "managed handover projects authoritative holder only after commit");
            Assert(transport.Sent.Any(s => s.SessionId == 71 && s.Msg is CarrierPlacementMsg p &&
                p.Item.InstanceId == itemId && p.Item.CargoPort == -1 && p.Item.HolderNetId == actor &&
                p.Item.Revision == removedRevision), "nearby observer sees withdrawn cargo appear in depositor's hand");
            // A crate already imported into storage from a legacy save has an exact,
            // pinned charge, and aging past the verified ceiling must not trap it.
            emptyCrate.SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + port);
            emptyCrate.LastConfirmedSceneKey = emptyCrate.SceneKey;
            emptyCrate.DaysInStorage = 31;
            emptyCrate.CargoStorageLastCountedDay = host.Database.GameDay;
            var oldCrate = QuoteInput(host, emptyCrate, withdraw: true);
            SendModWireMsg(host, 71, oldCrate);
            var oldQuote = Reply<CarrierQuoteMsg>(71, oldCrate.RequestId);
            Assert(oldQuote.Code == CargoTxCode.Ok && oldQuote.Fee == 100 && ownerBalance[0] == 200,
                "pre-existing empty crate remains withdrawable at the proven later-age cap");
            SendModWireMsg(host, 71, Confirm(oldQuote, oldCrate));
            Assert(Reply<CarrierReceiptMsg>(71, oldCrate.RequestId).Code == CargoTxCode.Ok &&
                ownerBalance[0] == 100 && host.Database.Items[emptyCrateId].HolderPlayerId == other.PlayerId,
                "verified capped withdrawal commits using server age and the matching wallet");
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, config))
        {
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _);
            var recovered = host.Database.Items[itemId];
            Assert(wallet[0] == 88 && recovered.ItemRevision == removedRevision + 1 &&
                recovered.HolderPlayerId == Guid.Empty && recovered.AccessMode == ItemAccessMode.Public &&
                recovered.Placement == ItemPlacementKind.WorldShore && recovered.CargoStorageStayRevision == removedRevision,
                "crash replays the debit and storage phase, then releases the disconnected hand once");
            uint actor = AuthenticateModClient(host, transport, 72, first, "Returned", null, out bool rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected && actor != 0, "payer can reconnect");
            SendModWireMsg(host, 72, new CarrierStatusMsg { RequestId = paidStore.RequestId, WorldEpoch = paidStore.WorldEpoch });
            var prior = Reply<CarrierReceiptMsg>(72, paidStore.RequestId);
            Assert(prior.Code == CargoTxCode.Ok && prior.ItemRevision == storedRevision &&
                !transport.Sent.Any(s => s.SessionId == 72 && s.Msg is CarrierPlacementMsg p && p.Item.Revision == storedRevision),
                "historical committed status does not move a newer item backwards");
            SendModWireMsg(host, 72, paidWithdraw);
            Assert(Reply<CarrierReceiptMsg>(72, paidWithdraw.RequestId).Code == CargoTxCode.Ok && wallet[0] == 88,
                "receipt dedup remains durable across crash and proof-of-possession reconnect");
            host.WriteEmbeddedCheckpoint();
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, config))
        {
            var recovered = host.Database.Items[itemId];
            Assert(recovered.ItemRevision == removedRevision + 1 && recovered.CargoStorageStayRevision == 0,
                "normal checkpoint persists the release revision without the ephemeral stay tag");
            uint actor = AuthenticateModClient(host, transport, 75, first, "Returned after checkpoint", null, out bool rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected, "payer can reconnect after checkpoint");
            SendModWireMsg(host, 75, new PlayerStateMsg { NetId = actor, Frame = CoordFrame.World, Pos = anchor, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            transport.Sent.Clear();
            SendModWireMsg(host, 75, new CarrierStatusMsg { RequestId = paidWithdraw.RequestId, WorldEpoch = paidWithdraw.WorldEpoch });
            Assert(Reply<CarrierReceiptMsg>(75, paidWithdraw.RequestId).Code == CargoTxCode.Ok &&
                !transport.Sent.Any(s => s.SessionId == 75 && s.Msg is CarrierPlacementMsg) &&
                recovered.HolderPlayerId == Guid.Empty && recovered.Placement == ItemPlacementKind.WorldShore,
                "a durable withdrawal receipt cannot restore a hand released by crash recovery");
            Assert(host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _)[0] == 88,
                "post-checkpoint recovery does not repeat the debit");

            host.OnPeerDisconnected(75, "carrier fixture disconnect");
            Assert(recovered.ItemRevision == removedRevision + 1 && recovered.Placement == ItemPlacementKind.WorldShore &&
                recovered.HolderPlayerId == Guid.Empty, "graceful disconnect does not release cargo twice");
            actor = AuthenticateModClient(host, transport, 76, first, "Returned after release", null, out rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected, "payer can reconnect after hand release");
            SendModWireMsg(host, 76, new PlayerStateMsg { NetId = actor, Frame = CoordFrame.World, Pos = anchor, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            transport.Sent.Clear();
            SendModWireMsg(host, 76, new CarrierStatusMsg { RequestId = paidWithdraw.RequestId, WorldEpoch = paidWithdraw.WorldEpoch });
            Assert(Reply<CarrierReceiptMsg>(76, paidWithdraw.RequestId).Code == CargoTxCode.Ok &&
                !transport.Sent.Any(s => s.SessionId == 76 && s.Msg is CarrierPlacementMsg),
                "historical success after ordinary disconnect cannot put released cargo back in hand");

            var restow = QuoteInput(host, recovered, withdraw: false);
            SendModWireMsg(host, 76, restow);
            var restowQuote = Reply<CarrierQuoteMsg>(76, restow.RequestId);
            Assert(restowQuote.Code == CargoTxCode.Ok && restowQuote.Fee == 2, "released item can be stored again");
            paidRestow = Confirm(restowQuote, restow);
            SendModWireMsg(host, 76, paidRestow);
            var receipt = Reply<CarrierReceiptMsg>(76, paidRestow.RequestId);
            Assert(receipt.Code == CargoTxCode.Ok, "restow yields a fresh success receipt");
            storedRevision = receipt.ItemRevision;
            host.WriteEmbeddedCheckpoint();
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, config))
        {
            var stored = host.Database.Items[itemId];
            Assert(stored.ItemRevision == storedRevision && stored.CargoStorageStayRevision == 0 &&
                WorldServerHost.CargoCarrierIndex(stored) == port && stored.CargoCarrierOwnerPlayerId == first.PlayerId,
                "cart storage and personal cart owner also survive a checkpoint with no runtime stay revision");
            uint actor = AuthenticateModClient(host, transport, 77, first, "Returned for stored receipt", null, out bool rejected,
                gameVersion: "1.0.2", coreFeatures: flags, carrierGame: CargoPriceGridProvider.GameAssemblyDigest);
            Assert(!rejected, "payer can reconnect after restow");
            SendModWireMsg(host, 77, new PlayerStateMsg { NetId = actor, Frame = CoordFrame.World, Pos = anchor, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            transport.Sent.Clear();
            SendModWireMsg(host, 77, new CarrierStatusMsg { RequestId = paidRestow.RequestId, WorldEpoch = paidRestow.WorldEpoch });
            Assert(Reply<CarrierReceiptMsg>(77, paidRestow.RequestId).Code == CargoTxCode.Ok &&
                transport.Sent.Any(s => s.SessionId == 77 && s.Msg is CarrierPlacementMsg p &&
                    p.Item.InstanceId == itemId && p.Item.CargoPort == port && p.Item.HolderNetId == 0 &&
                    p.Item.Revision == storedRevision) &&
                host.Economy.ResolveActiveWallet(host.Database.Players[first.PlayerId], out _)[0] == 86,
                "unchanged deposit receipt reprojects cart after checkpoint without a second debit");
        }
    }
}
