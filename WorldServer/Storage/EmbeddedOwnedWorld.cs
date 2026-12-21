using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // A choice from the caller's private worlds root and selected local slot. It
    // verifies provenance for opening storage, not a join, owner session or admin grant.
    // The controller must pin the current slot and prove possession on the ordinary route.
    internal sealed class EmbeddedOwnedWorld
    {
        private readonly EmbeddedLocalOwnerPin _owner;
        private readonly string _fingerprint;
        private readonly ulong _epoch;
        private readonly StoppedWorldPackProof _activation;
        private readonly string _activationConfigDigest;
        internal string WorldDirectory { get; }
        internal string WorldId { get; }
        internal long Generation { get; }
        internal bool IsNew => _fingerprint == null;

        private EmbeddedOwnedWorld(string directory, string worldId, EmbeddedLocalOwnerPin owner,
            ulong epoch = 0, GenerationManifest manifest = null, StoppedWorldPackProof activation = null,
            string activationConfigDigest = null)
        {
            WorldDirectory = directory;
            WorldId = worldId;
            _owner = owner;
            _epoch = epoch;
            Generation = manifest?.Generation ?? 0;
            _fingerprint = manifest?.DurableFingerprint();
            _activation = activation;
            _activationConfigDigest = activationConfigDigest;
        }

        internal static EmbeddedOwnedWorld SelectNew(string privateRoot, string selectedLocalIdentityPath)
        {
            Guid id = Guid.NewGuid();
            string worldId = id.ToString("N");
            string directory = ResolveDirectory(privateRoot, id, allowMissing: true);
            return new EmbeddedOwnedWorld(directory, worldId, EmbeddedLocalOwnerPin.ReadExisting(selectedLocalIdentityPath));
        }

        internal static EmbeddedOwnedWorld SelectCurrent(string privateRoot, Guid selectedWorldId, string selectedLocalIdentityPath)
        {
            string worldId = selectedWorldId.ToString("N");
            string directory = ResolveDirectory(privateRoot, selectedWorldId, allowMissing: false);
            CheckpointWriter.RequireUnstagedForHosting(directory);
            var owner = EmbeddedLocalOwnerPin.ReadExisting(selectedLocalIdentityPath);
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(directory);
            var activation = StoppedWorldPackProof.ReadCompletedActivationIfPresent(directory);
            stopped.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: true);
            if (!string.Equals(db.WorldId, worldId, StringComparison.Ordinal))
                throw new InvalidDataException("The selected directory does not contain its registered Embedded world.");

            // This is the ordinary Continue choice. A copied world must already
            // have completed activation; selecting it cannot move a marker,
            // reopen the retired source, or infer ownership from a recipient.
            string configDigest = null;
            if (activation != null)
            {
                var config = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(directory, "server.config.json"),
                    canonicalDedicated: true, out configDigest);
                if (PlayableWorldStartup.RequiresStandaloneForServerPlugins(config))
                    throw new InvalidDataException("Server plugins require the standalone Dedicated server.");
            }
            var choice = new EmbeddedOwnedWorld(directory, worldId, owner, db.WorldEpoch, current, activation, configDigest);
            choice.VerifyLoaded(db, current);
            return choice;
        }

        internal bool MatchesSelectedIdentity(string path, Guid playerId, string publicKey) =>
            _owner.MatchesSelection(path, playerId, publicKey);

        internal void VerifyLocation(string worldDirectory)
        {
            if (!string.Equals(WorldDirectory, Path.GetFullPath(worldDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("The Embedded world was redirected outside its selected directory.");
            RequireUnlinkedDirectory(WorldDirectory, allowMissing: IsNew);
        }

        internal void RequireMatchingConfig(ServerConfig config)
        {
            if (!string.Equals(config.WorldId, WorldId, StringComparison.Ordinal))
                throw new InvalidDataException("The Embedded configuration does not match the selected world.");
            if (_activation != null && !string.Equals(config.ExactPrimaryStartupDigest, _activationConfigDigest, StringComparison.Ordinal))
                throw new InvalidDataException("The transferred Embedded world's primary configuration changed. Select the current world again.");
        }

        internal void VerifyPreparedCurrent()
        {
            if (IsNew) throw new InvalidOperationException("The new world has no checkpoint yet.");
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(WorldDirectory);
            stopped.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: false);
            VerifyLoaded(db, current);
        }

        internal void VerifyNewBeforeOpening()
        {
            if (!IsNew) return;
            _owner.RequireUnchanged();
            if (DedicatedWorldProfile.IsInitializedOrIncomplete(WorldDirectory))
                throw new InvalidDataException("This New selection is no longer an empty Embedded directory.");
        }

        internal void VerifyLoaded(WorldDatabase db, GenerationManifest current)
        {
            _owner.RequireUnchanged();
            if (IsNew && db == null && current == null) return;
            if (IsNew || db == null || current == null || db.WorldId != WorldId || db.WorldEpoch != _epoch ||
                current.Generation != Generation || current.DurableFingerprint() != _fingerprint)
                throw new InvalidDataException("The Embedded world changed. Select the current checkpoint again before hosting.");
            _owner.RequireExistingOrigin(db);
            VerifyTransferActivation(db, current);
        }

        private void VerifyTransferActivation(WorldDatabase db, GenerationManifest current)
        {
            // Called again while opening under the ordinary writer lock. Two
            // missing markers must not turn a selected transfer into an
            // ordinary world with the very same checkpoint bytes.
            var seen = StoppedWorldPackProof.ReadCompletedActivationIfPresent(WorldDirectory);
            if (_activation == null ? seen != null : seen == null || !_activation.SameDelivery(seen))
                throw new InvalidDataException("The selected World Pack activation evidence changed. Select the current world again.");
            if (_activation == null) return;

            _activation.VerifySelectedCheckpoint(db, current);
            // The original cut still contains its recorded recipient. A
            // later ordinary checkpoint can legitimately consume that remainder.
            if (current.Generation == _activation.Generation &&
                (VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db) ?? Guid.Empty) != _activation.Recipient)
                throw new InvalidDataException("The selected World Pack does not match its recorded private import recipient.");
        }

        internal void RecordReadyGenesis(WorldDatabase database)
        {
            if (!IsNew || database.WorldId != WorldId)
                throw new InvalidOperationException("An Embedded origin can only be recorded for the selected new world.");
            _owner.RequireUnchanged();
            EmbeddedWorldOrigin.RecordNew(database, _owner.PlayerId, _owner.PublicKey);
        }

        private static string ResolveDirectory(string root, Guid id, bool allowMissing)
        {
            if (string.IsNullOrWhiteSpace(root) || id == Guid.Empty)
                throw new ArgumentException("Select an Embedded worlds root and non-empty world identifier.");
            string path = Path.Combine(Path.GetFullPath(root), id.ToString("N"));
            RequireUnlinkedDirectory(path, allowMissing);
            return path;
        }

        internal static void RequireUnlinkedDirectory(string directory, bool allowMissing)
        {
            for (var entry = new DirectoryInfo(directory); entry != null; entry = entry.Parent)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry.FullName); }
                catch (FileNotFoundException) when (allowMissing) { continue; }
                catch (DirectoryNotFoundException) when (allowMissing) { continue; }
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("Embedded world folders must be regular directories, not links.");
            }
        }
    }
}
