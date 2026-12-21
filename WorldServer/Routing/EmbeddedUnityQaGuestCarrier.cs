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

            if (!MatchesRetainedUnityQaSelectedGuestOwner(link, chosen) || !ReferenceEquals(link.Preparation.Candidate, candidate) ||
                !HasOnlyUnityQaOwnerForNewGuest(candidate))
                return EmbeddedQaGuestCarrierResult.OwnerScopeUnavailable;
            if (currentSelectionAndMembership == null || ordinaryBoundMembership == null)
                return EmbeddedQaGuestCarrierResult.OrdinaryMembershipUnavailable;
            var catalog = host.ModSharing?.GetSnapshot(0);
            string witness = _ordinaryQaWitness;

            bool HasCurrentExactScope(EmbeddedQaGuestPlanMailbox.Selection selection) =>
                ReferenceEquals(chosen, selection) && ReferenceEquals(host, _host) && ReferenceEquals(carrier, _transport) &&
                MatchesRetainedUnityQaSelectedGuestOwner(link, selection) &&
                ReferenceEquals(host.ModSharing?.GetSnapshot(0), catalog) &&
                string.Equals(_ordinaryQaWitness, witness, StringComparison.Ordinal);

            bool HasBoundMembership(EmbeddedQaGuestPlanMailbox.Selection selection, object pending, uint session) =>
                TryReadUnityQaGuestCarrierPeer(candidate, session, out var beforeCarrier, out var beforePeer, out var beforeSession) &&
                ReferenceEquals(carrier, beforeCarrier) && ordinaryBoundMembership(selection, pending, session) &&
                TryReadUnityQaGuestCarrierPeer(candidate, session, out var afterCarrier, out var afterPeer, out var afterSession) &&
                ReferenceEquals(carrier, afterCarrier) && ReferenceEquals(beforePeer, afterPeer) &&
                ReferenceEquals(beforeSession, afterSession);

            bool HasInitialOwnerOnly() => ReferenceEquals(host, _host) && ReferenceEquals(carrier, _transport) &&
                HasOnlyUnityQaOwnerForNewGuest(candidate);

            return carrier.TryReserveUnityQaGuestObservation(chosen, owner, HasInitialOwnerOnly, HasCurrentExactScope,
                currentSelectionAndMembership, HasBoundMembership, catalog, witness, out reservation)
                ? EmbeddedQaGuestCarrierResult.AwaitingOrdinaryPostAuth
                : EmbeddedQaGuestCarrierResult.ObservationUnavailable;
        }

        internal bool HasOnlyUnityQaOwnerForNewGuest(Ticket candidate) =>
            HasUnityQaOrdinaryLifecycle(candidate) && _host?.CanRetainUnityQaOrdinaryPump == true &&
            _host.PlayingCount == 1 && _host.ConnectedPeerCount == 1 &&
            _transport?.IsBoundUnityQaOrdinary == true && _transport.PeerCount == 1;

        // Reconcile exactly one issued choice. Count alone is never evidence
        // of B: the carrier must still hold that choice's bound ordinary
        // candidate, and both of its indices must match on this retained host.
        internal bool TryRetainUnityQaGuestPlan(EmbeddedHostController.PrivateQaOwnerLink link,
            EmbeddedQaGuestPlanMailbox.Selection selection, EmbeddedQaGuestOwnerCut initial)
        {
            if (link?.Preparation == null || selection == null) return false;
            var owner = selection.Owner;
            var candidate = link.Preparation.Candidate;
            var host = _host;
            var carrier = _transport;
            bool HasExactA() => ReferenceEquals(host, _host) && ReferenceEquals(carrier, _transport) &&
                MatchesRetainedUnityQaSelectedGuestOwner(link, selection);
            if (!HasExactA() || carrier == null)
            {
                carrier?.ForgetUnityQaGuestSelection(selection);
                return false;
            }

            bool Alone() => owner.Matches(initial) && host.ConnectedPeerCount == 1 && carrier.PeerCount == 1;
            bool kept = false;
            try
            {
                if (Alone())
                    return kept = carrier.TryRetainUnityQaGuestSelection(selection, true, null, null) && HasExactA() && Alone();

                if (host.ConnectedPeerCount != 2 || !carrier.TryGetUnityQaTrackedGuest(selection, out uint id) ||
                    !TryReadUnityQaGuestCarrierPeer(candidate, id, out var before, out var peer, out var session) ||
                    !ReferenceEquals(before, carrier)) return false;
                return kept = carrier.TryRetainUnityQaGuestSelection(selection, false, peer, session) &&
                    HasExactA() && host.ConnectedPeerCount == 2 &&
                    TryReadUnityQaGuestCarrierPeer(candidate, id, out var after, out var afterPeer, out var afterSession) &&
                    ReferenceEquals(after, carrier) && ReferenceEquals(afterPeer, peer) && ReferenceEquals(afterSession, session);
            }
            finally { if (!kept) carrier.ForgetUnityQaGuestSelection(selection); }
        }

        // Reused by the existing membership lease: do not acquire a new plan
        // here, and do not infer guest retention from a read of A.
        internal bool MatchesRetainedUnityQaSelectedGuestOwner(EmbeddedHostController.PrivateQaOwnerLink link,
            EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            var host = _host;
            return link?.Published == true && link.Preparation != null && selection != null && link.GuestPlan.IsSelected(selection, selection.Owner) &&
                host?.CanRetainUnityQaOrdinaryPump == true && !host.PreparingStop && !host.IsSessionLocked &&
                host.PlayingCount == 1 && host.Identity?.IsBanned(selection.GuestPlayerId, selection.GuestPublicKey) == false &&
                !host.Identity.IsAdmin(selection.GuestPlayerId, selection.GuestPublicKey) &&
                HasLiveUnityQaGuestCarrierOwner(link.Preparation.Candidate, link, selection.Owner);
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

        // Follows the already mapped stock candidate; it cannot create one.
        private bool TryTrackUnityQaGuestCarrier(Ticket candidate,
            EmbeddedQaGuestCarrierWindow.Ticket reservation, uint assignedSession)
        {
            var host = _host;
            if (!TryReadUnityQaGuestCarrierPeer(candidate, assignedSession, out var carrier, out var peer, out var session) ||
                !carrier.TryTrackUnityQaGuestObservation(reservation, peer, session)) return false;

            carrier.AttachUnityQaGuestStockJoin(reservation, peer, session, host, selection =>
                selection.Owner.Link is EmbeddedHostController.PrivateQaOwnerLink link &&
                ReferenceEquals(host, _host) && MatchesRetainedUnityQaSelectedGuestOwner(link, selection) &&
                TryReadUnityQaGuestCarrierPeer(candidate, assignedSession, out var current, out var exactPeer, out var exactSession) &&
                ReferenceEquals(carrier, current) && ReferenceEquals(peer, exactPeer) && ReferenceEquals(session, exactSession));
            return true;
        }

        internal bool TryObserveUnityQaGuestCarrierPostAuth(Ticket candidate,
            EmbeddedQaGuestCarrierWindow.Ticket reservation, uint assignedSession)
        {
            var host = _host;
            return TryReadUnityQaGuestCarrierPeer(candidate, assignedSession, out var carrier, out var peer, out var session) &&
                host.HasCurrentPrivateQaGuestStockOffer(session) &&
                carrier.TryObserveUnityQaGuestPostAuth(reservation, peer, session, _ordinaryQaWitness) &&
                ReferenceEquals(host, _host) && host.HasCurrentPrivateQaGuestStockOffer(session);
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
                !MatchesUnityQaOrdinaryMappedPeer(session, mapped.Port) ||
                !_net.TryGetPeerById(mapped.Id, out var current) || !ReferenceEquals(current, mapped)) return false;
            peer = mapped;
            return true;
        }

        internal bool TryReserveUnityQaGuestObservation(EmbeddedQaGuestPlanMailbox.Selection chosen,
            EmbeddedQaGuestOwnerCut owner, Func<bool> initialOwnerOnly,
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> exactScope, Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentMembership,
            Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership,
            ServerModCatalogSnapshot catalog, string witness, out EmbeddedQaGuestCarrierWindow.Ticket reservation)
        {
            reservation = null;
            return IsBoundUnityQaOrdinary && _peersById.Count == 1 && _unityQaGuestCarrier != null &&
                _unityQaGuestCarrier.TryReserve(chosen, owner, initialOwnerOnly, exactScope, currentMembership,
                    ordinaryBoundMembership, catalog, witness, out reservation);
        }

        internal bool TryGetUnityQaTrackedGuest(EmbeddedQaGuestPlanMailbox.Selection selection, out uint id)
        {
            id = 0;
            return _unityQaGuestCarrier?.TryGetTrackedSession(selection, out id) == true;
        }

        internal bool TryRetainUnityQaGuestSelection(EmbeddedQaGuestPlanMailbox.Selection selection,
            bool ownerAlone, NetPeer peer, WorldClientSession session) =>
            _unityQaGuestCarrier?.TryRetainSelected(selection, ownerAlone, peer, session) == true;

        internal void ForgetUnityQaGuestSelection(EmbeddedQaGuestPlanMailbox.Selection selection) =>
            _unityQaGuestCarrier?.ForgetSelection(selection);

        internal bool TryTrackUnityQaGuestObservation(EmbeddedQaGuestCarrierWindow.Ticket reservation,
            NetPeer peer, WorldClientSession session) =>
            _unityQaGuestCarrier?.TryTrackMapped(reservation, peer, session) == true;

        internal void AttachUnityQaGuestStockJoin(EmbeddedQaGuestCarrierWindow.Ticket reservation,
            NetPeer peer, WorldClientSession session, WorldServerHost host,
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentRoute) =>
            _unityQaGuestCarrier?.AttachStockJoin(reservation, peer, session, host, currentRoute);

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
