using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;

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

        public GenerationManifest WriteAndPruneCheckpoint(
            ServerConfig config,
            ModStateStore modApi,
            Action beforeWriteCallback = null,
            bool adminBaseline = false)
        {
            if (Database == null || Checkpoints == null || _disposed) return null;
            long start = Stopwatch.GetTimestamp();
            beforeWriteCallback?.Invoke();
            modApi?.PruneOrphanedState(Database);
            modApi?.SaveToSidecar(Database);
            var snapshot = Database.CloneSnapshot();
            var receipts = Receipts.Snapshot();
            long snapshotDone = Stopwatch.GetTimestamp();
            long previousVerifyTicks = Checkpoints.VerificationTicks;
            GenerationManifest manifest = adminBaseline
                ? Checkpoints.WriteAdminBaseline(snapshot, receipts)
                : Checkpoints.WriteCheckpoint(snapshot, receipts);
            long written = Stopwatch.GetTimestamp();
            if (config.CheckpointKeepGenerations > 0)
            {
                Checkpoints.PruneOldGenerations(config.CheckpointKeepGenerations, out ulong minRetainedOpId);
                if (minRetainedOpId > 0UL)
                    Wal?.PruneCoveredSegments(minRetainedOpId);
            }
            Performance.RecordCheckpoint(start, snapshotDone, written, Stopwatch.GetTimestamp(),
                Checkpoints.VerificationTicks - previousVerifyTicks, adminBaseline);
            return manifest;
        }

        public static void BackupBeforeUpgrade(string world)
        {
            string target = world.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                ".before-v6-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(target);
            void Copy(string dir, string dest)
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    if (dir == world && !new[] { "current.manifest", "previous.manifest", "template.save" }.Contains(Path.GetFileName(file))) continue;
                    if (Path.GetFileName(file) == "world.lock" || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    string copy = Path.Combine(dest, Path.GetFileName(file));
                    File.Copy(file, copy);
                    using (var hash = SHA256.Create())
                    using (var a = File.OpenRead(file))
                    using (var b = File.OpenRead(copy))
                        if (!hash.ComputeHash(a).SequenceEqual(hash.ComputeHash(b))) throw new IOException("Backup verification failed");
                }
                foreach (string child in Directory.GetDirectories(dir))
                {
                    if (dir == world && Path.GetFileName(child) != "generations" && Path.GetFileName(child) != "operations") continue;
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    string next = Path.Combine(dest, Path.GetFileName(child));
                    Directory.CreateDirectory(next);
                    Copy(child, next);
                }
            }
            Copy(world, target);
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(target, out _, out _, out _))
                throw new InvalidDataException("Pre-upgrade checkpoint verification failed");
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
