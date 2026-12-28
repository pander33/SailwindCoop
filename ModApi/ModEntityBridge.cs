using System;
using System.Collections.Generic;
using SailwindCoop.Sync;

namespace SailwindCoop.ModApi
{
    /// <summary>
    /// Maintains the bidirectional VesselId &lt;-&gt; BoatIndex mapping used by ModApi state scopes,
    /// vessel lifecycle notifications, and entity resolution.
    /// Callers synchronize access under ModApiRuntime's lock.
    /// </summary>
    internal sealed class ModEntityBridge
    {
        private readonly struct Vessel
        {
            public readonly Guid Id;
            public readonly int Prefab;
            public Vessel(Guid id, int prefab) { Id = id; Prefab = prefab; }
        }

        private readonly Dictionary<ushort, Vessel> _vessels = new Dictionary<ushort, Vessel>();
        private readonly Dictionary<Guid, ushort> _boatByVesselId = new Dictionary<Guid, ushort>();

        // Ignore in-flight state until an authoritative registration or session reset.
        private readonly HashSet<Guid> _retiredVessels = new HashSet<Guid>();
        public bool IsRetired(Guid id) => id != Guid.Empty && _retiredVessels.Contains(id);

        public void RegisterVessel(ushort boatIndex, Guid vesselId, bool retirePrevious = true, int prefabIndex = 0)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || vesselId == Guid.Empty)
                return;
            if (_vessels.TryGetValue(boatIndex, out var previous) && previous.Id != vesselId)
            {
                if (retirePrevious) _retiredVessels.Add(previous.Id);
                _boatByVesselId.Remove(previous.Id);
            }
            _retiredVessels.Remove(vesselId);
            if (_boatByVesselId.TryGetValue(vesselId, out ushort prevBoat) && prevBoat != 0 && prevBoat != boatIndex)
                _vessels.Remove(prevBoat);
            // A mod-state delta may introduce a GUID before the manifest, or follow it.
            // It cannot prove a hull type or erase one already confirmed for the same vessel.
            if (prefabIndex <= 0 && previous.Id == vesselId) prefabIndex = previous.Prefab;
            _vessels[boatIndex] = new Vessel(vesselId, prefabIndex);
            _boatByVesselId[vesselId] = boatIndex;
        }

        public void RemoveVessel(ushort boatIndex, Guid vesselId)
        {
            if (vesselId != Guid.Empty && (!_boatByVesselId.TryGetValue(vesselId, out ushort active) ||
                boatIndex == 0 || active == boatIndex))
                _retiredVessels.Add(vesselId);
            if (boatIndex != 0 && _vessels.TryGetValue(boatIndex, out var mapped) &&
                (vesselId == Guid.Empty || vesselId == mapped.Id))
            {
                _vessels.Remove(boatIndex);
                _boatByVesselId.Remove(mapped.Id);
            }
            if (vesselId != Guid.Empty && _boatByVesselId.TryGetValue(vesselId, out ushort mappedBoat) &&
                (boatIndex == 0 || boatIndex == mappedBoat))
            {
                _boatByVesselId.Remove(vesselId);
                if (mappedBoat != 0)
                    _vessels.Remove(mappedBoat);
            }
        }

        public bool TryResolveVesselId(ushort boatIndex, out Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat)
            {
                vesselId = Guid.Empty;
                return false;
            }
            if (_vessels.TryGetValue(boatIndex, out var mapped))
            {
                vesselId = mapped.Id;
                return true;
            }
            vesselId = new Guid(0x5341494Cu, boatIndex, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            return false;
        }

        internal ushort[] GetVesselBoatIndices(int prefabIndex)
        {
            List<ushort> indices = null;
            foreach (var pair in _vessels)
                if (pair.Value.Prefab > 0 && (prefabIndex == 0 || pair.Value.Prefab == prefabIndex))
                    (indices ??= new List<ushort>()).Add(pair.Key);
            if (indices == null) return Array.Empty<ushort>();
            indices.Sort();
            return indices.ToArray();
        }

        internal bool TryGetVesselInfo(ushort boatIndex, out Guid vesselId, out int prefabIndex, out bool isClone)
        {
            if (_vessels.TryGetValue(boatIndex, out var vessel) && vessel.Prefab > 0)
            {
                vesselId = vessel.Id;
                prefabIndex = vessel.Prefab;
                isClone = Net.BoatSlots.IsClone(boatIndex, prefabIndex);
                return true;
            }
            vesselId = Guid.Empty;
            prefabIndex = 0;
            isClone = false;
            return false;
        }

        public ushort ResolveBoatIndex(Guid vesselId, ushort fallbackBoatIndex)
        {
            if (vesselId != Guid.Empty && _boatByVesselId.TryGetValue(vesselId, out ushort idx))
                return idx;
            return fallbackBoatIndex == 0 ? BoatLocator.NoBoat : fallbackBoatIndex;
        }

        public void Clear()
        {
            _vessels.Clear();
            _boatByVesselId.Clear();
            _retiredVessels.Clear();
        }
    }
}
