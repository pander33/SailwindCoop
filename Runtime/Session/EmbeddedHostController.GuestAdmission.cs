using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        internal enum StandardOwnerAudience
        {
            OwnerOnly, LocalGuests, LanGuests, SteamRelayOnly,
#if EMBEDDED_HOST_PREVIEW
            // No menu or public Host entry until mixed-route acceptance.
            DirectAndSteamFriends
#endif
        }

        internal abstract partial class OwnerLink
        {
            private bool _guestArmCommitted;

            // A reentrant frame must not poll the selected listener until the
            // real outgoing owner transport has supplied its local endpoint.
            internal bool GuestAdmissionReadyToPoll => Owner.GuestAdmission == null || _guestArmCommitted;

            internal bool TryArmLocalGuestAdmission(EmbeddedHostController host)
            {
                var gate = Owner.GuestAdmission;
                if (gate == null) return true;
                if (_guestArmCommitted || !Owner.Client.TryPinGuestOwnerCarrier(this, out int port, out var carrier))
                    return false;

                bool Current() => host != null && !host.RecoveryRequired &&
                    ReferenceEquals(Owner.GuestAdmission, gate) && Attempt.IsObservable(Owner) &&
                    (IsCurrent(host) || host.IsPendingOwnerReconnect(this)) && carrier();
                if (!Current() || !gate.TryArmOwner(Owner.Candidate, this, Ticket, port, Current) || !Current())
                    return false;
                return _guestArmCommitted = true;
            }

            internal bool TryPublishLocalGuestAdmission(EmbeddedHostController host, Func<bool> isPublishedScene)
            {
                var gate = Owner.GuestAdmission;
                if (gate == null) return true;
                if (!_guestArmCommitted || !Published || host == null || isPublishedScene == null)
                    return false;

                var scope = host._publishedOwnerScope;
                uint netId = Owner.Client.AssignedNetId;
                bool Current() => isPublishedScene() && !host.RecoveryRequired && Published &&
                    ReferenceEquals(host._activeOwnerLink, this) && ReferenceEquals(Owner.GuestAdmission, gate) &&
                    host._publishedOwnerTicket == Ticket && scope.Equals(host._publishedOwnerScope) &&
                    netId == Owner.Client.AssignedNetId && HasPublishedRoute(host);
                bool retained = false;
                try
                {
                    if (!Current() ||
                        !gate.TryPublishOwner(Owner.Candidate, this, Ticket, netId, scope, Current) ||
                        !Current() ||
                        !host.TryConfirmPublishedOwnerRelay(this, Current) ||
                        !Current())
                        return false;
                    return retained = true;
                }
                finally
                {
                    if (!retained)
                    {
                        host.WithdrawSteamRelayOwner(this);
                        gate.RetireOwner(Owner.Candidate, this, Ticket);
                    }
                }
            }

            internal void RetireLocalGuestAdmission() =>
                Owner.GuestAdmission?.RetireOwner(Owner.Candidate, this, Ticket);
        }
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool TryPinGuestOwnerCarrier(EmbeddedHostController.OwnerLink link, out int localPort, out Func<bool> current)
        {
            localPort = 0;
            current = null;
            if (!HasOwnerConnectStarted(link)) return false;
            var manager = _net;
            var peer = _serverPeer;
            int port = manager.LocalPort;
            bool Current() => port > 0 && IsActive &&
                ReferenceEquals(_net, manager) && ReferenceEquals(_serverPeer, peer) && manager.LocalPort == port &&
                manager.TryGetPeerById(peer.Id, out var retained) && ReferenceEquals(retained, peer) &&
                IsExactOwnerConnect(link) && link.MatchesCachedIdentity(this) &&
                !IsLocalEmbeddedOwner && !SkipDiskStageForLocalHost && _coopSlot == CoopSettingsLogic.DedicatedCoopSaveSlot;
            if (!Current()) return false;
            localPort = port;
            current = Current;
            return true;
        }
    }

    public sealed partial class CoopBehaviour
    {
        // No release or QA menu invokes this closed M4 command. The existing
        // M3 start path never selects guest capacity. A live acceptance build
        // must choose this explicitly after verifying the A-only path.
        internal bool TryStartStandardEmbeddedOwnerWithLocalGuests(PlayableWorldSelection selection, string passcode = "")
        {
            var host = EmbeddedHost;
            var client = Dedicated;
            return CanStartOwner() &&
                host.TryPrepareStandardEmbeddedOwner(client, selection, out var preparation,
                    EmbeddedHostController.StandardOwnerAudience.LocalGuests) &&
                TryStartPreparedOwner(host, preparation, passcode);
        }

        private void PublishLocalGuestsAfterOwnerScene(EmbeddedHostController.OwnerLink link)
        {
            if (link.Owner.GuestAdmission == null) return;
            var host = EmbeddedHost;
            bool PublishedScene() => ReferenceEquals(EmbeddedHost, host) &&
                ReferenceEquals(_ownerJoin, link) && EmbeddedOwnerPlaying;
            bool retained = false;
            try { retained = link.TryPublishLocalGuestAdmission(host, PublishedScene); }
            finally { if (!retained) AbortOwnerSession(link); }
        }
    }
}
