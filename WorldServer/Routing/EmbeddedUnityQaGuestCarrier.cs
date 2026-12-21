#if EMBEDDED_OWNER_UNITY_QA
using System;
using LiteNetLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    internal enum EmbeddedQaGuestCarrierResult
    {
        OwnerScopeUnavailable,
        OrdinaryMembershipUnavailable,
        ObservationUnavailable,
        AwaitingOrdinaryPostAuth
    }

    internal sealed partial class EmbeddedStartCandidates
    {
        // Explicit future opt-in. The current QA route has only the owner's
        // ordinary allowlist entry and supplies no scoped membership provider.
        // This only reserves an observation, never a connection or a slot.
        internal EmbeddedQaGuestCarrierResult TryReserveUnityQaGuestCarrier(Ticket candidate,
            EmbeddedQaGuestPlanMailbox.Selection chosen, EmbeddedQaGuestOwnerCut owner,
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentSelectionAndMembership,
            Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership,
            out EmbeddedQaGuestCarrierWindow.Ticket reservation)
        {
            reservation = null;
            var host = _host;
            var carrier = _transport;
            if (chosen == null || !chosen.Owner.Matches(owner) ||
                !(owner.Link is EmbeddedHostController.PrivateQaOwnerLink link))
                return EmbeddedQaGuestCarrierResult.OwnerScopeUnavailable;

            bool HasCurrentExactScope(EmbeddedQaGuestPlanMailbox.Selection selection) =>
                ReferenceEquals(chosen, selection) && ReferenceEquals(host, _host) && ReferenceEquals(carrier, _transport) &&
                host?.CanRetainUnityQaOrdinaryPump == true && !host.PreparingStop && !host.IsSessionLocked &&
                carrier?.IsBoundUnityQaOrdinary == true && link.Published && link.GuestPlan.IsSelected(selection, owner) &&
                host.Identity?.IsBanned(selection.GuestPlayerId, selection.GuestPublicKey) == false &&
                !host.Identity.IsAdmin(selection.GuestPlayerId, selection.GuestPublicKey) &&
                HasLiveUnityQaGuestCarrierOwner(candidate, link, owner);

            if (!HasCurrentExactScope(chosen)) return EmbeddedQaGuestCarrierResult.OwnerScopeUnavailable;
            if (currentSelectionAndMembership == null || ordinaryBoundMembership == null)
                return EmbeddedQaGuestCarrierResult.OrdinaryMembershipUnavailable;

            bool HasBoundMembership(EmbeddedQaGuestPlanMailbox.Selection selection, object pending, uint session) =>
                TryReadUnityQaGuestCarrierPeer(candidate, session, out var beforeCarrier, out var beforePeer, out var beforeSession) &&
                ReferenceEquals(carrier, beforeCarrier) && ordinaryBoundMembership(selection, pending, session) &&
                TryReadUnityQaGuestCarrierPeer(candidate, session, out var afterCarrier, out var afterPeer, out var afterSession) &&
                ReferenceEquals(carrier, afterCarrier) && ReferenceEquals(beforePeer, afterPeer) &&
                ReferenceEquals(beforeSession, afterSession);

            return carrier.TryReserveUnityQaGuestObservation(chosen, owner, HasCurrentExactScope,
                currentSelectionAndMembership, HasBoundMembership, out reservation)
                ? EmbeddedQaGuestCarrierResult.AwaitingOrdinaryPostAuth
                : EmbeddedQaGuestCarrierResult.ObservationUnavailable;
        }

        // Unlike acquiring a new plan, retaining one reads the exact A route
        // without using the initial total-peer count as an ownership witness.
        private bool HasLiveUnityQaGuestCarrierOwner(Ticket candidate, EmbeddedHostController.PrivateQaOwnerLink link,
            EmbeddedQaGuestOwnerCut owner)
        {
            if (!HasUnityQaOrdinaryLifecycle(candidate) || !ReferenceEquals(link.Preparation.Candidate, candidate) ||
                link.Attempt?.IsObservable(link.Preparation) != true) return false;
            return LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
                slot == link.Preparation.Pin.Slot && IsolatedUnityQa.TryGetVerifiedOwnerPair(out var pair) &&
                ReferenceEquals(pair.Stage, owner.Pair) && pair.MatchesHeldSlot(slot, lockPath) &&
                link.Preparation.Client.TryReadPrivateQaOwnerRoute(link.Ticket, link.Port, link.Preparation.Pin,
                    out var live, out int localPort) &&
                owner.MatchesLiveCarrierOwner(link, candidate, lease, link.Port, live) &&
                MatchesUnityQaOrdinaryPublishedServerRoute(candidate, link.Port, localPort, live, link.Preparation.Pin));
        }

        // Kept distinct from the accept callback. An eventual caller may
        // follow an already mapped ordinary candidate; it cannot create one.
        internal bool TryTrackUnityQaGuestCarrier(Ticket candidate,
            EmbeddedQaGuestCarrierWindow.Ticket reservation, uint assignedSession)
        {
            return TryReadUnityQaGuestCarrierPeer(candidate, assignedSession, out var carrier, out var peer, out var session) &&
                carrier.TryTrackUnityQaGuestObservation(reservation, peer, session);
        }

        internal bool TryObserveUnityQaGuestCarrierPostAuth(Ticket candidate,
            EmbeddedQaGuestCarrierWindow.Ticket reservation, uint assignedSession)
        {
            return TryReadUnityQaGuestCarrierPeer(candidate, assignedSession, out var carrier, out var peer, out var session) &&
                carrier.TryObserveUnityQaGuestPostAuth(reservation, peer, session, _ordinaryQaWitness);
        }

        private bool TryReadUnityQaGuestCarrierPeer(Ticket candidate, uint id, out LiteNetLibWorldTransport carrier,
            out NetPeer peer, out WorldClientSession session)
        {
            carrier = _transport; peer = null; session = null;
            return HasUnityQaOrdinaryLifecycle(candidate) && _host?.CanRetainUnityQaOrdinaryPump == true &&
                carrier != null && carrier.TryReadUnityQaGuestMappedPeer(id, out peer) &&
                _host.Sessions.ById.TryGetValue(id, out session) && session != null && session.SessionId == id;
        }
    }

    public sealed partial class LiteNetLibWorldTransport
    {
        private EmbeddedQaGuestCarrierWindow _unityQaGuestCarrier;

        private void CreateUnityQaGuestObservation() => _unityQaGuestCarrier = new EmbeddedQaGuestCarrierWindow();

        internal bool TryReadUnityQaGuestMappedPeer(uint session, out NetPeer peer)
        {
            peer = null;
            if (!IsBoundUnityQaOrdinary || _peersById.Count != 2 || !_peersById.TryGetValue(session, out var mapped) ||
                !MatchesUnityQaOrdinaryMappedPeer(session, mapped.Port)) return false;
            peer = mapped;
            return true;
        }

        internal bool TryReserveUnityQaGuestObservation(EmbeddedQaGuestPlanMailbox.Selection chosen,
            EmbeddedQaGuestOwnerCut owner, Func<EmbeddedQaGuestPlanMailbox.Selection, bool> exactScope,
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentMembership,
            Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership,
            out EmbeddedQaGuestCarrierWindow.Ticket reservation)
        {
            reservation = null;
            return IsBoundUnityQaOrdinary && _peersById.Count == 1 && _unityQaGuestCarrier != null &&
                _unityQaGuestCarrier.TryReserve(chosen, owner, exactScope, currentMembership, ordinaryBoundMembership, out reservation);
        }

        internal bool TryTrackUnityQaGuestObservation(EmbeddedQaGuestCarrierWindow.Ticket reservation,
            NetPeer peer, WorldClientSession session) =>
            _unityQaGuestCarrier?.TryTrackMapped(reservation, peer, session) == true;

        internal bool TryObserveUnityQaGuestPostAuth(EmbeddedQaGuestCarrierWindow.Ticket reservation,
            NetPeer peer, WorldClientSession session, string witness) =>
            _unityQaGuestCarrier?.TryObserveOrdinaryPostAuth(reservation, peer, session, witness) == true;

        internal bool ReconcileUnityQaGuestObservation()
        {
            var window = _unityQaGuestCarrier;
            if (window?.HasPending != true) return false;
            window.Reconcile();
            return true;
        }
        private void ForgetUnityQaGuestMapping(NetPeer peer, uint session) => _unityQaGuestCarrier?.ForgetMapped(peer, session);

        private void CloseUnityQaGuestObservation()
        {
            var window = _unityQaGuestCarrier;
            _unityQaGuestCarrier = null;
            window?.Retire();
        }
    }
}
#endif
