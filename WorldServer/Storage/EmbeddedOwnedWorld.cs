using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // A choice from the caller's private worlds root and selected local slot. It
    // verifies provenance for opening storage, not a join, owner session or admin grant.
    // The controller must pin the current slot and prove possession on the ordinary route.
    internal sealed class EmbeddedOwnedWorld
    {
        private readonly string _identityPath, _ownerPublicKey, _fingerprint;
        private readonly Guid _ownerId;
        private readonly ulong _epoch;
        internal string WorldDirectory { get; }
        internal string WorldId { get; }
        internal long Generation { get; }
        internal bool IsNew => _fingerprint == null;

        private EmbeddedOwnedWorld(string directory, string worldId, string identityPath,
            Guid ownerId, string ownerPublicKey, ulong epoch = 0, GenerationManifest manifest = null)
        {
            WorldDirectory = directory;
            WorldId = worldId;
            _identityPath = identityPath;
            _ownerId = ownerId;
            _ownerPublicKey = ownerPublicKey;
            _epoch = epoch;
            Generation = manifest?.Generation ?? 0;
            _fingerprint = manifest?.DurableFingerprint();
        }

        internal static EmbeddedOwnedWorld SelectNew(string privateRoot, string selectedLocalIdentityPath)
        {
            Guid id = Guid.NewGuid();
            string worldId = id.ToString("N");
            string directory = ResolveDirectory(privateRoot, id, allowMissing: true);
            string keyPath = Path.GetFullPath(selectedLocalIdentityPath);
            ReadLocalIdentity(keyPath, out var owner, out var key);
            return new EmbeddedOwnedWorld(directory, worldId, keyPath, owner, key);
        }

        internal static EmbeddedOwnedWorld SelectCurrent(string privateRoot, Guid selectedWorldId, string selectedLocalIdentityPath)
        {
            string worldId = selectedWorldId.ToString("N");
            string directory = ResolveDirectory(privateRoot, selectedWorldId, allowMissing: false);
            string keyPath = Path.GetFullPath(selectedLocalIdentityPath);
            ReadLocalIdentity(keyPath, out var owner, out var key);
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(directory);
            stopped.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: true);
            if (!string.Equals(db.WorldId, worldId, StringComparison.Ordinal))
                throw new InvalidDataException("The selected directory does not contain its registered Embedded world.");
            EmbeddedWorldOrigin.RequireExisting(db, owner, key);
            return new EmbeddedOwnedWorld(directory, worldId, keyPath, owner, key, db.WorldEpoch, current);
        }

        private static StringComparison PathComparison =>
            Path.DirectorySeparatorChar == (char)92 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // Binds the runtime's current local-slot choice to the same selection.
        // This is a comparison only, not a proof of possession or grant.
        internal bool MatchesSelectedIdentity(string path, Guid playerId, string publicKey)
        {
            if (string.IsNullOrWhiteSpace(path) || playerId != _ownerId ||
                !string.Equals(publicKey, _ownerPublicKey, StringComparison.Ordinal)) return false;
            try { return string.Equals(Path.GetFullPath(path), _identityPath, PathComparison); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            { return false; }
        }

        internal void VerifyLocation(string worldDirectory)
        {
            if (!string.Equals(WorldDirectory, Path.GetFullPath(worldDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), PathComparison))
                throw new InvalidDataException("The Embedded world was redirected outside its selected directory.");
            RequireUnlinkedDirectory(WorldDirectory, allowMissing: IsNew);
        }

        internal void RequireMatchingConfig(ServerConfig config)
        {
            if (!string.Equals(config.WorldId, WorldId, StringComparison.Ordinal))
                throw new InvalidDataException("The Embedded configuration does not match the selected world.");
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
            RequireSameLocalIdentity();
            if (DedicatedWorldProfile.IsInitializedOrIncomplete(WorldDirectory))
                throw new InvalidDataException("This New selection is no longer an empty Embedded directory.");
        }

        internal void VerifyLoaded(WorldDatabase db, GenerationManifest current)
        {
            RequireSameLocalIdentity();
            if (IsNew && db == null && current == null) return;
            if (IsNew || db == null || current == null || db.WorldId != WorldId || db.WorldEpoch != _epoch ||
                current.Generation != Generation || current.DurableFingerprint() != _fingerprint)
                throw new InvalidDataException("The Embedded world changed. Select the current checkpoint again before hosting.");
            EmbeddedWorldOrigin.RequireExisting(db, _ownerId, _ownerPublicKey);
        }

        internal void RecordReadyGenesis(WorldDatabase database)
        {
            if (!IsNew || database.WorldId != WorldId)
                throw new InvalidOperationException("An Embedded origin can only be recorded for the selected new world.");
            RequireSameLocalIdentity();
            EmbeddedWorldOrigin.RecordNew(database, _ownerId, _ownerPublicKey);
        }

        private void RequireSameLocalIdentity()
        {
            ReadLocalIdentity(_identityPath, out var actor, out var key);
            if (actor != _ownerId || !string.Equals(key, _ownerPublicKey, StringComparison.Ordinal))
                throw new InvalidDataException("The selected local profile changed. Select the Embedded world again.");
        }

        private static void ReadLocalIdentity(string existingPath, out Guid playerId, out string publicKey)
        {
            ClientIdentity identity = null;
            try
            {
                identity = IdentityCrypto.ReadExistingKeyFile(existingPath);
                if (identity == null || identity.PlayerId == Guid.Empty || identity.PublicKey?.Length != 32)
                    throw new InvalidDataException("The selected profile does not have a usable local identity.");
                playerId = identity.PlayerId;
                publicKey = IdentityCrypto.ToHex(identity.PublicKey);
            }
            finally
            {
                // Storage retains a comparison, never a signing key or a credential.
                if (identity?.PrivateKey != null) Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length);
            }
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
