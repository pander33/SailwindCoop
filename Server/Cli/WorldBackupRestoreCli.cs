using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static class WorldBackupRestoreCli
    {
        internal static int Run(ServerCliOptions options)
        {
            try
            {
                if (options.WorldArg == null || options.RestoreBackupPath == null ||
                    options.ConfigArg != null || options.ExportTransferPath != null || options.TransferWorldOnly ||
                    options.TransferOwner != Guid.Empty || options.ImportSaveArg != null || options.RpcId != null ||
                    options.InspectSavePath != null || options.InspectSaveJsonPath != null ||
                    options.InspectWorldJsonDir != null || options.ResetPlayerArg != null ||
                    options.SmokeBoot || options.PortOverride.HasValue || options.RegionOverride.HasValue ||
                    options.MaxClientsOverride.HasValue || options.BindOverride != null || options.NameOverride != null ||
                    options.PasscodeOverride != null || options.StatusFileArg != null)
                    throw new ArgumentException("Supply only --restore-backup <archive.zip> --world <new-directory>.");
                var result = Restore(options.RestoreBackupPath, options.WorldArg);
                Console.WriteLine("Restored " + result.WorldId + " checkpoint " + result.Generation +
                    " to " + options.WorldArg + ". No server was started.");
                return 0;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                ex is ArgumentException || ex is UnauthorizedAccessException || ex is System.Text.Json.JsonException)
            {
                Console.Error.WriteLine("Backup restore failed: " + ex.Message);
                return 3;
            }
        }

        internal static GenerationManifest Restore(string archivePath, string destination)
        {
            string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            string parent = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(parent)) throw new ArgumentException("A new destination directory is required.");
            for (var dir = new DirectoryInfo(parent); dir != null; dir = dir.Parent)
            {
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Destination parent directories must exist and must not be links.");
                if (File.Exists(Path.Combine(dir.FullName, "current.manifest")) ||
                    File.Exists(Path.Combine(dir.FullName, "world.lock")))
                    throw new IOException("Restore outside existing world directories.");
            }
            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException("The restore destination already exists. Choose a new directory.");
            if ((File.GetAttributes(archivePath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The archive must not be a link.");

            using var zip = ZipFile.OpenRead(archivePath);
            var recovery = WorldBackupArchiveContract.ReadRecoveryPoint(zip);
            var manifest = recovery.Manifest;
            string prefix = recovery.Prefix, template = recovery.Template;
            var rows = recovery.Entries;
            var atomic = recovery.Atomic;

            // The common archive preflight verified every name and its payload
            // against the checkpoint and its pins, before creating anything.
            string stage = Path.Combine(parent, ".crew-restore-" + Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(stage);
            else Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try
            {
                // No archive-provided path is ever passed to the filesystem
                // unless it exactly matches a fixed name or the pinned revision.
                void Extract(string name, ZipArchiveEntry entry)
                {
                    string path = Path.Combine(stage, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using var input = entry.Open();
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    CopyExact(input, output, entry.Length);
                    output.Flush(true);
                }
                foreach (var row in rows) Extract(row.Key, row.Value);
                if (!File.ReadAllBytes(Path.Combine(stage, prefix + "manifest.json")).SequenceEqual(recovery.PointerBytes) ||
                    !CheckpointWriter.TryLoadCurrentValidReadOnly(stage, out var db, out var savedReceipts, out var verified) ||
                    db.WorldId != manifest.WorldId || db.WorldEpoch == 0 ||
                    db.LastOperationId != manifest.LastOperationId || db.ServerTick != manifest.ServerTick ||
                    verified.VerifiedWorldStateVersion != manifest.SchemaVersion)
                    throw new InvalidDataException("Backup checkpoint or layout verification failed.");

                VerifyHash(stage, template, manifest.TemplateSha256);
                VerifyCatalog(stage, db, WorldContentCatalog.PinKey, WorldContentCatalog.FileName, binary: true);
                VerifyCatalog(stage, db, CargoTradeCatalog.PinKey, CargoTradeCatalog.FileName);
                VerifyCatalog(stage, db, CargoCarrierFeeCatalog.PinKey, CargoCarrierFeeCatalog.FileName);
                // This is a point-in-time checkpoint, not a World Pack: open stakes are valid here.
                // Check the whole Dice cut before either publication path, without opening a WAL or refunding it.
                new EconomyEngine(db, new ReceiptCache(), isSingleCrewMode: false, readOnlyMode: true).ValidateDiceStorage();
                if ((db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)
                {
                    // A point-in-time backup is not a continuous one-writer transfer. Publish only a
                    // fresh destination with both fallback generations on its distinct lineage.
                    WalTransactionService.CreateStandardReplayRouter(db, null, new ReceiptCache(), null, null, true);
                    var fork = AtomicIntentWal.ForkVerifiedHistoricalSnapshot(db, verified.Generation, verified.LastOperationId);
                    string forkDir = Path.Combine(stage, "historical-fork");
                    using (var writer = new CheckpointWriter(forkDir))
                    {
                        writer.AcquireWorldLock(); writer.CreateFreshDurableCommandLayout(fork.RequiredDurableFeatures);
                        File.Copy(Path.Combine(stage, template), Path.Combine(forkDir, template));
                        writer.LoadCheckpointTemplate(verified);
                        foreach (string file in new[] { WorldContentCatalog.FileName, CargoTradeCatalog.FileName, CargoCarrierFeeCatalog.FileName })
                            if (File.Exists(Path.Combine(stage, file))) File.Copy(Path.Combine(stage, file), Path.Combine(forkDir, file));
                        if (atomic != null)
                            foreach (var reference in atomic.References)
                                AtomicCatalogPackStore.Stage(forkDir,
                                    AtomicCatalogPackStore.ReadSelected(stage, reference.Revision, reference.Pin));
                        writer.WriteAdminBaseline(fork, savedReceipts);
                    }
                    // The ZIP input is already verified within the transfer cap. The local fork
                    // legitimately adds parent provenance to its now larger checkpoint.
                    if (!CheckpointWriter.TryLoadActivatedCurrentReadOnly(forkDir, out var published, out _, out var fresh) ||
                        published.LastOperationId != verified.LastOperationId || published.WorldId != db.WorldId || published.WorldEpoch != db.WorldEpoch ||
                        AtomicIntentWal.ReadLineage(published) != AtomicIntentWal.ReadLineage(fork) ||
                        !AtomicIntentWal.TryReadParent(published, AtomicIntentWal.ReadLineage(fork), out var parentCut) ||
                        parentCut.ParentLineage != AtomicIntentWal.ReadLineage(db) || parentCut.ParentCut != verified.LastOperationId ||
                        parentCut.Generation != verified.Generation) throw new InvalidDataException("Historical fork provenance verification failed.");
                    WalTransactionService.CreateStandardReplayRouter(published, null, new ReceiptCache(), null, null, true);
                    AtomicSaveFile.MoveDirectory(forkDir, target);
                    return fresh;
                }
                AtomicSaveFile.MoveDirectory(stage, target); // Atomic publication in the same parent; never replaces a directory.
                return verified;
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            }
        }

        private static void CopyExact(Stream input, Stream output, long size)
        {
            var buf = new byte[65536];
            while (size > 0)
            {
                int read = input.Read(buf, 0, (int)Math.Min(buf.Length, size));
                if (read == 0) throw new InvalidDataException("Truncated backup entry.");
                output.Write(buf, 0, read);
                size -= read;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("Oversized backup entry.");
        }

        private static void VerifyHash(string stage, string file, string expected)
        {
            using var source = File.OpenRead(Path.Combine(stage, file));
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(source)), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup checksum mismatch: " + file);
        }

        private static void VerifyCatalog(string stage, WorldDatabase db, string key, string file, bool binary = false)
        {
            bool exists = File.Exists(Path.Combine(stage, file));
            if (!db.Sidecars.TryGetValue(key, out var pin))
            {
                if (exists) throw new InvalidDataException("Unexpected unpinned catalog: " + file);
                return;
            }
            if (!exists || pin == null || pin.Length != (binary ? 32 : 64))
                throw new InvalidDataException("Missing or invalid checkpoint catalog: " + file);
            VerifyHash(stage, file, binary ? Convert.ToHexString(pin) : Encoding.ASCII.GetString(pin));
        }
    }
}
