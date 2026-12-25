using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // Scans SailwindCoop.dll (excluding third-party Compat adapters) for direct Harmony
    // PatchHookCatalog.Install/InstallAny, AccessTools.Method/DeclaredMethod/Field/DeclaredField/FieldRefAccess,
    // and Type.GetMethod/GetField lookups targeting Assembly-CSharp or Crest, and verifies
    // every target exists on the installed game binaries with matching DeclaredOnly & parameter signatures.
    private static void VerifyHarmonyTargetAudit(string gameAssemblyPath)
    {
        string managedDir = Path.GetDirectoryName(gameAssemblyPath);
        string crestPath = Path.Combine(managedDir, "Crest.dll");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        using var game = AssemblyDefinition.ReadAssembly(gameAssemblyPath);
        using var crest = File.Exists(crestPath) ? AssemblyDefinition.ReadAssembly(crestPath) : null;

        var gameTypes = BuildGameTypeMap(game, crest);
        var missing = AuditPluginTargets(plugin.MainModule, gameTypes, out int methodsChecked, out int fieldsChecked);
        Assert(methodsChecked >= 120 && fieldsChecked >= 200,
            $"Harmony target audit covered unexpectedly few targets: methods={methodsChecked}, fields={fieldsChecked}");
        Assert(missing.Count == 0,
            "Broken Harmony/reflection targets against installed game:\n  " + string.Join("\n  ", missing));

        // Self-test 1: removing BoatMass's tick method must immediately fail the audit.
        var boatMass = game.MainModule.GetType("BoatMass");
        var tick = boatMass.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.Parameters.Count == 0)
            ?? boatMass.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0);
        Assert(tick != null, "Expected BoatMass tick method in installed Assembly-CSharp.dll");
        boatMass.Methods.Remove(tick);
        try
        {
            var mutatedMissing = AuditPluginTargets(plugin.MainModule, gameTypes, out _, out _);
            Assert(mutatedMissing.Any(entry => entry.Contains("BoatMass") && entry.Contains("BoatActivityPatches")),
                "Harmony target audit failed to detect a removed BoatMass tick method.");
        }
        finally
        {
            boatMass.Methods.Add(tick);
        }

        // Self-test 2: changing a parameter type on a parameterized PatchHookCatalog.Install target must fail.
        var switcher = game.MainModule.GetType("BoatHorizonPerformanceSwitcher");
        var setHidden = switcher.Methods.Single(m => m.Name == "SetHidden");
        var origParamType = setHidden.Parameters[1].ParameterType;
        setHidden.Parameters[1].ParameterType = game.MainModule.TypeSystem.Int32;
        try
        {
            var mutatedMissing = AuditPluginTargets(plugin.MainModule, gameTypes, out _, out _);
            Assert(mutatedMissing.Any(entry => entry.Contains("BoatHorizonPerformanceSwitcher::SetHidden")),
                "Harmony target audit failed to detect a changed parameter signature on SetHidden.");
        }
        finally
        {
            setHidden.Parameters[1].ParameterType = origParamType;
        }
    }

    private static Dictionary<string, TypeDefinition> BuildGameTypeMap(AssemblyDefinition game, AssemblyDefinition crest)
    {
        var map = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        foreach (var t in game.MainModule.GetTypes()) map[t.FullName] = t;
        if (crest != null)
            foreach (var t in crest.MainModule.GetTypes()) map[t.FullName] = t;
        return map;
    }

    private static bool HasGameMethod(Dictionary<string, TypeDefinition> gameTypes,
        string typeName, string methodName, bool declaredOnly, string[] expectedParamTypes)
    {
        if (!gameTypes.TryGetValue(typeName, out var cur)) return false;
        while (cur != null)
        {
            foreach (var m in cur.Methods)
            {
                if (m.Name != methodName || m.IsAbstract) continue;
                if (expectedParamTypes == null) return true;
                if (m.Parameters.Count != expectedParamTypes.Length) continue;
                bool match = true;
                for (int p = 0; p < expectedParamTypes.Length; p++)
                {
                    if (!string.Equals(m.Parameters[p].ParameterType.FullName, expectedParamTypes[p], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return true;
            }
            if (declaredOnly) return false;
            cur = cur.BaseType != null && gameTypes.TryGetValue(cur.BaseType.FullName, out var parent) ? parent : null;
        }
        return false;
    }

    private static bool HasGameField(Dictionary<string, TypeDefinition> gameTypes,
        string typeName, string fieldName, bool declaredOnly = false)
    {
        if (!gameTypes.TryGetValue(typeName, out var cur)) return false;
        while (cur != null)
        {
            if (cur.Fields.Any(f => f.Name == fieldName)) return true;
            if (declaredOnly) return false;
            cur = cur.BaseType != null && gameTypes.TryGetValue(cur.BaseType.FullName, out var parent) ? parent : null;
        }
        return false;
    }

    private static List<string> AuditPluginTargets(ModuleDefinition plugin,
        Dictionary<string, TypeDefinition> gameTypes, out int methodsChecked, out int fieldsChecked)
    {
        methodsChecked = 0;
        fieldsChecked = 0;
        var missing = new List<string>();

        foreach (var type in plugin.GetTypes())
        {
            if (type.FullName.IndexOf("Compat", StringComparison.Ordinal) >= 0) continue;
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                var il = method.Body.Instructions;
                var skipIndices = new HashSet<int>();
                for (int i = 0; i < il.Count; i++)
                {
                    if (skipIndices.Contains(i)) continue;
                    if (!(il[i].Operand is MethodReference call)) continue;
                    string owner = call.DeclaringType.Name;
                    string name = call.Name;

                    // 1. AccessTools.FieldRefAccess<T, F>("field")
                    if (owner == "AccessTools" && name == "FieldRefAccess" &&
                        call is GenericInstanceMethod gim && gim.GenericArguments.Count == 2)
                    {
                        string targetType = gim.GenericArguments[0].FullName;
                        if (gameTypes.ContainsKey(targetType) && i > 0 && il[i - 1].OpCode.Code == Code.Ldstr)
                        {
                            string fieldName = (string)il[i - 1].Operand;
                            fieldsChecked++;
                            if (!HasGameField(gameTypes, targetType, fieldName))
                                missing.Add($"FieldRefAccess {targetType}::{fieldName} in {type.Name}.{method.Name}");
                        }
                        continue;
                    }

                    // 2. PatchHookCatalog.Install(typeof(T), "Method", args, ...)
                    if (owner == "PatchHookCatalog" && name == "Install")
                    {
                        if (TryFindDirectTypeAndString(il, i, 64, out string targetType, out string methodName, out int afterName) &&
                            gameTypes.ContainsKey(targetType))
                        {
                            TryExtractTypeArray(il, afterName, i, out var paramTypes);
                            methodsChecked++;
                            if (!HasGameMethod(gameTypes, targetType, methodName, declaredOnly: true, paramTypes))
                                missing.Add($"PatchHookCatalog.Install {FormatSig(targetType, methodName, paramTypes)} in {type.Name}.{method.Name}");
                        }
                        continue;
                    }

                    // 3. PatchHookCatalog.InstallAny(typeof(T), new[] { "A", "B" }, args, ...)
                    if (owner == "PatchHookCatalog" && name == "InstallAny")
                    {
                        if (TryFindInstallAny(il, i, 64, out string targetType, out var candidates, out int afterCandidates) &&
                            gameTypes.ContainsKey(targetType) && candidates.Count > 0)
                        {
                            TryExtractTypeArray(il, afterCandidates, i, out var paramTypes);
                            methodsChecked++;
                            if (!candidates.Any(c => HasGameMethod(gameTypes, targetType, c, declaredOnly: true, paramTypes)))
                                missing.Add($"PatchHookCatalog.InstallAny {targetType}::[{string.Join("|", candidates)}]({FormatParams(paramTypes)}) in {type.Name}.{method.Name}");
                        }
                        continue;
                    }

                    // 4. Direct Type.GetMethod/GetField and AccessTools.Method/DeclaredMethod/Field/DeclaredField
                    bool isDirectMethod = (owner == "Type" && name == "GetMethod") ||
                        (owner == "AccessTools" && (name == "Method" || name == "DeclaredMethod"));
                    bool isDirectField = (owner == "Type" && name == "GetField") ||
                        (owner == "AccessTools" && (name == "Field" || name == "DeclaredField"));
                    if (!isDirectMethod && !isDirectField) continue;

                    if (!TryFindDirectTypeAndString(il, i, 48, out string directType, out string memberName, out int afterMember) ||
                        !gameTypes.ContainsKey(directType))
                        continue;

                    bool declaredOnly = (owner == "AccessTools" && (name == "DeclaredMethod" || name == "DeclaredField")) ||
                        (owner == "Type" && HasDeclaredOnlyBindingFlag(il, afterMember, i, call));

                    if (isDirectField)
                    {
                        fieldsChecked++;
                        if (!HasGameField(gameTypes, directType, memberName, declaredOnly))
                            missing.Add($"Field {directType}::{memberName} in {type.Name}.{method.Name}");
                    }
                    else
                    {
                        string[] paramTypes = null;
                        if (call.Parameters.Any(p => p.ParameterType.FullName == "System.Type[]"))
                            TryExtractTypeArray(il, afterMember, i, out paramTypes);

                        bool primaryExists = HasGameMethod(gameTypes, directType, memberName, declaredOnly, paramTypes);
                        // Support arbitrary N-way `A ?? B ?? C` fallback chains on the same type.
                        var chain = new List<MethodCandidate> { new MethodCandidate(memberName, declaredOnly, paramTypes) };
                        int cursor = i;
                        while (TryFindFallbackMethodOnSameType(il, cursor, directType,
                            out int fbIndex, out string fbName, out bool fbDeclared, out var fbParams))
                        {
                            skipIndices.Add(fbIndex);
                            chain.Add(new MethodCandidate(fbName, fbDeclared, fbParams));
                            cursor = fbIndex;
                        }
                        methodsChecked++;
                        if (chain.Count > 1)
                        {
                            if (!primaryExists && !chain.Skip(1).Any(c => HasGameMethod(gameTypes, directType, c.Name, c.DeclaredOnly, c.Params)))
                                missing.Add($"Method {directType}::[{string.Join("|", chain.Select(c => c.Name))}] in {type.Name}.{method.Name}");
                        }
                        else if (!primaryExists)
                        {
                            missing.Add($"Method {FormatSig(directType, memberName, paramTypes)} in {type.Name}.{method.Name}");
                        }
                    }
                }
            }
        }
        return missing;
    }

    private static string FormatParams(string[] paramTypes) => paramTypes == null ? "*" : string.Join(",", paramTypes);
    private static string FormatSig(string type, string method, string[] paramTypes) => $"{type}::{method}({FormatParams(paramTypes)})";

    private static bool IsGetTypeFromHandle(Instruction i)
        => i.Operand is MethodReference mr && mr.Name == "GetTypeFromHandle" && mr.DeclaringType.Name == "Type";

    private static bool IsTargetLookupCall(Instruction i)
        => i.Operand is MethodReference mr &&
           ((mr.DeclaringType.Name == "Type" && (mr.Name == "GetMethod" || mr.Name == "GetField" || mr.Name == "GetProperty" || mr.Name == "GetConstructor")) ||
            (mr.DeclaringType.Name == "AccessTools" && (mr.Name == "Method" || mr.Name == "DeclaredMethod" || mr.Name == "Field" || mr.Name == "DeclaredField" ||
                mr.Name == "Property" || mr.Name == "DeclaredProperty" || mr.Name == "PropertyGetter" || mr.Name == "PropertySetter" ||
                mr.Name == "DeclaredPropertyGetter" || mr.Name == "DeclaredPropertySetter" || mr.Name == "Constructor" || mr.Name == "DeclaredConstructor")) ||
            (mr.DeclaringType.Name == "PatchHookCatalog" && (mr.Name == "Install" || mr.Name == "InstallAny" || mr.Name == "Inspect" || mr.Name == "InspectNames")));

    private static bool IsScanBarrier(Instruction i)
    {
        if (IsTargetLookupCall(i)) return true;
        var fc = i.OpCode.FlowControl;
        if (fc == FlowControl.Branch || fc == FlowControl.Cond_Branch || fc == FlowControl.Return || fc == FlowControl.Throw)
            return true;
        switch (i.OpCode.Code)
        {
            case Code.Pop:
            case Code.Stloc: case Code.Stloc_S: case Code.Stloc_0: case Code.Stloc_1: case Code.Stloc_2: case Code.Stloc_3:
            case Code.Stfld: case Code.Stsfld:
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadIntConst(Instruction i, out int value)
    {
        switch (i.OpCode.Code)
        {
            case Code.Ldc_I4_M1: value = -1; return true;
            case Code.Ldc_I4_0: value = 0; return true;
            case Code.Ldc_I4_1: value = 1; return true;
            case Code.Ldc_I4_2: value = 2; return true;
            case Code.Ldc_I4_3: value = 3; return true;
            case Code.Ldc_I4_4: value = 4; return true;
            case Code.Ldc_I4_5: value = 5; return true;
            case Code.Ldc_I4_6: value = 6; return true;
            case Code.Ldc_I4_7: value = 7; return true;
            case Code.Ldc_I4_8: value = 8; return true;
            case Code.Ldc_I4_S: value = Convert.ToInt32(i.Operand); return true;
            case Code.Ldc_I4: value = (int)i.Operand; return true;
            default: value = 0; return false;
        }
    }

    private static bool HasDeclaredOnlyBindingFlag(Mono.Collections.Generic.Collection<Instruction> il,
        int startIndex, int callIndex, MethodReference call)
    {
        if (!call.Parameters.Any(p => p.ParameterType.FullName == "System.Reflection.BindingFlags"))
            return false;
        for (int k = startIndex; k < callIndex; k++)
        {
            if (TryReadIntConst(il[k], out int flags) &&
                (flags & (int)BindingFlags.DeclaredOnly) != 0 &&
                (flags & (int)(BindingFlags.Instance | BindingFlags.Static)) != 0)
                return true;
        }
        return false;
    }

    private static bool TryFindDirectTypeAndString(Mono.Collections.Generic.Collection<Instruction> il,
        int callIndex, int maxBack, out string typeName, out string literal, out int afterLiteralIndex)
    {
        typeName = null;
        literal = null;
        afterLiteralIndex = -1;
        int start = Math.Max(0, callIndex - maxBack);
        for (int j = callIndex - 1; j >= start; j--)
        {
            if (IsScanBarrier(il[j])) return false;
            if (il[j].OpCode.Code == Code.Ldtoken && il[j].Operand is TypeReference tr &&
                j + 2 < callIndex && IsGetTypeFromHandle(il[j + 1]) && il[j + 2].OpCode.Code == Code.Ldstr)
            {
                typeName = tr.FullName;
                literal = (string)il[j + 2].Operand;
                afterLiteralIndex = j + 3;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindInstallAny(Mono.Collections.Generic.Collection<Instruction> il,
        int callIndex, int maxBack, out string typeName, out List<string> candidates, out int afterArrayIndex)
    {
        typeName = null;
        candidates = new List<string>();
        afterArrayIndex = -1;
        int start = Math.Max(0, callIndex - maxBack);
        int arrayStart = -1;
        int expectedLen = -1;
        for (int j = callIndex - 1; j >= start; j--)
        {
            if (IsScanBarrier(il[j])) return false;
            // Match `typeof(T), new string[N] { ... }`: ldtoken T; call GetTypeFromHandle; ldc.i4 N; newarr System.String
            if (il[j].OpCode.Code == Code.Ldtoken && il[j].Operand is TypeReference tr &&
                j + 3 < callIndex && IsGetTypeFromHandle(il[j + 1]) &&
                TryReadIntConst(il[j + 2], out int len) && len > 0 && len <= 16 &&
                il[j + 3].OpCode.Code == Code.Newarr && il[j + 3].Operand is TypeReference arrType &&
                arrType.FullName == "System.String")
            {
                typeName = tr.FullName;
                expectedLen = len;
                arrayStart = j + 4;
                break;
            }
        }
        if (arrayStart < 0) return false;
        int filled = 0;
        int k = arrayStart;
        for (; k < callIndex && filled < expectedLen; k++)
        {
            if (il[k].OpCode.Code == Code.Stelem_Ref)
            {
                if (k > arrayStart && il[k - 1].OpCode.Code == Code.Ldstr)
                    candidates.Add((string)il[k - 1].Operand);
                filled++;
            }
        }
        if (filled != expectedLen || candidates.Count == 0) return false;
        afterArrayIndex = k;
        return true;
    }

    private static bool TryExtractTypeArray(Mono.Collections.Generic.Collection<Instruction> il,
        int startIndex, int callIndex, out string[] paramTypes)
    {
        paramTypes = null;
        if (startIndex < 0 || startIndex >= callIndex) return false;
        for (int k = startIndex; k < callIndex; k++)
        {
            if (il[k].OpCode.Code == Code.Ldsfld && il[k].Operand is FieldReference fr &&
                fr.Name == "EmptyTypes" && fr.DeclaringType.Name == "Type")
            {
                paramTypes = Array.Empty<string>();
                return true;
            }
            if (il[k].Operand is MethodReference mr && mr.Name == "Empty" &&
                mr is GenericInstanceMethod gim && gim.GenericArguments.Count == 1 &&
                gim.GenericArguments[0].FullName == "System.Type")
            {
                paramTypes = Array.Empty<string>();
                return true;
            }
            if (il[k].OpCode.Code == Code.Newarr && il[k].Operand is TypeReference arrType &&
                arrType.FullName == "System.Type" && k > startIndex && TryReadIntConst(il[k - 1], out int len) &&
                len >= 0 && len <= 16)
            {
                var list = new List<string>(len);
                int filled = 0;
                for (int m = k + 1; m < callIndex && filled < len; m++)
                {
                    if (il[m].OpCode.Code == Code.Stelem_Ref)
                    {
                        if (m >= 2 && IsGetTypeFromHandle(il[m - 1]) &&
                            il[m - 2].OpCode.Code == Code.Ldtoken && il[m - 2].Operand is TypeReference pt)
                            list.Add(pt.FullName);
                        else
                            return false;
                        filled++;
                    }
                }
                if (filled == len)
                {
                    paramTypes = list.ToArray();
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    private static bool TryFindFallbackMethodOnSameType(Mono.Collections.Generic.Collection<Instruction> il,
        int callIndex, string typeName, out int fallbackIndex, out string fallbackName,
        out bool fallbackDeclaredOnly, out string[] fallbackParams)
    {
        fallbackIndex = -1;
        fallbackName = null;
        fallbackDeclaredOnly = false;
        fallbackParams = null;
        // C# `exprA ?? exprB` emits `dup; brtrue <end>` right after `exprA`.
        if (callIndex + 2 >= il.Count || il[callIndex + 1].OpCode.Code != Code.Dup ||
            (il[callIndex + 2].OpCode.Code != Code.Brtrue && il[callIndex + 2].OpCode.Code != Code.Brtrue_S))
            return false;
        if (!(il[callIndex + 2].Operand is Instruction endTarget)) return false;
        for (int k = callIndex + 3; k < il.Count && il[k] != endTarget; k++)
        {
            if (il[k].Operand is MethodReference mr &&
                ((mr.DeclaringType.Name == "Type" && mr.Name == "GetMethod") ||
                 (mr.DeclaringType.Name == "AccessTools" && (mr.Name == "Method" || mr.Name == "DeclaredMethod"))) &&
                TryFindDirectTypeAndString(il, k, 48, out string fbType, out string fbName, out int afterFb) &&
                fbType == typeName)
            {
                fallbackIndex = k;
                fallbackName = fbName;
                fallbackDeclaredOnly = (mr.DeclaringType.Name == "AccessTools" && mr.Name == "DeclaredMethod") ||
                    (mr.DeclaringType.Name == "Type" && HasDeclaredOnlyBindingFlag(il, afterFb, k, mr));
                if (mr.Parameters.Any(p => p.ParameterType.FullName == "System.Type[]"))
                    TryExtractTypeArray(il, afterFb, k, out fallbackParams);
                return true;
            }
        }
        return false;
    }

    private readonly struct MethodCandidate
    {
        internal readonly string Name;
        internal readonly bool DeclaredOnly;
        internal readonly string[] Params;
        internal MethodCandidate(string name, bool declaredOnly, string[] paramTypes)
        {
            Name = name;
            DeclaredOnly = declaredOnly;
            Params = paramTypes;
        }
    }
}
