using System;
using System.IO;
using System.Security.Cryptography;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Read-side of a portable world transfer. Works on a stopped world or a complete,
    /// immutable administrative copy. Never initializes or repairs storage.
    /// </summary>
    internal static partial class PortableWorldTransfer
    {
        internal sealed class Snapshot
        {
            public WorldDatabase Database { get; set; }
            public GenerationManifest Manifest { get; set; }
            public ulong ThroughOperationId { get; set; }
        }

        public static Snapshot ReadSnapshot(string sourceWorldDir, ServerConfig config)
        {
            if (string.IsNullOrWhiteSpace(sourceWorldDir))
                throw new ArgumentException("An explicit source world directory is required.", nameof(sourceWorldDir));
            string worldDir = Path.GetFullPath(sourceWorldDir);
            if (!Directory.Exists(worldDir))
                throw new DirectoryNotFoundException("The selected world directory does not exist.");
            for (DirectoryInfo p = new DirectoryInfo(worldDir); p != null; p = p.Parent)
                if ((p.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Transfer source folders must not be links.");
            string lockPath = Path.Combine(worldDir, "world.lock");
            if (!File.Exists(lockPath))
                throw new InvalidDataException("A world lock from the source world is required. Stop the server and use a complete copy.");

            if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The selected world lock must not be a link.");

            // Hold the real checkpoint lock inode for the entire read: do not create or
            // rewrite it (CheckpointWriter.AcquireWorldLock is intentionally writable).
            // FileShare.None rejects both existing and new cooperating world writers.
            using (var readLease = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                CheckpointWriter.RequireNoPendingReplacement(worldDir);
                if (!CheckpointWriter.TryLoadCurrentValidReadOnly(worldDir, out var db, out var savedReceipts, out var manifest))
                    throw new InvalidDataException("Cannot verify current world checkpoint and its catalog dependencies. Recover the stopped world explicitly before exporting.");
                if (string.IsNullOrEmpty(db.WorldId) || !string.Equals(db.WorldId, manifest.WorldId, StringComparison.Ordinal) ||
                    db.WorldEpoch == 0 || db.LastOperationId != manifest.LastOperationId || db.ServerTick != manifest.ServerTick)
                    throw new InvalidDataException("World identity or operation watermark does not match the current checkpoint.");
                ServerConfig cfg = config ?? new ServerConfig();
                if (!ServerConfig.IsPlaceholderOrEmptyWorldId(cfg.WorldId) &&
                    !string.Equals(cfg.WorldId, db.WorldId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Selected configuration is for a different world.");

                // Verify template integrity without opening it as a save or exposing it to output.
                string templatePath = CheckpointWriter.TemplatePath(worldDir);
                if ((File.GetAttributes(templatePath) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The selected template must not be a link.");
                using (var template = new FileStream(templatePath, FileMode.Open,
                    FileAccess.Read, FileShare.Read))
                using (var sha = SHA256.Create())
                {
                    if (template.Length == 0 || template.Length > 128L * 1024 * 1024)
                        throw new InvalidDataException("The template is empty or outside transfer bounds.");
                    string actual = BitConverter.ToString(sha.ComputeHash(template)).Replace("-", "");
                    if (!string.Equals(actual, manifest.TemplateSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Template checksum does not match the current checkpoint.");
                }

                var replay = WalJournal.ScanReadOnlyForTransfer(worldDir, manifest.LastOperationId);
                var receipts = new ReceiptCache(cfg.ReceiptRetentionCount, cfg.ReceiptRetentionHours);
                foreach (var receipt in savedReceipts) receipts.Add(receipt);
                var economy = new EconomyEngine(db, receipts, cfg.IsSingleCrewMode, readOnlyMode: true);
                var modApi = new ModStateStore(db, economy, null, receipts, cfg, null);
                var transaction = WalTransactionService.CreateStandardReplayRouter(db, null, receipts, economy, modApi, readOnlyMode: true);
                transaction.StrictTransferReplay = true;
                ulong through = replay.Count > 0 ? replay[replay.Count - 1].OperationId : manifest.LastOperationId;
                if (transaction.ReplayAll(replay) != replay.Count || db.LastOperationId != through)
                    throw new InvalidDataException("Operation replay did not reach the expected watermark.");
                if (economy.HasUnsettledDiceEscrow())
                    throw new InvalidDataException("Finish or refund outstanding dice stakes before preparing a transfer.");

                return new Snapshot { Database = db, Manifest = manifest, ThroughOperationId = through };
            }
        }
    }
}
