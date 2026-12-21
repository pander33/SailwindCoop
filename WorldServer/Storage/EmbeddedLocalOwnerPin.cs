using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One explicitly selected, existing local profile. Keep only the public
    // comparison and the exact slot path; normal admission proves possession.
    internal sealed class EmbeddedLocalOwnerPin
    {
        private readonly string _identityPath;
        private readonly bool _exactPrimary;
        internal Guid PlayerId { get; }
        internal string PublicKey { get; }
        internal static StringComparison PathComparison =>
            Path.DirectorySeparatorChar == (char)92 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private EmbeddedLocalOwnerPin(string identityPath, Guid playerId, string publicKey, bool exactPrimary = false)
        {
            _identityPath = identityPath;
            _exactPrimary = exactPrimary;
            PlayerId = playerId;
            PublicKey = publicKey;
        }

        internal static EmbeddedLocalOwnerPin ReadExisting(string selectedLocalIdentityPath)
        {
            string path = Path.GetFullPath(selectedLocalIdentityPath);
            ClientIdentity identity = null;
            try
            {
                identity = IdentityCrypto.ReadExistingKeyFile(path);
                if (identity == null || identity.PlayerId == Guid.Empty || identity.PublicKey?.Length != 32)
                    throw new InvalidDataException("The selected profile does not have a usable local identity.");
                return new EmbeddedLocalOwnerPin(path, identity.PlayerId, IdentityCrypto.ToHex(identity.PublicKey));
            }
            finally
            {
                if (identity?.PrivateKey != null) Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length);
            }
        }

        internal static EmbeddedLocalOwnerPin ReadExactPrimary(string selectedLocalIdentityPath)
        {
            string path = Path.GetFullPath(selectedLocalIdentityPath);
            if (!CheckpointWriter.IsRegularCheckpointEntry(path))
                throw new InvalidDataException("The selected profile requires its exact regular local identity primary.");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!WindowsRegularReadHandle.Matches(file.SafeFileHandle, path))
                throw new InvalidDataException("The selected profile requires its exact single-link local identity primary.");
            IdentityCrypto.ReadHeldPrimaryPublicIdentity(file, out Guid id, out string key);
            if (!WindowsRegularReadHandle.Matches(file.SafeFileHandle, path))
                throw new InvalidDataException("The selected local identity primary changed while reading.");
            return new EmbeddedLocalOwnerPin(path, id, key, exactPrimary: true);
        }

        internal static EmbeddedLocalOwnerPin ReadHeldPrimary(FileStream heldPrimary)
        {
            IdentityCrypto.ReadHeldPrimaryPublicIdentity(heldPrimary, out Guid id, out string key);
            return new EmbeddedLocalOwnerPin(Path.GetFullPath(heldPrimary.Name), id, key, exactPrimary: true);
        }

        internal bool MatchesSelection(string path, Guid playerId, string publicKey)
        {
            if (string.IsNullOrWhiteSpace(path) || playerId != PlayerId ||
                !string.Equals(publicKey, PublicKey, StringComparison.Ordinal)) return false;
            try { return string.Equals(Path.GetFullPath(path), _identityPath, PathComparison); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            { return false; }
        }

        internal bool MatchesStoredKeyLocation(string expectedKeyName, string expectedPathPin) =>
            string.Equals(Path.GetFileName(_identityPath), expectedKeyName, StringComparison.Ordinal) &&
            StoppedWorldPackProof.PathPin(_identityPath) == expectedPathPin;

        internal void RequireUnchanged()
        {
            var current = _exactPrimary ? ReadExactPrimary(_identityPath) : ReadExisting(_identityPath);
            if (current.PlayerId != PlayerId || !string.Equals(current.PublicKey, PublicKey, StringComparison.Ordinal))
                throw new InvalidDataException("The selected local profile changed. Select the world again.");
        }

        internal void RequireExactPrimaryUnchanged()
        {
            var current = ReadExactPrimary(_identityPath);
            if (current.PlayerId != PlayerId || !string.Equals(current.PublicKey, PublicKey, StringComparison.Ordinal))
                throw new InvalidDataException("The selected local profile changed. Select the world again.");
        }

        internal void RequireExistingOrigin(WorldDatabase state) =>
            EmbeddedWorldOrigin.RequireExisting(state, PlayerId, PublicKey);
    }
}
