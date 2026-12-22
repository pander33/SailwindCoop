using System;
using System.Diagnostics;

namespace SailwindCoop.Runtime
{
    internal readonly struct EmbeddedOwnerReconnectBinding
    {
        public readonly object CandidateToken;
        public readonly string WorldId;
        public readonly ulong WorldEpoch;
        public readonly int BoundPort;
        public readonly Guid OwnerPlayerId;

        public EmbeddedOwnerReconnectBinding(object candidateToken, string worldId, ulong worldEpoch,
            int boundPort, Guid ownerPlayerId)
        {
            CandidateToken = candidateToken;
            WorldId = worldId ?? "";
            WorldEpoch = worldEpoch;
            BoundPort = boundPort;
            OwnerPlayerId = ownerPlayerId;
        }

        public bool IsValid =>
            CandidateToken != null &&
            !string.IsNullOrWhiteSpace(WorldId) &&
            WorldId.Trim().Length == WorldId.Length &&
            WorldEpoch != 0UL &&
            BoundPort > 0 && BoundPort <= ushort.MaxValue &&
            OwnerPlayerId != Guid.Empty;

        public bool Matches(EmbeddedOwnerReconnectBinding other) =>
            IsValid && other.IsValid &&
            ReferenceEquals(CandidateToken, other.CandidateToken) &&
            string.Equals(WorldId, other.WorldId, StringComparison.Ordinal) &&
            WorldEpoch == other.WorldEpoch &&
            BoundPort == other.BoundPort &&
            OwnerPlayerId == other.OwnerPlayerId;
    }

    internal enum EmbeddedOwnerReconnectPhase : byte
    {
        Idle = 0,
        Recovering = 1,
        StopRequested = 2,
    }

    /// <summary>
    /// Monotonic §4.1 state machine for Embedded Owner disconnect recovery:
    /// Running -> OwnerReconnecting -> Running (restoring prior lock/advertisement policy)
    /// or -> StopRequested (graceful SaveAndStop on deadline expiry or explicit cancel).
    /// Binds strictly to one running process instance; never accepts a stale address or new process.
    /// </summary>
    internal sealed class EmbeddedOwnerReconnectPolicy
    {
        internal const double DefaultGraceSeconds = 60.0;
        internal const double MinGraceSeconds = 1.0;
        internal const double MaxGraceSeconds = 300.0;

        private readonly object _sync = new object();
        private readonly Func<long> _clockTicks;
        private readonly long _frequency;

        private EmbeddedOwnerReconnectPhase _phase;
        private EmbeddedOwnerReconnectBinding _binding;
        private bool _wasLockedBeforeDisconnect;
        private bool _expiredPendingPoll;
        private long _startedTicks;
        private long _deadlineTicks;
        private long _retryAfter;
        private double _graceSeconds;

        public EmbeddedOwnerReconnectPolicy()
            : this(Stopwatch.GetTimestamp, Stopwatch.Frequency)
        {
        }

        internal EmbeddedOwnerReconnectPolicy(Func<long> clockTicks, long frequency)
        {
            _clockTicks = clockTicks ?? Stopwatch.GetTimestamp;
            _frequency = frequency > 0L ? frequency : Stopwatch.Frequency;
        }

        internal EmbeddedOwnerReconnectPhase Phase
        {
            get { lock (_sync) return _phase; }
        }

        internal bool CanRetry
        {
            get
            {
                lock (_sync)
                    return _phase == EmbeddedOwnerReconnectPhase.Recovering &&
                        !IsExpiredLocked(out long now) && now >= _retryAfter;
            }
        }

        internal void DelayRetry()
        {
            lock (_sync)
            {
                if (_phase == EmbeddedOwnerReconnectPhase.Recovering && !IsExpiredLocked(out long now))
                    _retryAfter = now <= long.MaxValue - _frequency ? now + _frequency : long.MaxValue;
            }
        }

        internal bool WasLockedBeforeDisconnect
        {
            get { lock (_sync) return _phase == EmbeddedOwnerReconnectPhase.Recovering && _wasLockedBeforeDisconnect; }
        }

        internal double RemainingSeconds
        {
            get
            {
                lock (_sync)
                {
                    if (_phase != EmbeddedOwnerReconnectPhase.Recovering || IsExpiredLocked(out long now))
                        return 0.0;
                    if (now >= _deadlineTicks)
                        return 0.0;
                    return (double)(_deadlineTicks - now) / _frequency;
                }
            }
        }

        internal bool BeginRecovery(EmbeddedOwnerReconnectBinding binding, bool wasLockedBeforeDisconnect,
            double graceSeconds = DefaultGraceSeconds)
        {
            if (!binding.IsValid || double.IsNaN(graceSeconds) || double.IsInfinity(graceSeconds))
                return false;
            double clamped = graceSeconds < MinGraceSeconds ? MinGraceSeconds
                : (graceSeconds > MaxGraceSeconds ? MaxGraceSeconds : graceSeconds);
            lock (_sync)
            {
                if (_phase != EmbeddedOwnerReconnectPhase.Idle)
                    return false;
                long now = _clockTicks();
                long spanTicks = ComputeSpanTicks(clamped, _frequency);
                _phase = EmbeddedOwnerReconnectPhase.Recovering;
                _binding = binding;
                _wasLockedBeforeDisconnect = wasLockedBeforeDisconnect;
                _expiredPendingPoll = false;
                _startedTicks = now;
                _graceSeconds = clamped;
                _deadlineTicks = now <= long.MaxValue - spanTicks ? now + spanTicks : long.MaxValue;
                return true;
            }
        }

        internal bool MatchesRecoveryTarget(EmbeddedOwnerReconnectBinding candidate)
            => MatchesRecoveryTarget(candidate, out _);

        internal bool MatchesRecoveryTarget(EmbeddedOwnerReconnectBinding candidate, out bool wasLockedBeforeDisconnect)
        {
            wasLockedBeforeDisconnect = false;
            lock (_sync)
            {
                if (_phase != EmbeddedOwnerReconnectPhase.Recovering || IsExpiredLocked(out _) ||
                    !_binding.Matches(candidate))
                    return false;
                wasLockedBeforeDisconnect = _wasLockedBeforeDisconnect;
                return true;
            }
        }

        internal bool ConfirmRecovered(EmbeddedOwnerReconnectBinding confirmed, out bool restoreLockedState)
        {
            restoreLockedState = false;
            lock (_sync)
            {
                if (_phase != EmbeddedOwnerReconnectPhase.Recovering || IsExpiredLocked(out _) ||
                    !_binding.Matches(confirmed))
                    return false;
                restoreLockedState = _wasLockedBeforeDisconnect;
                ResetLocked();
                return true;
            }
        }

        /// <summary>
        /// Returns true exactly once when the monotonic grace window expires and transitions
        /// from Recovering -> StopRequested so the caller initiates graceful SaveAndStop.
        /// </summary>
        internal bool PollExpired()
        {
            lock (_sync)
            {
                if (_phase != EmbeddedOwnerReconnectPhase.Recovering || !IsExpiredLocked(out _))
                    return false;
                _phase = EmbeddedOwnerReconnectPhase.StopRequested;
                _expiredPendingPoll = false;
                return true;
            }
        }

        internal bool CancelForStop()
        {
            lock (_sync)
            {
                if (_phase != EmbeddedOwnerReconnectPhase.Recovering)
                    return false;
                _phase = EmbeddedOwnerReconnectPhase.StopRequested;
                _expiredPendingPoll = false;
                return true;
            }
        }

        /// <summary>The exact world that a cancelled or expired reconnect still has to save and stop.</summary>
        internal bool TryReadStopTarget(out EmbeddedOwnerReconnectBinding target)
        {
            lock (_sync)
            {
                bool stop = _phase == EmbeddedOwnerReconnectPhase.StopRequested;
                target = stop ? _binding : default;
                return stop;
            }
        }

        internal void Reset()
        {
            lock (_sync) ResetLocked();
        }

        private bool IsExpiredLocked(out long now)
        {
            now = _clockTicks();
            if (_expiredPendingPoll)
                return true;
            if (now < _startedTicks)
            {
                // Clock stepped backward: re-anchor cleanly without falsely expiring or extending unboundedly.
                long spanTicks = ComputeSpanTicks(_graceSeconds, _frequency);
                _startedTicks = now;
                _deadlineTicks = now <= long.MaxValue - spanTicks ? now + spanTicks : long.MaxValue;
                return false;
            }
            if (now >= _deadlineTicks)
            {
                _expiredPendingPoll = true;
                return true;
            }
            return false;
        }

        private static long ComputeSpanTicks(double seconds, long frequency)
        {
            double raw = Math.Ceiling(seconds * frequency);
            if (double.IsNaN(raw) || double.IsInfinity(raw) || raw >= long.MaxValue)
                return long.MaxValue;
            long ticks = (long)raw;
            return ticks > 0L ? ticks : 1L;
        }

        private void ResetLocked()
        {
            _phase = EmbeddedOwnerReconnectPhase.Idle;
            _binding = default;
            _wasLockedBeforeDisconnect = false;
            _expiredPendingPoll = false;
            _startedTicks = 0L;
            _deadlineTicks = 0L;
            _retryAfter = 0L;
            _graceSeconds = 0.0;
        }
    }
}
