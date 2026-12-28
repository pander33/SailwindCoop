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
        internal LocalInstanceSlot.Lease Lease => _lease;
        private readonly string _configDirectory;
        private readonly EmbeddedLocalOwnerPin _pin;
        internal readonly string KeyPath;
        internal Guid PlayerId => _pin.PlayerId;
        internal string PublicKey => _pin.PublicKey;
        internal string WorldRoot => EmbeddedLocalProfilePaths.WorldsUnder(_configDirectory);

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

        internal static bool TryReadForListing(string configDirectory, out EmbeddedOwnerProfile profile,
            out bool missingKey, out string error)
        {
            profile = null;
            missingKey = false;
            error = "";
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (lease == null)
            {
                error = "The local profile slot is unavailable or requires recovery.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(configDirectory))
            {
                error = "The configuration directory is unavailable.";
                return false;
            }
            try
            {
                string directory = Normalize(configDirectory);
                string key = KeyPathFor(directory, lease);
                string keyDir = Path.GetDirectoryName(key);
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
                if (!string.IsNullOrWhiteSpace(keyDir))
                    EmbeddedOwnedWorld.RequireUnlinkedDirectory(keyDir, allowMissing: true);
                CheckOrdinaryIfPresent(key);
                CheckOrdinaryIfPresent(key + ".bak");
                if (!File.Exists(key) && !File.Exists(key + ".bak"))
                {
                    missingKey = true;
                    return true;
                }
                VerifyKeyLocation(key);
                var pin = EmbeddedLocalOwnerPin.ReadExisting(key);
                if (!LocalInstanceSlot.IsActiveOwnerLease(lease))
                {
                    error = "The active local profile slot changed while reading the owner key.";
                    return false;
                }
                VerifyKeyLocation(key);
                profile = new EmbeddedOwnerProfile(lease, directory, key, pin);
                return true;
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                error = e.Message;
                return false;
            }
        }

        internal static bool TryRead(string configDirectory, out EmbeddedOwnerProfile profile)
        {
            profile = null;
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (lease == null || string.IsNullOrWhiteSpace(configDirectory)) return false;
            try
            {
                string directory = Normalize(configDirectory);
                string key = KeyPathFor(directory, lease);
                VerifyKeyLocation(key);
                var pin = EmbeddedLocalOwnerPin.ReadExisting(key);
                if (!LocalInstanceSlot.IsActiveOwnerLease(lease)) return false;
                VerifyKeyLocation(key);
                profile = new EmbeddedOwnerProfile(lease, directory, key, pin);
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        // Explicit owner action only. New may reuse its existing owner; the
        // separately confirmed first-import action can only create its own new primary.
        internal static bool TryInitializeForExplicitNew(string configDirectory, string saveDirectory,
            bool mayCreate, out EmbeddedOwnerProfile profile, bool requireCreated = false,
            LocalInstanceSlot.Lease expectedLease = null)
        {
            profile = null;
            // A separately displayed first-import selection cannot reselect whichever
            // slot happens to be active by the time the create reservation is acquired.
            var selected = requireCreated ? expectedLease : LocalInstanceSlot.ReadActiveOwnerLease();
            if (selected == null || string.IsNullOrWhiteSpace(configDirectory)) return false;

            using var initialization = LocalInstanceSlot.TryBeginOwnerKeyInitialization(selected);
            if (initialization == null) return false;
            bool StillEligible() => initialization.IsCurrent() &&
                !SlotCharacterReset.HasPendingMarker(selected.LockPath) && initialization.IsCurrent();
            if (!StillEligible()) return false;
            if (TryRead(configDirectory, out var existing))
            {
                if (requireCreated || !ReferenceEquals(existing._lease, selected) || !StillEligible()) return false;
                profile = existing;
                return true;
            }

            if (!mayCreate || string.IsNullOrWhiteSpace(saveDirectory)) return false;
            try
            {
                string config = Normalize(configDirectory);
                string saves = Normalize(saveDirectory);
                string key = KeyPathFor(config, selected);
                string keyDirectory = Path.GetDirectoryName(key);
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(config, allowMissing: false);
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(keyDirectory, allowMissing: true);
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(saves, allowMissing: true);
                if (!SlotCharacterReset.IsEmptyForNewOwner(keyDirectory, saves, selected.Slot) ||
                    !StillEligible()) return false;
                Directory.CreateDirectory(keyDirectory);
                bool OwnsCommitTarget()
                {
                    if (!StillEligible()) return false;
                    VerifyKeyLocation(key);
                    return StillEligible();
                }
                if (requireCreated)
                {
                    if (!IdentityCrypto.TryCreateMissingOwnerKeyWithOrigin(key, OwnsCommitTarget, out var actor, out var publicKey)) return false;
                    var primary = EmbeddedLocalOwnerPin.ReadExactPrimary(key);
                    if (!primary.MatchesSelection(key, actor, publicKey) || !StillEligible()) return false;
                    profile = new EmbeddedOwnerProfile(selected, config, key, primary);
                    return true;
                }
                if (!IdentityCrypto.TryCreateMissingOwnerKeyFile(key, OwnsCommitTarget) ||
                    !TryRead(config, out var created) || !ReferenceEquals(created._lease, selected) ||
                    !StillEligible()) return false;
                profile = created;
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        private static string KeyPathFor(string configDirectory, LocalInstanceSlot.Lease slot) =>
            Path.Combine(configDirectory, "SailwindCoop", LocalInstanceSlot.FormatSlotFileName("coop_identity.key", slot.Slot));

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
            catch (DirectoryNotFoundException) { }
        }
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool HasCachedEmbeddedOwnerProfile(EmbeddedOwnerProfile profile) =>
            profile != null && profile.IsHeld(CoopPaths.ProfileRoot) && profile.Matches(_identity) && PlayerId == profile.PlayerId;

        internal bool TryPrepareExplicitNewOwnerProfile(out EmbeddedOwnerProfile profile, bool requireCreated = false,
            LocalInstanceSlot.Lease expectedLease = null)
        {
            profile = null;
            if (_disposed || IsolatedUnityQa.FixtureBuild || State != DedicatedClientState.Idle) return false;
            // An already cached actor cannot become the author of another key
            // merely because its currently selected file went missing.
            var cached = _identity;
            if (requireCreated && cached != null) return false;
            if (!EmbeddedOwnerProfile.TryInitializeForExplicitNew(CoopPaths.ProfileRoot,
                    UnityEngine.Application.persistentDataPath, mayCreate: cached == null, out var exact, requireCreated, expectedLease) ||
                _disposed || State != DedicatedClientState.Idle || !ReferenceEquals(_identity, cached) ||
                (cached != null && !HasCachedEmbeddedOwnerProfile(exact))) return false;
            profile = exact;
            return true;
        }

        // Prepare the cached identity using only the ordinary existing key
        // decoder. The normal Connect path still has to sign its Hello.
        internal bool TryLoadEmbeddedOwnerProfile(EmbeddedOwnerProfile profile, PlayableWorldSelection selection)
        {
            if (_disposed || State != DedicatedClientState.Idle || profile == null ||
                !profile.VerifySelection(selection, CoopPaths.ProfileRoot)) return false;
            if (_identity != null) return HasCachedEmbeddedOwnerProfile(profile);
            ClientIdentity existing = null;
            try
            {
                existing = IdentityCrypto.ReadExistingKeyFile(profile.KeyPath);
                if (!profile.Matches(existing) || _identity != null || State != DedicatedClientState.Idle ||
                    !profile.VerifySelection(selection, CoopPaths.ProfileRoot)) return false;
                Bootstrap.BindProfile(profile.Lease);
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
