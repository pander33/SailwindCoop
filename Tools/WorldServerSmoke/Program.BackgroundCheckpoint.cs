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
        Test("Periodic save failure reaches the next tick and the world can still be saved",
            () => TestPeriodicSaveFailure(root));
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
        f.AtPublication = () => throw new IOException("injected periodic save failure");
        f.StartPeriodicSave();
        f.Release.Set();
        string failure = null;
        try { f.TickUntil(() => false, "a failed save must not pass silently"); }
        catch (IOException e) { failure = e.Message; }
        Assert(failure == "injected periodic save failure" && f.Host.Checkpoints.CurrentGeneration == generation &&
            !f.Host.RequiresStorageRecovery && f.Written.Count == 0, "the tick reports the original failure once");
        f.Pay();
        f.AtPublication = null;
        Assert(f.Host.WriteEmbeddedCheckpoint().LastOperationId == f.Host.Database.LastOperationId, "the next save succeeds");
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
