using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed class GenerationManifest
    {
        public string WorldId = "";
        public int SchemaVersion = WorldDatabase.CurrentSchemaVersion;
        // Set only from the verified world-state.bin header, never from manifest JSON.
        internal int VerifiedWorldStateVersion { get; set; }
        internal bool VerifiedPro6 { get; set; }
        public long Generation;
        public long ServerTick;
        public long CreatedUtcMs;
        public ulong LastOperationId;
        public string WorldStateSha256 = "";
        public string ProfilesSha256 = "";
        public string MarketsSha256 = "";
        public string SidecarsSha256 = "";
        public string TemplateSha256 = "";
        public DurableWorldFeatures RequiredDurableFeatures;

        public string ToJson()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "WorldId", WorldId ?? "" },
                { "SchemaVersion", SchemaVersion },
                { "Generation", Generation },
                { "ServerTick", ServerTick },
                { "LastOperationId", LastOperationId.ToString(CultureInfo.InvariantCulture) },
                { "WorldStateSha256", WorldStateSha256 ?? "" },
                { "ProfilesSha256", ProfilesSha256 ?? "" },
                { "MarketsSha256", MarketsSha256 ?? "" },
                { "SidecarsSha256", SidecarsSha256 ?? "" },
                { "TemplateSha256", TemplateSha256 ?? "" },
            };
            // Omit absent timestamps to preserve the canonical proof for legacy World Packs.
            if (CreatedUtcMs > 0) dict["CreatedUtcMs"] = CreatedUtcMs;
            if (RequiredDurableFeatures != DurableWorldFeatures.None)
                dict["RequiredDurableFeatures"] = (long)RequiredDurableFeatures;
            return SimpleJson.SerializeObject(dict);
        }

        internal string DurableFingerprint() =>
            CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(ToJson()));

        public static GenerationManifest FromJson(string json)
        {
            var map = SimpleJson.ParseObject(json);
            var m = new GenerationManifest();
            m.WorldId = SimpleJson.GetString(map, "WorldId", "");
            m.SchemaVersion = SimpleJson.GetInt(map, "SchemaVersion", WorldDatabase.CurrentSchemaVersion);
            // Keep bits this build does not know: the layout check must refuse them, not fall back to an older cut.
            long requiredFeatures = SimpleJson.GetLong(map, "RequiredDurableFeatures", 0L);
            if (requiredFeatures < 0 || requiredFeatures > uint.MaxValue) throw new InvalidDataException("Invalid checkpoint feature mask.");
            m.RequiredDurableFeatures = (DurableWorldFeatures)requiredFeatures;
            m.Generation = SimpleJson.GetLong(map, "Generation", 0L);
            m.CreatedUtcMs = SimpleJson.GetLong(map, "CreatedUtcMs", 0L);
            m.ServerTick = SimpleJson.GetLong(map, "ServerTick", 0L);
            string opStr = SimpleJson.GetString(map, "LastOperationId", "0");
            ulong.TryParse(opStr, NumberStyles.None, CultureInfo.InvariantCulture, out m.LastOperationId);
            m.WorldStateSha256 = SimpleJson.GetString(map, "WorldStateSha256", "");
            m.ProfilesSha256 = SimpleJson.GetString(map, "ProfilesSha256", "");
            m.MarketsSha256 = SimpleJson.GetString(map, "MarketsSha256", "");
            m.SidecarsSha256 = SimpleJson.GetString(map, "SidecarsSha256", "");
            m.TemplateSha256 = SimpleJson.GetString(map, "TemplateSha256", "");
            return m;
        }
    }

    internal sealed class CheckpointPublicationUncertainException : IOException
    {
        internal readonly ulong LastOperationId;

        internal CheckpointPublicationUncertainException(GenerationManifest manifest, Exception cause)
            : base("Checkpoint generation " + manifest.Generation + " may already be visible but its publication is not confirmed. " +
                "Restart from the verified checkpoint and journal before writing again.", cause)
        { LastOperationId = manifest.LastOperationId; }
    }

    public sealed partial class CheckpointWriter : IDisposable
    {
        private readonly string _worldDir;
        private readonly string _generationsDir;
        private readonly string _currentManifestPath;
        private readonly string _previousManifestPath;
        private FileStream _lockStream;
        // The periodic save runs on its own thread. Everything that changes or compares the published
        // files takes this gate. Never request the world's writer lock while holding it.
        private readonly object _filesGate = new object();
        private long _nextGeneration = 1;
        private bool _openedFromRecoveryPointer;
        private byte[] _primaryPointerAtRecoveryOpen;
        private byte[] _templateBytes = Array.Empty<byte>();
        private string _templateSha256 = "";
        private bool _disposed;
        // Shared by catalog publication and the verified Embedded end-of-session cut.
        private CheckpointPublicationUncertainException _catalogPublicationFailure;
        private readonly Dictionary<long, VerifiedRetainedGeneration> _verifiedRetainedGenerations = new Dictionary<long, VerifiedRetainedGeneration>();

        private sealed class VerifiedRetainedGeneration
        {
            internal string TemplateHash;
            internal string DirStamp;
            internal ulong LastOperationId;
        }

        public string TemplateSha256 => _templateSha256;
        public byte[] TemplateBytes => _templateBytes;
        public long CurrentGeneration => System.Threading.Volatile.Read(ref _nextGeneration) - 1;
        public bool LoadedFromPreviousFallback { get; private set; }
        internal long VerificationTicks { get; private set; }

        public CheckpointWriter(string worldDir) : this(worldDir, createDirectories: true) { }

        private CheckpointWriter(string worldDir, bool createDirectories)
        {
            if (string.IsNullOrWhiteSpace(worldDir))
                throw new ArgumentException("World directory must not be empty.", nameof(worldDir));

            _worldDir = worldDir;
            _generationsDir = Path.Combine(_worldDir, "generations");
            _currentManifestPath = Path.Combine(_worldDir, "current.manifest");
            _previousManifestPath = Path.Combine(_worldDir, "previous.manifest");
            if (createDirectories && ReadHostingFence(_worldDir) == null)
            {
                Directory.CreateDirectory(_worldDir);
                Directory.CreateDirectory(_generationsDir);
            }
        }

        internal const int MaxSidecarEntries = 4096;

        internal static bool HasSidecarRoom(WorldDatabase db, int additional)
        {
            if (additional < 0 || additional > MaxSidecarEntries) return false;
            int free = MaxSidecarEntries - additional - db.Sidecars.Count;
            // Avoid querying item/player projections on ordinary gameplay cuts.
            return free >= WorldDatabase.MaxCheckpointMaterializations || free >= 0 && free >= db.MissingCheckpointMaterializations();
        }

        internal const string PendingReplacementMarker = ".embedded-replacement.pending";
        internal const string DurableCommandArchiveMarker = "generations/requires-wst8";
        internal const string WorldPackStagePrefix = ".world-pack-stage-";
        internal const string WorldPackStageMarker = ".world-pack-staged";
        internal Action AfterDurableLayoutFenceForTest { get; set; }
        internal bool HasDurableCommandLayout => HasDurableCommandLayoutIn(_worldDir);

        internal static bool HasDurableCommandLayoutIn(string worldDir)
            => File.Exists(Path.Combine(worldDir, DurableCommandArchiveMarker));

        internal static bool RequiresNativeSocketMutationFence(string worldDir) =>
            HasDurableCommandLayoutIn(worldDir) &&
            (DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(worldDir)) &
                DurableWorldFeatures.NativeLampSocketsV1) != 0;

        internal static byte[] ReadVerifiedDurableCommandMarker(string worldDir)
        {
            string path = Path.Combine(worldDir, DurableCommandArchiveMarker);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Durable command layout marker is missing or not a regular file.");
            byte[] marker = ReadAllBytesShared(path, DurableWorldLayout.MaxMarkerBytes);
            DurableWorldLayout.Decode(marker);
            return marker;
        }

        internal void CreateFreshDurableCommandLayout(DurableWorldFeatures features)
        {
            if (_lockStream == null || WorldServerHost.HasExistingCheckpointArtifacts(_worldDir) ||
                File.Exists(TemplatePath(_worldDir)) ||
                Directory.Exists(Path.Combine(_worldDir, "plugin_data")))
                throw new InvalidDataException("Create durable command worlds in a fresh, isolated world directory.");
            // Legacy readers already refuse to initialize when generations contains any file.
            // Write the fence before the first template, journal or checkpoint pointer exists.
            WriteCheckpointEntry(Path.Combine(_worldDir, DurableCommandArchiveMarker), DurableWorldLayout.Encode(features));
            AfterDurableLayoutFenceForTest?.Invoke();
        }

        internal void VerifyCommandLayoutOnOpen(WorldDatabase world, GenerationManifest loaded)
            => VerifyCommandLayout(_worldDir, world, loaded);

        private static void VerifyCommandLayout(string worldDir, WorldDatabase world, GenerationManifest loaded)
        {
            bool durable = loaded.VerifiedWorldStateVersion == WorldDatabase.DurableCommandSchemaVersion;
            if (durable != HasDurableCommandLayoutIn(worldDir))
                throw new InvalidDataException("The selected checkpoint and durable world layout do not match.");
            if (!durable) return;
            var disk = DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(worldDir));
            if (!DurableWorldLayout.MarkerCovers(disk, world.RequiredDurableFeatures))
                throw new InvalidDataException("Checkpoint required features do not match the durable world marker.");

            foreach (string pointerName in new[]
            {
                "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak",
            })
            {
                string pointerPath = Path.Combine(worldDir, pointerName);
                if (File.Exists(pointerPath) && !IsRegularCheckpointEntry(pointerPath))
                    throw new InvalidDataException("Checkpoint pointer must be a regular local file.");
                if (!TryReadManifestFile(pointerPath, out GenerationManifest alternative) || alternative.Generation <= 0) continue;
                if (alternative.SchemaVersion != WorldDatabase.DurableCommandSchemaVersion ||
                    !DurableWorldLayout.MarkerCovers(disk, alternative.RequiredDurableFeatures) ||
                    DedicatedWorldProfile.IsPlayableLayout(loaded.RequiredDurableFeatures) &&
                        !string.Equals(alternative.WorldId, world.WorldId, StringComparison.Ordinal))
                    throw new InvalidDataException("An incompatible checkpoint pointer exists in a durable command world.");
                string genDir = Path.Combine(worldDir, "generations",
                    alternative.Generation.ToString("D6", CultureInfo.InvariantCulture));
                string worldStatePath = Path.Combine(genDir, "world-state.bin");
                if (!File.Exists(worldStatePath)) continue;
                // The operator may keep the whole world behind a link. Only the
                // entries inside it must be ordinary; owned Embedded worlds check
                // their complete path separately.
                if (!IsOrdinaryDirectory(Path.GetDirectoryName(genDir)) || !IsOrdinaryDirectory(genDir))
                    throw new InvalidDataException("Checkpoint folders inside a durable world must be regular directories, not links.");
                if (!IsRegularCheckpointEntry(worldStatePath))
                    throw new InvalidDataException("Checkpoint world-state file must be a regular local file.");
                using (var stream = new FileStream(worldStatePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length >= 4 && reader.ReadUInt32() != WorldDatabase.DurableCommandWorldMagic)
                        throw new InvalidDataException("A non-WST8 checkpoint exists behind a durable world pointer.");
                }
            }
        }

        private static bool IsOrdinaryDirectory(string path) =>
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

        // A completed offline copy still has the source UUID and epoch. Never
        // open a writer on it by changing the path or supplying an explicit
        // config. Read-only stopped verification deliberately does not use this.
        internal static void RequireUnstagedForHosting(string worldDir) => ReadHostingFence(worldDir);

        private static StoppedWorldPackProof ReadHostingFence(string worldDir)
        {
            if (StoppedWorldPackProof.MarkerExists(worldDir, StoppedWorldPackProof.RetirementMarker))
                throw new InvalidDataException("This World Pack source is marked retired for transfer. It is read-only and cannot be opened for hosting.");
            string leaf = Path.GetFileName(Path.GetFullPath(worldDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (leaf.StartsWith(WorldPackStagePrefix, StringComparison.OrdinalIgnoreCase) ||
                StoppedWorldPackProof.MarkerExists(worldDir, WorldPackStageMarker) ||
                StoppedWorldPackProof.MarkerExists(worldDir, StoppedWorldPackProof.DeliveryMarker) ||
                StoppedWorldPackProof.MarkerExists(worldDir, StoppedWorldPackProof.SoloImportReceipt))
                throw new InvalidDataException("This World Pack is staged offline. It cannot be opened for hosting.");
            return StoppedWorldPackProof.ReadCompletedActivationIfPresent(worldDir);
        }

        private void RequireWorldPackMutation(WorldDatabase snapshot = null, bool soloTemplate = false)
        {
            if (_soloGenesis != null && (soloTemplate || snapshot != null))
            {
                RequireSoloGenesisMutation(snapshot);
                return;
            }
            if (_soloContinue != null)
            {
                VerifySoloWriterProofForStartup(snapshot);
                return;
            }
            var activation = ReadHostingFence(_worldDir);
            if (activation == null) return;
            if (_lockStream?.CanWrite != true)
                throw new InvalidOperationException("An activated World Pack requires its ordinary verified writer lease.");
            if (snapshot != null) activation.VerifyWorldLineage(snapshot);
        }

        internal static void RequireNoPendingReplacement(string worldDir)
        {
            if (File.Exists(Path.Combine(worldDir, PendingReplacementMarker)))
                throw new InvalidDataException("A previous world replacement did not finish. Stop all hosts and recover the checkpoint from the .prior-world-* directory before removing .embedded-replacement.pending. No world was initialized.");
        }

        public void AcquireWorldLock()
        {
            AcquireWorldLockCore();
            try { RequireNoPendingReplacement(_worldDir); }
            catch { Dispose(); throw; }
        }

        internal void AcquireWorldLockForReplacementRollback(string expectedToken)
        {
            AcquireWorldLockCore();
            try
            {
                if (!string.Equals(File.ReadAllText(Path.Combine(_worldDir, PendingReplacementMarker)), expectedToken, StringComparison.Ordinal))
                    throw new InvalidDataException("Replacement marker does not match this rollback.");
            }
            catch { Dispose(); throw; }
        }

        private void AcquireWorldLockCore()
        {
            var before = ReadHostingFence(_worldDir);
            if (_lockStream != null) return;
            string lockPath = Path.Combine(_worldDir, "world.lock");
            _lockStream = OpenWriterLock(lockPath, before == null ? FileMode.OpenOrCreate : FileMode.Open);
            try
            {
                var current = ReadHostingFence(_worldDir);
                if (before != null && (current == null || !before.SameDelivery(current)))
                    throw new InvalidDataException("The World Pack activation audit changed while acquiring the writer lease.");
                if (current != null)
                {
                    var verified = current.VerifyLiteralCurrent(_worldDir);
                    LoadCheckpointTemplate(verified);
                    _nextGeneration = verified.Generation + 1;
                }
                WriteWorldLockMarker();
            }
            catch { Dispose(); throw; }
        }

        // Off Windows .NET takes a shared lock for every FileShare except None, so two servers could write one
        // world. The price there is that other .NET programs cannot read the process id while the world is open.
        private static FileStream OpenWriterLock(string path, FileMode mode) =>
            new FileStream(path, mode, FileAccess.ReadWrite,
                Environment.OSVersion.Platform == PlatformID.Win32NT ? FileShare.Read : FileShare.None);

        private void WriteWorldLockMarker()
        {
            _lockStream.SetLength(0);
            _lockStream.Position = 0;
            byte[] marker = Encoding.UTF8.GetBytes("pid=" + System.Diagnostics.Process.GetCurrentProcess().Id +
                ";utc=" + DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) + Environment.NewLine);
            _lockStream.Write(marker, 0, marker.Length);
            _lockStream.Flush(true);
        }

        private const string NeutralTemplateText = "SW_NEUTRAL_TEMPLATE_V1\n";

        internal static bool IsBlankNeutralTemplate(byte[] bytes)
        {
            // Generated non-NRBF sentinel. A prefix, truncated or future marker does
            // not prove that the imported world carried no native timers.
            if (bytes == null || bytes.Length != NeutralTemplateText.Length) return false;
            for (int i = 0; i < bytes.Length; i++)
                if (bytes[i] != NeutralTemplateText[i]) return false;
            return true;
        }

        public void EnsureTemplate(byte[] initialBytes = null, bool overwrite = false)
        {
            if (_soloGenesis != null)
            {
                if (overwrite || initialBytes == null || initialBytes.Length == 0)
                    throw new InvalidOperationException("The first private Solo template can only be created, not replaced.");
                RequireWorldPackMutation(soloTemplate: true);
                WriteCheckpointEntry(TemplatePath(_worldDir), initialBytes);
                _templateBytes = initialBytes;
                _templateSha256 = ComputeSha256Hex(initialBytes);
                return;
            }
            if (_soloContinue != null)
            {
                if (overwrite || initialBytes != null || _lockStream?.CanWrite != true)
                    throw new InvalidOperationException("The activated Solo template cannot be created or replaced.");
                _soloContinue.VerifySoloWriterProof();
                ReadVerifiedEmbeddedCurrent(_worldDir, out _, out _, out var current);
                LoadCheckpointTemplate(current);
                return;
            }
            if (StoppedWorldPackProof.HasActivationEvidence(_worldDir))
            {
                var activated = ReadHostingFence(_worldDir);
                if (overwrite || initialBytes != null || _lockStream?.CanWrite != true)
                    throw new InvalidOperationException("The activated World Pack requires its verified checkpoint template; it cannot be created or replaced.");
                LoadCheckpointTemplate(activated.VerifyLiteralCurrent(_worldDir));
                return;
            }

            string templatePath = TemplatePath(_worldDir);
            if (overwrite || !File.Exists(templatePath))
            {
                RequireWorldPackMutation();
                byte[] seed = initialBytes ?? Encoding.UTF8.GetBytes(NeutralTemplateText);
                WriteFileDurable(templatePath, seed);
            }
            _templateBytes = File.ReadAllBytes(templatePath);
            _templateSha256 = ComputeSha256Hex(_templateBytes);
        }

        internal void LoadCheckpointTemplate(GenerationManifest manifest)
        {
            if (StoppedWorldPackProof.HasActivationEvidence(_worldDir) &&
                !IsRegularCheckpointEntry(TemplatePath(_worldDir)))
                throw new InvalidDataException("The activated World Pack's checkpoint template must be an existing regular file.");
            _templateBytes = ReadCheckpointTemplate(_worldDir, manifest, out _templateSha256);
        }

        internal static byte[] ReadCheckpointTemplate(string worldDir, GenerationManifest manifest, out string hash)
        {
            // Validate and serve the same bytes. In particular, never turn a missing scene
            // baseline into a neutral save during a restart, a rollback, or a migration.
            string path = TemplatePath(worldDir);
            if (!File.Exists(path))
                throw new InvalidDataException("Checkpoint template.save is missing. Restore the matching world backup.");
            byte[] template = ReadAllBytesShared(path, 128 * 1024 * 1024);
            hash = ComputeSha256Hex(template);
            if (template.Length == 0 || !TemplateMatches(manifest, hash))
                throw new InvalidDataException("Checkpoint template.save is empty or has a checksum mismatch. Restore the matching world backup.");
            return template;
        }

        private static bool TemplateMatches(GenerationManifest manifest, string hash)
            => (manifest.VerifiedWorldStateVersion < 7 && string.IsNullOrEmpty(manifest.TemplateSha256)) ||
                string.Equals(hash, manifest.TemplateSha256, StringComparison.OrdinalIgnoreCase);

        internal GenerationManifest WriteAdminBaseline(WorldDatabase snapshot, IReadOnlyList<OperationReceiptRecord> receipts)
        {
            // Normal saves tolerate a failed rotation of previous.manifest. An admin WAL
            // entry must be replayable against either pointer, so require both here.
            lock (_filesGate)
            {
                var previous = WriteCheckpoint(snapshot, receipts);
                var current = WriteCheckpoint(snapshot, receipts);
                if (!TryLoadFromManifestPointerCore(_worldDir, _previousManifestPath, out _, out _, out var fallback) ||
                    fallback.Generation != previous.Generation ||
                    !TryLoadFromManifestPointerCore(_worldDir, _currentManifestPath, out _, out _, out var latest) ||
                    latest.Generation != current.Generation)
                    throw new IOException("Unable to verify both vessel administration checkpoints.");
                return current;
            }
        }

        internal Action BeforeCurrentManifestPublishForTest { get; set; }
        internal Action<string> BeforeStagedVerificationForTest { get; set; }
        internal Action<string> BeforeCatalogDirectorySyncForTest { get; set; }
        internal Action AfterCatalogCurrentManifestRenameForTest { get; set; }
        internal Action BeforePreviousManifestPublishForTest { get; set; }

        public GenerationManifest WriteCheckpoint(WorldDatabase snapshot, IReadOnlyList<OperationReceiptRecord> receipts) =>
            WriteCheckpointCore(snapshot, receipts, verifyEmbeddedStop: false);

        // Periodic saves may fail soft only when a still-valid literal primary proves
        // that no new recovery cut was published. An unknown rename is a storage fault.
        internal GenerationManifest WritePeriodicCheckpoint(WorldDatabase snapshot, IReadOnlyList<OperationReceiptRecord> receipts,
            out Exception recoverableFailure)
        {
            lock (_filesGate)
            {
                recoverableFailure = null;
                long beforeGeneration = CurrentGeneration;
                byte[] before;
                try { before = ReadCurrentPointerOrMissing(); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
                {
                    throw LatchPointerUncertainty(new GenerationManifest { LastOperationId = snapshot.LastOperationId }, e);
                }
                // The normal caller has just captured a healthy, committed WAL cut. A successful
                // intervening save transfers cleanup back to regular retention.
                if (_unpublishedPeriodic != null && _unpublishedPeriodic.Baseline != beforeGeneration)
                    _unpublishedPeriodic = null;
                if (_unpublishedPeriodic != null)
                {
                    if (!SamePointerBytes(_unpublishedPeriodic.Primary, before) || !CanRetryPeriodicCheckpoint(before, beforeGeneration, snapshot))
                        throw LatchPointerUncertainty(new GenerationManifest { LastOperationId = snapshot.LastOperationId },
                            new IOException("The original recovery cut no longer verifies."));
                    if (!_unpublishedPeriodic.TryDiscard(this))
                    {
                        recoverableFailure = new IOException("Unpublished generation " + _unpublishedPeriodic.Generation +
                            " is locked, changed or referenced. Keeping it intact. Automatic retries recheck it; an explicit save can advance the checkpoint.");
                        return null;
                    }
                    _unpublishedPeriodic = null;
                }
                var attempt = new PeriodicGeneration(beforeGeneration, before);
                try { return WriteCheckpointLocked(snapshot, receipts, verifyEmbeddedStop: false, attempt: attempt, periodicBefore: before); }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) &&
                    !(e is CheckpointPublicationUncertainException) && !(e is WalRecoveryRequiredException))
                {
                    if (!CanRetryPeriodicCheckpoint(before, beforeGeneration, snapshot))
                        throw LatchPointerUncertainty(new GenerationManifest { LastOperationId = snapshot.LastOperationId }, e);
                    if (attempt.Generation > 0) { attempt.Seal(); _unpublishedPeriodic = attempt; }
                    recoverableFailure = e;
                    return null;
                }
            }
        }

        private bool CanRetryPeriodicCheckpoint(byte[] before, long generation, WorldDatabase snapshot)
        {
            if (before == null || generation <= 0 || CurrentGeneration != generation || !CurrentPointerStillMatches(before) ||
                !TryLoadActivatedCurrentReadOnly(_worldDir, out var saved, out _, out var manifest) ||
                manifest.Generation != generation || saved.WorldId != snapshot.WorldId ||
                saved.WorldEpoch != snapshot.WorldEpoch || saved.LastOperationId > snapshot.LastOperationId) return false;
            try
            {
                ReadCheckpointTemplate(_worldDir, manifest, out _);
                return CatalogFilesMatch(_worldDir, PinnedCatalogFiles(saved)) && CurrentPointerStillMatches(before);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            { return false; }
        }

        internal GenerationManifest WriteEmbeddedMenuStopCheckpoint(WorldDatabase snapshot,
            IReadOnlyList<OperationReceiptRecord> receipts) =>
            WriteCheckpointCore(snapshot, receipts, verifyEmbeddedStop: true);

        private GenerationManifest WriteCheckpointCore(WorldDatabase snapshot, IReadOnlyList<OperationReceiptRecord> receipts,
            bool verifyEmbeddedStop)
        {
            lock (_filesGate) return WriteCheckpointLocked(snapshot, receipts, verifyEmbeddedStop);
        }

        private GenerationManifest WriteCheckpointLocked(WorldDatabase snapshot, IReadOnlyList<OperationReceiptRecord> receipts,
            bool verifyEmbeddedStop, PeriodicGeneration attempt = null, byte[] periodicBefore = null)
        {
            bool periodic = attempt != null;
            if (_disposed) throw new ObjectDisposedException(nameof(CheckpointWriter));
            if (_catalogPublicationFailure != null) throw _catalogPublicationFailure;
            if (verifyEmbeddedStop && (_lockStream == null || _soloGenesis != null))
                throw new InvalidOperationException("The final hosted checkpoint requires its running world's writer.");
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            RequireUniqueStarterProjectionNames(snapshot.Sidecars.Keys);
            // An earlier constructor cannot authorize writes after the
            // directory acquires an offline World Pack fence.
            RequireWorldPackMutation(snapshot);
            if (snapshot.IsDurableCommandWorld != HasDurableCommandLayout)
                throw new InvalidDataException("Cannot publish a world checkpoint outside its storage layout.");
            if (snapshot.IsDurableCommandWorld &&
                !DurableWorldLayout.MarkerCovers(DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(_worldDir)), snapshot.RequiredDurableFeatures))
                throw new InvalidDataException("Cannot publish a checkpoint with different required durable world features.");
            // Missing external dependencies are an ordinary pre-publication refusal,
            // not a new layout, a profile fence, or a staged generation.
            bool requiresCatalogCut = AtomicCatalogCheckpoint.VerifyPacks(_worldDir, snapshot) != null;
            if (string.IsNullOrEmpty(_templateSha256)) EnsureTemplate();

            // Advance the persisted reader floor before writing any incompatible generation files.
            if (System.Linq.Enumerable.Any(snapshot.Players.Values, p => p.HasPrivateMissionState))
                FencePrivateProfileCheckpoint();

            long gen = Math.Max(1, _nextGeneration);
            string genFolderName = gen.ToString("D6", CultureInfo.InvariantCulture);
            string genDir = Path.Combine(_generationsDir, genFolderName);
            if (_soloGenesis != null && (gen != 1L || StoppedWorldPackProof.MarkerExists(_generationsDir, genFolderName)))
                throw new IOException("The first private Solo generation is already occupied.");
            while (Directory.Exists(genDir))
            {
                gen++;
                genFolderName = gen.ToString("D6", CultureInfo.InvariantCulture);
                genDir = Path.Combine(_generationsDir, genFolderName);
            }
            string sidecarDir = Path.Combine(genDir, "sidecars");

            byte[] worldBytes = snapshot.SerializeWorldState();
            byte[] profilesBytes = snapshot.SerializeProfiles(receipts);
            byte[] marketsBytes = snapshot.SerializeMarkets();
            // Serialization can materialize optional state sidecars. Never publish
            // a generation that the same packed-sidecar reader would reject.
            if (!HasSidecarRoom(snapshot, 0)) throw new InvalidDataException("Invalid checkpoint sidecar count.");
            RequireUniqueStarterProjectionNames(snapshot.Sidecars.Keys);
            if (periodic) attempt.Claim(_generationsDir, gen); else Directory.CreateDirectory(genDir);
            Directory.CreateDirectory(sidecarDir);
            void WriteEntry(string path, byte[] bytes)
            {
                if (periodic) attempt.Write(path, bytes); else WriteCheckpointEntry(path, bytes);
            }

            WriteEntry(Path.Combine(genDir, "world-state.bin"), worldBytes);
            WriteEntry(Path.Combine(genDir, "profiles.bin"), profilesBytes);
            WriteEntry(Path.Combine(genDir, "markets.bin"), marketsBytes);

            byte[] sidecarsBytes = SerializeSidecars(snapshot.Sidecars);
            WriteEntry(Path.Combine(sidecarDir, "sidecars.pack"), sidecarsBytes);
            foreach (var kv in snapshot.Sidecars)
            {
                string safeName = SanitizeFileName(kv.Key) + ".bin";
                WriteEntry(Path.Combine(sidecarDir, safeName), kv.Value ?? Array.Empty<byte>());
            }

            var manifest = new GenerationManifest
            {
                WorldId = snapshot.WorldId,
                SchemaVersion = snapshot.SchemaVersion,
                Generation = gen,
                CreatedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ServerTick = snapshot.ServerTick,
                LastOperationId = snapshot.LastOperationId,
                WorldStateSha256 = ComputeSha256Hex(worldBytes),
                ProfilesSha256 = ComputeSha256Hex(profilesBytes),
                MarketsSha256 = ComputeSha256Hex(marketsBytes),
                SidecarsSha256 = ComputeSha256Hex(sidecarsBytes),
                TemplateSha256 = _templateSha256,
                RequiredDurableFeatures = snapshot.RequiredDurableFeatures,
            };

            string json = manifest.ToJson();
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            string candidatePath = Path.Combine(genDir, "manifest.json");
            WriteEntry(candidatePath, jsonBytes);

            BeforeStagedVerificationForTest?.Invoke(genDir);
            long verifyStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!TryLoadFromManifestPointerCore(_worldDir, candidatePath, out var verifiedWorld, out _, out var candidate,
                    allowPointerBackup: !requiresCatalogCut, enforceOfflineBounds: false) ||
                candidate.Generation != gen || verifiedWorld.LastOperationId != manifest.LastOperationId ||
                verifiedWorld.WorldId != manifest.WorldId || candidate.SidecarsSha256 != manifest.SidecarsSha256)
                throw new IOException("Could not verify the staged checkpoint before publication.");
            manifest.VerifiedWorldStateVersion = candidate.VerifiedWorldStateVersion;
            manifest.VerifiedPro6 = candidate.VerifiedPro6;
            ReadCheckpointTemplate(_worldDir, candidate, out string verifiedTemplateHash);
            if (snapshot.IsDurableCommandWorld) VerifyCommandLayout(_worldDir, verifiedWorld, candidate);

            // Prepare proof before any rename. If the verified staged bytes do
            // not name the same cut, leave the original primary and pin alone.
            string stagedAtomicContentPin = FingerprintAtomicContentCheckpoint(manifest);
            if (stagedAtomicContentPin != null && stagedAtomicContentPin != FingerprintAtomicContentCheckpoint(candidate))
                throw new InvalidDataException("Staged atomic catalog checkpoint pointer changed before publication.");

            GenerationManifest oldCurrent = null, oldPrevious = null;
            bool primaryWasGood = false, previousWasGood = false;
            byte[] stoppedBefore = null;
            if (_soloGenesis == null)
            {
                if (verifyEmbeddedStop)
                {
                    try { stoppedBefore = ReadCurrentPointerOrMissing(); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                    { throw LatchPointerUncertainty(manifest, ex); }
                }
                primaryWasGood = TryReadVerifiedRecoveryPointer(_currentManifestPath, verifiedTemplateHash, out oldCurrent);
                if (verifyEmbeddedStop)
                {
                    // A legacy empty world may not yet have a current pointer.
                    // Otherwise only this writer's exact verified primary is
                    // a reversible rollback point; a backup is not that cut.
                    // The exception is a primary that was already unusable when
                    // this writer opened: the backup it verified then is the cut,
                    // as long as nobody has touched the primary since.
                    bool openedFromBackup = _openedFromRecoveryPointer && !primaryWasGood &&
                        SamePointerBytes(_primaryPointerAtRecoveryOpen, stoppedBefore);
                    if (openedFromBackup &&
                        (!TryReadVerifiedRecoveryPointer(_currentManifestPath + ".bak", verifiedTemplateHash, out oldCurrent) ||
                         oldCurrent.Generation != CurrentGeneration))
                        TryReadVerifiedRecoveryPointer(_previousManifestPath, verifiedTemplateHash, out oldCurrent);
                    bool known = stoppedBefore == null && !openedFromBackup ? CurrentGeneration == 0 :
                        (primaryWasGood || openedFromBackup) && oldCurrent != null && oldCurrent.Generation == CurrentGeneration &&
                        oldCurrent.WorldId == manifest.WorldId && oldCurrent.LastOperationId <= manifest.LastOperationId;
                    if (!known || !CurrentPointerStillMatches(stoppedBefore))
                        throw LatchPointerUncertainty(manifest, new IOException("The previous hosted current pointer did not verify."));
                }
                else if (!primaryWasGood)
                    TryReadVerifiedRecoveryPointer(_currentManifestPath + ".bak", verifiedTemplateHash, out oldCurrent);
                previousWasGood = TryReadVerifiedRecoveryPointer(_previousManifestPath, verifiedTemplateHash, out oldPrevious);
            }

            // Do not collapse two independent pointers before the new current is durable.
            // AtomicSaveFile keeps the verified former primary as current.manifest.bak.
            try
            {
                BeforeCurrentManifestPublishForTest?.Invoke();
                if (requiresCatalogCut)
                {
                    AtomicCatalogCheckpoint.VerifyPacks(_worldDir, verifiedWorld);
                    // File contents were flushed. On Linux, also make every
                    // directory entry reachable after a crash, bottom-up, before
                    // publishing a pointer that relies on these names.
                    SyncCatalogDirectory(sidecarDir);
                    SyncCatalogDirectory(genDir);
                    SyncCatalogDirectory(_generationsDir);
                    SyncCatalogDirectory(Path.Combine(_worldDir, AtomicCatalogPackStore.ContentDirectoryName));
                    SyncCatalogDirectory(_worldDir);
                }
                VerificationTicks += System.Diagnostics.Stopwatch.GetTimestamp() - verifyStart;
                if (_soloGenesis != null)
                    AtomicSaveFile.WriteNew(_currentManifestPath, s => s.Write(jsonBytes, 0, jsonBytes.Length),
                        () => RequireSoloGenesisMutation(snapshot));
                else if (requiresCatalogCut || verifyEmbeddedStop || _soloContinue != null || periodic)
                    PublishVerifiedCurrentPointer(manifest, jsonBytes, !primaryWasGood, requiresCatalogCut,
                        verifyEmbeddedStop, periodic ? periodicBefore : stoppedBefore,
                        _soloContinue != null ? () => VerifySoloWriterProofForStartup(snapshot) : (Action)null, periodic);
                else
                    AtomicSaveFile.Write(_currentManifestPath, s => s.Write(jsonBytes, 0, jsonBytes.Length),
                        preserveBackup: !primaryWasGood);
            }
            catch (Exception ex) when (verifyEmbeddedStop && !(ex is CheckpointPublicationUncertainException) &&
                !CurrentPointerStillMatches(stoppedBefore))
            {
                throw LatchPointerUncertainty(manifest, ex);
            }
            _nextGeneration = gen + 1;
            _openedFromRecoveryPointer = false;
            _primaryPointerAtRecoveryOpen = null;
            _observedAtomicContentCheckpointPin = stagedAtomicContentPin;

            if (oldCurrent != null && (!previousWasGood || oldPrevious.Generation < oldCurrent.Generation))
            {
                try
                {
                    BeforePreviousManifestPublishForTest?.Invoke();
                    byte[] prevBytes = Encoding.UTF8.GetBytes(oldCurrent.ToJson());
                    AtomicSaveFile.Write(_previousManifestPath, s => s.Write(prevBytes, 0, prevBytes.Length),
                        preserveBackup: !previousWasGood);
                }
                catch
                {
                    // New current is already durable. Keep the independent older fallback and current backup.
                }
            }
            return manifest;
        }

        private CheckpointPublicationUncertainException LatchPointerUncertainty(GenerationManifest manifest, Exception cause) =>
            _catalogPublicationFailure ??= new CheckpointPublicationUncertainException(manifest, cause);

        private void PublishVerifiedCurrentPointer(GenerationManifest manifest, byte[] bytes, bool preserveBackup,
            bool catalog, bool verifyEmbeddedStop, byte[] stoppedBefore, Action beforeCommit = null, bool periodic = false)
        {
            // The common staged file is flushed before the single rename
            // boundary. A stopped Embedded world cannot retry an unknown rename,
            // only one that provably left the old pointer in place.
            AtomicSaveFile.WriteStaged(_currentManifestPath, s => s.Write(bytes, 0, bytes.Length), staged =>
            {
                beforeCommit?.Invoke();
                bool guardOriginal = verifyEmbeddedStop || periodic;
                byte[] original = guardOriginal ? stoppedBefore : ReadCurrentPointerOrMissing();
                if (guardOriginal && !CurrentPointerStillMatches(original))
                    throw LatchPointerUncertainty(manifest, new IOException("The current pointer changed before publication."));
                beforeCommit?.Invoke();
                try
                {
                    if (guardOriginal)
                        AtomicSaveFile.CommitUnchanged(staged, _currentManifestPath, preserveBackup, replaceExisting: original != null,
                            () => { beforeCommit?.Invoke(); return CurrentPointerStillMatches(original); });
                    else
                        AtomicSaveFile.Commit(staged, _currentManifestPath, preserveBackup);
                }
                catch (Exception ex)
                {
                    if (CurrentPointerStillMatches(original)) throw;
                    throw LatchPointerUncertainty(manifest, ex);
                }

                try
                {
                    if (catalog)
                    {
                        AfterCatalogCurrentManifestRenameForTest?.Invoke();
                        // Catalog durability requires a separate directory
                        // sync after publication and before rotating fallback.
                        SyncStorageDirectory(_worldDir);
                    }
                    if (guardOriginal && !CurrentPointerStillMatches(bytes))
                        throw new IOException("The published current pointer did not read back exactly.");
                }
                catch (Exception ex)
                {
                    throw LatchPointerUncertainty(manifest, ex);
                }
            });
        }

        private byte[] ReadCurrentPointerOrMissing()
        {
            try { return ReadAllBytesShared(_currentManifestPath, maximumBytes: 64 * 1024); }
            catch (FileNotFoundException) { return null; }
        }

        private bool CurrentPointerStillMatches(byte[] expected)
        {
            try
            {
                return SamePointerBytes(expected, ReadCurrentPointerOrMissing());
            }
            catch { return false; } // Cannot prove an unchanged pointer.
        }

        private static bool SamePointerBytes(byte[] expected, byte[] visible) => expected == null ? visible == null :
            visible != null && System.Linq.Enumerable.SequenceEqual(expected, visible);

        // Remember the unusable primary, so a later final save can tell "still the
        // same damaged file" from "someone published here meanwhile".
        private void ObserveRecoveryOpen()
        {
            try
            {
                _primaryPointerAtRecoveryOpen = ReadCurrentPointerOrMissing();
                _openedFromRecoveryPointer = true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { }
        }

        private void SyncCatalogDirectory(string path)
        {
            BeforeCatalogDirectorySyncForTest?.Invoke(path);
            SyncStorageDirectory(path);
        }

        private bool TryReadVerifiedRecoveryPointer(string path, string templateHash, out GenerationManifest manifest)
        {
            if (TryLoadFromManifestPointerCore(_worldDir, path, out var db, out _, out manifest,
                    allowPointerBackup: false, enforceOfflineBounds: false) &&
                manifest.LastOperationId == db.LastOperationId && TemplateMatches(manifest, templateHash))
            {
                try { AtomicCatalogCheckpoint.VerifyPacks(_worldDir, db); return true; }
                catch (InvalidDataException) { }
            }
            manifest = null;
            return false;
        }

        private struct GenerationEntry
        {
            public long Generation;
            public string DirectoryPath;
        }

        public int PruneOldGenerations(int keepCount, out ulong minRetainedLastOpId)
            => PruneOldGenerations(keepCount, out minRetainedLastOpId, 0);

        public int PruneOldGenerations(int keepCount, out ulong minRetainedLastOpId, int retainTenMinSlots = 0)
        {
            lock (_filesGate) return PruneOldGenerationsLocked(keepCount, out minRetainedLastOpId, retainTenMinSlots);
        }

        // The current, incomplete bucket is already covered by the newest generations.
        // Keep one cut per completed bucket, including when a checkpoint burst fits in a minute.
        private static void ProtectHistory(List<GenerationEntry> entries, HashSet<long> keep, int slots)
        {
            long newestBucket = -1;
            var selected = new HashSet<long>();
            for (int i = entries.Count - 1; i >= 0 && selected.Count < slots; i--)
            {
                var entry = entries[i];
                string path = Path.Combine(entry.DirectoryPath, "manifest.json");
                if (!TryReadManifestFile(path, out var manifest) || manifest.Generation != entry.Generation) continue;
                long created = manifest.CreatedUtcMs;
                if (created <= 0) created = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
                long bucket = created / 600_000L;
                if (newestBucket < 0) newestBucket = bucket;
                if (bucket < newestBucket && bucket >= newestBucket - slots && selected.Add(bucket))
                    keep.Add(entry.Generation);
            }
        }

        private int PruneOldGenerationsLocked(int keepCount, out ulong minRetainedLastOpId, int retainTenMinSlots = 0)
        {
            minRetainedLastOpId = 0UL;
            if (_catalogPublicationFailure != null) throw _catalogPublicationFailure;
            if (_disposed || keepCount <= 0 || !Directory.Exists(_generationsDir))
                return 0;
            RequireWorldPackMutation();

            int effectiveKeep = Math.Max(3, keepCount);
            var protectedGens = new HashSet<long>();
            TryProtectManifestPointer(_currentManifestPath, protectedGens);
            TryProtectManifestPointer(_currentManifestPath + ".bak", protectedGens);
            TryProtectManifestPointer(_previousManifestPath, protectedGens);
            TryProtectManifestPointer(_previousManifestPath + ".bak", protectedGens);

            string[] dirs;
            try { dirs = Directory.GetDirectories(_generationsDir); }
            catch { return 0; }

            var entries = new List<GenerationEntry>(dirs.Length);
            for (int i = 0; i < dirs.Length; i++)
            {
                string name = Path.GetFileName(dirs[i]);
                if (long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out long gen) && gen > 0)
                {
                    entries.Add(new GenerationEntry { Generation = gen, DirectoryPath = dirs[i] });
                }
            }
            if (entries.Count == 0)
                return 0;

            entries.Sort((a, b) => a.Generation.CompareTo(b.Generation));
            for (int i = Math.Max(0, entries.Count - effectiveKeep); i < entries.Count; i++)
                protectedGens.Add(entries[i].Generation);

            if (retainTenMinSlots > 0 && entries.Count > effectiveKeep)
                ProtectHistory(entries, protectedGens, Math.Min(12, retainTenMinSlots));

            int deleted = 0;
            var retained = new List<GenerationEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                GenerationEntry entry = entries[i];
                if (protectedGens.Contains(entry.Generation))
                {
                    retained.Add(entry);
                    continue;
                }
                try
                {
                    Directory.Delete(entry.DirectoryPath, recursive: true);
                    deleted++;
                }
                catch
                {
                    retained.Add(entry);
                }
            }

            if (retained.Count == 0)
                return deleted;

            long verifyStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                string templatePath = TemplatePath(_worldDir);
                if (!File.Exists(templatePath)) return deleted;
                byte[] template = ReadAllBytesShared(templatePath, 128 * 1024 * 1024);
                if (template.Length == 0) return deleted;
                string templateHash = ComputeSha256Hex(template);
                var retainedSet = new HashSet<long>();
                ulong minOp = ulong.MaxValue;
                for (int i = 0; i < retained.Count; i++)
                {
                    long gen = retained[i].Generation;
                    retainedSet.Add(gen);
                    string dirStamp = ComputeGenerationDirStamp(retained[i].DirectoryPath);
                    if (dirStamp != null &&
                        _verifiedRetainedGenerations.TryGetValue(gen, out var cached) &&
                        string.Equals(cached.TemplateHash, templateHash, StringComparison.Ordinal) &&
                        string.Equals(cached.DirStamp, dirStamp, StringComparison.Ordinal))
                    {
                        if (cached.LastOperationId < minOp) minOp = cached.LastOperationId;
                        continue;
                    }
                    string manPath = Path.Combine(retained[i].DirectoryPath, "manifest.json");
                    if (!TryReadVerifiedRecoveryPointer(manPath, templateHash, out var gm) ||
                        gm.Generation != gen)
                    {
                        _verifiedRetainedGenerations.Remove(gen);
                        return deleted; // No compaction when a retained cut cannot be proved.
                    }
                    // A generation-directory stamp says nothing about files
                    // outside it; never cache closure checks across retention.
                    if (dirStamp != null && !AtomicCatalogCheckpoint.IsRequired(gm.RequiredDurableFeatures))
                    {
                        _verifiedRetainedGenerations[gen] = new VerifiedRetainedGeneration
                        {
                            TemplateHash = templateHash,
                            DirStamp = dirStamp,
                            LastOperationId = gm.LastOperationId,
                        };
                    }
                    if (gm.LastOperationId < minOp) minOp = gm.LastOperationId;
                }
                if (_verifiedRetainedGenerations.Count > retainedSet.Count)
                {
                    var stale = new List<long>();
                    foreach (long k in _verifiedRetainedGenerations.Keys)
                        if (!retainedSet.Contains(k)) stale.Add(k);
                    for (int i = 0; i < stale.Count; i++)
                        _verifiedRetainedGenerations.Remove(stale[i]);
                }
                minRetainedLastOpId = minOp == ulong.MaxValue ? 0UL : minOp;
                return deleted;
            }
            finally
            {
                VerificationTicks += System.Diagnostics.Stopwatch.GetTimestamp() - verifyStart;
            }
        }

        private static string ComputeGenerationDirStamp(string dirPath)
        {
            try
            {
                if ((File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0) return null;
                string[] dirs = Directory.GetDirectories(dirPath, "*", SearchOption.AllDirectories);
                for (int i = 0; i < dirs.Length; i++)
                    if ((File.GetAttributes(dirs[i]) & FileAttributes.ReparsePoint) != 0) return null;
                string[] files = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                string prefix = dirPath.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
                                dirPath.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? dirPath
                    : dirPath + Path.DirectorySeparatorChar;
                var sb = new StringBuilder(files.Length * 64);
                for (int i = 0; i < files.Length; i++)
                {
                    var fi = new FileInfo(files[i]);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                    string rel = files[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? files[i].Substring(prefix.Length)
                        : fi.Name;
                    sb.Append(rel).Append(':')
                      .Append(fi.Length).Append(':')
                      .Append(fi.LastWriteTimeUtc.Ticks).Append('|');
                }
                return sb.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static void TryProtectManifestPointer(string pointerPath, HashSet<long> protectedGens)
        {
            if (TryReadManifestFile(pointerPath, out GenerationManifest m) && m.Generation > 0)
                protectedGens.Add(m.Generation);
        }

        private static bool TryReadManifestFile(string path, out GenerationManifest manifest)
        {
            manifest = null;
            try
            {
                if (!File.Exists(path)) return false;
                string json = File.ReadAllText(path, Encoding.UTF8);
                manifest = GenerationManifest.FromJson(json);
                return manifest != null && manifest.Generation > 0;
            }
            catch
            {
                manifest = null;
                return false;
            }
        }

        public bool TryLoadLatestValid(
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest loadedManifest)
        {
            db = null;
            receipts = new List<OperationReceiptRecord>();
            loadedManifest = null;
            LoadedFromPreviousFallback = false;
            _openedFromRecoveryPointer = false;
            _primaryPointerAtRecoveryOpen = null;
            _observedAtomicContentCheckpointPin = null;
            if (_catalogPublicationFailure != null) throw _catalogPublicationFailure;

            var activation = StoppedWorldPackProof.ReadCompletedActivationIfPresent(_worldDir);
            if (TryLoadFromManifestPointerCore(_worldDir, _currentManifestPath, out db, out receipts, out loadedManifest,
                    out InvalidDataException catalogFailure, out bool fromLiteralPrimary, allowPointerBackup: activation == null,
                    enforceOfflineBounds: false, requireRegularPaths: activation != null))
            {
                activation?.VerifySelectedCheckpoint(db, loadedManifest);
                // A verified, published generation with missing catalog bytes
                // cannot silently roll back to the previous selection.
                AtomicCatalogCheckpoint.VerifyPacks(_worldDir, db);
                _nextGeneration = loadedManifest.Generation + 1;
                // Recovery may have loaded current.manifest.bak while still
                // being the "current" path for ordinary storage purposes.
                if (fromLiteralPrimary)
                    _observedAtomicContentCheckpointPin = FingerprintAtomicContentCheckpoint(loadedManifest);
                else ObserveRecoveryOpen();
                return true;
            }

            if (catalogFailure != null) throw catalogFailure;
            if (activation != null)
                throw new InvalidDataException("The activated World Pack has no verified literal current checkpoint. Recover it offline.");

            if (TryLoadFromManifestPointerCore(_worldDir, _previousManifestPath, out db, out receipts, out loadedManifest,
                    out catalogFailure))
            {
                AtomicCatalogCheckpoint.VerifyPacks(_worldDir, db);
                LoadedFromPreviousFallback = true;
                _nextGeneration = loadedManifest.Generation + 1;
                ObserveRecoveryOpen();
                return true;
            }
            if (catalogFailure != null) throw catalogFailure;

            return false;
        }

        public static bool TryLoadLatestValidReadOnly(
            string worldDir,
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest loadedManifest)
        {
            db = null;
            receipts = new List<OperationReceiptRecord>();
            loadedManifest = null;
            if (string.IsNullOrWhiteSpace(worldDir) || !Directory.Exists(worldDir))
                return false;

            if (TryLoadFromManifestPointerCore(worldDir, Path.Combine(worldDir, "current.manifest"),
                out db, out receipts, out loadedManifest, out InvalidDataException catalogFailure))
                return ValidateReadOnlyLayout(worldDir, ref db, ref receipts, ref loadedManifest);
            if (catalogFailure == null &&
                TryLoadFromManifestPointerCore(worldDir, Path.Combine(worldDir, "previous.manifest"),
                    out db, out receipts, out loadedManifest))
                return ValidateReadOnlyLayout(worldDir, ref db, ref receipts, ref loadedManifest);

            if (catalogFailure != null) loadedManifest = null;
            return false;
        }

        // Transfer/restore bounds, not a limit on the ordinary world's current checkpoint.
        internal const int MaxOfflineComponentBytes = 128 * 1024 * 1024;
        internal const int MaxOfflineManifestBytes = 64 * 1024;

        internal static bool TryLoadCurrentValidReadOnly(
            string worldDir, out WorldDatabase db, out List<OperationReceiptRecord> receipts, out GenerationManifest manifest) =>
            TryLoadLiteralCurrentReadOnly(worldDir, out db, out receipts, out manifest, enforceOfflineBounds: true);

        // A stopped transfer's byte budget is not the normal writer's output
        // limit. Preserve a strict literal pointer and regular file paths,
        // but accept the same checkpoint sizes as its ordinary writer.
        internal static bool TryLoadActivatedCurrentReadOnly(
            string worldDir, out WorldDatabase db, out List<OperationReceiptRecord> receipts, out GenerationManifest manifest) =>
            TryLoadLiteralCurrentReadOnly(worldDir, out db, out receipts, out manifest, enforceOfflineBounds: false);

        private static bool TryLoadLiteralCurrentReadOnly(string worldDir,
            out WorldDatabase db, out List<OperationReceiptRecord> receipts, out GenerationManifest manifest,
            bool enforceOfflineBounds)
        {
            if (TryLoadFromManifestPointerCore(worldDir, Path.Combine(worldDir, "current.manifest"),
                out db, out receipts, out manifest, out InvalidDataException catalogFailure, out _, allowPointerBackup: false,
                enforceOfflineBounds: enforceOfflineBounds, requireRegularPaths: !enforceOfflineBounds))
                return ValidateReadOnlyLayout(worldDir, ref db, ref receipts, ref manifest);
            if (catalogFailure != null) manifest = null;
            return false;
        }

        private static bool ValidateReadOnlyLayout(string worldDir, ref WorldDatabase db,
            ref List<OperationReceiptRecord> receipts, ref GenerationManifest manifest)
        {
            try
            {
                VerifyCommandLayout(worldDir, db, manifest);
                AtomicCatalogCheckpoint.VerifyPacks(worldDir, db);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                db = null;
                receipts = new List<OperationReceiptRecord>();
                manifest = null;
                return false;
            }
        }

        private static bool TryLoadFromManifestPointerCore(
            string worldDir,
            string pointerPath,
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest manifest,
            bool allowPointerBackup = true,
            bool enforceOfflineBounds = true) =>
            TryLoadFromManifestPointerCore(worldDir, pointerPath, out db, out receipts, out manifest,
                out _, allowPointerBackup, enforceOfflineBounds);

        private static bool TryLoadFromManifestPointerCore(
            string worldDir,
            string pointerPath,
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest manifest,
            out InvalidDataException catalogFailure,
            bool allowPointerBackup = true,
            bool enforceOfflineBounds = true) =>
            TryLoadFromManifestPointerCore(worldDir, pointerPath, out db, out receipts, out manifest,
                out catalogFailure, out _, allowPointerBackup, enforceOfflineBounds);

        private static bool TryLoadFromManifestPointerCore(
            string worldDir,
            string pointerPath,
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest manifest,
            out InvalidDataException catalogFailure,
            out bool fromLiteralPrimary,
            bool allowPointerBackup = true,
            bool enforceOfflineBounds = true,
            bool requireRegularPaths = false)
        {
            fromLiteralPrimary = false;
            db = null;
            receipts = new List<OperationReceiptRecord>();
            manifest = null;
            catalogFailure = null;
            if (!File.Exists(pointerPath) && !File.Exists(pointerPath + ".bak"))
                return false;

            try
            {
                if (requireRegularPaths && !IsRegularCheckpointEntry(pointerPath))
                    return false;
                bool parsedPrimary = true;
                manifest = allowPointerBackup
                    ? ReadManifestShared(pointerPath, out parsedPrimary)
                    : GenerationManifest.FromJson(Encoding.UTF8.GetString(ReadAllBytesShared(pointerPath, maximumBytes: MaxOfflineManifestBytes)));
                if (manifest == null || manifest.Generation <= 0) return false;
                string genDir = Path.Combine(worldDir, "generations", manifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
                string worldPath = Path.Combine(genDir, "world-state.bin");
                string profilesPath = Path.Combine(genDir, "profiles.bin");
                string marketsPath = Path.Combine(genDir, "markets.bin");
                if (!File.Exists(worldPath) || !File.Exists(profilesPath) || !File.Exists(marketsPath))
                    return false;

                bool boundedRead = !allowPointerBackup && enforceOfflineBounds;
                int perFileLimit = boundedRead ? MaxOfflineComponentBytes : int.MaxValue;
                if ((boundedRead || requireRegularPaths) && ((File.GetAttributes(Path.GetDirectoryName(genDir)) |
                    File.GetAttributes(genDir)) & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (requireRegularPaths && (!IsRegularCheckpointEntry(worldPath) ||
                    !IsRegularCheckpointEntry(profilesPath) || !IsRegularCheckpointEntry(marketsPath)))
                    return false;
                byte[] worldBytes = ReadAllBytesShared(worldPath, perFileLimit);
                byte[] profilesBytes = ReadAllBytesShared(profilesPath, perFileLimit);
                byte[] marketsBytes = ReadAllBytesShared(marketsPath, perFileLimit);

                if (!string.Equals(ComputeSha256Hex(worldBytes), manifest.WorldStateSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ComputeSha256Hex(profilesBytes), manifest.ProfilesSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ComputeSha256Hex(marketsBytes), manifest.MarketsSha256, StringComparison.OrdinalIgnoreCase))
                    return false;

                var loaded = new WorldDatabase();
                int sourceFormatVersion;
                try { loaded.LoadWorldState(worldBytes, out sourceFormatVersion); }
                catch (WorldDatabase.UnsupportedVesselRigException ex)
                {
                    // The hashes above match the selected manifest. Falling back here would silently erase
                    // later progress, even though no bytes were corrupt. Preserve both generations.
                    catalogFailure = new InvalidDataException("Cannot open the selected checkpoint without changing a ship's rig: " + ex.Message, ex);
                    manifest = null;
                    return false;
                }
                DurableWorldFeatures verifiedLayout = loaded.RequiredDurableFeatures;
                bool catalogRequired = AtomicCatalogCheckpoint.IsRequired(verifiedLayout);
                Dictionary<string, byte[]> loadedSidecars;
                try
                {
                    if (catalogRequired && manifest.RequiredDurableFeatures != verifiedLayout)
                        throw new InvalidDataException("The selected checkpoint's catalog layout does not match its world state.");
                    loadedSidecars = ReadVerifiedSidecars(genDir, manifest, perFileLimit, requireRegularPaths);
                    if (loaded.IsDurableCommandWorld)
                    {
                        // Extension readers may already have used the embedded mask to decode typed rows.
                        // A separately verified pack must not supply, remove or change that layout.
                        loaded.Sidecars.TryGetValue(DurableWorldLayout.FeatureSidecar, out byte[] embeddedFeatures);
                        byte[] packedFeatures = null;
                        loadedSidecars?.TryGetValue(DurableWorldLayout.FeatureSidecar, out packedFeatures);
                        if (embeddedFeatures == null ? packedFeatures != null :
                            packedFeatures == null || !System.Linq.Enumerable.SequenceEqual(embeddedFeatures, packedFeatures))
                            throw new InvalidDataException("Checkpoint sidecars do not match the durable world feature stamp.");
                    }
                    if (catalogRequired)
                    {
                        if (loadedSidecars == null) throw new InvalidDataException("Missing checkpoint sidecars.");
                        AtomicCatalogCheckpoint.Read(verifiedLayout, loadedSidecars);
                    }
                }
                catch (Exception ex) when (catalogRequired)
                {
                    // The marker was decoded from verified world-state bytes, not
                    // a possibly bad pointer. Missing provenance cannot silently
                    // switch a published atomic catalog to an older generation.
                    catalogFailure = new InvalidDataException("Cannot verify the selected checkpoint's atomic catalog references: " +
                        ex.Message, ex);
                    manifest = null;
                    return false;
                }
                receipts = loaded.LoadProfiles(profilesBytes);
                manifest.VerifiedPro6 = profilesBytes.Length >= 4 && profilesBytes[0] == 0x36 && profilesBytes[1] == 0x4f && profilesBytes[2] == 0x52 && profilesBytes[3] == 0x50;
                loaded.LoadMarkets(marketsBytes);
                if (loadedSidecars != null)
                {
                    foreach (var kv in loadedSidecars)
                        loaded.Sidecars[kv.Key] = kv.Value;
                }
                loaded.ImportLegacyMissionProfiles();
                loaded.RestoreSpawnSidecar();
                loaded.RestoreHousesSidecar();
                if (manifest.RequiredDurableFeatures != loaded.RequiredDurableFeatures) return false;
                manifest.VerifiedWorldStateVersion = sourceFormatVersion;
                db = loaded;
                fromLiteralPrimary = parsedPrimary;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static GenerationManifest ReadManifestShared(string pointerPath, out bool fromLiteralPrimary)
        {
            fromLiteralPrimary = false;
            byte[] primary = null;
            if (File.Exists(pointerPath))
            {
                try
                {
                    primary = ReadAllBytesShared(pointerPath);
                    var m = GenerationManifest.FromJson(Encoding.UTF8.GetString(primary));
                    if (m != null && m.Generation > 0)
                    {
                        fromLiteralPrimary = true;
                        return m;
                    }
                }
                catch { }
            }

            string bakPath = pointerPath + ".bak";
            if (File.Exists(bakPath))
            {
                byte[] bak = ReadAllBytesShared(bakPath);
                return GenerationManifest.FromJson(Encoding.UTF8.GetString(bak));
            }

            fromLiteralPrimary = primary != null;
            return primary != null ? GenerationManifest.FromJson(Encoding.UTF8.GetString(primary)) : null;
        }

        private static byte[] ReadAllBytesShared(string path, int maximumBytes = int.MaxValue)
        {
            if (maximumBytes != int.MaxValue && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A world snapshot file must not be a link.");
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream())
            {
                if (fs.Length > maximumBytes) throw new InvalidDataException("A checkpoint file exceeds transfer bounds.");
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static byte[] SerializeSidecars(Dictionary<string, byte[]> sidecars)
        {
            using (var ms = new MemoryStream(256))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                if (sidecars == null || sidecars.Count == 0)
                {
                    bw.Write(0);
                    return ms.ToArray();
                }

                var keys = new List<string>(sidecars.Keys);
                keys.Sort(StringComparer.Ordinal);
                bw.Write(keys.Count);
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    byte[] payload = sidecars[key] ?? Array.Empty<byte>();
                    bw.Write(key ?? "");
                    bw.Write(payload.Length);
                    if (payload.Length > 0) bw.Write(payload);
                }
                return ms.ToArray();
            }
        }

        internal static Dictionary<string, byte[]> ReadPinnedCheckpointSidecars(string worldDir, GenerationManifest manifest)
        {
            string root = Path.Combine(worldDir, "generations");
            string genDir = Path.Combine(root, manifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
            if (((File.GetAttributes(root) | File.GetAttributes(genDir)) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Cannot verify sidecars in a linked checkpoint.");
            return ReadVerifiedSidecars(genDir, manifest, MaxOfflineComponentBytes) ??
                throw new InvalidDataException("Missing pinned checkpoint sidecars.");
        }

        internal static bool IsRegularCheckpointEntry(string path)
        {
            try
            {
                return (File.GetAttributes(path) &
                    (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static Dictionary<string, byte[]> ReadVerifiedSidecars(string generationDir, GenerationManifest manifest,
            int maximumBytes, bool requireRegularPaths = false)
        {
            if (string.IsNullOrEmpty(manifest.SidecarsSha256)) return null;
            string sidecarDirectory = Path.Combine(generationDir, "sidecars");
            string pack = Path.Combine(sidecarDirectory, "sidecars.pack");
            if ((maximumBytes != int.MaxValue || requireRegularPaths) &&
                (File.GetAttributes(sidecarDirectory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Cannot verify linked checkpoint sidecars.");
            if (requireRegularPaths && !IsRegularCheckpointEntry(pack))
                throw new InvalidDataException("The selected checkpoint sidecar pack is not an existing regular file.");
            byte[] bytes = ReadAllBytesShared(pack, maximumBytes);
            return ReadVerifiedSidecarPack(bytes, manifest);
        }

        internal static Dictionary<string, byte[]> ReadVerifiedSidecarPack(byte[] bytes, GenerationManifest manifest,
            Func<string, bool> retain = null)
        {
            if (!string.Equals(ComputeSha256Hex(bytes), manifest.SidecarsSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Checkpoint sidecar checksum mismatch.");
            bool canonical = AtomicCatalogCheckpoint.IsRequired(manifest.RequiredDurableFeatures);
            return retain == null ? DeserializeSidecars(bytes, canonical) : DeserializeSidecarSelection(bytes, canonical, retain);
        }

        private static Dictionary<string, byte[]> DeserializeSidecars(byte[] bytes, bool requireCanonical) =>
            DeserializeSidecarSelection(bytes, requireCanonical, retain: null);

        private static Dictionary<string, byte[]> DeserializeSidecarSelection(byte[] bytes, bool requireCanonical,
            Func<string, bool> retain)
        {
            var dict = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (bytes == null || bytes.Length < 4)
            {
                if (requireCanonical) throw new InvalidDataException("Missing or truncated checkpoint sidecars.");
                return dict;
            }
            using (var ms = new MemoryStream(bytes, false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, true))
            {
                int count = br.ReadInt32();
                if (count < 0 || count > MaxSidecarEntries)
                    throw new InvalidDataException("Invalid sidecar count: " + count);
                string previous = null;
                for (int i = 0; i < count; i++)
                {
                    string key = br.ReadString();
                    if (requireCanonical && previous != null && string.CompareOrdinal(previous, key) >= 0)
                        throw new InvalidDataException("Invalid checkpoint sidecar order or duplicate key.");
                    previous = key;
                    int len = br.ReadInt32();
                    if (len < 0 || len > 32 * 1024 * 1024 || ms.Position + len > ms.Length)
                        throw new InvalidDataException("Invalid sidecar length: " + len);
                    if (retain == null || retain(key))
                        dict[key] = len == 0 ? Array.Empty<byte>() : br.ReadBytes(len);
                    else
                        ms.Seek(len, SeekOrigin.Current);
                }
                if (requireCanonical && ms.Position != ms.Length)
                    throw new InvalidDataException("Trailing checkpoint sidecar data.");
            }
            return dict;
        }

        private static void WriteFileDurable(string path, byte[] bytes)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(data ?? Array.Empty<byte>());
                return IdentityCrypto.ToHex(digest);
            }
        }

        // Only the reserved starter entitlement projections need a shorter disk name.
        // sidecars.pack retains their exact semantic keys; existing readers and old
        // generations never need to decode a projection filename.
        private static void RequireUniqueStarterProjectionNames(IEnumerable<string> keys)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in keys)
                if ((WorldContentStarterBeltLedger.IsReserved(key) || WorldPrefabAuthority.IsReserved(key)) && !names.Add(SanitizeFileName(key)))
                    throw new InvalidDataException("World Content starter entitlement filenames collide.");
        }

        private static string SanitizeFileName(string key)
        {
            if (WorldPrefabAuthority.IsReserved(key)) return "world.allowed-prefabs-v1";
            if (WorldContentStarterBeltLedger.IsReserved(key))
            {
                // A dot is deliberately impossible in the generic sanitizer's output,
                // preventing arbitrary ordinary sidecar keys from impersonating this
                // namespace. Distinct reserved keys are collision-checked before writes.
                return "wc-starter." + ComputeSha256Hex(Encoding.UTF8.GetBytes(key)).Substring(0, 32).ToLowerInvariant();
            }
            if (string.IsNullOrEmpty(key)) return "sidecar";
            var sb = new StringBuilder(key.Length);
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            lock (_filesGate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_lockStream != null)
                {
                    try { _lockStream.Dispose(); } catch { }
                    _lockStream = null;
                }
            }
        }
    }
}
