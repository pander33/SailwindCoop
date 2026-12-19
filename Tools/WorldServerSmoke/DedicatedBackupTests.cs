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

        // A modified template must not allow publication or pruning of an older backup.
        File.AppendAllText(Path.Combine(world, "template.save"), "synthetic bad template");
        using (var failed = new WorldBackupService(host, _ => { }, errors.Add))
            failed.Request();
        Assert(errors.Count == 1 && errors[0].Contains("checksum mismatch") &&
            Directory.GetFiles(dir).Length == 3 && archives.All(File.Exists) && File.Exists(other),
            "Failed backup must leave previous archives intact and clean up its temporary file");
    }
}
