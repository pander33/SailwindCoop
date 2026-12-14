using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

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

        public void RegisterVessel(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || vesselId == Guid.Empty)
                return;
            if (_vesselIdsByBoat.TryGetValue(boatIndex, out Guid prevId) && prevId != Guid.Empty && prevId != vesselId)
                _boatByVesselId.Remove(prevId);
            if (_boatByVesselId.TryGetValue(vesselId, out ushort prevBoat) && prevBoat != 0 && prevBoat != boatIndex)
                _vesselIdsByBoat.Remove(prevBoat);
            _vesselIdsByBoat[boatIndex] = vesselId;
            _boatByVesselId[vesselId] = boatIndex;
        }

        public void RemoveVessel(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex != 0 && _vesselIdsByBoat.TryGetValue(boatIndex, out Guid mappedId))
            {
                _vesselIdsByBoat.Remove(boatIndex);
                if (mappedId != Guid.Empty)
                    _boatByVesselId.Remove(mappedId);
            }
            if (vesselId != Guid.Empty && _boatByVesselId.TryGetValue(vesselId, out ushort mappedBoat))
            {
                _boatByVesselId.Remove(vesselId);
                if (mappedBoat != 0)
                    _vesselIdsByBoat.Remove(mappedBoat);
            }
        }

        public void SeedFromManifests(VesselManifestDto[] vessels)
        {
            if (vessels == null) return;
            for (int i = 0; i < vessels.Length; i++)
            {
                VesselManifestDto v = vessels[i];
                if (v != null && v.BoatIndex != 0 && v.VesselId != Guid.Empty)
                    RegisterVessel(v.BoatIndex, v.VesselId);
            }
        }

        public void SeedFromVessels(IList<VesselRecord> vessels)
        {
            if (vessels == null) return;
            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr != null && vr.BoatIndex != 0 && vr.VesselId != Guid.Empty)
                    RegisterVessel(vr.BoatIndex, vr.VesselId);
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
            if (fallbackBoatIndex != 0 && fallbackBoatIndex != BoatLocator.NoBoat)
                return fallbackBoatIndex;
            if (vesselId != Guid.Empty && _boatByVesselId.TryGetValue(vesselId, out ushort idx))
                return idx;
            return BoatLocator.NoBoat;
        }

        public void Clear()
        {
            _vesselIdsByBoat.Clear();
            _boatByVesselId.Clear();
        }
    }
}
