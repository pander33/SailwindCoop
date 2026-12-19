using System;
using System.Collections.Generic;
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
        string logs = P("logs");
        string[] volatileLogs = { Path.Combine(logs, "server.log"), Path.Combine(logs, "server.prev.log"),
            Path.Combine(logs, "server.status.json") };
        Directory.CreateDirectory(logs);
        foreach (var file in volatileLogs) File.WriteAllText(file, "runtime file");
        File.WriteAllText(Path.Combine(logs, "server.log.notes"), "operator notes");
        string nested = P(Path.Combine("plugin_data", "herald", "backups"));
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "records.json"), "plugin retention data");
        string pluginLogs = P(Path.Combine("plugin_data", "herald", "logs"));
        Directory.CreateDirectory(pluginLogs);
        File.WriteAllText(Path.Combine(pluginLogs, "server.log"), "plugin's own record");
        string archiveStorage = P("backups");
        if (OperatingSystem.IsLinux())
        {
            archiveStorage = Path.Combine(root, "profile-fence-external-archives");
            Directory.CreateDirectory(archiveStorage);
            Directory.CreateSymbolicLink(P("backups"), archiveStorage);
        }
        else Directory.CreateDirectory(archiveStorage);
        string operatorArchive = Path.Combine(archiveStorage, "world.zip.tmp");
        File.WriteAllText(operatorArchive, "an older operational ZIP being written");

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
        {
            using var logHandle = File.Open(volatileLogs[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var zipHandle = File.Open(operatorArchive, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var clean = new WorldServerHost(world, new NullTransport(), cfg);
            clean.SimulateCrashDispose();
        }
        Assert(File.Exists(operatorArchive) && volatileLogs.All(File.Exists), "never remove the original archives or logs");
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
        foreach (bool cutover in new[] { false, false, false, true })
        {
            // Both the Dedicated logger and the live backup worker can hold
            // these paths, rotate them, and add new ZIPs between attempts.
            foreach (var file in volatileLogs) File.WriteAllText(file, Guid.NewGuid().ToString());
            File.WriteAllText(operatorArchive, Guid.NewGuid().ToString());
            using var statusHandle = File.Open(volatileLogs[2], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var zipHandle = File.Open(operatorArchive, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var stablePlugin = File.Open(P(plugin), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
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
        Assert(Completed().Length == 2 && Directory.GetDirectories(root, "profile-fence-live.before-pro6-*.partial").Length == 0 &&
            Completed().All(path =>
            {
                string saved = Path.Combine(path, "world");
                return !Directory.Exists(Path.Combine(saved, "backups")) &&
                    !volatileLogs.Any(file => File.Exists(Path.Combine(saved, "logs", Path.GetFileName(file)))) &&
                    File.ReadAllText(Path.Combine(saved, "logs", "server.log.notes")) == "operator notes" &&
                    File.ReadAllText(Path.Combine(saved, "plugin_data", "herald", "backups", "records.json")) == "plugin retention data" &&
                    File.ReadAllText(Path.Combine(saved, "plugin_data", "herald", "logs", "server.log")) == "plugin's own record";
            }),
            "exact artifacts are skipped for both copies and retry; similar durable files survive");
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
        if (OperatingSystem.IsLinux())
        {
            // The ZIP writer has its own policy and must not write through links.
            // Move this disposable test link aside, not its archive target.
            Directory.Move(P("backups"), Path.Combine(root, "profile-fence-verified-archive-link"));
        }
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

    private static void TestPro6PreservesExplicitSkippedConfig(string root)
    {
        string world = Path.Combine(root, "profile-explicit-config");
        string config = Path.Combine(world, "backups", "server.custom.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config));
        var cfg = new ServerConfig { WorldId = "profile-explicit-config", ShareMods = false, ConfigFilePath = config };
        cfg.Save(config);
        File.Copy(config, config + ".bak");
        File.WriteAllText(Path.Combine(world, "backups", "archive.dat"), "not a restore dependency");
        using var host = new WorldServerHost(world, new NullTransport(), cfg);
        string backup = host.Checkpoints.StoppedProfileBackup;
        Assert(!Directory.Exists(Path.Combine(backup, "world", "backups")) &&
            File.ReadAllBytes(Path.Combine(backup, "external-server.config.json")).SequenceEqual(File.ReadAllBytes(config)) &&
            File.ReadAllBytes(Path.Combine(backup, "external-server.config.json.bak")).SequenceEqual(File.ReadAllBytes(config + ".bak")),
            "capture the actual selected configuration even inside an excluded runtime directory");
    }

    private static void TestPro6PanelRpcRotation(string root, bool nestedConfig)
    {
        string name = nestedConfig ? "profile-panel-nested" : "profile-panel-root";
        string world = Path.Combine(root, name);
        string configParent = nestedConfig ? Path.Combine(world, "operator") : world;
        string config = Path.Combine(configParent, "server.config.json");
        string mailbox = Path.Combine(configParent, "logs", "panel-rpc");
        string keepPlugin = Path.Combine(world, "plugin_data", "sample", "logs", "panel-rpc", Guid.NewGuid().ToString("N") + ".req.json");
        Directory.CreateDirectory(Path.GetDirectoryName(keepPlugin));
        File.WriteAllText(keepPlugin, "this is a plugin-owned file, not panel traffic");
        Directory.CreateDirectory(configParent);
        var cfg = new ServerConfig { WorldId = name, ConfigFilePath = config, ShareMods = false };
        cfg.Save(config);
        File.Copy(config, config + ".bak");
        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode privateDir = privateFile | UnixFileMode.UserExecute;
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(config, privateFile);
            File.SetUnixFileMode(config + ".bak", privateFile);
        }

        string otherMailbox = Path.Combine(world, "logs", "panel-rpc", Guid.NewGuid().ToString("N") + ".tmp");
        if (nestedConfig)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(otherMailbox));
            File.WriteAllText(otherMailbox, "not the mailbox for the selected nested configuration");
        }

        Guid actor = Guid.NewGuid();
        var legacy = WorldDatabase.CreateDefault(name);
        legacy.GetOrCreatePlayer(actor, "Pilot", "");
        var item = new ItemRecord { ItemId = legacy.AllocateItemId(), PrefabIndex = 6, MissionIndex = -1,
            Placement = ItemPlacementKind.WorldShore, LocalPos = new Vector3(12, 1, 15), AccessMode = ItemAccessMode.Public };
        legacy.Items.Add(item.ItemId, item);
        using (var cp = new CheckpointWriter(world))
        {
            cp.EnsureTemplate();
            cp.WriteCheckpoint(legacy, Array.Empty<OperationReceiptRecord>());
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            host.SimulateCrashDispose();
        using (var cp = new CheckpointWriter(world))
        {
            Assert(cp.TryLoadLatestValid(out var old, out var receipts, out var manifest), "panel fixture has a PRO5 baseline");
            cp.LoadCheckpointTemplate(manifest);
            old.Sidecars["mission-accept-fence:v1:" + actor.ToString("N")] = BitConverter.GetBytes(22u);
            cp.WriteCheckpoint(old, receipts);
        }

        string[] Images() => Directory.GetDirectories(root, name + ".before-pro6-*")
            .Where(s => File.Exists(Path.Combine(s, "COMPLETE.txt"))).ToArray();
        void FailBeforeFence(int expected)
        {
            using var cp = new CheckpointWriter(world);
            cp.AcquireWorldLock();
            cp.AfterProfileBackupForTest = () => throw new IOException("injected before panel cutover");
            bool stopped = false;
            try { using var host = new WorldServerHost(world, new NullTransport(), cfg, cp); }
            catch (IOException e) when (e.Message == "injected before panel cutover") { stopped = true; }
            Assert(stopped && Images().Length == expected && File.Exists(Path.Combine(world, "template.save")),
                "panel mailbox appearance or rotation must not consume another verified cutover slot");
        }

        Dictionary<string, object> InvokePanel(string mode, string fingerprint, out string responsePath)
        {
            string id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(mailbox);
            var request = new Dictionary<string, object>
            {
                ["version"] = 1, ["entity"] = "item", ["mode"] = mode, ["action"] = "move", ["id"] = item.ItemId.ToString(),
                ["target"] = new Dictionary<string, object> { ["kind"] = "port_pier", ["portId"] = 0 },
                ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = fingerprint,
            };
            File.WriteAllText(Path.Combine(mailbox, id + ".req.json"), SimpleJson.SerializeObject(request, false));
            int exit = PanelFileRpcHost.RunOfflineRpc(config, world, id);
            responsePath = Path.Combine(mailbox, id + ".res.json");
            Assert(exit == 0 && File.Exists(responsePath), "use the real offline RPC file transport");
            return SimpleJson.ParseObject(File.ReadAllText(responsePath));
        }

        FailBeforeFence(2);
        Assert(!Directory.Exists(mailbox), "first cutover snapshot predates the mailbox");
        string first = Images().Single(path => path.EndsWith("-cutover-1", StringComparison.Ordinal));
        var absentSnapshot = File.ReadAllBytes(Path.Combine(first, "COMPLETE.txt"));
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var preview = InvokePanel("preview", "", out var response);
            Assert(!string.IsNullOrEmpty(SimpleJson.GetString(preview, "fingerprint", "")), "offline item move preview succeeded");
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(mailbox, privateDir);
            string temp = Path.Combine(mailbox, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temp, "unfinished panel response");
            string status = Path.Combine(configParent, "logs", "server.status.json");
            File.WriteAllText(status, Guid.NewGuid().ToString("N"));
            using var diagnostics = File.Open(status, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using (var pending = File.Open(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var answer = File.Open(response, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                FailBeforeFence(2);
            File.Delete(temp);
            File.Delete(response);
        }
        Assert(File.ReadAllBytes(Path.Combine(first, "COMPLETE.txt")).SequenceEqual(absentSnapshot),
            "retries neither replace nor rewrite the older verified inventory");

        // A genuine operator change needs a fresh image; a non-GUID request,
        // a GUID in another format and a similar but longer extension all survive.
        string[] custom =
        {
            "manual.req.json",
            Guid.NewGuid().ToString("D") + ".res.json",
            Guid.NewGuid().ToString("N") + ".tmp.keep",
        };
        foreach (string file in custom) File.WriteAllText(Path.Combine(mailbox, file), file);
        Directory.CreateDirectory(Path.Combine(mailbox, "operator-empty-folder"));
        string rpcShapedDirectory = Path.Combine(mailbox, Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(rpcShapedDirectory);
        string durableChild = Path.Combine(rpcShapedDirectory, "operator-note.txt");
        File.WriteAllText(durableChild, "operator state in a directory, not an RPC file");
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Path.Combine(mailbox, custom[0]), privateFile);
            File.CreateSymbolicLink(Path.Combine(mailbox, Guid.NewGuid().ToString("N") + ".req.json"), keepPlugin);
        }
        string activeTemp = Path.Combine(mailbox, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(activeTemp, "write in progress");
        using (var pending = File.Open(activeTemp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            FailBeforeFence(3);
        string second = Images().Single(path => path.EndsWith("-cutover-2", StringComparison.Ordinal));
        string image = Path.Combine(second, "world");
        string Restored(string path) => Path.Combine(image, Path.GetRelativePath(world, path));
        string restoredMailbox = Restored(mailbox);
        Assert(!File.Exists(Restored(Path.Combine(configParent, "logs", "server.status.json"))) &&
            Directory.GetFiles(restoredMailbox).Select(Path.GetFileName).OrderBy(x => x)
                .SequenceEqual(custom.OrderBy(x => x)) &&
            Directory.Exists(Path.Combine(restoredMailbox, "operator-empty-folder")) &&
            File.ReadAllText(Restored(durableChild)) == File.ReadAllText(durableChild) &&
            File.ReadAllBytes(Restored(config)).SequenceEqual(File.ReadAllBytes(config)) &&
            File.ReadAllBytes(Restored(config + ".bak")).SequenceEqual(File.ReadAllBytes(config + ".bak")) &&
            File.ReadAllText(Restored(keepPlugin)) == File.ReadAllText(keepPlugin) &&
            (!nestedConfig || File.ReadAllText(Restored(otherMailbox)) == File.ReadAllText(otherMailbox)),
            "new image keeps only operator RPC lookalikes, exact selected config and unrelated plugin paths");
        if (OperatingSystem.IsLinux())
        {
            Assert(File.GetUnixFileMode(restoredMailbox) == privateDir &&
                File.GetUnixFileMode(Restored(config)) == privateFile &&
                File.GetUnixFileMode(Restored(config + ".bak")) == privateFile &&
                File.GetUnixFileMode(Path.Combine(restoredMailbox, custom[0])) == privateFile,
                "durable files and retained runtime directories keep restrictive modes");
            File.SetUnixFileMode(mailbox, privateDir | UnixFileMode.GroupExecute);
            bool recognizedModeChange = false;
            try { using var refused = new WorldServerHost(world, new NullTransport(), cfg); }
            catch (IOException e) when (e.Message.Contains("retry limit")) { recognizedModeChange = true; }
            Assert(recognizedModeChange && Images().Length == 3, "a chmod on a retained directory changes the exact cut");
            File.SetUnixFileMode(mailbox, privateDir);
        }

        // A directory shaped like an RPC filename changes the durable cut.
        string originalNote = File.ReadAllText(durableChild);
        File.WriteAllText(durableChild, "new operator state");
        bool recognizedDirectoryChange = false;
        try { using var refused = new WorldServerHost(world, new NullTransport(), cfg); }
        catch (IOException e) when (e.Message.Contains("retry limit")) { recognizedDirectoryChange = true; }
        Assert(recognizedDirectoryChange && Images().Length == 3, "RPC-shaped directories participate in the exact retry digest");
        File.WriteAllText(durableChild, originalNote);

        var finalPreview = InvokePanel("preview", "", out _);
        var result = InvokePanel("apply", SimpleJson.GetString(finalPreview, "fingerprint", ""), out _);
        Assert(SimpleJson.GetBool(result, "applied", false) && Images().Length == 3 &&
            File.Exists(Path.Combine(world, CheckpointWriter.Pro6TemplateName)) &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var saved, out _, out var current) && current.VerifiedPro6 &&
            saved.Players[actor].CanonicalAcceptRevision == 22u && saved.Items[item.ItemId].ItemRevision > item.ItemRevision,
            "actual writable panel operation reuses its exact backup and migrates the checkpoint");
    }

    private static void TestPro6RpcLookingFileIsConfiguration(string root)
    {
        foreach (bool external in new[] { false, true })
        {
            string name = external ? "profile-external-rpc-name" : "profile-nested-rpc-name";
            string world = Path.Combine(root, name);
            string candidate = Path.Combine(world, "logs", "panel-rpc", Guid.NewGuid().ToString("N") + ".req.json");
            string config = external ? Path.Combine(root, name + ".json") : candidate;
            Directory.CreateDirectory(Path.GetDirectoryName(candidate));
            var cfg = new ServerConfig { WorldId = name, ConfigFilePath = config, ShareMods = false };
            cfg.Save(config);
            File.Copy(config, config + ".bak");
            if (external) File.WriteAllText(candidate, "operator file in an inactive mailbox path");
            string activeMailbox = Path.Combine(Path.GetDirectoryName(config), "logs", "panel-rpc");
            Directory.CreateDirectory(activeMailbox);
            string transient = Path.Combine(activeMailbox, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(transient, "actual panel file for the selected config parent");
            using var host = new WorldServerHost(world, new NullTransport(), cfg);
            string backup = host.Checkpoints.StoppedProfileBackup;
            string image = Path.Combine(backup, "world");
            string copied = external ? Path.Combine(backup, "external-server.config.json") :
                Path.Combine(image, Path.GetRelativePath(world, config));
            Assert(File.ReadAllBytes(copied).SequenceEqual(File.ReadAllBytes(config)) &&
                File.ReadAllBytes(copied + ".bak").SequenceEqual(File.ReadAllBytes(config + ".bak")) &&
                File.ReadAllBytes(Path.Combine(image, Path.GetRelativePath(world, candidate))).SequenceEqual(File.ReadAllBytes(candidate)) &&
                (external || !File.Exists(Path.Combine(image, Path.GetRelativePath(world, transient)))),
                "do not infer config or runtime status from a lookalike name in an inactive path");
        }
    }

    private static void TestPro6UnrelatedWalDoesNotRestage(string root)
    {
        string world = Path.Combine(root, "profile-wal-unrelated");
        var cfg = new ServerConfig { WorldId = "profile-wal-unrelated", ShareMods = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        Guid actor = Guid.NewGuid();
        ulong before, committed;
        int balance;
        using (var running = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var profile = running.Database.GetOrCreatePlayer(actor, "Owner", "");
            running.WriteEmbeddedCheckpoint();
            before = running.Database.LastOperationId;
            var receipt = running.Economy.ApplyWalletDeltaExplicit(actor, Guid.NewGuid(), 0, 25, false,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert(receipt.Status == (byte)OperationReceiptStatus.Applied, "wallet-only WAL fixture");
            committed = receipt.OperationId;
            balance = profile.Currencies[0];
            running.SimulateCrashDispose();
        }

        string segment = WalJournal.SegmentPath(world, 1);
        byte[] raw = File.ReadAllBytes(segment);
        using (var journal = new WalJournal(world))
        {
            var pending = journal.ScanForStartup(before);
            var tx = new WalTransactionService(WorldDatabase.CreateDefault(cfg.WorldId), journal, new ReceiptCache(16, 1));
            void RequireRejected(Action action)
            {
                bool refused = false;
                try { action(); }
                catch (InvalidOperationException) { refused = true; }
                Assert(refused, "startup replay is read-only");
            }
            Assert(tx.IsReadOnly && pending.Replay.Single().OperationId == committed, "verified scan holds the replay gate");
            RequireRejected(() => journal.Append(new WalRecord()));
            RequireRejected(() => journal.EnsureCheckpointable());
            RequireRejected(() => journal.PruneCoveredSegments(committed));
            Assert(File.ReadAllBytes(segment).SequenceEqual(raw), "read-only replay gate left the source WAL intact");
        }

        // If startup even attempted to stage a second copy, this new, locked
        // live operator file would block it. Exercise the Embedded lock handoff.
        string live = Path.Combine(world, "plugin-data-during-embedded-restart.txt");
        File.WriteAllText(live, "new operator data");
        using var stream = File.Open(live, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var prelocked = new CheckpointWriter(world);
        prelocked.AcquireWorldLock();
        using var resumed = new WorldServerHost(world, new NullTransport(), cfg, prelocked, deferModSharingScan: true)
        {
            EmbeddedOwnerPlayerId = actor,
        };
        Assert(resumed.ReplayedWalRecords == 1 && resumed.Database.LastOperationId == committed &&
            resumed.Database.Players[actor].Currencies[0] == balance && !resumed.WalTx.IsReadOnly &&
            File.Exists(Path.Combine(world, "template.save")) && !File.Exists(Path.Combine(world, CheckpointWriter.Pro6TemplateName)) &&
            Directory.GetDirectories(root, "profile-wal-unrelated.before-pro6-*").Length == 1 &&
            !File.Exists(Path.Combine(resumed.Checkpoints.StoppedProfileBackup, "world", Path.GetFileName(live))),
            "ordinary WAL recovery never recopies the world and resumes writable in PRO5");
        resumed.SimulateCrashDispose();
    }

    private static void TestPro6PreparedHistoryWalOnly(string root)
    {
        string world = Path.Combine(root, "profile-delivery-wal-only");
        var cfg = new ServerConfig { WorldId = "profile-delivery-wal-only", ShareMods = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        Guid actor = Guid.NewGuid();
        uint itemId;
        ulong handInOp;
        using (var running = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var profile = running.Database.GetOrCreatePlayer(actor, "Pilot", "");
            var crew = running.Database.Crews[profile.CrewId];
            var mission = new MissionEntry { MissionIndex = 0, OriginPort = 1, DestinationPort = 0,
                GoodPrefabIndex = 6, GoodCount = 1, TotalPrice = 80, DueDay = 60 };
            crew.SavedMissions.Add(mission); // Legacy journal cargo, no canonical accept floor.
            itemId = running.Database.AllocateItemId();
            var item = new ItemRecord { ItemId = itemId, PrefabIndex = 6, MissionIndex = 0,
                Placement = ItemPlacementKind.WorldShore, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = actor };
            running.Database.Items.Add(itemId, item);
            running.WriteEmbeddedCheckpoint();
            var delivery = new EconomyEngine.PreparedDelivery { Crew = crew.CrewId, Item = itemId,
                Lifecycle = item.LifecycleRevision, Before = mission, Journal = Array.Empty<MissionEntry>(),
                Origin = 0, Destination = 0, HistoryDay = 4, HistoryDestination = "Gold Rock City" };
            Assert(running.Economy.CreditCrewMissionReward(actor, 0, 80, Array.Empty<Guid>(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _, out _, out _, delivery) &&
                profile.PreparedFreightHistory != null && !profile.CanonicalAcceptRevision.HasValue,
                "delivery alone creates the first private history");
            handInOp = running.Database.LastOperationId;
            running.SimulateCrashDispose();
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var saved, out _, out var before) &&
            !saved.Players[actor].HasPrivateMissionState && before.LastOperationId < handInOp,
            "first prepared history exists only in the unapplied WAL");
        byte[] raw = File.ReadAllBytes(WalJournal.SegmentPath(world, 1));
        using var resumed = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(File.Exists(Path.Combine(world, CheckpointWriter.Pro6TemplateName)) &&
            resumed.Database.Items[itemId].Placement == ItemPlacementKind.Tombstone &&
            resumed.Database.Players[actor].PreparedFreightHistory != null &&
            !resumed.Database.Players[actor].CanonicalAcceptRevision.HasValue &&
            File.ReadAllBytes(WalJournal.SegmentPath(Path.Combine(resumed.Checkpoints.StoppedProfileBackup, "world"), 1)).SequenceEqual(raw),
            "private delivery history independently triggers a cold cutover with the untouched WAL");
    }

    private static void TestPro6UnguardedCheckpoint(string root)
    {
        string world = Path.Combine(root, "profile-interim-unguarded");
        var cfg = new ServerConfig { WorldId = "profile-interim-unguarded", ShareMods = false };
        Guid actor = Guid.NewGuid();
        using (var running = new WorldServerHost(world, new NullTransport(), cfg))
        {
            running.Database.GetOrCreatePlayer(actor, "Pilot", "").CanonicalAcceptRevision = 17u;
            running.WriteEmbeddedCheckpoint();
            running.SimulateCrashDispose();
        }
        // Model the short-lived PRO6 writer which did not fence older binaries.
        string guarded = Path.Combine(world, CheckpointWriter.Pro6TemplateName);
        File.Move(guarded, Path.Combine(world, "template.save"));
        string pointer = Path.Combine(world, "current.manifest");
        byte[] raw = File.ReadAllBytes(pointer);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var initial) && initial.VerifiedPro6,
            "fixture already uses PRO6 before guarded startup");
        using var repaired = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(File.Exists(guarded) && File.ReadAllBytes(pointer).SequenceEqual(raw) &&
            repaired.Database.Players[actor].CanonicalAcceptRevision == 17u &&
            File.ReadAllText(Path.Combine(repaired.Checkpoints.StoppedProfileBackup, "COMPLETE.txt")).Contains("NOT a PRO5 downgrade"),
            "already-written PRO6 gets fenced without relabeling its image as usable by older binaries");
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
