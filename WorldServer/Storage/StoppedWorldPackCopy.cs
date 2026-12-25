using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // Builds one private, current-cut image using the existing checkpoint and
    // WAL files. It is not a historical backup or permission to run both worlds.
    internal sealed class StoppedWorldPackCopy
    {
        private const long PayloadLimit = 128L * 1024 * 1024;
        private const long JournalLimit = 512L * 1024 * 1024;
        private const string ConfigName = "server.config.json";
        private const string PointerName = "current.manifest";
        private const string StageFence = "SailwindCoop offline World Pack stage v1\n";
        internal static byte[] NewStageFenceBytes() => Encoding.UTF8.GetBytes(StageFence);
        private readonly string _source, _stage;
        private readonly List<string> _directories = new List<string>();
        private readonly List<Written> _written = new List<Written>();
        private string[] _segments;
        private string _sourceConfigDigest, _stagedConfigDigest;
        private bool _madeLock;

        private sealed class Written
        {
            internal string Relative, Digest;
            internal bool CheckSource;
            internal long Length;
        }

        internal StoppedWorldPackCopy(string source, string stage)
        {
            _source = source;
            _stage = stage;
        }

        internal CheckpointWriter ClaimStage()
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(_stage, allowMissing: false);
            if (Directory.EnumerateFileSystemEntries(_stage).Any())
                throw new IOException("Select an empty private World Pack staging directory.");
            // FileMode.CreateNew elects one cooperative staging writer. There
            // are no payloads to adopt in the interval before the regular lease.
            using (var file = new FileStream(Path.Combine(_stage, "world.lock"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                _madeLock = true;
                file.Flush(true);
            }
            return CheckpointWriter.OpenExistingStoppedWorld(_stage);
        }

        internal void Write(CheckpointWriter source, CheckpointWriter stage, StoppedWorldCopyCut cut)
        {
            if (source.RequireStoppedWorldLease() != _source || stage.RequireStoppedWorldLease() != _stage)
                throw new InvalidOperationException("Keep both selected stopped-world leases while staging a copy.");

            _sourceConfigDigest = cut.PrimaryConfigDigest;
            var config = ReadPortablePrimaryConfig();

            byte[] pointer = ReadSmall(Path.Combine(_source, PointerName), 64 * 1024);
            var manifest = GenerationManifest.FromJson(Encoding.UTF8.GetString(pointer));
            if (manifest == null || manifest.Generation != cut.Generation || manifest.DurableFingerprint() != cut.Fingerprint)
                throw new InvalidDataException("The selected checkpoint changed before staging.");
            string generation = Path.Combine("generations", manifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
            string generationManifest = Path.Combine(generation, "manifest.json");
            if (!ReadSmall(Path.Combine(_source, generationManifest), 64 * 1024).SequenceEqual(pointer))
                throw new InvalidDataException("The generation manifest differs from its published pointer.");

            // This branch handles the ordinary current playable profile only.
            // Reuse the repository's verified typed pins, not arbitrary catalogs
            // found in the world or installation folders.
            var sidecars = CheckpointWriter.ReadPinnedCheckpointSidecars(_source, manifest);
            if (sidecars.ContainsKey(CatalogOverrideGuard.SidecarCatalogOverridesPin))
                throw new InvalidDataException("This World Pack copy cannot transfer a saved catalog override pin. Its exact override dependencies need a separate transfer.");
            if (AtomicCatalogCheckpoint.IsRequired(manifest.RequiredDurableFeatures))
                throw new InvalidDataException("This World Pack copy does not yet support the atomic catalog history.");

            // Persist a separate operational fence before the first payload.
            // The common writer checks the file even if somebody renames the
            // stage out of its reserved basename. Offline readers still work.
            WriteGenerated(CheckpointWriter.WorldPackStageMarker, NewStageFenceBytes());
            CheckpointWriter.SyncStorageDirectory(_stage);
            config.WorldDirectory = ".";
            _stagedConfigDigest = WriteGenerated(ConfigName, Encoding.UTF8.GetBytes(config.ToJson()));
            CopyFile(CheckpointWriter.DurableCommandArchiveMarker, DurableWorldLayout.MaxMarkerBytes);
            CopyFile(generationManifest, 64 * 1024, CheckpointWriter.ComputeSha256Hex(pointer));
            CopyFile(Path.Combine(generation, "world-state.bin"), PayloadLimit, manifest.WorldStateSha256);
            CopyFile(Path.Combine(generation, "profiles.bin"), PayloadLimit, manifest.ProfilesSha256);
            CopyFile(Path.Combine(generation, "markets.bin"), PayloadLimit, manifest.MarketsSha256);
            CopyFile(Path.Combine(generation, "sidecars", "sidecars.pack"), PayloadLimit, manifest.SidecarsSha256);
            CopyFile(Path.GetFileName(CheckpointWriter.TemplatePath(_source)), PayloadLimit, manifest.TemplateSha256);

            CopyCatalog(sidecars, WorldContentCatalog.PinKey, WorldContentCatalog.FileName, binary: true);
            CopyCatalog(sidecars, CargoTradeCatalog.PinKey, CargoTradeCatalog.FileName, binary: false);
            CopyCatalog(sidecars, CargoCarrierFeeCatalog.PinKey, CargoCarrierFeeCatalog.FileName, binary: false);

            string operations = Path.Combine(_stage, "operations");
            MakeSubdirectory(operations);
            _segments = WalJournal.ListClosedTransferSegments(_source);
            long remaining = JournalLimit;
            foreach (string segment in _segments)
                remaining -= CopyFile(Path.Combine("operations", segment), remaining);

            // Never make an incomplete checkpoint recognizable as the current
            // cut. This pointer is copied last; the read-only verifier still
            // needs to accept the result before anything is returned.
            for (int i = _directories.Count - 1; i >= 0; --i)
                CheckpointWriter.SyncStorageDirectory(_directories[i]);
            CopyFile(PointerName, 64 * 1024, CheckpointWriter.ComputeSha256Hex(pointer));
            CheckpointWriter.SyncStorageDirectory(_stage);
        }

        internal void RequireExactStagedConfig(StoppedWorldCopyCut.PreparedStage verified)
        {
            if (!string.Equals(verified.PrimaryConfigDigest, _stagedConfigDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The produced World Pack configuration changed before verification.");
        }

        internal void RecheckFiles()
        {
            if (!WalJournal.ListClosedTransferSegments(_source).SequenceEqual(_segments) ||
                !WalJournal.ListClosedTransferSegments(_stage).SequenceEqual(_segments))
                throw new InvalidDataException("The source or staged journal inventory changed.");
            foreach (var file in _written)
            {
                Verify(Path.Combine(_stage, file.Relative), file);
                if (file.CheckSource) Verify(Path.Combine(_source, file.Relative), file);
            }
            RequireExactInventory(_stage, _directories);
            // The copied sidecar bytes remain pinned above. Recheck loose
            // configuration and dependencies too: an operator need not take
            // the world lock to add a catalog override.
            ReadPortablePrimaryConfig();
        }

        // Windows cannot rename the tree containing the original, exclusive
        // stopped lease. Build only a second disposable payload, with the
        // durable fence as its first file and no open child handle at rename.
        internal void MirrorFencedPayload(CheckpointWriter originalStage, string payload)
        {
            if (originalStage.RequireStoppedWorldLease() != _stage ||
                Path.GetDirectoryName(payload) != Path.GetDirectoryName(_stage) ||
                string.Equals(payload, _stage, EmbeddedLocalOwnerPin.PathComparison) ||
                _written.Count == 0 || _written[0].Relative != CheckpointWriter.WorldPackStageMarker ||
                _written[_written.Count - 1].Relative != PointerName)
                throw new InvalidDataException("Only a complete verified staging image can be delivered.");

            EmbeddedOwnedWorld.RequireUnlinkedDirectory(payload, allowMissing: false);
            if (Directory.EnumerateFileSystemEntries(payload).Any())
                throw new IOException("The elected World Pack payload directory is not empty.");
            var mirror = new StoppedWorldPackCopy(_stage, payload);
            foreach (var file in _written)
            {
                if (file.Relative == PointerName)
                {
                    mirror.MakeSubdirectory(Path.Combine(payload, "operations"));
                    for (int i = mirror._directories.Count - 1; i >= 0; --i)
                        CheckpointWriter.SyncStorageDirectory(mirror._directories[i]);
                }
                mirror.CopyFile(file.Relative, file.Length, file.Digest);
                if (file.Relative == CheckpointWriter.WorldPackStageMarker)
                    CheckpointWriter.SyncStorageDirectory(payload);
            }
            // This is an inert empty file, not a released lease. The moved
            // copy will first obtain its ordinary stopped lease at the actual
            // destination. The source and approved stage leases never close.
            using (var marker = new FileStream(Path.Combine(payload, "world.lock"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None)) marker.Flush(true);
            CheckpointWriter.SyncStorageDirectory(payload);
            VerifyDeliveryImage(payload);
        }

        // Solo genesis has no WAL yet. Reuse this copier's no-replace,
        // flush and exact inventory checks for its separate, known layout.
        internal sealed class FencedSoloImage
        {
            private const long TotalLimit = 512L * 1024 * 1024;
            private static readonly string Generation = Path.Combine("generations", "000001");
            private readonly Written[] _files;

            private FencedSoloImage(Written[] files) { _files = files; }

            internal static FencedSoloImage Capture(CheckpointWriter lease, string[] verifiedGenerationFiles, string catalogDigest)
            {
                string root = lease.RequireSoloImportStoppedLease();
                var names = new[] { CheckpointWriter.WorldPackStageMarker, ConfigName,
                    CheckpointWriter.DurableCommandArchiveMarker, "template.save", StoppedWorldPackProof.SoloImportReceipt }
                    .Concat(catalogDigest == null ? Array.Empty<string>() : new[] { WorldContentCatalog.FileName })
                    .Concat(verifiedGenerationFiles).Concat(new[] { PointerName }).ToArray();
                RequireExactInventory(root, Directories(root), names);
                var files = new List<Written>(names.Length);
                long remaining = TotalLimit;
                foreach (string name in names)
                {
                    var file = ReadExactFile(root, name, Math.Min(PayloadLimit, remaining));
                    remaining -= file.Length;
                    if (name == WorldContentCatalog.FileName && !string.Equals(file.Digest, catalogDigest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The Solo catalog changed while reading its exact image.");
                    files.Add(file);
                }
                var generationManifest = files.Single(f => f.Relative == Path.Combine(Generation, "manifest.json"));
                if (generationManifest.Digest != files[files.Count - 1].Digest)
                    throw new InvalidDataException("The private Solo stage generation manifest differs from its literal current pointer.");
                return new FencedSoloImage(files.ToArray());
            }

            internal void RequireSame(FencedSoloImage other)
            {
                if (InventoryPin(_files) != InventoryPin(other._files))
                    throw new InvalidDataException("The delivered Solo world is not the exact verified staged image.");
            }

            internal void Mirror(CheckpointWriter original, string reserved)
            {
                string source = original.RequireSoloImportStoppedLease();
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(reserved, allowMissing: false);
                if (Directory.EnumerateFileSystemEntries(reserved).Any())
                    throw new IOException("The elected Solo mirror was not empty. Nothing was replaced.");
                var mirror = new StoppedWorldPackCopy(source, reserved);
                foreach (var file in _files)
                {
                    if (file.Relative == PointerName)
                        for (int i = mirror._directories.Count - 1; i >= 0; --i)
                            CheckpointWriter.SyncStorageDirectory(mirror._directories[i]);
                    mirror.CopyFile(file.Relative, file.Length, file.Digest);
                    if (file.Relative == CheckpointWriter.WorldPackStageMarker)
                        CheckpointWriter.SyncStorageDirectory(reserved);
                }
                // Do not open a new writer here. This independent lock name
                // is used only after the actual canonical move.
                using (var marker = new FileStream(Path.Combine(reserved, "world.lock"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None)) marker.Flush(true);
                CheckpointWriter.SyncStorageDirectory(reserved);
            }

            internal void VerifyMirror(string root)
            {
                RequireExactInventory(root, Directories(root), _files.Select(f => f.Relative));
                for (int i = 1; i < _files.Length; ++i) RequireSameFile(root, _files[i]);
                // Recheck the barrier last. The authoritative original remains
                // locked throughout; this disposable mirror has no open child.
                RequireSameFile(root, _files[0]);
                RequireKnownFence(root, CheckpointWriter.WorldPackStageMarker);
            }

            private static string[] Directories(string root) => new[] { Path.Combine(root, "generations"),
                Path.Combine(root, Generation), Path.Combine(root, Generation, "sidecars") };

            private static void RequireSameFile(string root, Written pinned)
            {
                var file = ReadExactFile(root, pinned.Relative, pinned.Length);
                if (file.Length != pinned.Length || file.Digest != pinned.Digest)
                    throw new InvalidDataException("An exact Solo mirror entry changed: " + pinned.Relative);
            }

            private static Written ReadExactFile(string root, string name, long limit)
            {
                string path = Path.Combine(root, name);
                using var file = string.Equals(name, StoppedWorldPackProof.SoloImportReceipt, StringComparison.Ordinal)
                    ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                    : OpenRegularRead(path);
                if (!WindowsRegularReadHandle.Matches(file.SafeFileHandle, path) || file.Length > limit)
                    throw new InvalidDataException("An exact stopped Solo image entry is linked or exceeds its copy limit.");
                return new Written { Relative = name, Length = file.Length, Digest = Hash(file) };
            }
        }

        internal void VerifyDeliveryImage(string directory, StoppedWorldPackProof sealedDelivery = null)
        {
            if (!WalJournal.ListClosedTransferSegments(directory).SequenceEqual(_segments))
                throw new InvalidDataException("The delivered World Pack's journal inventory differs.");
            var mappedDirectories = _directories
                .Select(p => Path.Combine(directory, p.Substring(_stage.Length + 1))).ToArray();
            if (sealedDelivery == null)
                RequireExactInventory(directory, mappedDirectories);
            else
                RequireExactInventory(directory, mappedDirectories,
                    _written.Select(f => f.Relative).Concat(new[] { StoppedWorldPackProof.DeliveryMarker }));
            if (_written.Count == 0 || _written[0].Relative != CheckpointWriter.WorldPackStageMarker)
                throw new InvalidDataException("The delivered World Pack has no pinned offline fence.");
            for (int i = 1; i < _written.Count; ++i)
            {
                var file = _written[i];
                Verify(Path.Combine(directory, file.Relative), file);
            }
            // A sealed payload carries the exact selected proof at the instant of publication.
            sealedDelivery?.VerifyDeliveryRecord(directory);
            // Read the fence last, after all potentially long payload hashing.
            Verify(Path.Combine(directory, CheckpointWriter.WorldPackStageMarker), _written[0]);
        }

        internal string VerifiedDeliveryImagePin() => InventoryPin(_written);

        private static string StageFenceName(bool activationPending) => activationPending
            ? StoppedWorldPackProof.ActivationPendingMarker
            : CheckpointWriter.WorldPackStageMarker;

        internal static void RequireKnownDeliveryFence(CheckpointWriter destination, bool activationPending = false) =>
            RequireKnownFence(destination.RequireStoppedWorldLease(), StageFenceName(activationPending));

        internal static void RequireKnownFence(string directory, string name)
        {
            if (!ReadSmall(Path.Combine(directory, name), 256).SequenceEqual(NewStageFenceBytes()))
                throw new InvalidDataException("The delivered World Pack's offline fence changed.");
        }

        // Recreate the same allowlisted closure after restart. Never treat a
        // directory name, a receipt alone, or a successful checkpoint read as
        // evidence for the actual bytes that were delivered.
        internal static string ReadDeliveredImagePin(CheckpointWriter destination, long generation, CheckpointWriter source,
            StoppedWorldPackProof.ActivationPhase phase = StoppedWorldPackProof.ActivationPhase.Delivered)
        {
            string original = source.RequireStoppedWorldLease(), root = destination.RequireStoppedWorldLease();
            string gen = Path.Combine("generations", generation.ToString("D6", CultureInfo.InvariantCulture));
            string[] directories = { Path.Combine(root, "generations"), Path.Combine(root, gen),
                Path.Combine(root, gen, "sidecars"), Path.Combine(root, "operations") };
            var files = new List<string> { ConfigName, CheckpointWriter.DurableCommandArchiveMarker, Path.Combine(gen, "manifest.json"),
                Path.Combine(gen, "world-state.bin"), Path.Combine(gen, "profiles.bin"),
                Path.Combine(gen, "markets.bin"), Path.Combine(gen, "sidecars", "sidecars.pack"),
                Path.GetFileName(CheckpointWriter.TemplatePath(root)), PointerName };
            foreach (string name in new[] { WorldContentCatalog.FileName, CargoTradeCatalog.FileName, CargoCarrierFeeCatalog.FileName })
                if (Exists(Path.Combine(root, name))) files.Add(name);
            var names = WalJournal.ListClosedTransferSegments(root);
            if (!WalJournal.ListClosedTransferSegments(original).SequenceEqual(names))
                throw new InvalidDataException("The delivered World Pack's journal differs from the original source.");
            string[] journal = names.Select(p => Path.Combine("operations", p)).ToArray();
            string physicalFence = StageFenceName(phase != StoppedWorldPackProof.ActivationPhase.Delivered);
            string proofName = phase == StoppedWorldPackProof.ActivationPhase.Activated
                ? StoppedWorldPackProof.ActivatedMarker : StoppedWorldPackProof.DeliveryMarker;
            var payload = files.Concat(journal).Concat(new[] { physicalFence });
            RequireExactInventory(root, directories, payload.Concat(new[] { proofName }));
            var image = new List<Written>();
            long journalAvailable = JournalLimit;
            foreach (string file in payload)
            {
                bool operationFile = file.StartsWith("operations" + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                using (var read = OpenRegularRead(Path.Combine(root, file)))
                {
                    long length = read.Length;
                    if (length > (operationFile ? journalAvailable : PayloadLimit))
                        throw new InvalidDataException("A delivered World Pack file exceeds its offline proof limit.");
                    // Moving the exact offline fence into its retained name
                    // doesn't change the logical file or its pinned bytes.
                    string logicalFile = file == physicalFence ? CheckpointWriter.WorldPackStageMarker : file;
                    var row = new Written { Relative = logicalFile, Length = length, Digest = Hash(read) };
                    if (file != ConfigName && file != physicalFence)
                        Verify(Path.Combine(original, file), row);
                    image.Add(row);
                    if (operationFile) journalAvailable -= length;
                }
            }
            return InventoryPin(image);
        }

        private static string InventoryPin(IEnumerable<Written> files)
        {
            var text = new StringBuilder();
            foreach (var file in files.OrderBy(f => f.Relative.Replace((char)92, '/'), StringComparer.Ordinal))
                text.Append(file.Relative.Replace((char)92, '/')).Append(':')
                    .Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(file.Digest).Append((char)10);
            return CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(text.ToString()));
        }

        private void RequireExactInventory(string root, IReadOnlyList<string> directories) =>
            RequireExactInventory(root, directories, _written.Select(f => f.Relative));

        private static void RequireExactInventory(string root, IReadOnlyList<string> directories, IEnumerable<string> relativeFiles)
        {
            string lockPath = Path.Combine(root, "world.lock");
            RequireRegularFile(lockPath);
            if (new FileInfo(lockPath).Length != 0)
                throw new InvalidDataException("The private World Pack lock marker changed.");
            var remaining = new HashSet<string>(directories, StringComparer.Ordinal) { lockPath };
            foreach (var file in relativeFiles) remaining.Add(Path.GetFullPath(Path.Combine(root, file)));

            void Check(string directory)
            {
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                    if (!remaining.Remove(entry))
                        throw new InvalidDataException("The World Pack staging directory contains an unexpected entry.");
            }

            // Do not descend into any directory not created by this copy.
            Check(root);
            foreach (string directory in directories) Check(directory);
            if (remaining.Count != 0) throw new InvalidDataException("The World Pack staging inventory is incomplete.");
        }

        // Used only when creation fails. Do not remove the caller's directory,
        // traverse a tree, or remove a name we did not create.
        internal void RemovePartialFiles()
        {
            Written fence = null;
            for (int i = _written.Count - 1; i >= 0; --i)
            {
                var file = _written[i];
                if (file.Relative == CheckpointWriter.WorldPackStageMarker) fence = file;
                else RemoveOwnedFile(file);
            }
            for (int i = _directories.Count - 1; i >= 0; --i)
            {
                string path = _directories[i];
                UndoOwn(() =>
                {
                    EmbeddedOwnedWorld.RequireUnlinkedDirectory(path, allowMissing: false);
                    Directory.Delete(path, recursive: false);
                });
            }

            // Do not un-fence surviving scratch data if cleanup was partial
            // or someone added an unrelated entry. Only an otherwise empty
            // staging directory can return to its original state.
            if (fence != null) UndoOwn(() =>
            {
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(_stage, allowMissing: false);
                if (Directory.EnumerateFileSystemEntries(_stage).All(entry =>
                    Path.GetFileName(entry) == "world.lock" || Path.GetFileName(entry) == CheckpointWriter.WorldPackStageMarker))
                    RemoveOwnedFile(fence);
            });
        }

        private void RemoveOwnedFile(Written file)
        {
            if (file.Digest == null) return;
            string path = Path.Combine(_stage, file.Relative);
            UndoOwn(() =>
            {
                Verify(path, file);
                File.Delete(path);
            });
        }

        internal void RemoveEmptyLockAfterRelease()
        {
            if (!_madeLock) return;
            UndoOwn(() =>
            {
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(_stage, allowMissing: false);
                string path = Path.Combine(_stage, "world.lock");
                if (Directory.EnumerateFileSystemEntries(_stage).Any(e => !string.Equals(e, path, EmbeddedLocalOwnerPin.PathComparison)))
                    return;
                RequireRegularFile(path);
                if (new FileInfo(path).Length != 0) return;
                // Refuse to remove the reservation if another ordinary lease
                // already opened it in the interval after release.
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 4096, FileOptions.DeleteOnClose)) { }
            });
        }

        private ServerConfig ReadPortablePrimaryConfig() => ReadPortablePrimaryConfig(_source, _sourceConfigDigest);

        internal static ServerConfig ReadPortablePrimaryConfig(string source, string configDigest)
        {
            var config = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(source, ConfigName), canonicalDedicated: true,
                out string digest, out var fields);
            if (digest != configDigest)
                throw new InvalidDataException("The selected source primary configuration changed.");
            // Keep the ordinary access lists; do not silently open a former
            // private server or carry a reusable secret to another machine.
            if (!string.IsNullOrEmpty(config.Passcode) || !string.IsNullOrEmpty(config.AdminToken))
                throw new InvalidDataException("This private World Pack copy does not carry server passcodes or administrative tokens.");
            if (config.EnableServerPlugins || !string.IsNullOrWhiteSpace(config.ClientConfigsDirectory) ||
                config.EnforceSimulationConfigs || config.AutoRequireSharedClientMods ||
                config.PinFirstClientMods || config.RequiredModGuids.Count != 0 ||
                !string.IsNullOrWhiteSpace(SimpleJson.GetString(fields, "ClientModsDirectory", "")))
                throw new InvalidDataException("This World Pack copy needs an explicit dependency transfer before copying a modded world.");
            RequireNoLooseTransferInputs(source);
            return config;
        }

        internal static void RequireNoLooseTransferInputs(string directory)
        {
            foreach (string name in new[] { "plugin_data", "client_configs", "client_mods", "server_plugins" })
                if (Exists(Path.Combine(directory, name)))
                    throw new InvalidDataException("World Pack copy cannot silently omit external plugin or client-mod data.");
            foreach (string name in new[] { ItemCatalogService.OverrideFileName, VesselCatalogService.OverrideFileName,
                SailCatalogService.OverrideFileName, PortCatalogService.OverrideFileName })
                if (Exists(Path.Combine(directory, name)))
                    throw new InvalidDataException("This World Pack copy cannot transfer a world with catalog overrides. These dependencies need a separate transfer.");
        }

        private void CopyCatalog(Dictionary<string, byte[]> pins, string key, string name, bool binary)
        {
            if (!pins.TryGetValue(key, out byte[] pin))
            {
                if (Exists(Path.Combine(_source, name)))
                    throw new InvalidDataException("Cannot transfer an unpinned world catalog: " + name);
                return;
            }
            if (pin == null || pin.Length != (binary ? 32 : 64))
                throw new InvalidDataException("Invalid checkpoint catalog pin: " + name);
            CopyFile(name, PayloadLimit, binary ? Hex(pin) : Encoding.ASCII.GetString(pin));
        }

        private long CopyFile(string relative, long limit, string expected = null)
        {
            using (var input = OpenRegularRead(Path.Combine(_source, relative)))
            {
                long length = input.Length;
                if (length > limit) throw new InvalidDataException("A world file exceeds the stopped transfer limit: " + relative);
                // The ordinary lease owns this namespace. A read handle pins
                // the chosen file while it is hashed and copied.
                string digest = Hash(input);
                input.Position = 0;
                var file = WriteNew(relative, input, checkSource: true, length);
                if (file.Length != length || !string.Equals(file.Digest, digest, StringComparison.OrdinalIgnoreCase) ||
                    (expected != null && !string.Equals(file.Digest, expected, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Stopped World Pack checksum mismatch: " + relative);
                return length;
            }
        }

        private string WriteGenerated(string relative, byte[] bytes)
        {
            using (var input = new MemoryStream(bytes, writable: false))
                return WriteNew(relative, input, checkSource: false, bytes.Length).Digest;
        }

        private Written WriteNew(string relative, Stream input, bool checkSource, long expectedLength)
        {
            string target = Path.Combine(_stage, relative);
            MakeSubdirectory(Path.GetDirectoryName(target));
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var file = new Written { Relative = relative, CheckSource = checkSource };
                _written.Add(file);
                try
                {
                    var bytes = new byte[65536];
                    long remaining = expectedLength;
                    while (remaining > 0)
                    {
                        int n = input.Read(bytes, 0, (int)Math.Min(remaining, bytes.Length));
                        if (n == 0) throw new EndOfStreamException("Stopped World Pack input was truncated.");
                        output.Write(bytes, 0, n);
                        remaining -= n;
                    }
                    if (input.ReadByte() != -1) throw new InvalidDataException("Stopped World Pack input changed while copying.");
                    output.Flush(true);
                    FingerprintOutput(file, output);
                    return file;
                }
                catch
                {
                    UndoOwn(() => FingerprintOutput(file, output));
                    throw;
                }
            }
        }

        private static void FingerprintOutput(Written file, Stream output)
        {
            file.Length = output.Length;
            output.Position = 0;
            file.Digest = Hash(output);
        }

        private void MakeSubdirectory(string path)
        {
            if (string.Equals(path, _stage, EmbeddedLocalOwnerPin.PathComparison))
            {
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(path, allowMissing: false);
                return;
            }
            if (_directories.Contains(path))
            {
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(path, allowMissing: false);
                return;
            }
            MakeSubdirectory(Path.GetDirectoryName(path));
            if (Exists(path)) throw new IOException("The World Pack staging directory is no longer empty.");
            Directory.CreateDirectory(path);
            _directories.Add(path);
        }

        private static void Verify(string path, Written file)
        {
            using (var input = OpenRegularRead(path))
                if (input.Length != file.Length || Hash(input) != file.Digest)
                    throw new InvalidDataException("A staged or source World Pack file changed: " + file.Relative);
        }

        private static byte[] ReadSmall(string path, int maximum)
        {
            using (var input = OpenRegularRead(path))
            using (var reader = new BinaryReader(input))
            {
                if (input.Length <= 0 || input.Length > maximum)
                    throw new InvalidDataException("A World Pack manifest is outside its expected size.");
                int length = (int)input.Length;
                byte[] bytes = reader.ReadBytes(length);
                if (bytes.Length != length || input.ReadByte() != -1)
                    throw new InvalidDataException("The World Pack manifest changed while reading it.");
                return bytes;
            }
        }

        private static FileStream OpenRegularRead(string path)
        {
            RequireRegularFile(path);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        private static void RequireRegularFile(string path)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(Path.GetDirectoryName(path), allowMissing: false);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("World Pack files must be regular files.");
        }

        private static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static string Hash(Stream input)
        {
            using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(input));
        }

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");

        private static void UndoOwn(Action undo)
        {
            try { undo(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                // Leave an uncertain entry in the disposable stage for explicit
                // inspection instead of hiding the original copy failure.
            }
        }
    }
}
