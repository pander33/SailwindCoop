using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;

internal static partial class Program
{
    internal static void RunRadRefinementsTests()
    {
        Test("installed native hatchet tracks the exact return values of its own Instantiate call", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var native = save.Assembly.GetType("ShipItemAxe", true).GetMethod("ChopItem", AnyMember);
                var input = PatchProcessor.GetOriginalInstructions(native);
                var patch = plugin.GetType("SailwindCoop.Sync.ItemOperationPatches", true)
                    .GetMethod("CaptureNativeChopCreations", AnyMember);
                var output = ((IEnumerable<CodeInstruction>)patch.Invoke(null, new object[] { input })).ToList();
                bool Call(CodeInstruction i, string name) => i.operand is MethodInfo m && m.Name == name;
                int clone = output.FindIndex(i => Call(i, "Instantiate"));
                Assert(output.Count == input.Count + 1 && clone >= 0 && Call(output[clone + 1], "TrackChopProduct") &&
                    output.FindIndex(i => Call(i, "RegisterToSave")) > clone + 1 &&
                    output.FindIndex(i => Call(i, "DestroyItem")) > clone + 1, "wrong or missing native clone witness");
            }));
        string modernRad = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_RAD_111_DLL");
        string olderRad = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_RAD_110_DLL");
        if (!string.IsNullOrEmpty(modernRad) && !string.IsNullOrEmpty(olderRad))
            Test("released RadRefinements 1.11.0 leaves chopping to the native hatchet; 1.10.0 has a separate knife", () =>
            {
                using var modern = AssemblyDefinition.ReadAssembly(modernRad);
                using var older = AssemblyDefinition.ReadAssembly(olderRad);
                Assert(modern.MainModule.GetType("RadRefinements.KnifeWood") == null, "unexpected knife override in 1.11.0");
                var body = older.MainModule.GetType("RadRefinements.KnifeWood").Methods.Single(m => m.Name == "CutContainer").Body.Instructions;
                Assert(body.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_S && Convert.ToInt32(i.Operand) == 71) &&
                    body.Any(i => i.Operand is MethodReference m && m.Name == "RegisterToSave") &&
                    body.Any(i => i.Operand is MethodReference m && m.Name == "DestroyItem"), "1.10.0 knife contract changed");
            });
    }
}
