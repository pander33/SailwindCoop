#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    // One finite observation of an ordinary guest attempt. A reservation is
    // neither a second transport slot nor an ACL override. In particular it
    // cannot start a listener, accept a request, or turn a peer into Playing.
    internal sealed class EmbeddedQaGuestCarrierWindow
    {
        internal sealed class Ticket { }

        private sealed class Entry
        {
            internal readonly Ticket Ticket = new Ticket();
            internal readonly EmbeddedQaGuestPlanMailbox.Selection Selection;
            internal readonly Func<EmbeddedQaGuestPlanMailbox.Selection, bool> ExactScope, CurrentMembership;
            internal readonly Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> OrdinaryBoundMembership;
            internal readonly long Start, End;
            internal object Peer;
            internal WorldClientSession Candidate;
            internal uint Session;

            internal Entry(EmbeddedQaGuestPlanMailbox.Selection selection, long start, long end,
                Func<EmbeddedQaGuestPlanMailbox.Selection, bool> exactScope,
                Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentMembership,
                Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership)
            {
                Selection = selection; Start = start; End = end;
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
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> exactScope,
            Func<EmbeddedQaGuestPlanMailbox.Selection, bool> currentMembership,
            Func<EmbeddedQaGuestPlanMailbox.Selection, object, uint, bool> ordinaryBoundMembership, out Ticket ticket)
        {
            ticket = null;
            if (_busy || _closed || selection == null || exactScope == null || currentMembership == null ||
                ordinaryBoundMembership == null ||
                ReferenceEquals(selection, _used) || !selection.Owner.Matches(owner)) return false;
            _busy = true;
            try
            {
                if (!TryNow(out long start) || start > long.MaxValue - _window) return false;
                Expire(start);
                if (_pending != null) return false;
                var entry = new Entry(selection, start, start + _window, exactScope, currentMembership, ordinaryBoundMembership);
                if (!IsWithin(entry) || !ReadCurrent(entry, false) || !IsWithin(entry) || _closed) return false;
                _used = selection; // the exact handed-off selection cannot extend its observation window.
                _pending = entry;
                ticket = entry.Ticket;
                return true;
            }
            finally { _busy = false; }
        }

        // This only follows a peer that the ordinary carrier has already
        // mapped and the membership provider has already bound. It reserves no
        // capacity and never changes the carrier's peer tables.
        internal bool TryTrackMapped(Ticket ticket, object peer, WorldClientSession session)
        {
            var entry = _pending;
            if (!Owns(ticket, entry) || _busy || entry.Peer != null || peer == null || session == null || session.SessionId == 0 ||
                session.Stage != PeerJoinStage.Connected) return false;
            _busy = true;
            try
            {
                entry.Peer = peer;
                entry.Candidate = session;
                entry.Session = session.SessionId;
                if (CheckExact(entry) && session.Stage == PeerJoinStage.Connected) return true;
                ForgetMapped(peer, entry.Session);
                return false;
            }
            finally { _busy = false; }
        }

        // The adapter must supply the actual host's CheckingMods session for
        // this exact carrier mapping, not a phase or identity supplied on wire.
        internal bool TryObserveOrdinaryPostAuth(Ticket ticket, object peer, WorldClientSession session, string witness)
        {
            var entry = _pending;
            if (!Owns(ticket, entry) || _busy || peer == null || !ReferenceEquals(entry.Peer, peer) ||
                !ReferenceEquals(entry.Candidate, session) || entry.Session != session.SessionId) return false;
            var offered = session.OfferedModCatalog;
            var ordinaryHello = session.PendingAuthHello;
            bool HasExactOffer() => ReferenceEquals(offered, session.OfferedModCatalog) &&
                ordinaryHello != null && ReferenceEquals(ordinaryHello, session.PendingAuthHello) &&
                session.Stage == PeerJoinStage.CheckingMods && session.NetId == 0 &&
                session.PendingAuthPlayerId == entry.Selection.GuestPlayerId &&
                string.Equals(session.PendingAuthPubKeyHex, entry.Selection.GuestPublicKey, StringComparison.Ordinal) &&
                EmbeddedUnityManifestQa.MatchesApprovedWitness(offered, witness);

            _busy = true;
            try
            {
                if (!HasExactOffer() || !CheckExact(entry)) return false;
                if (!HasExactOffer())
                {
                    ForgetMapped(peer, entry.Session);
                    return false;
                }
                _pending = null; // one read witness; the normal manifest/join pipeline owns what happens next.
                return true;
            }
            finally { _busy = false; }
        }

        internal void Reconcile()
        {
            var entry = _pending;
            if (_closed || entry == null || _busy) return;
            _busy = true;
            try { CheckExact(entry); }
            finally { _busy = false; }
        }

        internal void ForgetMapped(object peer, uint session)
        {
            var entry = _pending;
            if (entry != null && peer != null && ReferenceEquals(entry.Peer, peer) && entry.Session == session)
                _pending = null;
        }

        internal void Retire()
        {
            _closed = true; _pending = null; _used = null;
        }

        private bool Owns(Ticket ticket, Entry entry) =>
            !_closed && entry != null && ReferenceEquals(entry.Ticket, ticket);

        private bool CheckExact(Entry entry)
        {
            if (IsWithin(entry) && ReadCurrent(entry, entry.Peer != null) &&
                ReferenceEquals(_pending, entry) && !_closed && IsWithin(entry) &&
                (entry.Candidate == null || entry.Candidate.SessionId == entry.Session)) return true;
            if (ReferenceEquals(_pending, entry)) _pending = null;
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
            if (_pending != null && (now < _pending.Start || now >= _pending.End)) _pending = null;
        }

        private bool TryNow(out long now)
        {
            now = _clock();
            if (now < 0 || now < _lastNow) { _pending = null; return false; }
            _lastNow = now;
            return true;
        }
    }
}
#endif
