#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Net;
using LiteNetLib;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        internal sealed class PrivateQaOwnerLink : OwnerLink
        {
            internal UnityOwnerPreparation Preparation => (UnityOwnerPreparation)Owner;
            internal readonly EmbeddedQaGuestPlanMailbox GuestPlan = new EmbeddedQaGuestPlanMailbox();
            internal readonly EmbeddedQaGuestObservationHandoff GuestObservation;

            internal PrivateQaOwnerLink(UnityOwnerPreparation preparation, EmbeddedOwnerAttempt attempt,
                int port, long ticket) : base(preparation, attempt, port, ticket)
            {
                GuestObservation = new EmbeddedQaGuestObservationHandoff(this, GuestPlan);
            }

            internal override bool IsCurrent(EmbeddedHostController host) => host.IsPrivateUnityQaOfferLinkObservable(this) &&
                host._startCandidates.TryDescribeUnityQaOrdinaryPort(Preparation.Candidate, out int bound) && bound == Port;
            internal override bool HasSelectedIdentity(DedicatedClientSession client) =>
                client.HasPrivateQaPinnedCachedIdentity(Preparation.Pin);
            internal override bool MatchesCachedIdentity(DedicatedClientSession client) =>
                client.MatchesPrivateQaCachedIdentityAndSlot(Preparation.Pin);
            internal override bool MatchesApproval(EmbeddedHostController host) =>
                host.HasPrivateUnityQaMatchingCanonicalOffers(this) &&
                host._startCandidates.HasCurrentUnityQaOwnerPolicy(Preparation.Candidate);
            internal override bool HasPublishedRoute(EmbeddedHostController host) =>
                host.HasPrivateUnityQaPublishedRoutePair(this);
            protected override bool PollCore(EmbeddedHostController host) =>
                host.TryPollPrivateUnityQaOrdinary(Preparation, Attempt);
            internal override void AfterPoll(CoopBehaviour coop) => coop.ReconcilePrivateQaGuestPlan(this);
            internal override void Forget()
            {
                GuestObservation.RetireOwner(this);
                GuestPlan.ForgetOwner(this);
            }
        }

        private PrivateQaOwnerLink _unityQaOwnerLink;

        // Attach the private observer to the ordinary driver's exact next join.
        private PrivateQaOwnerLink StagePrivateUnityQaOwnerLink(UnityOwnerPreparation preparation,
            EmbeddedOwnerAttempt attempt, int port, long ticket)
        {
            if (_unityQaOwnerLink != null || !CanAdvanceOwnerAttempt(preparation, attempt) ||
                !_startCandidates.TryDescribeUnityQaOrdinaryPort(preparation.Candidate, out int bound) || bound != port ||
                preparation.Client == null || !preparation.Client.TryPinPrivateUnityOwner(out var pin) || !preparation.Pin.Matches(pin) ||
                !CanAdvanceOwnerAttempt(preparation, attempt)) return null;
            var exact = new PrivateQaOwnerLink(preparation, attempt, port, ticket);
            bool ObserveOnly() => ReferenceEquals(_unityQaOwnerLink, exact) &&
                ReferenceEquals(_ownerAttempt, attempt) && IsCurrentOwnerPreparation(preparation) &&
                attempt.IsObservable(preparation);
            if (!_startCandidates.TryConfigureUnityQaOrdinaryOfferRecorder(preparation.Candidate, ObserveOnly))
                return null;
            return _unityQaOwnerLink = exact;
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
                !CanAdvanceOwnerAttempt(link.Preparation, link.Attempt)) return false;
            description = observed.Description; // Local call returned; no enqueue or receipt is implied.
            return true;
        }

        private bool TryReadPrivateUnityQaRoutePair(PrivateQaOwnerLink link,
            out DedicatedClientSession.PrivateQaAdmissionObservation clientJoin)
        {
            clientJoin = default;
            if (link == null || !ReferenceEquals(_unityQaOwnerLink, link) ||
                !CanAdvanceOwnerAttempt(link.Preparation, link.Attempt)) return false;
            return link.Preparation.Client.TryReadPrivateQaOwnerRoute(link.Ticket, link.Port, link.Preparation.Pin,
                    out clientJoin, out int localPort) &&
                _startCandidates.MatchesUnityQaOrdinaryPublishedServerRoute(link.Preparation.Candidate,
                    link.Port, localPort, clientJoin, link.Preparation.Pin) &&
                ReferenceEquals(_unityQaOwnerLink, link) &&
                CanAdvanceOwnerAttempt(link.Preparation, link.Attempt);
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
