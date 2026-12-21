using System;
using System.Diagnostics;

namespace SailwindCoop.WorldServer
{
    internal readonly struct EmbeddedOwnerTransportRetirement
    {
        internal readonly EmbeddedOwnerRoute Route;
        internal readonly uint Session;

        internal EmbeddedOwnerTransportRetirement(EmbeddedOwnerRoute route, uint session)
        {
            Route = route;
            Session = session;
        }
    }

    // One instance per server start generation, used only by its serialized
    // controller/transport pump. Routes are process-local references, not wire
    // credentials. A transport must independently prove which attempt it owns
    // before presenting a route to this lifecycle.
    internal sealed class EmbeddedOwnerAttemptLifetime
    {
        private readonly Guid _playerId;
        private readonly string _publicKey;
        private readonly Func<long> _clock;
        private readonly long _windowTicks;
        private EmbeddedOwnerRoute _route;
        private EmbeddedOwnerAdmission _admission;
        private long _startedAt;
        private long _lastObserved;
        private bool _expired;
        private uint _session;
        private bool _shutdown;

        internal EmbeddedOwnerAttemptLifetime(Guid playerId, string publicKey)
            : this(playerId, publicKey, Stopwatch.GetTimestamp, 45 * Stopwatch.Frequency)
        {
        }

        internal EmbeddedOwnerAttemptLifetime(Guid playerId, string publicKey, Func<long> clock, long windowTicks)
        {
            if (playerId == Guid.Empty) throw new ArgumentException("Expected a selected player.", nameof(playerId));
            if (publicKey == null || publicKey.Length != 64)
                throw new ArgumentException("Expected the selected player's public key.", nameof(publicKey));
            if (windowTicks <= 0) throw new ArgumentOutOfRangeException(nameof(windowTicks));
            _playerId = playerId;
            _publicKey = publicKey;
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _windowTicks = windowTicks;
        }

        internal bool IsOwnerPlaying => _admission?.IsOwnerPlaying == true;

        // Never replaces even an expired slot: the controller must collect its
        // exact session for teardown before it can create another attempt.
        internal bool TryBegin(out EmbeddedOwnerRoute route)
        {
            route = null;
            if (_shutdown || _admission != null) return false;
            long now = _clock();
            if (now < 0) return false;
            var fresh = new EmbeddedOwnerRoute();
            _admission = new EmbeddedOwnerAdmission(fresh, _playerId, _publicKey);
            _startedAt = _lastObserved = now;
            route = _route = fresh;
            return true;
        }

        internal bool CanAwaitTransport(EmbeddedOwnerRoute route) => _session == 0 && CanAdvance(route);

        internal bool MaintainsPendingRoute(EmbeddedOwnerRoute route, uint session) =>
            session != 0 && _session == session && CanAdvance(route);

#if EMBEDDED_OWNER_UNITY_QA
        // Observation cannot update the monotonic cutoff or retire an attempt.
        // The serialized transport remains the only lifetime writer.
        internal bool IsObservablePendingRoute(EmbeddedOwnerRoute route, uint session)
        {
            if (_expired || _admission == null || IsOwnerPlaying || session == 0 || _session != session ||
                !ReferenceEquals(_route, route)) return false;
            long now = _clock();
            return now >= _lastObserved && now - _startedAt < _windowTicks;
        }
#endif

        internal bool TryClaimTransport(EmbeddedOwnerRoute route, uint session)
        {
            if (!CanAdvance(route) || !_admission.TryClaimTransport(route, session)) return false;
            _session = session;
            return true;
        }

        internal bool TryAcceptVerifiedIdentity(EmbeddedOwnerRoute route, uint session, Guid playerId, string publicKey)
            => CanAdvance(route) && _admission.TryAcceptVerifiedIdentity(route, session, playerId, publicKey);

        internal bool TryAcceptModCheck(EmbeddedOwnerRoute route, uint session, Guid playerId, string publicKey)
            => CanAdvance(route) && _admission.TryAcceptModCheck(route, session, playerId, publicKey);

        internal bool TryAcceptPlaying(EmbeddedOwnerRoute route, uint session, Guid playerId, string publicKey)
            => CanAdvance(route) && _admission.TryAcceptPlaying(route, session, playerId, publicKey);

        internal bool TryExpire(out EmbeddedOwnerTransportRetirement retirement)
        {
            retirement = default;
            if (_admission == null || IsOwnerPlaying || !WindowElapsed()) return false;
            retirement = Clear();
            return true;
        }

        // Cancellation for one pending attempt. A stale UI or adapter callback
        // cannot cancel the replacement route or tear down a playing owner.
        internal bool TryCancel(EmbeddedOwnerRoute route, out EmbeddedOwnerTransportRetirement retirement)
        {
            retirement = default;
            if (_admission == null || IsOwnerPlaying || !ReferenceEquals(_route, route)) return false;
            retirement = Clear();
            return true;
        }

        // Use only upon actual transport disconnect. Session IDs can be reused
        // across generations; a matching ID alone must not release this slot.
        internal bool ObserveDisconnect(EmbeddedOwnerRoute route, uint session)
        {
            if (_admission == null || session == 0 || _session != session || !ReferenceEquals(_route, route))
                return false;
            Clear();
            return true;
        }

        // Only the owning controller calls this during server shutdown.
        internal EmbeddedOwnerTransportRetirement CloseGeneration()
        {
            _shutdown = true;
            return Clear();
        }

        private bool CanAdvance(EmbeddedOwnerRoute route)
            => _admission != null && !IsOwnerPlaying && ReferenceEquals(_route, route) && !WindowElapsed();

        private bool WindowElapsed()
        {
            if (_expired) return true;
            long now = _clock();
            _expired = now < _lastObserved || now - _startedAt >= _windowTicks;
            _lastObserved = now;
            return _expired;
        }

        private EmbeddedOwnerTransportRetirement Clear()
        {
            var retirement = new EmbeddedOwnerTransportRetirement(_route, _session);
            _session = 0;
            _admission?.Cancel();
            _admission = null;
            _route = null;
            _startedAt = _lastObserved = 0;
            _expired = false;
            return retirement;
        }
    }
}
