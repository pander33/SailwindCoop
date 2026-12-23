using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Encapsulates durable world directory storage: checkpoint loading, vanilla save import,
    /// schema v6 pre-upgrade backup, WAL replay coordination, and atomic checkpoint rotation.
    /// </summary>
    public sealed class WorldStorageService : IDisposable
    {
        private readonly string _worldDir;
        private readonly Action<string> _log;
        private bool _disposed;
        private object _snapshotSync = new object();

        public string WorldDirectory => _worldDir;
        public WorldDatabase Database { get; private set; }
        public WalJournal Wal { get; private set; }
        public ReceiptCache Receipts { get; private set; }
        public CheckpointWriter Checkpoints { get; private set; }
        public string WorldBootstrapOrigin { get; private set; } = "loaded";
        public long ReplayedWalRecords { get; private set; }
        internal ServerPerformance Performance { get; } = new ServerPerformance();

        public WorldStorageService(
            string worldDir,
            ServerConfig config,
            CheckpointWriter prelockedCheckpoints = null,
            Action<string> log = null)
        {
            _worldDir = worldDir ?? throw new ArgumentException("World directory must not be empty.", nameof(worldDir));
            _log = log;
            Checkpoints = prelockedCheckpoints;
            if (Checkpoints == null)
            {
                Checkpoints = new CheckpointWriter(_worldDir);
                Checkpoints.AcquireWorldLock();
            }

            Receipts = new ReceiptCache(config.ReceiptRetentionCount, config.ReceiptRetentionHours);
            Wal = new WalJournal(_worldDir, config.WalSegmentRotateBytes);
        }

        public void BindLoadedState(WorldDatabase db, string bootstrapOrigin, long replayedWalRecords)
        {
            Database = db ?? throw new ArgumentNullException(nameof(db));
            WorldBootstrapOrigin = bootstrapOrigin ?? "loaded";
            ReplayedWalRecords = replayedWalRecords;
        }

        internal void BindTransactionService(WalTransactionService transactions)
        {
            if (transactions.Database != Database || transactions.Wal != Wal || transactions.Receipts != Receipts)
                throw new InvalidOperationException("Checkpoint storage must share the world writer's state.");
            _snapshotSync = transactions.SyncRoot;
        }

        public GenerationManifest WriteAndPruneCheckpoint(
            ServerConfig config,
            ModStateStore modApi,
            Action beforeWriteCallback = null,
            bool adminBaseline = false)
        {
            return WriteAndPruneCheckpoint(config, modApi, beforeWriteCallback, adminBaseline, null);
        }

        internal GenerationManifest WriteAndPruneCheckpoint(ServerConfig config, ModStateStore modApi,
            Action beforeWriteCallback, bool adminBaseline, Action<WorldDatabase> prepareSnapshot,
            bool verifyEmbeddedStop = false)
        {
            // Snapshot, receipt cut, publication and WAL retention must observe one writer order.
            // Avoid a second lock around publish: some validated callers already hold the writer lock.
            lock (_snapshotSync)
                return CaptureAndPublish(config, modApi, beforeWriteCallback, adminBaseline, prepareSnapshot, verifyEmbeddedStop);
        }

        private GenerationManifest CaptureAndPublish(ServerConfig config, ModStateStore modApi,
            Action beforeWriteCallback, bool adminBaseline, Action<WorldDatabase> prepareSnapshot, bool verifyEmbeddedStop)
        {
            if (Database == null || Checkpoints == null || _disposed) return null;
            Wal?.EnsureCheckpointable();
            long start = Stopwatch.GetTimestamp();
            beforeWriteCallback?.Invoke();
            modApi?.PruneOrphanedState(Database);
            modApi?.SaveToSidecar(Database);
            Wal?.EnsureCheckpointable();
            if (Wal != null && Wal.LastOperationId != Database.LastOperationId)
                throw new InvalidOperationException("Cannot checkpoint an unapplied WAL operation.");
            var snapshot = Database.CloneSnapshot();
            prepareSnapshot?.Invoke(snapshot);
            var receipts = Receipts.Snapshot();
            long snapshotDone = Stopwatch.GetTimestamp();
            long previousVerifyTicks = Checkpoints.VerificationTicks;
            GenerationManifest manifest;
            try
            {
                manifest = adminBaseline ? Checkpoints.WriteAdminBaseline(snapshot, receipts) :
                    verifyEmbeddedStop ? Checkpoints.WriteEmbeddedMenuStopCheckpoint(snapshot, receipts) :
                    Checkpoints.WriteCheckpoint(snapshot, receipts);
            }
            catch (CheckpointPublicationUncertainException error) when (Wal != null)
            {
                // Both pointers and the WAL must survive an uncertain rename.
                // Reuse the normal writer recovery gate: no retention, retry,
                // outputs, plugin reads or gameplay until a verified reopen.
                throw Wal.RequireRecoveryForCheckpointPublication(error);
            }
            long written = Stopwatch.GetTimestamp();
            // Retention also verifies generations. Its verification belongs in
            // prune time, not in the write-phase subtraction.
            long writeVerificationTicks = Checkpoints.VerificationTicks - previousVerifyTicks;
            if (config.CheckpointKeepGenerations > 0)
            {
                try
                {
                    Checkpoints.PruneOldGenerations(config.CheckpointKeepGenerations, out ulong minRetainedOpId);
                    if (minRetainedOpId > 0UL)
                        Wal?.PruneCoveredSegments(minRetainedOpId);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // Retention is housekeeping, not the durability of an already published checkpoint.
                    try { _log?.Invoke("[Save] Checkpoint published; retention cleanup failed: " + e.Message); } catch { }
                }
            }
            Performance.RecordCheckpoint(start, snapshotDone, written, Stopwatch.GetTimestamp(),
                writeVerificationTicks, adminBaseline);
            return manifest;
        }

        internal static void BackupBeforeUpgrade(string world, GenerationManifest expected)
        {
            string source = Path.GetFullPath(world).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(source);
            if (string.IsNullOrEmpty(parent))
                throw new IOException("Cannot create pre-upgrade backup beside the world root.");
            string name = Path.GetFileName(source) + ".before-v" +
                WorldDatabase.CurrentSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N");
            string target = Path.Combine(parent, name);
            string staging = target + ".partial";
            string[] rootFiles = { "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak", "template.save", CheckpointWriter.Pro6TemplateName };
            Directory.CreateDirectory(staging);

            void Copy(string dir, string dest)
            {
                if (dir != source && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cannot verify linked checkpoint or operations directory.");
                foreach (string file in Directory.GetFiles(dir))
                {
                    if (dir == source && !rootFiles.Contains(Path.GetFileName(file))) continue;
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Cannot verify linked checkpoint or operations file.");
                    string copy = Path.Combine(dest, Path.GetFileName(file));
                    using (var a = File.OpenRead(file))
                    using (var b = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
                    using (var hash = SHA256.Create())
                    {
                        a.CopyTo(b);
                        b.Flush(true);
                        a.Position = 0;
                        b.Position = 0;
                        if (!hash.ComputeHash(a).SequenceEqual(hash.ComputeHash(b)))
                            throw new IOException("Pre-upgrade backup checksum mismatch.");
                    }
                }
                foreach (string child in Directory.GetDirectories(dir))
                {
                    if (dir == source && Path.GetFileName(child) != "generations" && Path.GetFileName(child) != "operations") continue;
                    string next = Path.Combine(dest, Path.GetFileName(child));
                    Directory.CreateDirectory(next);
                    Copy(child, next);
                }
            }

            try
            {
                Copy(source, staging);
                if (!CheckpointWriter.TryLoadLatestValidReadOnly(staging, out _, out _, out var verified) ||
                    verified.Generation != expected.Generation || verified.WorldId != expected.WorldId ||
                    verified.VerifiedWorldStateVersion != expected.VerifiedWorldStateVersion ||
                    verified.LastOperationId != expected.LastOperationId)
                    throw new InvalidDataException("Pre-upgrade copy must load the same checkpoint.");
                if (!string.IsNullOrEmpty(verified.TemplateSha256))
                {
                    using var file = File.OpenRead(CheckpointWriter.TemplatePath(staging));
                    using var hash = SHA256.Create();
                    if (!string.Equals(IdentityCrypto.ToHex(hash.ComputeHash(file)), verified.TemplateSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Pre-upgrade template checksum mismatch.");
                }
                AtomicSaveFile.MoveDirectory(staging, target);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
            {
                throw new IOException("Pre-upgrade backup did not complete; world not upgraded. Partial copy: " + staging + ": " + ex.Message, ex);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { Wal?.Dispose(); } catch { }
            try { Checkpoints?.Dispose(); } catch { }
        }
    }
}
