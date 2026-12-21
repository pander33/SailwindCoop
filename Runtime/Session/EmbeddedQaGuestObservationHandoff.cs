#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;

namespace SailwindCoop.Runtime
{
    // In-memory read lease only. It cannot be serialized or made from a
    // file, socket message or bare public identity by any production caller.
    internal sealed class EmbeddedQaGuestObservationSource : IDisposable
    {
        private readonly EmbeddedUnityQaGuestSlotProof _initial;
        private Func<EmbeddedUnityQaGuestSlotProof> _readCurrent;

        private EmbeddedQaGuestObservationSource(EmbeddedUnityQaGuestSlotProof initial,
            Func<EmbeddedUnityQaGuestSlotProof> readCurrent)
        { _initial = initial; _readCurrent = readCurrent; }

        internal static bool TryCreate(DedicatedClientSession verifiedB, EmbeddedUnityQaStagePin expected,
            int selectedSlot, out EmbeddedQaGuestObservationSource source)
        {
            source = null;
            if (verifiedB == null || !verifiedB.TryReadPrivateQaGuestSlotProof(expected, selectedSlot, out var initial))
                return false;
            EmbeddedUnityQaGuestSlotProof Read() =>
                verifiedB.TryReadPrivateQaGuestSlotProof(expected, selectedSlot, out var current) ? current : null;
            source = new EmbeddedQaGuestObservationSource(initial, Read);
            return true;
        }

        internal bool TryRead(out EmbeddedUnityQaGuestSlotProof observation)
        {
            observation = null;
            var read = _readCurrent;
            var current = read?.Invoke();
            if (current == null || !ReferenceEquals(read, _readCurrent) || !ReferenceEquals(current, _initial)) return false;
            observation = current;
            return true;
        }

        internal bool IsRetained(EmbeddedUnityQaGuestSlotProof observation) =>
            _readCurrent != null && observation != null && ReferenceEquals(observation, _initial);

        // A supervisor retires this observation independently of the actual
        // B process or slot lease. Disposing does not control B.
        public void Dispose() => _readCurrent = null;
    }

    // One short-lived *observation*, not a guest reservation or an auth
    // token. All methods run on the private owner control thread; this
    // object is never a cross-process attestation.
    internal sealed class EmbeddedQaGuestObservationHandoff
    {
        // A caller holds only an opaque reference and a generation. All A/B
        // evidence is owned by the single pending entry, not by spent tickets.
        internal sealed class Ticket : IDisposable
        {
            private EmbeddedQaGuestObservationHandoff _owner;
            internal readonly long Generation;
            internal bool Cancelled => _owner == null;

            internal Ticket(EmbeddedQaGuestObservationHandoff owner, long generation)
            { _owner = owner; Generation = generation; }

            public void Dispose()
            {
                var owner = _owner;
                _owner = null;
                owner?.ForgetExact(this);
            }
        }

        private sealed class PendingObservation
        {
            internal readonly Ticket Ticket;
            internal readonly EmbeddedQaGuestOwnerCut Target;
            internal readonly EmbeddedQaGuestObservationSource Source;
            internal readonly EmbeddedUnityQaGuestSlotProof PublicIdentity;
            internal readonly long IssuedAt, ExpiresAt;

            internal PendingObservation(Ticket ticket, EmbeddedQaGuestOwnerCut target,
                EmbeddedQaGuestObservationSource source, EmbeddedUnityQaGuestSlotProof publicIdentity, long issued, long expires)
            {
                Ticket = ticket; Target = target; Source = source; PublicIdentity = publicIdentity;
                IssuedAt = issued; ExpiresAt = expires;
            }

            internal bool Within(long now) => !Ticket.Cancelled && now >= IssuedAt && now < ExpiresAt;
        }

        private readonly object _link;
        private readonly EmbeddedQaGuestPlanMailbox _plan;
        private readonly Func<long> _clock;
        private readonly long _window;
        private PendingObservation _pending;
        private bool _busy, _retired;
        private long _generation, _lastNow = -1;

        internal bool HasPending => _pending != null;

        internal EmbeddedQaGuestObservationHandoff(object link, EmbeddedQaGuestPlanMailbox plan)
            : this(link, plan, Stopwatch.GetTimestamp, checked(5L * Stopwatch.Frequency)) { }

        private EmbeddedQaGuestObservationHandoff(object link, EmbeddedQaGuestPlanMailbox plan, Func<long> clock, long window)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            if (window <= 0L) throw new ArgumentOutOfRangeException(nameof(window));
            _window = window;
        }

        internal bool TryStage(EmbeddedQaGuestOwnerCut approved, int slot, EmbeddedQaGuestObservationSource source,
            Func<EmbeddedQaGuestOwnerCut> readTarget, out Ticket ticket)
        {
            ticket = null;
            if (_busy || _retired || readTarget == null || source == null || !ReferenceEquals(approved.Link, _link))
                return false;
            _busy = true;
            try
            {
                var current = readTarget();
                if (!TryClock(out long issued) || issued > long.MaxValue - _window) return false;
                ReconcilePending(current, issued);
                _plan.Reconcile(current);
                if (_retired || _pending != null || _plan.HasSelection || _generation == long.MaxValue ||
                    !approved.Matches(current) || !source.TryRead(out var guest) ||
                    !guest.MatchesExpected(approved.Pair, slot, approved.Pin)) return false;
                long expires = issued + _window;
                if (!approved.Matches(readTarget()) || !TryClock(out long now) || now >= expires ||
                    _retired || _plan.HasSelection || !source.IsRetained(guest)) return false;

                ticket = new Ticket(this, ++_generation);
                _pending = new PendingObservation(ticket, approved, source, guest, issued, expires);
                return true;
            }
            finally { _busy = false; }
        }

        internal bool TryConsume(Ticket ticket, Func<EmbeddedQaGuestOwnerCut> readTarget,
            out EmbeddedQaGuestPlanMailbox.Selection selection)
        {
            selection = null;
            var pending = _pending;
            if (_busy || _retired || ticket == null || readTarget == null || !ReferenceEquals(pending?.Ticket, ticket) ||
                ticket.Generation != _generation) return false;
            // Spend the one shot before any external read. Failure does not
            // restore it and a reentrant caller cannot spend it twice.
            _pending = null;
            _busy = true;
            try
            {
                if (!TryClock(out long now) || !pending.Within(now) || !pending.Target.Matches(readTarget()) ||
                    !pending.Source.TryRead(out var observed) || !ReferenceEquals(observed, pending.PublicIdentity))
                    return false;
                var current = readTarget();
                if (!pending.Target.Matches(current) || !TryClock(out now) || !pending.Within(now) ||
                    _retired || !pending.Source.IsRetained(observed)) return false;
                return _plan.TrySelect(pending.Target, current, observed.Slot, observed, out selection);
            }
            finally
            {
                ticket.Dispose();
                _busy = false;
            }
        }

        internal void Reconcile(EmbeddedQaGuestOwnerCut current)
        {
            if (_pending == null) return;
            // No B callbacks in the ordinary owner pump.
            if (!_pending.Target.Matches(current)) { _pending.Ticket.Dispose(); return; }
            if (_busy) return;
            _busy = true;
            try { if (TryClock(out long now)) ReconcilePending(current, now); }
            finally { _busy = false; }
        }

        internal void RetireOwner(object link)
        {
            if (!ReferenceEquals(_link, link)) return;
            _retired = true;
            _pending?.Ticket.Dispose();
        }

        private void ReconcilePending(EmbeddedQaGuestOwnerCut current, long now)
        {
            var pending = _pending;
            if (pending != null && (!pending.Target.Matches(current) || !pending.Within(now))) pending.Ticket.Dispose();
        }

        private void ForgetExact(Ticket ticket)
        {
            if (ReferenceEquals(_pending?.Ticket, ticket)) _pending = null;
        }

        private bool TryClock(out long now)
        {
            now = _clock();
            if (now < 0 || now < _lastNow)
            {
                _pending?.Ticket.Dispose();
                return false;
            }
            _lastNow = now;
            return true;
        }
    }
}
#endif
