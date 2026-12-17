using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private const string GameType = "Assembly-CSharp:";
    private sealed class FishingAliasFixture
    {
        internal readonly int Slot, Wood, Vertices, SubMeshes;
        internal readonly string Name, Property, Item, Raw, Renamed;
        internal readonly bool Quad;

        internal FishingAliasFixture(int slot, string name, string property, string item, int wood, string raw,
            string renamed, int vertices, int subMeshes, bool quad)
        {
            Slot = slot;
            Name = name;
            Property = property;
            Item = item;
            Wood = wood;
            Raw = raw;
            Renamed = renamed;
            Vertices = vertices;
            SubMeshes = subMeshes;
            Quad = quad;
        }
    }

    private static readonly FishingAliasFixture[] FishingAliasFixtures =
    {
        new FishingAliasFixture(800, "empty crate", "EmptyCrate", GameType + "ShipItemCrate", 6, "big_crate", "empty crate", 1096, 2, false),
        new FishingAliasFixture(802, "sealing nails", "SealingNails", "BetterFishing:BetterFishing.ShipItemSealingNails", 2, "crate_tobacco", "sealing nails", 816, 1, true),
        new FishingAliasFixture(803, "spoon lure", "SpoonLure", GameType + "ShipItemFishingHook", 0, "flashy_spoon", "spoon lure", 10892, 1, false),
        new FishingAliasFixture(804, "swimbait lure", "SwimbaitLure", GameType + "ShipItemFishingHook", 0, "input", "swimbait lure", 89257, 1, false),
        new FishingAliasFixture(805, "topwater lure", "TopwaterLure", GameType + "ShipItemFishingHook", 0, "lure2", "topwater lure", 75650, 1, false),
        new FishingAliasFixture(806, "crate of spoon lures", "CrateSpoonLures", GameType + "ShipItemCrate", 2, "crate_tobacco", "sealing nails", 816, 1, true),
        new FishingAliasFixture(807, "crate of swimbait lures", "CrateSwimbaitLures", GameType + "ShipItemCrate", 2, "crate_tobacco", "sealing nails", 816, 1, true),
        new FishingAliasFixture(808, "crate of topwater lures", "CrateTopwaterLures", GameType + "ShipItemCrate", 2, "crate_tobacco", "sealing nails", 816, 1, true),
    };

    private static void RunBetterFishingPrefabAliasTests()
    {
        Test("Better Fishing 1.7.2 stock legacy fingerprints join in both directions without changing the manifest",
            VerifyBetterFishingKnownAliases);
        Test("Better Fishing aliases reject collisions, modified fields and different native mesh topology",
            VerifyBetterFishingAliasRejections);
        Test("Classic join and live prefab validation share the ownership-gated Better Fishing exception",
            VerifyBetterFishingAliasWiring);
        string package = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_BETTERFISHING_DLL");
        if (!string.IsNullOrEmpty(package))
            Test("installed Better Fishing DLL, tools bundle and exact native slot registrations match the pin",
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
            var variants = new[] {
                facts.Identify(row.Quad ? new[] { "Quad", row.Raw } : new[] { row.Raw }, hash),
                facts.Identify(row.Quad ? new[] { "Quad", row.Renamed } : new[] { row.Renamed }, hash)
            };
            Assert(!ModCatalog.Equal(variants[0].Hash, variants[1].Hash), "the old strict hash must disagree in " + row.Slot);
            for (int i = 0; i < variants.Length; i++)
            {
                var here = variants[i];
                var remote = variants[1 - i];
                var host = new JoinWorldManifest();
                host.Prefabs.Add(row.Slot, remote);
                byte[] original = host.Encode();
                host = JoinWorldManifest.Decode(original);
                var registeredPrefab = new object();
                object candidatePrefab = registeredPrefab;
                bool Match(int slot, JoinWorldManifest.PrefabIdentity peer, JoinWorldManifest.PrefabIdentity local) =>
                    BetterFishingPrefabAliases.TryGet(slot, out var alias) && alias.ItemsProperty == row.Property &&
                    alias.TryMatchRawPair(local, peer, out string rootMesh) &&
                    alias.MatchesTopology(rootMesh, i == 0 ? row.Raw : row.Renamed, row.Vertices, row.SubMeshes,
                        row.Quad ? "Quad" : null) && ReferenceEquals(candidatePrefab, registeredPrefab);
                Assert(host.ItemProblem(row.Slot, here) != null &&
                    host.ItemProblem(row.Slot, here, Match) == null &&
                    host.CatalogProblem(809, slot => slot == row.Slot ? here : (JoinWorldManifest.PrefabIdentity?)null,
                        slot => slot == row.Slot ? row.Name : null, requireExactCatalog: true, Match) == null,
                    "stock opposite spelling must pass incoming full/live validation in either direction: " + row.Slot);
                Assert(host.ItemProblem(row.Slot, remote, (_, _, _) => throw new InvalidOperationException("exact comparison first")) == null &&
                    host.Encode().SequenceEqual(original), "an exact match and outgoing old manifest remain unchanged");
                candidatePrefab = new object();
                Assert(host.ItemProblem(row.Slot, here, Match) != null,
                    "a new object in the same slot cannot claim the registered prefab's identity");
                Assert(host.ItemProblem(row.Slot, null, (_, _, _) => throw new InvalidOperationException("missing slot first")) != null,
                    "the known alias does not satisfy a missing prefab");
            }
        }
        // These are host and guest prefixes directly observed in the initial Join failed diagnostics.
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
            i.Next?.OpCode == OpCodes.Ldarg_1 && i.Next.Next != null &&
            (i.Next.Next.OpCode == OpCodes.Beq || i.Next.Next.OpCode == OpCodes.Beq_S ||
             (i.Next.Next.Operand is MethodReference compare && compare.Name == "ReferenceEquals")));
        Assert(Calls(ownership, "get_ModuleVersionId") && Calls(ownership, "GetField") && comparesExactPrefab &&
            ownership.Body.Instructions.Count(i => i.Operand is MethodReference call && call.Name == "HasHash") == 2,
            "the live exception needs an exact loaded Items reference and both pinned files");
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
        var items = gameMod.MainModule.Types.Single(t => t.FullName == "BetterFishing.Items");
        var register = gameMod.MainModule.Types.Single(t => t.Name == "PrefabLoadingPatches")
            .NestedTypes.Single(t => t.Name == "PrefabDirectoryPatches").Methods.Single(m => m.Name == "Prefix");
        foreach (var row in FishingAliasFixtures)
        {
            Assert(items.Fields.Any(f => f.IsStatic && f.Name == "<" + row.Property + ">k__BackingField" &&
                f.FieldType.FullName == "UnityEngine.GameObject"), "stock Items field differs: " + row.Property);
            Assert(register.Body.Instructions.Any(i => i.Operand is MethodReference getter &&
                getter.Name == "get_" + row.Property && i.Previous?.OpCode == OpCodes.Ldc_I4 &&
                (int)i.Previous.Operand == row.Slot && i.Next?.OpCode == OpCodes.Stelem_Ref),
                "stock directory must store the exact Items reference in slot " + row.Slot);
        }
    }
}
