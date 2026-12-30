using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

        private enum CheckpointKind { Ordinary, AdminBaseline, EmbeddedStop }

        // One consistent cut of the world. It shares nothing mutable with the live database.
        private sealed class CapturedCheckpoint
        {
            internal WorldDatabase World;
            internal List<OperationReceiptRecord> Receipts;
            internal CheckpointKind Kind;
            internal int KeepGenerations;
            internal int RetainTenMinSlots;
            internal long Started, Captured;
        }

        private sealed class PublishedCheckpoint
        {
            internal CapturedCheckpoint Cut;
            internal GenerationManifest Manifest;
            internal Exception Failure, RetentionFailure, RecoverableFailure;
            internal ulong MinRetainedOperation;
            internal long Written, Pruned, WriteVerificationTicks;
        }

        // Both change only under the writer lock. The running save never requests that lock.
        private Task<PublishedCheckpoint> _periodic;
        private long _periodicBlockedTicks;

        internal GenerationManifest WriteAndPruneCheckpoint(ServerConfig config, ModStateStore modApi,
            Action beforeWriteCallback, bool adminBaseline, Action<WorldDatabase> prepareSnapshot,
            bool verifyEmbeddedStop = false)
        {
            // Snapshot, receipt cut, publication and WAL retention must observe one writer order.
            // Avoid a second lock around publish: some validated callers already hold the writer lock.
            lock (_snapshotSync)
            {
                if (Database == null || Checkpoints == null || _disposed) return null;
                long start = Stopwatch.GetTimestamp();
                Wal?.EnsureCheckpointable();
                CompletePeriodicCheckpoint();
                var cut = Capture(config, modApi, beforeWriteCallback, prepareSnapshot,
                    adminBaseline ? CheckpointKind.AdminBaseline :
                    verifyEmbeddedStop ? CheckpointKind.EmbeddedStop : CheckpointKind.Ordinary);
                var published = Publish(cut);
                Settle(published);
                Performance.RecordCheckpointBlocked(Stopwatch.GetTimestamp() - start);
                return published.Manifest;
            }
        }

        /// <summary>
        /// Takes the cut now and leaves the file work to another thread, so the tick, which is the game's
        /// frame for an Embedded host, does not wait for the disk. Until the new generation is published,
        /// the previous one and the whole journal remain the recovery point.
        /// </summary>
        /// <returns>False while the previous periodic save is still being written.</returns>
        internal bool TryBeginPeriodicCheckpoint(ServerConfig config, ModStateStore modApi, Action beforeWriteCallback)
        {
            lock (_snapshotSync)
            {
                if (_periodic != null) return false;
                if (Database == null || Checkpoints == null || _disposed) return true;
                long start = Stopwatch.GetTimestamp();
                var cut = Capture(config, modApi, beforeWriteCallback, null, CheckpointKind.Ordinary);
                _periodic = Task.Factory.StartNew(() => Publish(cut, periodic: true), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                _periodicBlockedTicks = Stopwatch.GetTimestamp() - start;
                return true;
            }
        }

        /// <summary>Applies a finished save. Only a proven, unchanged recovery cut may fail softly.</summary>
        internal GenerationManifest TakeFinishedPeriodicCheckpoint() => TakeFinishedPeriodicCheckpoint(out _);

        internal GenerationManifest TakeFinishedPeriodicCheckpoint(out bool retryDeferred)
        {
            lock (_snapshotSync)
            {
                retryDeferred = false;
                return _periodic != null && _periodic.IsCompleted ? SettlePeriodic(out retryDeferred) : null;
            }
        }

        private GenerationManifest SettlePeriodic(out bool retryDeferred)
        {
            long start = Stopwatch.GetTimestamp();
            var published = _periodic.Result; // Waits for a running save. Publish itself never throws.
            _periodic = null;
            retryDeferred = false;
            if (published.RecoverableFailure != null)
            {
                Wal?.EnsureCheckpointable();
                if (Database == null || Wal == null || Wal.LastOperationId != Database.LastOperationId)
                    throw new InvalidOperationException("Cannot continue with an unapplied WAL operation.", published.RecoverableFailure);
                Log("[Save] Periodic checkpoint failed before publication; will retry: " + published.RecoverableFailure.Message);
                retryDeferred = true;
            }
            else Settle(published);
            Performance.RecordCheckpointBlocked(_periodicBlockedTicks + Stopwatch.GetTimestamp() - start);
            return published.Manifest;
        }

        /// <summary>
        /// Waits for a running periodic save, because the caller needs the newest cut on disk. An ordinary
        /// failure is only logged: the caller's own save follows and reports its own result.
        /// </summary>
        internal GenerationManifest CompletePeriodicCheckpoint()
        {
            lock (_snapshotSync)
            {
                if (_periodic == null) return null;
                try { return SettlePeriodic(out _); }
                catch (Exception e) when (!(e is WalRecoveryRequiredException) && !(e is CheckpointPublicationUncertainException))
                {
                    Log("[Save] Periodic checkpoint failed: " + e.Message);
                    return null;
                }
            }
        }

        private CapturedCheckpoint Capture(ServerConfig config, ModStateStore modApi, Action beforeWriteCallback,
            Action<WorldDatabase> prepareSnapshot, CheckpointKind kind)
        {
            Wal?.EnsureCheckpointable();
            long start = Stopwatch.GetTimestamp();
            beforeWriteCallback?.Invoke();
            modApi?.PruneOrphanedState(Database);
            modApi?.SaveToSidecar(Database);
            Wal?.EnsureCheckpointable();
            if (Wal != null && Wal.LastOperationId != Database.LastOperationId)
                throw new InvalidOperationException("Cannot checkpoint an unapplied WAL operation.");
            var snapshot = Database.CloneCommittedSnapshot();
            prepareSnapshot?.Invoke(snapshot);
            return new CapturedCheckpoint
            {
                World = snapshot, Receipts = Receipts.Snapshot(), Kind = kind,
                KeepGenerations = config.CheckpointKeepGenerations,
                RetainTenMinSlots = config.CheckpointRetainTenMinSlots,
                Started = start, Captured = Stopwatch.GetTimestamp(),
            };
        }

        // May run on another thread: it uses the cut and the checkpoint files, never the live world, the WAL or the log.
        private PublishedCheckpoint Publish(CapturedCheckpoint cut, bool periodic = false)
        {
            var result = new PublishedCheckpoint { Cut = cut };
            try
            {
                long previousVerifyTicks = Checkpoints.VerificationTicks;
                result.Manifest = cut.Kind == CheckpointKind.AdminBaseline ? Checkpoints.WriteAdminBaseline(cut.World, cut.Receipts) :
                    cut.Kind == CheckpointKind.EmbeddedStop ? Checkpoints.WriteEmbeddedMenuStopCheckpoint(cut.World, cut.Receipts) :
                    periodic ? Checkpoints.WritePeriodicCheckpoint(cut.World, cut.Receipts, out result.RecoverableFailure) :
                    Checkpoints.WriteCheckpoint(cut.World, cut.Receipts);
                if (result.RecoverableFailure != null) return result; // No retention/prune without a publication.
                result.Written = result.Pruned = Stopwatch.GetTimestamp();
                // Retention also verifies generations. Its verification belongs in
                // prune time, not in the write-phase subtraction.
                result.WriteVerificationTicks = Checkpoints.VerificationTicks - previousVerifyTicks;
                if (cut.KeepGenerations > 0)
                {
                    try { Checkpoints.PruneOldGenerations(cut.KeepGenerations, out result.MinRetainedOperation, cut.RetainTenMinSlots); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        // Retention is housekeeping, not the durability of an already published checkpoint.
                        result.RetentionFailure = e;
                        result.MinRetainedOperation = 0UL;
                    }
                    result.Pruned = Stopwatch.GetTimestamp();
                }
            }
            catch (Exception e) { result.Failure = e; }
            return result;
        }

        private void Settle(PublishedCheckpoint published)
        {
            // Both pointers and the WAL must survive an uncertain rename.
            // Reuse the normal writer recovery gate: no retention, retry,
            // outputs, plugin reads or gameplay until a verified reopen.
            if (published.Failure is CheckpointPublicationUncertainException uncertain && Wal != null)
                throw Wal.RequireRecoveryForCheckpointPublication(uncertain);
            if (published.Failure != null) ExceptionDispatchInfo.Capture(published.Failure).Throw();
            var retentionFailure = published.RetentionFailure;
            if (published.MinRetainedOperation > 0UL)
            {
                try { Wal?.PruneCoveredSegments(published.MinRetainedOperation); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { retentionFailure = e; }
            }
            if (retentionFailure != null)
                Log("[Save] Checkpoint published; retention cleanup failed: " + retentionFailure.Message);
            Performance.RecordCheckpoint(published.Cut.Started, published.Cut.Captured, published.Written, published.Pruned,
                published.WriteVerificationTicks, published.Cut.Kind == CheckpointKind.AdminBaseline);
        }

        private void Log(string line)
        {
            try { _log?.Invoke(line); } catch { }
        }

        // The checkpoint is named by its manifest; the operations after it are only in the journal files.
        private static string StoredStateKey(string world, GenerationManifest checkpoint,
            IReadOnlyDictionary<string, string> dependencies, string recoveryPointers)
        {
            var state = new StringBuilder(checkpoint.DurableFingerprint()).Append('\n').Append(recoveryPointers);
            string journal = Path.Combine(world, "operations");
            if (Directory.Exists(journal))
                foreach (string file in Directory.GetFiles(journal).OrderBy(f => f, StringComparer.Ordinal))
                    using (var stream = File.OpenRead(file))
                    using (var hash = SHA256.Create())
                        state.Append('\n').Append(Path.GetFileName(file)).Append(' ').Append(IdentityCrypto.ToHex(hash.ComputeHash(stream)));
            foreach (var dependency in dependencies.OrderBy(p => p.Key, StringComparer.Ordinal))
                state.Append('\n').Append(dependency.Key).Append(' ').Append(dependency.Value);
            return CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(state.ToString())).Substring(0, 32);
        }

        private static bool IsRollbackCut(string copy, GenerationManifest expected, string expectedPointers)
        {
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(copy, out var world, out _, out var verified) ||
                verified.DurableFingerprint() != expected.DurableFingerprint() ||
                verified.VerifiedWorldStateVersion != expected.VerifiedWorldStateVersion) return false;
            try
            {
                CheckpointWriter.ReadCheckpointTemplate(copy, verified, out _);
                CheckpointWriter.RollbackCatalogFiles(copy, world, verified, out var actualPointers);
                return actualPointers == expectedPointers;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException) { return false; }
        }

        internal static void BackupBeforeUpgrade(string world, GenerationManifest expected, string reason = null)
        {
            string source = Path.GetFullPath(world).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(source);
            if (string.IsNullOrEmpty(parent))
                throw new IOException("Cannot create pre-upgrade backup beside the world root.");
            string name = Path.GetFileName(source) + ".before-" + (reason ?? "v" +
                WorldDatabase.CurrentSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "-";
            string unique = Guid.NewGuid().ToString("N");
            string target = Path.Combine(CheckpointWriter.UpgradeBackupParent(source), name + unique);
            string staging = target + ".partial";
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(source, out var saved, out _, out var selected) ||
                selected.DurableFingerprint() != expected.DurableFingerprint())
                throw new IOException("Cannot verify the checkpoint to be backed up before upgrade.");
            var dependencies = CheckpointWriter.RollbackCatalogFiles(source, saved, selected, out var recoveryPointers);
            if (reason != null)
            {
                // A start that fails later runs again and again: copy each state of the world once.
                string key = StoredStateKey(source, expected, dependencies, recoveryPointers);
                string prefix = Path.Combine(Path.GetDirectoryName(target), name + key);
                for (int replacement = 0; ; ++replacement)
                {
                    string known = replacement == 0 ? prefix : prefix + ".repair-" +
                        replacement.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (!Directory.Exists(known) && !File.Exists(known)) { target = known; break; }
                    if (Directory.Exists(known) && IsRollbackCut(known, expected, recoveryPointers) &&
                        StoredStateKey(known, expected, dependencies, recoveryPointers) == key) return;
                }
            }
            string[] rootFiles = { "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak", "template.save", CheckpointWriter.Pro6TemplateName };
            Directory.CreateDirectory(staging);

            void CopyFile(string file, string dest)
            {
                if (!CheckpointWriter.IsRegularCheckpointEntry(file))
                    throw new IOException("Cannot verify linked checkpoint or operations file.");
                using (var a = File.OpenRead(file))
                using (var b = new FileStream(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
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

            void Copy(string dir, string dest)
            {
                if (dir != source && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cannot verify linked checkpoint or operations directory.");
                foreach (string file in Directory.GetFiles(dir))
                {
                    if (dir == source && !rootFiles.Contains(Path.GetFileName(file))) continue;
                    CopyFile(file, Path.Combine(dest, Path.GetFileName(file)));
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
                foreach (string relative in dependencies.Keys)
                {
                    string dest = Path.Combine(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    CopyFile(Path.Combine(source, relative), dest);
                }
                if (!IsRollbackCut(staging, expected, recoveryPointers))
                    throw new InvalidDataException("Pre-upgrade backup must reopen the same checkpoint, template and pinned catalogs.");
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
            // The folder stays locked until a running save has finished with it.
            try { _periodic?.Wait(); } catch { }
            try { Wal?.Dispose(); } catch { }
            try { Checkpoints?.Dispose(); } catch { }
        }
    }
}
