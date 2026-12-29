using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.Server;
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

    // Explicit, disk-heavy test: the writer must preserve a cold-restorable ZIP when an
    // ordinary checkpoint crosses the transfer cap. Run --backup-size-boundary-only.
    private static void TestDedicatedBackupSizeBoundary(string root)
    {
        const int cap = 128 * 1024 * 1024, count = 1280;
        string world = Path.Combine(root, "large-backup-world"), dir = Path.Combine(world, "backups");
        string target = Path.Combine(root, "cold-restore"), archive;
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, BackupKeepCount = 1 };
        long lastGood;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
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
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(target, out var restored, out _, out var manifest) &&
            manifest.Generation == lastGood && restored.WorldId == cfg.WorldId && restored.Items.Count == count &&
            restored.Items.ContainsKey(10000000 + count) && restored.Sidecars["test:backup-bound:7"].Last() == 0,
            "Cold restore lost or silently used the wrong checkpoint");
    }
}
