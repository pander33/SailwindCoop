namespace SailwindCoop.WorldServer
{
    // Vanilla Mission.DeliverGood uses the origin/destination Port.region fields
    // as reputation and currency indices. The navigation/market catalog is not
    // a source of truth for those fields at the Lagoon ports.
    internal static class PreparedMissionPorts
    {
        internal static ulong BuildAllowedMask(PortCatalogService ports)
        {
            ulong mask = 0;
            foreach (var port in WorldPortCatalog.Ports)
                if (TryResolve(ports, port.PortIndex, surveyedVanilla: true, out _))
                    mask |= SailwindCoop.Net.MissionPortPolicy.PortBit(port.PortIndex);
            return mask;
        }

        internal static bool TryResolve(PortCatalogService ports, int portIndex, bool surveyedVanilla, out PortCatalogEntry endpoint)
        {
            endpoint = default;
            if (ports.HasPortOverride(portIndex) || !WorldPortCatalog.TryGetPort(portIndex, out var port) ||
                port.Region < 0 || port.Region >= 4) return false;

            // Surveyed native level24 schemas (1.0.2, 1.0.3, 1.0.4 and 1.0.5): Kicia Bay,
            // Fire Fish Town, On'na and Sen'na use Emerald (1), not catalog region 3.
            if (portIndex >= 22 && portIndex <= 25)
            {
                if (!surveyedVanilla) return false;
                port = new PortCatalogEntry(port.PortIndex, port.Name, 1, port.IsShipyardHub, port.X, port.Z);
            }
            endpoint = port;
            return true;
        }
    }
}
