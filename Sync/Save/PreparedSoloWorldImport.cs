using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    // Private from-Solo authoring only. An explicit exact preview creates a
    // stopped, permanently fenced candidate, not an ordinary or network host.
    // Only an explicitly confirmed HostPreview import uses this in a game client.
    internal sealed class PreparedSoloWorldImport : IDisposable
    {
        private const int MaxSourceBytes = 128 * 1024 * 1024;
        private const string ReceiptTag = "SWSO1";
        private static readonly string[] GenesisFiles =
        {
            "world.lock", "server.config.json", "current.manifest", "generations", "template.save",
            CheckpointWriter.WorldPackStageMarker, StoppedWorldPackProof.SoloImportReceipt,
        };

        internal sealed class Intent
        {
            internal readonly int SaveSlot, ProfileSlot;
            internal readonly Guid Recipient, WorldId;
            internal readonly string SourceDigest, SourcePathPin, WorldName, StageDirectory, EmbeddedDestination, CatalogDigest;

            internal Intent(int saveSlot, int profileSlot, Guid recipient, Guid world, string digest, string sourcePathPin,
                string title, string stage, SoloImportDestination destination, string catalogDigest)
            {
                SaveSlot = saveSlot; ProfileSlot = profileSlot; Recipient = recipient; WorldId = world;
                SourceDigest = digest; SourcePathPin = sourcePathPin; WorldName = title; StageDirectory = stage;
                EmbeddedDestination = destination?.WorldDirectory; CatalogDigest = catalogDigest;
            }
        }

        private readonly object _gate = new object();
        private readonly EmbeddedLocalOwnerPin _owner;
        private readonly Func<bool> _stillSelected;
        private readonly SoloImportDestination _destination;
        private readonly byte[] _catalogBytes;
        private readonly bool _catalogAware;
        private readonly HostThisGameSourcePose _sourcePose;
        private readonly Guid _hostAttempt;
        private FileStream _primary, _identity;
        private bool _operationActive;
        internal Intent Preview { get; }

        private PreparedSoloWorldImport(FileStream primary, FileStream identity, EmbeddedLocalOwnerPin owner,
            Func<bool> stillSelected, int saveSlot, int profileSlot, string root, string title, string sourceDigest,
            string trustedEmbeddedWorldsRoot, byte[] catalogBytes, bool catalogAware, HostThisGameSourcePose sourcePose = null, Guid hostAttempt = default)
        {
            _catalogBytes = catalogBytes; _catalogAware = catalogAware; _sourcePose = sourcePose; _hostAttempt = hostAttempt;
            _primary = primary; _identity = identity; _owner = owner; _stillSelected = stillSelected;
            Guid worldId = StageWorldId(saveSlot, owner.PlayerId, sourceDigest, hostAttempt);
            if (trustedEmbeddedWorldsRoot != null)
                _destination = SoloImportDestination.Select(trustedEmbeddedWorldsRoot, worldId, primary.Name, identity.Name);
            Preview = new Intent(saveSlot, profileSlot, owner.PlayerId, worldId, sourceDigest,
                StoppedWorldPackProof.PathPin(primary.Name), title, ReservedStagePath(root, worldId), _destination, catalogBytes == null ? null : SoloContentCatalogPin.Hash(catalogBytes));
        }

        // The future owner controller must obtain the trusted directory from
        // the game's current Solo slot resolver, and the config root from the
        // live selected profile. Neither is sourced from a file picker. Pass
        // the independently approved full primary path and a liveness check
        // for the same roots, slots and profile revision. A path or existing
        // stage is not consent. Never accept player-supplied network bytes.
        internal static PreparedSoloWorldImport Prepare(string trustedVanillaSlotDirectory, string selectedSlotPrimary,
            int selectedSaveSlot, string selectedConfigRoot, int selectedProfileSlot, Guid confirmedRecipient, string stagingRoot,
            string worldName, Func<bool> selectedSoloStillCurrent) =>
            PrepareCore(trustedVanillaSlotDirectory, selectedSlotPrimary, selectedSaveSlot, selectedConfigRoot,
                selectedProfileSlot, confirmedRecipient, stagingRoot, worldName, selectedSoloStillCurrent, null, null, false);

        // A distinct explicit selection of the eventual ordinary Embedded
        // destination. It still only stages; the source and staged genesis
        // are held just as in the older private operation.
        internal static PreparedSoloWorldImport PrepareForEmbedded(string trustedVanillaSlotDirectory,
            string selectedSlotPrimary, int selectedSaveSlot, string selectedConfigRoot, int selectedProfileSlot,
            Guid confirmedRecipient, string stagingRoot, string worldName, string trustedEmbeddedWorldsRoot,
            Func<bool> selectedSoloStillCurrent)
        {
            if (string.IsNullOrWhiteSpace(trustedEmbeddedWorldsRoot))
                throw new InvalidDataException("Select the independently verified Embedded worlds root.");
            return PrepareCore(trustedVanillaSlotDirectory, selectedSlotPrimary, selectedSaveSlot, selectedConfigRoot,
                selectedProfileSlot, confirmedRecipient, stagingRoot, worldName, selectedSoloStillCurrent,
                trustedEmbeddedWorldsRoot, null, false);
        }

        internal static PreparedSoloWorldImport PrepareForEmbeddedWithCatalog(string trustedVanillaSlotDirectory,
            string selectedSlotPrimary, int selectedSaveSlot, string selectedConfigRoot, int selectedProfileSlot,
            Guid confirmedRecipient, string stagingRoot, string worldName, string trustedEmbeddedWorldsRoot,
            Func<bool> selectedSoloStillCurrent, byte[] catalogBytes)
        {
            if (string.IsNullOrWhiteSpace(trustedEmbeddedWorldsRoot))
                throw new InvalidDataException("Select the independently verified Embedded worlds root.");
            // Detach from caller-owned memory before preview or worker handoff. No external file input.
            if (catalogBytes != null) { SoloContentCatalogPin.Hash(catalogBytes); catalogBytes = (byte[])catalogBytes.Clone(); }
            return PrepareCore(trustedVanillaSlotDirectory, selectedSlotPrimary, selectedSaveSlot, selectedConfigRoot,
                selectedProfileSlot, confirmedRecipient, stagingRoot, worldName, selectedSoloStillCurrent,
                trustedEmbeddedWorldsRoot, catalogBytes, true);
        }

        internal static PreparedSoloWorldImport PrepareHostThisGame(string trustedVanillaSlotDirectory,
            string selectedSlotPrimary, int selectedSaveSlot, string selectedConfigRoot, int selectedProfileSlot,
            Guid confirmedRecipient, string stagingRoot, string worldName, string trustedEmbeddedWorldsRoot,
            Func<bool> selectedSoloStillCurrent, byte[] catalogBytes, HostThisGameSourcePose sourcePose, Guid hostAttempt)
        {
            if (string.IsNullOrWhiteSpace(trustedEmbeddedWorldsRoot) || sourcePose == null || hostAttempt == Guid.Empty)
                throw new InvalidDataException("A verified host destination and source pose are required.");
            if (catalogBytes != null) { SoloContentCatalogPin.Hash(catalogBytes); catalogBytes = (byte[])catalogBytes.Clone(); }
            return PrepareCore(trustedVanillaSlotDirectory, selectedSlotPrimary, selectedSaveSlot, selectedConfigRoot,
                selectedProfileSlot, confirmedRecipient, stagingRoot, worldName, selectedSoloStillCurrent,
                trustedEmbeddedWorldsRoot, catalogBytes, true, sourcePose, hostAttempt);
        }

        private static PreparedSoloWorldImport PrepareCore(string trustedVanillaSlotDirectory, string selectedSlotPrimary,
            int selectedSaveSlot, string selectedConfigRoot, int selectedProfileSlot, Guid confirmedRecipient, string stagingRoot,
            string worldName, Func<bool> selectedSoloStillCurrent, string trustedEmbeddedWorldsRoot, byte[] catalogBytes, bool catalogAware, HostThisGameSourcePose sourcePose = null, Guid hostAttempt = default)
        {
            if (selectedSaveSlot < CoopSettingsLogic.MinSaveSlot || selectedSaveSlot > CoopSettingsLogic.MaxVanillaSaveSlot ||
                CoopSettingsLogic.IsDedicatedCoopSlot(selectedSaveSlot) || !LocalInstanceSlot.IsValidSlot(selectedProfileSlot) ||
                confirmedRecipient == Guid.Empty ||
                selectedSoloStillCurrent == null || !selectedSoloStillCurrent())
                throw new InvalidDataException("Confirm the current local Solo slot and exact recipient before importing.");
            string name = "slot" + selectedSaveSlot.ToString(CultureInfo.InvariantCulture) + ".save";
            if (!Path.IsPathRooted(trustedVanillaSlotDirectory) ||
                !string.Equals(Path.GetFullPath(trustedVanillaSlotDirectory), trustedVanillaSlotDirectory,
                    EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("The trusted current Solo slot directory must be its normalized full path.");
            string source = Path.Combine(trustedVanillaSlotDirectory, name);
            if (!string.Equals(selectedSlotPrimary, source, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("Select the exact vanilla Solo slot primary in the trusted current directory, not a backup or another root.");
            if (!Path.IsPathRooted(selectedConfigRoot) ||
                !string.Equals(Path.GetFullPath(selectedConfigRoot), selectedConfigRoot, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("The selected game configuration directory must be its normalized full path.");
            string key = Path.Combine(selectedConfigRoot, "SailwindCoop",
                LocalInstanceSlot.FormatSlotFileName("coop_identity.key", selectedProfileSlot));
            string root;
            try { root = StoppedWorldPackPreparation.ResolveNamedDirectory(stagingRoot); }
            catch (PathTooLongException) { throw CheckpointWriter.PrivateSoloStagingPathTooLong(); }
            // The UUID is always 32 characters. Budget the exact path shape
            // before a preview, held input, or Windows directory reservation.
            CheckpointWriter.RequireSoloImportPathBudget(ReservedStagePath(root, Guid.Empty));
            if (!StoppedWorldPackProof.SupportsActivationVolume(source) || !StoppedWorldPackProof.SupportsActivationVolume(key) ||
                !StoppedWorldPackProof.SupportsActivationVolume(root))
                throw new PlatformNotSupportedException("Private Solo staging requires tested local Windows NTFS storage.");
            string title = string.IsNullOrWhiteSpace(worldName) ? "Imported Solo World" : worldName.Trim();
            if (title.Length > 120 || title.Any(char.IsControl))
                throw new ArgumentException("Select a short plain-text name for the new world.", nameof(worldName));
            RequireSeparateRoot(root, source, key);

            FileStream primary = null, identity = null;
            try
            {
                // Both files remain pinned, without touching .bak or creating
                // a co-op lock file beside either original.
                primary = OpenPrimary(source);
                identity = OpenPrimary(key);
                var owner = EmbeddedLocalOwnerPin.ReadHeldPrimary(identity);
                if (owner.PlayerId != confirmedRecipient)
                    throw new InvalidDataException("The selected existing local identity does not match the confirmed recipient.");
                var digest = ReadSourceDigest(primary);
                if (sourcePose != null && !string.Equals(sourcePose.SourceDigest, digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The selected slot changed after the owner's pose was saved.");
                sourcePose?.Prefabs?.RequireMatches(digest, hostAttempt);
                var preparation = new PreparedSoloWorldImport(primary, identity, owner, selectedSoloStillCurrent,
                    selectedSaveSlot, selectedProfileSlot, root, title, digest, trustedEmbeddedWorldsRoot, catalogBytes, catalogAware, sourcePose, hostAttempt);
                preparation.RecheckSelection();
                return preparation;
            }
            catch
            {
                try { identity?.Dispose(); }
                finally { primary?.Dispose(); }
                throw;
            }
        }

        internal string Stage(Intent exactPreview)
        {
            lock (_gate)
            {
                RequireIdle();
                if (_primary == null || _identity == null) throw new InvalidOperationException("The Solo import preparation ended.");
                _operationActive = true;
                try
                {
                    if (!ReferenceEquals(exactPreview, Preview))
                        throw new InvalidDataException("Confirm this exact Solo import preview.");
                    RecheckSelection();
                    string path = Preview.StageDirectory;
                    if (StoppedWorldPackProof.MarkerExists(Path.GetDirectoryName(path), Path.GetFileName(path)))
                    {
                        if (_sourcePose != null) throw new InvalidDataException("The selected host import stage already exists. Recover it explicitly before hosting.");
                        ReadPreviouslyVerified(path);
                        return path;
                    }

                    using var homeFile = _sourcePose?.Home?.OpenWitness(_primary.Name);
                    byte[] bytes = ReadApprovedBytes(_primary, Preview.SourceDigest);
                    var trustedLocal = WorldPackExporter.ReadTrustedLocalSave(bytes);
                    void Reserve() { RecheckSelection(); CreateFencedStage(path); }
                    string expectedConfig;
                    var written = _sourcePose != null
                        ? WorldPackExporter.StageVerifiedHostThisGame(trustedLocal, bytes, path,
                            Preview.WorldId, Preview.WorldName, _owner, Reserve, _catalogBytes, _sourcePose, out expectedConfig, _hostAttempt)
                        : _catalogAware
                        ? WorldPackExporter.StageVerifiedPrivateSoloWithCatalog(trustedLocal, bytes, path,
                            Preview.WorldId, Preview.WorldName, _owner, Reserve, _catalogBytes, out expectedConfig)
                        : WorldPackExporter.StageVerifiedPrivateSolo(trustedLocal, bytes, path,
                            Preview.WorldId, Preview.WorldName, _owner, Reserve, out expectedConfig);
                    using var stage = CheckpointWriter.OpenExistingStoppedWorld(path);
                    string fingerprint = written.DurableFingerprint();
                    VerifyGenesis(stage, fingerprint, expectedConfig, out _, out _);
                    byte[] receipt = Receipt(fingerprint, expectedConfig);
                    StoppedWorldPackProof.PublishSoloImportReceipt(stage, receipt, temporary =>
                    {
                        RecheckSelection();
                        VerifyGenesis(stage, fingerprint, expectedConfig, out _, out _, temporary);
                    });
                    return path;
                }
                finally
                {
                    try { Release(); }
                    finally { _operationActive = false; }
                }
            }
        }

        private void ReadPreviouslyVerified(string stagePath)
        {
            using var stage = CheckpointWriter.OpenExistingStoppedWorld(stagePath);
            VerifyGenesis(stage, expectedFingerprint: null, expectedConfig: null, out var actual, out var digest);
            string path = Path.Combine(stagePath, StoppedWorldPackProof.SoloImportReceipt);
            if (!CheckpointWriter.IsRegularCheckpointEntry(path))
                throw new InvalidDataException("The existing Solo import stage was not confirmed. Inspect it offline; no new copy was made.");
            byte[] expected = Receipt(actual, digest);
            using var file = OpenPrimary(path);
            using var reader = new BinaryReader(file);
            if (file.Length != expected.Length || !reader.ReadBytes(expected.Length).SequenceEqual(expected))
                throw new InvalidDataException("The existing Solo import receipt does not match the confirmed source, recipient, stage or destination.");
            RecheckSelection();
            VerifyGenesis(stage, actual, digest, out _, out _);
        }

        private void VerifyGenesis(CheckpointWriter stage, string expectedFingerprint, string expectedConfig,
            out string fingerprint, out string digest, string temporaryReceipt = null) =>
            VerifyStoppedGenesis(stage, Preview.StageDirectory, Preview.WorldId, Preview.Recipient, _owner,
                expectedFingerprint, expectedConfig, out fingerprint, out digest, Preview.WorldName, temporaryReceipt, Preview.CatalogDigest);

        internal static string[] VerifyStoppedGenesis(CheckpointWriter stage, string expectedPath, Guid world, Guid recipient,
            EmbeddedLocalOwnerPin owner, string expectedFingerprint, string expectedConfig, out string fingerprint,
            out string digest, string expectedTitle = null, string temporaryReceipt = null, string catalogDigest = null)
        {
            string path = stage.RequireSoloImportStoppedLease();
            if (!string.Equals(path, expectedPath, EmbeddedLocalOwnerPin.PathComparison) ||
                !DedicatedWorldProfile.HasCurrentMarker(path))
                throw new InvalidDataException("Select the checked private Solo import stage.");
            RequireStageEntries(path, temporaryReceipt, catalogDigest != null);
            using var catalog = SoloContentCatalogPin.Hold(path, catalogDigest, fresh: true);
            // Pin these exact critical root files while the common readers
            // verify their bytes. Matching bytes through an alias are not
            // custody of a new self-contained stage.
            using var fence = OpenPrimary(Path.Combine(path, CheckpointWriter.WorldPackStageMarker));
            using var configFile = OpenPrimary(Path.Combine(path, "server.config.json"));
            using var currentFile = OpenPrimary(Path.Combine(path, "current.manifest"));
            using var template = OpenPrimary(Path.Combine(path, "template.save"));
            StoppedWorldPackCopy.RequireKnownDeliveryFence(stage);
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(path);
            foreach (string unexpected in new[] { "current.manifest.bak", "previous.manifest", "previous.manifest.bak",
                "server.config.json.bak", "operations", StoppedWorldPackProof.DeliveryMarker, StoppedWorldPackProof.RetirementMarker,
                StoppedWorldPackProof.ActivationPendingMarker, StoppedWorldPackProof.ActivatedMarker })
                if (StoppedWorldPackProof.MarkerExists(path, unexpected))
                    throw new InvalidDataException("A fresh Solo stage cannot contain prior pointers, a journal, or another transfer.");
            var config = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(path, "server.config.json"),
                canonicalDedicated: true, out digest);
            DedicatedWorldProfile.RejectRawImport(config);
            if ((expectedConfig != null && !string.Equals(digest, expectedConfig, StringComparison.OrdinalIgnoreCase)) ||
                config.WorldId != world.ToString("N") || (expectedTitle != null && config.WorldName != expectedTitle) ||
                config.WorldDirectory != "." || config.AdminIds.Count != 0 || config.WhitelistIds.Count != 0 ||
                config.EnableServerPlugins || config.ImportOwnerPlayerId != recipient)
                throw new InvalidDataException("The new Solo import configuration is not the expected owner-bound configuration.");
            if (!CheckpointWriter.TryLoadCurrentValidReadOnly(path, out var db, out var receipts, out var current) ||
                current.Generation != 1L || current.LastOperationId != 0 || db.LastOperationId != 0 ||
                db.WorldEpoch != 1UL || db.WorldId != config.WorldId || db.IsNewWorld || receipts.Count != 0 ||
                !VanillaOwnerImport.IsFreshBoundPrivateTransfer(db, recipient))
                throw new InvalidDataException("The new Solo import has no verified current genesis for the selected recipient.");
            DedicatedWorldProfile.RequirePlayableCheckpoint(db, current);
            owner.RequireExistingOrigin(db);
            SoloContentCatalogPin.RequireDatabase(db, catalogDigest, fresh: true);
            var files = CheckpointWriter.RequireSoloGenesisFiles(path, db);
            CheckpointWriter.ReadCheckpointTemplate(path, current, out _);
            fingerprint = current.DurableFingerprint();
            if (expectedFingerprint != null && !string.Equals(fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The verified Solo import cut differs from the exact converted genesis.");
            return files;
        }

        private byte[] Receipt(string fingerprint, string configDigest) =>
            _destination != null ? _destination.EncodeStagedProof(Preview.SaveSlot, Preview.ProfileSlot, Preview.Recipient,
                _primary.Name, _identity.Name, Preview.StageDirectory, Preview.SourceDigest, fingerprint, configDigest, Preview.CatalogDigest, _hostAttempt) :
            Encoding.ASCII.GetBytes(ReceiptTag + "\n" + Preview.SaveSlot.ToString(CultureInfo.InvariantCulture) + "\n" +
                Preview.ProfileSlot.ToString(CultureInfo.InvariantCulture) + "\n" + Preview.Recipient.ToString("N") + "\n" + Preview.WorldId.ToString("N") + "\n" +
                Preview.SourceDigest + "\n" + fingerprint + "\n" + configDigest + "\n");

        private static void RequireStageEntries(string path, string temporaryReceipt, bool hasCatalog)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(path))
            {
                string name = Path.GetFileName(entry);
                if (!GenesisFiles.Contains(name, StringComparer.Ordinal) &&
                    !(hasCatalog && name == WorldContentCatalog.FileName) &&
                    !string.Equals(entry, temporaryReceipt, EmbeddedLocalOwnerPin.PathComparison))
                    throw new InvalidDataException("The stopped Solo import contains an unexpected root entry.");
                if (name != "generations" && !CheckpointWriter.IsRegularCheckpointEntry(entry))
                    throw new InvalidDataException("A stopped Solo import root entry must be a regular file.");
            }
            string generations = Path.Combine(path, "generations");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(generations, allowMissing: false);
            foreach (string entry in Directory.EnumerateFileSystemEntries(generations))
                if (!string.Equals(Path.GetFileName(entry), "000001", StringComparison.Ordinal) &&
                    !string.Equals(Path.GetFileName(entry), "requires-wst8", StringComparison.Ordinal))
                    throw new InvalidDataException("The stopped Solo import contains another generation.");
        }

        internal static string ReservedStagePath(string root, Guid world) =>
            Path.Combine(root, CheckpointWriter.WorldPackStagePrefix + world.ToString("N"));

        private static void CreateFencedStage(string exactStage)
        {
            // A reserved basename already refuses all ordinary hosts, even
            // if interrupted between this exclusive mkdir and its first file.
            // Nothing is written before the durable physical fence. There is
            // no empty-directory move, alternate target or cleanup.
            StoppedWorldPackProof.CreateReservedSoloStageDirectory(exactStage);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(exactStage, allowMissing: false);
            if (Directory.EnumerateFileSystemEntries(exactStage).Any())
                throw new IOException("The newly reserved Solo stage is no longer empty.");
            byte[] fence = StoppedWorldPackCopy.NewStageFenceBytes();
            using (var file = new FileStream(Path.Combine(exactStage, CheckpointWriter.WorldPackStageMarker),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                file.Write(fence, 0, fence.Length);
                file.Flush(true);
            }
            CheckpointWriter.SyncStorageDirectory(exactStage);
            RequireStageEntriesBeforeGenesis(exactStage);
        }

        private static void RequireStageEntriesBeforeGenesis(string path)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(path, allowMissing: false);
            if (!Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName)
                .SequenceEqual(new[] { CheckpointWriter.WorldPackStageMarker }, StringComparer.Ordinal))
                throw new InvalidDataException("The newly reserved Solo stage is no longer empty.");
        }

        internal static FileStream OpenPrimary(string path)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(Path.GetDirectoryName(path), allowMissing: false);
            if (!CheckpointWriter.IsRegularCheckpointEntry(path))
                throw new InvalidDataException("The selected primary must be an existing regular file, not a backup or link.");
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (WindowsRegularReadHandle.Matches(stream.SafeFileHandle, path)) return stream;
            stream.Dispose();
            throw new InvalidDataException("The selected primary handle must be the exact regular, unlinked local file.");
        }

        internal static string ReadSourceDigest(FileStream primary)
        {
            RequireSourceLength(primary);
            primary.Position = 0;
            byte[] hash;
            using (var sha = SHA256.Create()) hash = sha.ComputeHash(primary);
            string overlay = AtomicSaveFile.VanillaCargoCheckpointPath(primary.Name, hash);
            if (StoppedWorldPackProof.MarkerExists(Path.GetDirectoryName(overlay), Path.GetFileName(overlay)))
                throw new InvalidDataException("The selected native primary has an active cargo overlay. Export a verified independent Solo copy first.");
            return IdentityCrypto.ToHex(hash);
        }

        internal static byte[] ReadApprovedBytes(FileStream primary, string digest)
        {
            RequireSourceLength(primary);
            primary.Position = 0;
            using var reader = new BinaryReader(primary, Encoding.UTF8, leaveOpen: true);
            int length = checked((int)primary.Length);
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length || primary.ReadByte() != -1 ||
                !string.Equals(CheckpointWriter.ComputeSha256Hex(bytes), digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The held native slot differs from the approved Solo snapshot.");
            return bytes;
        }

        private static void RequireSourceLength(FileStream primary)
        {
            if (primary.Length <= 0 || primary.Length > MaxSourceBytes)
                throw new InvalidDataException("The selected native primary is empty or outside Solo import limits.");
        }

        private void RecheckSelection()
        {
            if (!_stillSelected()) throw new InvalidDataException("The selected Solo slot or owner changed. Reconfirm before importing.");
            RequireSeparateRoot(Path.GetDirectoryName(Preview.StageDirectory), _primary.Name, _identity.Name);
            if (!WindowsRegularReadHandle.Matches(_primary.SafeFileHandle, _primary.Name) ||
                !WindowsRegularReadHandle.Matches(_identity.SafeFileHandle, _identity.Name))
                throw new InvalidDataException("The selected Solo slot or identity handle is no longer an exact regular, unlinked primary.");
            _identity.Position = 0;
            var current = EmbeddedLocalOwnerPin.ReadHeldPrimary(_identity);
            if (!_owner.MatchesSelection(_identity.Name, current.PlayerId, current.PublicKey))
                throw new InvalidDataException("The held local identity no longer matches the approved Solo import recipient.");
            if (ReadSourceDigest(_primary) != Preview.SourceDigest)
                throw new InvalidDataException("The held native slot differs from the approved Solo snapshot.");
            _destination?.RequireUnoccupied();
        }

        private static void RequireSeparateRoot(string stagingRoot, string source, string key)
        {
            RequireDistinctInputRoots(stagingRoot, source, key);
            StoppedWorldPackPreparation.RequireIndependentStorageParent(stagingRoot);
        }

        internal static void RequireDistinctInputRoots(string stagingRoot, string source, string key)
        {
            string root = stagingRoot + Path.DirectorySeparatorChar;
            foreach (string original in new[] { source, key })
            {
                string originals = Path.GetDirectoryName(original).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (root.StartsWith(originals, EmbeddedLocalOwnerPin.PathComparison) ||
                    originals.StartsWith(root, EmbeddedLocalOwnerPin.PathComparison))
                    throw new InvalidDataException("The private staging folder must be separate from the original Solo slot and identity folders.");
            }
        }

        internal static Guid StageWorldId(int slot, Guid owner, string digest, Guid hostAttempt = default) =>
            hostAttempt == Guid.Empty ? SoloActiveProof.DeriveStageWorldId(slot, owner, digest) :
                SoloActiveProof.DeriveHostAttemptWorldId(slot, owner, digest, hostAttempt);

        private void RequireIdle()
        {
            if (_operationActive) throw new InvalidOperationException("The Solo import already has an active operation.");
        }

        private void Release()
        {
            var identity = _identity; var primary = _primary;
            _identity = null; _primary = null;
            try { identity?.Dispose(); }
            finally { primary?.Dispose(); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                RequireIdle();
                Release();
            }
        }
    }
}
