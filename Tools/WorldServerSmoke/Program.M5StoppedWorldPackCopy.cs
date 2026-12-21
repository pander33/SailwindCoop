using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;
using Preparation = SailwindCoop.WorldServer.StoppedWorldPackPreparation;

internal static partial class Program
{
    private static void RunM5StoppedPackCopyTests(string root)
    {
        Test("M5 creates a verified current-cut stage and a second stage without writes to either source",
            () => M5CopyCurrentCut(root));
        Test("M5 copying refuses an occupied scratch directory or server credentials without touching either path",
            () => M5CopyRefusesOccupiedOrSecrets(root));
        Test("M5 bad pinned dependency aborts the copy and only cleans its own scratch entries",
            () => M5CopyBadPinnedContent(root));
        Test("M5 an authored stage with a removed covered WAL segment cannot confirm",
            () => M5CopiedWalRecheck(root));
        Test("M5 a verified scratch copy cannot host in either shell even under a normal world name",
            () => M5CreatedStageCannotHost(root));
        Test("M5 direct and cached checkpoint writers cannot change a newly fenced stage",
            () => M5WritersLeavePartialStageUntouched(root));
        Test("M5 refuses saved or loose catalog overrides rather than producing a misleading copy",
            () => M5CopyRefusesCatalogOverrides(root));
        Test("M5 confirmation refuses new scratch entries and no longer portable source data",
            () => M5CreatedStageChecksWholeInventory(root));
        Test("M5 partial copy rollback leaves a fence if unrelated scratch data remains",
            () => M5IncompleteCleanupKeepsFence(root));
    }

    private static string M5EmptyPackStage(string root, string parentName)
    {
        string path = Path.Combine(root, parentName, ".world-pack-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void M5CopyCurrentCut(string root)
    {
        var f = new M5OwnedPackFixture(root);
        // Absolute source config may describe this exact source, not a path
        // a staged copy should be allowed to reopen. Preserve access, not location.
        M5OwnedPackFixture.RewriteConfig(f.Source, cfg => cfg.WorldDirectory = f.Source);
        File.WriteAllText(Path.Combine(f.Source, "do-not-export.txt"), "not world data");
        File.WriteAllText(Path.Combine(f.Source, "operations", "README.txt"), "not a journal");
        var before = M4FileSnapshot(f.Source);
        string stage = M5EmptyPackStage(f.Root, "dedicated-scratch");
        string target = Path.Combine(Path.GetDirectoryName(stage), "dedicated-target");
        var journal = WalJournal.ListClosedTransferSegments(f.Source);
        Assert(journal.Length != 0 && f.LastOperation != 0 && !Directory.EnumerateFileSystemEntries(stage).Any(),
            "Use an actual stopped WAL and a preselected empty scratch path.");
        using (var copy = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
            f.Fingerprint, f.OwnerKey))
        {
            var intent = copy.Preview;
            Assert(intent.WorldEpoch == f.Epoch && intent.Fingerprint == f.Fingerprint &&
                intent.Generation == f.Generation && intent.OperationId == f.LastOperation &&
                intent.OwnerPlayerId == f.Owner && intent.PendingRecipient == f.Recipient,
                "The written stage has the selected source's exact authoritative cut and private remainder.");
            M5ExpectExistingWorldBusy(f.Source);
            M5ExpectExistingWorldBusy(stage);
            copy.ConfirmPreparation(intent);
        }
        Assert(M4SameFiles(f.Source, before) && !Directory.Exists(target), "Never write the source or the proposed destination.");
        var stagedBefore = M4FileSnapshot(stage);
        var config = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(stage, "server.config.json"), true, out _);
        Assert(config.WorldDirectory == "." && config.ImportOwnerPlayerId == f.Recipient &&
            config.AdminIds.SequenceEqual(new[] { f.Recipient.ToString("D") }) &&
            !File.Exists(Path.Combine(stage, "previous.manifest")) &&
            !File.Exists(Path.Combine(stage, "current.manifest.bak")) &&
            !File.Exists(Path.Combine(stage, "do-not-export.txt")) &&
            !File.Exists(Path.Combine(stage, "operations", "README.txt")) &&
            WalJournal.ListClosedTransferSegments(stage).SequenceEqual(journal),
            "Copy only the current closure, canonical retained WAL and portable configuration; do not rebind access.");
        foreach (string segment in journal)
            Assert(File.ReadAllBytes(Path.Combine(stage, "operations", segment))
                .SequenceEqual(File.ReadAllBytes(Path.Combine(f.Source, "operations", segment))),
                "Canonical WAL remains byte-exact, including covered operations.");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(stage, out var db, out _, out var current) &&
            db.WorldEpoch == f.Epoch && current.DurableFingerprint() == f.Fingerprint &&
            VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db) == f.Recipient,
            "The written current can independently be opened by the existing read-only checkpoint loader.");

        string returnStage = M5EmptyPackStage(f.Root, "embedded-scratch");
        string returnTarget = Path.Combine(Path.GetDirectoryName(returnStage), f.WorldId.ToString("N"));
        using (var copy = Preparation.CreateVerifiedStage(stage, returnStage, returnTarget, Preparation.TargetShell.Embedded,
            f.Fingerprint, f.OwnerKey))
            copy.ConfirmPreparation(copy.Preview);
        Assert(!Directory.Exists(returnTarget) && M4SameFiles(stage, stagedBefore) && M4SameFiles(f.Source, before),
            "The verified stage can be copied back under its original owner without publishing either destination.");
    }

    private static void M5CopyRefusesOccupiedOrSecrets(string root)
    {
        var f = new M5OwnedPackFixture(root);
        string stage = M5EmptyPackStage(f.Root, "already-chosen");
        string target = Path.Combine(Path.GetDirectoryName(stage), "new-world");
        string sentinel = Path.Combine(stage, "operator-note.txt");
        File.WriteAllText(sentinel, "do not replace or clean");
        var before = M4FileSnapshot(f.Source);
        var occupied = M4FileSnapshot(stage);
        bool refused = false;
        try
        {
            using var invalid = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
                f.Fingerprint, f.OwnerKey);
        }
        catch (IOException ex) when (ex.Message.Contains("empty private World Pack staging directory")) { refused = true; }
        Assert(refused && M4SameFiles(stage, occupied) && M4SameFiles(f.Source, before),
            "An occupied scratch path is left entirely alone.");
        File.Delete(sentinel);
        M5OwnedPackFixture.RewriteConfig(f.Source, cfg => cfg.AdminToken = "synthetic-only");
        before = M4FileSnapshot(f.Source);
        M5StageRefuses(() =>
        {
            using var invalid = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
                f.Fingerprint, f.OwnerKey);
        }, "does not carry server passcodes or administrative tokens");
        using (CheckpointWriter.OpenExistingStoppedWorld(f.Source)) { }
        Assert(M4SameFiles(f.Source, before) && !Directory.EnumerateFileSystemEntries(stage).Any() &&
            !Directory.Exists(target), "Refuse without leaving credentials or a claimed stage.");
    }

    private static void M5CopyBadPinnedContent(string root)
    {
        var f = new M5OwnedPackFixture(root, beforeStop: host =>
        {
            host.Database.Sidecars[CargoTradeCatalog.PinKey] = Encoding.ASCII.GetBytes(new string('f', 64));
        });
        File.WriteAllText(Path.Combine(f.Source, CargoTradeCatalog.FileName), "bad pinned cargo catalog fixture");
        var before = M4FileSnapshot(f.Source);
        string stage = M5EmptyPackStage(f.Root, "corrupt-content");
        string target = Path.Combine(Path.GetDirectoryName(stage), "never-published");
        M5StageRefuses(() =>
        {
            using var invalid = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
                f.Fingerprint, f.OwnerKey);
        }, "checksum mismatch: " + CargoTradeCatalog.FileName);
        using (CheckpointWriter.OpenExistingStoppedWorld(f.Source)) { }
        Assert(M4SameFiles(f.Source, before) && Directory.Exists(stage) &&
            !Directory.EnumerateFileSystemEntries(stage).Any() && !Directory.Exists(target),
            "A late hash failure rolls back only the files and directories created by this copy.");
    }

    private static void M5CreatedStageCannotHost(string root)
    {
        var f = new M5OwnedPackFixture(root);
        string stage = M5EmptyPackStage(f.Root, "offline-scratch");
        string target = Path.Combine(Path.GetDirectoryName(stage), "never-published");
        using (var copy = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
            f.Fingerprint, f.OwnerKey))
            copy.ConfirmPreparation(copy.Preview);

        string privateRoot = Path.Combine(f.Root, "ordinary-location");
        string renamed = Path.Combine(privateRoot, f.WorldId.ToString("N"));
        // Test a different basename using an independent temporary copy only.
        // Do not move the stage or the actual prepared destination.
        using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(stage))
            M5OwnedPackFixture.CopyFixture(stopped, renamed);
        var before = M4FileSnapshot(renamed);
        Assert(File.Exists(Path.Combine(renamed, CheckpointWriter.WorldPackStageMarker)) &&
            !Directory.Exists(target), "The durable scratch fence outlives confirmation and is not the final world.");
        const string blocked = "staged offline";
        M5StageRefuses(() => PlayableWorldStartup.PrepareDedicated(Path.Combine(stage, "server.config.json"),
            stage, stage, worldOnly: true), blocked);
        M5StageRefuses(() => PlayableWorldStartup.PrepareDedicated(Path.Combine(renamed, "server.config.json"),
            renamed, renamed, worldOnly: true), blocked);
        M5StageRefuses(() => PlayableWorldStartup.PrepareEmbedded(renamed,
            PlayableWorldSelection.Continue(f.WorldId.ToString("N"), f.Epoch, f.Generation)), blocked);
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(privateRoot, f.WorldId, f.OwnerKey), blocked);
        M5StageRefuses(() =>
        {
            using var refused = new WorldServerHost(renamed, new NullTransport());
        }, blocked);
        M5StageRefuses(() =>
        {
            using var writer = new CheckpointWriter(renamed);
            writer.AcquireWorldLock();
        }, blocked);
        M5StageRefuses(() =>
        {
            using var writer = CheckpointWriter.OpenForOwnedEmbeddedContinue(renamed);
        }, blocked);
        Assert(M4SameFiles(renamed, before), "Neither shell nor a direct writer may announce a lock or mutate a staged world.");

        var valid = PlayableWorldStartup.PrepareDedicated(Path.Combine(f.Source, "server.config.json"), f.Source, f.Source, true);
        Assert(valid.WorldDirectory == f.Source && !valid.CreatedNewConfig, "An ordinary existing world still prepares normally.");
    }

    private static void M5WritersLeavePartialStageUntouched(string root)
    {
        string safeRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
        string partial = Path.Combine(safeRoot, "marker-only-copy");
        Directory.CreateDirectory(partial);
        const string fence = "SailwindCoop offline World Pack stage v1";
        File.WriteAllText(Path.Combine(partial, CheckpointWriter.WorldPackStageMarker), fence);
        var before = M4FileSnapshot(partial);
        const string blocked = "staged offline";
        M5StageRefuses(() =>
        {
            using var refused = new CheckpointWriter(partial);
        }, blocked);
        Assert(M4SameFiles(partial, before) && !Directory.EnumerateDirectories(partial).Any(),
            "A direct writer refuses the marker-only stage before creating a generations folder.");

        string reserved = Path.Combine(safeRoot, CheckpointWriter.WorldPackStagePrefix + Guid.NewGuid().ToString("N"));
        M5StageRefuses(() =>
        {
            using var refused = new CheckpointWriter(reserved);
        }, blocked);
        Assert(!Directory.Exists(reserved), "A writer does not create even the root of a reserved staging path.");

        File.WriteAllBytes(Path.Combine(partial, "world.lock"), Array.Empty<byte>());
        before = M4FileSnapshot(partial);
        using (var readOnly = CheckpointWriter.OpenExistingStoppedWorld(partial))
            Assert(readOnly.RequireStoppedWorldLease() == partial, "An existing regular lock can be read without opening a writer.");
        Assert(M4SameFiles(partial, before) && !Directory.EnumerateDirectories(partial).Any(),
            "Opening the stopped lease creates no checkpoint directories.");

        string cached = Path.Combine(safeRoot, "ordinary-writer-before-fence");
        using var writer = new CheckpointWriter(cached);
        var world = new WorldDatabase { WorldId = Guid.NewGuid().ToString("N") };
        var first = writer.WriteCheckpoint(world, Array.Empty<OperationReceiptRecord>());
        Assert(first.Generation == 1, "The ordinary unfenced direct write is unchanged.");
        File.WriteAllText(Path.Combine(cached, CheckpointWriter.WorldPackStageMarker), fence);
        before = M4FileSnapshot(cached);
        var directories = Directory.EnumerateDirectories(cached, "*", SearchOption.AllDirectories).OrderBy(n => n).ToArray();
        M5StageRefuses(() => writer.WriteCheckpoint(world, Array.Empty<OperationReceiptRecord>()), blocked);
        M5StageRefuses(() => writer.EnsureTemplate(new byte[] { 1, 2 }, overwrite: true), blocked);
        Assert(M4SameFiles(cached, before) && Directory.EnumerateDirectories(cached, "*", SearchOption.AllDirectories)
            .OrderBy(n => n).SequenceEqual(directories), "A cached writer cannot advance an offline cut or replace its template.");
    }

    private static void M5CopyRefusesCatalogOverrides(string root)
    {
        var pinned = new M5OwnedPackFixture(root, beforeStop: host =>
        {
            host.Database.Sidecars[CatalogOverrideGuard.SidecarCatalogOverridesPin] =
                Encoding.UTF8.GetBytes(new string('f', 64));
        });
        string stage = M5EmptyPackStage(pinned.Root, "pinned-without-files");
        string target = Path.Combine(Path.GetDirectoryName(stage), "never-published");
        var before = M4FileSnapshot(pinned.Source);
        M5StageRefuses(() =>
        {
            using var refused = Preparation.CreateVerifiedStage(pinned.Source, stage, target,
                Preparation.TargetShell.Dedicated, pinned.Fingerprint, pinned.OwnerKey);
        }, "saved catalog override pin");
        Assert(M4SameFiles(pinned.Source, before) && !Directory.EnumerateFileSystemEntries(stage).Any(),
            "A persisted override dependency is not safe to omit even when the file is absent.");

        var loose = new M5OwnedPackFixture(root);
        stage = M5EmptyPackStage(loose.Root, "override-files");
        target = Path.Combine(Path.GetDirectoryName(stage), "never-published");
        foreach (string name in new[] { ItemCatalogService.OverrideFileName, VesselCatalogService.OverrideFileName,
            SailCatalogService.OverrideFileName, PortCatalogService.OverrideFileName })
        {
            string path = Path.Combine(loose.Source, name);
            File.WriteAllText(path, "synthetic override; contents not needed");
            before = M4FileSnapshot(loose.Source);
            M5StageRefuses(() =>
            {
                using var refused = Preparation.CreateVerifiedStage(loose.Source, stage, target,
                    Preparation.TargetShell.Dedicated, loose.Fingerprint, loose.OwnerKey);
            }, "world with catalog overrides");
            Assert(M4SameFiles(loose.Source, before) && !Directory.EnumerateFileSystemEntries(stage).Any(),
                "The known override name must refuse before staging payloads.");
            File.Delete(path);
        }

        string late = Path.Combine(loose.Source, PortCatalogService.OverrideFileName);
        string pointer = Path.Combine(stage, "current.manifest");
        byte[] stagedPointer;
        using (var copy = Preparation.CreateVerifiedStage(loose.Source, stage, target, Preparation.TargetShell.Dedicated,
            loose.Fingerprint, loose.OwnerKey))
        {
            stagedPointer = File.ReadAllBytes(pointer);
            File.WriteAllText(late, "arrived after the current cut was copied");
            M5StageRefuses(() => copy.ConfirmPreparation(copy.Preview), "world with catalog overrides");
        }
        Assert(File.ReadAllText(late) == "arrived after the current cut was copied" &&
            File.ReadAllBytes(pointer).SequenceEqual(stagedPointer) &&
            File.Exists(Path.Combine(stage, CheckpointWriter.WorldPackStageMarker)) && !Directory.Exists(target),
            "An override added between staging and confirmation never qualifies or modifies the offline copy.");
    }

    private static void M5CreatedStageChecksWholeInventory(string root)
    {
        var f = new M5OwnedPackFixture(root);
        string stage = M5EmptyPackStage(f.Root, "unexpected-file");
        string target = Path.Combine(Path.GetDirectoryName(stage), "never-published");
        var before = M4FileSnapshot(f.Source);
        string surprise = Path.Combine(stage, "server.config.json.bak");
        using (var copy = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
            f.Fingerprint, f.OwnerKey))
        {
            File.WriteAllText(surprise, "unrelated replacement attempt");
            M5StageRefuses(() => copy.ConfirmPreparation(copy.Preview), "unexpected entry");
        }
        Assert(File.ReadAllText(surprise) == "unrelated replacement attempt" && !Directory.Exists(target) &&
            M4SameFiles(f.Source, before), "An unrecognized scratch entry is neither used nor removed.");

        string laterStage = M5EmptyPackStage(f.Root, "changed-source-dependencies");
        string laterTarget = Path.Combine(Path.GetDirectoryName(laterStage), "never-published");
        using (var copy = Preparation.CreateVerifiedStage(f.Source, laterStage, laterTarget,
            Preparation.TargetShell.Dedicated, f.Fingerprint, f.OwnerKey))
        {
            string newDependencyDirectory = Path.Combine(f.Source, "plugin_data");
            Directory.CreateDirectory(newDependencyDirectory);
            M5StageRefuses(() => copy.ConfirmPreparation(copy.Preview), "omit external plugin or client-mod data");
            Assert(Directory.Exists(newDependencyDirectory), "Do not touch the new source dependency.");
        }
        Assert(!Directory.Exists(laterTarget) && M4SameFiles(f.Source, before),
            "Confirmation cannot silently ignore new external dependencies even at the same cut.");
    }

    private static void M5IncompleteCleanupKeepsFence(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var before = M4FileSnapshot(f.Source);
        string stage = M5EmptyPackStage(f.Root, "cleanup-collision");
        var copy = new StoppedWorldPackCopy(f.Source, stage);
        string other = Path.Combine(stage, "operator-note.txt");
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        using (var staged = copy.ClaimStage())
        {
            var cut = StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey);
            copy.Write(source, staged, cut);
            File.WriteAllText(other, "leave me alone");
            copy.RemovePartialFiles();
        }
        copy.RemoveEmptyLockAfterRelease();
        Assert(File.ReadAllText(other) == "leave me alone" &&
            File.Exists(Path.Combine(stage, CheckpointWriter.WorldPackStageMarker)) &&
            !File.Exists(Path.Combine(stage, "current.manifest")) && M4SameFiles(f.Source, before),
            "Rollback cannot remove an unrelated entry or the fence protecting a contaminated scratch tree.");
    }

    private static void M5CopiedWalRecheck(string root)
    {
        var f = new M5OwnedPackFixture(root);
        string stage = M5EmptyPackStage(f.Root, "staged-recheck");
        string target = Path.Combine(Path.GetDirectoryName(stage), "never-published");
        var before = M4FileSnapshot(f.Source);
        using (var copy = Preparation.CreateVerifiedStage(f.Source, stage, target, Preparation.TargetShell.Dedicated,
            f.Fingerprint, f.OwnerKey))
        {
            string segment = Path.Combine(stage, "operations", WalJournal.ListClosedTransferSegments(stage)[0]);
            File.Delete(segment);
            M5StageRefuses(() => copy.ConfirmPreparation(copy.Preview), "journal inventory changed");
            Assert(!File.Exists(segment) && !Directory.Exists(target), "Recheck may not repair or publish the stage.");
        }
        using (CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        using (CheckpointWriter.OpenExistingStoppedWorld(stage)) { }
        Assert(M4SameFiles(f.Source, before), "Both leases release on refusal and the closed source is untouched.");
    }
}
