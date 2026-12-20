using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;
using AtomicCatalogPromotion = SailwindCoop.WorldServer.CheckpointWriter.AtomicCatalogPromotion;

internal static partial class Program
{
    private static void RunAtomicCatalogPromotionTests(string root)
    {
        Test("Stopped catalog equivalence selects one new generation without rewriting state or receipts",
            () => TestEquivalentCatalogPromotion(root));
        Test("Stopped catalog rejects stale cuts, missing planners, changed declarations and lost retained packs",
            () => TestStoppedCatalogPromotionRefusals(root));
        Test("Stopped catalog refuses both partial and complete abandoned generation stages",
            () => TestAbandonedCatalogPromotionStages(root));
        Test("Stopped catalog leaves unresolved atomic intents and uncheckpointed journal ancestry untouched",
            () => TestStoppedCatalogPendingRefusals(root));
    }

    private enum PromotionCase { Closed, Open, CheckpointBehind, UnknownTail }
    private sealed class CatalogPromotionFixture
    {
        internal readonly string WorldDir;
        internal readonly AtomicCatalogPromotion.ClosedCut Cut;
        internal readonly Guid Actor, WalletRequest = Guid.NewGuid(), Lineage;
        internal readonly byte[] PaidResult;
        internal readonly GenerationManifest Checkpoint;
        internal readonly AtomicCatalogManifestV1 Historical, Active, Candidate, ChangedSource, ChangedDefinition;
        internal readonly int Balance;

        internal CatalogPromotionFixture(string root, PromotionCase state)
        {
            Guid world = Guid.NewGuid();
            var db = WorldDatabase.CreateDefault(world.ToString("N"));
            db.InitializeDurableCommandWorld(CatalogClosureFeatures);
            WorldDir = Path.Combine(root, "promotion-" + world.ToString("N"));
            Lineage = AtomicIntentWal.ReadLineage(db);
            var sailor = db.GetOrCreatePlayer(Guid.NewGuid(), "Promotion fixture", "");
            Actor = sailor.PlayerId;
            sailor.Currencies[0] = 100;
            Historical = PromotionRegistry(1).Freeze();
            var activeRegistry = PromotionRegistry(2);
            Active = activeRegistry.Freeze();
            Candidate = PromotionRegistry(3).Freeze();
            ChangedSource = PromotionRegistry(4, changeSource: true).Freeze();
            ChangedDefinition = PromotionRegistry(5, changeDefinition: true).Freeze();

            using var cp = new CheckpointWriter(WorldDir);
            cp.AcquireWorldLock();
            cp.CreateFreshDurableCommandLayout(CatalogClosureFeatures);
            foreach (var pack in new[] { Historical, Active, Candidate, ChangedSource, ChangedDefinition })
                AtomicCatalogPackStore.Stage(WorldDir, pack);
            db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(1, Ref(Historical));
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            // The retained historical generation still requires revision 1,
            // even though this fixture's current checkpoint only declares 2.
            db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(2, Ref(Active));
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            using var log = new WalJournal(WorldDir);
            log.OpenAndScan(0, out _);
            log.BindDurableCommandGate(() => cp.HasDurableCommandLayout && cp.CurrentGeneration > 0, () => db.RequiredDurableFeatures);
            var receipts = new ReceiptCache();
            var engine = new EconomyEngine(db, log, receipts);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, log, receipts, engine, null);
            const ushort site = 355;
            Assert(NativeCompassShelfBindings104.TryGet(site, out var row) && VanillaShelfSites.TryGet(site, out _, out _),
                "A current compiled 1.0.5 compass adapter is required for the positive fixture.");
            VanillaShelfSites.TryGet(site, out _, out var pos);
            var offer = row.Resolve(pos, 0, .22f);
            var installed = AtomicInstalledCatalogV1.Bind(activeRegistry, Active.Revision, Active.Pin);
            var key = new AtomicIntentKey(world, db.WorldEpoch, Lineage, Actor, 1, Guid.NewGuid());
            Guid route = Guid.NewGuid();
            byte[] request = AtomicCompassShelf104.Request(site);
            var ledger = tx.AtomicIntents;
            Assert(ledger.BindAuthenticatedRoute(Actor, route), "Atomic actor is bound.");
            var quoted = ledger.Prepare(Actor, key, route, 10, 5000, 1000, AtomicCompassShelf104.Kind, request,
                db.LastOperationId, engine.QuoteAtomicCompassShelf(key, site, installed, offer, 5000));
            Assert(quoted.Status == AtomicIntentStatus.Quoted, "Native quote persisted.");
            if (state != PromotionCase.Open)
            {
                var settled = ledger.Confirm(Actor, key, route, quoted.Ticket, quoted.Terms, 12, 5002,
                    db.LastOperationId, engine.PlanAtomicCompassShelf(key, request, quoted.Terms, installed, offer, 5002));
                Assert(settled.Status == AtomicIntentStatus.Applied && db.Items.Count == 1, "Exactly one paid grant.");
                PaidResult = settled.Result;
                var wallet = engine.ApplyWalletDeltaExplicit(Actor, WalletRequest, 0, 4, deltaWasShared: false, nowUtcMs: 5003);
                Assert((OperationReceiptStatus)wallet.Status == OperationReceiptStatus.Applied, "Ordinary receipt also exists.");
            }
            Checkpoint = cp.WriteCheckpoint(db, receipts.Snapshot());
            Cut = new AtomicCatalogPromotion.ClosedCut(world, db.WorldEpoch, Lineage, Checkpoint);
            Balance = sailor.Currencies[0];

            if (state == PromotionCase.CheckpointBehind)
                engine.ApplyWalletDeltaExplicit(Actor, Guid.NewGuid(), 0, 7, deltaWasShared: false, nowUtcMs: 5010);
            if (state == PromotionCase.UnknownTail)
                log.Append(new WalRecord
                {
                    OperationId = Checkpoint.LastOperationId + 1, OpKind = (ushort)WalOpKind.AtomicIntentV1,
                    PlayerId = Actor, ClientRequestGuid = Guid.NewGuid(), UtcMs = 5010, Facts = new byte[] { 255 },
                });
        }

        internal GenerationManifest Promote() =>
            AtomicCatalogPromotion.PromoteEquivalentRevision(WorldDir, Cut, Ref(Candidate), PromotionRegistry(3));
    }

    private static AtomicCatalogRegistryV1 PromotionRegistry(int revision, bool changeSource = false, bool changeDefinition = false)
    {
        const string build = "1.0.5";
        var registry = new AtomicCatalogRegistryV1(build, revision, new AtomicProviderDependency("vanilla", 1));
        if (!changeSource && !changeDefinition)
            AtomicCompassShelf104.RegisterVerified(registry, build, NativeCompassShelfBindings104.ContractPin);
        else
        {
            var pack = AtomicCompassShelf104.VanillaPack(build);
            var items = pack.Items.Select(it => changeDefinition
                ? new AtomicItemDefinition(it.Key, it.Revision, it.StateSchemaRevision + 1, it.NativePrefab, it.ProjectionKey)
                : it).ToArray();
            registry.ForProvider("vanilla", changeSource ? new string('b', 64) : NativeCompassShelfBindings104.SourcePin)
                .Submit(new AtomicProviderPack(pack.ProviderId, pack.Revision, build, pack.Dependencies.ToArray(),
                    items, pack.Offers.ToArray(), pack.Rules.ToArray(), pack.Decorators.ToArray()));
        }
        return registry;
    }

    private static Dictionary<string, string> PromotionFiles(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(p)), StringComparer.Ordinal);

    private static void AssertNoPromotionWrites(string dir, Dictionary<string, string> before)
    {
        var after = PromotionFiles(dir);
        Assert(before.Count == after.Count && before.All(entry => after.TryGetValue(entry.Key, out var digest) &&
            entry.Value == digest), "Refusal or inspection must not change any source file, including the lock or WAL.");
    }

    private static void TestEquivalentCatalogPromotion(string root)
    {
        var f = new CatalogPromotionFixture(root, PromotionCase.Closed);
        var before = PromotionFiles(f.WorldDir);
        Assert(AtomicCatalogPromotion.InspectSelected(f.WorldDir, f.Cut).Pin == f.Active.Pin &&
            AtomicCatalogPromotion.RequireSelectedProviders(f.WorldDir, f.Cut, PromotionRegistry(2)).Pin == f.Active.Pin,
            "Inspection is detached; installed providers must independently match the selected pack.");
        AssertNoPromotionWrites(f.WorldDir, before);
        var originalState = PortableWorldTransfer.ReadSnapshot(f.WorldDir, new ServerConfig { WorldId = f.Checkpoint.WorldId }).Database;

        var upgraded = f.Promote();
        Assert(upgraded.Generation == f.Checkpoint.Generation + 1 && upgraded.LastOperationId == f.Checkpoint.LastOperationId &&
            upgraded.WorldId == f.Checkpoint.WorldId && upgraded.RequiredDurableFeatures == f.Checkpoint.RequiredDurableFeatures &&
            upgraded.ProfilesSha256 == f.Checkpoint.ProfilesSha256 && upgraded.MarketsSha256 == f.Checkpoint.MarketsSha256 &&
            upgraded.TemplateSha256 == f.Checkpoint.TemplateSha256, "One pointer publication changes no profile, preserved receipt, template or market bytes.");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.WorldDir, out var db, out var receipts, out var pointer) &&
            pointer.Generation == upgraded.Generation, "New published cut is readable.");
        var closure = AtomicCatalogCheckpoint.Read(db.RequiredDurableFeatures, db.Sidecars);
        Assert(closure.SelectedRevision == 3 && closure.References.Select(r => r.Revision).SequenceEqual(new[] { 1, 2, 3 }) &&
            AtomicIntentWal.ReadLineage(db) == f.Lineage && db.WorldEpoch == f.Cut.Epoch &&
            db.Players[f.Actor].Currencies[0] == f.Balance && db.Items.Count == 1 &&
            receipts.Single().ClientRequestGuid == f.WalletRequest &&
            db.Sidecars.Where(row => row.Key.StartsWith("aoi1-", StringComparison.Ordinal))
                .Any(row => row.Value.AsSpan().IndexOf(f.PaidResult) >= 0),
            "No repricing, no receipt rewrite, no lineage change, all retained pins, and no staged extra.");
        Assert(originalState.Sidecars.Count == db.Sidecars.Count &&
            originalState.Sidecars.Where(row => row.Key != AtomicCatalogCheckpoint.SidecarKey)
                .All(row => db.Sidecars.TryGetValue(row.Key, out var saved) && saved.SequenceEqual(row.Value)),
            "Not a single non-catalog sidecar, including the typed receipt, changed a byte.");
        var next = new AtomicCatalogPromotion.ClosedCut(f.Cut.WorldId, f.Cut.Epoch, f.Cut.Lineage, upgraded);
        Assert(AtomicCatalogPromotion.RequireSelectedProviders(f.WorldDir, next, PromotionRegistry(3)).Pin == f.Candidate.Pin,
            "A fresh installed registry matches the new selection.");
        var published = PromotionFiles(f.WorldDir);
        RefuseCatalogClosure(() => f.Promote(), "cut has changed");
        AssertNoPromotionWrites(f.WorldDir, published);
        string previous = Path.Combine(f.WorldDir, "previous.manifest");
        Assert(GenerationManifest.FromJson(File.ReadAllText(previous)).Generation == f.Checkpoint.Generation &&
            before.Where(row => !Path.GetFileName(row.Key).Contains("manifest", StringComparison.Ordinal) ||
                row.Key.Contains(Path.DirectorySeparatorChar + "generations" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .All(row => published.TryGetValue(row.Key, out var digest) && digest == row.Value),
            "The former generation, artifact files, original lock bytes and WAL survive unchanged.");
    }

    private static void TestStoppedCatalogPromotionRefusals(string root)
    {
        var f = new CatalogPromotionFixture(root, PromotionCase.Closed);
        var before = PromotionFiles(f.WorldDir);
        var stale = new AtomicCatalogPromotion.ClosedCut(f.Cut.WorldId, f.Cut.Epoch, Guid.NewGuid(), f.Checkpoint);
        RefuseCatalogClosure(() => AtomicCatalogPromotion.PromoteEquivalentRevision(f.WorldDir, stale, Ref(f.Candidate),
            PromotionRegistry(3)), "cut has changed");
        var replacedManifest = GenerationManifest.FromJson(f.Checkpoint.ToJson());
        replacedManifest.SidecarsSha256 = new string('b', 64);
        var substituted = new AtomicCatalogPromotion.ClosedCut(f.Cut.WorldId, f.Cut.Epoch, f.Cut.Lineage, replacedManifest);
        RefuseCatalogClosure(() => AtomicCatalogPromotion.PromoteEquivalentRevision(f.WorldDir, substituted, Ref(f.Candidate),
            PromotionRegistry(3)), "manifest or operation cut has changed");
        RefuseCatalogClosure(() => AtomicCatalogPromotion.RequireSelectedProviders(f.WorldDir, f.Cut,
            new AtomicCatalogRegistryV1("1.0.5", 2, new AtomicProviderDependency("vanilla", 1))), "Missing selected atomic provider");
        RefuseCatalogClosure(() => AtomicCatalogPromotion.PromoteEquivalentRevision(f.WorldDir, f.Cut, Ref(f.Candidate),
            PromotionRegistry(3, changeSource: true)), "installed atomic provider selection");
        RefuseCatalogClosure(() => AtomicCatalogPromotion.PromoteEquivalentRevision(f.WorldDir, f.Cut, Ref(f.ChangedSource),
            PromotionRegistry(4, changeSource: true)), "Changing catalog content");
        RefuseCatalogClosure(() => AtomicCatalogPromotion.PromoteEquivalentRevision(f.WorldDir, f.Cut, Ref(f.ChangedDefinition),
            PromotionRegistry(5, changeDefinition: true)), "Changing catalog content");
        AssertNoPromotionWrites(f.WorldDir, before);

        bool busy = false;
        using (var running = CheckpointWriter.OpenExistingStoppedWorld(f.WorldDir))
        {
            try { f.Promote(); } catch (IOException) { busy = true; }
        }
        Assert(busy, "The same world.lock excludes any second cooperating writer.");
        AssertNoPromotionWrites(f.WorldDir, before);

        File.Delete(Path.Combine(f.WorldDir, Ref(f.Historical).RelativePath));
        var afterLoss = PromotionFiles(f.WorldDir);
        Assert(AtomicCatalogPromotion.InspectSelected(f.WorldDir, f.Cut).Pin == f.Active.Pin,
            "Current detached inspection does not need a different generation's packs.");
        RefuseCatalogClosure(() => f.Promote(), "content/1.pack");
        AssertNoPromotionWrites(f.WorldDir, afterLoss);
    }

    private static void TestAbandonedCatalogPromotionStages(string root)
    {
        foreach (bool complete in new[] { false, true })
        {
            var f = new CatalogPromotionFixture(root, PromotionCase.Closed);
            string stage = Path.Combine(f.WorldDir, "generations",
                (f.Checkpoint.Generation + 1).ToString("D6", CultureInfo.InvariantCulture));
            if (complete)
            {
                using var writer = new CheckpointWriter(f.WorldDir);
                writer.AcquireWorldLock();
                Assert(writer.TryLoadLatestValid(out var db, out var receipts, out var old), "Published fixture is readable.");
                writer.LoadCheckpointTemplate(old);
                db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(3, Ref(f.Candidate));
                writer.BeforeCurrentManifestPublishForTest = () => throw new IOException("Synthetic unpublished checkpoint");
                RefuseCatalogClosure(() => writer.WriteCheckpoint(db, receipts), "Synthetic unpublished checkpoint");
                Assert(File.Exists(Path.Combine(stage, "manifest.json")), "Complete candidate files were saved before the failure.");
            }
            else
            {
                Directory.CreateDirectory(stage);
                File.WriteAllBytes(Path.Combine(stage, "world-state.bin"), new byte[] { 1, 2, 3 });
            }

            var before = PromotionFiles(f.WorldDir);
            Assert(AtomicCatalogPromotion.InspectSelected(f.WorldDir, f.Cut).Pin == f.Active.Pin,
                "An abandoned stage is not the published selection.");
            RefuseCatalogClosure(() => f.Promote(), "abandoned checkpoint stage");
            AssertNoPromotionWrites(f.WorldDir, before);
            Assert(Directory.Exists(stage), "Promotion must not automatically clean up an abandoned stage.");
        }
    }

    private static void TestStoppedCatalogPendingRefusals(string root)
    {
        foreach (var row in new[]
        {
            (PromotionCase.Open, "still open"), (PromotionCase.CheckpointBehind, "newer committed journal tail"),
            (PromotionCase.UnknownTail, "Invalid atomic intent state or WAL facts"),
        })
        {
            var f = new CatalogPromotionFixture(root, row.Item1);
            var before = PromotionFiles(f.WorldDir);
            RefuseCatalogClosure(() => f.Promote(), row.Item2);
            AssertNoPromotionWrites(f.WorldDir, before);
        }
    }
}
