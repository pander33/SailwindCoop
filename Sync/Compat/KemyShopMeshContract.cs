using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    // Released vendor assemblies and one display-mesh copy. The shop, sink, pump and leveler
    // code is the same in 1.8.0 and 1.8.1. This does not interpret item IDs,
    // modify registered assets, or change world compatibility checks.
    internal static class KemyShopMeshContract
    {
        private sealed class Release
        {
            internal Version Version;
            internal Guid Module;
            internal int Bytes;
            internal string Digest;
        }

        private static readonly Release[] Releases =
        {
            new Release { Version = new Version(1, 8, 0), Module = new Guid("07812805-e3c9-4420-80f5-02015afd2d15"), Bytes = 96768,
                Digest = "D7CC02551FB573BCA29115ACDDFB94457B7F33AA1A1B19FF91C49D5A39DAA53A" },
            new Release { Version = new Version(1, 8, 1), Module = new Guid("466fef64-be31-49b9-9402-3949eeae8e81"), Bytes = 103424,
                Digest = "3C0E3AA3FC04AF33BFDF299E799B4D2A1D1EB5E52E7B27E143150721355E1841" },
        };

        internal static bool IsReleasedBuild(Version version, Guid module, string path)
        {
            var release = Array.Find(Releases, r => r.Version.Equals(version) && r.Module == module);
            if (release == null || string.IsNullOrEmpty(path)) return false;
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length != release.Bytes) return false;
                using (var digest = SHA256.Create())
                    return BitConverter.ToString(digest.ComputeHash(stream)).Replace("-", "") == release.Digest;
            }
        }

        // Harmony can add label aliases and represent locals by either numbers or LocalBuilders.
        // Match the native producers/consumers, not instruction offsets or label names.
        internal static bool TryUseSharedMesh(IReadOnlyList<CodeInstruction> body, Type gameObject, Type meshFilter,
            out List<CodeInstruction> rewritten)
        {
            rewritten = null;
            const BindingFlags propertyFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var mesh = meshFilter.GetProperty("mesh", propertyFlags);
            var shared = meshFilter.GetProperty("sharedMesh", propertyFlags);
            var get = mesh?.GetGetMethod();
            var set = mesh?.GetSetMethod();
            var getShared = shared?.GetGetMethod();
            var setShared = shared?.GetSetMethod();
            if (get == null || set == null || getShared == null || setShared == null ||
                mesh.PropertyType != shared.PropertyType)
                return false;

            var relevant = new List<int>();
            int getter = -1, setter = -1;
            for (int i = 0; i < body.Count; i++)
            {
                var instruction = body[i];
                if (Equals(instruction.operand, get))
                {
                    if (getter >= 0 || instruction.opcode != OpCodes.Callvirt) return false;
                    getter = relevant.Count;
                }
                if (Equals(instruction.operand, set))
                {
                    if (setter >= 0 || instruction.opcode != OpCodes.Callvirt) return false;
                    setter = relevant.Count;
                }
                if (instruction.opcode != OpCodes.Nop) relevant.Add(i);
            }
            if (getter < 14 || setter != getter + 1 || setter + 1 >= relevant.Count) return false;

            CodeInstruction At(int index) => body[relevant[index]];
            int start = getter - 14;
            int destination = Local(At(getter - 2), store: false);
            int source = Local(At(getter - 1), store: false);
            int node = Local(At(start), store: false);
            int condition = Local(At(getter - 5), store: true);
            var skip = At(getter - 3);
            // display = newNode.AddComponent<MeshFilter>(); source = prefab.GetComponent<MeshFilter>();
            // if (source != null) display.mesh = source.mesh;
            if (node < 0 || destination < 0 || source < 0 || condition < 0 ||
                node == destination || node == source || destination == source || condition == source || condition == destination || condition == node ||
                !IsComponentCall(At(start + 1), gameObject, "AddComponent", meshFilter) ||
                Local(At(start + 2), store: true) != destination ||
                !IsPrefabArgument(At(start + 3)) ||
                !IsComponentCall(At(start + 4), gameObject, "GetComponent", meshFilter) ||
                Local(At(start + 5), store: true) != source ||
                Local(At(start + 6), store: false) != source ||
                At(start + 7).opcode != OpCodes.Ldnull ||
                !IsUnityNotEqual(At(start + 8), gameObject.BaseType) ||
                Local(At(getter - 4), store: false) != condition ||
                (skip.opcode != OpCodes.Brfalse && skip.opcode != OpCodes.Brfalse_S) ||
                !(skip.operand is Label continuation) ||
                Local(At(setter + 1), store: false) != node)
                return false;

            int lastNodeAssignment = start - 1;
            while (lastNodeAssignment > 0 && Local(At(lastNodeAssignment), store: true) != node)
                lastNodeAssignment--;
            if (lastNodeAssignment <= 0 ||
                At(lastNodeAssignment - 1).opcode != OpCodes.Newobj ||
                !(At(lastNodeAssignment - 1).operand is ConstructorInfo creation) ||
                creation.DeclaringType != gameObject || creation.GetParameters().Length != 1 ||
                creation.GetParameters()[0].ParameterType != typeof(string))
                return false;

            bool skipsBoth = false;
            for (int i = relevant[setter] + 1; i <= relevant[setter + 1]; i++)
                if (body[i].labels.Contains(continuation)) skipsBoth = true;
            if (!skipsBoth) return false;

            // Both accessors have the same instance and stack signatures. Change only the
            // operands on copies of those two instructions; preserve every label/block marker.
            rewritten = new List<CodeInstruction>(body);
            rewritten[relevant[getter]] = new CodeInstruction(At(getter)) { operand = getShared };
            rewritten[relevant[setter]] = new CodeInstruction(At(setter)) { operand = setShared };
            return true;
        }

        private static bool IsComponentCall(CodeInstruction instruction, Type gameObject, string name, Type component)
            => instruction.opcode == OpCodes.Callvirt && instruction.operand is MethodInfo method &&
                method.DeclaringType == gameObject && method.Name == name && !method.IsStatic &&
                method.IsGenericMethod && method.ReturnType == component &&
                method.GetGenericArguments().Length == 1 && method.GetGenericArguments()[0] == component &&
                method.GetParameters().Length == 0;

        private static bool IsUnityNotEqual(CodeInstruction instruction, Type unityObject)
            => instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo method &&
                method.DeclaringType == unityObject && method.Name == "op_Inequality" && method.IsStatic &&
                method.ReturnType == typeof(bool) && method.GetParameters().Length == 2 &&
                method.GetParameters()[0].ParameterType == unityObject && method.GetParameters()[1].ParameterType == unityObject;

        private static bool IsPrefabArgument(CodeInstruction instruction)
            => (instruction.opcode == OpCodes.Ldarg || instruction.opcode == OpCodes.Ldarg_S) &&
                Index(instruction.operand) == 4;

        private static int Local(CodeInstruction instruction, bool store)
        {
            var op = instruction.opcode;
            if (op == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0)) return 0;
            if (op == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1)) return 1;
            if (op == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2)) return 2;
            if (op == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3)) return 3;
            return (op == (store ? OpCodes.Stloc : OpCodes.Ldloc) ||
                    op == (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S))
                ? Index(instruction.operand) : -1;
        }

        private static int Index(object operand)
        {
            if (operand is LocalVariableInfo variable) return variable.LocalIndex;
            if (operand is ParameterInfo parameter) return parameter.Position;
            if (operand is int index) return index;
            if (operand is ushort wide) return wide;
            if (operand is short shortIndex) return shortIndex;
            if (operand is byte byteIndex) return byteIndex;
            return -1;
        }
    }
}
