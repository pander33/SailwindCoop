using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static class KemyShopMeshTests
{
    private class GameObjectBase
    {
        public static bool operator ==(GameObjectBase a, GameObjectBase b) => ReferenceEquals(a, b);
        public static bool operator !=(GameObjectBase a, GameObjectBase b) => !ReferenceEquals(a, b);
        public override bool Equals(object obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => base.GetHashCode();
    }

    private sealed class GameObject : GameObjectBase
    {
        public GameObject(string name) { }
        public T AddComponent<T>() where T : class => null;
        public T GetComponent<T>() where T : class => null;
    }

    private sealed class Mesh { }

    private sealed class MeshFilter
    {
        public Mesh mesh { get; set; }
        public Mesh sharedMesh { get; set; }
    }

    private static readonly Type Obj = typeof(GameObject);
    private static readonly Type Filter = typeof(MeshFilter);
    private static readonly ConstructorInfo Create = Obj.GetConstructor(new[] { typeof(string) });
    private static readonly MethodInfo Add = Obj.GetMethod("AddComponent").MakeGenericMethod(Filter);
    private static readonly MethodInfo Get = Obj.GetMethod("GetComponent").MakeGenericMethod(Filter);
    private static readonly MethodInfo NotEqual = typeof(GameObjectBase).GetMethod("op_Inequality");
    private static readonly MethodInfo ReadMesh = Filter.GetProperty("mesh").GetGetMethod();
    private static readonly MethodInfo WriteMesh = Filter.GetProperty("mesh").GetSetMethod();
    private static readonly MethodInfo ReadShared = Filter.GetProperty("sharedMesh").GetGetMethod();
    private static readonly MethodInfo WriteShared = Filter.GetProperty("sharedMesh").GetSetMethod();

    internal static void Run(Action<string, Action> test, Action<bool, string> assert, string officialDll = null)
    {
        test("Kemy spawner rewrites only the matched mesh copy and preserves labels and exception markers", () =>
        {
            var code = Fixture(out var read, out var write);
            assert(KemyShopMeshContract.TryUseSharedMesh(code, Obj, Filter, out var patched), "verified mesh copy did not match");
            AssertReplacement(assert, code, patched, read, write);
            assert(!KemyShopMeshContract.TryUseSharedMesh(patched, Obj, Filter, out _),
                "a subsequent patch tried to replace an already-shared copy");
        });

        test("Kemy spawner tolerates no-op instructions, label aliases and Harmony LocalBuilder operands", () =>
        {
            var code = Fixture(out var read, out var write);
            var generator = new DynamicMethod("fixtures", typeof(void), Type.EmptyTypes).GetILGenerator();
            LocalBuilder local = null;
            for (int i = 0; i <= 8; i++) local = generator.DeclareLocal(typeof(bool));
            code[12] = new CodeInstruction(OpCodes.Stloc, local);
            code[13] = new CodeInstruction(OpCodes.Ldloc, local);
            code.Insert(write, new CodeInstruction(OpCodes.Nop));
            assert(KemyShopMeshContract.TryUseSharedMesh(code, Obj, Filter, out var patched),
                "Harmony's semantically identical operands were refused");
            AssertReplacement(assert, code, patched, read, write + 1);
        });

        test("Kemy spawner does not touch unknown, ambiguous or differently guarded mesh copies", () =>
        {
            foreach (Action<List<CodeInstruction>, int, int> change in new Action<List<CodeInstruction>, int, int>[]
            {
                (body, read, write) => body[read - 1] = new CodeInstruction(OpCodes.Ldloc_2),
                (body, read, write) => body[6] = new CodeInstruction(OpCodes.Ldarg_S, (byte)0),
                (body, read, write) => body[1] = new CodeInstruction(OpCodes.Nop),
                (body, read, write) => body[write] = new CodeInstruction(OpCodes.Callvirt, WriteShared),
                (body, read, write) => body.Add(new CodeInstruction(OpCodes.Callvirt, ReadMesh)),
                (body, read, write) => body[write + 1].labels.Clear(),
                (body, read, write) => body[7] = new CodeInstruction(OpCodes.Callvirt, Add),
            })
            {
                var original = Fixture(out int read, out int write);
                change(original, read, write);
                var operands = original.Select(x => x.operand).ToArray();
                assert(!KemyShopMeshContract.TryUseSharedMesh(original, Obj, Filter, out var candidate) && candidate == null,
                    "an unverified copy acquired a mesh rewrite");
                assert(original.Select(x => x.operand).SequenceEqual(operands), "a failed match modified an instruction");
            }
        });

        test("Kemy spawner does not qualify different loaded versions, modules or files", () =>
        {
            assert(!KemyShopMeshContract.IsReleasedBuild(new Version(1, 8, 1),
                KemyShopMeshContract.ReleasedModule, null), "different release version qualified");
            assert(!KemyShopMeshContract.IsReleasedBuild(KemyShopMeshContract.ReleasedVersion, Guid.Empty, null),
                "unverified module qualified");
            assert(!KemyShopMeshContract.IsReleasedBuild(KemyShopMeshContract.ReleasedVersion,
                KemyShopMeshContract.ReleasedModule, typeof(KemyShopMeshTests).Assembly.Location),
                "another DLL qualified using the release's version and module values");
        });

        if (!string.IsNullOrEmpty(officialDll))
        {
            test("Official Kemy 1.8.0 binary: emitter layout qualifies without loading or running the DLL", () =>
            {
                using (var module = ModuleDefinition.ReadModule(officialDll))
                {
                    var plugin = module.GetType("KemyFurniture.FurniturePlugin");
                    var attr = plugin.CustomAttributes.Single(x => x.AttributeType.FullName == "BepInEx.BepInPlugin");
                    assert((string)attr.ConstructorArguments[0].Value == "com.kemy.kemyfurniture", "official BepInEx GUID differed");
                    var version = Version.Parse((string)attr.ConstructorArguments[2].Value);
                    assert(KemyShopMeshContract.IsReleasedBuild(version, module.Mvid, officialDll), "official DLL did not qualify");
                    var spawner = module.GetType("KemyFurniture.ShopStallInjection")
                        .Methods.Single(x => x.Name == "CreateShopItemSpawner");
                    assert(spawner.IsStatic && spawner.IsPrivate && spawner.ReturnType.FullName == "System.Void" &&
                        spawner.Parameters.Select(x => x.ParameterType.FullName).SequenceEqual(new[]
                        {
                            "UnityEngine.Transform", "System.String", "UnityEngine.Vector3",
                            "UnityEngine.Quaternion", "UnityEngine.GameObject"
                        }), "official spawner signature differed");
                    var decoded = ProjectNativeBody(spawner);
                    int read = decoded.FindIndex(x => Equals(x.operand, ReadMesh));
                    int write = decoded.FindIndex(x => Equals(x.operand, WriteMesh));
                    assert(KemyShopMeshContract.TryUseSharedMesh(decoded, Obj, Filter, out var patched),
                        "the exact published spawner failed the production matcher");
                    AssertReplacement(assert, decoded, patched, read, write);
                }
            });
        }
    }

    private static List<CodeInstruction> Fixture(out int read, out int write)
    {
        var generator = new DynamicMethod("fixture", typeof(void), Type.EmptyTypes).GetILGenerator();
        var continuation = generator.DefineLabel();
        var labelAlias = generator.DefineLabel();
        var getterLabel = generator.DefineLabel();
        var code = new List<CodeInstruction>
        {
            new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Newobj, Create),
            new CodeInstruction(OpCodes.Stloc_1),
            new CodeInstruction(OpCodes.Ldloc_1),
            new CodeInstruction(OpCodes.Callvirt, Add),
            new CodeInstruction(OpCodes.Stloc_2),
            new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(OpCodes.Callvirt, Get),
            new CodeInstruction(OpCodes.Stloc_3),
            new CodeInstruction(OpCodes.Ldloc_3),
            new CodeInstruction(OpCodes.Ldnull),
            new CodeInstruction(OpCodes.Call, NotEqual),
            new CodeInstruction(OpCodes.Stloc_S, (byte)8),
            new CodeInstruction(OpCodes.Ldloc_S, (byte)8),
            new CodeInstruction(OpCodes.Brfalse_S, continuation),
            new CodeInstruction(OpCodes.Nop),
            new CodeInstruction(OpCodes.Ldloc_2),
            new CodeInstruction(OpCodes.Ldloc_3),
        };
        read = code.Count;
        code.Add(new CodeInstruction(OpCodes.Callvirt, ReadMesh));
        code[read].labels.Add(getterLabel);
        code[read].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        write = code.Count;
        code.Add(new CodeInstruction(OpCodes.Callvirt, WriteMesh));
        code.Add(new CodeInstruction(OpCodes.Ldloc_1));
        code[write + 1].labels.Add(labelAlias);
        code[write + 1].labels.Add(continuation);
        code.Add(new CodeInstruction(OpCodes.Pop));
        code.Add(new CodeInstruction(OpCodes.Ret));
        return code;
    }

    private static void AssertReplacement(Action<bool, string> assert, List<CodeInstruction> original,
        List<CodeInstruction> patched, int read, int write)
    {
        assert(original.Count == patched.Count && read >= 0 && write > read, "rewriter changed the number of instructions");
        assert(Equals(original[read].operand, ReadMesh) && Equals(original[write].operand, WriteMesh),
            "rewriter modified the input");
        for (int i = 0; i < original.Count; i++)
        {
            assert(original[i].opcode == patched[i].opcode &&
                original[i].labels.SequenceEqual(patched[i].labels) &&
                original[i].blocks.SequenceEqual(patched[i].blocks), "rewriter changed the instruction's control context");
            if (i == read) assert(Equals(patched[i].operand, ReadShared), "source still calls the instantiating mesh getter");
            else if (i == write) assert(Equals(patched[i].operand, WriteShared), "preview still calls the mesh setter");
            else assert(ReferenceEquals(original[i], patched[i]), "an unrelated instruction was copied or changed");
        }
    }

    // The smoke executable never imports Unity or executes a vendor method. Project only the
    // relevant reflection identities and branch labels from the actual artifact into the exact
    // same Harmony instruction matcher that the Unity adapter uses.
    private static List<CodeInstruction> ProjectNativeBody(MethodDefinition spawner)
    {
        var generator = new DynamicMethod("nativeInstructions", typeof(void), Type.EmptyTypes).GetILGenerator();
        var labels = spawner.Body.Instructions.Where(x => x.Operand is Mono.Cecil.Cil.Instruction)
            .Select(x => (Mono.Cecil.Cil.Instruction)x.Operand).Distinct()
            .ToDictionary(x => x, _ => generator.DefineLabel());
        var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(x => x.FieldType == typeof(OpCode)).Select(x => (OpCode)x.GetValue(null))
            .GroupBy(x => x.Value).ToDictionary(x => x.Key, x => x.First());
        var result = new List<CodeInstruction>();
        foreach (var instruction in spawner.Body.Instructions)
        {
            object operand = instruction.Operand;
            if (operand is Mono.Cecil.Cil.VariableDefinition local) operand = local.Index;
            else if (operand is ParameterDefinition parameter) operand = parameter.Index;
            else if (operand is Mono.Cecil.Cil.Instruction branch) operand = labels[branch];
            else if (operand is MethodReference member) operand = ProjectMember(member);
            var decoded = new CodeInstruction(opcodes[instruction.OpCode.Value], operand);
            if (labels.TryGetValue(instruction, out var label)) decoded.labels.Add(label);
            result.Add(decoded);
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
        else if (member.DeclaringType.FullName == "UnityEngine.Object" && !member.HasThis &&
            member.Name == "op_Inequality" && member.ReturnType.FullName == "System.Boolean" &&
            member.Parameters.Count == 2 && member.Parameters.All(x => x.ParameterType.FullName == "UnityEngine.Object"))
            return NotEqual;
        return member;
    }
}