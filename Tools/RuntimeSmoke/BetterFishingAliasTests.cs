using System;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.Sync;

internal static class BetterFishingAliasTests
{
    private const string SaveType = "Assembly-CSharp:SaveablePrefab";
    private const string CrateType = "Assembly-CSharp:ShipItemCrate";
    private const string HookType = "Assembly-CSharp:ShipItemFishingHook";
    private const string NailsType = "BetterFishing:BetterFishing.ShipItemSealingNails";

    private sealed class Tool
    {
        internal readonly int Slot, Wood, Vertices, SubMeshes;
        internal readonly string Name, ItemType, Registration, BundleMesh, RuntimeMesh, BundleHash, RuntimeHash;
        internal readonly bool Label;
        internal Tool(int slot, string name, string itemType, string registration, int wood, bool label,
            string bundleMesh, string runtimeMesh, string bundleHash, string runtimeHash, int vertices, int subMeshes = 1)
        {
            Slot = slot; Name = name; ItemType = itemType; Registration = registration; Wood = wood; Label = label;
            BundleMesh = bundleMesh; RuntimeMesh = runtimeMesh; BundleHash = bundleHash; RuntimeHash = runtimeHash;
            Vertices = vertices; SubMeshes = subMeshes;
        }

        internal JoinWorldManifest.PrefabIdentity Fingerprint(HashAlgorithm hash, bool bundle, string itemType = null,
            string saveType = SaveType, string cargoType = "", int? slot = null, int category = 3, int? wood = null,
            string[] meshes = null)
        {
            string mesh = bundle ? BundleMesh : RuntimeMesh;
            meshes = meshes ?? (Label ? new[] { "Quad", mesh } : new[] { mesh });
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Name);
                writer.Write(itemType ?? ItemType);
                writer.Write(saveType);
                writer.Write(cargoType);
                writer.Write(slot ?? Slot);
                writer.Write(category);
                writer.Write(wood ?? Wood);
                writer.Write(meshes.Length);
                foreach (string value in meshes) writer.Write(value);
                writer.Flush();
                var digest = hash.ComputeHash(stream.ToArray());
                Array.Resize(ref digest, JoinWorldManifest.PrefabHashBytes);
                return new JoinWorldManifest.PrefabIdentity(Name, digest);
            }
        }
    }

    // Stock 1.7.2 registration, component metadata and original binary hashes. The first
    // four pairs' prefixes were independently observed in the two failing Classic peers.
    private static readonly Tool[] Tools =
    {
        new Tool(800, "empty crate", CrateType, "EmptyCrate", 6, false, "big_crate", "empty crate",
            "6764AA57FE4186655A33775EB3839434", "439328FB17F9F17A483EDAAFBDFDD44C", 1096, 2),
        new Tool(802, "sealing nails", NailsType, "SealingNails", 2, true, "crate_tobacco", "sealing nails",
            "C78C5CE6A9A9060CB5DEFFB67CFCB41C", "20074ED4E95257AB66AE3FBCA6A240AD", 816),
        new Tool(803, "spoon lure", HookType, "SpoonLure", 0, false, "flashy_spoon", "spoon lure",
            "32DF2334F67C43BCC611904E1A0BB798", "7E36D66D140401E7F842F8C89A74DD2C", 10892),
        new Tool(804, "swimbait lure", HookType, "SwimbaitLure", 0, false, "input", "swimbait lure",
            "9C1E3525802AEBC53644BDF4610E5FE1", "EB3D6A14B858404CC9000F4A4C285D1A", 89257),
        new Tool(805, "topwater lure", HookType, "TopwaterLure", 0, false, "lure2", "topwater lure",
            "60BFECF6B82C8FC172B60E7874F5283B", "4E60673414309F4348E25BF9DDBD80C7", 75650),
        new Tool(806, "crate of spoon lures", CrateType, "CrateSpoonLures", 2, true, "crate_tobacco", "sealing nails",
            "0783739D4A680DF634995BA421B30C0A", "5E7DADB2A86652116939BDE87A4F50AF", 816),
        new Tool(807, "crate of swimbait lures", CrateType, "CrateSwimbaitLures", 2, true, "crate_tobacco", "sealing nails",
            "5222DEAE0E4024F40DA83B5FBE7733B6", "7C44A99CAF9C9A08F4569909832A47A6", 816),
        new Tool(808, "crate of topwater lures", CrateType, "CrateTopwaterLures", 2, true, "crate_tobacco", "sealing nails",
            "EBF78942B7176340E7EC87B678AE8F7E", "56508B68AAE9E303422E07D7A6721907", 816),
    };

    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Better Fishing 1.7.2 accepts all eight exact mesh aliases in either Classic join direction", () =>
        {
            using (var hash = SHA256.Create())
            {
                var bundleWire = new JoinWorldManifest();
                var runtimeWire = new JoinWorldManifest();
                foreach (var tool in Tools)
                {
                    var bundle = tool.Fingerprint(hash, true);
                    var runtime = tool.Fingerprint(hash, false);
                    assert(Hex(bundle.Hash) == tool.BundleHash && Hex(runtime.Hash) == tool.RuntimeHash,
                        "the original on-wire hash changed for " + tool.Slot);
                    bundleWire.Prefabs.Add(tool.Slot, bundle);
                    runtimeWire.Prefabs.Add(tool.Slot, runtime);
                }
                var bundleHost = JoinWorldManifest.Decode(bundleWire.Encode());
                var runtimeHost = JoinWorldManifest.Decode(runtimeWire.Encode());
                foreach (var tool in Tools)
                {
                    var bundle = bundleHost.Prefabs[tool.Slot];
                    var runtime = runtimeHost.Prefabs[tool.Slot];
                    assert(bundleHost.ItemProblem(tool.Slot, runtime) != null &&
                        runtimeHost.ItemProblem(tool.Slot, bundle) != null,
                        "fixture did not reproduce the original false mismatch for " + tool.Slot);
                    assert(BetterFishingPrefabAliases.MatchesOtherMeshNames(tool.Slot, runtime, bundle,
                               out string fromBundle) && fromBundle == tool.Registration &&
                           BetterFishingPrefabAliases.MatchesOtherMeshNames(tool.Slot, bundle, runtime,
                               out string fromRuntime) && fromRuntime == tool.Registration,
                        "the exact alias or registered prefab identity failed for " + tool.Slot);
                    assert(bundleHost.ItemProblem(tool.Slot, bundle) == null &&
                        runtimeHost.ItemProblem(tool.Slot, runtime) == null,
                        "ordinary same-hash comparison no longer works for " + tool.Slot);
                }
            }
        });

        test("Better Fishing aliases do not match unrecognized meshes, vanilla or changed legacy fields", () =>
        {
            var nails = Tools[1];
            using (var hash = SHA256.Create())
            {
                var guest = nails.Fingerprint(hash, true);
                var host = nails.Fingerprint(hash, false);
                var conflicts = new Func<bool, JoinWorldManifest.PrefabIdentity>[]
                {
                    variant => nails.Fingerprint(hash, variant, itemType: CrateType),
                    variant => nails.Fingerprint(hash, variant, saveType: "SomeMod:OtherSaveable"),
                    variant => nails.Fingerprint(hash, variant, cargoType: "Assembly-CSharp:Good"),
                    variant => nails.Fingerprint(hash, variant, category: 5),
                    variant => nails.Fingerprint(hash, variant, wood: 3),
                    variant => nails.Fingerprint(hash, variant, slot: 808),
                };
                foreach (var conflict in conflicts)
                    assert(!BetterFishingPrefabAliases.MatchesOtherMeshNames(802, guest, conflict(false), out _) &&
                        !BetterFishingPrefabAliases.MatchesOtherMeshNames(802, conflict(true), host, out _) &&
                        !BetterFishingPrefabAliases.MatchesOtherMeshNames(802, conflict(true), conflict(false), out _),
                        "a changed non-mesh field passed the alias fallback even on both peers");

                foreach (var mesh in new[]
                {
                    new[] { "crate_tobacco" }, new[] { "quad", "crate_tobacco" }, new[] { "Quad", "Crate_Tobacco" },
                    new[] { "Quad", "crate_tobacco", "crate_tobacco" }, new[] { "Quad", "custom crate" },
                })
                {
                    var other = nails.Fingerprint(hash, true, meshes: mesh);
                    assert(!BetterFishingPrefabAliases.MatchesOtherMeshNames(802, other, host, out _),
                        "an unknown or incomplete mesh signature was treated as the known one");
                }

                var mislabeled = new JoinWorldManifest.PrefabIdentity("different item", host.Hash);
                assert(!BetterFishingPrefabAliases.MatchesOtherMeshNames(802, guest, mislabeled, out _),
                    "a remote identity with another label passed the alias fallback");
                var corrupt = (byte[])host.Hash.Clone();
                corrupt[corrupt.Length - 1] ^= 1;
                assert(!BetterFishingPrefabAliases.MatchesOtherMeshNames(802, guest,
                           new JoinWorldManifest.PrefabIdentity(nails.Name, corrupt), out _),
                    "the same abbreviated log prefix was treated as a full matching hash");

                foreach (int vanillaOrUnknown in new[] { 95, 799, 801, 809, 1200 })
                    assert(!BetterFishingPrefabAliases.IsCandidateSlot(vanillaOrUnknown) &&
                        !BetterFishingPrefabAliases.MatchesOtherMeshNames(vanillaOrUnknown, guest, host, out _),
                        "known names broadened the exception beyond the eight observed slots");
            }
        });

        test("Better Fishing alias geometry proof requires the exact stock root mesh shape", () =>
        {
            foreach (var tool in Tools)
                assert(BetterFishingPrefabAliases.IsCandidateSlot(tool.Slot) &&
                       BetterFishingPrefabAliases.HasLabel(tool.Slot) == tool.Label &&
                       BetterFishingPrefabAliases.MatchesRootMeshShape(tool.Slot, tool.Vertices, tool.SubMeshes) &&
                       !BetterFishingPrefabAliases.MatchesRootMeshShape(tool.Slot, tool.Vertices + 1, tool.SubMeshes) &&
                       !BetterFishingPrefabAliases.MatchesRootMeshShape(tool.Slot, tool.Vertices, tool.SubMeshes + 1),
                    "a changed root mesh shape would pass for " + tool.Slot);
        });
    }

    private static string Hex(byte[] value) => BitConverter.ToString(value).Replace("-", "");
}
