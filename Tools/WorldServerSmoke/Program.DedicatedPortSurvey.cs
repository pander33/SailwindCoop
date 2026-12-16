using System;
using System.Collections.Generic;
using System.Text.Json;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedCanonicalPortSurvey()
    {
        const string Resource = "SailwindCoop.WorldServer.Data.port-berths.json";
        using (var stream = typeof(WorldPortCatalog).Assembly.GetManifestResourceStream(Resource))
        {
            Assert(stream != null, "canonical berth survey is not embedded in server assembly");
            using (var doc = JsonDocument.Parse(stream))
            {
                var byIndex = new Dictionary<int, PortCatalogEntry>();
                foreach (PortCatalogEntry port in WorldPortCatalog.Ports)
                {
                    Assert(byIndex.TryAdd(port.PortIndex, port), "duplicate canonical port index " + port.PortIndex);
                    Assert(port.Region >= 0 && port.Region <= 3 && !string.IsNullOrWhiteSpace(port.Name) &&
                           float.IsFinite(port.X) && float.IsFinite(port.Z), "invalid canonical port " + port.PortIndex);
                }

                JsonElement surveyed = doc.RootElement.GetProperty("ports");
                Assert(byIndex.Count == 32 && surveyed.GetArrayLength() == byIndex.Count,
                    "expected the same 32 canonical ports in catalog and berth resource");
                foreach (JsonElement entry in surveyed.EnumerateArray())
                {
                    int id = entry.GetProperty("portIndex").GetInt32();
                    Assert(byIndex.TryGetValue(id, out PortCatalogEntry port),
                        "survey port unknown or repeated: " + id);
                    JsonElement pos = entry.GetProperty("portPos");
                    Assert(string.Equals(port.Name, entry.GetProperty("name").GetString(), StringComparison.Ordinal) &&
                           port.Region == entry.GetProperty("region").GetInt32() && pos.GetArrayLength() == 2 &&
                           port.X == pos[0].GetSingle() && port.Z == pos[1].GetSingle(),
                        "catalog and survey disagree on canonical port " + id);
                    byIndex.Remove(id);
                }
                Assert(byIndex.Count == 0, "missing canonical port in berth survey");
            }
        }
    }
}
