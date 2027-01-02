using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunNativeShelfCheckoutTests(string root)
    {
        Test("Host confirms the current shelf, even when scope, shop hours or validators changed without a WAL cut", () => TestAtomicCompassHost104(root));
        Test("Private encoded shelf intent recovers its single paid compass after a missed reply and readmission", () => TestAtomicCompassWire104(root));
        Test("An item-only v4 validator blocks a typed shelf both before and after the quote",
            () => TestAtomicCompassPolicy104<ItemOpValidatingEvent>(root, e => e.Verdict = PluginHookVerdict.Deny("item policy")));
        Test("An economy-only v4 validator blocks a typed shelf both before and after the quote",
            () => TestAtomicCompassPolicy104<EconomyOpValidatingEvent>(root, e => e.Verdict = PluginHookVerdict.Deny("economy policy")));
        Test("Typed ordinary shelf uses installed offers, one last-item winner and catalog-independent recovery", () => TestAtomicCompassReducer104(root));
        Test("Native shelf quote is pinned to one buyer's scope, retail price, revision and expiry",
            TestNativeShelfQuotePinning);
        Test("Scoped native shelf packets keep purchases private while buyers, observers and late joiners see stock",
            () => TestNativeShelfCheckoutRouting(root));
        Test("Atomic native shelf winner, personal wallet, stale age-out and restock survive WAL replay",
            () => TestAtomicNativeShelfCheckout(root, shared: false));
        Test("Atomic native shelf uncertain flush replays shared treasury, item and cooldown once",
            () => TestAtomicNativeShelfCheckout(root, shared: true));
    }

    private static void TestNativeShelfQuotePinning()
    {
        ushort site = 355;
        Assert(VanillaShelfSites.TryGet(site, out int prefab, out Vector3 anchor) && prefab == 80 &&
            VanillaShelfSites.IsNativeCheckoutSite(site) && !VanillaShelfSites.IsNativeCheckoutSite(4) &&
            !VanillaShelfSites.TryGet(0, out _, out _) && !VanillaShelfSites.TryGet(ushort.MaxValue, out _, out _),
            "stable 1-based geometry resolves its item and does not permit unknown IDs");
        NativeShelfOffer Offer(int cost) => new NativeShelfOffer(site, 0, prefab, 0, cost,
            anchor, Quaternion.identity, "ShelfFixture", 100, 1, dayOnly: true);
        Assert(!Offer(100).IsOpenAt(7.999f, -135000f) && Offer(100).IsOpenAt(8, -135000f) &&
            Offer(100).IsOpenAt(19f, -135000f) && !Offer(100).IsOpenAt(19.001f, -135000f) &&
            !Offer(100).IsOpenAt(23f, 270000f) && Offer(100).IsOpenAt(23.95f, 999000f) &&
            !Offer(100).IsOpenAt(0f, -999000f),
            "day-only pilot shelf follows native longitude, inclusive hours and one-way midnight wrap");
        Guid request = Guid.NewGuid();
        var issued = new NativeShelfCheckoutWire.Intent(request, site, 7, 4, NativeShelfCheckoutWire.QuoteRevision);
        var quote = new NativeShelfPreparedQuote(issued, Offer(100), 12, 1000);
        NativeShelfCheckoutWire.Intent Confirm(Guid id, uint scope, uint revision) =>
            new NativeShelfCheckoutWire.Intent(id, site, 7, scope, revision);
        long deadline = 1000 + NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L;
        Assert(quote.CanStillCommit(request, site, deadline) && !quote.CanStillCommit(request, site, deadline + 1),
            "an exact status can remain pending at the quote deadline, but the lease is not renewable");
        Assert(quote.CanUse(Confirm(request, 4, 12), Offer(100), 15999) &&
            !quote.CanUse(Confirm(request, 4, 12), Offer(101), 15999) &&
            !quote.CanUse(Confirm(request, 4, 12), Offer(100), 15999, Guid.NewGuid()) &&
            !quote.CanUse(Confirm(request, 5, 12), Offer(100), 15999) &&
            !quote.CanUse(Confirm(request, 4, 13), Offer(100), 15999) &&
            !quote.CanUse(Confirm(Guid.NewGuid(), 4, 12), Offer(100), 15999) &&
            !quote.CanUse(Confirm(request, 4, 12), Offer(100), 16001),
            "confirmation neither renews nor reprices the issued quote; old scope or future stock is invalid");
    }

    private static void TestNativeShelfCheckoutRouting(string root)
    {
        const ushort site = 355;
        Assert(VanillaShelfSites.TryGet(site, out int prefab, out Vector3 anchor), "audited geometry");
        Assert(WorldPortCatalog.FindNearestPort(anchor, out var port, out _) && port.PortIndex == 2, "Neverdin pilot port");
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        var features = DurableWorldFeatures.NativeShelfCheckoutV1 | DurableWorldFeatures.ScopedAuthorityV1;
        db.InitializeDurableCommandWorld(features);
        var ids = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(),
            IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        foreach (var id in ids)
        {
            var profile = db.GetOrCreatePlayer(id.PlayerId, "Shelf skipper", "npc:auto|scoped");
            profile.SupportKind = SupportAnchorKind.Shore;
            profile.SupportPos = ReferenceEquals(id, ids[3]) ? anchor + new Vector3(5000, 0, 0) : anchor;
            profile.HasCompletedInitialSpawn = true;
            profile.Currencies[0] = 100;
        }
        var world = Path.Combine(root, "shelf-transport-" + db.WorldId);
        using (var checkpoints = new CheckpointWriter(world))
        {
            checkpoints.AcquireWorldLock();
            checkpoints.CreateFreshDurableCommandLayout(features);
            checkpoints.EnsureTemplate();
            checkpoints.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }

        var cfg = new ServerConfig { WorldId = db.WorldId, RequireScopedAuthorityV1 = true, ShareMods = false };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        host.QualifiedNativeShelfSites = new[] { site };
        int retail = 50;
        host.ResolveQualifiedNativeShelfOffer = (buyer, id) => id == site
            ? new NativeShelfOffer(id, port.PortIndex, prefab, 0, retail, anchor,
                Quaternion.identity, "ShelfFixture", 100, 1, dayOnly: true)
            : null;
        WorldClientSession Join(uint sid, ClientIdentity id)
        {
            ScopedHello(host, cfg, wire, sid, id, ScopedTestFeatures | HelloExtClientFeatures.NativeShelfCheckoutV1,
                requiresScope: true, gameVersion: "1.0.4");
            ScopedSend(host, sid, new TemplateRequestMsg
            { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var begin = ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single();
            Assert(ScopedAuthorityWire.TryKey(begin, out var key), "scoped shelf admission starts");
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            var player = host.Sessions.ById[sid];
            Assert(player.Stage == PeerJoinStage.Playing && player.SupportsNativeShelfCheckout, "shelf admission negotiated");
            return player;
        }
        var buyer = Join(61, ids[0]);
        var observer = Join(62, ids[1]);
        var atSea = Join(64, ids[3]);
        Assert((atSea.Routing.RealPos - buyer.Routing.RealPos).sqrMagnitude >
            ScopedReplicationService.DefaultShoreItemRadiusMeters * ScopedReplicationService.DefaultShoreItemRadiusMeters,
            "fixture: an admitted observer is still sailing beyond shore item scope");
        NativeShelfCheckoutWire.Intent Intent(Guid request, uint revision) =>
            new NativeShelfCheckoutWire.Intent(request, site, buyer.Routing.BubbleId, buyer.Routing.BubbleEpoch, revision);
        OperationReceiptMsg Send(NativeShelfCheckoutWire.Intent intent, uint sid = 61)
        {
            wire.Sent.Clear();
            ScopedSend(host, sid, NativeShelfCheckoutWire.EncodeIntent(intent), PeerExt.MarketChannel);
            var results = wire.Sent.Where(p => p.SessionId == sid && p.Channel == PeerExt.MarketChannel)
                .Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Where(e => e.SubType == (ushort)WorldAdminSubType.NativeShelfCheckoutResultV1).ToArray();
            Assert(results.Length == 1 && NativeShelfCheckoutWire.TryResult(results[0], out _),
                "one authenticated reliable private shelf receipt");
            NativeShelfCheckoutWire.TryResult(results[0], out var result);
            return result;
        }

        ulong before = host.Database.LastOperationId;
        Guid request = Guid.NewGuid();
        host.Database.TimeOfDay = 19f;
        Assert(Send(Intent(request, NativeShelfCheckoutWire.QuoteRevision)).Status == (byte)OperationReceiptStatus.Rejected &&
            host.Database.LastOperationId == before, "no quote after close");
        Guid nightQuote = Guid.NewGuid();
        Assert(host.ExecuteAdminCommand("nightshops on").Contains("ShopsOpenAtNight=True") &&
            Send(Intent(nightQuote, NativeShelfCheckoutWire.QuoteRevision)).Status == (byte)OperationReceiptStatus.Applied,
            "night shops quote after the vanilla closing hour");
        host.ExecuteAdminCommand("nightshops off");
        Assert(Send(Intent(nightQuote, 0)).Status == (byte)OperationReceiptStatus.Rejected &&
            host.Database.LastOperationId == before,
            "a night quote cannot commit after nightshops is turned off");
        Assert(Send(Intent(Guid.NewGuid(), NativeShelfCheckoutWire.QuoteRevision)).Status == (byte)OperationReceiptStatus.Rejected,
            "vanilla hours return with the rule off");
        host.Database.TimeOfDay = 12f;
        Assert(Send(Intent(request, 0)).Status == (byte)OperationReceiptStatus.Conflict,
            "a live authenticated checkout still requires a server quote");
        var firstQuote = Send(Intent(request, NativeShelfCheckoutWire.QuoteRevision));
        Assert(NativeShelfCheckoutWire.TryProjection(firstQuote.ResultPayload, out var oldPrice) && oldPrice.Debit == 50,
            "show server retail quote before ledger debit");
        var firstStatus = new NativeShelfCheckoutWire.Intent(request, site, 0, 0, NativeShelfCheckoutWire.StatusRevision);
        Assert(!NativeShelfCheckoutWire.IsArchivedStatus(Send(firstStatus), request, site),
            "status cannot archive a checkout while its matching quote can still commit");
        retail = 51;
        Assert(Send(Intent(request, NativeShelfCheckoutWire.QuoteRevision)).Status == (byte)OperationReceiptStatus.Conflict &&
            Send(Intent(request, 0)).Status == (byte)OperationReceiptStatus.Rejected &&
            host.Database.LastOperationId == before, "retry cannot silently change the original quote or charge new terms");
        Guid priced = Guid.NewGuid();
        Assert(Send(Intent(priced, NativeShelfCheckoutWire.QuoteRevision)).Status == (byte)OperationReceiptStatus.Applied,
            "new shopper consent can use a new quote");
        var success = Send(Intent(priced, 0));
        Assert(NativeShelfCheckoutWire.TryProjection(success.ResultPayload, out var paid) &&
            success.OperationId == before + 1 && paid.Debit == 51 && paid.ItemId > 0 &&
            host.Database.Players[buyer.PlayerId].Currencies[0] == 49, "one debit+item+stock receipt");
        Assert(wire.Sent.Any(p => p.SessionId == observer.SessionId && p.Msg is SpawnObjectMsg spawn && spawn.InstanceId == paid.ItemId) &&
            wire.Sent.Any(p => p.SessionId == observer.SessionId && p.Msg is WorldAdminEnvelopeMsg env &&
                NativeShelfCheckoutWire.TryStock(env, out var stock) && stock.Revision == paid.Revision &&
                stock.ServerUnixMs > 0 && stock.RestockUnixMs == paid.RestockUnixMs) &&
            wire.Sent.All(p => p.SessionId != observer.SessionId || !(p.Msg is WorldAdminEnvelopeMsg env) ||
                env.SubType != (ushort)WorldAdminSubType.NativeShelfCheckoutResultV1),
            "nearby peer sees the real item and only public stock, never someone else's financial receipt");
        Assert(wire.Sent.Any(p => p.SessionId == atSea.SessionId && p.Msg is WorldAdminEnvelopeMsg env &&
                NativeShelfCheckoutWire.TryStock(env, out var seaStock) && seaStock.Revision == paid.Revision) &&
            wire.Sent.All(p => p.SessionId != atSea.SessionId || !(p.Msg is SpawnObjectMsg spawn) || spawn.InstanceId != paid.ItemId),
            "an approaching ship sees the tiny public stock row without a remote item spawn");
        var status = new NativeShelfCheckoutWire.Intent(priced, site, 0, 0, NativeShelfCheckoutWire.StatusRevision);
        Assert(Send(status, observer.SessionId).Status == (byte)OperationReceiptStatus.Conflict &&
            Send(status, buyer.SessionId).OperationId == success.OperationId &&
            wire.Sent.All(p => !(p.Msg is SpawnObjectMsg)) &&
            wire.Sent.Any(p => p.SessionId == buyer.SessionId && p.Msg is WorldAdminEnvelopeMsg env &&
                NativeShelfCheckoutWire.TryStock(env, out var stock) && stock.RestockUnixMs == paid.RestockUnixMs &&
                stock.ServerUnixMs > 0), "status refreshes stock using current server time without reissuing a historical item");

        ulong afterSale = host.Database.LastOperationId;
        Assert(NativeShelfCheckoutWire.IsArchivedStatus(Send(firstStatus), request, site) &&
            host.Database.LastOperationId == afterSale && host.Database.Players[buyer.PlayerId].Currencies[0] == 49,
            "superseded checkout can be archived after stock advances without duplicating or denying an earlier debit");

        // Legacy sale notices never publish stock for the verified pilot.
        wire.Sent.Clear();
        ScopedSend(host, buyer.SessionId, new ShopTakenMsg { PrefabIndex = prefab, Pos = anchor });
        Assert(wire.Sent.All(p => !(p.Msg is ShopTakenMsg)) &&
            NativeShelfCheckoutWal.ReadStock(host.Database, site).Revision == 1, "legacy shelf sight is ignored for the pilot");
        Assert(VanillaShelfSites.TryGet(4, out int nonPilotPrefab, out Vector3 nonPilotAnchor) && !VanillaShelfSites.IsNativeCheckoutSite(4),
            "negative control: surveyed shop site outside the pilot");
        wire.Sent.Clear();
        ScopedSend(host, buyer.SessionId, new ShopTakenMsg { PrefabIndex = nonPilotPrefab, Pos = nonPilotAnchor });
        Assert(wire.Sent.Any(p => p.SessionId == observer.SessionId && p.Msg is ShopTakenMsg) &&
            NativeShelfCheckoutWal.ReadStock(host.Database, 4).Revision == 0,
            "unrelated legacy stock presentation still fans out without creating a pilot WAL state");
        var late = Join(63, ids[2]);
        Assert(wire.Sent.Any(p => p.SessionId == late.SessionId && p.Msg is WorldAdminEnvelopeMsg env &&
            NativeShelfCheckoutWire.TryStock(env, out var snap) && snap.Site == site && snap.Revision == paid.Revision &&
            snap.RestockUnixMs == paid.RestockUnixMs), "a late joining client sees the same absolute stock deadline");
    }

    private static void TestAtomicNativeShelfCheckout(string root, bool shared)
    {
        var worldId = Guid.NewGuid().ToString("N");
        string world = Path.Combine(root, "shelf-atomic-" + worldId);
        var db = WorldDatabase.CreateDefault(worldId);
        var feature = DurableWorldFeatures.NativeShelfCheckoutV1 | DurableWorldFeatures.ScopedAuthorityV1;
        db.InitializeDurableCommandWorld(feature);
        Guid buyerId = Guid.NewGuid(), secondId = Guid.NewGuid();
        var buyer = db.GetOrCreatePlayer(buyerId, "Buyer", "");
        var second = db.GetOrCreatePlayer(secondId, "Second", "");
        var crew = db.Crews[buyer.CrewId];
        crew.IsExplicitTeam = shared;
        crew.UseSharedTreasury = shared;
        buyer.Currencies[0] = shared ? 7 : 100;
        crew.Treasury[0] = shared ? 100 : 0;
        second.Currencies[0] = 80;
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const ushort site = 355;
        var offer = new NativeShelfOffer(site, 0, 80, 0, 50, new Vector3(7, 1, 3), Quaternion.identity, "ShelfFixture", 100, 1);
        Guid id = Guid.NewGuid();
        var purchase = new NativeShelfCheckoutWire.Intent(id, site, 1, 1, 0);
        var status = new NativeShelfCheckoutWire.Intent(id, site, 0, 0, NativeShelfCheckoutWire.StatusRevision);
        var quote = new NativeShelfCheckoutWire.Intent(id, site, 1, 1, NativeShelfCheckoutWire.QuoteRevision);
        var competitor = new NativeShelfCheckoutWire.Intent(Guid.NewGuid(), site, 1, 1, 0);
        int Balance(WorldDatabase state) => shared ? state.Crews[crew.CrewId].Treasury[0] : state.Players[buyerId].Currencies[0];
        uint itemId = db.NextItemId == 0 ? 1u : db.NextItemId;
        using (var checkpoints = new CheckpointWriter(world))
        {
            checkpoints.AcquireWorldLock();
            checkpoints.CreateFreshDurableCommandLayout(feature);
            checkpoints.EnsureTemplate();
            using var log = new WalJournal(world);
            log.OpenAndScan(0, out _);
            log.BindDurableCommandGate(() => checkpoints.HasDurableCommandLayout && checkpoints.CurrentGeneration > 0,
                () => db.RequiredDurableFeatures);
            var receipts = new ReceiptCache();
            var engine = new EconomyEngine(db, log, receipts);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, log, receipts, engine, null);
            checkpoints.WriteAdminBaseline(db.CloneSnapshot(), tx.Receipts.Snapshot());

            Assert(engine.NativeShelfCheckout(secondId, status, null, utc, null, out _).Status ==
                (byte)OperationReceiptStatus.Conflict && log.LastOperationId == 0, "unknown status never writes");
            Assert(engine.NativeShelfCheckout(buyerId, quote, null, utc, () => true, out _).Status ==
                (byte)OperationReceiptStatus.Rejected, "unsurveyed site does not offer a product");
            Assert(engine.NativeShelfCheckout(buyerId, purchase, offer, utc, () => false, out _, originalQuoteKnown: true).Status ==
                (byte)OperationReceiptStatus.Rejected, "lost scope / quote before confirmation cannot charge");
            var query = engine.NativeShelfCheckout(buyerId, quote, offer, utc, () => true, out _);
            Assert(query.OperationId == 0 && NativeShelfCheckoutWire.TryProjection(query.ResultPayload, out var quoted) &&
                quoted.ItemId == 0 && quoted.Debit == 50 && quoted.Revision == 0 && Balance(db) == 100 &&
                log.LastOperationId == 0, "price and current stock are shown without a wallet operation");
            // Cross-operation cache reuse cannot become a shelf item.
            receipts.Add(new OperationReceiptRecord { PlayerId = buyerId, ClientRequestGuid = competitor.Id,
                OperationId = 99, OpKind = (ushort)WalOpKind.ShopBuy, UtcMs = utc, ResultPayload = query.ResultPayload });
            Assert(engine.NativeShelfCheckout(buyerId, competitor, offer, utc, () => true, out _).Status ==
                (byte)OperationReceiptStatus.Conflict && log.LastOperationId == 0,
                "even a matching shape cannot stand in for the correct durable operation type");

            if (shared)
            {
                log.AfterFrameFlushForTest = () => throw new IOException("Synthetic interruption after durable debit/stock/item fact");
                ExpectWalFence(() => engine.NativeShelfCheckout(buyerId, purchase, offer, utc, () => true, out _, originalQuoteKnown: true));
                Assert(db.LastOperationId == 0 && db.Items.Count == 0 && Balance(db) == 100 &&
                    NativeShelfCheckoutWal.ReadStock(db, site).Revision == 0, "uncertain ahead-of-apply cannot publish a success");
                var unclear = engine.NativeShelfCheckout(buyerId, status, null, utc, null, out _, quoteStillActive: false);
                Assert(unclear.Status == (byte)OperationReceiptStatus.Conflict &&
                    !NativeShelfCheckoutWire.IsArchivedStatus(unclear, id, site),
                    "an uncertain WAL cannot seal an unresolved receipt");
            }
            else
            {
                var won = engine.NativeShelfCheckout(buyerId, purchase, offer, utc, () => true, out var item, originalQuoteKnown: true);
                Assert(won.OperationId == 1 && item?.ItemId == itemId && item.OwnerPlayerId == buyerId && Balance(db) == 50,
                    "one personal debit and one persisted sold item");
                Assert(engine.NativeShelfCheckout(secondId, competitor, offer, utc, () => true, out _, originalQuoteKnown: true).Status ==
                    (byte)OperationReceiptStatus.Rejected && db.Items.Count == 1 && second.Currencies[0] == 80,
                    "the other concurrent buyer cannot purchase the last item");
            }
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var recoveredDb, out var savedReceipts, out var baseline) &&
               recoveredDb.Items.Count == 0 && Balance(recoveredDb) == 100 &&
               NativeShelfCheckoutWal.ReadStock(recoveredDb, site).Revision == 0, "stop happened before a checkpoint");
        var remembered = new ReceiptCache();
        foreach (var receipt in savedReceipts) remembered.Add(receipt);
        using var locked = new CheckpointWriter(world);
        locked.AcquireWorldLock();
        Assert(locked.TryLoadLatestValid(out _, out _, out _), "recover pointer for the next checkpoint");
        locked.VerifyCommandLayoutOnOpen(recoveredDb, baseline);
        locked.LoadCheckpointTemplate(baseline);
        using var reopened = new WalJournal(world);
        reopened.OpenAndScan(recoveredDb.LastOperationId, out var pending);
        reopened.BindDurableCommandGate(() => locked.HasDurableCommandLayout && locked.CurrentGeneration > 0,
            () => recoveredDb.RequiredDurableFeatures);
        var engineAfter = new EconomyEngine(recoveredDb, reopened, remembered);
        var recoveredTx = WalTransactionService.CreateStandardReplayRouter(recoveredDb, reopened, remembered, engineAfter, null);
        Assert(recoveredTx.ReplayAll(pending) == 1 && recoveredTx.ReplayAll(pending) == 0 && recoveredDb.Items.Count == 1 &&
            recoveredDb.Items.TryGetValue(itemId, out var owned) && owned.SceneKey == "" &&
            owned.LastConfirmedSceneKey == "" && owned.LocalPos.Equals(offer.Anchor) &&
            (shared ? owned.OwnerCrewId == crew.CrewId && recoveredDb.Players[buyerId].Currencies[0] == 7 : owned.OwnerPlayerId == buyerId) &&
            Balance(recoveredDb) == 50 && NativeShelfCheckoutWal.ReadStock(recoveredDb, site).Revision == 1,
            "identified item, exact funding account and durable stock replay once");
        var duplicate = engineAfter.NativeShelfCheckout(buyerId, status, null, utc, null, out _);
        Assert(duplicate.Status == (byte)OperationReceiptStatus.DuplicateCached && duplicate.OperationId == 1 &&
            NativeShelfCheckoutWire.TryProjection(duplicate.ResultPayload, out var outcome) &&
            outcome.ItemId == itemId && outcome.RestockUnixMs == utc + NativeShelfCheckoutWal.CooldownMs &&
            engineAfter.NativeShelfCheckout(secondId, status, null, utc, null, out _).Status ==
                (byte)OperationReceiptStatus.Conflict,
            "isolate the historical receipt by authenticated buyer; reconnect scope is not required for status");
        var newPurchase = new NativeShelfCheckoutWire.Intent(Guid.NewGuid(), site, 1, 1, 1);
        Assert(engineAfter.NativeShelfCheckout(secondId, newPurchase, offer, utc + 100, () => true, out _, originalQuoteKnown: true).Status ==
            (byte)OperationReceiptStatus.Rejected && reopened.LastOperationId == 1, "cooldown persisted through restart");
        long later = utc + 25 * 60 * 60_000L;
        Assert(engineAfter.NativeShelfCheckout(buyerId, purchase, offer, later, () => true, out _).Status ==
            (byte)OperationReceiptStatus.Conflict && reopened.LastOperationId == 1,
            "expired receipt cannot reissue an unchanged request at a replenished shelf");
        var lostHistory = engineAfter.NativeShelfCheckout(buyerId, status, null, later, null, out _, quoteStillActive: false);
        Assert(NativeShelfCheckoutWire.IsArchivedStatus(lostHistory, id, site) && reopened.LastOperationId == 1 &&
            Balance(recoveredDb) == 50 && recoveredDb.Items.Count == 1,
            "aged-out successful receipt can release the client gate without refunding or replaying the prior purchase");
        var expensive = new NativeShelfOffer(site, 0, 80, 0, 81, offer.Anchor, offer.Rotation, offer.Scene, 100, 1);
        Assert(engineAfter.NativeShelfCheckout(secondId, newPurchase, expensive, later, () => true, out _, originalQuoteKnown: true).Status ==
            (byte)OperationReceiptStatus.Rejected && reopened.LastOperationId == 1 && recoveredDb.Players[secondId].Currencies[0] == 80,
            "insufficient funds do not consume stock, reserve an item ID or write a receipt");
        Assert(engineAfter.NativeShelfCheckout(secondId, newPurchase, offer, later, () => true, out var afterStock, originalQuoteKnown: true).OperationId == 2 &&
            afterStock.ItemId != itemId && NativeShelfCheckoutWal.ReadStock(recoveredDb, site).Revision == 2 &&
            recoveredDb.Items.Count == 2 && recoveredDb.Players[secondId].Currencies[0] == 30,
            "only a new accepted intent at the current revision can buy the replenished item");
    }
}
