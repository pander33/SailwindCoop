using System;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;
using AtomicCatalogPromotion = SailwindCoop.WorldServer.CheckpointWriter.AtomicCatalogPromotion;
using Purchase = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;

internal static partial class Program
{
    private static void RunM7CompassSourceTests(string root)
    {
        Test("M7 primary provenance: ordinary current backup recovery cannot seed a merchant observation",
            () => M7CompassLiteralPrimary(root));
        Test("M7 primary provenance: a verified different lineage with the same generation is stale",
            () => M7CompassSameGenerationReplacement(root));
        Test("M7 T8: real stopped-catalog promotion and ordinary reopen qualify only the new selected revision",
            () => M7CompassStoppedReopen(root));
        Test("M7 T8: substituted staged pointer and uncertain publication cannot advance the observed primary",
            () => M7CompassPublishFence(root));
        Test("M7 isolated vanilla source: saved, live and unselected operator overrides remain closed",
            () => M7CompassOverrideSources(root));
        Test("M7 isolated vanilla source: WorldContent and v4 site owners cannot fill or replace the sealed selected pack",
            () => M7CompassCompetingOwners(root));
    }

    private static void M7CompassLiteralPrimary(string root)
    {
        SeedM7SavedCompass(root, IdentityCrypto.GenerateIdentity(), 105, out string dir, out var pin);
        string current = Path.Combine(dir, "current.manifest"), backup = current + ".bak", held = current + ".held-fixture";
        Assert(File.Exists(backup), "two real verified checkpoint publications retained a current backup");
        File.Move(current, held);
        try
        {
            using var writer = new CheckpointWriter(dir);
            writer.AcquireWorldLock();
            Assert(writer.TryLoadLatestValid(out var recovered, out _, out var fromBak) &&
                !writer.LoadedFromPreviousFallback, "ordinary current.manifest.bak recovery behavior is unchanged");
            writer.LoadCheckpointTemplate(fromBak);
            Assert(Directory.Exists(dir) && writer.InspectM7CompassContent(recovered).Fence == M7CompassFence.UnverifiableCurrentCheckpoint,
                "backup-only recovery is not a literal primary read");
            File.Copy(backup, current);
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out _, out _, out var identical) &&
                identical.DurableFingerprint() == fromBak.DurableFingerprint() &&
                writer.InspectM7CompassContent(recovered).Fence == M7CompassFence.NoObservedLiteralPrimary,
                "restoring byte-identical primary after backup startup still cannot seed an observation");

            Assert(writer.TryLoadLatestValid(out var openedPrimary, out _, out var actual),
                "ordinary explicit primary load sees the restored verified checkpoint");
            writer.LoadCheckpointTemplate(actual);
            var fresh = writer.InspectM7CompassContent(openedPrimary);
            Assert(fresh.Fence == M7CompassFence.SelectedSiteVerified && fresh.ProfilePin == actual.DurableFingerprint() &&
                fresh.CatalogPin == pin && fresh.Generation == fromBak.Generation,
                "only a verified literal-primary load supplies that generation's provenance");
        }
        finally { File.Move(held, current, overwrite: true); }
    }

    private static void M7CompassSameGenerationReplacement(string root)
    {
        var who = IdentityCrypto.GenerateIdentity();
        using var host = OpenM7SavedCompass(root, new CapturingTransport(), who, 105, out var config, out string dir, out _);
        string otherRoot = Path.Combine(root, "independent-lineage-" + Guid.NewGuid().ToString("N"));
        SeedM7SavedCompass(otherRoot, who, 105, out string other, out _, config.WorldId);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(other, out var replacement, out _, out var manifest) &&
            manifest.Generation == host.Checkpoints.CurrentGeneration && replacement.WorldEpoch == host.Database.WorldEpoch &&
            AtomicIntentWal.ReadLineage(replacement) != AtomicIntentWal.ReadLineage(host.Database),
            "the alternative is a fully verified fixture with the same world, epoch, revision and generation but another lineage");
        string relative = Path.Combine("generations", manifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
        string[] paths = { Path.Combine(relative, "world-state.bin"), Path.Combine(relative, "profiles.bin"),
            Path.Combine(relative, "markets.bin"), Path.Combine(relative, "manifest.json"),
            Path.Combine(relative, "sidecars", "sidecars.pack"), "current.manifest" };
        var original = paths.Select(p => File.ReadAllBytes(Path.Combine(dir, p))).ToArray();
        var substitute = paths.Select(p => File.ReadAllBytes(Path.Combine(other, p))).ToArray();
        var selected = host.Checkpoints.InspectM7CompassContent(host.Database);
        try
        {
            for (int i = 0; i < paths.Length; ++i) File.WriteAllBytes(Path.Combine(dir, paths[i]), substitute[i]);
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out var current, out _, out var actual) &&
                actual.Generation == selected.Generation && AtomicIntentWal.ReadLineage(current) == AtomicIntentWal.ReadLineage(replacement) &&
                host.Checkpoints.InspectM7CompassContent(host.Database).Fence == M7CompassFence.StaleSelectedWorld,
                "a valid same-generation publication with another lineage cannot qualify the running world");
        }
        finally
        {
            for (int i = 0; i < paths.Length; ++i) File.WriteAllBytes(Path.Combine(dir, paths[i]), original[i]);
        }
        Assert(host.Checkpoints.InspectM7CompassContent(host.Database).ProfilePin == selected.ProfilePin,
            "restoring the exact fixture generation preserves the original read witness");
    }

    private static void M7CompassStoppedReopen(string root)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        var config = SeedM7SavedCompass(root, identity, 105, out string dir, out var priorPin);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out var before, out _, out var oldManifest),
            "closed literal source with verified catalog");
        // A stopped-world reader requires a genuine journal directory even
        // for the no-operation genesis cut. Initialize it under the normal
        // writer lease, then release that lease before calling promotion.
        using (var seed = new CheckpointWriter(dir))
        {
            seed.AcquireWorldLock();
            using var log = new WalJournal(dir);
            log.OpenAndScan(oldManifest.LastOperationId, out var frames);
            Assert(frames.Count == 0, "fresh closed journal without effects");
        }
        var lineage = AtomicIntentWal.ReadLineage(before);
        var cut = new AtomicCatalogPromotion.ClosedCut(Guid.Parse(before.WorldId), before.WorldEpoch, lineage, oldManifest);
        var newRegistry = PromotionRegistry(2);
        var newPack = newRegistry.Freeze();
        using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(dir))
            AtomicCatalogPackStore.Stage(stopped.RequireStoppedWorldLease(), newPack);

        Assert(AtomicCatalogPromotion.InspectSelected(dir, cut).Pin == priorPin, "staging alone does not select the next revision");
        var published = AtomicCatalogPromotion.PromoteEquivalentRevision(dir, cut, Ref(newPack), newRegistry);
        RefuseCatalogClosure(() => AtomicCatalogPromotion.InspectSelected(dir, cut), "manifest or operation cut has changed");
        using var host = new WorldServerHost(dir, new CapturingTransport(), config);
        var selected = host.Checkpoints.InspectM7CompassContent(host.Database);
        var closure = AtomicCatalogCheckpoint.Read(host.Database.RequiredDurableFeatures, host.Database.Sidecars);
        Assert(selected.Fence == M7CompassFence.SelectedSiteVerified && selected.CatalogRevision == 2 &&
            selected.CatalogPin == newPack.Pin && selected.CatalogPin != priorPin &&
            selected.Generation == published.Generation && published.Generation > oldManifest.Generation &&
            selected.ProfilePin == published.DurableFingerprint() && selected.SavedOperation == oldManifest.LastOperationId &&
            closure.References.Select(r => r.Pin).SequenceEqual(new[] { priorPin, newPack.Pin }) &&
            AtomicIntentWal.ReadLineage(host.Database) == lineage && host.Database.WorldEpoch == before.WorldEpoch,
            "ordinary startup after real stopped promotion binds the new verified selection, not the old cut");
        Assert(host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.NoCurrentBuyer,
            "new catalog selection does not confer body evidence or purchase authority");
    }

    private static void M7CompassPublishFence(string root)
    {
        SeedM7SavedCompass(root, IdentityCrypto.GenerateIdentity(), 105, out string dir, out _);
        using var writer = new CheckpointWriter(dir);
        writer.AcquireWorldLock();
        Assert(writer.TryLoadLatestValid(out var db, out var receipts, out var opening), "open the actual current pointer");
        writer.LoadCheckpointTemplate(opening);
        var initial = writer.InspectM7CompassContent(db);
        writer.BeforeStagedVerificationForTest = generation =>
        {
            string path = Path.Combine(generation, "manifest.json");
            var altered = GenerationManifest.FromJson(File.ReadAllText(path));
            altered.ServerTick++;
            File.WriteAllText(path, altered.ToJson());
        };
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db.CloneSnapshot(), receipts), "pointer changed before publication");
        writer.BeforeStagedVerificationForTest = null;
        Assert(writer.InspectM7CompassContent(db).ProfilePin == initial.ProfilePin &&
            writer.CurrentGeneration == initial.Generation, "failed pre-rename verification leaves the previous observation in place");

        const string syncFailure = "Synthetic post-rename shop source test";
        writer.AfterCatalogCurrentManifestRenameForTest = () => throw new IOException(syncFailure);
        bool fenced = false;
        try { writer.WriteCheckpoint(db.CloneSnapshot(), receipts); }
        catch (CheckpointPublicationUncertainException ex) { fenced = ex.InnerException?.Message == syncFailure; }
        Assert(fenced && writer.CurrentGeneration == initial.Generation &&
            writer.InspectM7CompassContent(db).Fence == M7CompassFence.Unavailable,
            "an uncertain durable publish cannot produce a current merchant observation");
    }

    private static void M7CompassOverrideSources(string root)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        var config = SeedM7SavedCompass(root, identity, 105, out string dir, out _);
        string source = Path.Combine(dir, ItemCatalogService.OverrideFileName);
        const string itemOverride = @"{""items"":[{""prefabIndex"":80,""name"":""Unqualified compass override"",""category"":""tool""}]}";
        using (var clean = new WorldServerHost(dir, new CapturingTransport(), config))
        {
            Assert(clean.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.NoCurrentBuyer,
                "baseline loaded no override");
            File.WriteAllText(source, itemOverride);
            Assert(clean.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent &&
                !clean.Database.Sidecars.ContainsKey(CatalogOverrideGuard.SidecarCatalogOverridesPin),
                "an unselected operator source file is not qualified merely because active state is older");
        }
        using (var loaded = new WorldServerHost(dir, new CapturingTransport(), config))
        {
            Assert(loaded.CatalogOverrides.HasAnyOverride &&
                loaded.Database.Sidecars.ContainsKey(CatalogOverrideGuard.SidecarCatalogOverridesPin) &&
                loaded.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
                "actual runtime-loaded override pin refuses despite the same sealed ACM1 closure");
            loaded.Storage.WriteAndPruneCheckpoint(config, null);
        }
        File.Delete(source);
        using (var reopened = new WorldServerHost(dir, new CapturingTransport(), config))
        {
            Assert(!reopened.CatalogOverrides.HasAnyOverride &&
                !reopened.Database.Sidecars.ContainsKey(CatalogOverrideGuard.SidecarCatalogOverridesPin) &&
                reopened.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
                "normal override reconciliation removed the live marker but the observed saved source is still not vanilla");
        }

        // Separate fixture: loaded override that is absent from both file and
        // live sidecar, while its observer was initialized from a clean saved cut.
        var liveConfig = SeedM7SavedCompass(root, identity, 105, out string liveDir, out _);
        string liveSource = Path.Combine(liveDir, ItemCatalogService.OverrideFileName);
        File.WriteAllText(liveSource, itemOverride);
        using var live = new WorldServerHost(liveDir, new CapturingTransport(), liveConfig);
        Assert(live.CatalogOverrides.HasAnyOverride, "normal startup loaded a real catalog override");
        File.Delete(liveSource);
        CatalogOverrideGuard.ReconcileWorldPin(live.Database, new CatalogOverrideSummary());
        Assert(live.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
            "removing the source and marker cannot erase the active runtime override");
    }

    private static void M7CompassCompetingOwners(string root)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        string worldContent = WorldContentFixture();
        string explicitCompeting = worldContent.Replace(@"""schema"":1,""mods""", @"""schema"":2,""mods""")
            .Replace(@"""price"":80,""restockMs""", @"""price"":80,""nativeSite"":355,""restockMs""");
        Assert(explicitCompeting != worldContent, "fixture creates an actual schema-two same-site declaration");
        var config = SeedM7SavedCompass(root, identity, 105, out string dir, out _);
        string path = Path.Combine(dir, WorldContentCatalog.FileName);
        File.WriteAllText(path, worldContent);

        using (var host = new WorldServerHost(dir, new CapturingTransport(), config))
        {
            Assert(host.ModCompat.WorldContent != null &&
                host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.NoCurrentBuyer,
                "independently pinned, nonoverlapping WorldContent remains unrelated to the vanilla diagnostic");
            File.WriteAllText(path, explicitCompeting);
            Assert(host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
                "source drift from an actual loaded nonoverlapping runtime cannot prove an exclusive site");
            File.WriteAllText(path, worldContent);
            Assert(host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.NoCurrentBuyer,
                "restoring exact source pin preserves unrelated runtime behavior");

            const string provider = "com.smoke.sprint4.atomic";
            string itemKey = provider + ":item", offerKey = provider + ":offer", ruleKey = provider + ":rule";
            var plugin = new Sprint4AtomicPlugin(PluginPermission.WorldRead | PluginPermission.CatalogAuthoring);
            host.RegisterServerPluginV4(plugin);
            AtomicProviderPack Pack(int revision, int site) => new AtomicProviderPack(provider, revision, "1.0.5",
                items: new[] { new AtomicItemDefinition(itemKey, 1, 1, 25177, provider + ":projection") },
                offers: new[] { new AtomicShelfOfferDefinition(offerKey, 1, itemKey, site, ruleKey, AtomicPriceInputs.BaseValue) },
                rules: new[] { new AtomicPriceRuleDefinition(ruleKey, 1, AtomicPriceInputs.BaseValue) });
            plugin.Ctx.AtomicCatalog.Submit(Pack(1, Purchase.Site));
            Assert(host.CompiledPluginAtomicCatalog == null &&
                host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
                "a submitted claim is already conflict evidence, not a way to redefine the installed ACM1 pack");
            host.CompileSubmittedPluginAtomicCatalog();
            plugin.Ctx.AtomicCatalog.Submit(Pack(2, 50077));
            Assert(host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
                "a still-compiled same-site claim cannot be hidden behind a newer unrelated submission");
            host.CompileSubmittedPluginAtomicCatalog();
            Assert(host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.NoCurrentBuyer,
                "a newly compiled unrelated pack does not grant authority or poison the sealed vanilla selection");
        }

        var otherConfig = SeedM7SavedCompass(root, identity, 105, out string other, out _);
        File.WriteAllText(Path.Combine(other, WorldContentCatalog.FileName), explicitCompeting);
        using var conflicting = new WorldServerHost(other, new CapturingTransport(), otherConfig);
        Assert(conflicting.ModCompat.WorldContent.SchemaVersion == 2 &&
            conflicting.ModCompat.WorldContent.Offers.Single().NativeSite == Purchase.Site &&
            conflicting.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
            "even correctly pinned operator v2 content at site 355 is another owner, not trusted T8 provenance");
    }
}
