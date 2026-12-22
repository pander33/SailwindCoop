using System;
using System.IO;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunM5OwnedPackStageTests(string root)
    {
        RunM5StoppedPackPreparationTests(root);
        RunM5StoppedPackCopyTests(root);
        RunM5FencedPackDeliveryTests(root);
        RunM5WorldPackRetirementTests(root);
        RunM5WorldPackActivationTests(root);
        if (StoppedWorldPackDeliveryArea.SupportsLocalVolume(root))
            Test("M5 a transferred blocked belt and conflicting mission resolve once for the exact recipient across cold starts",
                () => M5OwnedTransferRemainder(root));
        Test("M5 owner-bound staged cut carries the same origin and unpaid import remainder in either direction",
            () => M5OwnedPackBothDirections(root));
        Test("M5 neither an operator nor an import recipient can adopt a world or redirect private remainder",
            () => M5OwnedPackRejectsUnbound(root));
        Test("M5 prepared stage requires the same stopped leases, primary configs, local owner and current cut",
            () => M5OwnedPackExpires(root));
        Test("M5 a valid operation after the staged checkpoint requires a new closed cut",
            () => M5OwnedPackRejectsLiveTail(root));
        Test("M5 owned stage applies the same strict journal names as Continue to both stopped ends",
            () => M5OwnedPackJournalNames(root));
    }

    private sealed class M5OwnedPackFixture
    {
        internal readonly string Root, Source, OwnerKey, OtherKey, Fingerprint;
        internal readonly Guid WorldId, Owner, Recipient;
        internal readonly ulong Epoch, LastOperation;
        internal readonly long Generation;

        internal M5OwnedPackFixture(string root, bool pending = true, bool bound = true, bool hasOrigin = true,
            Action<WorldServerHost> beforeStop = null, int? gameProfileSlot = null)
        {
            Root = Path.Combine(root, Guid.NewGuid().ToString("N"));
            if (gameProfileSlot.HasValue)
            {
                string profile = Path.Combine(Root, "cfg", "SailwindCoop");
                Directory.CreateDirectory(profile);
                OwnerKey = Path.Combine(profile, EmbeddedLocalProfilePaths.FormatSlotFileName("coop_identity.key", gameProfileSlot.Value));
                var fixture = IdentityCrypto.LoadOrCreateKeyFile(OwnerKey);
                Owner = fixture.PlayerId;
                Array.Clear(fixture.PrivateKey, 0, fixture.PrivateKey.Length);
            }
            else OwnerKey = M4LocalOwner(Root, out Owner);
            OtherKey = M4LocalOwner(Root, out Recipient);
            // The common Embedded New writer, with a fake transport only, publishes the real origin.
            var selected = EmbeddedOwnedWorld.SelectNew(Path.Combine(Root, "embedded"), OwnerKey);
            Source = selected.WorldDirectory;
            WorldId = Guid.Parse(selected.WorldId);
            using (var seed = PlayableWorldStartup.PrepareEmbedded(Source, PlayableWorldSelection.ForOwnedWorld(selected))
                .Open(new NullTransport()))
            {
                if (!hasOrigin) seed.Database.Sidecars.Remove(EmbeddedWorldOrigin.SidecarKey);
                if (pending)
                {
                    var r = seed.Database.GetOrCreatePlayerWithOptions(Recipient, "Fixture recipient", "", false, true);
                    r.HasCompletedInitialSpawn = true;
                    r.Currencies[0] = int.MaxValue - 7;
                    var imported = new PlayerRecord { PlayerId = bound ? Recipient : Guid.Empty };
                    imported.Currencies[0] = 20;
                    VanillaOwnerImport.Capture(seed.Database, imported, null, privateWallet: true);
                    if (bound)
                        Assert(seed.Economy.TryCompletePendingVanillaOwnerImport(Recipient, 1000) &&
                            r.Currencies[0] == int.MaxValue && VanillaOwnerImport.HasPending(seed.Database),
                            "The ordinary reducer durably grants 7, leaving a private remainder of 13.");
                }
                beforeStop?.Invoke(seed);
                Assert(seed.TryFinalizeShutdown(out var error), "Could not stop the synthetic source: " + error);
            }
            RewriteConfig(Source, cfg =>
            {
                if (pending) cfg.ImportOwnerPlayerId = Recipient;
                // This is distinct from the original owner, including when a
                // real private remainder is addressed to the same operator.
                cfg.AdminIds.Add(Recipient.ToString("D"));
            });
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(Source, out var db, out _, out var current), "Expected stopped checkpoint.");
            Fingerprint = current.DurableFingerprint();
            Generation = current.Generation;
            Epoch = db.WorldEpoch;
            LastOperation = current.LastOperationId;
        }

        internal string DedicatedStage => Path.Combine(Root, "incoming-dedicated");
        internal string EmbeddedStage => Path.Combine(Root, "incoming-embedded", WorldId.ToString("N"));

        internal static void CopyFixture(CheckpointWriter source, string destination)
        {
            string from = source.RequireStoppedWorldLease();
            // The test only mirrors its own generated fixture. The real witness
            // never copies files and is not an authoritative backup inventory.
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(from, file);
                string target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (relative == "world.lock") File.WriteAllBytes(target, Array.Empty<byte>());
                else File.Copy(file, target);
            }
        }

        internal static void RewriteConfig(string world, Action<ServerConfig> edit)
        {
            string path = Path.Combine(world, "server.config.json");
            var cfg = ServerConfig.FromJson(File.ReadAllText(path));
            edit(cfg);
            File.WriteAllText(path, cfg.ToJson());
        }
    }

    private static void M5OwnedPackBothDirections(string root)
    {
        var f = new M5OwnedPackFixture(root);
        var sourceBefore = M4FileSnapshot(f.Source);
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        {
            var cut = StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey);
            Assert(cut.WorldId == f.WorldId.ToString("N") && cut.WorldEpoch == f.Epoch &&
                cut.Generation == f.Generation && cut.OperationId == f.LastOperation && cut.OperationId > 0 &&
                cut.PendingRecipient == f.Recipient && f.Owner != f.Recipient,
                "The typed cut pins actual applied operation, generation, world identity and its separate import recipient.");
            M5OwnedPackFixture.CopyFixture(source, f.DedicatedStage);
            M5OwnedPackFixture.RewriteConfig(f.DedicatedStage, cfg =>
            {
                cfg.WorldName = "Particularly private test copy";
                cfg.AdminIds.Clear();
            });
            var dedicatedBefore = M4FileSnapshot(f.DedicatedStage);
            using (var dedicated = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
            {
                var ready = cut.VerifyStage(dedicated);
                ready.Recheck();
                // A Dedicated source need not sit under an Embedded UUID
                // directory. The durable origin determines ownership.
                var reverse = StoppedWorldCopyCut.Capture(dedicated, f.Fingerprint, f.OwnerKey);
                M5OwnedPackFixture.CopyFixture(dedicated, f.EmbeddedStage);
                var embeddedBefore = M4FileSnapshot(f.EmbeddedStage);
                using (var embedded = CheckpointWriter.OpenExistingStoppedWorld(f.EmbeddedStage))
                    reverse.VerifyStage(embedded).Recheck();
                Assert(M4SameFiles(f.EmbeddedStage, embeddedBefore), "The returned stage remains byte-identical.");
            }
            Assert(M4SameFiles(f.DedicatedStage, dedicatedBefore), "Verifying a stage never rewrites ACLs, receipts or journal.");
        }
        Assert(M4SameFiles(f.Source, sourceBefore), "Transfer preparation never changes source storage or lock contents.");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.EmbeddedStage, out var staged, out _, out var published) &&
            published.LastOperationId == f.LastOperation && staged.Players[f.Recipient].Currencies[0] == int.MaxValue &&
            VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(staged) == f.Recipient &&
            !staged.Players.ContainsKey(f.Owner), "No part of the proof issues the remainder, seeds the owner, or advances an operation.");
    }

    private static void M5OwnedPackRejectsUnbound(string root)
    {
        var f = new M5OwnedPackFixture(root);
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        {
            M5StageRefuses(() => StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OtherKey), "matching Embedded origin");
            var cut = StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey);
            M5OwnedPackFixture.CopyFixture(source, f.DedicatedStage);
            // The durable owner is not an alternative recipient for another
            // player's outstanding private import, even at the exact same cut.
            M5OwnedPackFixture.RewriteConfig(f.DedicatedStage, cfg => cfg.ImportOwnerPlayerId = f.Owner);
            var prior = M4FileSnapshot(f.DedicatedStage);
            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
                M5StageRefuses(() => cut.VerifyStage(stage), "configured import recipient differs");
            Assert(M4SameFiles(f.DedicatedStage, prior), "A redirected recipient doesn't mutate the stage.");

            M5OwnedPackFixture.RewriteConfig(f.DedicatedStage, cfg =>
            {
                cfg.ImportOwnerPlayerId = f.Recipient;
                cfg.WorldDirectory = f.DedicatedStage; // valid while staged, unsafe after a move
            });
            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
                M5StageRefuses(() => cut.VerifyStage(stage), "stage must use");
        }

        var missing = new M5OwnedPackFixture(root, pending: false, hasOrigin: false);
        using (var unowned = CheckpointWriter.OpenExistingStoppedWorld(missing.Source))
            M5StageRefuses(() => StoppedWorldCopyCut.Capture(unowned, missing.Fingerprint, missing.OwnerKey), "matching Embedded origin");
        var unbound = new M5OwnedPackFixture(root, bound: false);
        using (var lease = CheckpointWriter.OpenExistingStoppedWorld(unbound.Source))
            M5StageRefuses(() => StoppedWorldCopyCut.Capture(lease, unbound.Fingerprint, unbound.OwnerKey), "no verified checkpoint recipient");
    }

    private static void M5OwnedPackExpires(string root)
    {
        var f = new M5OwnedPackFixture(root, pending: false);
        StoppedWorldCopyCut.PreparedStage ready;
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        {
            var cut = StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey);
            M5StageRefuses(() => cut.VerifyStage(source), "non-overlapping");
            M5OwnedPackFixture.CopyFixture(source, f.DedicatedStage);
            using var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage);
            ready = cut.VerifyStage(stage);
            string stageConfig = Path.Combine(f.DedicatedStage, "server.config.json");
            byte[] config = File.ReadAllBytes(stageConfig);
            File.AppendAllText(stageConfig, " ");
            M5StageRefuses(ready.Recheck, "stage's primary configuration changed");
            File.WriteAllBytes(stageConfig, config);
            File.Copy(stageConfig, stageConfig + ".bak", overwrite: true);
            File.Delete(stageConfig);
            M5StageRefuses(ready.Recheck, "valid primary server configuration");
            File.WriteAllBytes(stageConfig, config);
            string sourceConfig = Path.Combine(f.Source, "server.config.json");
            byte[] sourceBytes = File.ReadAllBytes(sourceConfig);
            File.AppendAllText(sourceConfig, " ");
            M5StageRefuses(ready.Recheck, "source world or primary configuration changed");
            File.WriteAllBytes(sourceConfig, sourceBytes);
            string current = Path.Combine(f.DedicatedStage, "current.manifest");
            byte[] pointer = File.ReadAllBytes(current);
            File.Copy(current, current + ".bak", overwrite: true);
            File.WriteAllText(current, "bad");
            M5StageRefuses(ready.Recheck, "verify current world checkpoint");
            File.WriteAllBytes(current, pointer);

            byte[] local = File.ReadAllBytes(f.OwnerKey);
            try
            {
                File.Copy(f.OtherKey, f.OwnerKey, overwrite: true);
                M5StageRefuses(ready.Recheck, "local profile changed");
            }
            finally
            {
                File.WriteAllBytes(f.OwnerKey, local);
                Array.Clear(local, 0, local.Length);
            }
            ready.Recheck();

            // Reissuing only the stage lock cannot revive the prior witness,
            // even while the original source lease still holds the exact cut.
            stage.Dispose();
            using var reopenedStage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage);
            M5ExpiredStage(ready);
            ready = cut.VerifyStage(reopenedStage);
            ready.Recheck();

            // Likewise retiring the source alone invalidates the witness.
            source.Dispose();
            using var reopenedSource = CheckpointWriter.OpenExistingStoppedWorld(f.Source);
            M5ExpiredStage(ready);
        }
    }

    private static void M5ExpiredStage(StoppedWorldCopyCut.PreparedStage ready)
    {
        try { ready.Recheck(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Reacquiring the same path cannot revive a retired stopped-world approval.");
    }

    private static void M5OwnedPackRejectsLiveTail(string root)
    {
        var f = new M5OwnedPackFixture(root);
        using var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source);
        var cut = StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey);
        M5OwnedPackFixture.CopyFixture(source, f.DedicatedStage);
        using (var cp = new CheckpointWriter(f.DedicatedStage))
        {
            cp.AcquireWorldLock();
            Assert(cp.TryLoadLatestValid(out var db, out var saved, out var selected), "Read the staged cut before adding a valid operation.");
            using var wal = new WalJournal(f.DedicatedStage);
            wal.OpenAndScan(selected.LastOperationId, out _);
            var receipts = new ReceiptCache();
            foreach (var record in saved) receipts.Add(record);
            var economy = new EconomyEngine(db, wal, receipts);
            Assert(economy.CreateOrRenameCrew(f.Recipient, "After the selected checkpoint", false, 2000, out var error) &&
                wal.LastOperationId > cut.OperationId, "Append a genuine crew operation without checkpointing: " + error);
        }

        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.DedicatedStage, out _, out _, out var current) &&
            current.DurableFingerprint() == f.Fingerprint, "The valid primary still advertises exactly the trusted older cut.");
        var before = M4FileSnapshot(f.DedicatedStage);
        using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
            M5StageRefuses(() => cut.VerifyStage(stage), "closed checkpoint");
        Assert(M4SameFiles(f.DedicatedStage, before), "A newer valid operation isn't discarded or repaired to manufacture a cut.");
    }

    private static void M5OwnedPackJournalNames(string root)
    {
        var f = new M5OwnedPackFixture(root, pending: false);
        string srcCanonical = WalJournal.SegmentPath(f.Source, 1);
        string srcAlias = Path.Combine(Path.GetDirectoryName(srcCanonical), "1.journal");
        File.Move(srcCanonical, srcAlias);
        var sourceBefore = M4FileSnapshot(f.Source);
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        {
            var ordinary = PortableWorldTransfer.ReadSnapshotLocked(source, new ServerConfig { WorldId = f.WorldId.ToString("N") },
                includeCatalogEvidence: false,
                expectedManifestFingerprint: f.Fingerprint);
            Assert(ordinary.ThroughOperationId == f.LastOperation,
                "The existing non-owned reader intentionally keeps its previous supported paths.");
            M5StageRefuses(() => StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey), "noncanonical number");
        }
        Assert(M4SameFiles(f.Source, sourceBefore) && !File.Exists(srcCanonical),
            "An alias in the source is refused without rewriting its storage or lock marker.");

        File.Move(srcAlias, srcCanonical);
        sourceBefore = M4FileSnapshot(f.Source);
        using (var source = CheckpointWriter.OpenExistingStoppedWorld(f.Source))
        {
            var cut = StoppedWorldCopyCut.Capture(source, f.Fingerprint, f.OwnerKey);
            M5OwnedPackFixture.CopyFixture(source, f.DedicatedStage);
            string stageCanonical = WalJournal.SegmentPath(f.DedicatedStage, 1);
            string stageOps = Path.GetDirectoryName(stageCanonical);
            string stageAlias = Path.Combine(stageOps, "1.journal");
            string note = Path.Combine(stageOps, "note.journal");
            string other = Path.Combine(stageOps, "1.notes");
            File.WriteAllText(note, "Not a numeric journal.");
            File.WriteAllText(other, "Not a journal.");
            var goodStage = M4FileSnapshot(f.DedicatedStage);
            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
            {
                var ready = cut.VerifyStage(stage);
                ready.Recheck();
                File.Move(stageCanonical, stageAlias);
                M5StageRefuses(ready.Recheck, "noncanonical number");
            }
            Assert(File.Exists(stageAlias) && !File.Exists(stageCanonical), "Recheck may not create a second journal name.");
            var invalidStage = M4FileSnapshot(f.DedicatedStage);
            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
                M5StageRefuses(() => cut.VerifyStage(stage), "noncanonical number");
            Assert(M4SameFiles(f.DedicatedStage, invalidStage), "An alias in a newly verified stage is read-only on refusal.");

            File.Move(stageAlias, stageCanonical);
            string directorySegment = WalJournal.SegmentPath(f.DedicatedStage, 2);
            Directory.CreateDirectory(directorySegment);
            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
                M5StageRefuses(() => cut.VerifyStage(stage), "segment must be a regular file");
            Assert(Directory.Exists(directorySegment) && M4SameFiles(f.DedicatedStage, goodStage),
                "A numeric directory segment must not be silently skipped or altered.");
            Directory.Delete(directorySegment);

            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
                cut.VerifyStage(stage).Recheck();
            Assert(M4SameFiles(f.DedicatedStage, goodStage), "A canonical cut still passes, and unrelated files stay untouched.");

            File.Delete(note);
            File.Delete(other);
            File.Delete(stageCanonical);
            Directory.Delete(stageOps);
            invalidStage = M4FileSnapshot(f.DedicatedStage);
            using (var stage = CheckpointWriter.OpenExistingStoppedWorld(f.DedicatedStage))
                M5StageRefuses(() => cut.VerifyStage(stage), "verified operation directory is required");
            Assert(!Directory.Exists(stageOps) && M4SameFiles(f.DedicatedStage, invalidStage),
                "A missing WAL directory still refuses an incomplete backup; verification does not recreate it.");
        }
        Assert(M4SameFiles(f.Source, sourceBefore), "None of the stage attempts changed the canonical source.");
    }

    private static void M5StageRefuses(Action attempt, string contains)
    {
        try { attempt(); }
        catch (InvalidDataException ex)
        {
            Assert(ex.Message.Contains(contains), "Unexpected transfer refusal: " + ex.Message);
            return;
        }
        throw new Exception("The invalid transfer preparation was accepted.");
    }
}
