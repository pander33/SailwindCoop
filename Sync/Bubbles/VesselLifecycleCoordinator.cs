using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Tracks per-vessel <see cref="VesselAuthorityMode"/> and dispatches ordered
    /// <see cref="IVesselLifecycleObserver"/> notifications on every vessel-level transition,
    /// including when an existing bubble leader gains a new vessel during a merge.
    /// </summary>
    public sealed class VesselLifecycleCoordinator
    {
        private readonly Dictionary<ushort, VesselAuthorityMode> _modes = new Dictionary<ushort, VesselAuthorityMode>();
        private readonly List<IVesselLifecycleObserver> _observers = new List<IVesselLifecycleObserver>();
        private readonly List<ushort> _scratchBoats = new List<ushort>();

        public uint ActiveBubbleId { get; private set; }
        public uint ActiveBubbleEpoch { get; private set; }
        public uint ActiveLeaderNetId { get; private set; }

        public VesselAuthorityMode GetMode(ushort boatIndex) =>
            _modes.TryGetValue(boatIndex, out var mode) ? mode : VesselAuthorityMode.Unmanaged;

        public void Register(IVesselLifecycleObserver observer)
        {
            if (observer == null || _observers.Contains(observer)) return;
            _observers.Add(observer);
        }

        public void ApplyAssignment(
            uint bubbleId,
            uint bubbleEpoch,
            uint leaderNetId,
            bool leaderChanged,
            CoopSessionContext authority,
            IEnumerable<ushort> additionalBoats = null)
        {
            if (authority == null) return;
            ActiveBubbleId = bubbleId;
            ActiveBubbleEpoch = bubbleEpoch;
            ActiveLeaderNetId = leaderNetId;

            _scratchBoats.Clear();
            foreach (var kv in _modes) _scratchBoats.Add(kv.Key);
            if (additionalBoats != null)
            {
                foreach (ushort b in additionalBoats)
                {
                    if (b != 0 && b != ushort.MaxValue && !_scratchBoats.Contains(b))
                        _scratchBoats.Add(b);
                }
            }
            _scratchBoats.Sort();

            for (int i = 0; i < _scratchBoats.Count; i++)
            {
                ushort boat = _scratchBoats[i];
                VesselAuthorityMode from = GetMode(boat);
                VesselAuthorityMode to = ResolveMode(boat, from, authority);
                bool fenced = authority.IsServerBoatFenced(boat);

                if (to == VesselAuthorityMode.Unmanaged) _modes.Remove(boat);
                else _modes[boat] = to;

                bool routeReload = leaderChanged && (to == VesselAuthorityMode.Slaved || to == VesselAuthorityMode.Staging);
                if (from != to || routeReload)
                {
                    Emit(new VesselTransition(
                        boat,
                        from,
                        to,
                        bubbleId,
                        bubbleEpoch,
                        leaderNetId,
                        leaderChanged,
                        fenced));
                }
            }
            _scratchBoats.Clear();
        }

        public void NotifyLeaseActivated(ushort boatIndex, uint bubbleId, uint bubbleEpoch, uint leaderNetId)
        {
            if (boatIndex == 0 || boatIndex == ushort.MaxValue) return;
            VesselAuthorityMode from = GetMode(boatIndex);
            _modes[boatIndex] = VesselAuthorityMode.ActiveSimulated;
            if (from != VesselAuthorityMode.ActiveSimulated)
            {
                Emit(new VesselTransition(
                    boatIndex,
                    from,
                    VesselAuthorityMode.ActiveSimulated,
                    bubbleId,
                    bubbleEpoch,
                    leaderNetId,
                    leaderChanged: false,
                    handoverPendingOnServer: false));
            }
        }

        public void NotifyFarStreamActive(ushort boatIndex)
        {
            if (boatIndex == 0 || boatIndex == ushort.MaxValue) return;
            VesselAuthorityMode from = GetMode(boatIndex);
            if (from == VesselAuthorityMode.Slaved ||
                from == VesselAuthorityMode.Staging ||
                from == VesselAuthorityMode.ActiveSimulated ||
                from == VesselAuthorityMode.HorizonRemote)
                return;

            _modes[boatIndex] = VesselAuthorityMode.HorizonRemote;
            Emit(new VesselTransition(
                boatIndex,
                from,
                VesselAuthorityMode.HorizonRemote,
                ActiveBubbleId,
                ActiveBubbleEpoch,
                ActiveLeaderNetId,
                leaderChanged: false,
                handoverPendingOnServer: false));
        }

        public void NotifyFarStreamIdle(ushort boatIndex)
        {
            if (boatIndex == 0 || boatIndex == ushort.MaxValue) return;
            VesselAuthorityMode from = GetMode(boatIndex);
            if (from != VesselAuthorityMode.HorizonRemote) return;

            _modes[boatIndex] = VesselAuthorityMode.HorizonIdle;
            Emit(new VesselTransition(
                boatIndex,
                from,
                VesselAuthorityMode.HorizonIdle,
                ActiveBubbleId,
                ActiveBubbleEpoch,
                ActiveLeaderNetId,
                leaderChanged: false,
                handoverPendingOnServer: false));
        }

        public void NotifyVesselRemoved(ushort boatIndex)
        {
            if (!_modes.TryGetValue(boatIndex, out var from)) return;
            _modes.Remove(boatIndex);
            if (from != VesselAuthorityMode.Unmanaged)
            {
                Emit(new VesselTransition(
                    boatIndex,
                    from,
                    VesselAuthorityMode.Unmanaged,
                    ActiveBubbleId,
                    ActiveBubbleEpoch,
                    ActiveLeaderNetId,
                    leaderChanged: false,
                    handoverPendingOnServer: false));
            }
        }

        public void Clear()
        {
            if (_modes.Count > 0)
            {
                _scratchBoats.Clear();
                foreach (var kv in _modes) _scratchBoats.Add(kv.Key);
                _scratchBoats.Sort();
                for (int i = 0; i < _scratchBoats.Count; i++)
                {
                    ushort boat = _scratchBoats[i];
                    VesselAuthorityMode from = _modes[boat];
                    _modes.Remove(boat);
                    if (from != VesselAuthorityMode.Unmanaged)
                    {
                        Emit(new VesselTransition(
                            boat,
                            from,
                            VesselAuthorityMode.Unmanaged,
                            0u,
                            0u,
                            0u,
                            leaderChanged: true,
                            handoverPendingOnServer: false));
                    }
                }
                _scratchBoats.Clear();
            }
            ActiveBubbleId = 0u;
            ActiveBubbleEpoch = 0u;
            ActiveLeaderNetId = 0u;
        }

        private static VesselAuthorityMode ResolveMode(
            ushort boat,
            VesselAuthorityMode previous,
            CoopSessionContext authority)
        {
            if (authority.SimulatesBoat(boat)) return VesselAuthorityMode.ActiveSimulated;
            if (authority.IsScopedLeasePending(boat)) return VesselAuthorityMode.Staging;
            if (authority.DrivesRemoteBoat(boat)) return VesselAuthorityMode.Slaved;
            if (previous == VesselAuthorityMode.HorizonRemote) return VesselAuthorityMode.HorizonRemote;
            if (previous != VesselAuthorityMode.Unmanaged) return VesselAuthorityMode.HorizonIdle;
            return VesselAuthorityMode.Unmanaged;
        }

        private void Emit(in VesselTransition tr)
        {
            for (int i = 0; i < _observers.Count; i++)
                _observers[i].OnVesselTransition(in tr);
        }
    }
}
