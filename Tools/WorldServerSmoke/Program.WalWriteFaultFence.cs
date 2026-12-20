using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestWalWriteFaultFence(string tempRoot)
    {
        TestWalPrewriteRefusal(tempRoot);
        TestWalClosedReaders(tempRoot);
        TestWalGuardedPublications(tempRoot);
        TestWalGuardedBackupRetention(tempRoot);
        TestEmbeddedParkCleanupFault(tempRoot);
        foreach (bool failAfterApplyBegins in new[] { false, true })
        {
            string key = failAfterApplyBegins ? "wal-live-apply-fault" : "wal-live-flush-fault";
            string world = Path.Combine(tempRoot, key);
            var cfg = new ServerConfig { WorldId = key, UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
            Guid payerId = Guid.NewGuid(), recipientId = Guid.NewGuid(), request = Guid.NewGuid();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long oldGeneration;
            ulong committedOperation;
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var payer = host.Database.GetOrCreatePlayer(payerId, "Payer", "");
                var recipient = host.Database.GetOrCreatePlayer(recipientId, "Recipient", "");
                payer.Currencies[0] = 100;
                recipient.Currencies[0] = 20;
                recipient.IsOnline = true;
                var baseline = host.WriteEmbeddedCheckpoint();
                oldGeneration = baseline.Generation;
                committedOperation = baseline.LastOperationId + 1;

                if (!failAfterApplyBegins)
                {
                    host.Wal.AfterFrameFlushForTest = () => throw new InvalidOperationException("injected post-flush accounting failure");
                    ExpectWalFence(() => host.Economy.TransferWallet(payerId, recipientId, request, 0, 10, nowMs));
                    Assert(host.Wal.RecoveryFailure == WalRecoveryFailure.AppendUncertain && payer.Currencies[0] == 100,
                        "an ambiguous append must not apply the transition live");
                }
                else
                {
                    using var bytes = new MemoryStream();
                    using var facts = new BinaryWriter(bytes);
                    facts.Write((byte)1); // existing WalletTransfer WAL format
                    facts.Write(payerId.ToByteArray());
                    facts.Write(recipientId.ToByteArray());
                    facts.Write(0);
                    facts.Write(10);
                    facts.Flush();
                    ExpectWalFence(() => host.WalTx.CommitExternalTransaction(WalOpKind.WalletTransfer, payerId, request,
                        nowMs, bytes.ToArray(), Array.Empty<byte>(), _ =>
                        {
                            payer.Currencies[0] -= 10;
                            throw new InvalidOperationException("injected partial live apply");
                        }));
                    Assert(host.Wal.RecoveryFailure == WalRecoveryFailure.ApplyFailed && payer.Currencies[0] == 90 &&
                           recipient.Currencies[0] == 20,
                        "the partially applied live DB must be fenced rather than saved");
                }

                Assert(host.RequiresStorageRecovery && host.IsDraining && host.Database.LastOperationId == baseline.LastOperationId,
                    "live world must stop before producing an applied receipt");
                ExpectWalFence(() => host.WalTx.TryGetCachedReceipt(payerId, request, nowMs, out _));
                ExpectWalFence(() => host.WalTx.RunRead(db => db.LastOperationId));
                ExpectWalFence(() => host.Wal.PruneCoveredSegments(ulong.MaxValue));
                ExpectWalFence(() => host.Wal.OpenAndScan(0, out _));
                ExpectWalFence(() => host.SendJoinBootstrapAtCut(new WorldClientSession { SessionId = 7, PlayerId = payerId }, 0));
                ExpectWalFence(() => host.Economy.TransferWallet(payerId, recipientId, Guid.NewGuid(), 0, 1, nowMs));
                ExpectWalFence(() => host.WriteEmbeddedCheckpoint());
                Assert(host.ExecuteAdminCommand("save").Contains("recovery required") &&
                       !host.TryFinalizeShutdown(out string error) && error.Contains("requires recovery"),
                    "admin and final shutdown must not publish the faulted state");
            }

            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
                   manifest.Generation == oldGeneration && saved.Players[payerId].Currencies[0] == 100,
                "faulted host must leave the pre-operation checkpoint intact");

            using var resumed = new WorldServerHost(world, new NullTransport(), cfg);
            Assert(resumed.Database.LastOperationId == committedOperation &&
                   resumed.Database.Players[payerId].Currencies[0] == 90 &&
                   resumed.Database.Players[recipientId].Currencies[0] == 30,
                "restart must apply the original durable frame in full and exactly once");
            var duplicate = resumed.Economy.TransferWallet(payerId, recipientId, request, 0, 10, nowMs);
            Assert(duplicate.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                   duplicate.OperationId == committedOperation && resumed.Database.Players[payerId].Currencies[0] == 90,
                "the retry after restart must return the original receipt");
        }
    }


    // Exercise a healthy apply as well as a terminal fault. The writer deliberately stops
    // between debit and credit; an ordinary consumer must never see that intermediate pair.
    private static void TestWalClosedReaders(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wal-closed-readers");
        var transport = new CapturingTransport();
        using var host = new WorldServerHost(world, transport,
            new ServerConfig { WorldId = "wal-closed-readers", UseRealStarterWorld = false });
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), request = Guid.NewGuid();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payer = host.Database.GetOrCreatePlayer(a, "A", "");
        var other = host.Database.GetOrCreatePlayer(b, "B", "");
        payer.Currencies[0] = 100;
        other.Currencies[0] = 20;
        host.WriteEmbeddedCheckpoint();
        var plugin = new FinalDrainProbePlugin(); host.RegisterServerPlugin(plugin);
        ulong expectedCut = host.Database.LastOperationId + 1;
        using var half = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var attempting = new CountdownEvent(6);
        byte[] response = { 7 };
        using var bytes = new MemoryStream();
        using var facts = new BinaryWriter(bytes);
        facts.Write((byte)1); facts.Write(a.ToByteArray()); facts.Write(b.ToByteArray());
        facts.Write(0); facts.Write(10); facts.Flush();
        var writer = Task.Run(() => host.WalTx.CommitExternalTransaction(WalOpKind.WalletTransfer,
            a, request, now, bytes.ToArray(), response, operation =>
            {
                payer.Currencies[0] -= 10;
                bool refused = false;
                try { host.WalTx.RunRead(db => db.Players[a].Currencies[0]); }
                catch (InvalidOperationException) { refused = true; }
                Assert(refused, "the owner of a reentrant monitor must not observe its pending apply");
                var panel = host.BuildPanelStatusObject("running", 0, 0, "test");
                Assert((string)panel["state"] == "transaction_in_progress" && !panel.ContainsKey("gameDay") &&
                    host.ExecuteAdminCommand("players").Contains("transaction in progress"),
                    "reentrant status and admin produce no partial projections");
                half.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("closed-reader test");
                other.Currencies[0] += 10;
            }));
        Task<T> Probe<T>(Func<T> capture) => Task.Factory.StartNew(() =>
        {
            attempting.Signal();
            return capture();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<(int A, int B, ulong Cut)> reader = null;
        Task<bool>[] surfaces = null;
        try
        {
            Assert(half.Wait(TimeSpan.FromSeconds(10)), "writer reached half-apply");
            reader = Probe(() => host.WalTx.RunRead(db => (db.Players[a].Currencies[0], db.Players[b].Currencies[0], db.LastOperationId)));
            surfaces = new[]
            {
                Probe(() => (ulong)host.BuildPanelStatusObject("running", 0, 0, "test")["lastOperationId"] == expectedCut),
                Probe(() => host.ExecuteAdminCommand("status").Contains("OpId=" + expectedCut)),
                Probe(() => plugin.Context.World.GetPlayers().Single(p => p.PlayerId == a).Currencies[0] == 90),
                Probe(() => host.WriteEmbeddedCheckpoint().LastOperationId == expectedCut &&
                    host.CaptureVanillaExportSnapshot(false).Players[b].Currencies[0] == 30),
                Probe(() => { host.SendJoinBootstrapAtCut(new WorldClientSession { SessionId = 11, PlayerId = a }, 0); return true; }),
            };
            Assert(attempting.Wait(TimeSpan.FromSeconds(5)) && !reader.Wait(100) && surfaces.All(task => !task.IsCompleted) &&
                !transport.Sent.Any(p => p.Msg is JoinBootstrapBeginMsg),
                "panel, admin, plugin, checkpoint/export and bootstrap publication all wait for the full commit");
        }
        finally { release.Set(); }
        var result = writer.GetAwaiter().GetResult();
        var snapshot = reader.GetAwaiter().GetResult();
        Assert(surfaces.All(task => task.GetAwaiter().GetResult()) && transport.Sent.Any(p => p.Msg is JoinBootstrapEndMsg),
            "all real projections publish only after the healthy debit and grant are both complete");
        Assert(snapshot == (90, 30, result.OperationId), "the closed view contains both balances and its advanced cut");
        var callerCopy = host.WalTx.RunRead(db => db.Players[a].Currencies);
        callerCopy[0] = -1;
        Assert(payer.Currencies[0] == 90, "external readers cannot retain mutable records from the live database");
        result.ResultPayload[0] = 8; response[0] = 9;
        Assert(host.WalTx.TryGetCachedReceipt(a, request, now, out var cached) && cached.ResultPayload[0] == 7,
            "applied receipts do not alias the caller or cache");
        cached.ResultPayload[0] = 10;
        Assert(host.WalTx.TryGetCachedReceipt(a, request, now, out cached) && cached.ResultPayload[0] == 7,
            "a read of the cached receipt must not expose its stored payload");
    }

    private static void TestWalPrewriteRefusal(string tempRoot)
    {
        string dir = Path.Combine(tempRoot, "wal-prewrite-refusal");
        Directory.CreateDirectory(dir);
        using var wal = new WalJournal(dir);
        var record = new WalRecord { Facts = new byte[WalJournal.MaxRecordBytes - WalJournal.MinBodyBytes],
            Receipt = new byte[1] };
        bool refused = false;
        try { wal.Append(record); }
        catch (InvalidDataException) { refused = true; }
        Assert(refused && wal.RecoveryFailure == WalRecoveryFailure.None && wal.LastOperationId == 0 &&
            record.OperationId == 0 && Directory.GetFiles(dir, "*.journal", SearchOption.AllDirectories).Length == 0,
            "oversize frames are refused before assigning an id or opening a segment");
        Assert(wal.Append(new WalRecord()) == 1, "the world is still writable after a preflight refusal");
        long oldSize = new FileInfo(Directory.GetFiles(dir, "*.journal", SearchOption.AllDirectories)[0]).Length;
        foreach (ulong invalid in new ulong[] { 1, 3, ulong.MaxValue })
        {
            bool invalidRefused = false;
            try { wal.Append(new WalRecord { OperationId = invalid }); }
            catch (InvalidDataException) { invalidRefused = true; }
            Assert(invalidRefused && wal.LastOperationId == 1 && wal.RecoveryFailure == WalRecoveryFailure.None &&
                new FileInfo(Directory.GetFiles(dir, "*.journal", SearchOption.AllDirectories)[0]).Length == oldSize,
                "a prefilled old/skipped operation id is a refusal, not a write or storage fault");
        }

        string retained = Path.Combine(tempRoot, "wal-retained-cut");
        using (var seeded = new WalJournal(retained, rotateBytes: 4096))
        {
            seeded.OpenAndScan(500, out _);
            for (ulong id = 501; id <= 506; id++)
                Assert(seeded.Append(new WalRecord { OperationId = id, Facts = new byte[3000] }) == id, "seeded append");
            Assert(seeded.PruneCoveredSegments(503) > 0, "exercise nonzero retained segment");
        }
        using (var restarted = new WalJournal(retained, rotateBytes: 4096))
        {
            restarted.OpenAndScan(503, out var replay);
            Assert(replay.Count == 3 && replay[0].OperationId == 504 && replay[2].OperationId == 506 &&
                restarted.Append(new WalRecord { OperationId = 507 }) == 507,
                "explicit next id follows retained checkpoint and replay, not zero or checkpoint alone");
        }
        using var max = new WalJournal(Path.Combine(tempRoot, "wal-exhausted"));
        max.OpenAndScan(ulong.MaxValue, out _);
        bool exhausted = false;
        try { max.Append(new WalRecord()); } catch (OverflowException) { exhausted = true; }
        Assert(exhausted && max.LastOperationId == ulong.MaxValue && max.RecoveryFailure == WalRecoveryFailure.None,
            "exhausted operation ids never wrap or poison storage");
    }


    private static void TestWalGuardedPublications(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wal-publication-health");
        using var host = new WorldServerHost(world, new NullTransport(), new ServerConfig
            { WorldId = "wal-publication-health", UseRealStarterWorld = false });
        var plugin = new FinalDrainProbePlugin();
        host.RegisterServerPlugin(plugin);
        using var staged = new ManualResetEventSlim();
        using var releaseArchive = new ManualResetEventSlim();
        string error = null;
        using var backup = new SailwindCoop.Server.WorldBackupService(host, _ => { }, msg => error = msg);
        backup.BeforeArchivePublicationForTest = () => { staged.Set(); if (!releaseArchive.Wait(10000)) throw new TimeoutException(); };
        backup.Request();
        try
        {
            Assert(staged.Wait(10000), "backup is pinned, verified and staged but not published");
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected final flush uncertainty");
            ExpectWalFence(() => host.WalTx.CommitExternalTransaction(WalOpKind.None, Guid.Empty, Guid.Empty, 0,
                Array.Empty<byte>(), Array.Empty<byte>(), null));
            var status = host.BuildPanelStatusObject("running", 7777, 7, "test");
            Assert((bool)status["storageRecoveryRequired"] && !status.ContainsKey("worldId") &&
                !status.ContainsKey("serverTick") && !status.ContainsKey("pluginStatus"),
                "faulted panel publishes health only, not current-world values");
            Assert(host.ExecuteAdminCommand("players").Contains("recovery required") &&
                host.ExecuteAdminCommand("status --json").Contains("storageRecoveryRequired"), "admin exposure is fenced");
            ExpectWalFence(() => plugin.Context.World.GetPlayers());
            ExpectWalFence(() => plugin.Context.State.TryGetGlobal(1, 1, out _, out _));
            ExpectWalFence(() => plugin.Context.World.GetEconomySnapshot());
            ExpectWalFence(() => host.CaptureVanillaExportSnapshot(false));
        }
        finally { releaseArchive.Set(); }
        backup.Dispose();
        Assert(error?.Contains("requires recovery") == true && Directory.GetFiles(Path.Combine(world, "backups")).Length == 0,
            "a live archive never publishes after recovery is required, even if it pinned valid old bytes");
    }

    private static void TestWalGuardedBackupRetention(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wal-backup-retention");
        using var host = new WorldServerHost(world, new NullTransport(), new ServerConfig
            { WorldId = "wal-backup-retention", UseRealStarterWorld = false, BackupKeepCount = 1 });
        string failure = null;
        using (var first = new SailwindCoop.Server.WorldBackupService(host, _ => { }, msg => failure = msg)) first.Request();
        Assert(failure == null, "seed historical verified backup: " + failure);
        // This progress notification occurs after the valid new ZIP moves into place, before retention.
        using (var second = new SailwindCoop.Server.WorldBackupService(host, msg =>
        {
            if (!msg.StartsWith("Backup complete:", StringComparison.Ordinal)) return;
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected post-publication fault");
            ExpectWalFence(() => host.WalTx.CommitExternalTransaction(WalOpKind.None, Guid.Empty, Guid.Empty, 0,
                Array.Empty<byte>(), Array.Empty<byte>(), null));
        }, msg => failure = msg)) second.Request();
        Assert(failure?.Contains("requires recovery") == true && Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Length == 2,
            "a newly faulted world cannot delete previous recovery material after publishing a valid backup");
    }

    private static void TestEmbeddedParkCleanupFault(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "embedded-post-park-cleanup-fault");
        var cfg = new ServerConfig { WorldId = "embedded-post-park-cleanup-fault", UseRealStarterWorld = false };
        var transport = new MainMenuExitTransport();
        int attempts = 0;
        transport.OnDisconnect = () => { attempts++; throw new IOException("injected disconnect failure"); };
        long generation;
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            host.OnPeerConnected(1, "owner");
            long old = host.Checkpoints.CurrentGeneration;
            Assert(!host.TrySaveAndDrainEmbeddedForMenu(null, out string error) && host.HasTerminalDrainFailure &&
                error.Contains("parked checkpoint was saved") && host.IsDraining && attempts == 1,
                "after parking an irreversible cleanup fault is terminal, not a successful menu exit");
            generation = host.Checkpoints.CurrentGeneration;
            Assert(generation > old && !host.TryFinalizeShutdown(out _) && attempts == 1 &&
                generation == host.Checkpoints.CurrentGeneration, "retry must not repeat cleanup or create a new checkpoint");
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest) &&
            manifest.Generation == generation, "the validated parked generation is preserved");
    }

    private static void ExpectWalFence(Action action)
    {
        try { action(); }
        catch (WalRecoveryRequiredException) { return; }
        throw new Exception("expected a WAL recovery fence");
    }

    private static void TestRequiredWalFacts(string tempRoot)
    {
        (ushort Kind, byte[] Facts)[] unsupported =
        {
            ((ushort)WalOpKind.WalletTransfer, new byte[] { 255 }),
            ((ushort)WalOpKind.WalletTransfer, Array.Empty<byte>()),
            ((ushort)WalOpKind.CrewMutation, new byte[] { 11, 255 }),
            ((ushort)WalOpKind.None, new byte[] { 1 }),
        };
        for (int i = 0; i < unsupported.Length; i++)
        {
            string key = "unknown-wal-facts-" + i;
            string world = Path.Combine(tempRoot, key);
            var cfg = new ServerConfig { WorldId = key, UseRealStarterWorld = false };
            long oldGeneration;
            using (var fixture = new WorldServerHost(world, new NullTransport(), cfg))
            {
                oldGeneration = fixture.WriteEmbeddedCheckpoint().Generation;
                fixture.Wal.Append(new WalRecord
                {
                    OpKind = unsupported[i].Kind,
                    Facts = unsupported[i].Facts,
                });
                fixture.SimulateCrashDispose();
            }
            string journal = Directory.GetFiles(Path.Combine(world, "operations"), "*.journal")[0];
            byte[] expected = File.ReadAllBytes(journal);
            bool rejected = false;
            try
            {
                using var shouldNotBoot = new WorldServerHost(world, new NullTransport(), cfg);
            }
            catch (InvalidDataException) { rejected = true; }

            Assert(rejected, "required unknown facts must stop normal startup, not advance the replay watermark");
            Assert(Convert.ToHexString(File.ReadAllBytes(journal)) == Convert.ToHexString(expected) &&
                   CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest) &&
                   manifest.Generation == oldGeneration, "replay refusal must preserve the WAL and recovery pointer");
        }
    }
}
