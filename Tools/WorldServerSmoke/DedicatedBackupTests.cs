using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.Server;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedBackups(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "dedicated-backup");
        string configPath = Path.Combine(world, "server.config.json");
        var cfg = ServerConfig.LoadOrCreateFromFile(configPath, out bool created);
        Assert(created && cfg.PauseWhenEmpty && cfg.BackupIntervalMinutes == 60 &&
            cfg.BackupKeepCount == 24, "New standalone defaults");
        var legacy = ServerConfig.FromJson("{}");
        Assert(!legacy.PauseWhenEmpty && legacy.BackupIntervalMinutes == 0,
            "Do not enable pause or scheduled backups retroactively");
        cfg.BackupIntervalMinutes = 1;
        cfg.BackupKeepCount = 2;
        cfg.UseRealStarterWorld = false;
        cfg.Save(configPath);
        var reloaded = ServerConfig.LoadOrCreateFromFile(configPath, out _);
        Assert(reloaded.BackupIntervalMinutes == 1 && reloaded.BackupKeepCount == 2,
            "Backup settings did not round-trip");

        string dir = Path.Combine(world, "backups");
        Directory.CreateDirectory(dir);
        string other = Path.Combine(dir, "world-20000101-0000.zip");
        using (var zip = ZipFile.Open(other, ZipArchiveMode.Create))
            zip.CreateEntry("current.manifest");
        File.WriteAllText(Path.Combine(world, "unrelated.key"), "test only");
        var errors = new List<string>();
        using var host = new WorldServerHost(world, new NullTransport(), cfg);
        host.Database.Sidecars["test"] = new byte[] { 1, 2, 3 };
        long first = host.Checkpoints.CurrentGeneration;
        using (var backups = new WorldBackupService(host, _ => { }, errors.Add))
        {
            backups.Tick(59999);
            Assert(host.Checkpoints.CurrentGeneration == first, "Backup started too early");
            backups.Tick(60000);
        }
        Assert(host.Checkpoints.CurrentGeneration > first, "Scheduled checkpoint was not saved");
        for (int i = 0; i < 2; i++)
        {
            using var manual = new WorldBackupService(host, _ => { }, errors.Add);
            manual.Request();
        }
        Assert(errors.Count == 0, "Backup errors: " + string.Join("; ", errors));
        string[] archives = Directory.GetFiles(dir, "*.zip").Where(f => f != other).ToArray();
        Assert(File.Exists(other) && archives.Length == 2, "Rotation must only prune owned backups");
        var restoredGenerations = new List<long>();
        foreach (string archive in archives)
        {
            using (var zip = ZipFile.OpenRead(archive))
            {
                Assert(zip.Entries.Count == 7 && zip.Entries.All(e =>
                    e.FullName == "current.manifest" || e.FullName == "template.save" ||
                    e.FullName.StartsWith("generations/", StringComparison.Ordinal)),
                    "Backup must exclude runtime files, other backups, keys and config");
            }
            string restored = Path.Combine(tempRoot, Path.GetFileNameWithoutExtension(archive));
            WorldBackupRestoreCli.Restore(archive, restored);
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(restored, out var db, out _, out var manifest) &&
                db.WorldId == host.Database.WorldId && db.Sidecars["test"].SequenceEqual(new byte[] { 1, 2, 3 }),
                "Unable to restore an archived checkpoint with sidecars");
            restoredGenerations.Add(manifest.Generation);
        }
        Assert(restoredGenerations.Contains(host.Checkpoints.CurrentGeneration), "Newest backup not retained");

        // Keep the accepted archive entry limits fixed on both sides, including exact boundaries.
        foreach (var row in new[] { ("generations/000002/world-state.bin", 128 * 1024 * 1024),
            ("current.manifest", 64 * 1024), (CheckpointWriter.DurableCommandArchiveMarker, 1024) })
        {
            WorldBackupArchiveContract.RequireEntrySize(row.Item1, 1);
            WorldBackupArchiveContract.RequireEntrySize(row.Item1, row.Item2);
            foreach (long invalid in new long[] { 0, (long)row.Item2 + 1 })
            {
                bool refused = false;
                try { WorldBackupArchiveContract.RequireEntrySize(row.Item1, invalid); }
                catch (InvalidDataException e) { refused = e.Message.Contains(row.Item1); }
                Assert(refused, "Expected restore bounds for " + row.Item1 + " size " + invalid);
            }
        }

        // A modified template must not allow publication or pruning of an older backup.
        File.AppendAllText(Path.Combine(world, "template.save"), "synthetic bad template");
        using (var failed = new WorldBackupService(host, _ => { }, errors.Add))
            failed.Request();
        Assert(errors.Count == 1 && errors[0].Contains("checksum mismatch") &&
            Directory.GetFiles(dir).Length == 3 && archives.All(File.Exists) && File.Exists(other),
            "Failed backup must leave previous archives intact and clean up its temporary file");
    }

    private enum BackupDamage { MissingEntry, ModifiedPayload, ManifestOperation }

    private static void TestBackupRotationKeepsVerifiedRecoveryPoints(string tempRoot, BackupDamage damage)
    {
        string world = Path.Combine(tempRoot, "backup-damage-" + damage);
        var cfg = new ServerConfig { UseRealStarterWorld = false, BackupKeepCount = 2 };
        var errors = new List<string>();
        using var host = new WorldServerHost(world, new NullTransport(), cfg);
        string dir = Path.Combine(world, "backups");
        void Backup()
        {
            using var service = new WorldBackupService(host, _ => { }, errors.Add);
            service.Request();
        }
        string[] Archives() => Directory.GetFiles(dir, "world-*.zip");
        Backup();
        string good = Archives().Single();
        Backup();
        string damaged = Archives().Single(f => f != good);
        using (var zip = ZipFile.Open(damaged, ZipArchiveMode.Update))
        {
            if (damage == BackupDamage.ManifestOperation)
            {
                var pointer = zip.GetEntry("current.manifest");
                var generation = zip.Entries.Single(e => e.FullName.EndsWith("/manifest.json", StringComparison.Ordinal));
                GenerationManifest manifest;
                using (var reader = new StreamReader(pointer.Open()))
                    manifest = GenerationManifest.FromJson(reader.ReadToEnd());
                manifest.LastOperationId++;
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(manifest.ToJson());
                foreach (var entry in new[] { pointer, generation })
                {
                    string name = entry.FullName;
                    entry.Delete();
                    using var replacement = zip.CreateEntry(name).Open();
                    replacement.Write(bytes);
                }
            }
            else
            {
                var entry = zip.Entries.Single(e => e.FullName.EndsWith("/profiles.bin", StringComparison.Ordinal));
                string name = entry.FullName;
                byte[] data;
                using (var source = entry.Open())
                using (var buffer = new MemoryStream()) { source.CopyTo(buffer); data = buffer.ToArray(); }
                entry.Delete();
                if (damage == BackupDamage.ModifiedPayload)
                {
                    data[data.Length - 1] ^= 0x80;
                    using var replacement = zip.CreateEntry(name).Open();
                    replacement.Write(data, 0, data.Length);
                }
            }
        }
        File.SetLastWriteTimeUtc(good, new DateTime(2001, 1, 1));
        File.SetLastWriteTimeUtc(damaged, DateTime.UtcNow);
        Backup();
        string newest = Archives().Single(f => f != good && f != damaged);
        Assert(errors.Count > 0 && File.Exists(good), "damaged archive displaced or silently threatened the previous recoverable checkpoint");
        foreach (var valid in new[] { good, newest })
        {
            string destination = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
            Assert(ServerCliOptions.TryParse(new[] { "--restore-backup", valid, "--world", destination }, out var opts, out _) &&
                WorldBackupRestoreCli.Run(opts) == 0, "a retained recovery point could not be restored");
        }
        // A subsequent healthy backup can rotate the oldest good point once two
        // newer recoverable points exist. Never count the corrupt ZIP toward keep.
        File.SetLastWriteTimeUtc(damaged, DateTime.UtcNow.AddMinutes(1));
        Backup();
        var recoverable = Archives().Where(f => f != damaged).ToArray();
        Assert(recoverable.Length == 2 && recoverable.Contains(newest) && !File.Exists(good),
            "rotation must retire a surplus good point only after two replacements are verified");
    }

    // Explicit, disk-heavy test: the writer must preserve a cold-restorable ZIP when an
    // ordinary checkpoint crosses the transfer cap. Run --backup-size-boundary-only.
    private static void SeedAtomicBackupWorld(string world, ServerConfig cfg)
    {
        var seed = WorldDatabase.CreateDefault(cfg.WorldId);
        var features = DurableWorldFeatures.ScopedAuthorityV1 | DurableWorldFeatures.AtomicIntentV1;
        seed.InitializeDurableCommandWorld(features);
        using var writer = new CheckpointWriter(world);
        writer.AcquireWorldLock();
        writer.CreateFreshDurableCommandLayout(features);
        writer.WriteCheckpoint(seed, Array.Empty<OperationReceiptRecord>());
    }

    private static void TestDedicatedBackupSizeBoundary(string root, bool atomic)
    {
        const int cap = 128 * 1024 * 1024, count = 1280;
        string world = Path.Combine(root, atomic ? "large-atomic-world" : "large-dedicated-world"), dir = Path.Combine(world, "backups");
        string target = world + "-cold-restore", archive;
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false,
            BackupKeepCount = 1, RequireScopedAuthorityV1 = atomic };
        Guid originalLineage = Guid.Empty;
        if (atomic) SeedAtomicBackupWorld(world, cfg);
        long lastGood;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: !atomic))
        {
            if (atomic) originalLineage = AtomicIntentWal.ReadLineage(host.Database);
            // Reserve enough non-sidecar data to keep each of the 8 values below the 16 MiB per-sidecar bound.
            for (uint i = 1; i <= count; i++)
                host.Database.Items[i + 10000000] = new ItemRecord { ItemId = i + 10000000, PrefabIndex = 8, Placement = ItemPlacementKind.WorldShore };
            string Key(int i) => "test:backup-bound:" + i;
            for (int i = 0; i < 8; i++) host.Database.Sidecars[Key(i)] = Array.Empty<byte>();
            host.ExecuteAdminCommand("save");
            string Wst() => Path.Combine(world, "generations", host.Checkpoints.CurrentGeneration.ToString("D6",
                System.Globalization.CultureInfo.InvariantCulture), "world-state.bin");
            int payloadBytes = cap - checked((int)new FileInfo(Wst()).Length);
            var share = new byte[payloadBytes / 8];
            for (int i = 0; i < 7; i++) host.Database.Sidecars[Key(i)] = share;
            host.Database.Sidecars[Key(7)] = new byte[payloadBytes - 7 * share.Length];

            var errors = new List<string>();
            using (var good = new WorldBackupService(host, Console.WriteLine, errors.Add)) good.Request();
            Assert(errors.Count == 0 && new FileInfo(Wst()).Length == cap, "Exactly 128 MiB: " + string.Join("; ", errors));
            lastGood = host.Checkpoints.CurrentGeneration;
            archive = Directory.GetFiles(dir, "*.zip").Single();
            byte[] fingerprint;
            using (var original = File.OpenRead(archive)) fingerprint = System.Security.Cryptography.SHA256.HashData(original);
            var last = host.Database.Sidecars[Key(7)];
            var extra = new byte[last.Length + 1];
            extra[extra.Length - 1] = 123;
            host.Database.Sidecars[Key(7)] = extra;
            using (var bad = new WorldBackupService(host, Console.WriteLine, errors.Add)) bad.Request();
            Assert(errors.Count == 1 && errors[0].Contains("world-state.bin has " + (cap + 1) + " bytes") &&
                errors[0].Contains(cap.ToString()), "Unsupported input not diagnosed: " + string.Join("; ", errors));
            Assert(host.Checkpoints.CurrentGeneration == lastGood + 1 && new FileInfo(Wst()).Length == (long)cap + 1 &&
                CheckpointWriter.TryLoadActivatedCurrentReadOnly(world, out var current, out _, out _) &&
                current.Items.Count == count && current.Sidecars[Key(7)].Last() == 123, "Refusal must not invalidate the ordinary checkpoint");
            Assert(Directory.GetFiles(dir).SequenceEqual(new[] { archive }), "Rejection rotated the last ZIP or left a staged file");
            using (var retained = File.OpenRead(archive))
                Assert(System.Security.Cryptography.SHA256.HashData(retained).SequenceEqual(fingerprint), "Recovery point changed");
            Console.WriteLine("Oversize rejection: " + errors.Single() + "; retained ZIP byte-identical.");
        }
        Assert(ServerCliOptions.TryParse(new[] { "--restore-backup", archive, "--world", target }, out var opts, out _) &&
            WorldBackupRestoreCli.Run(opts) == 0, "Restoring the retained 128 MiB checkpoint through the operator CLI");
        Assert(CheckpointWriter.TryLoadActivatedCurrentReadOnly(target, out var restored, out _, out var manifest) &&
            restored.WorldId == cfg.WorldId && restored.Items.Count == count &&
            restored.Items.ContainsKey(10000000 + count) && restored.Sidecars["test:backup-bound:7"].Last() == 0,
            "Cold restore lost or silently used the wrong checkpoint");
        if (atomic)
        {
            Guid child = AtomicIntentWal.ReadLineage(restored);
            Assert(child != originalLineage && AtomicIntentWal.TryReadParent(restored, child, out var parent) &&
                parent.ParentLineage == originalLineage && parent.Generation == lastGood,
                "historical fork must retain the exact parent provenance at the archive cap");
        }
        else Assert(manifest.Generation == lastGood, "ordinary restore retains its generation");
        using var reopened = new WorldServerHost(target, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: !atomic);
        Assert(reopened.Database.Items.Count == count && reopened.Database.Sidecars["test:backup-bound:7"].Last() == 0,
            "cold open of restored checkpoint");
    }

    private static void TestAtomicBackupForkCapacity(string root, bool parentDepth)
    {
        // The source is valid and can keep playing at the limit. A portable historical
        // restore would need one more sidecar or generation in its lineage ancestry.
        string world = Path.Combine(root, parentDepth ? "fork-depth" : "fork-sidecars");
        string dir = Path.Combine(world, "backups"), archive;
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false,
            BackupKeepCount = 1, RequireScopedAuthorityV1 = true };
        SeedAtomicBackupWorld(world, cfg);
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            void AdvanceLineage()
            {
                var db = host.Database;
                var fork = AtomicIntentWal.ForkVerifiedHistoricalSnapshot(db, host.Checkpoints.CurrentGeneration, db.LastOperationId);
                db.Sidecars.Clear();
                foreach (var kv in fork.Sidecars) db.Sidecars.Add(kv.Key, kv.Value);
            }

            if (parentDepth)
            {
                // A root plus 63 children has room for one more historical restore.
                for (int i = 0; i < 63; i++) AdvanceLineage();
            }
            else
            {
                host.ExecuteAdminCommand("save");
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out _), "initial materialized cut");
                int add = CheckpointWriter.MaxSidecarEntries - 1 - saved.Sidecars.Count;
                for (int i = 0; i < add; i++) host.Database.Sidecars.Add("test:fork:" + i, new byte[] { 1 });
            }

            var errors = new List<string>();
            // A post-save plugin mutation belongs to the next cut, not the ZIP.
            using (host.Events.Subscribe<CheckpointWrittenEvent>(_ =>
            {
                if (!parentDepth) host.Database.Sidecars.Add("test:one-more", new byte[] { 2 });
            }))
            using (var good = new WorldBackupService(host, Console.WriteLine, errors.Add)) good.Request();
            Assert(errors.Count == 0, "last viable archive: " + string.Join("; ", errors));
            archive = Directory.GetFiles(dir, "*.zip").Single();
            byte[] fingerprint;
            using (var f = File.OpenRead(archive)) fingerprint = System.Security.Cryptography.SHA256.HashData(f);
            if (parentDepth) AdvanceLineage();
            long generation = host.Checkpoints.CurrentGeneration;
            using (host.Events.Subscribe<CheckpointWrittenEvent>(_ => host.Database.Sidecars.Remove("test:one-more")))
            using (var bad = new WorldBackupService(host, Console.WriteLine, errors.Add)) bad.Request();
            Assert(host.Checkpoints.CurrentGeneration == generation + 1 &&
                CheckpointWriter.TryLoadLatestValidReadOnly(world, out var newest, out _, out _) &&
                (parentDepth || newest.Sidecars.Count == CheckpointWriter.MaxSidecarEntries &&
                    !host.Database.Sidecars.ContainsKey("test:one-more")),
                "ordinary local cut remains valid; the preflight sees the persisted cut, not live sidecars");
            Assert(errors.Count == 1 && errors.Single().Contains(parentDepth ? "lineage" : "sidecar") &&
                Directory.GetFiles(dir).SequenceEqual(new[] { archive }),
                "cannot restore another historical fork; must not rotate: " + string.Join("; ", errors));
            using (var f = File.OpenRead(archive))
                Assert(System.Security.Cryptography.SHA256.HashData(f).SequenceEqual(fingerprint), "last recovery point changed");
            Console.WriteLine(errors.Single());
        }
        var result = WorldBackupRestoreCli.Restore(archive, world + "-cold");
        Assert(result.WorldId == cfg.WorldId, "last viable archive still restores with its historical provenance");
    }
}
