using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAtomicCompassReducer104(string root)
    {
        TestAtomicCompassReducer(root, "1.0.4", legacyAudit: true);
        TestAtomicCompassReducer(root, "1.0.5", legacyAudit: false);
    }

    private static void TestAtomicCompassReducer(string root, string gameBuild, bool legacyAudit)
    {
        const ushort site = 355;
        long utc = 5000;
        var world = Guid.NewGuid();
        var db = WorldDatabase.CreateDefault(world.ToString("N"));
        var features = DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.ScopedAuthorityV1;
        db.InitializeDurableCommandWorld(features);
        var lineage = AtomicIntentWal.ReadLineage(db);
        var buyer = db.GetOrCreatePlayer(Guid.NewGuid(), "Compass buyer", "");
        var other = db.GetOrCreatePlayer(Guid.NewGuid(), "Another buyer", "");
        buyer.Currencies[0] = 100;
        other.Currencies[0] = 100;
        var crew = db.Crews[buyer.CrewId];
        crew.IsExplicitTeam = true; crew.UseSharedTreasury = true; crew.Treasury[0] = 80;
        var request = AtomicCompassShelf104.Request(site);
        var a = new AtomicIntentKey(world, db.WorldEpoch, lineage, buyer.PlayerId, 1, Guid.NewGuid());
        var b = new AtomicIntentKey(world, db.WorldEpoch, lineage, other.PlayerId, 1, Guid.NewGuid());
        var routeA = Guid.NewGuid(); var routeB = Guid.NewGuid();
        AtomicInstalledCatalogV1 Catalog(int revision, bool correctSource = true)
        {
            var r = new AtomicCatalogRegistryV1(gameBuild, revision, new AtomicProviderDependency("vanilla", 1));
            if (!correctSource)
                r.ForProvider("vanilla", legacyAudit ? new string('a', 64) : NativeCompassShelfBindings104.SourcePin)
                    .Submit(AtomicCompassShelf104.VanillaPack(gameBuild));
            else if (legacyAudit)
                AtomicCompassShelf104.RegisterVanilla(r);
            else
                AtomicCompassShelf104.RegisterVerified(r, gameBuild, NativeCompassShelfBindings104.ContractPin);
            return AtomicInstalledCatalogV1.Bind(r, revision, r.Freeze().Pin);
        }
        var cat = Catalog(1);
        Assert(NativeCompassShelfBindings104.TryGet(site, out var row), "proven site");
        Assert(VanillaShelfSites.TryGet(site, out _, out var pos), "proven anchor");
        var offer = row.Resolve(pos, 0, .22f);
        string dir = Path.Combine(root, "typed-compass-" + world.ToString("N"));
        uint item;
        ulong applied;
        byte[] receipt;
        using (var cp = new CheckpointWriter(dir))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(features); cp.EnsureTemplate();
            using var log = new WalJournal(dir);
            log.OpenAndScan(0, out _);
            log.BindDurableCommandGate(() => cp.HasDurableCommandLayout && cp.CurrentGeneration > 0, () => db.RequiredDurableFeatures);
            var receipts = new ReceiptCache();
            var engine = new EconomyEngine(db, log, receipts);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, log, receipts, engine, null);
            cp.WriteAdminBaseline(db.CloneSnapshot(), tx.Receipts.Snapshot());

            Assert(engine.QuoteAtomicCompassShelf(a, site, Catalog(1, false), offer, utc) == null &&
                engine.QuoteAtomicCompassShelf(a, 4, cat, offer, utc) == null &&
                engine.QuoteAtomicCompassShelf(a, site, cat, null, utc) == null, "wrong installed sources, ambiguous or unavailable offers cannot prepare");
            var ta = engine.QuoteAtomicCompassShelf(a, site, cat, offer, utc);
            var tb = engine.QuoteAtomicCompassShelf(b, site, cat, offer, utc);
            var ledger = tx.AtomicIntents;
            ledger.BindAuthenticatedRoute(a.Actor, routeA);
            ledger.BindAuthenticatedRoute(b.Actor, routeB);
            var qa = ledger.Prepare(a.Actor, a, routeA, 10, utc, 1000, AtomicCompassShelf104.Kind, request, db.LastOperationId, ta);
            var qb = ledger.Prepare(b.Actor, b, routeB, 10, utc, 1000, AtomicCompassShelf104.Kind, request, db.LastOperationId, tb);
            Assert(qa.Status == AtomicIntentStatus.Quoted && qb.Status == AtomicIntentStatus.Quoted &&
                db.Items.Count == 0 && crew.Treasury[0] == 80, "both privately quoted, no item or debit yet");
            Assert(engine.PlanAtomicCompassShelf(a, request, qa.Terms, Catalog(2), offer, utc) == null &&
                engine.PlanAtomicCompassShelf(a, request, qa.Terms, cat, row.Resolve(pos, 0, .22001f), utc) == null &&
                engine.PlanAtomicCompassShelf(a, AtomicCompassShelf104.Request(1082), qa.Terms, cat, offer, utc) == null,
                "catalog generation, same rounded changed FX and cross-site disagreement demand a new quote");

            var plan = engine.PlanAtomicCompassShelf(a, request, qa.Terms, cat, offer, utc + 2);
            Assert(plan != null, "qualified fresh state produces typed closed facts");
            var reducer = new AtomicCompassShelfReducer();
            reducer.ValidateOpen(a, request, qa.Terms);
            try { reducer.ValidateOpen(a, AtomicCompassShelf104.Request(1082), qa.Terms);
                throw new Exception("inconsistent prepared request accepted"); } catch (InvalidDataException) { }
            var corrupt = (byte[])plan.Facts.Clone(); corrupt[corrupt.Length - 1] ^= 0x40;
            try { reducer.Validate(db, a, db.LastOperationId + 1, utc + 2, request, qa.Terms, corrupt, plan.Result);
                throw new Exception("inconsistent effects accepted"); } catch (InvalidDataException) { }
            var invalid = (byte[])plan.Result.Clone(); invalid[invalid.Length - 2] ^= 0x40;
            try { reducer.Validate(db, a, db.LastOperationId + 1, utc + 2, request, qa.Terms, plan.Facts, invalid);
                throw new Exception("inconsistent result accepted"); } catch (InvalidDataException) { }
            Assert(db.Items.Count == 0 && db.LastOperationId == 2, "plan and reducer validation have no side effects");
            var paid = ledger.Confirm(a.Actor, a, routeA, qa.Ticket, qa.Terms, 12, utc + 2, db.LastOperationId, plan);
            Assert(paid.Status == AtomicIntentStatus.Applied && NativeShelfCheckoutWire.TryProjection(paid.Result, out _),
                "accepted through standard single writer");
            NativeShelfCheckoutWire.TryProjection(paid.Result, out var projection);
            item = projection.ItemId; applied = paid.OperationId; receipt = paid.Result;
            var stale = engine.PlanAtomicCompassShelf(b, request, qb.Terms, cat, offer, utc + 3);
            var lost = ledger.Confirm(b.Actor, b, routeB, qb.Ticket, qb.Terms, 13, utc + 3, db.LastOperationId, stale);
            Assert(stale == null && lost.Status == AtomicIntentStatus.NoEffect && lost.Reason == AtomicNoEffect.Requote &&
                db.Items.Count == 1 && db.Items[item].OwnerCrewId == crew.CrewId && crew.Treasury[0] == 54 &&
                other.Currencies[0] == 100 && buyer.Currencies[0] == 100 && projection.Debit == 26 &&
                NativeShelfCheckoutWal.ReadStock(db, site).Revision == 1, "one last-stock winner, one crew debit and one item");
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(dir, out var recovered, out _, out var baseline) &&
            recovered.Items.Count == 0, "restart before purchase baseline");
        using var locked = new CheckpointWriter(dir);
        locked.AcquireWorldLock(); locked.TryLoadLatestValid(out _, out _, out _);
        locked.VerifyCommandLayoutOnOpen(recovered, baseline); locked.LoadCheckpointTemplate(baseline);
        using var reopened = new WalJournal(dir);
        reopened.OpenAndScan(recovered.LastOperationId, out var pending);
        reopened.BindDurableCommandGate(() => locked.HasDurableCommandLayout && locked.CurrentGeneration > 0, () => recovered.RequiredDurableFeatures);
        var cache = new ReceiptCache();
        var e = new EconomyEngine(recovered, reopened, cache);
        var replay = WalTransactionService.CreateStandardReplayRouter(recovered, reopened, cache, e, null);
        Assert(replay.ReplayAll(pending) == 4 && replay.ReplayAll(pending) == 0 &&
            recovered.Items.Count == 1 && recovered.Items[item].LocalPos.Equals(pos) && recovered.Items[item].OwnerCrewId == crew.CrewId &&
            recovered.Crews[crew.CrewId].Treasury[0] == 54 && NativeShelfCheckoutWal.ReadStock(recovered, site).Revision == 1,
            "typed recovery replays only historical facts, with no supplied catalog or live price source");
        var renewed = Guid.NewGuid();
        replay.AtomicIntents.BindAuthenticatedRoute(a.Actor, renewed);
        var back = replay.AtomicIntents.GetStatus(a.Actor, a, renewed, 5000);
        Assert(back.Status == AtomicIntentStatus.Applied && back.OperationId == applied && back.Result.SequenceEqual(receipt),
            "rejoin returns the same paid item and receipt");
    }
}
