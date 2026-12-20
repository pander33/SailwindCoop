using System.IO;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunKemyGateSmoke(string fixtureDll)
    {
        Test("Kemy transport requires exact installed material and both ready adapters", () =>
        {
            for (int mask = 0; mask < 8; mask++)
                Assert(KemyPublishedContent.CanAdvertise((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0) == (mask == 7),
                    "Kemy optional-bit activation did not require all three conditions: " + mask);
            Assert(!KemyPublishedContent.MatchesSiblingBundle(null), "absent plugin path treated as released");
        });
        if (fixtureDll == null) return;
        Test("Kemy released DLL and sibling asset bytes qualify together; a missing bundle does not", () =>
        {
            using (var assembly = AssemblyDefinition.ReadAssembly(fixtureDll))
            {
                Assert(assembly.Name.Name == "KemyFurniture", "not the published Kemy fixture");
                Assert(KemyShopMeshContract.IsReleasedBuild(KemyShopMeshContract.ReleasedVersion,
                    assembly.MainModule.Mvid, fixtureDll), "loaded DLL is not the released build");
            }
            Assert(KemyPublishedContent.MatchesSiblingBundle(fixtureDll), "sibling bundle differs from the release");
            Assert(!KemyPublishedContent.MatchesSiblingBundle(Path.Combine(Path.GetDirectoryName(fixtureDll),
                "not-an-installed-plugin-folder", Path.GetFileName(fixtureDll))), "missing asset was treated as released");
        });
    }
}
