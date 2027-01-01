using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    // Called only on the host loop. The worker borrows no mutable host state:
    // handles pin one published checkpoint even if generation pruning runs later.
    internal sealed class WorldBackupService : IDisposable
    {
        private readonly WorldServerHost _host;
        private readonly Action<string> _info;
        private readonly Action<string> _error;
        private readonly long _intervalMs;
        private long _nextMs;
        private Task _worker = Task.CompletedTask;

        internal WorldBackupService(WorldServerHost host, Action<string> info, Action<string> error)
        {
            _host = host;
            _info = info;
            _error = error;
            _intervalMs = AdminLabFence.IsLab(host.Database) ? 0 : Math.Max(0, host.Config.BackupIntervalMinutes) * 60000L;
            _nextMs = _intervalMs;
        }

        internal void Tick(long elapsedMs)
        {
            if (_intervalMs == 0 || elapsedMs < _nextMs || !_worker.IsCompleted) return;
            _nextMs = elapsedMs + _intervalMs;
            Request();
        }

        internal Action BeforeArchivePublicationForTest { get; set; }

        internal void Request()
        {
            // Fresh checkpoint and captured catalog pins must come from the same closed cut.
            lock (_host.WalTx.SyncRoot) RequestLocked();
        }

        private void RequestLocked()
        {
            if (AdminLabFence.IsLab(_host.Database)) { _error(AdminLabFence.Refusal); return; }
            if (!_worker.IsCompleted)
            {
                _info("Backup already in progress.");
                return;
            }

            var inputs = new List<(string Name, Stream Source, string Hash)>();
            try
            {
                _host.WalTx.EnsureCommittedCutLocked();
                string world = _host.Storage.WorldDirectory;
                string dir = Path.Combine(world, "backups");
                Directory.CreateDirectory(dir);
                RequireRegular(dir);
                long before = _host.Checkpoints.CurrentGeneration;
                _host.ExecuteAdminCommand("save");
                // Saving can synchronously notify a plugin that commits another operation.
                // A healthy next cut is not part of this archive and is not an error.
                _host.WalTx.EnsureCommittedCutLocked();
                long generation = _host.Checkpoints.CurrentGeneration;
                if (generation <= before) throw new IOException("No fresh checkpoint.");

                string pointer = Path.Combine(world, "current.manifest");
                RequireRegular(pointer);
                byte[] bytes;
                using (var source = File.OpenRead(pointer))
                {
                    long length = source.Length;
                    WorldBackupArchiveContract.RequireEntrySize("current.manifest", length);
                    bytes = new byte[checked((int)length)];
                    source.ReadExactly(bytes);
                    if (source.ReadByte() != -1) throw new InvalidDataException("Checkpoint manifest changed during backup.");
                }
                var manifest = GenerationManifest.FromJson(Encoding.UTF8.GetString(bytes));
                if (manifest.Generation != generation || manifest.WorldId != _host.Database.WorldId ||
                    manifest.SchemaVersion != _host.Database.SchemaVersion ||
                    manifest.LastOperationId > _host.Database.LastOperationId ||
                    manifest.RequiredDurableFeatures != _host.Database.RequiredDurableFeatures)
                    throw new InvalidDataException("Checkpoint changed during backup.");
                string prefix = "generations/" + generation.ToString("D6", CultureInfo.InvariantCulture) + "/";
                RequireRegular(Path.Combine(world, "generations"));
                RequireRegular(Path.Combine(world, prefix.TrimEnd('/')));
                RequireRegular(Path.Combine(world, prefix + "sidecars"));

                void AddInput(string entryName, Stream source, string hash)
                {
                    inputs.Add((entryName, source, hash)); // release it on a failed preflight too
                    WorldBackupArchiveContract.RequireEntrySize(entryName, source.Length);
                }

                void Capture(string name, string hash)
                {
                    string file = Path.Combine(world, name);
                    RequireRegular(file);
                    var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    AddInput(name, stream, hash);
                }

                string pointerHash = Convert.ToHexString(SHA256.HashData(bytes));
                AddInput("current.manifest", new MemoryStream(bytes, false), pointerHash);
                AddInput(prefix + "manifest.json", new MemoryStream(bytes, false), pointerHash);
                if (_host.Database.IsDurableCommandWorld)
                {
                    byte[] marker = CheckpointWriter.ReadVerifiedDurableCommandMarker(world);
                    // An interrupted promotion legitimately leaves the marker ahead of this cut.
                    if (!DurableWorldLayout.MarkerCovers(DurableWorldLayout.Decode(marker), manifest.RequiredDurableFeatures))
                        throw new InvalidDataException("Layout marker changed during backup.");
                    AddInput(CheckpointWriter.DurableCommandArchiveMarker, new MemoryStream(marker, false),
                        Convert.ToHexString(SHA256.HashData(marker)));
                }
                Capture(Path.GetFileName(CheckpointWriter.TemplatePath(world)), manifest.TemplateSha256);
                Capture(prefix + "world-state.bin", manifest.WorldStateSha256);
                Capture(prefix + "profiles.bin", manifest.ProfilesSha256);
                Capture(prefix + "markets.bin", manifest.MarketsSha256);
                Capture(prefix + "sidecars/sidecars.pack", manifest.SidecarsSha256);

                // Only whitelisted catalogs pinned by this checkpoint belong in the ZIP.
                // The live DB may have advanced since the file cut was published.
                var sidecars = CheckpointWriter.ReadPinnedCheckpointSidecars(world, manifest);
                if ((manifest.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)
                    AtomicIntentWal.RequireHistoricalForkCapacity(manifest.WorldId, _host.Database.WorldEpoch,
                        manifest.LastOperationId, sidecars);
                void CaptureCatalog(string key, string file, bool binaryPin = false)
                {
                    if (!sidecars.TryGetValue(key, out byte[] pin)) return;
                    if (pin == null || pin.Length != (binaryPin ? 32 : 64))
                        throw new InvalidDataException("Invalid checkpoint catalog pin: " + file);
                    Capture(file, binaryPin ? Convert.ToHexString(pin) : Encoding.ASCII.GetString(pin));
                }
                CaptureCatalog(WorldContentCatalog.PinKey, WorldContentCatalog.FileName, binaryPin: true);
                CaptureCatalog(CargoTradeCatalog.PinKey, CargoTradeCatalog.FileName);
                CaptureCatalog(CargoCarrierFeeCatalog.PinKey, CargoCarrierFeeCatalog.FileName);

                // Re-read the catalog closure in the published generation, not a
                // live provider registry or every pack staged in content/.
                var atomic = AtomicCatalogCheckpoint.Read(manifest.RequiredDurableFeatures, sidecars);
                if (atomic != null)
                {
                    foreach (var reference in atomic.References)
                    {
                        byte[] pack = AtomicCatalogCheckpoint.ReadVerifiedPack(world, reference);
                        AddInput(reference.RelativePath, new MemoryStream(pack, false), reference.Pin);
                    }
                }

                WorldBackupArchiveContract.RequireEntryCount(inputs.Count);
                int keep = Math.Max(1, _host.Config.BackupKeepCount);
                string owner = WorldBackupArchiveContract.Owner(manifest.WorldId);
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
                string name = "world-" + stamp + ".zip";
                if (File.Exists(Path.Combine(dir, name)))
                    name = "world-" + stamp + "-" + generation.ToString(CultureInfo.InvariantCulture) + ".zip";
                _info("Backing up checkpoint " + generation + " to " + name);
                _worker = Task.Run(() =>
                {
                    try
                    {
                        Publish(dir, name, owner, inputs);
                        _info("Backup complete: " + name);
                        try { Rotate(dir, name, owner, keep); }
                        catch (Exception ex) { _error("Backup rotation failed: " + ex.Message); }
                    }
                    catch (Exception ex) { _error("Backup failed: " + ex.Message); }
                    finally { foreach (var input in inputs) input.Source.Dispose(); }
                });
            }
            catch (Exception ex)
            {
                foreach (var input in inputs) input.Source.Dispose();
                _error("Backup failed: " + ex.Message);
            }
        }

        private static void RequireRegular(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Backup paths cannot be links.");
        }

        private void Publish(string dir, string name, string owner,
            List<(string Name, Stream Source, string Hash)> inputs)
        {
            RequireRegular(dir);
            string temp = Path.Combine(dir, "." + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    created = true;
                    using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        archive.Comment = owner + name;
                        foreach (var input in inputs)
                        {
                            using var output = archive.CreateEntry(input.Name, CompressionLevel.Fastest).Open();
                            input.Source.CopyTo(output);
                        }
                    }
                    file.Flush(true);
                    file.Position = 0;
                    using var check = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                    var rows = WorldBackupArchiveContract.ReadEntryTable(check);
                    if (rows.Count != inputs.Count)
                        throw new InvalidDataException("Unexpected backup entry count.");
                    foreach (var input in inputs)
                    {
                        using var data = rows[input.Name].Open();
                        string hash = Convert.ToHexString(SHA256.HashData(data));
                        if (!hash.Equals(input.Hash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Backup checksum mismatch: " + input.Name);
                    }
                }
                BeforeArchivePublicationForTest?.Invoke();
                // Compression only used immutable generation handles. A later fault must not
                // cause a new 'current' archive or retention pruning on the poisoned live host.
                lock (_host.WalTx.SyncRoot)
                {
                    _host.WalTx.EnsureCommittedCutLocked();
                    File.Move(temp, Path.Combine(dir, name)); // same directory, never overwrite
                    created = false;
                }
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }

        private void Rotate(string dir, string newest, string owner, int keep)
        {
            RequireRegular(dir);
            var candidates = new DirectoryInfo(dir).EnumerateFiles("world-*.zip")
                .Where(f => f.Name != newest && (f.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToArray();
            if (candidates.Length < keep) return;

            var retained = new List<ZipArchive>();
            try
            {
                // The new archive is never pruned, even after a clock rollback.
                // Read-only handles keep our checked recovery points from being
                // changed by a cooperating writer until the end of rotation.
                string justPublished = Path.Combine(dir, newest);
                RequireRegular(justPublished);
                var fresh = ZipFile.OpenRead(justPublished);
                retained.Add(fresh); // release it on a failed preflight too
                RequireRecoveryPoint(fresh, owner, newest);
                foreach (var file in candidates)
                {
                    ZipArchive archive = null;
                    bool owned = false, retire = false;
                    long scannedLength = 0;
                    DateTime scannedWrite = default;
                    try
                    {
                        scannedLength = file.Length;
                        scannedWrite = file.LastWriteTimeUtc;
                        archive = ZipFile.OpenRead(file.FullName);
                        if (archive.Comment != owner + file.Name) continue;
                        owned = true;
                        if (retained.Count < keep)
                        {
                            RequireRecoveryPoint(archive, owner, file.Name);
                            retained.Add(archive);
                            archive = null;
                        }
                        else
                        {
                            // Once the requested number of verified recovery points
                            // is pinned, there is no need to decompress the remaining
                            // older checkpoints. Still verify their ownership.
                            var manifest = WorldBackupArchiveContract.ReadManifest(
                                WorldBackupArchiveContract.ReadEntryTable(archive), out _);
                            if (WorldBackupArchiveContract.Owner(manifest.WorldId) == owner)
                                retire = true;
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                        ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
                    {
                        if (owned) _error("Backup retained but not counted as recoverable: " + file.Name + ": " + ex.Message);
                    }
                    finally { archive?.Dispose(); }
                    if (!retire) continue;

                    // ZIP I/O above runs on the background worker outside the WAL
                    // lock. Keep the existing live recovery gate around deletion.
                    lock (_host.WalTx.SyncRoot)
                    {
                        _host.WalTx.EnsureCommittedCutLocked();
                        // Do not unlink a replacement that appeared while this
                        // worker was reading the archive in the shared folder.
                        file.Refresh();
                        if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                            file.Length == scannedLength && file.LastWriteTimeUtc == scannedWrite)
                            file.Delete();
                    }
                }
            }
            finally { foreach (var archive in retained) archive.Dispose(); }
        }

        private static void RequireRecoveryPoint(ZipArchive archive, string owner, string name)
        {
            if (archive.Comment != owner + name) throw new InvalidDataException("Backup owner changed.");
            var point = WorldBackupArchiveContract.ReadRecoveryPoint(archive);
            if (WorldBackupArchiveContract.Owner(point.Manifest.WorldId) != owner)
                throw new InvalidDataException("Backup checkpoint belongs to a different world.");
        }

        public void Dispose() => _worker.GetAwaiter().GetResult();
    }
}
