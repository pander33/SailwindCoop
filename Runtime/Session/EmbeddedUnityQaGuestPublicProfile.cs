#if EMBEDDED_OWNER_UNITY_QA
using System;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // A one-time reading of the slot's public metadata, not an ordinary
    // signing cache, a live handoff observation, or a connection grant.
    internal sealed class EmbeddedQaGuestPublicProfileSnapshot
    {
        internal readonly int Slot;
        internal readonly Guid PlayerId;
        internal readonly string PublicKey;

        internal EmbeddedQaGuestPublicProfileSnapshot(int slot, Guid playerId, string publicKey)
        { Slot = slot; PlayerId = playerId; PublicKey = publicKey; }
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool CanInspectColdPrivateQaGuestProfile => !_disposed && !_stopping &&
            State == DedicatedClientState.Idle && !IsLocalEmbeddedOwner && _identity == null &&
            PlayerId == Guid.Empty && JoinTicket == 0L;

        internal bool TryInspectPrivateQaGuestPublicProfile(out EmbeddedQaGuestPublicProfileSnapshot snapshot) =>
            TryInspectPrivateQaGuestPublicProfileCore(Paths.ConfigPath, out snapshot);

        private bool TryInspectPrivateQaGuestPublicProfileCore(string config, out EmbeddedQaGuestPublicProfileSnapshot snapshot)
        {
            snapshot = null;
            if (!CanInspectColdPrivateQaGuestProfile || !IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var layout))
                return false;

            EmbeddedQaGuestPublicProfileSnapshot found = null;
            try
            {
                if (!LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
                {
                    string primary = layout.PrimaryIdentityPath(slot);
                    bool Current() => CanInspectColdPrivateQaGuestProfile &&
                        IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var current) && ReferenceEquals(layout, current) &&
                        layout.MatchesSlotPaths(slot, lockPath, lease, primary);

                    if (!Current() || !IdentityCrypto.TryReadExistingPrimaryPublicProfile(primary,
                        stream => Current() && EmbeddedUnityQaRegularHandle.Matches(stream, primary),
                        out var playerId, out var key)) return false;

                    found = new EmbeddedQaGuestPublicProfileSnapshot(slot, playerId, key);
                    return true;
                })) return false;
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e))
            { return false; }
            snapshot = found;
            return true;
        }
    }
}
#endif
