#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        // Cold caches deliberately refuse. The common EnsureIdentityLoaded
        // would otherwise load/create on first use; QA cannot introduce that.
        internal bool HasPrivateQaPinnedCachedIdentity(EmbeddedUnityQaOwnerPin pin) =>
            pin != null && MatchesPrivateQaCachedIdentityAndSlot(pin) &&
            TryPinPrivateUnityOwner(out var present) && pin.Matches(present);

        internal bool MatchesPrivateQaCachedIdentityAndSlot(EmbeddedUnityQaOwnerPin pin) =>
            pin != null && pin.Slot == LocalInstanceSlot.CurrentSlot &&
            _identity?.PlayerId == pin.PlayerId && _identity?.PublicKey?.Length == 32 &&
            string.Equals(IdentityCrypto.ToHex(_identity.PublicKey), pin.PublicKey, StringComparison.Ordinal);
    }
}
#endif
