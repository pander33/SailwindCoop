#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One observed, currently published A. Neither this snapshot nor the
    // selected B below denotes a network slot, grant, or authentication.
    internal readonly struct EmbeddedQaGuestOwnerCut
    {
        internal readonly object Link;
        internal readonly EmbeddedUnityQaStagePin Pair;
        internal readonly EmbeddedUnityQaOwnerPin Pin;
        private readonly object _candidate, _peer, _slotLease;
        private readonly string _world;
        private readonly ScopedJoinKey _admission;
        private readonly long _ticket;
        private readonly uint _netId;
        private readonly int _port;

        private EmbeddedQaGuestOwnerCut(object link, object candidate, object peer, object slotLease, int port, long ticket,
            string world, ScopedJoinKey admission, uint netId, EmbeddedUnityQaOwnerPin pin,
            EmbeddedUnityQaStagePin pair)
        {
            Link = link; _candidate = candidate; _peer = peer; _slotLease = slotLease; _port = port; _ticket = ticket;
            _world = world; _admission = admission; _netId = netId; Pin = pin; Pair = pair;
        }

        // This is the owner-only *prerequisite* from the real status surface.
        // In particular it says nothing about a second connector's readiness.
        internal static bool TryCapture(EmbeddedHostStatus status, object link, object candidate, object peer,
            object slotLease, int port, long ticket, string world, ScopedJoinKey admission, Guid actor, uint netId,
            EmbeddedUnityQaOwnerPin pin, EmbeddedUnityQaStagePin pair, out EmbeddedQaGuestOwnerCut proof)
        {
            proof = default;
            if (EmbeddedQaSecondClientReadiness.GetBlock(status) != EmbeddedQaSecondClientBlock.OwnerOnlyAdmission ||
                link == null || candidate == null || peer == null || slotLease == null || port != status.UdpPort || port <= 0 ||
                ticket <= 0 || !Guid.TryParse(world, out var worldId) || worldId == Guid.Empty || !admission.IsValid ||
                pin == null || pin.PlayerId == Guid.Empty || pin.PlayerId != actor || pair == null || pin.Run != pair.Run ||
                netId == 0) return false;
            proof = new EmbeddedQaGuestOwnerCut(link, candidate, peer, slotLease, port, ticket, world, admission, netId, pin, pair);
            return true;
        }

        internal string MemberWorld => _world;
        internal bool MatchesStockJoinWorld(Guid run, string world, ulong epoch) =>
            _admission.IsValid && _admission.Run == run && _admission.WorldEpoch == epoch &&
            string.Equals(world, _world, StringComparison.Ordinal);
        internal bool IsDistinctGuestSession(uint session) => Link != null && session != 0 && session != _admission.Session;

        internal bool MatchesLiveCarrierOwner(object link, object candidate, object lease, int port,
            DedicatedClientSession.PrivateQaAdmissionObservation live) =>
            Link != null && ReferenceEquals(Link, link) && ReferenceEquals(_candidate, candidate) &&
            ReferenceEquals(_slotLease, lease) && _port == port && _ticket == live.Ticket &&
            ReferenceEquals(_peer, live.Peer) && _world == live.World && _netId == live.NetId &&
            _admission.Equals(live.Scope) && Pin.PlayerId == live.Player;

        internal bool Matches(EmbeddedQaGuestOwnerCut current) =>
            Link != null && ReferenceEquals(Link, current.Link) && ReferenceEquals(_candidate, current._candidate) &&
            ReferenceEquals(_peer, current._peer) && ReferenceEquals(_slotLease, current._slotLease) &&
            _port == current._port && _ticket == current._ticket &&
            _world == current._world && _netId == current._netId && _admission.Equals(current._admission) &&
            Pin.Matches(current.Pin) && ReferenceEquals(Pair, current.Pair);
    }

    // One explicitly named planning candidate per current owner. Deliberately
    // no consumer in Connect, Hello, mod comparison, ACL, or peer allocation.
    internal sealed class EmbeddedQaGuestPlanMailbox
    {
        internal sealed class Selection
        {
            internal readonly EmbeddedQaGuestOwnerCut Owner;
            internal readonly int GuestSlot;
            internal readonly Guid GuestPlayerId;
            internal readonly string GuestPublicKey;
            private int _temporaryMembershipIssued;

            internal Selection(EmbeddedQaGuestOwnerCut owner, EmbeddedUnityQaGuestSlotProof guest)
            { Owner = owner; GuestSlot = guest.Slot; GuestPlayerId = guest.PlayerId; GuestPublicKey = guest.PublicKey; }

            internal bool TryIssueTemporaryMembership() =>
                System.Threading.Interlocked.CompareExchange(ref _temporaryMembershipIssued, 1, 0) == 0;
        }

        private Selection _selected;
        internal bool HasSelection => _selected != null;
        internal Selection SelectedForRetention => _selected;

        internal bool TrySelect(EmbeddedQaGuestOwnerCut approved, EmbeddedQaGuestOwnerCut current,
            int slot, EmbeddedUnityQaGuestSlotProof guest, out Selection selected)
        {
            selected = null;
            Reconcile(current);
            if (_selected != null || !approved.Matches(current) ||
                guest?.MatchesExpected(current.Pair, slot, current.Pin) != true) return false;
            selected = _selected = new Selection(current, guest);
            return true;
        }

        internal bool IsSelected(Selection selection, EmbeddedQaGuestOwnerCut current) =>
            selection != null && ReferenceEquals(_selected, selection) && selection.Owner.Matches(current);

        internal bool TryForget(Selection selection)
        {
            if (selection == null || !ReferenceEquals(_selected, selection)) return false;
            _selected = null;
            return true;
        }

        internal void ForgetOwner(object link)
        {
            if (_selected != null && ReferenceEquals(_selected.Owner.Link, link)) _selected = null;
        }

        internal void Reconcile(EmbeddedQaGuestOwnerCut current)
        {
            if (_selected != null && !_selected.Owner.Matches(current)) _selected = null;
        }
    }

    public sealed partial class CoopBehaviour
    {
        // A separate reviewed supervisor would have to provide A's pairing pin
        // and a current observation from B. It does not get these from a join.
        internal bool TryReadPrivateQaGuestPlanningOwner(out EmbeddedQaGuestOwnerCut proof)
        {
            proof = default;
            var host = EmbeddedHost;
            var link = _privateOwnerJoin;
            if (host == null || link == null || !IsolatedUnityQa.TryGetVerifiedOwnerPair(out var expected))
                return false;
            // The status reader also compares the active local slot. Hold
            // that already-existing lease so a lost slot can never be lazily
            // recreated by an observation or reused after a reacquisition.
            EmbeddedQaGuestOwnerCut found = default;
            if (!LocalInstanceSlot.WithActivePrivateQaLease((slot, lockPath, lease) =>
            {
                if (slot != link.Preparation.Pin.Slot || !expected.MatchesHeldSlot(slot, lockPath) ||
                    !IsolatedUnityQa.TryGetVerifiedOwnerPair(out var retained) || !ReferenceEquals(expected, retained))
                    return false;
                var status = host.ReadPrivateOwnerStatus(link, EmbeddedOwnerPlaying, out var live);
                return ReferenceEquals(host, EmbeddedHost) && ReferenceEquals(link, _privateOwnerJoin) &&
                    EmbeddedQaGuestOwnerCut.TryCapture(status, link, link.Preparation.Candidate, live.Peer, lease,
                        link.Port, live.Ticket, live.World, live.Scope, live.Player, live.NetId,
                        link.Preparation.Pin, expected.Stage, out found);
            })) return false;
            proof = found;
            return true;
        }

        private EmbeddedQaGuestOwnerCut ReadPrivateQaGuestPlanningOwnerOrEmpty() =>
            TryReadPrivateQaGuestPlanningOwner(out var current) ? current : default;

        // Only a trusted in-memory supervisor may present an independently
        // retained live B source. No IPC or raw manifest reader is a caller.
        internal bool TryStagePrivateQaGuestObservation(EmbeddedQaGuestOwnerCut approved, int slot,
            EmbeddedQaGuestObservationSource guest, out EmbeddedQaGuestObservationHandoff.Ticket ticket)
        {
            ticket = null;
            var link = _privateOwnerJoin;
            return link != null && ReferenceEquals(link, approved.Link) &&
                link.GuestObservation.TryStage(approved, slot, guest, ReadPrivateQaGuestPlanningOwnerOrEmpty, out ticket);
        }

        internal bool TrySelectPrivateQaGuestPlan(EmbeddedQaGuestObservationHandoff.Ticket ticket,
            out EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            selection = null;
            var link = _privateOwnerJoin;
            return link != null && link.GuestObservation.TryConsume(ticket, ReadPrivateQaGuestPlanningOwnerOrEmpty, out selection);
        }

        internal bool IsPrivateQaGuestPlanCurrent(EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            var link = _privateOwnerJoin;
            return selection != null && link != null && TryReadPrivateQaGuestPlanningOwner(out var current) &&
                ReferenceEquals(link, current.Link) && link.GuestPlan.IsSelected(selection, current);
        }

        internal bool TryForgetPrivateQaGuestPlan(EmbeddedQaGuestPlanMailbox.Selection selection) =>
            _privateOwnerJoin?.GuestPlan.TryForget(selection) == true;

        internal void ReconcilePrivateQaGuestPlan(EmbeddedHostController.PrivateQaOwnerLink link)
        {
            if (!link.GuestPlan.HasSelection && !link.GuestObservation.HasPending) return;
            var selected = link.GuestPlan.SelectedForRetention;
            TryReadPrivateQaGuestPlanningOwner(out var initial);
            // An unconsumed handoff still needs the initial one-peer proof.
            link.GuestObservation.Reconcile(initial);
            if (selected == null) return;
            var host = EmbeddedHost;
            if (!ReferenceEquals(_privateOwnerJoin, link) || !EmbeddedOwnerPlaying ||
                host?.TryRetainPrivateQaGuestPlan(link, selected, initial) != true ||
                !ReferenceEquals(host, EmbeddedHost) || !ReferenceEquals(_privateOwnerJoin, link) || !EmbeddedOwnerPlaying)
                link.GuestPlan.TryForget(selected);
        }
    }

    public sealed partial class EmbeddedHostController
    {
        internal EmbeddedQaGuestOwnerCut ReadPrivateQaSelectedGuestOwner(PrivateQaOwnerLink link,
            EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            if (link?.Published != true || _menuStopInProgress || _releasing || RecoveryRequired ||
                !IsPrivateUnityQaOfferLinkObservable(link) ||
                !_startCandidates.MatchesRetainedUnityQaSelectedGuestOwner(link, selection)) return default;
            return selection.Owner; // only return the previous cut after revalidating its exact real A route.
        }

        internal bool CanIssuePrivateQaGuestMembership(PrivateQaOwnerLink link, EmbeddedQaGuestPlanMailbox.Selection selection) =>
            selection != null && ReadPrivateQaSelectedGuestOwner(link, selection).Matches(selection.Owner) &&
            _startCandidates.HasOnlyUnityQaOwnerForNewGuest(link.Preparation.Candidate);

        internal bool TryRetainPrivateQaGuestPlan(PrivateQaOwnerLink link, EmbeddedQaGuestPlanMailbox.Selection selection,
            EmbeddedQaGuestOwnerCut initial) =>
            selection != null && ReadPrivateQaSelectedGuestOwner(link, selection).Matches(selection.Owner) &&
            _startCandidates.TryRetainUnityQaGuestPlan(link, selection, initial) &&
            ReadPrivateQaSelectedGuestOwner(link, selection).Matches(selection.Owner);
    }
}
#endif
