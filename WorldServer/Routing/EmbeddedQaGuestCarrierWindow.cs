#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    // One finite observation of an ordinary guest attempt. A reservation is
    // neither a second transport slot nor an ACL override. In particular it
    // cannot start a listener, accept a request, or turn a peer into Playing.
    internal sealed partial class EmbeddedQaGuestCarrierWindow
    {
        internal sealed class Ticket { }

        private sealed class Entry
        {
            internal readonly Ticket Ticket = new Ticket();
            internal readonly EmbeddedQaGuestPlanMailbox.Selection Selection;
            internal readonly Func<EmbeddedQaGuestPlanMailbox.Selection, bool> ExactScope, CurrentMembership;
            internal readonly Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> OrdinaryBoundMembership;
            internal readonly long Start, End;
            internal readonly ServerModCatalogSnapshot Catalog;
            internal readonly string Witness;
            internal object Peer;
            internal WorldClientSession Candidate;
            internal uint Session;
            internal HelloExtMsg ObservedHello;
            internal EmbeddedQaGuestStockJoinObservation StockJoin;
            internal OrdinaryMapping Mapping;
            internal bool Reported;

            internal Entry(EmbeddedQaGuestPlanMailbox.Selection selection, long start, long end,
                ServerModCatalogSnapshot catalog, string witness,
                Func<EmbeddedQaGuestPlanMailbox.Selection, bool> exactScope,
                Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentMembership,
                Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership)
            {
                Selection = selection; Start = start; End = end; Catalog = catalog; Witness = witness;
                ExactScope = exactScope; CurrentMembership = currentMembership;
                OrdinaryBoundMembership = ordinaryBoundMembership;
            }
        }

        private readonly Func<long> _clock;
        private readonly long _window;
        private long _lastNow = -1;
        private Entry _pending;
        private EmbeddedQaGuestPlanMailbox.Selection _used;
        private bool _busy, _closed;

        internal EmbeddedQaGuestCarrierWindow()
            : this(Stopwatch.GetTimestamp, checked(5L * Stopwatch.Frequency)) { }

        private EmbeddedQaGuestCarrierWindow(Func<long> clock, long window)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _window = window > 0 ? window : throw new ArgumentOutOfRangeException(nameof(window));
        }

        internal bool HasPending => _pending != null;

        internal bool TryReserve(EmbeddedQaGuestPlanMailbox.Selection selection, EmbeddedQaGuestOwnerCut owner,
            Func<bool> initialOwnerOnly, Func<EmbeddedQaGuestPlanMailbox.Selection, bool> exactScope,
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentMembership,
            Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership,
            ServerModCatalogSnapshot catalog, string witness, out Ticket ticket)
        {
            ticket = null;
            if (_busy || _closed || selection == null || initialOwnerOnly == null || exactScope == null || currentMembership == null ||
                ordinaryBoundMembership == null || ReferenceEquals(selection, _used) || !selection.Owner.Matches(owner) ||
                !EmbeddedUnityManifestQa.MatchesApprovedWitness(catalog, witness)) return false;
            _busy = true;
            try
            {
                if (!ReadInitialOwnerOnly(initialOwnerOnly) || !TryNow(out long start) || start > long.MaxValue - _window) return false;
                Expire(start);
                if (_pending != null) return false;
                var entry = new Entry(selection, start, start + _window, catalog, witness,
                    exactScope, currentMembership, ordinaryBoundMembership);
                if (!IsWithin(entry) || !ReadCurrent(entry, false) || !IsWithin(entry) || _closed ||
                    !EmbeddedUnityManifestQa.MatchesApprovedWitness(catalog, witness) ||
                    !ReadInitialOwnerOnly(initialOwnerOnly)) return false;

                // A reentrant provider may leave the same authoritative A
                // intact while changing occupancy. Keep this final 1/A
                // guard scoped to publication; an issued pair never uses it.
                _used = selection; // this selection cannot extend its observation window.
                _pending = entry;
                ticket = entry.Ticket;
                return true;
            }
            finally { _busy = false; }
        }

        private bool ReadInitialOwnerOnly(Func<bool> read)
        {
            try { return !_closed && read() && !_closed; }
            catch (Exception) { return false; }
        }

        // This only follows a peer that the ordinary carrier has already
        // mapped and the membership provider has already bound.
        internal bool TryTrackMapped(Ticket ticket, object peer, WorldClientSession session)
        {
            var entry = _pending;
            if (!Owns(ticket, entry) || _busy || entry.Peer != null || peer == null || session == null ||
                !entry.Selection.Owner.IsDistinctGuestSession(session.SessionId) ||
                session.Stage != PeerJoinStage.Connected ||
                (entry.Mapping != null && (!entry.Mapping.Taken ||
                    !ReferenceEquals(entry.Mapping.AcceptedPeer, peer) ||
                    entry.Mapping.AssignedSession != session.SessionId))) return false;
            _busy = true;
            try
            {
                entry.Peer = peer;
                entry.Candidate = session;
                entry.Session = session.SessionId;
                if (TryReadStablePhase(entry, false, peer, session, out var hello) && hello == null) return true;
                ForgetSelection(entry.Selection);
                return false;
            }
            finally { _busy = false; }
        }

        // Once the ordinary carrier has bound B, it may follow the actual
        // handler. Do not call membership/policy adapters from a stock hook.
        internal void AttachStockJoin(Ticket ticket, object peer, WorldClientSession session,
            WorldServerHost host, Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentRoute)
        {
            var entry = _pending;
            if (!Owns(ticket, entry) || _busy || !ReferenceEquals(entry.Peer, peer) ||
                !ReferenceEquals(entry.Candidate, session) || entry.Session != session.SessionId ||
                entry.StockJoin != null) return;

            bool OwnsMappedReservation() => !_closed && !_busy && ReferenceEquals(_pending, entry) && IsWithin(entry);
            var observation = host.AttachPrivateQaGuestStockJoin(session, entry.Selection, entry.Catalog, entry.Witness,
                () => OwnsMappedReservation() && currentRoute(entry.Selection) && OwnsMappedReservation());
            if (ReferenceEquals(_pending, entry)) entry.StockJoin = observation;
            else observation?.Revoke();
        }

        internal bool TryGetTrackedSession(EmbeddedQaGuestPlanMailbox.Selection selection, out uint id)
        {
            id = 0;
            var entry = _pending;
            if (_closed || _busy || entry?.Peer == null || !ReferenceEquals(entry.Selection, selection)) return false;
            id = entry.Session;
            return true;
        }

        // Call only with real current map/session evidence. The strict initial
        // proof can keep an unused choice, never revive a used one after B left.
        internal bool TryRetainSelected(EmbeddedQaGuestPlanMailbox.Selection selection, bool ownerAlone,
            object peer, WorldClientSession session)
        {
            if (_closed || _busy || selection == null) return false;
            if (!ReferenceEquals(selection, _used)) return ownerAlone && peer == null && session == null;
            var entry = _pending;
            if (entry == null || !ReferenceEquals(selection, entry.Selection)) return false;
            _busy = true;
            try
            {
                if (!TryReadStablePhase(entry, ownerAlone, peer, session, out var hello))
                {
                    ForgetSelection(selection);
                    return false;
                }
                if (hello != null) entry.ObservedHello = hello;
                return true;
            }
            finally { _busy = false; }
        }

        // Report at most once. Afterwards the same pending offer can retain
        // A's choice until expiry or phase/map loss; it cannot report again.
        internal bool TryObserveOrdinaryPostAuth(Ticket ticket, object peer, WorldClientSession session, string witness)
        {
            var entry = _pending;
            if (!Owns(ticket, entry) || _busy || entry.Reported ||
                !string.Equals(entry.Witness, witness, StringComparison.Ordinal) ||
                !TryDescribePhase(entry, false, peer, session, out var hello) || hello == null) return false;
            _busy = true;
            try
            {
                if (!TryReadStablePhase(entry, false, peer, session, out var after) || !ReferenceEquals(hello, after))
                {
                    ForgetSelection(entry.Selection);
                    return false;
                }
                entry.ObservedHello = hello;
                entry.Reported = true;
                return true;
            }
            finally { _busy = false; }
        }

        private bool TryReadStablePhase(Entry entry, bool ownerAlone, object peer, WorldClientSession session,
            out HelloExtMsg hello)
        {
            hello = null;
            return TryDescribePhase(entry, ownerAlone, peer, session, out var before) && CheckExact(entry) &&
                TryDescribePhase(entry, ownerAlone, peer, session, out hello) && ReferenceEquals(before, hello);
        }

        private static bool TryDescribePhase(Entry entry, bool ownerAlone, object peer, WorldClientSession session,
            out HelloExtMsg hello)
        {
            hello = null;
            if (!EmbeddedUnityManifestQa.MatchesApprovedWitness(entry.Catalog, entry.Witness)) return false;
            if (ownerAlone) return entry.Peer == null && peer == null && session == null;
            if (peer == null || session == null || !ReferenceEquals(entry.Peer, peer) ||
                !ReferenceEquals(entry.Candidate, session) || entry.Session != session.SessionId ||
                session.NetId != 0 || session.PlayerId != Guid.Empty || session.Routing.IsPlaying) return false;
            if (session.Stage == PeerJoinStage.Connected)
                return entry.ObservedHello == null && session.OfferedModCatalog == null && session.PendingAuthHello == null &&
                    session.PendingAuthPlayerId == Guid.Empty && string.IsNullOrEmpty(session.PendingAuthPubKeyHex);
            if (session.Stage != PeerJoinStage.CheckingMods || session.PendingAuthHello == null ||
                (entry.ObservedHello != null && !ReferenceEquals(entry.ObservedHello, session.PendingAuthHello)) ||
                !ReferenceEquals(entry.Catalog, session.OfferedModCatalog) ||
                session.PendingAuthPlayerId != entry.Selection.GuestPlayerId ||
                !string.Equals(session.PendingAuthPubKeyHex, entry.Selection.GuestPublicKey, StringComparison.Ordinal)) return false;
            hello = session.PendingAuthHello;
            return true;
        }

        internal void Reconcile()
        {
            var entry = _pending;
            if (_closed || entry == null || _busy) return;
            _busy = true;
            try { CheckExact(entry); }
            finally { _busy = false; }
        }

        internal void ForgetSelection(EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            if (selection != null && ReferenceEquals(_pending?.Selection, selection)) DropPending();
        }

        internal void ForgetMapped(object peer, uint session)
        {
            var entry = _pending;
            if (entry == null || peer == null) return;
            var map = entry.Mapping;
            if ((ReferenceEquals(entry.Peer, peer) && entry.Session == session) ||
                (map?.Taken == true && ReferenceEquals(map.AcceptedPeer, peer) && map.AssignedSession == session))
                DropPending();
        }

        internal void Retire()
        {
            _closed = true; DropPending(); _used = null;
        }

        private void DropPending()
        {
            var entry = _pending;
            _pending = null;
            entry?.StockJoin?.Revoke();
            entry?.Mapping?.Membership.Dispose();
        }

        private bool Owns(Ticket ticket, Entry entry) =>
            !_closed && entry != null && ReferenceEquals(entry.Ticket, ticket);

        private bool CheckExact(Entry entry)
        {
            if (IsWithin(entry) && ReadCurrent(entry, entry.Peer != null) &&
                ReferenceEquals(_pending, entry) && !_closed && IsWithin(entry) &&
                (entry.Candidate == null || entry.Candidate.SessionId == entry.Session)) return true;
            if (ReferenceEquals(_pending, entry)) DropPending();
            return false;
        }

        private bool ReadCurrent(Entry entry, bool mapped)
        {
            try
            {
                if (!entry.ExactScope(entry.Selection) || !entry.CurrentMembership(entry.Selection) ||
                    _closed || !entry.ExactScope(entry.Selection)) return false;
                return !mapped || (ReferenceEquals(_pending, entry) &&
                    entry.OrdinaryBoundMembership(entry.Selection, entry.Ticket, entry.Session) &&
                    !_closed && ReferenceEquals(_pending, entry) && entry.ExactScope(entry.Selection));
            }
            catch (Exception) { return false; }
        }

        private bool IsWithin(Entry entry) => TryNow(out long now) && now >= entry.Start && now < entry.End;

        private void Expire(long now)
        {
            if (_pending != null && (now < _pending.Start || now >= _pending.End)) DropPending();
        }

        private bool TryNow(out long now)
        {
            now = _clock();
            if (now < 0 || now < _lastNow) { DropPending(); return false; }
            _lastNow = now;
            return true;
        }
    }
}
#endif
