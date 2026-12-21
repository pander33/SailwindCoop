#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Net;
using LiteNetLib;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        internal sealed class PrivateQaOwnerLink
        {
            internal readonly UnityOwnerPreparation Preparation;
            internal readonly EmbeddedOwnerAttempt Attempt;
            internal readonly int Port;
            internal readonly long Ticket;
            internal readonly EmbeddedUnityQaConnectOnce CanonicalConnect;
            internal readonly EmbeddedQaGuestPlanMailbox GuestPlan = new EmbeddedQaGuestPlanMailbox();
            internal readonly EmbeddedQaGuestObservationHandoff GuestObservation;
            internal JoinTarget Target;
            internal bool Published;

            internal PrivateQaOwnerLink(UnityOwnerPreparation preparation, EmbeddedOwnerAttempt attempt,
                int port, long ticket)
            {
                Preparation = preparation;
                Attempt = attempt;
                Port = port;
                Ticket = ticket;
                CanonicalConnect = new EmbeddedUnityQaConnectOnce(this, ticket);
                GuestObservation = new EmbeddedQaGuestObservationHandoff(this, GuestPlan);
            }
        }

        private PrivateQaOwnerLink _unityQaOwnerLink;

        // Reserve an observation of the exact next ordinary join. This does not
        // start a connection or grant permission to one. The future driver must
        // independently own initiating that join with the selected local client.
        internal bool TryStagePrivateUnityQaOwnerLink(UnityOwnerPreparation preparation, EmbeddedOwnerAttempt attempt,
            out PrivateQaOwnerLink link)
        {
            link = null;
            if (_unityQaOwnerLink != null || !CanAdvancePrivateUnityQaOrdinary(preparation, attempt) ||
                !_startCandidates.TryDescribeUnityQaOrdinaryPort(preparation.Candidate, out int port) ||
                preparation.Client == null || !preparation.Client.TryPinPrivateUnityOwner(out var pin) || !preparation.Pin.Matches(pin) ||
                !CanAdvancePrivateUnityQaOrdinary(preparation, attempt)) return false;
            long previous = preparation.Client.JoinTicket;
            if (previous < 0L || previous == long.MaxValue) return false;
            var exact = new PrivateQaOwnerLink(preparation, attempt, port, previous + 1L);
            bool ObserveOnly() => ReferenceEquals(_unityQaOwnerLink, exact) &&
                ReferenceEquals(_unityQaWholeAttempt, attempt) && IsCurrentUnityQaOwner(preparation) &&
                attempt.IsObservable(preparation);
            if (!_startCandidates.TryConfigureUnityQaOrdinaryOfferRecorder(preparation.Candidate, ObserveOnly))
                return false;
            link = _unityQaOwnerLink = exact;
            return true;
        }

        // A matched physical route is deliberately NOT approved-offer evidence,
        // owner authority, or proof of the caller's actual Unity initiation.
        // Another gate must match the original server manifest approval/cut.
        internal bool HasPrivateUnityQaPublishedRoutePair(PrivateQaOwnerLink link) =>
            TryReadPrivateUnityQaRoutePair(link, out _);

        internal bool TryReadPrivateUnityQaServerOfferSendReturned(PrivateQaOwnerLink link,
            out EmbeddedUnityOfferDescriptor description)
        {
            description = null;
            if (!TryReadPrivateUnityQaRoutePair(link, out var clientJoin)) return false;
            var observed = _startCandidates.ReadUnityQaOrdinaryOfferSendReturned(link.Preparation.Candidate, clientJoin);
            if (observed == null || !ReferenceEquals(_unityQaOwnerLink, link) ||
                !CanAdvancePrivateUnityQaOrdinary(link.Preparation, link.Attempt)) return false;
            description = observed.Description; // Local call returned; no enqueue or receipt is implied.
            return true;
        }

        private bool TryReadPrivateUnityQaRoutePair(PrivateQaOwnerLink link,
            out DedicatedClientSession.PrivateQaAdmissionObservation clientJoin)
        {
            clientJoin = default;
            if (link == null || !ReferenceEquals(_unityQaOwnerLink, link) ||
                !CanAdvancePrivateUnityQaOrdinary(link.Preparation, link.Attempt)) return false;
            return link.Preparation.Client.TryReadPrivateQaOwnerRoute(link.Ticket, link.Port, link.Preparation.Pin,
                    out clientJoin, out int localPort) &&
                _startCandidates.MatchesUnityQaOrdinaryPublishedServerRoute(link.Preparation.Candidate,
                    link.Port, localPort, clientJoin, link.Preparation.Pin) &&
                ReferenceEquals(_unityQaOwnerLink, link) &&
                CanAdvancePrivateUnityQaOrdinary(link.Preparation, link.Attempt);
        }
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool TryReadPrivateQaOwnerRoute(long ticket, int port, EmbeddedUnityQaOwnerPin pin,
            out PrivateQaAdmissionObservation observation, out int localPort)
        {
            observation = default;
            localPort = 0;
            if (!MatchesPrivateQaOwnerClientEndpoint(ticket, port, pin, _serverPeer) ||
                !TryReadPrivateQaAdmission(out var published) || published.Ticket != ticket ||
                published.Player != pin.PlayerId || !IPAddress.Loopback.Equals(published.Peer.Address) ||
                published.Peer.Port != port || _net.LocalPort <= 0 ||
                pin.Slot != LocalInstanceSlot.CurrentSlot) return false;
            localPort = _net.LocalPort;
            observation = published;
            return true;
        }

        internal bool MatchesPrivateQaOwnerClientEndpoint(long ticket, int port, EmbeddedUnityQaOwnerPin pin,
            NetPeer incomingPeer) =>
            pin != null && string.Equals(pin.Run, IsolatedUnityQa.VerifiedRunId, StringComparison.Ordinal) &&
            pin.Slot == LocalInstanceSlot.CurrentSlot &&
            _identity?.PlayerId == pin.PlayerId && _identity?.PublicKey?.Length == 32 &&
            string.Equals(IdentityCrypto.ToHex(_identity.PublicKey), pin.PublicKey, StringComparison.Ordinal) &&
            !IsLocalEmbeddedOwner && !SkipDiskStageForLocalHost && _coopSlot == CoopSettingsLogic.DedicatedCoopSaveSlot &&
            _net?.IsRunning == true && IsConnected && IsServerPeer(incomingPeer) && JoinTicket == ticket &&
            IsolatedUnityQa.IsNumericFixtureEndpoint(Host) && Port == port &&
            IPAddress.Loopback.Equals(incomingPeer.Address) && incomingPeer.Port == port;
    }
}
#endif
