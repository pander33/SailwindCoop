using System.IO;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunKemyGateSmoke(string fixtureDll, string candidate = null)
    {
        Test("Kemy transport requires exact installed material and both ready adapters", () =>
        {
            for (int mask = 0; mask < 8; mask++)
                Assert(KemyPublishedContent.CanAdvertise((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0) == (mask == 7),
                    "Kemy optional-bit activation did not require all three conditions: " + mask);
            Assert(!KemyPublishedContent.MatchesSiblingBundle(null), "absent plugin path treated as released");
            var bits = new[] { 488, 496, 497, 498 }.Select(KemyPublishedContent.PrefabBit).ToArray();
            Assert(bits.All(b => b != 0) && bits.Distinct().Count() == 4 &&
                bits.Aggregate(0, (a, b) => a | b) == KemyPublishedContent.AllPrefabBits &&
                KemyPublishedContent.PrefabBit(451) == 0 && KemyPublishedContent.PrefabBit(55) == 0,
                "optional capability does not name exactly the four audited prefab roots");
        });
        if (candidate != null)
            Test("Kemy feature material is verified only at startup and both adapters require a bilateral bit", () =>
            {
                using var coOp = AssemblyDefinition.ReadAssembly(candidate);
                const string gate = "SailwindCoop.Sync.KemyFurnitureProtocol";
                const string shop = "SailwindCoop.Sync.KemyShopMeshPatch";
                var startup = KemyCalls(FindKemyMethod(coOp, gate, "Initialize")).ToArray();
                var bit = KemyCalls(FindKemyMethod(coOp, gate, "get_LocalFeature")).ToArray();
                var native = FindKemyMethod(coOp, gate, "HasLoadedNativeAssets");
                var shopCalls = KemyCalls(FindKemyMethod(coOp, shop, "TryInstall")).ToArray();
                Assert(KemyCalls(FindKemyMethod(coOp, "SailwindCoop.Runtime.CoopBehaviour", "Awake"))
                        .Count(m => m.DeclaringType.FullName == gate && m.Name == "Initialize") == 1 &&
                    startup.Count(m => m.Name == "IsReleasedBuild") == 1 &&
                    startup.Count(m => m.Name == "MatchesSiblingBundle") == 1 &&
                    startup.Count(m => m.Name == "HasLoadedNativeAssets") == 1 &&
                    HasKemyString(native, "MainAssetBundle") && HasKemyString(native, "LoadedPrefabs") &&
                    KemyCalls(native).Any(m => m.Name == "PrefabBit") &&
                    KemyCalls(native).Any(m => m.Name == "GetComponentInChildren") &&
                    bit.Count(m => m.Name == "get_Ready" &&
                        (m.DeclaringType.Name == "KemySinkCompat" || m.DeclaringType.Name == "KemyPortableBilgePump")) == 2 &&
                    bit.All(m => m.Name != "Initialize" && m.Name != "IsReleasedBuild" && m.Name != "MatchesSiblingBundle"),
                    "startup qualification not shared, or optional bit advertised prematurely");
                Assert(shopCalls.Count(m => m.DeclaringType.FullName == gate && m.Name == "get_Published180Assembly") == 1 &&
                    shopCalls.All(m => m.Name != "IsReleasedBuild"),
                    "shop patch unnecessarily reloads the publisher DLL");
                const string pump = "SailwindCoop.Sync.BilgePumpSync";
                Assert(KemyCalls(FindKemyMethod(coOp, pump, "RecordPortable")).Any(m => m.Name == "CanExchange") &&
                    KemyCalls(FindKemyMethod(coOp, pump, "SendPortable")).Any(m => m.Name == "get_LocalFeature") &&
                    KemyCalls(FindKemyMethod(coOp, pump, "PeerUsesFixedPumpMap")).Any(m => m.Name == "CanExchange") &&
                    KemyCalls(FindKemyMethod(coOp, pump, "ReceivePortable")).Any(m => m.Name == "HasReadyPeerFeature") &&
                    KemyCalls(FindKemyMethod(coOp, "SailwindCoop.Sync.ItemSync", "ApplyKemySink"))
                        .Any(m => m.Name == "HasReadyPeerFeature"),
                    "a negotiated packet path stopped checking the actual peer and local feature");

                const string sink = "SailwindCoop.Sync.KemySinkCompat";
                var setupSink = FindKemyMethod(coOp, sink, "Apply");
                var vendorGuard = FindKemyMethod(coOp, sink, "BeforeVendorClick");
                var guardCalls = KemyCalls(vendorGuard).ToArray();
                var pollCalls = KemyCalls(FindKemyMethod(coOp, sink, "BeforeKettlePoll")).ToArray();
                Assert(HasKemyString(setupSink, "BeforeVendorClick") && HasKemyString(setupSink, "BeforeKettlePoll") &&
                    KemyCalls(FindKemyMethod(coOp, sink, "TryPatch")).Count(m => m.Name == "HasPrefix") == 2 &&
                    guardCalls.Any(m => m.Name == "get_PlayingCoop") && guardCalls.Any(m => m.Name == "ResolveSink") &&
                    guardCalls.Any(m => m.Name == "FindHeld") &&
                    guardCalls.All(m => m.Name != "Process" && m.Name != "TryUseKemySink") &&
                    pollCalls.Any(m => m.Name == "GetHeldItem") &&
                    pollCalls.Any(m => m.Name == "GetComponent" && m is GenericInstanceMethod g &&
                        g.GenericArguments.Any(t => t.Name == "ShipItemKettle")),
                    "sink readiness no longer guards both native mutation bodies without submitting twice");
                foreach (var hook in new[] { "ItemOperationPatches.PreOperation", "ItemPatches.PreBottleItemClick", "VittlesCompat.BeforeBottleClick" })
                {
                    var path = hook.Split('.');
                    var patch = coOp.MainModule.GetType("SailwindCoop.Sync." + path[0]);
                    Assert(AllKemyTypes(patch).SelectMany(t => t.Methods)
                        .Where(m => m.HasBody && m.Name.Contains(path[1])).SelectMany(KemyCalls)
                        .Any(m => m.Name == "OwnsBottleClick"),
                        hook + " may submit a competing mutation for the exact sink pair");
                }
            });
        if (fixtureDll == null) return;
        Test("Kemy released DLL and sibling asset bytes qualify together; a missing bundle does not", () =>
        {
            using (var assembly = AssemblyDefinition.ReadAssembly(fixtureDll))
            {
                Assert(assembly.Name.Name == "KemyFurniture", "not the published Kemy fixture");
                var plugin = assembly.MainModule.GetType("KemyFurniture.FurniturePlugin");
                var bundle = plugin.Properties.Single(p => p.Name == "MainAssetBundle");
                var prefabs = plugin.Properties.Single(p => p.Name == "LoadedPrefabs");
                Assert(bundle.GetMethod.IsStatic && bundle.PropertyType.FullName == "UnityEngine.AssetBundle" &&
                    prefabs.GetMethod.IsStatic && prefabs.PropertyType.FullName == "UnityEngine.GameObject[]",
                    "the published native readiness property contract changed");
                Assert(KemyShopMeshContract.IsReleasedBuild(KemyShopMeshContract.ReleasedVersion,
                    assembly.MainModule.Mvid, fixtureDll), "loaded DLL is not the released build");
            }
            Assert(KemyPublishedContent.MatchesSiblingBundle(fixtureDll), "sibling bundle differs from the release");
            Assert(!KemyPublishedContent.MatchesSiblingBundle(Path.Combine(Path.GetDirectoryName(fixtureDll),
                "not-an-installed-plugin-folder", Path.GetFileName(fixtureDll))), "missing asset was treated as released");
        });
    }
}
