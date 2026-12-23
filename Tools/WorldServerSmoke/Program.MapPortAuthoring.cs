using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestMapAuthorPortCatalog(string temp)
    {
        // Use the ordinary directory constructor as an independent consumer of the same bytes
        // used by the offline checker, including real free-berth selection and a price/ownership-free world.
        string mapDir = Path.Combine(temp, "port-authoring");
        Directory.CreateDirectory(mapDir);
        const string data = "{\"ports\":[" +
            "{\"portIndex\":200,\"name\":\"New Harbour\",\"portPos\":[5005,-4005],\"berths\":[{\"boatPos\":[5000,0,-4000],\"firstBollard\":\"new bow\"}]}," +
            "{\"portIndex\":0,\"portPos\":[1200,1100],\"berths\":[{\"pos\":[1201,0,1102],\"bollardA\":\"moved bow\"}]}]}";
        string path = Path.Combine(mapDir, "port-berths.override.json");
        File.WriteAllText(path, data);
        byte[] image = File.ReadAllBytes(path);
        var directory = new PortCatalogService(mapDir);
        var offline = new PortCatalogService();
        offline.ApplyWorldOverrideImage(image);
        var emptyWorld = new WorldDatabase();
        Assert(directory.OverrideDigestHex == offline.OverrideDigestHex && directory.OverrideDigestHex.Length == 64,
            "both actual loaders describe the exact operator file");
        foreach (var catalog in new[] {directory, offline})
        {
            Assert(catalog.TryGetPort(200, out var port) && port.Name == "New Harbour" && port.X == 5005f && port.Z == -4005f &&
                catalog.GetBerthsForPort(200).Count == 1 &&
                VesselSpawnService.TryFindFreePierBerth(emptyWorld, 200, out var berth, portCatalog: catalog) &&
                berth.FirstBollard == "new bow" && berth.BoatPos.x == 5000 && berth.BoatPos.z == -4000, "new port resolves its own actual berth");
            var original = VesselSpawnService.GetSurveyedBerths(0);
            Assert(original.Length != 0 && catalog.TryGetPort(0, out var moved) && moved.X == 1200 && moved.Z == 1100 &&
                catalog.GetBerthsForPort(0).Count == original.Length + 1 &&
                VesselSpawnService.TryFindFreePierBerth(emptyWorld, 0, out var retained, portCatalog: catalog) &&
                retained.BoatPos == original[0].Pos && retained.FirstBollard != "moved bow", "moving a vanilla center does not displace its first native berth");
        }
        Assert(Directory.GetFileSystemEntries(mapDir).Length == 1 && image.SequenceEqual(File.ReadAllBytes(path)),
            "no world data was created or the operator file changed");
    }
}
