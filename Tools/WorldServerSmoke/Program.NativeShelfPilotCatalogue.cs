using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVanillaShelfPilotCatalogue()
    {
        var specs = new[]
        {
            (site: (ushort)355, port: 2, prefab: 80, currency: 0, cost: 26),
            (site: (ushort)1082, port: 15, prefab: 82, currency: 2, cost: 60),
            (site: (ushort)1107, port: 15, prefab: 82, currency: 2, cost: 60),
            (site: (ushort)1482, port: 6, prefab: 80, currency: 0, cost: 26),
            (site: (ushort)1589, port: 18, prefab: 82, currency: 2, cost: 60),
            (site: (ushort)1754, port: 21, prefab: 82, currency: 2, cost: 60)
        };
        Assert(specs.Select(s => s.site).SequenceEqual(
            Enumerable.Range(1, 2660).Select(n => (ushort)n).Where(VanillaShelfSites.IsNativeCheckoutSite)),
            "pilot contains exactly the verified shelf slots");
        foreach (var spec in specs)
        {
            Assert(WorldServerHost.TryShelfPilotSpec(spec.site, out var port, out var prefab, out var currency,
                out var rotation, out var scene) && port == spec.port && prefab == spec.prefab && currency == spec.currency &&
                !string.IsNullOrEmpty(scene), $"pilot {spec.site} maps to the native item and region");
            Assert(VanillaShelfSites.TryGet(spec.site, out var geometryPrefab, out var anchor) && geometryPrefab == prefab &&
                WorldPortCatalog.FindNearestPort(anchor, out var nearest, out _) && nearest.PortIndex == port &&
                NativeShelfOffer.ValidPose(anchor, rotation),
                $"pilot {spec.site} matches the resource, port and world pose");
            Assert(NativeShelfVanillaPrice104.TryPrice(120, 1f, 0, currency == 0 ? .22f : .5f, out var price) &&
                price == spec.cost, $"pilot {spec.site} projects the pinned vanilla no-reputation retail");
        }
    }
}
