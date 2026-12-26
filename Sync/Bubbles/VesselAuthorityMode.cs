using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Mutually exclusive per-vessel authority/ownership state on a client.
    /// Replaces coarse bubble-level role flags for vessel-scoped subsystems.
    /// </summary>
    public enum VesselAuthorityMode : byte
    {
        Unmanaged = 0,
        HorizonIdle = 1,
        HorizonRemote = 2,
        Slaved = 3,
        Staging = 4,
        ActiveSimulated = 5,
    }

    public readonly struct VesselTransition
    {
        public readonly ushort BoatIndex;
        public readonly VesselAuthorityMode From;
        public readonly VesselAuthorityMode To;
        public readonly uint BubbleId;
        public readonly uint BubbleEpoch;
        public readonly uint LeaderNetId;
        public readonly bool LeaderChanged;
        public readonly bool HandoverPendingOnServer;

        public VesselTransition(
            ushort boatIndex,
            VesselAuthorityMode from,
            VesselAuthorityMode to,
            uint bubbleId,
            uint bubbleEpoch,
            uint leaderNetId,
            bool leaderChanged,
            bool handoverPendingOnServer)
        {
            BoatIndex = boatIndex;
            From = from;
            To = to;
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
            LeaderNetId = leaderNetId;
            LeaderChanged = leaderChanged;
            HandoverPendingOnServer = handoverPendingOnServer;
        }
    }

    public interface IVesselLifecycleObserver
    {
        void OnVesselTransition(in VesselTransition transition);
    }

    /// <summary>
    /// Bounded retry timer for per-vessel client resync requests after authority transitions.
    /// Avoids silent permanent stalls when an early one-shot resync is dropped during handover.
    /// </summary>
    public struct DomainResyncRetry
    {
        public const float DefaultIntervalSec = 0.75f;
        public const int DefaultMaxAttempts = 6;

        private bool _armed;
        private int _attempts;
        private float _cooldown;

        public bool IsArmed => _armed;
        public int Attempts => _attempts;

        public void Arm()
        {
            _armed = true;
            _attempts = 0;
            _cooldown = 0f;
        }

        public void MarkReceived()
        {
            _armed = false;
            _attempts = 0;
            _cooldown = 0f;
        }

        internal void ObserveSample(bool usable)
        {
            // A clamped response can itself be the result of a resync request.
            // Keep the existing cooldown and attempt budget until a usable pose arrives.
            if (usable) MarkReceived();
            else if (!_armed) Arm();
        }

        public void Reset()
        {
            _armed = false;
            _attempts = 0;
            _cooldown = 0f;
        }

        public bool ShouldSendNow(float dt, float intervalSec = DefaultIntervalSec, int maxAttempts = DefaultMaxAttempts)
        {
            if (!_armed || _attempts >= maxAttempts) return false;
            if (_attempts == 0)
            {
                _attempts = 1;
                _cooldown = intervalSec;
                return true;
            }
            if (dt > 0f) _cooldown -= dt;
            if (_cooldown > 0f) return false;
            _attempts++;
            _cooldown = intervalSec;
            return true;
        }
    }
}
