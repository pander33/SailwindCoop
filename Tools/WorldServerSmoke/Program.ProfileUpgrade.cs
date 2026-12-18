using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.WorldServer;
using SailwindCoop.Server;

internal static partial class Program
{
    private static void TestPro6ColdRollbackAndReaderFence(string root)
    {
        string world = Path.Combine(root, "profile-fence-live");
        string config = Path.Combine(root, "profile-fence.external.json");
        var cfg = new ServerConfig { WorldId = "pro6-readers", UseRealStarterWorld = false, ConfigFilePath = config, ShareMods = false };
        cfg.Save(config);
        var actor = Guid.NewGuid();
        var legacy = WorldDatabase.CreateDefault(cfg.WorldId);
        legacy.GetOrCreatePlayer(actor, "Legacy", "");
        byte[] sourceTemplate = { 7, 1, 23 };
        string plugin = Path.Combine("plugin_data", "herald", "unknown.file");
        Directory.CreateDirectory(Path.Combine(world, Path.GetDirectoryName(plugin)));
        File.WriteAllText(Path.Combine(world, plugin), "live-plugin-state");
        File.WriteAllText(Path.Combine(world, "custom-map.dat"), "unknown operator file");
        using (var cp = new CheckpointWriter(world))
        {
            cp.EnsureTemplate(sourceTemplate);
            cp.WriteCheckpoint(legacy, Array.Empty<OperationReceiptRecord>());
            cp.WriteCheckpoint(legacy, Array.Empty<OperationReceiptRecord>());
        }

        string P(string leaf) => Path.Combine(world, leaf);
        string[] Completed() => Directory.GetDirectories(root, "profile-fence-live.before-pro6-*")
            .Where(s => File.Exists(Path.Combine(s, "COMPLETE.txt")) && !s.Contains(".partial-")).ToArray();
        // Simulate denied/exclusively locked plugin storage: do not skip it.
        bool failed = false;
        using (File.Open(P(plugin), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { using var denied = new WorldServerHost(world, new NullTransport(), cfg); }
            catch (IOException) { failed = true; }
        }
        Assert(failed && File.Exists(P("template.save")) && !File.Exists(P(CheckpointWriter.Pro6TemplateName)) &&
            Completed().Length == 0, "a partial copy must never mark the world upgraded");
        for (int i = 0; i < 2; i++)
            using (var clean = new WorldServerHost(world, new NullTransport(), cfg))
                clean.SimulateCrashDispose();
        Assert(Completed().Length == 1 && File.Exists(P("template.save")) && !File.Exists(P(CheckpointWriter.Pro6TemplateName)),
            "clean PRO5 restarts leave both the old reader and one cold adoption point intact");
        // Seed an actual old sidecar generation; importing private values now needs a fresh recovery point.
        using (var cp = new CheckpointWriter(world))
        {
            Assert(cp.TryLoadLatestValid(out var old, out var receipts, out var manifest), "old checkpoint readable");
            cp.LoadCheckpointTemplate(manifest);
            old.Sidecars["mission-accept-fence:v1:" + actor.ToString("N")] = BitConverter.GetBytes(18u);
            cp.WriteCheckpoint(old, receipts);
        }
        var previous = File.ReadAllBytes(P("previous.manifest"));
        var current = File.ReadAllBytes(P("current.manifest"));
        File.WriteAllText(P(plugin), "before-cutover");
        foreach (bool cutover in new[] { false, true })
        {
            var cp = new CheckpointWriter(world);
            cp.AcquireWorldLock();
            if (cutover) cp.AfterProfileFenceForTest = () => throw new IOException("injected post-fence crash");
            else cp.AfterProfileBackupForTest = () => throw new IOException("injected pre-fence crash");
            bool stopped = false;
            try { using var recovery = new WorldServerHost(world, new NullTransport(), cfg, cp); }
            catch (IOException e) { stopped = e.Message.StartsWith("injected"); }
            Assert(stopped && File.Exists(P("template.save")) == !cutover &&
                File.Exists(P(CheckpointWriter.Pro6TemplateName)) == cutover &&
                File.ReadAllBytes(P("current.manifest")).SequenceEqual(current) &&
                File.ReadAllBytes(P("previous.manifest")).SequenceEqual(previous),
                "either side of the atomic cutover preserves both actual recovery pointers");
        }
        string[] recoverable = Completed().Where(s => File.ReadAllText(Path.Combine(s, "world", plugin)) == "before-cutover").ToArray();
        Assert(recoverable.Length == 2 && recoverable.All(s =>
            File.ReadAllBytes(Path.Combine(s, "world", "previous.manifest")).SequenceEqual(previous) &&
            File.ReadAllBytes(Path.Combine(s, "world", "current.manifest")).SequenceEqual(current) &&
            File.ReadAllBytes(Path.Combine(s, "world", "template.save")).SequenceEqual(sourceTemplate) &&
            File.ReadAllText(Path.Combine(s, "world", "custom-map.dat")) == "unknown operator file" &&
            File.ReadAllBytes(Path.Combine(s, "external-server.config.json")).SequenceEqual(File.ReadAllBytes(config)) &&
            Directory.Exists(Path.Combine(s, "world", "operations"))), "verified complete stopped-world rollback including plugins and external config");
        int backups = Completed().Length;
        using (var upgraded = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(upgraded.Database.Players[actor].CanonicalAcceptRevision == 18u, "old state resumes through the new template name");
            upgraded.WriteEmbeddedCheckpoint();
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var currentPro6) && currentPro6.VerifiedPro6 &&
                File.Exists(P("previous.manifest")) && !File.Exists(P("template.save")), "old host's strict template prerequisite is absent");
            var log = new System.Collections.Generic.List<string>();
            using (var service = new WorldBackupService(upgraded, _ => { }, log.Add)) service.Request();
            Assert(log.Count == 0, "live-format checkpoint archive should succeed: " + string.Join("; ", log));
            string archive = Directory.GetFiles(P("backups"), "*.zip").Single();
            using (var zip = ZipFile.OpenRead(archive)) Assert(zip.GetEntry(CheckpointWriter.Pro6TemplateName) != null &&
                zip.GetEntry("template.save") == null, "operational backups keep the new reader floor");
            upgraded.Database.Players[actor].CanonicalAcceptRevision = null;
            upgraded.WriteEmbeddedCheckpoint();
            upgraded.SimulateCrashDispose();
        }
        using (var resumed = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(!File.Exists(P("template.save")) && Completed().Length == backups, "fence is sticky after the last private row disappears");
            resumed.SimulateCrashDispose();
        }
    }
}
