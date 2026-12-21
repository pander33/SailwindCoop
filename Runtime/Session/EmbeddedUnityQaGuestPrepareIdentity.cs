#if EMBEDDED_OWNER_UNITY_QA
using System;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private sealed class PreparedPrivateQaGuestIdentity
        {
            internal readonly int Slot;
            internal readonly PrivateQaGuestOrigin Origin;
            internal readonly LocalInstanceSlot.Lease Lease;
            internal readonly ClientIdentity Identity;
            internal Action Retire;

            internal PreparedPrivateQaGuestIdentity(int slot, PrivateQaGuestOrigin origin,
                LocalInstanceSlot.Lease lease, ClientIdentity identity)
            { Slot = slot; Origin = origin; Lease = lease; Identity = identity; }
        }

        private PreparedPrivateQaGuestIdentity _preparedPrivateQaGuestIdentity;

        internal bool HasPreparedPrivateQaGuestIdentity => _preparedPrivateQaGuestIdentity != null;

        private bool AtPrivateQaGuestPreparationCut => !_disposed && !_stopping &&
            State == DedicatedClientState.Idle && !IsLocalEmbeddedOwner && JoinTicket == 0L;

        internal bool TryPreparePrivateQaGuestIdentity() => TryPreparePrivateQaGuestIdentityCore(Paths.ConfigPath);

        private bool TryPreparePrivateQaGuestIdentityCore(string config)
        {
            if (!AtPrivateQaGuestPreparationCut || _identity != null || PlayerId != Guid.Empty ||
                HasPreparedPrivateQaGuestIdentity || !IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var layout)) return false;

            ClientIdentity read = null;
            PreparedPrivateQaGuestIdentity installed = null;
            try
            {
                return LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, held) =>
                {
                    if (!(held is LocalInstanceSlot.Lease lease)) return false;
                    string path = layout.PrimaryIdentityPath(slot);
                    bool CurrentCold() => AtPrivateQaGuestPreparationCut && _identity == null && PlayerId == Guid.Empty &&
                        !HasPreparedPrivateQaGuestIdentity && IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var current) &&
                        ReferenceEquals(layout, current) && layout.MatchesSlotPaths(slot, lockPath, lease, path);
                    if (!CurrentCold() || !IdentityCrypto.TryReadExistingPrimaryIdentity(path,
                        stream => CurrentCold() && EmbeddedUnityQaRegularHandle.Matches(stream, path), out read) ||
                        !CurrentCold()) return false;

                    var origin = new PrivateQaGuestOrigin(layout, lease, path);
                    var prepared = installed = new PreparedPrivateQaGuestIdentity(slot, origin, lease, read);
                    prepared.Retire = () => RetirePreparedPrivateQaGuestIdentity(prepared);
                    lease.PrivateQaLeaseRetired += prepared.Retire;
                    layout.Retired += prepared.Retire;
                    _privateQaGuestCache = null;
                    _preparedPrivateQaGuestIdentity = prepared;
                    _identity = read;
                    PlayerId = read.PlayerId;
                    read = null; // owned as the ordinary cache, never returned as evidence.
                    if (IsCurrentPreparedPrivateQaGuestIdentity(config, prepared)) return true;
                    RetirePreparedPrivateQaGuestIdentity(prepared);
                    return false;
                });
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e))
            {
                RetirePreparedPrivateQaGuestIdentity(installed);
                return false;
            }
            finally { IdentityCrypto.ClearPrivateQaIdentity(read); }
        }

        private bool IsCurrentPreparedPrivateQaGuestIdentity(string config, PreparedPrivateQaGuestIdentity prepared) =>
            prepared != null && ReferenceEquals(prepared, _preparedPrivateQaGuestIdentity) && AtPrivateQaGuestPreparationCut &&
            ReferenceEquals(prepared.Identity, _identity) && PlayerId == prepared.Identity.PlayerId &&
            IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var layout) && ReferenceEquals(layout, prepared.Origin.Layout) &&
            LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
                slot == prepared.Slot && ReferenceEquals(lease, prepared.Lease) &&
                layout.MatchesSlotPaths(slot, lockPath, lease, prepared.Origin.PrimaryPath) &&
                ReferenceEquals(prepared, _preparedPrivateQaGuestIdentity) && ReferenceEquals(prepared.Identity, _identity) &&
                IsolatedUnityQa.TryGetVerifiedGuestProfile(config, out var current) && ReferenceEquals(layout, current));

        private void ReadPreparedPrivateQaGuestCacheIfExpected(string config, EmbeddedUnityQaStagePin expected, int slot)
        {
            var prepared = _preparedPrivateQaGuestIdentity;
            if (prepared == null) return;
            if (!IsCurrentPreparedPrivateQaGuestIdentity(config, prepared))
            {
                RetirePreparedPrivateQaGuestIdentity(prepared);
                return;
            }
            if (_privateQaGuestCache == null && prepared.Slot == slot && prepared.Origin.Layout.Stage.Matches(expected))
                ObservePrivateQaGuestCache(config, prepared.Origin);
        }

        private void RetirePreparedPrivateQaGuestIdentity() =>
            RetirePreparedPrivateQaGuestIdentity(_preparedPrivateQaGuestIdentity);

        private void RetirePreparedPrivateQaGuestIdentity(PreparedPrivateQaGuestIdentity exact)
        {
            if (exact == null || !ReferenceEquals(exact, _preparedPrivateQaGuestIdentity)) return;
            _preparedPrivateQaGuestIdentity = null;
            if (ReferenceEquals(_privateQaGuestCache?.Origin, exact.Origin)) _privateQaGuestCache = null;
            if (ReferenceEquals(_identity, exact.Identity))
            {
                _identity = null;
                PlayerId = Guid.Empty;
            }
            try
            {
                exact.Lease.PrivateQaLeaseRetired -= exact.Retire;
                exact.Origin.Layout.Retired -= exact.Retire;
                exact.Retire = null;
            }
            finally { IdentityCrypto.ClearPrivateQaIdentity(exact.Identity); }
        }
    }
}
#endif
