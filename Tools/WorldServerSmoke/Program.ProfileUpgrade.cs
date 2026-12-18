using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.WorldServer;
using SailwindCoop.Server;
using SailwindCoop.Net;
using UnityEngine;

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
        File.WriteAllText(Path.Combine(world, "server.config.json"), "{\"admin\":\"test-only\"}");
        File.Copy(config, config + ".bak");
        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode privateDir = privateFile | UnixFileMode.UserExecute;
        const UnixFileMode executable = privateDir | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(world, executable);
            File.SetUnixFileMode(Path.GetDirectoryName(Path.Combine(world, plugin)), privateDir);
            File.SetUnixFileMode(Path.Combine(world, "custom-map.dat"), executable);
            File.SetUnixFileMode(Path.Combine(world, "server.config.json"), privateFile);
            File.SetUnixFileMode(config, privateFile);
            File.SetUnixFileMode(config + ".bak", privateFile);
        }
        using (var cp = new CheckpointWriter(world))
        {
            cp.EnsureTemplate(sourceTemplate);
            cp.WriteCheckpoint(legacy, Array.Empty<OperationReceiptRecord>());
            cp.WriteCheckpoint(legacy, Array.Empty<OperationReceiptRecord>());
        }

        string P(string leaf) => Path.Combine(world, leaf);
        string[] Completed() => Directory.GetDirectories(root, "profile-fence-live.before-pro6-*")
            .Where(s => File.Exists(Path.Combine(s, "COMPLETE.txt")) && !s.Contains(".partial")).ToArray();
        // Simulate denied/exclusively locked plugin storage: do not skip it.
        bool failed = false;
        using (File.Open(P(plugin), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { using var denied = new WorldServerHost(world, new NullTransport(), cfg); }
            catch (IOException) { failed = true; }
        }
        Assert(failed && File.Exists(P("template.save")) && !File.Exists(P(CheckpointWriter.Pro6TemplateName)) &&
            Completed().Length == 0 && Directory.GetDirectories(root, "profile-fence-live.before-pro6-*.partial").Length == 0,
            "a copy error must leave neither a completed image nor accumulated staging data");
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
        Directory.CreateDirectory(P("logs"));
        foreach (bool cutover in new[] { false, false, false, true })
        {
            // The Dedicated CLI rotates this on every retry. A failed
            // cutover must not create another copy for log-only changes.
            File.WriteAllText(P(Path.Combine("logs", "server.prev.log")), Guid.NewGuid().ToString());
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
        Assert(recoverable.Length == 1 && recoverable.All(s =>
            File.ReadAllBytes(Path.Combine(s, "world", "previous.manifest")).SequenceEqual(previous) &&
            File.ReadAllBytes(Path.Combine(s, "world", "current.manifest")).SequenceEqual(current) &&
            File.ReadAllBytes(Path.Combine(s, "world", "template.save")).SequenceEqual(sourceTemplate) &&
            File.ReadAllText(Path.Combine(s, "world", "custom-map.dat")) == "unknown operator file" &&
            File.ReadAllBytes(Path.Combine(s, "external-server.config.json")).SequenceEqual(File.ReadAllBytes(config)) &&
            Directory.Exists(Path.Combine(s, "world", "operations"))), "identical retries reuse the exact stopped-world rollback image");
        Assert(Completed().Length == 2 && Directory.GetDirectories(root, "profile-fence-live.before-pro6-*.partial").Length == 0,
            "there is one adoption and one cutover image, with no dangling staging");
        if (OperatingSystem.IsLinux())
        {
            string image = recoverable.Single();
            string restored = Path.Combine(image, "world");
            Assert(File.GetUnixFileMode(image) == privateDir && File.GetUnixFileMode(restored) == executable &&
                File.GetUnixFileMode(Path.GetDirectoryName(Path.Combine(restored, plugin))) == privateDir &&
                File.GetUnixFileMode(Path.Combine(restored, "custom-map.dat")) == executable &&
                File.GetUnixFileMode(Path.Combine(restored, "server.config.json")) == privateFile &&
                File.GetUnixFileMode(Path.Combine(image, "external-server.config.json")) == privateFile &&
                File.GetUnixFileMode(Path.Combine(image, "external-server.config.json.bak")) == privateFile,
                "whole-world, executable and both external config modes survive the backup");
        }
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

    private static void TestPro6OfflineWalOnly(string root)
    {
        string world = Path.Combine(root, "profile-wal-offline");
        var cfg = new ServerConfig { WorldId = "profile-wal-offline", ShareMods = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        Guid actor = Guid.NewGuid(), target = Guid.NewGuid();
        ulong accepted;
        uint[] cargo;
        using (var running = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var profile = running.Database.GetOrCreatePlayer(actor, "Captain", "");
            running.Database.GetOrCreatePlayer(target, "Other", "");
            running.WriteEmbeddedCheckpoint();
            var receipt = running.Economy.AcceptCanonicalMission(actor, new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), WorldEpoch = running.Database.WorldEpoch, CrewId = profile.CrewId,
                JournalRevision = running.Database.DomainRevision, DockRotation = Quaternion.identity,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = 1, GoodPrefabIndex = 6, GoodCount = 1, TotalPrice = 120 }
            }, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out cargo);
            Assert(receipt.Status == (byte)OperationReceiptStatus.Applied && cargo.Length == 1, "first mission was journaled");
            accepted = receipt.OperationId;
            running.SimulateCrashDispose();
        }
        string segment = WalJournal.SegmentPath(world, 1);
        byte[] intact = File.ReadAllBytes(segment);
        byte[] raw = intact.Concat(BitConverter.GetBytes(WalJournal.Magic).Take(3)).ToArray();
        File.WriteAllBytes(segment, raw);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var saved, out _, out var before) &&
            !before.VerifiedPro6 && !saved.Players[actor].CanonicalAcceptRevision.HasValue &&
            accepted > before.LastOperationId, "first private mission exists only beyond the PRO5 checkpoint");

        string[] Images() => Directory.GetDirectories(root, "profile-wal-offline.before-pro6-*");
        int originalImages = Images().Length;
        string originalPointer = File.ReadAllText(Path.Combine(world, "current.manifest"));
        var inspected = WorldServerHost.InspectWorldOfflineObject(world, cfg, "");
        Assert(inspected.TryGetValue("valid", out var valid) && valid is true && Images().Length == originalImages &&
            File.ReadAllBytes(segment).SequenceEqual(raw) && File.Exists(Path.Combine(world, "template.save")) &&
            File.ReadAllText(Path.Combine(world, "current.manifest")) == originalPointer,
            "read-only inspection neither repairs the journal nor writes a backup or fence");

        int result = WorldServerHost.RunOfflineResetPlayer(world, cfg, target.ToString(), out _, out string error);
        Assert(result == 0, "offline reset can checkpoint after replay: " + error);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var updated, out _, out var after) &&
            after.VerifiedPro6 && !updated.Players.ContainsKey(target) && updated.Players[actor].CanonicalAcceptRevision.HasValue &&
            updated.Items.ContainsKey(cargo.Single()) && File.Exists(Path.Combine(world, CheckpointWriter.Pro6TemplateName)),
            "offline action saves its own result without losing the first actor's freight");
        string rollback = Images().Single(d => File.Exists(Path.Combine(d, "world", "operations", "000001.journal")) &&
            File.ReadAllBytes(Path.Combine(d, "world", "operations", "000001.journal")).SequenceEqual(raw));
        var committed = WalJournal.ScanReadOnlyForTransfer(world, 0);
        Assert(File.ReadAllText(Path.Combine(rollback, "COMPLETE.txt")).Contains("validated through OpId: " + accepted + ".") &&
            File.ReadAllBytes(segment).Take(intact.Length).SequenceEqual(intact) && committed.Count > 1 &&
            committed.Any(r => r.OperationId == accepted && r.OpKind == (ushort)WalOpKind.MissionAccept),
            "backup includes the exact pre-repair WAL; live replay preserves every committed byte and appends the reset");
    }

    private static void TestPro6ReplayFailureHasNoCutover(string root)
    {
        string world = Path.Combine(root, "profile-failed-replay");
        var cfg = new ServerConfig { WorldId = "profile-failed-replay", ShareMods = false };
        var actor = Guid.NewGuid();
        var legacy = WorldDatabase.CreateDefault(cfg.WorldId);
        legacy.GetOrCreatePlayer(actor, "Legacy", "");
        legacy.Sidecars["mission-accept-fence:v1:" + actor.ToString("N")] = BitConverter.GetBytes(18u);
        using (var cp = new CheckpointWriter(world))
        {
            cp.EnsureTemplate();
            cp.WriteCheckpoint(legacy, Array.Empty<OperationReceiptRecord>());
        }
        using (var journal = new WalJournal(world))
        {
            journal.OpenAndScan(0, out _);
            // CRC-valid but incomplete crew facts. Unlike a torn trailing frame,
            // this may not be repaired or ignored as successful startup replay.
            journal.Append(new WalRecord { OpKind = (ushort)WalOpKind.CrewMutation, Facts = new byte[] { 255 } });
        }
        string segment = WalJournal.SegmentPath(world, 1);
        byte[] raw = File.ReadAllBytes(segment).Concat(BitConverter.GetBytes(WalJournal.Magic).Take(3)).ToArray();
        File.WriteAllBytes(segment, raw);
        byte[] pointer = File.ReadAllBytes(Path.Combine(world, "current.manifest"));

        for (int i = 0; i < 3; i++)
        {
            bool refused = false;
            try { using var host = new WorldServerHost(world, new NullTransport(), cfg); }
            catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException) { refused = true; }
            Assert(refused && File.Exists(Path.Combine(world, "template.save")) &&
                !File.Exists(Path.Combine(world, CheckpointWriter.Pro6TemplateName)) &&
                File.ReadAllBytes(segment).SequenceEqual(raw) &&
                File.ReadAllBytes(Path.Combine(world, "current.manifest")).SequenceEqual(pointer) &&
                Directory.GetDirectories(root, "profile-failed-replay.before-pro6-*").Length == 0,
                "semantically invalid WAL does not get COMPLETE, tail repair, a fence, or repeated copies");
        }

        // Model the operator restoring a known-good journal. The failed
        // attempts must not cause a stale image to be treated as replayable.
        File.WriteAllBytes(segment, Array.Empty<byte>());
        using var repaired = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(File.Exists(Path.Combine(world, CheckpointWriter.Pro6TemplateName)) &&
            repaired.Database.Players[actor].CanonicalAcceptRevision == 18u &&
            new FileInfo(Path.Combine(repaired.Checkpoints.StoppedProfileBackup, "world", "operations", "000001.journal")).Length == 0,
            "recovered startup creates a new, replay-verified rollback point");
    }
}
