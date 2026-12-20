using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    // One released Better Fishing 1.7.2 assembly and one shop display-mesh copy.
    // Keeps AddShopItems.MakeShopItem from mutating registered prefab meshes in place
    // without interpreting item IDs or altering the Classic world compatibility check.
    internal static class BetterFishingShopMeshContract
    {
        internal static bool IsReleasedBuild(Version version, Guid module, string path)
        {
            if (!BetterFishingPrefabAliases.Version172.Equals(version) ||
                module != BetterFishingPrefabAliases.Module172 ||
                string.IsNullOrEmpty(path) ||
                !File.Exists(path))
                return false;
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length != BetterFishingPrefabAliases.AssemblyLength172) return false;
                using (var digest = SHA256.Create())
                    return BitConverter.ToString(digest.ComputeHash(stream)).Replace("-", "") ==
                        BetterFishingPrefabAliases.AssemblySha256172;
            }
        }

        // Harmony can add label aliases and represent locals by either numbers or LocalBuilders.
        // Match the native producers/consumers, not instruction offsets or label names.
        internal static bool TryUseSharedShopMesh(IReadOnlyList<CodeInstruction> body, Type gameObject, Type meshFilter,
            out List<CodeInstruction> rewritten)
        {
            rewritten = null;
            if (body == null || gameObject == null || meshFilter == null) return false;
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
            if (getter < 6 || setter != getter + 1 || setter + 1 >= relevant.Count) return false;

            CodeInstruction At(int index) => body[relevant[index]];
            int start = getter - 6;
            int node = Local(At(start), store: false);
            int display = Local(At(start + 2), store: true);
            // display = newNode.AddComponent<MeshFilter>();
            // display.mesh = go.GetComponent<MeshFilter>().mesh;
            // newNode.AddComponent<MeshRenderer>();
            if (node < 0 || display < 0 || node == display ||
                At(getter).labels.Count > 0 || At(setter).labels.Count > 0 ||
                !IsComponentCall(At(start + 1), gameObject, "AddComponent", meshFilter) ||
                Local(At(start + 3), store: false) != display ||
                !IsPrefabArgument(At(start + 4)) ||
                !IsComponentCall(At(start + 5), gameObject, "GetComponent", meshFilter) ||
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
