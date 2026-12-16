namespace SailwindCoop.WorldServer
{
    // Vanilla Mission.DeliverGood uses the origin/destination Port.region fields
    // as reputation and currency indices. The navigation/market catalog is not
    // a source of truth for those fields at the Lagoon ports.
    internal static class PreparedMissionPorts
    {
        internal static bool TryResolve(PortCatalogService ports, int portIndex, bool vanilla102, out PortCatalogEntry endpoint)
        {
            endpoint = default;
            if (ports.HasPortOverride(portIndex) || !WorldPortCatalog.TryGetPort(portIndex, out var port) ||
                port.Region < 0 || port.Region >= 4) return false;

            // Sailwind 1.0.2 level24 native Port components: Kicia Bay, Fire Fish
            // Town, On'na and Sen'na use Emerald (1), not catalog region 3.
            if (portIndex >= 22 && portIndex <= 25)
            {
                if (!vanilla102) return false;
                port = new PortCatalogEntry(port.PortIndex, port.Name, 1, port.IsShipyardHub, port.X, port.Z);
            }
            endpoint = port;
            return true;
        }
    }
}
