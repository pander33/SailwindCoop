#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One opt-in and nonpersistent *membership observation*, not a grant,
    // a reservation of capacity or an alternate authentication path.
    // Current owner cuts are read on the private controller's control thread.
    // The ordinary policy always comes from that controller's retained host.
    // There is deliberately no runtime or gateway caller.
    internal sealed class EmbeddedQaGuestMembershipLease : IDisposable
    {
        private readonly EmbeddedQaGuestPlanMailbox _plans;
        private readonly EmbeddedQaGuestPlanMailbox.Selection _selection;
        private readonly IdentityStore _ordinary;
        private readonly Func<IdentityStore> _readOrdinary;
        private readonly Func<EmbeddedQaGuestOwnerCut> _readOwner;
        private readonly Func<long> _clock;
        private readonly long _expires;
        private long _lastNow;
        private bool _revoked, _reading;
        private object _carrier;
        private uint _guestSession;
        private WorldClientSession _ordinarySession;

        private EmbeddedQaGuestMembershipLease(EmbeddedQaGuestPlanMailbox plans, EmbeddedQaGuestPlanMailbox.Selection selection,
            IdentityStore ordinary, Func<IdentityStore> readOrdinary, Func<EmbeddedQaGuestOwnerCut> readOwner,
            Func<long> clock, long issued, long expires)
        {
            _plans = plans; _selection = selection; _ordinary = ordinary; _readOrdinary = readOrdinary; _readOwner = readOwner;
            _clock = clock; _lastNow = issued; _expires = expires;
        }

        internal static bool TryIssue(EmbeddedHostController.PrivateQaOwnerLink exactOwner,
            EmbeddedQaGuestPlanMailbox.Selection selection, EmbeddedHostController controller,
            out EmbeddedQaGuestMembershipLease lease)
        {
            lease = null;
            // Neither a parallel mailbox nor an arbitrary policy/lock reader
            // from the caller can stand in for the actual published A host.
            return controller != null && exactOwner?.Published == true && selection != null &&
                ReferenceEquals(selection.Owner.Link, exactOwner) &&
                controller.CanIssuePrivateQaGuestMembership(exactOwner, selection) &&
                TryIssueCore(exactOwner.GuestPlan, selection, () => controller.ReadPrivateQaGuestOrdinaryIdentity(exactOwner),
                    () => controller.ReadPrivateQaSelectedGuestOwner(exactOwner, selection),
                    Stopwatch.GetTimestamp, checked(20L * Stopwatch.Frequency), out lease);
        }

        private static bool TryIssueCore(EmbeddedQaGuestPlanMailbox plans, EmbeddedQaGuestPlanMailbox.Selection selection,
            Func<IdentityStore> readOrdinary, Func<EmbeddedQaGuestOwnerCut> readOwner,
            Func<long> clock, long window, out EmbeddedQaGuestMembershipLease lease)
        {
            lease = null;
            if (plans == null || selection == null || readOrdinary == null || readOwner == null ||
                clock == null || window <= 0L || selection.GuestPlayerId == Guid.Empty)
                return false;
            try
            {
                var ordinary = readOrdinary();
                if (ordinary == null) return false;
                long issued = clock();
                if (issued < 0L || issued > long.MaxValue - window) return false;
                var exact = new EmbeddedQaGuestMembershipLease(plans, selection, ordinary, readOrdinary, readOwner,
                    clock, issued, issued + window);
                if (!exact.IsCurrent(selection) || !selection.TryIssueTemporaryMembership()) return false;
                lease = exact;
                return true;
            }
            catch (Exception error) when (PolicyUnavailable(error)) { return false; }
        }

        // Useful on the closed carrier's reserve/reconcile boundary, before
        // a real Hello exists. This cannot attest authentication or a peer.
        internal bool IsCurrent(EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            if (_revoked || _reading || !ReferenceEquals(_selection, selection)) return false;
            _reading = true;
            try
            {
                if (!ReferenceEquals(_readOrdinary(), _ordinary))
                {
                    Dispose();
                    return false;
                }
                var before = _readOwner();
                var current = !_revoked ? _readOwner() : default;
                long now = _clock();
                var ordinaryAfterCallbacks = _readOrdinary();
                if (!_revoked && ReferenceEquals(ordinaryAfterCallbacks, _ordinary) && now >= _lastNow && now < _expires &&
                    before.Matches(current) && _plans.IsSelected(_selection, current) &&
                    _ordinary.SupportsPrivateQaLoopbackMembershipObservation &&
                    _ordinary.HasExclusiveExistingQaAcl(current.Pin.PublicKey) &&
                    !_ordinary.IsBanned(current.Pin.PlayerId, current.Pin.PublicKey) &&
                    !_ordinary.IsBanned(_selection.GuestPlayerId, _selection.GuestPublicKey))
                {
                    _lastNow = now;
                    return true;
                }
                Dispose();
                return false;
            }
            catch (Exception error) when (PolicyUnavailable(error))
            {
                Dispose(); // Missing live scope is not a permission.
                return false;
            }
            finally { _reading = false; }
        }

        internal bool TryBindCarrier(EmbeddedQaGuestPlanMailbox.Selection selection, object exactReservation, uint assignedSession)
        {
            if (exactReservation == null || _carrier != null ||
                !_selection.Owner.IsDistinctGuestSession(assignedSession) || !IsCurrent(selection) || _carrier != null)
                return false;
            _carrier = exactReservation; _guestSession = assignedSession;
            return true;
        }

        internal bool MatchesCurrentCarrier(EmbeddedQaGuestPlanMailbox.Selection selection, object exactReservation,
            uint assignedSession) => exactReservation != null && ReferenceEquals(_carrier, exactReservation) &&
                assignedSession != 0 && _guestSession == assignedSession && IsCurrent(selection) &&
                ReferenceEquals(_carrier, exactReservation);

        // Only a trusted adapter that owns that exact actual pending session
        // may supply it. Neither a session number alone nor an endpoint is a lease.
        internal bool TryBindOrdinarySession(EmbeddedQaGuestPlanMailbox.Selection selection, object exactReservation,
            WorldClientSession session)
        {
            if (_ordinarySession != null || !IsPendingOrdinarySession(session)) return false;
            uint expected = session.SessionId;
            if (!MatchesCurrentCarrier(selection, exactReservation, expected) || _ordinarySession != null ||
                !IsPendingOrdinarySession(session) || session.SessionId != expected)
                return false;
            _ordinarySession = session;
            return true;
        }

        // Consults the ordinary verifier for the exact current nonce and
        // effective policy. A positive result is one membership fact, never
        // a network decision and never a replacement for the ordinary join.
        internal bool TryReadEffectiveMembershipForHello(EmbeddedQaGuestPlanMailbox.Selection selection,
            object exactReservation, WorldClientSession session, HelloExtMsg incoming, out Guid member)
        {
            member = Guid.Empty;
            if (!IsPendingOrdinarySession(session) || !ReferenceEquals(session, _ordinarySession) || !session.ChallengeIssued ||
                incoming == null || incoming.RequestedMode == 0 ||
                !MatchesCurrentCarrier(selection, exactReservation, session.SessionId) ||
                !ReferenceEquals(session, _ordinarySession) || !IsPendingOrdinarySession(session) || !session.ChallengeIssued)
                return false;
            // Read only before the normal handler consumes this issued nonce.
            // Neither the nonce state nor the pending session is written here.
            var nonce = session.Challenge;
            if (!_ordinary.TryObservePrivateQaAllowlistMiss(incoming, _selection.Owner.MemberWorld,
                    Protocol.Version, nonce, out var actor, out var verifiedKey) || actor != _selection.GuestPlayerId ||
                !string.Equals(verifiedKey, _selection.GuestPublicKey, StringComparison.OrdinalIgnoreCase) ||
                !MatchesCurrentCarrier(selection, exactReservation, session.SessionId) ||
                !ReferenceEquals(session, _ordinarySession) || !ReferenceEquals(nonce, session.Challenge) ||
                !IsPendingOrdinarySession(session) || !session.ChallengeIssued)
                return false;
            member = actor;
            return true;
        }

        private static bool PolicyUnavailable(Exception error) => error is InvalidOperationException ||
            error is IOException || error is UnauthorizedAccessException;

        private static bool IsPendingOrdinarySession(WorldClientSession session) => session != null &&
            session.Stage == PeerJoinStage.Connected && session.NetId == 0 && session.PlayerId == Guid.Empty &&
            WorldServerHost.IsLoopbackEndpoint(session.Endpoint);

        public void Dispose()
        {
            _revoked = true;
            _carrier = null;
            _ordinarySession = null;
            _guestSession = 0;
        }
    }

    public sealed partial class EmbeddedHostController
    {
        internal IdentityStore ReadPrivateQaGuestOrdinaryIdentity(PrivateQaOwnerLink link)
        {
            if (link?.Published != true || _menuStopInProgress || _releasing || RecoveryRequired ||
                !IsPrivateUnityQaOfferLinkObservable(link)) return null;
            return _startCandidates.ReadUnityQaGuestOrdinaryIdentity(link.Preparation.Candidate, link.Port, link.Preparation.Pin);
        }
    }
}
#endif
