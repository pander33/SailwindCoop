using System;
using System.Collections.Generic;
using System.Globalization;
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
        private const long MaxFileBytes = 128L * 1024 * 1024;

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
            if (zip.Entries.Count < 7 || zip.Entries.Count > 11 + AtomicCatalogCheckpoint.MaxReferences)
                throw new InvalidDataException("This is not a single-checkpoint server backup.");
            var rows = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var e in zip.Entries)
            {
                int unixType = (e.ExternalAttributes >> 16) & 0xF000;
                if (e.Length <= 0 || e.Length > MaxFileBytes || unixType == 0xA000 ||
                    !rows.TryAdd(e.FullName, e))
                    throw new InvalidDataException("Invalid or duplicate backup entry.");
            }
            if (!rows.TryGetValue("current.manifest", out var pointer) || pointer.Length > 64 * 1024)
                throw new InvalidDataException("Invalid backup manifest.");
            byte[] pointerBytes;
            using (var stream = pointer.Open())
            using (var buffer = new MemoryStream())
            {
                CopyExact(stream, buffer, pointer.Length);
                pointerBytes = buffer.ToArray();
            }

            // Server-generated manifests are flat. Bound parse depth before the
            // shared serializer sees bytes supplied by an offline archive.
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(pointerBytes,
                    new System.Text.Json.JsonDocumentOptions { MaxDepth = 2 });
                if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    json.RootElement.EnumerateObject().Any(p => p.Value.ValueKind ==
                        System.Text.Json.JsonValueKind.Object || p.Value.ValueKind == System.Text.Json.JsonValueKind.Array))
                    throw new InvalidDataException("Invalid backup manifest shape.");
            }
            catch (System.Text.Json.JsonException ex) { throw new InvalidDataException("Invalid backup manifest JSON.", ex); }
            var manifest = GenerationManifest.FromJson(Encoding.UTF8.GetString(pointerBytes));
            if (manifest == null || manifest.Generation <= 0 || string.IsNullOrWhiteSpace(manifest.WorldId))
                throw new InvalidDataException("Invalid backup checkpoint identity.");
            AdminLabFence.RequireOrdinary(manifest.RequiredDurableFeatures);
            // Legacy checkpoint loading permits optional hashes for old worlds. This
            // restore format is produced only by the current backup writer; do not
            // silently discard packed sidecars or skip verification of any payload.
            if (!IsSha256(manifest.WorldStateSha256) || !IsSha256(manifest.ProfilesSha256) ||
                !IsSha256(manifest.MarketsSha256) || !IsSha256(manifest.SidecarsSha256) ||
                !IsSha256(manifest.TemplateSha256))
                throw new InvalidDataException("Backup manifest is missing a valid checkpoint checksum.");
            string prefix = "generations/" + manifest.Generation.ToString("D6", CultureInfo.InvariantCulture) + "/";
            string template = rows.ContainsKey(CheckpointWriter.Pro6TemplateName)
                ? CheckpointWriter.Pro6TemplateName : "template.save";
            var required = new HashSet<string>(StringComparer.Ordinal)
            {
                "current.manifest", template, prefix + "manifest.json", prefix + "world-state.bin",
                prefix + "profiles.bin", prefix + "markets.bin", prefix + "sidecars/sidecars.pack",
            };
            var permitted = new HashSet<string>(required, StringComparer.Ordinal)
            {
                CheckpointWriter.DurableCommandArchiveMarker, WorldContentCatalog.FileName,
                CargoTradeCatalog.FileName, CargoCarrierFeeCatalog.FileName,
            };
            bool hasAtomicCatalog = AtomicCatalogCheckpoint.IsRequired(manifest.RequiredDurableFeatures);
            if ((!hasAtomicCatalog && rows.Keys.Any(name => !permitted.Contains(name))) ||
                required.Any(name => !rows.ContainsKey(name)) ||
                rows[prefix + "manifest.json"].Length != pointerBytes.Length ||
                rows.TryGetValue(CheckpointWriter.DurableCommandArchiveMarker, out var marker) && marker.Length > 1024)
                throw new InvalidDataException("Unexpected or missing backup entry.");

            // Copy only fixed checkpoint names until the verified generation
            // sidecar identifies the exact, bounded content entries to extract.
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
                AtomicCatalogCheckpoint atomic = null;
                string sidecarPack = prefix + "sidecars/sidecars.pack";
                if (hasAtomicCatalog)
                {
                    // Establish the exact additional names using only the verified
                    // sidecar pack, before writing any other generation entries.
                    Extract(sidecarPack, rows[sidecarPack]);
                    var sidecars = CheckpointWriter.ReadPinnedCheckpointSidecars(stage, manifest);
                    atomic = AtomicCatalogCheckpoint.Read(manifest.RequiredDurableFeatures, sidecars);
                    if (rows.Keys.Any(name => !permitted.Contains(name) &&
                        !atomic.References.Any(r => r.RelativePath == name)))
                        throw new InvalidDataException("Unexpected backup entry.");
                    foreach (var reference in atomic.References)
                    {
                        string name = reference.RelativePath;
                        if (!rows.TryGetValue(name, out var entry) || entry.Length > AtomicCatalogManifestV1.MaxEncodedBytes)
                            throw new InvalidDataException("Missing or oversized checkpoint atomic catalog: " + name);
                        Extract(name, entry);
                    }
                }
                foreach (var name in permitted)
                    if ((!hasAtomicCatalog || name != sidecarPack) && rows.TryGetValue(name, out var entry)) Extract(name, entry);
                if (!File.ReadAllBytes(Path.Combine(stage, prefix + "manifest.json")).SequenceEqual(pointerBytes) ||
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
                    if (!CheckpointWriter.TryLoadCurrentValidReadOnly(forkDir, out var published, out _, out var fresh) ||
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

        private static bool IsSha256(string value) =>
            value?.Length == 64 && value.All(Uri.IsHexDigit);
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
