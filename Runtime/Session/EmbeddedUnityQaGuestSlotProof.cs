#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.IO;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Binds observations to the supervisor's expected, independently reviewed
    // A/B approved-inputs.json digest. This type does not verify its file or
    // authorize a launch, a connection, or an identity.
    internal sealed class EmbeddedUnityQaStagePin
    {
        internal readonly string Run, ManifestSha256;

        private EmbeddedUnityQaStagePin(string run, string digest)
        { Run = run; ManifestSha256 = digest; }

        internal static bool TryCreateExpected(string run, string digest, out EmbeddedUnityQaStagePin pin)
        {
            pin = null;
            if (!Guid.TryParseExact(run, "N", out Guid id) || id == Guid.Empty || run != id.ToString("N") ||
                digest == null || digest.Length != 64) return false;
            bool nonzero = false;
            foreach (char c in digest)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
                nonzero |= c != '0';
            }
            if (!nonzero) return false;
            pin = new EmbeddedUnityQaStagePin(run, digest.ToLowerInvariant());
            return true;
        }

        internal bool Matches(EmbeddedUnityQaStagePin other) => other != null &&
            Run == other.Run && ManifestSha256 == other.ManifestSha256;
    }

    // Public identity fields only. This is a local QA observation, not proof of
    // possession, admission, rights, or a replacement for the signed Hello.
    internal sealed class EmbeddedUnityQaGuestSlotProof
    {
        internal readonly EmbeddedUnityQaStagePin Stage;
        internal readonly int Slot;
        internal readonly Guid PlayerId;
        internal readonly string PublicKey;

        internal EmbeddedUnityQaGuestSlotProof(EmbeddedUnityQaStagePin stage, int slot, Guid playerId, string publicKey)
        { Stage = stage; Slot = slot; PlayerId = playerId; PublicKey = publicKey; }

        // A later trusted supervisor may compare this observation with its
        // independently expected pairing. No caller can get an ACL from it.
        internal bool MatchesExpected(EmbeddedUnityQaStagePin expected, int selectedGuestSlot, EmbeddedUnityQaOwnerPin owner)
            => Stage?.Matches(expected) == true && Slot == selectedGuestSlot && Slot >= 0 &&
                owner != null && owner.Run == Stage.Run && owner.PlayerId != Guid.Empty &&
                IdentityStore.TryDerivePlayerIdFromHexKey(owner.PublicKey, out var fromOwnerPublic) && owner.PlayerId == fromOwnerPublic &&
                PlayerId != owner.PlayerId && !string.Equals(PublicKey, owner.PublicKey, StringComparison.OrdinalIgnoreCase) &&
                IdentityStore.TryDerivePlayerIdFromHexKey(PublicKey, out var fromPublic) && PlayerId == fromPublic;
    }

    public sealed partial class DedicatedClientSession
    {
        private sealed class PrivateQaGuestOrigin
        {
            internal readonly IsolatedUnityQa.VerifiedGuestProfile Layout;
            internal readonly object Lease;
            internal readonly string PrimaryPath;

            internal PrivateQaGuestOrigin(IsolatedUnityQa.VerifiedGuestProfile layout, object lease, string primaryPath)
            { Layout = layout; Lease = lease; PrimaryPath = primaryPath; }
        }

        private sealed class PrivateQaGuestCache
        {
            internal readonly PrivateQaGuestOrigin Origin;
            internal readonly WeakReference<ClientIdentity> Identity;
            internal readonly EmbeddedUnityQaGuestSlotProof PublicIdentity;

            internal PrivateQaGuestCache(PrivateQaGuestOrigin origin, ClientIdentity identity,
                EmbeddedUnityQaGuestSlotProof publicIdentity)
            { Origin = origin; Identity = new WeakReference<ClientIdentity>(identity); PublicIdentity = publicIdentity; }
        }

        private PrivateQaGuestCache _privateQaGuestCache;

        // Only EnsureIdentityLoaded calls this wrapper. The normal loader is
        // still the sole opener/reader and uses its unchanged fallback policy.
        private ClientIdentity LoadPrivateQaIdentityWithOrigin(string config, string primaryPath, out PrivateQaGuestOrigin origin)
        {
            PrivateQaGuestOrigin held = null;
            var identity = IdentityCrypto.LoadOrCreateKeyFileObserved(primaryPath,
                stream => TryCapturePrivateQaGuestPrimary(config, primaryPath, stream, out held), out bool observedPrimary);
            origin = observedPrimary ? held : null;
            return identity;
        }

        private bool TryCapturePrivateQaGuestPrimary(string config, string primaryPath, FileStream alreadyOpen,
            out PrivateQaGuestOrigin origin)
        {
            origin = null;
            if (_disposed || IsActive || IsLocalEmbeddedOwner || string.IsNullOrWhiteSpace(primaryPath) ||
                !IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var layout)) return false;
            PrivateQaGuestOrigin found = null;
            if (!LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
            {
                if (!layout.MatchesSlotPaths(slot, lockPath, lease, primaryPath) ||
                    !EmbeddedUnityQaRegularHandle.Matches(alreadyOpen, primaryPath)) return false;
                found = new PrivateQaGuestOrigin(layout, lease, primaryPath);
                return true;
            })) return false;
            origin = found;
            return true;
        }

        // Cold, newly minted or recovered caches stay unproven. This records
        // an actual cached identity and its original primary, not today's key bytes.
        private void ObservePrivateQaGuestCache(string config, PrivateQaGuestOrigin origin)
        {
            _privateQaGuestCache = null;
            var loaded = _identity;
            if (_disposed || IsActive || IsLocalEmbeddedOwner || origin == null ||
                !IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var layout) ||
                !ReferenceEquals(layout, origin.Layout)) return;
            LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
            {
                if (!ReferenceEquals(origin.Lease, lease) ||
                    !layout.MatchesSlotPaths(slot, lockPath, lease, origin.PrimaryPath) ||
                    !ReferenceEquals(loaded, _identity) || loaded?.PublicKey?.Length != 32 ||
                    PlayerId == Guid.Empty || loaded.PlayerId != PlayerId) return false;
                string publicKey = IdentityCrypto.ToHex(loaded.PublicKey);
                if (!IdentityStore.TryDerivePlayerIdFromHexKey(publicKey, out var fromPublic) || fromPublic != PlayerId)
                    return false;
                var observed = new EmbeddedUnityQaGuestSlotProof(layout.Stage, slot, PlayerId, publicKey);
                _privateQaGuestCache = new PrivateQaGuestCache(origin, loaded, observed);
                return true;
            });
        }

        internal bool TryReadPrivateQaGuestSlotProof(EmbeddedUnityQaStagePin expected, int selectedGuestSlot,
            out EmbeddedUnityQaGuestSlotProof proof) =>
            TryReadPrivateQaGuestSlotProofCore(Paths.ConfigPath, expected, selectedGuestSlot, out proof);

        private bool TryReadPrivateQaGuestSlotProofCore(string config, EmbeddedUnityQaStagePin expected, int selectedGuestSlot,
            out EmbeddedUnityQaGuestSlotProof proof)
        {
            proof = null;
            ReadPreparedPrivateQaGuestCacheIfExpected(config, expected, selectedGuestSlot);
            var cached = _privateQaGuestCache;
            if (_disposed || IsActive || IsLocalEmbeddedOwner || cached == null ||
                !IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var layout) ||
                !ReferenceEquals(layout, cached.Origin.Layout) || !layout.Stage.Matches(expected) ||
                cached.PublicIdentity.Slot != selectedGuestSlot) return false;

            if (!LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
                slot == selectedGuestSlot && ReferenceEquals(cached.Origin.Lease, lease) &&
                IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var current) && ReferenceEquals(layout, current) &&
                layout.MatchesSlotPaths(slot, lockPath, lease, cached.Origin.PrimaryPath) &&
                cached.Identity.TryGetTarget(out var loaded) && ReferenceEquals(loaded, _identity) &&
                _identity.PlayerId == cached.PublicIdentity.PlayerId && PlayerId == cached.PublicIdentity.PlayerId &&
                _identity?.PublicKey?.Length == 32 && IdentityCrypto.ToHex(_identity.PublicKey) == cached.PublicIdentity.PublicKey))
                return false;
            proof = cached.PublicIdentity;
            return true;
        }
    }
}
#endif
