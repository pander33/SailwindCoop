using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    public sealed class CoopSessionContext : IAuthorityContext
    {
        private readonly Func<bool> _legacyIsHost;
        private readonly HashSet<ushort> _simulatedBoats = new HashSet<ushort>();
        private readonly HashSet<ushort> _slavedBoats = new HashSet<ushort>();

        private bool _hasBubbleAssignment;
        private bool _isDedicatedClient;
        private uint _activeBubbleId;
        private uint _activeBubbleEpoch;
        private uint _leaderNetId;
        private uint _localNetId;

        public CoopSessionContext() : this(() => false) { }

        public CoopSessionContext(Func<bool> legacyIsHost)
        {
            _legacyIsHost = legacyIsHost ?? (() => false);
        }

        public bool IsDedicatedClient => _isDedicatedClient;

        public bool IsWorldAuthority => !_isDedicatedClient && _legacyIsHost();

        public uint ActiveBubbleId => _activeBubbleId;

        public uint ActiveBubbleEpoch => _activeBubbleEpoch;

        public uint LeaderNetId => _leaderNetId;

        public uint LocalNetId => _localNetId;

        public bool HasBubbleAssignment => _hasBubbleAssignment;

        public bool IsBubbleLeader =>
            _hasBubbleAssignment
                ? (_localNetId != 0u && _leaderNetId == _localNetId)
                : _legacyIsHost();

        public bool SimulatesBoat(ushort boatIndex)
        {
            if (!_hasBubbleAssignment) return _legacyIsHost();
            return _simulatedBoats.Contains(boatIndex);
        }

        public bool DrivesRemoteBoat(ushort boatIndex)
        {
            if (!_hasBubbleAssignment) return !_legacyIsHost();
            return _slavedBoats.Contains(boatIndex);
        }

        public bool SimulatesItem(uint itemId, ushort supportBoatIndex)
        {
            if (!_hasBubbleAssignment) return _legacyIsHost();
            if (supportBoatIndex != ushort.MaxValue) return _simulatedBoats.Contains(supportBoatIndex);
            return IsBubbleLeader;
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
                    _simulatedBoats.Add(simulatedBoats[i]);
            }

            _slavedBoats.Clear();
            if (slavedBoats != null)
            {
                for (int i = 0; i < slavedBoats.Length; i++)
                    _slavedBoats.Add(slavedBoats[i]);
            }
            return true;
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
            _slavedBoats.Clear();
        }
    }
}
