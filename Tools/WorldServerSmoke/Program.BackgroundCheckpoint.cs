using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunBackgroundCheckpointTests(string root)
    {
        Test("Periodic save writes off the tick thread and keeps operations committed meanwhile",
            () => TestPeriodicSaveOffTickThread(root));
        Test("Periodic save interrupted before publication leaves the last checkpoint and the whole journal",
            () => TestPeriodicSaveInterrupted(root));
        Test("Requested save waits for the periodic one and publishes a newer cut",
            () => TestRequestedSaveAfterPeriodic(root));
        Test("Periodic save reports a recoverable failure once and retries after a full interval",
            () => TestPeriodicSaveFailure(root));
        Test("Dedicated update loop survives a pre-publication I/O failure", () => TestDedicatedLoopPeriodicIo(root));
        Test("Periodic save detects an unexpected change to the primary before publication", () => TestPeriodicChangedPointer(root));
        Test("Periodic save cannot continue without its original template", () => TestPeriodicMissingTemplate(root));
        Test("Repeated unpublished periodic checkpoints leave at most one candidate and resume automatically",
            () => TestPeriodicRetrySpace(root));
        Test("Periodic retry never removes a candidate with foreign contents",
            () => TestPeriodicRefusesCandidate(root, foreignPointer: false));
        Test("Periodic retry never removes a candidate named by a recovery pointer",
            () => TestPeriodicRefusesCandidate(root, foreignPointer: true));
        Test("Periodic retry never reuses a missing generation still named by a recovery pointer",
            () => TestPeriodicRefusesCandidate(root, foreignPointer: true, removeCandidate: true));
        Test("Uncertain periodic publication stops the world for recovery",
            () => TestPeriodicSaveUncertain(root));
        Test("Closing the world waits for the periodic save before releasing its lock",
            () => TestCloseDuringPeriodicSave(root));
    }

    // A world whose periodic save stops right before its pointer is published.
    private sealed class PeriodicSaveWorld : IDisposable
    {
        internal readonly string Folder;
        internal readonly ServerConfig Config;
        internal readonly WorldServerHost Host;
        internal readonly ManualResetEventSlim Reached = new ManualResetEventSlim(), Release = new ManualResetEventSlim();
        internal readonly List<GenerationManifest> Written = new List<GenerationManifest>();
        internal int WriterThread;
        internal Action AtPublication;
        internal readonly Guid Payer = Guid.NewGuid(), Recipient = Guid.NewGuid();
        private long _now;

        internal PeriodicSaveWorld(string root, string id)
        {
            Folder = Path.Combine(root, id);
            Config = new ServerConfig
            {
                WorldId = id, Port = 0, UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams,
                PauseWhenEmpty = false, ShareMods = false, CheckpointIntervalSeconds = 60,
            };
            Host = new WorldServerHost(Folder, new NullTransport(), Config);
            Host.Database.GetOrCreatePlayer(Payer, "Payer", "").Currencies[0] = 100;
            Host.Database.GetOrCreatePlayer(Recipient, "Recipient", "").IsOnline = true;
            Pay();
            Host.WriteEmbeddedCheckpoint();
            Host.WriteEmbeddedCheckpoint();
            Host.Events.Subscribe<SailwindCoop.Server.Contracts.CheckpointWrittenEvent>(e =>
                Written.Add(new GenerationManifest { Generation = e.Generation, LastOperationId = e.LastOperationId }));
            _now = Host.ClockMs;
            Tick(0);
            Host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                WriterThread = Environment.CurrentManagedThreadId;
                Reached.Set();
                Assert(Release.Wait(10000), "the fixture must release the periodic save");
                AtPublication?.Invoke();
            };
        }

        internal void Pay() => Assert(Host.Economy.TransferWallet(Payer, Recipient, Guid.NewGuid(), 0, 1,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Status == (byte)OperationReceiptStatus.Applied, "wallet operation");

        internal void Tick(long ms = 50) => Host.Tick(_now += ms);

        internal void StartPeriodicSave()
        {
            Tick(61000);
            Assert(Reached.Wait(10000), "the periodic save must start");
        }

        // The writer reports on a tick, so keep ticking as a server does.
        internal void TickUntil(Func<bool> done, string message)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.ElapsedMilliseconds < 10000) { Tick(); Thread.Sleep(2); }
            Assert(done(), message);
        }

        public void Dispose()
        {
            Release.Set();
            Host.Dispose();
        }
    }

    private static int PeriodicSaveCoins(WorldDatabase db, Guid player) => db.Players[player].Currencies[0];

    private static void TestPeriodicSaveOffTickThread(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-thread");
        long generation = f.Host.Checkpoints.CurrentGeneration;
        ulong cut = f.Host.Database.LastOperationId;
        f.StartPeriodicSave();
        Assert(f.WriterThread != Environment.CurrentManagedThreadId, "the file work must not run on the tick thread");
        f.Pay();
        long tick = f.Host.Database.ServerTick;
        f.Tick();
        Assert(f.Host.Database.ServerTick == tick + 1 && f.Host.Checkpoints.CurrentGeneration == generation && f.Written.Count == 0,
            "the world keeps running and nothing is reported before publication");
        f.Release.Set();
        f.TickUntil(() => f.Written.Count == 1, "a later tick reports the published checkpoint");
        Assert(f.Written[0].Generation == generation + 1 && f.Written[0].LastOperationId == cut,
            "the checkpoint is the cut taken when the save started");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(f.Folder, out var saved, out _, out var manifest) &&
            manifest.Generation == generation + 1 && saved.LastOperationId == cut && PeriodicSaveCoins(saved, f.Payer) == 99,
            "an operation committed during the write must not leak into the older cut");
        f.Host.SimulateCrashDispose();
        using var reopened = new WorldServerHost(f.Folder, new NullTransport(), f.Config);
        Assert(PeriodicSaveCoins(reopened.Database, f.Payer) == 98 && PeriodicSaveCoins(reopened.Database, f.Recipient) ==
            PeriodicSaveCoins(f.Host.Database, f.Recipient), "the journal replays the operation above the cut exactly once");
    }

    private static void TestPeriodicSaveInterrupted(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-interrupted");
        long generation = f.Host.Checkpoints.CurrentGeneration;
        f.Pay();
        f.StartPeriodicSave();
        f.Pay();
        // What a killed process leaves behind at this moment.
        string left = f.Folder + "-left";
        foreach (string file in Directory.GetFiles(f.Folder, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file) == "world.lock") continue;
            string to = Path.Combine(left, Path.GetRelativePath(f.Folder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = File.Create(to);
            from.CopyTo(copy);
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(left, out _, out _, out var manifest) && manifest.Generation == generation,
            "the unpublished generation is not selected");
        using var reopened = new WorldServerHost(left, new NullTransport(), f.Config);
        Assert(PeriodicSaveCoins(reopened.Database, f.Payer) == 97, "every committed operation survives");
    }

    private static void TestRequestedSaveAfterPeriodic(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-requested");
        long generation = f.Host.Checkpoints.CurrentGeneration;
        f.StartPeriodicSave();
        f.Pay();
        var release = new Thread(() => { Thread.Sleep(100); f.Release.Set(); });
        release.Start();
        var requested = f.Host.WriteEmbeddedCheckpoint();
        release.Join();
        Assert(requested.Generation == generation + 2 && requested.LastOperationId == f.Host.Database.LastOperationId &&
            f.Written.Select(x => x.Generation).SequenceEqual(new[] { generation + 1, generation + 2 }),
            "the requested save follows the periodic one and contains the newest operation");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(f.Folder, out var saved, out _, out var current) &&
            current.Generation == requested.Generation && PeriodicSaveCoins(saved, f.Payer) == 98, "the newest cut is current");
    }

    private static void TestPeriodicSaveFailure(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-failure");
        long generation = f.Host.Checkpoints.CurrentGeneration;
        int attempts = 0, logged = 0;
        f.Host.LogSink = s => { if (s.Contains("injected periodic save failure")) ++logged; };
        f.AtPublication = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("injected periodic save failure");
        };
        f.StartPeriodicSave();
        f.Pay(); // committed after the captured cut
        f.Tick(120000); // the slow writer has missed an entire interval when the error arrives
        f.Release.Set();
        f.TickUntil(() => logged != 0, "the periodic I/O error is visible to the operator");
        Assert(logged == 1 && f.Written.Count == 0 && !f.Host.RequiresStorageRecovery &&
            f.Host.Checkpoints.CurrentGeneration == generation, "no publication or false recovery");
        f.Tick(30000);
        Assert(f.Host.Storage.CompletePeriodicCheckpoint() == null && attempts == 1,
            "a slow failed writer must not immediately retry or publish before its normal interval");
        f.Pay();
        f.Tick(40000);
        f.TickUntil(() => f.Written.Count != 0, "the next periodic cut succeeds");
        Assert(attempts == 2 && logged == 1 && f.Written.Count == 1 &&
            CheckpointWriter.TryLoadLatestValidReadOnly(f.Folder, out var saved, out _, out var current) &&
            current.Generation > generation && saved.LastOperationId == f.Host.Database.LastOperationId &&
            PeriodicSaveCoins(saved, f.Payer) == 97, "one successful later cut contains both committed operations");
    }

    private static void TestPeriodicChangedPointer(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-changed");
        string path = Path.Combine(f.Folder, "current.manifest");
        long oldGeneration = f.Host.Checkpoints.CurrentGeneration;
        f.AtPublication = () => File.WriteAllText(path, "unexpected new pointer");
        f.StartPeriodicSave();
        f.Release.Set();
        bool fenced = false;
        try { f.TickUntil(() => f.Written.Count != 0, "changed pointer must stop the writer"); }
        catch (WalRecoveryRequiredException) { fenced = true; }
        Assert(fenced && f.Host.RequiresStorageRecovery && f.Written.Count == 0 &&
            f.Host.Checkpoints.CurrentGeneration == oldGeneration && File.ReadAllText(path) == "unexpected new pointer",
            "a changed pointer is not replaced or mistaken for a proven pre-publication I/O error");
    }

    private static void TestPeriodicMissingTemplate(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-missing-template");
        f.AtPublication = () =>
        {
            File.Delete(CheckpointWriter.TemplatePath(f.Folder));
            throw new IOException("injected pre-publication I/O with missing original template");
        };
        f.StartPeriodicSave();
        f.Release.Set();
        bool fenced = false, retried = false;
        f.Host.LogSink = s => { if (s.Contains("will retry")) retried = true; };
        try { f.TickUntil(() => retried, "cannot certify the old recovery point without its template"); }
        catch (WalRecoveryRequiredException) { fenced = true; }
        Assert(!retried && fenced && f.Host.RequiresStorageRecovery && f.Written.Count == 0,
            "an unchanged pointer without the original world template is not a recoverable cut");
    }

    private static void TestPeriodicRetrySpace(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-retry-space");
        string generations = Path.Combine(f.Folder, "generations");
        var before = Directory.GetDirectories(generations).Select(Path.GetFileName).ToArray();
        // Pre-existing directories are not the current writer's failed attempt.
        string untouched = Path.Combine(generations, "006123");
        Directory.CreateDirectory(untouched);
        string note = Path.Combine(untouched, "operator-note");
        File.WriteAllText(note, "keep");
        int warnings = 0;
        f.Host.LogSink = s => { if (s.Contains("injected repeat I/O")) ++warnings; };
        f.AtPublication = () => throw new IOException("injected repeat I/O");
        for (int attempt = 1; attempt <= 4; ++attempt)
        {
            f.Reached.Reset();
            f.StartPeriodicSave();
            f.Pay();
            f.Release.Set();
            f.TickUntil(() => warnings >= attempt, "bounded retry must still report the periodic I/O error");
            Assert(Directory.GetDirectories(generations).Length <= before.Length + 2 && File.ReadAllText(note) == "keep" &&
                f.Written.Count == 0 && !f.Host.RequiresStorageRecovery, "only one unpublished candidate, no loss of existing generations");
        }
        f.AtPublication = null;
        f.Tick(61000);
        f.TickUntil(() => f.Written.Count != 0, "automatic checkpoint publication resumes without an operator command");
        Assert(File.Exists(note) && CheckpointWriter.TryLoadLatestValidReadOnly(f.Folder, out var saved, out _, out _) &&
            saved.LastOperationId == f.Host.Database.LastOperationId && PeriodicSaveCoins(saved, f.Payer) == 95,
            "WAL operations from every failed interval survive in the next verified cut");
    }

    private static void TestPeriodicRefusesCandidate(string root, bool foreignPointer, bool removeCandidate = false)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-retry-keep-" + foreignPointer + "-" + removeCandidate);
        string folder = null, witness = null;
        string pointer = Path.Combine(f.Folder, "previous.manifest.bak");
        byte[] oldPointer = File.Exists(pointer) ? File.ReadAllBytes(pointer) : null;
        f.Host.Checkpoints.BeforeStagedVerificationForTest = path =>
        {
            folder = path;
            if (foreignPointer) { witness = pointer; File.Copy(Path.Combine(path, "manifest.json"), witness, overwrite: true); }
            else { witness = Path.Combine(path, "operator-note"); File.WriteAllText(witness, "not owned"); }
        };
        bool warned = false;
        f.Host.LogSink = s => { if (s.Contains("injected refusal")) warned = true; };
        f.AtPublication = () => throw new IOException("injected refusal");
        f.StartPeriodicSave();
        f.Release.Set();
        f.TickUntil(() => warned, "first failure recorded");
        f.Host.Checkpoints.BeforeStagedVerificationForTest = null;
        f.AtPublication = null;
        if (removeCandidate) Directory.Delete(folder, recursive: true); // fixture's own failed generation, recovery pointer remains
        int count = Directory.GetDirectories(Path.Combine(f.Folder, "generations")).Length;
        var unchanged = File.ReadAllBytes(witness);
        for (int i = 0; i != 3; ++i)
        {
            f.Tick(61000);
            Assert(f.Host.Storage.CompletePeriodicCheckpoint() == null && f.Written.Count == 0 &&
                Directory.GetDirectories(Path.Combine(f.Folder, "generations")).Length == count &&
                Directory.Exists(folder) == !removeCandidate && File.ReadAllBytes(witness).SequenceEqual(unchanged),
                "no growing retry allocation and no mutation or reuse of a foreign or referenced generation");
        }
        f.Pay();
        if (foreignPointer && oldPointer != null) File.WriteAllBytes(pointer, oldPointer); else File.Delete(witness);
        f.Tick(61000);
        f.TickUntil(() => f.Written.Count != 0, "removing the obstruction should automatically resume periodic saves");
        Assert(f.Written.Single().LastOperationId == f.Host.Database.LastOperationId, "continued WAL is saved");
    }

    private static void TestDedicatedLoopPeriodicIo(string root)
    {
        using var f = new PeriodicSaveWorld(root, "dedicated-periodic-recoverable-io");
        string failure = "transient I/O before pointer publication";
        int injected = 0, logged = 0, status = 0;
        f.Host.LogSink = s => { if (s.Contains(failure)) ++logged; };
        f.AtPublication = () => { if (Interlocked.Exchange(ref injected, 1) == 0) throw new IOException(failure); };
        long generation = f.Host.Checkpoints.CurrentGeneration;
        f.StartPeriodicSave();
        f.Release.Set();
        using var logger = new SailwindCoop.Server.ServerLogger(Path.Combine(root, "loop-logs"));
        using var backups = new SailwindCoop.Server.WorldBackupService(f.Host, logger.Info, logger.Error);
        var loop = typeof(SailwindCoop.Server.DedicatedServerApp).GetMethod("RunInteractiveLoop",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var savedInput = Console.In;
        var timeout = Stopwatch.StartNew();
        Console.SetIn(new StringReader(""));
        try
        {
            loop.Invoke(null, new object[] { f.Host, 20, logger, backups, (Action)(() =>
            {
                if (f.Host.IsDraining || logged == 0 && timeout.ElapsedMilliseconds < 10000) return;
                ++status;
                Assert(logged == 1 && f.Written.Count == 0 && !f.Host.RequiresStorageRecovery &&
                    f.Host.Checkpoints.CurrentGeneration == generation, "the actual Dedicated tick loop survived the failed cut");
                f.Pay();
                f.Host.DrainAndSave();
            }) });
        }
        finally { Console.SetIn(savedInput); }
        Assert(status >= 1 && injected == 1 && f.Written.Count == 1 &&
            f.Written[0].LastOperationId == f.Host.Database.LastOperationId, "normal service and final save after the tick failure");
    }

    private static void TestPeriodicSaveUncertain(string root)
    {
        using var f = new PeriodicSaveWorld(root, "periodic-save-uncertain");
        f.AtPublication = () => throw new CheckpointPublicationUncertainException(
            new GenerationManifest { LastOperationId = 1 }, new IOException("injected uncertain rename"));
        f.StartPeriodicSave();
        f.Release.Set();
        bool stopped = false;
        try { f.TickUntil(() => false, "an uncertain publication must stop the world"); }
        catch (WalRecoveryRequiredException) { stopped = true; }
        Assert(stopped && f.Host.RequiresStorageRecovery &&
            f.Host.Wal.RecoveryFailure == WalRecoveryFailure.CheckpointPublicationUncertain, "recovery is required");
    }

    private static void TestCloseDuringPeriodicSave(string root)
    {
        var f = new PeriodicSaveWorld(root, "periodic-save-close");
        long generation = f.Host.Checkpoints.CurrentGeneration;
        f.StartPeriodicSave();
        f.Pay();
        var release = new Thread(() => { Thread.Sleep(100); f.Release.Set(); });
        release.Start();
        f.Host.SimulateCrashDispose();
        Assert(f.Release.IsSet, "the world folder is not released while a save still writes into it");
        release.Join();
        using var reopened = new WorldServerHost(f.Folder, new NullTransport(), f.Config);
        Assert(reopened.Checkpoints.CurrentGeneration >= generation + 1 && PeriodicSaveCoins(reopened.Database, f.Payer) == 98,
            "the finished save and the journal reopen together");
    }
}
