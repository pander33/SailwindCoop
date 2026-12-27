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
        private readonly Dictionary<ushort, Guid> _vesselIdsByBoat = new Dictionary<ushort, Guid>();
        private readonly Dictionary<Guid, ushort> _boatByVesselId = new Dictionary<Guid, ushort>();

        // Ignore in-flight state until an authoritative registration or session reset.
        private readonly HashSet<Guid> _retiredVessels = new HashSet<Guid>();
        public bool IsRetired(Guid id) => id != Guid.Empty && _retiredVessels.Contains(id);

        public void RegisterVessel(ushort boatIndex, Guid vesselId, bool retirePrevious = true)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || vesselId == Guid.Empty)
                return;
            if (_vesselIdsByBoat.TryGetValue(boatIndex, out Guid prevId) && prevId != Guid.Empty && prevId != vesselId)
            {
                if (retirePrevious) _retiredVessels.Add(prevId);
                _boatByVesselId.Remove(prevId);
            }
            _retiredVessels.Remove(vesselId);
            if (_boatByVesselId.TryGetValue(vesselId, out ushort prevBoat) && prevBoat != 0 && prevBoat != boatIndex)
                _vesselIdsByBoat.Remove(prevBoat);
            _vesselIdsByBoat[boatIndex] = vesselId;
            _boatByVesselId[vesselId] = boatIndex;
        }

        public void RemoveVessel(ushort boatIndex, Guid vesselId)
        {
            if (vesselId != Guid.Empty && (!_boatByVesselId.TryGetValue(vesselId, out ushort active) ||
                boatIndex == 0 || active == boatIndex))
                _retiredVessels.Add(vesselId);
            if (boatIndex != 0 && _vesselIdsByBoat.TryGetValue(boatIndex, out Guid mappedId) &&
                (vesselId == Guid.Empty || vesselId == mappedId))
            {
                _vesselIdsByBoat.Remove(boatIndex);
                if (mappedId != Guid.Empty)
                    _boatByVesselId.Remove(mappedId);
            }
            if (vesselId != Guid.Empty && _boatByVesselId.TryGetValue(vesselId, out ushort mappedBoat) &&
                (boatIndex == 0 || boatIndex == mappedBoat))
            {
                _boatByVesselId.Remove(vesselId);
                if (mappedBoat != 0)
                    _vesselIdsByBoat.Remove(mappedBoat);
            }
        }

        public bool TryResolveVesselId(ushort boatIndex, out Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat)
            {
                vesselId = Guid.Empty;
                return false;
            }
            if (_vesselIdsByBoat.TryGetValue(boatIndex, out vesselId) && vesselId != Guid.Empty)
                return true;
            vesselId = new Guid(0x5341494Cu, boatIndex, 0, 0, 0, 0, 0, 0, 0, 0, 1);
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
            _vesselIdsByBoat.Clear();
            _boatByVesselId.Clear();
            _retiredVessels.Clear();
        }
    }
}
