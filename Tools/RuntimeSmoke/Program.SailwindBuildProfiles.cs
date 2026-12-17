using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyNativeSailwindBuildUsage()
    {
        using (var a = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) =>
                a.MainModule.Types.Single(x => x.Name == type).Methods.Single(x => x.Name == name);
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == name);
            var initialize = Find("NativeSailwindBuild", "Initialize");
            Assert(Find("Plugin", "Awake").Body.Instructions.Any(i => i.Operand is MethodReference r &&
                r.Name == "Initialize" && r.DeclaringType.Name == "NativeSailwindBuild") &&
                Calls(initialize, "OpenRead") && Calls(initialize, "get_ModuleVersionId") && Calls(initialize, "FindClient") &&
                !Calls(Find("NativeSailwindBuild", "Supports"), "Initialize"),
                "the production path reads only during startup and matches both the loaded module and disk bytes");
            var warehouse = Find("AuthoritativeCargoTradePatches", "CanUseVanillaCheckout");
            Assert(warehouse.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == "Supports" &&
                r.DeclaringType.Name == "NativeSailwindBuild") && !Calls(warehouse, "OpenRead"),
                "warehouse checkout uses the independently qualified and once-cached native profile");
            var verified = Find("PaidCartNativeHooks", "VerifiedGame");
            var transpile = Find("PaidCartNativeHooks", "Transpile");
            Assert(Calls(verified, "Supports") && !Calls(verified, "OpenRead") && Calls(transpile, "VerifiedGame") &&
                Calls(transpile, "Add") && Calls(transpile, "Remove"),
                "the guarded cart path checks its cached profile and only accepts a matching native payment shape");
            var end = Find("PaidCartNativeHooks", "End").Body.Instructions.ToList();
            int placed = end.FindIndex(i => i.Operand is MethodReference r && r.Name == "Placed");
            int finish = end.FindIndex(i => i.Operand is MethodReference r && r.Name == "Finish");
            Assert(placed > 1 && finish > placed && end.Take(placed).Any(i =>
                i.OpCode.Code == Code.Ldarg_1 && i.Next.OpCode.FlowControl == FlowControl.Cond_Branch),
                "a native exception excludes actual placement from payment and success projection");
        }
    }
}
