namespace SailwindCoop.Net
{
    /// <summary>A pose may update an already admitted cutter, never establish its lifecycle.
    /// CutterState index 0 uses its previously unused ReadyMask for the reliable transition tick;
    /// index 1 already carries the pose tick. Zero on a legacy transition retains the best known fence.</summary>
    internal sealed class LeopardCutterOrder
    {
        internal bool Known { get; private set; }
        internal bool Active { get; private set; }
        internal ulong TransitionTick { get; private set; }
        internal ulong LatestPoseTick { get; private set; }

        internal static ulong NextWireTick(long clock, ref ulong last)
        {
            ulong now = (ulong)System.Math.Max(0L, clock);
            // Every emitted phase and pose shares this counter on a given sender/hull.
            // Even a backward NetClock correction or two sends in one frame cannot
            // make a previous phase's pose look newer than a reliable launch.
            if (now <= last) now = last < long.MaxValue ? last + 1UL : (ulong)long.MaxValue;
            last = now;
            return now;
        }

        internal void Reset()
        {
            Known = Active = false;
            TransitionTick = LatestPoseTick = 0;
        }

        internal bool ApplyTransition(bool active, ulong tick)
        {
            if (tick > long.MaxValue) return false;
            // Reliable order, not a resynchronized clock, decides launch/hoist. Retain the
            // monotonic pose floor if the next reliable transition reports a lower tick.
            TransitionTick = System.Math.Max(tick, System.Math.Max(TransitionTick, LatestPoseTick));
            LatestPoseTick = TransitionTick;
            Known = true;
            Active = active;
            return true;
        }

        internal bool ApplySnapshot(bool active)
        {
            if (Known && Active == active) return false;
            return ApplyTransition(active, 0);
        }

        internal bool AcceptPose(ulong tick)
        {
            if (!Known || !Active || tick == 0 || tick > long.MaxValue || tick <= LatestPoseTick) return false;
            LatestPoseTick = tick;
            return true;
        }
    }
    // Reliable cut retained until native projection succeeds; promotion is not a new cut.
    internal sealed class LeopardCutterProjection
    {
        internal LeopardStateMsg Confirmed { get; private set; }
        internal bool Pending { get; private set; }

        internal void Confirm(LeopardStateMsg cut)
        {
            Confirmed = cut;
            Pending = true;
        }

        internal void BeginRetry() => Pending = true;
        internal bool Complete(bool projected)
        {
            Pending = !projected;
            return projected;
        }

        // Only a completed projection may be discarded on loss of authority or own snapshot.
        internal bool TryClear()
        {
            if (Pending) return false;
            Confirmed = null;
            return true;
        }
    }
}