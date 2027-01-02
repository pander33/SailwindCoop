using System;

namespace SailwindCoop.Sync
{
    // Native Anchor alternates (load, gate) with (0, gate) when consecutive joint forces are
    // exactly equal. A fixed-phase 18 Hz snapshot can otherwise take only one side indefinitely.
    // No invented forces, no winch or rope-length logic: choose an actual native pair.
    internal struct AnchorLoadWindow
    {
        private struct Reading
        {
            internal readonly float Load;
            internal readonly bool CanPull;
            internal Reading(float load, bool canPull)
            {
                Load = float.IsNaN(load) || float.IsInfinity(load) ? 0f : load;
                CanPull = canPull;
            }
            internal bool Same(Reading other) => Load == other.Load && CanPull == other.CanPull;
        }

        private Reading _thirdLast, _secondLast, _last;
        private int _count;
        private bool _advanced;

        // Called before the next native fixed step; its predecessor is already complete.
        internal void Observe(float resistance, bool canPull)
        {
            _thirdLast = _secondLast; _secondLast = _last; _last = new Reading(resistance, canPull);
            if (_count < 3) _count++;
            _advanced = true;
        }

        internal float Snapshot(float native, bool nativePull, float published, bool periodic, out bool canPull)
        {
            var current = new Reading(native, nativePull);
            // Require A-B-A-B (including both gates), never prolong a single peak or two zeroes.
            // Replies and solo/local controllers always see the current native state.
            if (periodic)
            {
                if (_advanced && _count == 3 && published == current.Load &&
                    (_last.Load == 0f) != (current.Load == 0f) &&
                    _thirdLast.Same(_last) && _secondLast.Same(current))
                    current = _last;
                _advanced = false;
            }
            canPull = current.CanPull;
            return current.Load;
        }

        // Compare to the last published value, so slow drifts accumulate. Never suppress
        // an explicit zero transition, even at very small loads.
        internal static bool LoadChanged(float a, float b)
            => (a == 0f) != (b == 0f) || Math.Abs(a - b) > 0.0001f;
    }
}
