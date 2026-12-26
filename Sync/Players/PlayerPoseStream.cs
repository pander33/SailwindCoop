using System;

namespace SailwindCoop.Sync
{
    // The send cadence can restart within a connection. Only a new session restarts numbering.
    internal struct PlayerPoseSender
    {
        private ulong _session;
        private uint _epoch, _sequence;
        private long _lastTick;
        private float _elapsed, _lastSentAt, _activeUntil;
        internal bool HasSent { get; private set; }

        internal void Suspend() => HasSent = false;

        internal bool CaptureDue(ulong session, uint epoch, float elapsed, float interval, out bool resetMotion)
        {
            if (session != _session)
            {
                this = default;
                _session = session;
            }
            resetMotion = !HasSent || epoch != _epoch;
            if (resetMotion)
            {
                _epoch = epoch;
                HasSent = false;
                _elapsed = 0;
                return true;
            }
            _elapsed += elapsed;
            if (_elapsed < interval) return false;
            _elapsed %= interval;
            return true;
        }

        internal bool TrySend(bool active, float now, long captureTick, out uint sequence, out long tick)
        {
            sequence = 0;
            tick = 0;
            if (!PlayerStreamPolicy.ShouldSendLocal(HasSent, active, now, _lastSentAt, ref _activeUntil))
                return false;

            // Re-evaluate the absolute clock every time. A negative step costs only the minimum
            // increment until the clock catches up. Never accumulate rounded frame intervals.
            tick = _lastTick = Math.Max(captureTick, _lastTick + 1);
            sequence = unchecked(++_sequence);
            _lastSentAt = now;
            HasSent = true;
            return true;
        }
    }

    internal static class PlayerPoseStream
    {
        internal static bool Newer(uint value, uint previous) => unchecked((int)(value - previous)) > 0;
    }
}
