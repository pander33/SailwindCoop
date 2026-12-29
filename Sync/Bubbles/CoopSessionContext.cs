using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal readonly struct LocalScopedVesselLease
    {
        internal readonly Guid Vessel;
        internal readonly ushort Boat;
        internal readonly uint Generation, Bubble, Epoch, Transfer;
        internal readonly long SampleTick;

        internal LocalScopedVesselLease(Guid vessel, ushort boat, uint generation, uint bubble, uint epoch, uint transfer)
            : this(vessel, boat, generation, bubble, epoch, transfer, -1) { }

        internal LocalScopedVesselLease(Guid vessel, ushort boat, uint generation, uint bubble, uint epoch, uint transfer,
            long sampleTick)
        {
            Vessel = vessel; Boat = boat; Generation = generation; Bubble = bubble; Epoch = epoch; Transfer = transfer;
            SampleTick = sampleTick;
        }

        internal bool SupersedesPaidShipyardSource(LocalScopedVesselLease previous, uint paidGeneration) =>
            Vessel != Guid.Empty && Vessel == previous.Vessel && Boat == previous.Boat &&
            Transfer != 0 && Transfer != previous.Transfer && paidGeneration > 1 && Generation >= paidGeneration;

        internal bool EqualsLease(LocalScopedVesselLease other) => Vessel == other.Vessel && Boat == other.Boat &&
            Generation == other.Generation && Bubble == other.Bubble && Epoch == other.Epoch &&
            Transfer == other.Transfer && SampleTick == other.SampleTick;
    }

    public sealed class CoopSessionContext : IAuthorityContext
    {
        private readonly HashSet<ushort> _simulatedBoats = new HashSet<ushort>();
        private readonly HashSet<ushort> _slavedBoats = new HashSet<ushort>();
        private readonly HashSet<ushort> _serverFencedBoats = new HashSet<ushort>();
        private readonly Dictionary<ushort, LocalScopedVesselLease> _activeScopedLeases = new Dictionary<ushort, LocalScopedVesselLease>();
        private bool _requiresScopedLeases;
        private readonly Dictionary<ushort, uint> _simulatedSinceEpoch = new Dictionary<ushort, uint>();

        private bool _hasBubbleAssignment;
        private bool _isDedicatedClient;
        private uint _activeBubbleId;
        private uint _activeBubbleEpoch;
        private uint _leaderNetId;
        private uint _localNetId;

        public bool IsDedicatedClient => _isDedicatedClient;

        // This is a client simulation context. The WorldServer owns durable state,
        // including when it runs in the same process.
        public bool IsWorldAuthority => false;

        public uint ActiveBubbleId => _activeBubbleId;

        public uint ActiveBubbleEpoch => _activeBubbleEpoch;

        public uint LeaderNetId => _leaderNetId;

        public uint LocalNetId => _localNetId;

        public bool HasBubbleAssignment => _hasBubbleAssignment;

        public bool IsBubbleLeader => _hasBubbleAssignment && _localNetId != 0u && _leaderNetId == _localNetId;

        public bool SimulatesBoat(ushort boatIndex)
        {
            return IsBubbleLeader && _simulatedBoats.Contains(boatIndex) && !IsScopedLeasePending(boatIndex);
        }

        public bool DrivesRemoteBoat(ushort boatIndex)
        {
            if (!_hasBubbleAssignment) return false;
            return _slavedBoats.Contains(boatIndex) || IsScopedLeasePending(boatIndex);
        }

        public bool SimulatesItem(uint itemId, ushort supportBoatIndex)
        {
            if (!_hasBubbleAssignment) return false;
            if (supportBoatIndex != ushort.MaxValue) return SimulatesBoat(supportBoatIndex);
            return IsBubbleLeader;
        }

        internal void ConfigureScopedLeases(bool required, ushort[] revoked)
        {
            _requiresScopedLeases = required;
            if (!required) _activeScopedLeases.Clear();
            if (revoked != null)
                foreach (ushort boat in revoked) _activeScopedLeases.Remove(boat);
        }

        internal bool TryGetActiveScopedLease(ushort boat, out LocalScopedVesselLease lease) =>
            _activeScopedLeases.TryGetValue(boat, out lease) &&
            IsBubbleLeader && _simulatedBoats.Contains(boat) &&
            lease.Bubble == _activeBubbleId && lease.Epoch == _activeBubbleEpoch;

        // The assignment may arrive before the native hull exists or before its lease is active.
        internal bool HasPendingScopedVessel()
        {
            if (!_requiresScopedLeases || !IsBubbleLeader) return false;
            foreach (ushort boat in _simulatedBoats)
                if (IsScopedLeasePending(boat)) return true;
            return false;
        }

        internal bool IsScopedLeasePending(ushort boat) => _requiresScopedLeases &&
            _simulatedBoats.Contains(boat) && !TryGetActiveScopedLease(boat, out _);

        internal void SetServerFencedBoats(ushort[] fencedBoats)
        {
            _serverFencedBoats.Clear();
            if (fencedBoats == null) return;
            for (int i = 0; i < fencedBoats.Length; i++)
            {
                if (fencedBoats[i] != 0 && fencedBoats[i] != ushort.MaxValue)
                    _serverFencedBoats.Add(fencedBoats[i]);
            }
        }

        internal void SetServerBoatFenced(ushort boat, bool fenced)
        {
            if (boat == 0 || boat == ushort.MaxValue) return;
            if (fenced) _serverFencedBoats.Add(boat);
            else _serverFencedBoats.Remove(boat);
        }

        internal bool IsServerBoatFenced(ushort boat)
        {
            if (boat == 0 || boat == ushort.MaxValue) return false;
            return _serverFencedBoats.Contains(boat) || IsScopedLeasePending(boat);
        }

        internal bool TryMatchPaidShipyardLease(LocalScopedVesselLease witness, uint successor, out bool installed)
        {
            installed = false;
            if (witness.Vessel == Guid.Empty || successor <= 1 ||
                (witness.Generation != successor - 1u && witness.Generation != successor) ||
                !TryGetActiveScopedLease(witness.Boat, out var current)) return false;

            var successorLease = new LocalScopedVesselLease(witness.Vessel, witness.Boat, successor,
                witness.Bubble, witness.Epoch, witness.Transfer, witness.SampleTick);
            installed = current.EqualsLease(successorLease);
            return installed || current.EqualsLease(witness);
        }

        internal bool TryAdvancePaidShipyardLease(ushort boat, Guid vessel, uint successor)
        {
            if (vessel == Guid.Empty || successor <= 1 || !TryGetActiveScopedLease(boat, out var witness) ||
                witness.Vessel != vessel || witness.Generation != successor - 1u) return false;
            _activeScopedLeases[boat] = new LocalScopedVesselLease(vessel, boat, successor,
                witness.Bubble, witness.Epoch, witness.Transfer, witness.SampleTick);
            return true;
        }

        internal void RecordActivatedScopedLease(LocalScopedVesselLease lease)
        {
            if (_requiresScopedLeases && IsBubbleLeader && _simulatedBoats.Contains(lease.Boat) &&
                lease.Bubble == _activeBubbleId && lease.Epoch == _activeBubbleEpoch)
                _activeScopedLeases[lease.Boat] = lease;
        }

        internal bool CanApplyVesselHandover(ushort boatIndex, uint snapshotEpoch)
        {
            return _hasBubbleAssignment && IsBubbleLeader &&
                   _simulatedSinceEpoch.TryGetValue(boatIndex, out uint since) &&
                   snapshotEpoch >= since && snapshotEpoch <= _activeBubbleEpoch;
        }

        public bool ApplyBubbleAssign(
            uint bubbleId,
            uint bubbleEpoch,
            uint leaderNetId,
            uint localNetId,
            ushort[] simulatedBoats,
            ushort[] slavedBoats,
            bool isDedicatedClient)
        {
            if (_hasBubbleAssignment && bubbleId == _activeBubbleId && bubbleEpoch < _activeBubbleEpoch)
                return false;

            if (bubbleId != _activeBubbleId || leaderNetId != _leaderNetId ||
                localNetId != _localNetId || localNetId != leaderNetId || simulatedBoats == null)
                _simulatedSinceEpoch.Clear();
            else
                foreach (ushort boat in _simulatedBoats)
                    if (Array.IndexOf(simulatedBoats, boat) < 0)
                        _simulatedSinceEpoch.Remove(boat);

            // A roster update is not a local grant. On any route/holder change
            // discard grants; on an unchanged route forget removed vessels.
            if (bubbleId != _activeBubbleId || bubbleEpoch != _activeBubbleEpoch ||
                leaderNetId != _leaderNetId || localNetId != _localNetId || simulatedBoats == null)
                _activeScopedLeases.Clear();
            else
                foreach (ushort boat in _simulatedBoats)
                    if (Array.IndexOf(simulatedBoats, boat) < 0) _activeScopedLeases.Remove(boat);

            _hasBubbleAssignment = true;
            _isDedicatedClient = isDedicatedClient;
            _activeBubbleId = bubbleId;
            _activeBubbleEpoch = bubbleEpoch;
            _leaderNetId = leaderNetId;
            _localNetId = localNetId;

            _simulatedBoats.Clear();
            if (simulatedBoats != null)
            {
                for (int i = 0; i < simulatedBoats.Length; i++)
                {
                    ushort boat = simulatedBoats[i];
                    _simulatedBoats.Add(boat);
                    if (!_simulatedSinceEpoch.ContainsKey(boat))
                        _simulatedSinceEpoch[boat] = bubbleEpoch;
                }
            }

            _slavedBoats.Clear();
            if (slavedBoats != null)
            {
                for (int i = 0; i < slavedBoats.Length; i++)
                    _slavedBoats.Add(slavedBoats[i]);
            }
            return true;
        }

        // A sale can arrive before the next bubble assignment. A replacement in
        // the same slot must not inherit the removed vessel's grant or staging.
        internal void RemoveVessel(ushort boat)
        {
            _simulatedBoats.Remove(boat);
            _slavedBoats.Remove(boat);
            _simulatedSinceEpoch.Remove(boat);
            _activeScopedLeases.Remove(boat);
            _serverFencedBoats.Remove(boat);
        }

        public void Reset()
        {
            _hasBubbleAssignment = false;
            _isDedicatedClient = false;
            _activeBubbleId = 0u;
            _activeBubbleEpoch = 0u;
            _leaderNetId = 0u;
            _localNetId = 0u;
            _simulatedBoats.Clear();
            _simulatedSinceEpoch.Clear();
            _slavedBoats.Clear();
            _serverFencedBoats.Clear();
            _activeScopedLeases.Clear();
            _requiresScopedLeases = false;
        }
    }
}
