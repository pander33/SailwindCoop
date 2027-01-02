using System;

namespace SailwindCoop.Sync
{
    internal readonly struct AnchorWriterCutTransition
    {
        internal readonly bool ForgetWriter;
        internal readonly bool ResetBoatPoseReadiness;
        internal readonly bool RefreshBaseline;

        internal AnchorWriterCutTransition(bool forgetWriter, bool resetBoatPoseReadiness, bool refreshBaseline)
        {
            ForgetWriter = forgetWriter;
            ResetBoatPoseReadiness = resetBoatPoseReadiness;
            RefreshBaseline = refreshBaseline;
        }
    }

    // Only the current reliable cut is retained. The item-deck fence has a
    // different meaning from the writer grant (a valid writer can precede the first pose).
    internal readonly struct AnchorWriterCut
    {
        internal readonly uint Transfer;
        internal readonly bool Fenced;
        internal readonly uint Generation;

        internal AnchorWriterCut(uint transfer, bool fenced, uint generation = 0)
        {
            Transfer = transfer;
            Fenced = fenced;
            Generation = generation;
        }

        internal bool NeedsBaseline(AnchorWriterCut previous, bool routeChanged, bool generationChanged = false) =>
            Transfer != 0 && (routeChanged || generationChanged || previous.Transfer != Transfer || (previous.Fenced && !Fenced));

        internal static AnchorWriterCutTransition DecideTransition(
            bool hadPrevious,
            AnchorWriterCut previous,
            bool hasNext,
            AnchorWriterCut next,
            bool routeChanged,
            bool scoped)
        {
            bool removed = hadPrevious && !hasNext;
            bool generationChanged = hadPrevious && hasNext &&
                previous.Generation != 0 && next.Generation != 0 && previous.Generation != next.Generation;
            bool activeTransferChanged = hadPrevious && previous.Transfer != 0 &&
                (!hasNext || previous.Transfer != next.Transfer);
            bool scopedOpening = scoped && hasNext && next.Transfer != 0 && (!hadPrevious || previous.Transfer == 0);
            bool forgetWriter = removed || routeChanged || generationChanged ||
                activeTransferChanged || scopedOpening;
            bool resetBoatPoseReadiness = forgetWriter &&
                (removed || routeChanged || generationChanged || (scoped && activeTransferChanged));
            bool refreshBaseline = hasNext && next.NeedsBaseline(hadPrevious ? previous : default, routeChanged, generationChanged);
            return new AnchorWriterCutTransition(forgetWriter, resetBoatPoseReadiness, refreshBaseline);
        }
    }

    /// <summary>Snapshots cannot undo a local pickup/drop before its authenticated host reply.</summary>
    internal sealed class AnchorStateGate
    {
        internal const long PendingTimeoutMs = 5000;
        internal static Func<long> Clock = () => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1000.0 / System.Diagnostics.Stopwatch.Frequency));
        private uint _pending;
        private long _pendingSince;
        private uint _lastRevision;
        private bool _haveRevision;
        private bool _handConfirmed;
        private bool _expired;

        // A new leader has no remote holder in its physics snapshot. Re-establish the
        // existing hand through the normal authenticated pickup/denial exchange.
        internal bool NeedsPickup(bool held, bool follows)
        {
            if (!held || !follows) _handConfirmed = false;
            return held && follows && !_handConfirmed && !HasPending;
        }

        internal void ObserveHolder(uint local, uint holder)
        {
            _handConfirmed = local != 0 && holder == local;
        }

        public bool HasPending { get { Expire(); return _pending != 0; } }

        public void Begin(uint request)
        {
            _pending = request;
            _expired = false;
            if (request != 0) _pendingSince = Clock();
        }

        private void Expire()
        {
            if (_pending == 0 || Clock() - _pendingSince < PendingTimeoutMs) return;
            _pending = 0;
            _expired = true;
        }

        internal bool ConsumePendingExpiry()
        {
            Expire();
            bool timedOut = _expired;
            _expired = false;
            return timedOut;
        }

        // Recover a failed drop only from a new authoritative indication that
        // the simulator still sees this local hand. Never release another person's anchor.
        internal bool NeedsDrop(bool held, bool follows, uint local, uint owner) =>
            !held && follows && local != 0 && owner == local && !HasPending;

        internal bool IsPickupDenied(uint requester, uint request, uint local, uint owner)
        {
            Expire();
            return local != 0 && requester == local && _pending != 0 && request == _pending && owner != local;
        }

        internal static bool MayChangeHolder(uint actor, uint owner) => actor != 0 && (owner == 0 || owner == actor);

        internal static bool MayApplyRequest(uint actor, uint owner, bool held) =>
            // A retried drop of an already free anchor is receipt-only, never a second throw.
            actor != 0 && (held ? owner == 0 || owner == actor : owner == actor);

        public bool Receive(uint revision, uint requester, uint request, uint localPlayer)
        {
            Expire();
            if (_haveRevision && unchecked((int)(revision - _lastRevision)) <= 0) return false;
            if (_pending != 0)
            {
                if (requester != localPlayer || request != _pending) return false;
                _pending = 0;
            }
            // Millisecond host ticks can coincide for a reply and a periodic snapshot.
            _lastRevision = revision;
            _haveRevision = true;
            return true;
        }
    }
}
