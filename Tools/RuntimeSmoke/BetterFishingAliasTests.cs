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

internal static class BetterFishingAliasTests
{
    private const string SaveType = "Assembly-CSharp:SaveablePrefab";
    private const string CrateType = "Assembly-CSharp:ShipItemCrate";
    private const string HookType = "Assembly-CSharp:ShipItemFishingHook";
    private const string NailsType = "BetterFishing:BetterFishing.ShipItemSealingNails";

    private sealed class Variant
    {
        internal readonly string Mesh, Hash;
        internal Variant(string mesh, string hash) { Mesh = mesh; Hash = hash; }
    }

    private sealed class Tool
    {
        internal readonly int Slot, Wood, Vertices, SubMeshes;
        internal readonly string Name, ItemType, Registration;
        internal readonly bool Label;
        internal readonly Variant[] Variants;

        internal Tool(int slot, string name, string itemType, string registration, int wood, bool label,
            int vertices, int subMeshes, params Variant[] variants)
        {
            Slot = slot; Name = name; ItemType = itemType; Registration = registration; Wood = wood; Label = label;
            Vertices = vertices; SubMeshes = subMeshes; Variants = variants;
        }

        internal JoinWorldManifest.PrefabIdentity Fingerprint(HashAlgorithm hash, int variantIndex = 0,
            string itemType = null, string saveType = SaveType, string cargoType = "", int? slot = null,
            int category = 3, int? wood = null, string[] meshes = null)
        {
            string mesh = Variants[variantIndex].Mesh;
            if (meshes == null)
            {
                meshes = Label ? new[] { "Quad", mesh } : new[] { mesh };
                Array.Sort(meshes, StringComparer.Ordinal);
            }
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

    // Stock 1.7.2 registration, component metadata and original binary hashes. Slots 802 and
    // 806-808 share the crate_tobacco mesh, which adopts the name of the last small crate loaded
    // in a port shop (e.g. Fort Aestrin -> "crate of topwater lures", slot 802 = 630C3F4C).
    private static readonly Tool[] Tools =
    {
        new Tool(800, "empty crate", CrateType, "EmptyCrate", 6, false, 1096, 2,
            new Variant("big_crate", "6764AA57FE4186655A33775EB3839434"),
            new Variant("empty crate", "439328FB17F9F17A483EDAAFBDFDD44C")),
        new Tool(802, "sealing nails", NailsType, "SealingNails", 2, true, 816, 1,
            new Variant("crate_tobacco", "C78C5CE6A9A9060CB5DEFFB67CFCB41C"),
            new Variant("sealing nails", "20074ED4E95257AB66AE3FBCA6A240AD"),
            new Variant("crate of spoon lures", "8F2478412A95EFF464386365E17D2164"),
            new Variant("crate of swimbait lures", "5542172D669F22FA2E5848F184002710"),
            new Variant("crate of topwater lures", "630C3F4CB0245E30DF7EB00F510AF89E")),
        new Tool(803, "spoon lure", HookType, "SpoonLure", 0, false, 10892, 1,
            new Variant("flashy_spoon", "32DF2334F67C43BCC611904E1A0BB798"),
            new Variant("spoon lure", "7E36D66D140401E7F842F8C89A74DD2C")),
        new Tool(804, "swimbait lure", HookType, "SwimbaitLure", 0, false, 89257, 1,
            new Variant("input", "9C1E3525802AEBC53644BDF4610E5FE1"),
            new Variant("swimbait lure", "EB3D6A14B858404CC9000F4A4C285D1A")),
        new Tool(805, "topwater lure", HookType, "TopwaterLure", 0, false, 75650, 1,
            new Variant("lure2", "60BFECF6B82C8FC172B60E7874F5283B"),
            new Variant("topwater lure", "4E60673414309F4348E25BF9DDBD80C7")),
        new Tool(806, "crate of spoon lures", CrateType, "CrateSpoonLures", 2, true, 816, 1,
            new Variant("crate_tobacco", "0783739D4A680DF634995BA421B30C0A"),
            new Variant("sealing nails", "5E7DADB2A86652116939BDE87A4F50AF"),
            new Variant("crate of spoon lures", "08CEA7F7F3C2DDA2E419475E57A0CFC1"),
            new Variant("crate of swimbait lures", "C34F8BFCC45811C373AE938D795C3852"),
            new Variant("crate of topwater lures", "47F1D79407EBB21B3A07E74B92840D8B")),
        new Tool(807, "crate of swimbait lures", CrateType, "CrateSwimbaitLures", 2, true, 816, 1,
            new Variant("crate_tobacco", "5222DEAE0E4024F40DA83B5FBE7733B6"),
            new Variant("sealing nails", "7C44A99CAF9C9A08F4569909832A47A6"),
            new Variant("crate of spoon lures", "D1B255000168402222F441EA6FA2B481"),
            new Variant("crate of swimbait lures", "F1BA6D9D4D7307F288EEE2845E82F243"),
            new Variant("crate of topwater lures", "7A376104C0BC3E217063B40FC6146146")),
        new Tool(808, "crate of topwater lures", CrateType, "CrateTopwaterLures", 2, true, 816, 1,
            new Variant("crate_tobacco", "EBF78942B7176340E7EC87B678AE8F7E"),
            new Variant("sealing nails", "56508B68AAE9E303422E07D7A6721907"),
            new Variant("crate of spoon lures", "C0950A2AA7AF2D5EEC472808C3D5096C"),
            new Variant("crate of swimbait lures", "A78990CECE9003D5001603A163F68701"),
            new Variant("crate of topwater lures", "D6BC88BEC92D08B50DCFC32FBD05B83F")),
    };

    private sealed class FakeGameObject
    {
        public FakeGameObject(string name) { }
        public T AddComponent<T>() where T : class => null;
        public T GetComponent<T>() where T : class => null;
    }

    private sealed class FakeMesh { }

    private sealed class FakeMeshFilter
    {
        public FakeMesh mesh { get; set; }
        public FakeMesh sharedMesh { get; set; }
    }

    private static readonly Type Obj = typeof(FakeGameObject);
    private static readonly Type Filter = typeof(FakeMeshFilter);
    private static readonly ConstructorInfo Create = Obj.GetConstructor(new[] { typeof(string) });
    private static readonly MethodInfo Add = Obj.GetMethod("AddComponent").MakeGenericMethod(Filter);
    private static readonly MethodInfo Get = Obj.GetMethod("GetComponent").MakeGenericMethod(Filter);
    private static readonly MethodInfo ReadMesh = Filter.GetProperty("mesh").GetGetMethod();
    private static readonly MethodInfo WriteMesh = Filter.GetProperty("mesh").GetSetMethod();
    private static readonly MethodInfo ReadShared = Filter.GetProperty("sharedMesh").GetGetMethod();
    private static readonly MethodInfo WriteShared = Filter.GetProperty("sharedMesh").GetSetMethod();

    internal static void Run(Action<string, Action> test, Action<bool, string> assert, string officialDll = null)
    {
        test("Better Fishing 1.7.2 accepts all exact mesh aliases across all five shared crate names", () =>
        {
            using (var hash = SHA256.Create())
            {
                foreach (var tool in Tools)
                {
                    var ids = new JoinWorldManifest.PrefabIdentity[tool.Variants.Length];
                    for (int i = 0; i < tool.Variants.Length; i++)
                    {
                        var wire = new JoinWorldManifest();
                        var id = tool.Fingerprint(hash, i);
                        assert(Hex(id.Hash) == tool.Variants[i].Hash,
                            "the original on-wire hash changed for " + tool.Slot + " (" + tool.Variants[i].Mesh + ")");
                        wire.Prefabs.Add(tool.Slot, id);
                        ids[i] = JoinWorldManifest.Decode(wire.Encode()).Prefabs[tool.Slot];
                    }

                    for (int i = 0; i < ids.Length; i++)
                    {
                        var host = new JoinWorldManifest();
                        host.Prefabs.Add(tool.Slot, ids[i]);
                        assert(host.ItemProblem(tool.Slot, ids[i]) == null,
                            "ordinary same-hash comparison failed for " + tool.Slot);
                        assert(!BetterFishingPrefabAliases.MatchesOtherMeshNames(tool.Slot, ids[i], ids[i], out _),
                            "identical hashes should not go through the alternate-name path for " + tool.Slot);

                        for (int j = 0; j < ids.Length; j++)
                        {
                            if (i == j) continue;
                            assert(host.ItemProblem(tool.Slot, ids[j]) != null,
                                "fixture did not reproduce the raw mismatch for " + tool.Slot);
                            assert(BetterFishingPrefabAliases.MatchesOtherMeshNames(tool.Slot, ids[j], ids[i],
                                       out string reg) && reg == tool.Registration,
                                "exact shared-mesh alias failed for " + tool.Slot + " (" +
                                tool.Variants[j].Mesh + " vs " + tool.Variants[i].Mesh + ")");
                        }
                    }
                }

                // Direct regression check for Fort Aestrin host (630C3F4C) vs title-screen guest (C78C5CE6).
                var nails = Tools[1];
                var guest = nails.Fingerprint(hash, 0);
                var fortHost = nails.Fingerprint(hash, 4);
                assert(Hex(guest.Hash).StartsWith("C78C5CE6") && Hex(fortHost.Hash).StartsWith("630C3F4C") &&
                       BetterFishingPrefabAliases.MatchesOtherMeshNames(802, guest, fortHost, out string nailsReg) &&
                       nailsReg == "SealingNails",
                    "Fort Aestrin slot 802 regression (630C3F4C vs C78C5CE6) did not pass");
            }
        });

        test("Better Fishing aliases do not match unrecognized meshes, vanilla or changed legacy fields", () =>
        {
            var nails = Tools[1];
            using (var hash = SHA256.Create())
            {
                var guest = nails.Fingerprint(hash, 0);
                var host = nails.Fingerprint(hash, 1);
                var conflicts = new Func<int, JoinWorldManifest.PrefabIdentity>[]
                {
                    variant => nails.Fingerprint(hash, variant, itemType: CrateType),
                    variant => nails.Fingerprint(hash, variant, saveType: "SomeMod:OtherSaveable"),
                    variant => nails.Fingerprint(hash, variant, cargoType: "Assembly-CSharp:Good"),
                    variant => nails.Fingerprint(hash, variant, category: 5),
                    variant => nails.Fingerprint(hash, variant, wood: 3),
                    variant => nails.Fingerprint(hash, variant, slot: 808),
                };
                foreach (var conflict in conflicts)
                    assert(!BetterFishingPrefabAliases.MatchesOtherMeshNames(802, guest, conflict(1), out _) &&
                        !BetterFishingPrefabAliases.MatchesOtherMeshNames(802, conflict(0), host, out _) &&
                        !BetterFishingPrefabAliases.MatchesOtherMeshNames(802, conflict(0), conflict(1), out _),
                        "a changed non-mesh field passed the alias fallback even on both peers");

                foreach (var mesh in new[]
                {
                    new[] { "crate_tobacco" }, new[] { "quad", "crate_tobacco" }, new[] { "Quad", "Crate_Tobacco" },
                    new[] { "Quad", "crate_tobacco", "crate_tobacco" }, new[] { "Quad", "custom crate" },
                    new[] { "Quad", "empty crate" },
                })
                {
                    var other = nails.Fingerprint(hash, 0, meshes: mesh);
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

        test("Better Fishing shop mesh contract rewrites only the verified MakeShopItem mesh copy", () =>
        {
            var code = ShopFixture(out int read, out int write);
            assert(BetterFishingShopMeshContract.TryUseSharedShopMesh(code, Obj, Filter, out var patched),
                "verified MakeShopItem mesh copy did not match");
            AssertReplacement(assert, code, patched, read, write);
            assert(!BetterFishingShopMeshContract.TryUseSharedShopMesh(patched, Obj, Filter, out _),
                "an already-shared mesh copy matched a second time");
        });

        test("Better Fishing shop mesh contract tolerates nops and Harmony LocalBuilder operands", () =>
        {
            var code = ShopFixture(out int read, out int write);
            var gen = new DynamicMethod("bf_fixture", typeof(void), Type.EmptyTypes).GetILGenerator();
            LocalBuilder loc0 = gen.DeclareLocal(Obj);
            LocalBuilder loc1 = gen.DeclareLocal(Filter);
            code[2] = new CodeInstruction(OpCodes.Stloc, loc0);
            code[3] = new CodeInstruction(OpCodes.Ldloc, loc0);
            code[5] = new CodeInstruction(OpCodes.Stloc, loc1);
            code[6] = new CodeInstruction(OpCodes.Ldloc, loc1);
            code[11] = new CodeInstruction(OpCodes.Ldloc, loc0);
            code.Insert(write, new CodeInstruction(OpCodes.Nop));
            assert(BetterFishingShopMeshContract.TryUseSharedShopMesh(code, Obj, Filter, out var patched),
                "Harmony LocalBuilder and nop instructions were refused");
            AssertReplacement(assert, code, patched, read, write + 1);
        });

        test("Better Fishing shop mesh contract rejects modified, ambiguous or different-build inputs", () =>
        {
            foreach (Action<List<CodeInstruction>, int, int> change in new Action<List<CodeInstruction>, int, int>[]
            {
                (body, read, write) => body[read - 2] = new CodeInstruction(OpCodes.Ldarg_S, (byte)0),
                (body, read, write) => body[read - 1] = new CodeInstruction(OpCodes.Callvirt, Add),
                (body, read, write) => body[1] = new CodeInstruction(OpCodes.Nop),
                (body, read, write) => body[write] = new CodeInstruction(OpCodes.Callvirt, WriteShared),
                (body, read, write) => body.Add(new CodeInstruction(OpCodes.Callvirt, ReadMesh)),
                (body, read, write) => body[write + 1] = new CodeInstruction(OpCodes.Ldloc_1),
                (body, read, write) => body[read].labels.Add(new Label()),
                (body, read, write) => body[write].labels.Add(new Label()),
            })
            {
                var original = ShopFixture(out int read, out int write);
                change(original, read, write);
                var operands = original.Select(x => x.operand).ToArray();
                assert(!BetterFishingShopMeshContract.TryUseSharedShopMesh(original, Obj, Filter, out var candidate) &&
                       candidate == null, "an unverified MakeShopItem body qualified");
                assert(original.Select(x => x.operand).SequenceEqual(operands), "a failed match modified an instruction");
            }

            assert(!BetterFishingShopMeshContract.IsReleasedBuild(new Version(1, 7, 3),
                BetterFishingPrefabAliases.Module172, null), "different version qualified");
            assert(!BetterFishingShopMeshContract.IsReleasedBuild(BetterFishingPrefabAliases.Version172,
                Guid.Empty, null), "different module qualified");
            assert(!BetterFishingShopMeshContract.IsReleasedBuild(BetterFishingPrefabAliases.Version172,
                BetterFishingPrefabAliases.Module172, typeof(BetterFishingAliasTests).Assembly.Location),
                "another DLL qualified under 1.7.2 metadata");
        });

        test("Better Fishing shared-world settings are tracked and remain compatible with older 0.14.2 hosts", () =>
        {
            var bfRules = ModCatalog.SimulationSettings
                .Where(r => r.Guid == ModCatalog.BetterFishingGuid).ToArray();
            assert(bfRules.Length == 16, "expected 16 Better Fishing simulation settings, got " + bfRules.Length);
            var host = new[]
            {
                new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Settings", Key = "Adjust salt price", Value = "True" },
                new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Fish Price Multipliers", Key = "tuna", Value = "3" },
            };
            var guest = new[]
            {
                new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Settings", Key = "Adjust salt price", Value = "False" },
                new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Fish Price Multipliers", Key = "tuna", Value = "3" },
            };
            var diffs = ModCatalog.CompareSettings(host, guest);
            assert(diffs.Count == 1 && diffs[0].Rule.Key == "Adjust salt price",
                "Better Fishing setting diff was not detected");
            assert(ModCatalog.CompareSettings(Array.Empty<ModSetting>(), guest).Count == 0,
                "omitted settings from an older 0.14.2 host must not falsely reject a join");
        });

        if (!string.IsNullOrEmpty(officialDll))
        {
            test("Official Better Fishing 1.7.2 binary: MakeShopItem layout qualifies without loading the DLL", () =>
            {
                using (var module = ModuleDefinition.ReadModule(officialDll))
                {
                    var plugin = module.GetType("BetterFishing.BF_Plugin");
                    var attr = plugin.CustomAttributes.Single(x => x.AttributeType.FullName == "BepInEx.BepInPlugin");
                    assert((string)attr.ConstructorArguments[0].Value == "com.raddude.betterfishing",
                        "official Better Fishing GUID differed");
                    var version = Version.Parse((string)attr.ConstructorArguments[2].Value);
                    assert(BetterFishingShopMeshContract.IsReleasedBuild(version, module.Mvid, officialDll),
                        "official Better Fishing 1.7.2 DLL did not qualify");

                    var spawner = module.GetType("BetterFishing.AddShopItems")
                        .Methods.Single(x => x.Name == "MakeShopItem");
                    assert(spawner.IsStatic && spawner.IsPrivate && spawner.ReturnType.FullName == "System.Void" &&
                        spawner.Parameters.Select(x => x.ParameterType.FullName).SequenceEqual(new[]
                        {
                            "System.String", "UnityEngine.Transform", "UnityEngine.Vector3",
                            "UnityEngine.Vector3", "UnityEngine.GameObject",
                        }), "official MakeShopItem signature differed");

                    var body = DecodeMethod(spawner);
                    assert(BetterFishingShopMeshContract.TryUseSharedShopMesh(body, Obj, Filter, out var patched),
                        "official MakeShopItem body did not qualify");
                    int read = body.FindIndex(x => Equals(x.operand, ReadMesh));
                    int write = body.FindIndex(x => Equals(x.operand, WriteMesh));
                    AssertReplacement(assert, body, patched, read, write);
                }
            });
        }
    }

    private static List<CodeInstruction> ShopFixture(out int read, out int write)
    {
        var code = new List<CodeInstruction>
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Newobj, Create),
            new CodeInstruction(OpCodes.Stloc_0),
            new CodeInstruction(OpCodes.Ldloc_0),
            new CodeInstruction(OpCodes.Callvirt, Add),
            new CodeInstruction(OpCodes.Stloc_1),
            new CodeInstruction(OpCodes.Ldloc_1),
            new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(OpCodes.Callvirt, Get),
            new CodeInstruction(OpCodes.Callvirt, ReadMesh),
            new CodeInstruction(OpCodes.Callvirt, WriteMesh),
            new CodeInstruction(OpCodes.Ldloc_0),
            new CodeInstruction(OpCodes.Ret),
        };
        read = 9;
        write = 10;
        return code;
    }

    private static void AssertReplacement(Action<bool, string> assert, List<CodeInstruction> before,
        List<CodeInstruction> after, int read, int write)
    {
        assert(after != null && after.Count == before.Count, "instruction count changed");
        assert(Equals(after[read].operand, ReadShared) && Equals(after[write].operand, WriteShared),
            "mesh accessors were not replaced with sharedMesh");
        for (int i = 0; i < before.Count; i++)
        {
            if (i == read || i == write) continue;
            assert(before[i].opcode == after[i].opcode && Equals(before[i].operand, after[i].operand),
                "unexpected change at instruction " + i);
        }
    }

    private static List<CodeInstruction> DecodeMethod(MethodDefinition method)
    {
        var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(x => x.FieldType == typeof(OpCode)).Select(x => (OpCode)x.GetValue(null))
            .GroupBy(x => x.Value).ToDictionary(x => x.Key, x => x.First());
        var result = new List<CodeInstruction>();
        foreach (var instruction in method.Body.Instructions)
        {
            object operand = instruction.Operand;
            if (operand is Mono.Cecil.Cil.VariableDefinition local) operand = local.Index;
            else if (operand is ParameterDefinition parameter) operand = parameter.Index;
            else if (operand is MethodReference member) operand = ProjectMember(member);
            result.Add(new CodeInstruction(opcodes[instruction.OpCode.Value], operand));
        }
        return result;
    }

    private static object ProjectMember(MethodReference member)
    {
        if (member.DeclaringType.FullName == "UnityEngine.GameObject")
        {
            if (member.Name == ".ctor" && member.HasThis && member.Parameters.Count == 1 &&
                member.Parameters[0].ParameterType.FullName == "System.String") return Create;
            if (member is GenericInstanceMethod generic && generic.GenericArguments.Count == 1 &&
                generic.GenericArguments[0].FullName == "UnityEngine.MeshFilter" && member.HasThis &&
                member.Parameters.Count == 0)
            {
                if (member.Name == "GetComponent") return Get;
                if (member.Name == "AddComponent") return Add;
            }
        }
        else if (member.DeclaringType.FullName == "UnityEngine.MeshFilter" && member.HasThis)
        {
            if (member.Name == "get_mesh" && member.ReturnType.FullName == "UnityEngine.Mesh" &&
                member.Parameters.Count == 0) return ReadMesh;
            if (member.Name == "set_mesh" && member.ReturnType.FullName == "System.Void" &&
                member.Parameters.Count == 1 && member.Parameters[0].ParameterType.FullName == "UnityEngine.Mesh")
                return WriteMesh;
        }
        return member;
    }

    private static string Hex(byte[] value) => BitConverter.ToString(value).Replace("-", "");
}
