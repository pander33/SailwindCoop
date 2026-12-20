using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using SailwindCoop.Server;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private const DurableWorldFeatures CatalogClosureFeatures =
        DurableWorldFeatures.ScopedAuthorityV1 | DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.AtomicCatalogClosureV1;

    private static void RunAtomicCatalogClosureTests(string root)
    {
        Test("Atomic catalog reference codec and inactive existing layouts", TestAtomicCatalogClosureCodec);
        Test("Atomic catalog staging, checkpoint publication cut and no dependency fallback",
            () => TestAtomicCatalogCheckpointCut(root));
        Test("Atomic catalog rename uncertainty fences the live writer and preserves either recovery cut",
            () => TestAtomicCatalogPointerSyncFence(root));
        Test("A missing ordinary checkpoint sidecar still uses the normal previous generation",
            () => TestUnmarkedCatalogFallback(root));
        Test("A v4 post-checkpoint wallet commit does not change or block the earlier backup cut",
            () => TestBackupIgnoresPostCheckpointWallet(root));
        Test("Atomic catalog hot backup, exact archives, historical fork and stopped handoff",
            () => TestAtomicCatalogArchive(root));
    }

    private static AtomicCatalogManifestV1 MakeClosurePack(int revision)
    {
        var registry = new AtomicCatalogRegistryV1("1.0.5", revision, new AtomicProviderDependency("vanilla", 1));
        registry.ForProvider("vanilla", AtomicCatalogManifestV1.Hash(Encoding.ASCII.GetBytes("T8 closure test provider")))
            .Submit(new AtomicProviderPack("vanilla", 1, "1.0.5"));
        return registry.Freeze();
    }

    private static AtomicCatalogCheckpoint.PackRef Ref(AtomicCatalogManifestV1 catalog) =>
        new AtomicCatalogCheckpoint.PackRef(catalog.Revision, catalog.Pin);

    private static void RefuseCatalogClosure(Action action, string reason)
    {
        bool refused = false;
        try { action(); }
        catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
        { Assert(ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase), ex.ToString()); refused = true; }
        Assert(refused, "Expected refusal: " + reason);
    }

    private static void TestAtomicCatalogClosureCodec()
    {
        var ordinary = DedicatedWorldProfile.RequiredFeatures;
        Assert(!AtomicCatalogCheckpoint.IsRequired(ordinary) &&
            !Encoding.ASCII.GetString(DurableWorldLayout.Encode(ordinary)).Contains("CATALOG", StringComparison.Ordinal),
            "No new layout or sidecar for normal Dedicated worlds.");
        var sidecars = new Dictionary<string, byte[]>();
        Assert(AtomicCatalogCheckpoint.Read(ordinary, sidecars) == null, "Old checkpoint bytes remain valid.");
        RefuseCatalogClosure(() => DurableWorldLayout.Encode(ordinary | DurableWorldFeatures.AtomicCatalogClosureV1),
            "Incomplete required durable");
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Read(CatalogClosureFeatures, sidecars), "Missing");
        var one = Ref(MakeClosurePack(1));
        var two = Ref(MakeClosurePack(2));
        byte[] valid = AtomicCatalogCheckpoint.Encode(2, two, one);
        Assert(valid.SequenceEqual(AtomicCatalogCheckpoint.Encode(2, one, two)), "Canonical ordering.");
        sidecars[AtomicCatalogCheckpoint.SidecarKey] = valid;
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Read(ordinary, sidecars), "reader feature");
        var selected = AtomicCatalogCheckpoint.Read(CatalogClosureFeatures, sidecars);
        Assert(selected.SelectedRevision == 2 && selected.References.Select(r => r.Revision).SequenceEqual(new[] { 1, 2 }),
            "The exact selected and retained revisions are detached.");
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Encode(3, one, two), "not in");
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Encode(1, one, one), "reference order or pin");
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Encode(1, new AtomicCatalogCheckpoint.PackRef(1, "not-a-pin")), "reference order or pin");
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Encode(1, Enumerable.Repeat(one, AtomicCatalogCheckpoint.MaxReferences + 1).ToArray()), "count");
        sidecars[AtomicCatalogCheckpoint.SidecarKey] = valid.Concat(new byte[] { 0 }).ToArray();
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Read(CatalogClosureFeatures, sidecars), "count");
        sidecars[AtomicCatalogCheckpoint.SidecarKey] = valid.ToArray();
        sidecars[AtomicCatalogCheckpoint.SidecarKey][0]++;
        RefuseCatalogClosure(() => AtomicCatalogCheckpoint.Read(CatalogClosureFeatures, sidecars), "schema");
    }

    private static void TestAtomicCatalogCheckpointCut(string root)
    {
        string world = Path.Combine(root, "catalog-closure-cut");
        string current = Path.Combine(world, "current.manifest");
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(CatalogClosureFeatures);
        var one = MakeClosurePack(1);
        var two = MakeClosurePack(2);
        using var writer = new CheckpointWriter(world);
        writer.AcquireWorldLock();
        writer.CreateFreshDurableCommandLayout(CatalogClosureFeatures);
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()), "Missing");
        Assert(writer.CurrentGeneration == 0 && !File.Exists(current) &&
            Directory.GetDirectories(Path.Combine(world, "generations")).Length == 0, "No invalid first generation.");

        AtomicCatalogPackStore.Stage(world, one);
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(1, Ref(one));
        var first = writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        byte[] firstPointer = File.ReadAllBytes(current);
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(2, Ref(one), Ref(two));
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()), "content/2.pack");
        Assert(writer.CurrentGeneration == first.Generation && File.ReadAllBytes(current).SequenceEqual(firstPointer) &&
            Directory.GetDirectories(Path.Combine(world, "generations")).Length == 1, "Missing pack does not advance or stage a generation.");

        string packPath = AtomicCatalogPackStore.Stage(world, two);
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(2, Ref(one),
            new AtomicCatalogCheckpoint.PackRef(2, one.Pin));
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()), "pin mismatch");
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(2, Ref(one), Ref(two));
        writer.BeforeCurrentManifestPublishForTest = () => throw new IOException("Synthetic before pointer publication");
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()), "before pointer");
        Assert(File.ReadAllBytes(current).SequenceEqual(firstPointer) &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var previous, out _, out _) &&
            AtomicCatalogCheckpoint.Read(previous.RequiredDurableFeatures, previous.Sidecars).SelectedRevision == 1,
            "Staging the new pack and generation did not change the opened selection.");
        writer.BeforeCurrentManifestPublishForTest = () => File.Delete(packPath);
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()), "content/2.pack");
        Assert(writer.CurrentGeneration == first.Generation && File.ReadAllBytes(current).SequenceEqual(firstPointer),
            "Pack loss after verifying the staged generation still leaves the published generation intact.");
        writer.BeforeCurrentManifestPublishForTest = null;
        AtomicCatalogPackStore.Stage(world, two);
        var syncs = new List<string>();
        writer.BeforeCatalogDirectorySyncForTest = path =>
        {
            syncs.Add(path);
            if (path == Path.Combine(world, "generations")) throw new IOException("Synthetic directory sync failure");
        };
        RefuseCatalogClosure(() => writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()), "directory sync");
        Assert(writer.CurrentGeneration == first.Generation && File.ReadAllBytes(current).SequenceEqual(firstPointer) &&
            syncs.Count == 3 && syncs[0] == Path.Combine(syncs[1], "sidecars") &&
            Path.GetDirectoryName(syncs[1]) == syncs[2], "A nested directory sync failure must not publish the pointer.");
        syncs.Clear();
        writer.BeforeCatalogDirectorySyncForTest = syncs.Add;
        var published = writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        writer.BeforeCatalogDirectorySyncForTest = null;
        string folder = Path.Combine(world, "generations", published.Generation.ToString("D6", CultureInfo.InvariantCulture));
        Assert(syncs.SequenceEqual(new[] { Path.Combine(folder, "sidecars"), folder, Path.Combine(world, "generations"),
            Path.Combine(world, "content"), world }), "Flush the whole dependency chain before publication.");

        File.Delete(packPath);
        Assert(published.Generation > first.Generation &&
            GenerationManifest.FromJson(File.ReadAllText(Path.Combine(world, "previous.manifest"))).Generation == first.Generation,
            "An independently valid older generation is available to detect a rollback.");
        Assert(!CheckpointWriter.TryLoadLatestValidReadOnly(world, out var unavailable, out _, out _) &&
            unavailable == null, "Read-only inspection must not substitute old closure dependencies.");
        RefuseCatalogClosure(() => writer.TryLoadLatestValid(out _, out _, out _), "content/2.pack");
        Assert(GenerationManifest.FromJson(File.ReadAllText(current)).Generation == published.Generation &&
            !writer.LoadedFromPreviousFallback, "Verified current is not silently discarded after pack loss.");
        AtomicCatalogPackStore.Stage(world, two);
        Assert(writer.TryLoadLatestValid(out var repaired, out _, out var got) && got.Generation == published.Generation &&
            AtomicCatalogCheckpoint.Read(repaired.RequiredDurableFeatures, repaired.Sidecars).SelectedRevision == 2,
            "Restoring the same immutable bytes makes the same generation readable again.");

        string previousPointer = Path.Combine(world, "previous.manifest");
        byte[] currentPublished = File.ReadAllBytes(current), previousPublished = File.ReadAllBytes(previousPointer);
        string sidecarPack = Path.Combine(folder, "sidecars", "sidecars.pack");
        byte[] originalSidecars = File.ReadAllBytes(sidecarPack);
        foreach (bool remove in new[] { true, false })
        {
            if (remove) File.Delete(sidecarPack);
            else File.WriteAllBytes(sidecarPack, originalSidecars.Concat(new byte[] { 0 }).ToArray());
            RefuseCatalogClosure(() => writer.TryLoadLatestValid(out _, out _, out _), "atomic catalog references");
            Assert(!CheckpointWriter.TryLoadLatestValidReadOnly(world, out var latest, out var latestReceipts, out var latestPointer) &&
                latest == null && latestReceipts.Count == 0 && latestPointer == null &&
                !CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var direct, out _, out var directPointer) &&
                direct == null && directPointer == null && !writer.LoadedFromPreviousFallback &&
                File.ReadAllBytes(current).SequenceEqual(currentPublished) && File.ReadAllBytes(previousPointer).SequenceEqual(previousPublished),
                "A confirmed marked generation with missing or damaged references cannot silently select its valid predecessor.");
            File.WriteAllBytes(sidecarPack, originalSidecars);
        }
        Assert(writer.TryLoadLatestValid(out _, out _, out var final) && final.Generation == published.Generation,
            "Restored references reopen the published selection without writing a different pointer.");
    }

    private static void TestAtomicCatalogPointerSyncFence(string root)
    {
        foreach (bool newNameSurvives in new[] { false, true })
        {
            string world = Path.Combine(root, newNameSurvives ? "catalog-pointer-reopen-new" : "catalog-pointer-reopen-old");
            string current = Path.Combine(world, "current.manifest"), previous = Path.Combine(world, "previous.manifest");
            string backups = Path.Combine(world, "backups"), generations = Path.Combine(world, "generations");
            var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
            db.InitializeDurableCommandWorld(CatalogClosureFeatures);
            var one = MakeClosurePack(1);
            var two = MakeClosurePack(2);
            db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(1, Ref(one));
            using (var seed = new CheckpointWriter(world))
            {
                seed.AcquireWorldLock();
                seed.CreateFreshDurableCommandLayout(CatalogClosureFeatures);
                AtomicCatalogPackStore.Stage(world, one);
                AtomicCatalogPackStore.Stage(world, two);
                seed.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            }

            var cfg = new ServerConfig { WorldId = db.WorldId, RequireScopedAuthorityV1 = true, ShareMods = false, BackupKeepCount = 1 };
            long oldGeneration, visibleGeneration;
            byte[] oldPointer;
            string verifiedBackup;
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var errors = new List<string>();
                using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
                Assert(errors.Count == 0, string.Join("; ", errors));
                verifiedBackup = Directory.GetFiles(backups, "*.zip").Single();
                oldGeneration = host.Checkpoints.CurrentGeneration;
                oldPointer = File.ReadAllBytes(current);
                byte[] oldPrevious = File.ReadAllBytes(previous);
                void SaveNewCut() => host.Storage.WriteAndPruneCheckpoint(cfg, host.ModApi, null, false,
                    copy => copy.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(2, Ref(two)));

                host.Checkpoints.BeforeCurrentManifestPublishForTest = () => throw new IOException("Synthetic before rename");
                RefuseCatalogClosure(SaveNewCut, "before rename");
                Assert(!host.RequiresStorageRecovery && File.ReadAllBytes(current).SequenceEqual(oldPointer) &&
                    File.ReadAllBytes(previous).SequenceEqual(oldPrevious) &&
                    host.WalTx.RunRead(s => AtomicCatalogCheckpoint.Read(s.RequiredDurableFeatures, s.Sidecars).SelectedRevision) == 1,
                    "Known pre-rename failure leaves the old pointer and serving cut readable.");

                host.Checkpoints.BeforeCurrentManifestPublishForTest = null;
                int postRename = 0;
                host.Checkpoints.AfterCatalogCurrentManifestRenameForTest = () =>
                {
                    ++postRename;
                    Assert(GenerationManifest.FromJson(File.ReadAllText(current)).Generation > oldGeneration,
                        "The injected sync failure is after the new pointer became visible.");
                    throw new IOException("Synthetic post-rename sync failure");
                };
                ExpectWalFence(SaveNewCut);
                visibleGeneration = GenerationManifest.FromJson(File.ReadAllText(current)).Generation;
                Assert(host.RequiresStorageRecovery && host.Wal.RecoveryFailure == WalRecoveryFailure.CheckpointPublicationUncertain &&
                    host.Checkpoints.CurrentGeneration == oldGeneration && visibleGeneration > oldGeneration &&
                    File.ReadAllBytes(previous).SequenceEqual(oldPrevious),
                    "An uncertain rename does not report a confirmed cut or rotate the independent fallback.");

                var retained = Directory.GetDirectories(generations).OrderBy(s => s).ToArray();
                ExpectWalFence(() => host.WalTx.RunRead(s => s.LastOperationId));
                ExpectWalFence(() => host.Wal.PruneCoveredSegments(ulong.MaxValue));
                RefuseCatalogClosure(() => host.Checkpoints.PruneOldGenerations(1, out _), "not confirmed");
                host.OnPeerConnected(932, "127.0.0.1:12345");
                Assert(!host.Sessions.ById.ContainsKey(932), "No admission after an uncertain publish.");
                using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
                Assert(errors.Count == 1 && errors.Single().Contains("requires recovery", StringComparison.Ordinal) &&
                    Directory.GetFiles(backups, "*.zip").Single() == verifiedBackup &&
                    retained.SequenceEqual(Directory.GetDirectories(generations).OrderBy(s => s)),
                    "Backup and retention cannot replace the last verified recovery material.");
                Assert(!host.TryFinalizeShutdown(out string stopError) && stopError.Contains("not confirmed", StringComparison.Ordinal) &&
                    postRename == 1, "Shutdown must not retry an uncertain pointer or report a clean save.");
                host.SimulateCrashDispose();
            }

            // Model either durable name after a crash. Both cuts and their
            // distinct packs remain independently readable, with no overwrite.
            if (!newNameSurvives) File.WriteAllBytes(current, oldPointer);
            using (var reopened = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var selection = AtomicCatalogCheckpoint.Read(reopened.Database.RequiredDurableFeatures, reopened.Database.Sidecars);
                Assert(!reopened.RequiresStorageRecovery && reopened.Checkpoints.CurrentGeneration ==
                    (newNameSurvives ? visibleGeneration : oldGeneration) &&
                    selection.SelectedRevision == (newNameSurvives ? 2 : 1) &&
                    File.Exists(Path.Combine(world, Ref(one).RelativePath)) &&
                    File.Exists(Path.Combine(world, Ref(two).RelativePath)) && File.Exists(verifiedBackup),
                    "Fresh recovery verifies exactly the pointer that survived; neither recovery path prunes the other cut.");
                reopened.SimulateCrashDispose();
            }
        }
    }

    private static void TestUnmarkedCatalogFallback(string root)
    {
        string world = Path.Combine(root, "unmarked-catalog-fallback");
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DurableWorldFeatures.ScopedAuthorityV1);
        using var writer = new CheckpointWriter(world);
        writer.AcquireWorldLock();
        writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
        var first = writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        var second = writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        File.Delete(Path.Combine(world, "generations", second.Generation.ToString("D6", CultureInfo.InvariantCulture),
            "sidecars", "sidecars.pack"));
        Assert(writer.TryLoadLatestValid(out _, out _, out var found) && writer.LoadedFromPreviousFallback &&
            found.Generation == first.Generation &&
            CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var readOnly) &&
            readOnly.Generation == first.Generation,
            "The historical recovery rule still applies outside the required catalog layout.");
    }

    private sealed class CheckpointWalletPlugin : ServerPluginBase
    {
        private readonly Guid _player;
        internal ulong SavedCut;
        internal bool Applied;
        internal CheckpointWalletPlugin(Guid player) { _player = player; }
        public override PluginMetadata Metadata { get; } = new PluginMetadata
        {
            Guid = "com.smoke.aftercheckpoint",
            DisplayName = "Post-checkpoint wallet fixture",
            Version = "1.0.0",
            ApiVersion = 4,
            RequestedPermissions = PluginPermission.WorldRead | PluginPermission.EconomyMutate,
        };
        public override void OnStart(IPluginContext ctx) => ctx.Events.Subscribe<CheckpointWrittenEvent>(ev =>
        {
            if (Applied) return;
            SavedCut = ev.LastOperationId;
            Applied = ctx.Economy.AdjustWallet(_player, 0, 7);
        });
    }

    private static void TestBackupIgnoresPostCheckpointWallet(string root)
    {
        string world = Path.Combine(root, "checkpoint-wallet-archive");
        Directory.CreateDirectory(world);
        string catalog = Path.Combine(world, WorldContentCatalog.FileName);
        File.WriteAllText(catalog, WorldContentFixture());
        var cfg = new ServerConfig { WorldId = "checkpoint-wallet-archive", UseRealStarterWorld = false, ShareMods = false };
        Guid actor = Guid.NewGuid();
        var economy = new CheckpointWalletPlugin(actor);
        string destination = Path.Combine(root, "checkpoint-wallet-restored");
        var errors = new List<string>();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.Database.GetOrCreatePlayer(actor, "Wallet fixture", "").Currencies[0] = 100;
            host.RegisterServerPluginV4(economy);
            using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
            Assert(economy.Applied && host.Database.LastOperationId == economy.SavedCut + 1 &&
                host.Database.Players[actor].Currencies[0] == 107, "An authorized plugin committed after checkpoint publication.");
            Assert(errors.Count == 0, string.Join("; ", errors));
            string archive = Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Single();
            var restored = WorldBackupRestoreCli.Restore(archive, destination);
            Assert(restored.LastOperationId == economy.SavedCut &&
                CheckpointWriter.TryLoadCurrentValidReadOnly(destination, out var saved, out _, out _) &&
                saved.Players[actor].Currencies[0] == 100 &&
                File.ReadAllBytes(Path.Combine(destination, WorldContentCatalog.FileName)).SequenceEqual(File.ReadAllBytes(catalog)),
                "Archive preserved the earlier closed wallet cut and pinned catalog, not the later callback.");
            host.SimulateCrashDispose();
        }
    }

    private static void TestAtomicCatalogArchive(string root)
    {
        string world = Path.Combine(root, "catalog-closure-archive");
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(CatalogClosureFeatures);
        var one = MakeClosurePack(1);
        var two = MakeClosurePack(2);
        var three = MakeClosurePack(3);
        byte[] closure = AtomicCatalogCheckpoint.Encode(2, Ref(one), Ref(two));
        db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = closure;
        using (var writer = new CheckpointWriter(world))
        {
            writer.AcquireWorldLock();
            writer.CreateFreshDurableCommandLayout(CatalogClosureFeatures);
            foreach (var pack in new[] { one, two, three }) AtomicCatalogPackStore.Stage(world, pack);
            writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }

        string backupDir = Path.Combine(world, "backups");
        var cfg = new ServerConfig { WorldId = db.WorldId, RequireScopedAuthorityV1 = true, ShareMods = false };
        var errors = new List<string>();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            // Exercise the post-write callback window before capture, not just
            // the compression worker: the generation sidecars are authoritative.
            using (host.Events.Subscribe<CheckpointWrittenEvent>(_ =>
                host.Database.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = AtomicCatalogCheckpoint.Encode(3, Ref(three))))
            using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
            Assert(errors.Count == 0, string.Join("; ", errors));
            long captured = host.Checkpoints.CurrentGeneration;
            lock (host.WalTx.SyncRoot) host.Database.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = closure;
            File.Delete(Path.Combine(world, Ref(one).RelativePath));
            using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
            Assert(errors.Count == 1 && errors.Single().Contains("content/1.pack", StringComparison.Ordinal) &&
                Directory.GetFiles(backupDir, "*.zip").Length == 1 && host.Checkpoints.CurrentGeneration == captured,
                "Loss of a retained pack must not publish or rotate any archive.");
            host.SimulateCrashDispose();
        }
        AtomicCatalogPackStore.Stage(world, one);
        string archivePath = Directory.GetFiles(backupDir, "*.zip").Single();
        using (var archive = ZipFile.OpenRead(archivePath))
            Assert(archive.Entries.Select(e => e.FullName).Where(n => n.StartsWith("content/", StringComparison.Ordinal))
                .SequenceEqual(new[] { "content/1.pack", "content/2.pack" }),
                "Capture the published cut's two exact packs, never the later live choice or staged extras.");

        string restored = Path.Combine(root, "catalog-closure-restored");
        var manifest = WorldBackupRestoreCli.Restore(archivePath, restored);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(restored, out var loaded, out _, out var fresh) &&
            fresh.Generation == manifest.Generation && AtomicIntentWal.ReadLineage(loaded) != AtomicIntentWal.ReadLineage(db) &&
            AtomicCatalogCheckpoint.Read(loaded.RequiredDurableFeatures, loaded.Sidecars).SelectedRevision == 2 &&
            AtomicCatalogPackStore.ReadSelected(restored, 1, one.Pin).Pin == one.Pin &&
            AtomicCatalogPackStore.ReadSelected(restored, 2, two.Pin).Pin == two.Pin &&
            !File.Exists(Path.Combine(restored, "content", "3.pack")), "Restore stages exact packs before publishing the new fork.");

        void RefuseArchive(string name, Action<ZipArchive> change, string reason)
        {
            string damaged = Path.Combine(root, name + ".zip");
            string destination = Path.Combine(root, name);
            File.Copy(archivePath, damaged);
            using (var archive = ZipFile.Open(damaged, ZipArchiveMode.Update)) change(archive);
            RefuseCatalogClosure(() => WorldBackupRestoreCli.Restore(damaged, destination), reason);
            Assert(!Directory.Exists(destination), "No partial restore publication.");
        }

        RefuseArchive("closure-missing", zip => zip.GetEntry("content/1.pack").Delete(), "Missing");
        RefuseArchive("closure-wrong", zip =>
        {
            zip.GetEntry("content/2.pack").Delete();
            using var payload = zip.CreateEntry("content/2.pack").Open();
            payload.Write(one.CopyEncoded());
        }, "checkpoint or layout");
        RefuseArchive("closure-unselected", zip =>
        {
            using var payload = zip.CreateEntry("content/3.pack").Open();
            payload.Write(three.CopyEncoded());
        }, "Unexpected");

        string leaf = Path.Combine(root, "closure-handoff.json");
        PortableWorldTransferCli.WriteWorldOnly(world, leaf, cfg);
        Assert(!File.ReadAllText(leaf).Contains(two.Pin, StringComparison.Ordinal), "Vanilla handoff is not a full catalog copy.");
        File.Delete(Path.Combine(world, Ref(two).RelativePath));
        string denied = Path.Combine(root, "closure-denied.json");
        RefuseCatalogClosure(() => PortableWorldTransferCli.WriteWorldOnly(world, denied, cfg), "catalog dependencies");
        Assert(!File.Exists(denied), "An incomplete world must not produce an apparently verified handoff.");
    }
}
