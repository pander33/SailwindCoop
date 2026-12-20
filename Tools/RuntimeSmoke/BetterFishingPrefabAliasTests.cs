using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private const string GameType = "Assembly-CSharp:";
    private static readonly string[] SharedCrateMeshNames =
    {
        "crate_tobacco",
        "sealing nails",
        "crate of spoon lures",
        "crate of swimbait lures",
        "crate of topwater lures",
    };

    private sealed class FishingAliasFixture
    {
        internal readonly int Slot, Wood, Vertices, SubMeshes;
        internal readonly string Name, Property, Item;
        internal readonly string[] Meshes;
        internal readonly bool Quad;

        internal FishingAliasFixture(int slot, string name, string property, string item, int wood,
            string[] meshes, int vertices, int subMeshes, bool quad)
        {
            Slot = slot;
            Name = name;
            Property = property;
            Item = item;
            Wood = wood;
            Meshes = meshes;
            Vertices = vertices;
            SubMeshes = subMeshes;
            Quad = quad;
        }
    }

    private static readonly FishingAliasFixture[] FishingAliasFixtures =
    {
        new FishingAliasFixture(800, "empty crate", "EmptyCrate", GameType + "ShipItemCrate", 6, new[] { "big_crate", "empty crate" }, 1096, 2, false),
        new FishingAliasFixture(802, "sealing nails", "SealingNails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2, SharedCrateMeshNames, 816, 1, true),
        new FishingAliasFixture(803, "spoon lure", "SpoonLure", GameType + "ShipItemFishingHook", 0, new[] { "flashy_spoon", "spoon lure" }, 10892, 1, false),
        new FishingAliasFixture(804, "swimbait lure", "SwimbaitLure", GameType + "ShipItemFishingHook", 0, new[] { "input", "swimbait lure" }, 89257, 1, false),
        new FishingAliasFixture(805, "topwater lure", "TopwaterLure", GameType + "ShipItemFishingHook", 0, new[] { "lure2", "topwater lure" }, 75650, 1, false),
        new FishingAliasFixture(806, "crate of spoon lures", "CrateSpoonLures", GameType + "ShipItemCrate", 2, SharedCrateMeshNames, 816, 1, true),
        new FishingAliasFixture(807, "crate of swimbait lures", "CrateSwimbaitLures", GameType + "ShipItemCrate", 2, SharedCrateMeshNames, 816, 1, true),
        new FishingAliasFixture(808, "crate of topwater lures", "CrateTopwaterLures", GameType + "ShipItemCrate", 2, SharedCrateMeshNames, 816, 1, true),
    };

    private static void RunBetterFishingPrefabAliasTests()
    {
        Test("Better Fishing 1.7.2 stock legacy fingerprints join in both directions across all five crate names",
            VerifyBetterFishingKnownAliases);
        Test("Better Fishing aliases reject collisions, modified fields and different native mesh topology",
            VerifyBetterFishingAliasRejections);
        Test("Classic join and live prefab validation share the ownership-gated Better Fishing exception",
            VerifyBetterFishingAliasWiring);
        Test("Better Fishing shop mesh contract rewrites MakeShopItem mesh copy and rejects branch labels",
            VerifyBetterFishingShopMeshContract);
        Test("Better Fishing shared-world settings are tracked in ModCatalog",
            VerifyBetterFishingModCatalogSettings);
        string package = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_BETTERFISHING_DLL");
        if (string.IsNullOrEmpty(package))
        {
            string installed = Path.Combine(ItemReliabilityTests.GameDirPath(), "BepInEx", "plugins", "BetterFishing", "BetterFishing.dll");
            if (File.Exists(installed)) package = installed;
        }
        if (!string.IsNullOrEmpty(package))
            Test("installed Better Fishing DLL, tools bundle, slot registrations and MakeShopItem IL match the pin",
                () => VerifyBetterFishingPinnedPackage(package));
    }

    private static PrefabRegistryFingerprint FishingFingerprint(int slot, string name, string item, int wood,
        int category = 3, string cargoType = "", string saveType = GameType + "SaveablePrefab")
        => new PrefabRegistryFingerprint(name, item, saveType, cargoType, slot, true, category, wood);

    private static void VerifyBetterFishingKnownAliases()
    {
        using var hash = SHA256.Create();
        foreach (var row in FishingAliasFixtures)
        {
            var facts = FishingFingerprint(row.Slot, row.Name, row.Item, row.Wood);
            var variants = row.Meshes.Select(mesh =>
            {
                var names = row.Quad ? new[] { "Quad", mesh } : new[] { mesh };
                Array.Sort(names, StringComparer.Ordinal);
                return facts.Identify(names, hash);
            }).ToArray();

            for (int i = 0; i < variants.Length; i++)
            {
                for (int j = 0; j < variants.Length; j++)
                {
                    if (i == j) continue;
                    var here = variants[i];
                    var remote = variants[j];
                    Assert(!ModCatalog.Equal(here.Hash, remote.Hash), "the old strict hash must disagree in " + row.Slot);
                    var host = new JoinWorldManifest();
                    host.Prefabs.Add(row.Slot, remote);
                    byte[] original = host.Encode();
                    host = JoinWorldManifest.Decode(original);
                    var registeredPrefab = new object();
                    object candidatePrefab = registeredPrefab;
                    bool Match(int slot, JoinWorldManifest.PrefabIdentity peer, JoinWorldManifest.PrefabIdentity local) =>
                        BetterFishingPrefabAliases.TryGet(slot, out var alias) && alias.ItemsProperty == row.Property &&
                        alias.TryMatchRawPair(local, peer, out string rootMesh) &&
                        alias.MatchesTopology(rootMesh, row.Meshes[i], row.Vertices, row.SubMeshes,
                            row.Quad ? "Quad" : null) && ReferenceEquals(candidatePrefab, registeredPrefab);
                    Assert(host.ItemProblem(row.Slot, here) != null &&
                        host.ItemProblem(row.Slot, here, Match) == null &&
                        host.CatalogProblem(809, slot => slot == row.Slot ? here : (JoinWorldManifest.PrefabIdentity?)null,
                            slot => slot == row.Slot ? row.Name : null, requireExactCatalog: true, Match) == null,
                        "stock opposite spelling must pass incoming full/live validation in either direction: " + row.Slot + " (" + row.Meshes[i] + " vs " + row.Meshes[j] + ")");
                    Assert(host.ItemProblem(row.Slot, remote, (_, _, _) => throw new InvalidOperationException("exact comparison first")) == null &&
                        host.Encode().SequenceEqual(original), "an exact match and outgoing old manifest remain unchanged");
                    candidatePrefab = new object();
                    Assert(host.ItemProblem(row.Slot, here, Match) != null,
                        "a new object in the same slot cannot claim the registered prefab's identity");
                    Assert(host.ItemProblem(row.Slot, null, (_, _, _) => throw new InvalidOperationException("missing slot first")) != null,
                        "the known alias does not satisfy a missing prefab");
                }
            }
        }
        // Observed Fort Aestrin mismatch: slot 802 host 'sealing nails' (630C3F4C = crate of topwater lures) vs local (C78C5CE6 = crate_tobacco).
        var nailsFacts = FishingFingerprint(802, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2);
        Assert(nailsFacts.Identify(new[] { "Quad", "crate of topwater lures" }, hash).Hash.Take(4).SequenceEqual(new byte[] { 0x63, 0x0C, 0x3F, 0x4C }) &&
            nailsFacts.Identify(new[] { "Quad", "crate_tobacco" }, hash).Hash.Take(4).SequenceEqual(new byte[] { 0xC7, 0x8C, 0x5C, 0xE6 }),
            "slot 802 fixture must match observed Fort Aestrin hashes");
        Assert(FishingFingerprint(800, "empty crate", GameType + "ShipItemCrate", 6)
                .Identify(new[] { "big_crate" }, hash).Hash.Take(4).SequenceEqual(new byte[] { 0x67, 0x64, 0xAA, 0x57 }) &&
            FishingFingerprint(804, "swimbait lure", GameType + "ShipItemFishingHook", 0)
                .Identify(new[] { "swimbait lure" }, hash).Hash.Take(4).SequenceEqual(new byte[] { 0xEB, 0x3D, 0x6A, 0x14 }),
            "fixture identities must continue to represent the observed vanilla-plus-Better-Fishing processes");
    }


    private static void VerifyBetterFishingAliasRejections()
    {
        using var hash = SHA256.Create();
        var facts = FishingFingerprint(802, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2);
        var here = facts.Identify(new[] { "Quad", "crate_tobacco" }, hash);
        var remote = facts.Identify(new[] { "Quad", "sealing nails" }, hash);
        Assert(BetterFishingPrefabAliases.TryGet(802, out var rule) && !BetterFishingPrefabAliases.IsKnownSlot(801) &&
            !BetterFishingPrefabAliases.TryGet(79, out _) && !BetterFishingPrefabAliases.TryGet(809, out _),
            "only the eight known slots qualify; vanilla hooks and slot gaps stay strict");

        var tampered = (byte[])remote.Hash.Clone();
        tampered[tampered.Length - 1] ^= 0x01;
        Assert(!rule.TryMatchRawPair(here, new JoinWorldManifest.PrefabIdentity("sealing nails", tampered), out _) &&
            !rule.TryMatchRawPair(here, new JoinWorldManifest.PrefabIdentity("sealing nails", remote.Hash.Take(4).ToArray()), out _) &&
            !rule.TryMatchRawPair(here, new JoinWorldManifest.PrefabIdentity("not sealing nails", remote.Hash), out _),
            "same display name and even the same short hash are insufficient");
        foreach (var variant in new[] {
            FishingFingerprint(800, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2),
            FishingFingerprint(802, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 3),
            FishingFingerprint(802, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2, category: 4),
            FishingFingerprint(802, "sealing nails", GameType + "ShipItemCrate", 2),
            FishingFingerprint(802, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2, cargoType: GameType + "Good"),
            FishingFingerprint(802, "sealing nails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2, saveType: "Other:SaveablePrefab")
        })
            Assert(!rule.TryMatchRawPair(variant.Identify(new[] { "Quad", "crate_tobacco" }, hash),
                    variant.Identify(new[] { "Quad", "sealing nails" }, hash), out _),
                "matching but changed fields on both peers never inherit the known stock exception");

        foreach (string[] meshes in new[] { new[] { "sealing nails" }, new[] { "Quad", "Quad", "sealing nails" },
                     new[] { "Quad", "Sealing Nails" }, new[] { "Quad", "some_sealing_nails" } })
            Assert(!rule.TryMatchRawPair(here, facts.Identify(meshes, hash), out _), "unknown or extra mesh name remains strict");

        Assert(rule.TryMatchRawPair(here, remote, out string expected) &&
            !rule.MatchesTopology(expected, "Quad", 816, 1, "crate_tobacco") &&
            !rule.MatchesTopology(expected, "crate_tobacco", 815, 1, "Quad") &&
            !rule.MatchesTopology(expected, "crate_tobacco", 816, 2, "Quad") &&
            !rule.MatchesTopology(expected, "crate_tobacco", 816, 1, null),
            "actual root and label membership, vertex count and submesh count remain mandatory");
    }

    private static void VerifyBetterFishingAliasWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var registry = plugin.MainModule.Types.Single(t => t.Name == "SharedPrefabRegistry");
        bool Calls(MethodDefinition method, string target, int? args = null)
            => method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target &&
                (!args.HasValue || call.Parameters.Count == args.Value));
        MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        Assert(Calls(Method(registry, "WorldItemProblem"), "LiveWorldItemProblem") &&
            Calls(Method(registry, "LiveWorldItemProblem"), "CatalogProblem", 5) &&
            Calls(Method(registry, "LiveItemProblem"), "ItemProblem", 3) &&
            Calls(Method(registry, "MatchesKnownAlias"), "TryMatchRawPair") &&
            Calls(Method(registry, "MatchesKnownAlias"), "MatchesTopology") &&
            Calls(Method(registry, "MatchesKnownAlias"), "OwnsPinnedPrefabAlias") &&
            Calls(Method(registry, "Capture"), "Identify") &&
            !Calls(Method(registry, "Capture"), "MatchesKnownAlias"),
            "Classic full join, fast reconnect and live introduction may compare aliases but Capture remains raw");
        var itemSync = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
        Assert(Calls(Method(itemSync, "SetHostPrefabCatalog"), "IsKnownSlot") &&
            Calls(Method(itemSync, "CanReceiveSharedPrefab"), "IsKnownSlot") &&
            Calls(Method(itemSync, "CanReceiveSharedPrefab"), "LiveItemProblem"),
            "the eight templates must not be trusted solely by ref after a live rename or substitution");
        var compat = plugin.MainModule.Types.Single(t => t.Name == "BetterFishingCompat");
        var ownership = Method(compat, "OwnsPinnedPrefabAlias");
        // Release Roslyn lowers ReferenceEquals(field.GetValue(null), prefab) to a reference branch.
        bool comparesExactPrefab = ownership.Body.Instructions.Any(i => i.Operand is MethodReference call &&
            call.Name == "GetValue" && call.DeclaringType.FullName == "System.Reflection.FieldInfo" &&
            i.Next?.OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_1 && i.Next.Next != null &&
            (i.Next.Next.OpCode == Mono.Cecil.Cil.OpCodes.Beq || i.Next.Next.OpCode == Mono.Cecil.Cil.OpCodes.Beq_S ||
             (i.Next.Next.Operand is MethodReference compare && compare.Name == "ReferenceEquals")));
        Assert(Calls(ownership, "get_ModuleVersionId") && Calls(ownership, "GetField") && comparesExactPrefab &&
            ownership.Body.Instructions.Count(i => i.Operand is MethodReference call && call.Name == "HasHash") == 2,
            "the live exception needs an exact loaded Items reference and both pinned files");
    }

    private sealed class FakeBfMesh { }
    private sealed class FakeBfMeshFilter
    {
        public FakeBfMesh mesh { get; set; }
        public FakeBfMesh sharedMesh { get; set; }
    }
    private sealed class FakeBfGameObject
    {
        public FakeBfGameObject(string name) { }
        public T AddComponent<T>() => default;
        public T GetComponent<T>() => default;
    }

    private static List<CodeInstruction> BuildFakeMakeShopItemBody()
    {
        var ctor = typeof(FakeBfGameObject).GetConstructor(new[] { typeof(string) });
        var addFilter = typeof(FakeBfGameObject).GetMethod(nameof(FakeBfGameObject.AddComponent)).MakeGenericMethod(typeof(FakeBfMeshFilter));
        var getFilter = typeof(FakeBfGameObject).GetMethod(nameof(FakeBfGameObject.GetComponent)).MakeGenericMethod(typeof(FakeBfMeshFilter));
        var getMesh = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.mesh)).GetGetMethod();
        var setMesh = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.mesh)).GetSetMethod();
        return new List<CodeInstruction>
        {
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Newobj, ctor),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Stloc_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, addFilter),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Stloc_1),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc_1),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, getFilter),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, getMesh),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, setMesh),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ret),
        };
    }

    private static void VerifyBetterFishingShopMeshContract()
    {
        var getShared = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.sharedMesh)).GetGetMethod();
        var setShared = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.sharedMesh)).GetSetMethod();

        var body = BuildFakeMakeShopItemBody();
        Assert(BetterFishingShopMeshContract.TryUseSharedShopMesh(body, typeof(FakeBfGameObject), typeof(FakeBfMeshFilter), out var rewritten),
            "valid MakeShopItem body must rewrite");
        Assert(Equals(rewritten[9].operand, getShared) && Equals(rewritten[10].operand, setShared),
            "rewritten MakeShopItem body must swap get_mesh/set_mesh to get_sharedMesh/set_sharedMesh");

        // Reject branch labels landing directly on get_mesh or set_mesh.
        var labeled = BuildFakeMakeShopItemBody();
        labeled[9].labels.Add(new Label());
        Assert(!BetterFishingShopMeshContract.TryUseSharedShopMesh(labeled, typeof(FakeBfGameObject), typeof(FakeBfMeshFilter), out _),
            "branch target on get_mesh must be rejected");
        labeled = BuildFakeMakeShopItemBody();
        labeled[10].labels.Add(new Label());
        Assert(!BetterFishingShopMeshContract.TryUseSharedShopMesh(labeled, typeof(FakeBfGameObject), typeof(FakeBfMeshFilter), out _),
            "branch target on set_mesh must be rejected");

        // Reject wrong version or missing file.
        Assert(!BetterFishingShopMeshContract.IsReleasedBuild(new Version(1, 7, 3), BetterFishingPrefabAliases.Module172, "nonexistent.dll"),
            "wrong version must fail IsReleasedBuild");
    }

    private static void VerifyBetterFishingModCatalogSettings()
    {
        var expected = new[]
        {
            new[] { "Settings", "Remove crateable whole fish from stores" },
            new[] { "Settings", "Adjust salt price" },
            new[] { "Settings", "Adjust stove efficiency" },
            new[] { "Fish Price Multipliers", "templefish" },
            new[] { "Fish Price Multipliers", "sunspot fish" },
            new[] { "Fish Price Multipliers", "tuna" },
            new[] { "Fish Price Multipliers", "blue shimmertail" },
            new[] { "Fish Price Multipliers", "salmon" },
            new[] { "Fish Price Multipliers", "eel" },
            new[] { "Fish Price Multipliers", "blackfin hunter" },
            new[] { "Fish Price Multipliers", "trout" },
            new[] { "Fish Price Multipliers", "north fish" },
            new[] { "Fish Price Multipliers", "swamp snapper" },
            new[] { "Fish Price Multipliers", "blue bubbler" },
            new[] { "Fish Price Multipliers", "fire fish" },
            new[] { "Fish Price Multipliers", "gold albacore" },
        };
        foreach (var entry in expected)
            Assert(ModCatalog.FindRule(ModCatalog.BetterFishingGuid, entry[0], entry[1]) != null,
                "missing Better Fishing ModCatalog setting: [" + entry[0] + "] " + entry[1]);

        var diffs = ModCatalog.CompareSettings(
            new[] { new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Settings", Key = "Adjust salt price", Value = "true" } },
            new[] { new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Settings", Key = "Adjust salt price", Value = "false" } });
        Assert(diffs.Count == 1, "Better Fishing setting mismatch must be detected");
    }

    private static void VerifyBetterFishingPinnedPackage(string path)
    {
        using var hash = SHA256.Create();
        string HexHash(string file)
        {
            using var stream = File.OpenRead(file);
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
        }
        Assert(new FileInfo(path).Length == 62976 &&
            HexHash(path) == "21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3",
            "installed Better Fishing DLL hash differs from the specific alias profile");
        string folder = Path.GetDirectoryName(path);
        string bundle = Path.Combine(folder, "Assets", "tools_bundle");
        if (!File.Exists(bundle)) bundle = Path.Combine(folder, "tools_bundle");
        Assert(new FileInfo(bundle).Length == 23089847 &&
            HexHash(bundle) == "456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E",
            "installed Better Fishing tools bundle hash differs from the specific alias profile");
        using var gameMod = AssemblyDefinition.ReadAssembly(path);
        Assert(gameMod.MainModule.Mvid == new Guid("1158c116-ff6f-4aeb-9ac4-af57afcecc8f"), "the pin is for a different native module");
        Assert(BetterFishingShopMeshContract.IsReleasedBuild(BetterFishingPrefabAliases.Version172, gameMod.MainModule.Mvid, path),
            "IsReleasedBuild must accept the official Better Fishing 1.7.2 DLL");
        var items = gameMod.MainModule.Types.Single(t => t.FullName == "BetterFishing.Items");
        var register = gameMod.MainModule.Types.Single(t => t.Name == "PrefabLoadingPatches")
            .NestedTypes.Single(t => t.Name == "PrefabDirectoryPatches").Methods.Single(m => m.Name == "Prefix");
        foreach (var row in FishingAliasFixtures)
        {
            Assert(items.Fields.Any(f => f.IsStatic && f.Name == "<" + row.Property + ">k__BackingField" &&
                f.FieldType.FullName == "UnityEngine.GameObject"), "stock Items field differs: " + row.Property);
            Assert(register.Body.Instructions.Any(i => i.Operand is MethodReference getter &&
                getter.Name == "get_" + row.Property && i.Previous?.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4 &&
                (int)i.Previous.Operand == row.Slot && i.Next?.OpCode == Mono.Cecil.Cil.OpCodes.Stelem_Ref),
                "stock directory must store the exact Items reference in slot " + row.Slot);
        }
        var spawner = gameMod.MainModule.Types.Single(t => t.FullName == "BetterFishing.AddShopItems");
        var makeShop = spawner.Methods.Single(m => m.Name == "MakeShopItem" && m.Parameters.Count == 5);
        Assert(makeShop.Body.Instructions.Count(i => i.Operand is MethodReference mr && mr.Name == "get_mesh") == 1 &&
               makeShop.Body.Instructions.Count(i => i.Operand is MethodReference mr && mr.Name == "set_mesh") == 1,
            "official Better Fishing 1.7.2 MakeShopItem must have the expected single mesh getter/setter pair");
    }
}
