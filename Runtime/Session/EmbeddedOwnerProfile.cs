using System;
using System.IO;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One observed normal client slot, not a grant. Holding a reference does
    // not keep a switched-out lease alive or confer any server privilege.
    internal sealed class EmbeddedOwnerProfile
    {
        private readonly LocalInstanceSlot.Lease _lease;
        private readonly string _configDirectory;
        private readonly EmbeddedLocalOwnerPin _pin;
        internal readonly string KeyPath;
        internal Guid PlayerId => _pin.PlayerId;
        internal string PublicKey => _pin.PublicKey;
        internal string WorldRoot => Path.Combine(_configDirectory, "SailwindCoop", "embedded-worlds");

        private EmbeddedOwnerProfile(LocalInstanceSlot.Lease lease, string directory, string path,
            EmbeddedLocalOwnerPin pin)
        { _lease = lease; _configDirectory = directory; KeyPath = path; _pin = pin; }

        internal static bool IsReadFailure(Exception error) =>
            error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
            error is ArgumentException || error is FormatException || error is NotSupportedException ||
            error is System.Security.SecurityException ||
            error is AggregateException aggregate && AllReadFailures(aggregate);

        private static bool AllReadFailures(AggregateException error)
        {
            var failures = error.Flatten().InnerExceptions;
            foreach (var failure in failures)
                if (!IsReadFailure(failure)) return false;
            return failures.Count != 0;
        }

        internal static bool TryRead(string configDirectory, out EmbeddedOwnerProfile profile)
        {
            profile = null;
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (lease == null || string.IsNullOrWhiteSpace(configDirectory)) return false;
            try
            {
                string directory = Normalize(configDirectory);
                string key = Path.Combine(directory, "SailwindCoop",
                    LocalInstanceSlot.FormatSlotFileName("coop_identity.key", lease.Slot));
                VerifyKeyLocation(key);
                var pin = EmbeddedLocalOwnerPin.ReadExisting(key);
                if (!LocalInstanceSlot.IsActiveOwnerLease(lease)) return false;
                VerifyKeyLocation(key);
                profile = new EmbeddedOwnerProfile(lease, directory, key, pin);
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        internal bool IsHeld(string configDirectory)
        {
            if (string.IsNullOrWhiteSpace(configDirectory) || !LocalInstanceSlot.IsActiveOwnerLease(_lease)) return false;
            try { return string.Equals(Normalize(configDirectory), _configDirectory, EmbeddedLocalOwnerPin.PathComparison); }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        internal bool MatchesSelection(PlayableWorldSelection selection) =>
            selection?.OwnedWorld?.MatchesSelectedIdentity(KeyPath, PlayerId, PublicKey) == true;

        internal bool VerifySelection(PlayableWorldSelection selection, string configDirectory)
        {
            if (!IsHeld(configDirectory) || !MatchesSelection(selection)) return false;
            try
            {
                VerifyKeyLocation(KeyPath);
                _pin.RequireUnchanged();
                return IsHeld(configDirectory);
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        internal bool VerifyStandardLocation(PlayableWorldSelection selection)
        {
            var owned = selection?.OwnedWorld;
            if (owned == null || !Guid.TryParseExact(owned.WorldId, "N", out var id) || id == Guid.Empty ||
                !string.Equals(id.ToString("N"), owned.WorldId, StringComparison.Ordinal)) return false;
            try
            {
                owned.VerifyLocation(Path.Combine(WorldRoot, owned.WorldId));
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        internal bool Matches(ClientIdentity value) =>
            value?.PlayerId == PlayerId && value.PublicKey?.Length == 32 &&
            string.Equals(IdentityCrypto.ToHex(value.PublicKey), PublicKey, StringComparison.Ordinal);

        private static string Normalize(string directory)
        {
            string full = Path.GetFullPath(directory);
            return full.Length > Path.GetPathRoot(full).Length
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }

        private static void VerifyKeyLocation(string key)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(Path.GetDirectoryName(key), allowMissing: false);
            CheckOrdinaryIfPresent(key);
            CheckOrdinaryIfPresent(key + ".bak");
        }

        private static void CheckOrdinaryIfPresent(string file)
        {
            try
            {
                if ((File.GetAttributes(file) &
                    (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new InvalidDataException("The selected owner key must be an ordinary local profile file.");
            }
            catch (FileNotFoundException) { }
        }
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool HasCachedEmbeddedOwnerProfile(EmbeddedOwnerProfile profile) =>
            profile != null && profile.IsHeld(Paths.ConfigPath) && profile.Matches(_identity) && PlayerId == profile.PlayerId;

        // Prepare the cached identity using only the ordinary existing key
        // decoder. The normal Connect path still has to sign its Hello.
        internal bool TryLoadEmbeddedOwnerProfile(EmbeddedOwnerProfile profile, PlayableWorldSelection selection)
        {
            if (_disposed || State != DedicatedClientState.Idle || profile == null ||
                !profile.VerifySelection(selection, Paths.ConfigPath)) return false;
            if (_identity != null) return HasCachedEmbeddedOwnerProfile(profile);
            ClientIdentity existing = null;
            try
            {
                existing = IdentityCrypto.ReadExistingKeyFile(profile.KeyPath);
                if (!profile.Matches(existing) || _identity != null || State != DedicatedClientState.Idle ||
                    !profile.VerifySelection(selection, Paths.ConfigPath)) return false;
                _identity = existing;
                PlayerId = existing.PlayerId;
                existing = null;
                return true;
            }
            catch (Exception e) when (EmbeddedOwnerProfile.IsReadFailure(e)) { return false; }
            finally
            {
                if (existing?.PrivateKey != null) Array.Clear(existing.PrivateKey, 0, existing.PrivateKey.Length);
            }
        }
    }
}
