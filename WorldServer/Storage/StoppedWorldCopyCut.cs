using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // Offline validation of a prepared self-contained copy from a trusted local
    // source. It checks the closed current cut and durable ownership, not the
    // retained-history inventory or dependency manifest. It never writes or starts a world.
    internal sealed class StoppedWorldCopyCut
    {
        private readonly CheckpointWriter _source;
        private readonly EmbeddedLocalOwnerPin _owner;
        private readonly CutFacts _sourceCut;

        internal string WorldId => _sourceCut.WorldId;
        internal Guid OwnerPlayerId => _owner.PlayerId;
        internal string Fingerprint => _sourceCut.Fingerprint;
        internal string PrimaryConfigDigest => _sourceCut.ConfigDigest;
        internal ulong WorldEpoch => _sourceCut.WorldEpoch;
        internal long Generation => _sourceCut.Generation;
        internal ulong OperationId => _sourceCut.OperationId;
        internal Guid? PendingRecipient => _sourceCut.PendingRecipient;

        private StoppedWorldCopyCut(CheckpointWriter source, EmbeddedLocalOwnerPin owner, CutFacts sourceCut)
        {
            _source = source;
            _owner = owner;
            _sourceCut = sourceCut;
        }

        internal static StoppedWorldCopyCut Capture(CheckpointWriter source, string selectedCurrentFingerprint,
            string selectedLocalIdentityPath)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            source.RequireStoppedWorldLease();
            if (string.IsNullOrWhiteSpace(selectedCurrentFingerprint))
                throw new InvalidDataException("Select the exact published checkpoint before verifying its copy.");
            var owner = EmbeddedLocalOwnerPin.ReadExisting(selectedLocalIdentityPath);
            var cut = ReadClosed(source, selectedCurrentFingerprint, owner, isStage: false);
            owner.RequireUnchanged();
            return new StoppedWorldCopyCut(source, owner, cut);
        }

        internal PreparedStage VerifyStage(CheckpointWriter stage) => PreparedStage.Read(this, stage);

        private CutFacts ReadPair(CheckpointWriter stage)
        {
            if (stage == null) throw new ArgumentNullException(nameof(stage));
            string source = DirectoryPrefix(_source.RequireStoppedWorldLease());
            string target = DirectoryPrefix(stage.RequireStoppedWorldLease());
            if (source.StartsWith(target, EmbeddedLocalOwnerPin.PathComparison) ||
                target.StartsWith(source, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("Source and staged worlds must be distinct, non-overlapping directories.");

            _owner.RequireUnchanged();
            var current = ReadClosed(_source, _sourceCut.Fingerprint, _owner, isStage: false);
            if (!current.SameDurableCut(_sourceCut) || current.ConfigDigest != _sourceCut.ConfigDigest)
                throw new InvalidDataException("The selected source world or primary configuration changed. Confirm a fresh transfer.");
            var staged = ReadClosed(stage, _sourceCut.Fingerprint, _owner, isStage: true);
            if (!staged.SameDurableCut(_sourceCut))
                throw new InvalidDataException("The stage does not match the selected durable world or import recipient.");
            // A config editor does not necessarily acquire world.lock. Don't
            // let an edit during the potentially long staged scan go unnoticed.
            RequireUnchangedPrimary(Path.Combine(source, "server.config.json"), _sourceCut.ConfigDigest);
            _owner.RequireUnchanged();
            return staged;
        }

        private static string DirectoryPrefix(string path) =>
            path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        private static CutFacts ReadClosed(CheckpointWriter stopped, string fingerprint, EmbeddedLocalOwnerPin owner, bool isStage)
        {
            string path = stopped.RequireStoppedWorldLease();
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(path, allowMissing: false);
            if (!isStage && (StoppedWorldPackProof.MarkerExists(path, StoppedWorldPackProof.SoloImportReceipt) ||
                SoloActiveProof.ReadIfCompleted(path) != null))
                throw new InvalidDataException("This Solo world is staged offline and cannot be captured as a World Pack source.");
            if (!isStage && StoppedWorldPackProof.HasActivationEvidence(path))
                StoppedWorldPackProof.ReadCompletedActivationIfPresent(path);
            if (!DedicatedWorldProfile.HasCurrentMarker(path))
                throw new InvalidDataException("The selected copy does not have the current playable world profile.");
            // Only a self-contained config supplies these explicit staging rules.
            // Moving the stage cannot later redirect it to the old temporary path.
            string configPath = Path.Combine(path, "server.config.json");
            var config = ServerConfig.ReadRequiredPrimaryConfig(configPath, canonicalDedicated: true, out string configDigest);
            DedicatedWorldProfile.RequireWorldId(config.WorldId);
            DedicatedWorldProfile.RejectRawImport(config);
            if (!config.PointsAtWorld(configPath, path) || (isStage && config.WorldDirectory != "."))
                throw new InvalidDataException("The world needs a self-contained configuration; the stage must use WorldDirectory '.'.");
            config.ValidateCargoTradeModes();
            DedicatedGameplayPolicy.Apply(config);
            // Require exactly the regular, canonical segment names that Owned
            // Continue can open. Unlike startup, a transfer never repairs WAL.
            var cut = PortableWorldTransfer.ReadSnapshotLocked(stopped, config, includeCatalogEvidence: false,
                expectedManifestFingerprint: fingerprint, requireRegularWalPaths: true);
            DedicatedWorldProfile.RequirePlayableCheckpoint(cut.Database, cut.Manifest);
            if (!string.Equals(config.WorldId, cut.Database.WorldId, StringComparison.Ordinal) ||
                cut.ThroughOperationId != cut.Manifest.LastOperationId)
                throw new InvalidDataException("The world must match its primary configuration and have a closed checkpoint. Checkpoint and stop it first.");

            // This proof is never inferred from an admin grant, world directory,
            // or intended recipient. A Dedicated world may carry the same origin
            // from Embedded; an unregistered world's owner is not reconstructed.
            owner.RequireExistingOrigin(cut.Database);
            var recipient = VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(cut.Database);
            if (recipient.HasValue && config.ImportOwnerPlayerId != recipient.Value)
                throw new InvalidDataException("The configured import recipient differs from the private checkpoint record.");
            RequireUnchangedPrimary(configPath, configDigest);
            return new CutFacts(cut, configDigest, recipient, config.EnableServerPlugins);
        }

        private static void RequireUnchangedPrimary(string path, string digest)
        {
            ServerConfig.ReadRequiredPrimaryConfig(path, canonicalDedicated: true, out string current);
            if (current != digest)
                throw new InvalidDataException("The primary configuration changed during transfer verification.");
        }

        private sealed class CutFacts
        {
            internal readonly string WorldId, Fingerprint, ConfigDigest;
            internal readonly ulong WorldEpoch, OperationId;
            internal readonly long Generation;
            internal readonly Guid? PendingRecipient;
            internal readonly bool RequiresStandalonePlugins;

            internal CutFacts(PortableWorldTransfer.Snapshot cut, string configDigest, Guid? recipient, bool requiresStandalonePlugins)
            {
                WorldId = cut.Database.WorldId;
                WorldEpoch = cut.Database.WorldEpoch;
                Generation = cut.Manifest.Generation;
                OperationId = cut.Manifest.LastOperationId;
                Fingerprint = cut.Manifest.DurableFingerprint();
                ConfigDigest = configDigest;
                PendingRecipient = recipient;
                RequiresStandalonePlugins = requiresStandalonePlugins;
            }

            internal bool SameDurableCut(CutFacts other) =>
                WorldId == other.WorldId && WorldEpoch == other.WorldEpoch && Generation == other.Generation &&
                OperationId == other.OperationId && Fingerprint == other.Fingerprint && PendingRecipient == other.PendingRecipient;
        }

        // Bound to both continuous stopped leases. Reopening the same paths
        // does not revive approval. The caller must independently verify a full
        // copy, destination policy and dependencies before any publication.
        internal sealed class PreparedStage
        {
            private readonly StoppedWorldCopyCut _selected;
            private readonly CheckpointWriter _stage;
            internal string PrimaryConfigDigest { get; }
            internal bool RequiresStandalonePlugins { get; }

            internal static PreparedStage Read(StoppedWorldCopyCut selected, CheckpointWriter stage) =>
                new PreparedStage(selected, stage, selected.ReadPair(stage));

            private PreparedStage(StoppedWorldCopyCut selected, CheckpointWriter stage, CutFacts verifiedStage)
            {
                _selected = selected;
                _stage = stage;
                PrimaryConfigDigest = verifiedStage.ConfigDigest;
                RequiresStandalonePlugins = verifiedStage.RequiresStandalonePlugins;
            }

            internal void Recheck()
            {
                if (_selected.ReadPair(_stage).ConfigDigest != PrimaryConfigDigest)
                    throw new InvalidDataException("The prepared stage's primary configuration changed. Verify the stage again.");
            }

            // For a caller that just verified the whole cut under these same
            // leases and then hashed payloads, recheck small externally edited
            // inputs without placing another large read after the final fence.
            internal void RecheckOwnerAndPrimaries()
            {
                RequireUnchangedPrimary(Path.Combine(_selected._source.RequireStoppedWorldLease(), "server.config.json"),
                    _selected._sourceCut.ConfigDigest);
                RequireUnchangedPrimary(Path.Combine(_stage.RequireStoppedWorldLease(), "server.config.json"), PrimaryConfigDigest);
                _selected._owner.RequireUnchanged();
            }
        }
    }
}
