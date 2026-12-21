using System;

namespace SailwindCoop.WorldServer
{
    // Pure monotonic scheduler shared by the standalone and Unity hosts.
    // Tick indices are rational (timestamp * rate / frequency); there is no
    // integer-millisecond step or cumulative fractional rounding error.
    internal struct FixedTickCadence
    {
        private readonly long _frequency;
        private readonly int _rate;
        private long _origin;
        private long _lastSample;
        private long _nextStep;

        internal FixedTickCadence(long frequency, int ticksPerSecond, long now, bool immediate)
        {
            // Stopwatch frequencies fit this range on all supported runtimes. The
            // bounds also keep the quotient/remainder calculation in long range.
            if (frequency < 1000 || frequency > long.MaxValue / 60)
                throw new ArgumentOutOfRangeException(nameof(frequency));
            _frequency = frequency;
            _rate = Math.Max(1, Math.Min(60, ticksPerSecond));
            _origin = _lastSample = now;
            _nextStep = immediate ? 0 : 1;
        }

        internal double PeriodMs => 1000.0 / _rate;

        private long StepAt(long now)
        {
            long elapsed = now - _origin;
            return elapsed / _frequency * _rate + elapsed % _frequency * _rate / _frequency;
        }

        internal bool IsDue(long now) => StepAt(now) >= _nextStep;

        internal double LatenessMs(long now) => Math.Max(0, -MsToDeadline(now));

        // Bound each sleep to 1–2 ms so socket/control polling keeps its old cadence.
        internal int WaitMilliseconds(long now) => (int)Math.Max(1, Math.Min(2, MsToDeadline(now)));

        private double MsToDeadline(long now) =>
            _nextStep * PeriodMs - (now - _origin) * (1000.0 / _frequency);

        // Dedicated already completed one tick. If another was due while running
        // it, keep the existing overload policy: discard debt and wait a full step.
        internal bool CompleteDedicatedTick(long now)
        {
            _nextStep++;
            if (!IsDue(now)) return false;
            _origin = now;
            _nextStep = 1;
            return true;
        }

        // Embedded may catch up at most five steps per rendered frame. Dropping
        // old whole steps still preserves the remaining sub-step phase.
        internal int TakeEmbeddedTicks(long now) => TakeEmbeddedTicks(now, out _);

        internal int TakeEmbeddedTicks(long now, out int droppedSteps)
        {
            droppedSteps = 0;
            if (now < _lastSample)
            {
                _origin = now;
                _nextStep = 0;
            }
            _lastSample = now;
            long lastDueStep = StepAt(now);
            if (lastDueStep < _nextStep) return 0;
            long dueCount = lastDueStep - _nextStep + 1;
            int steps = (int)Math.Min(5L, dueCount);
            if (dueCount > 5L)
                droppedSteps = (int)Math.Min(int.MaxValue, dueCount - 5L);
            _nextStep = lastDueStep + 1;
            return steps;
        }
    }
}
