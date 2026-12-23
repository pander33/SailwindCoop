using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2MarketRoute()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var awake = module.MainModule.Types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        Assert(awake.Body.Instructions.Any(i => i.OpCode.Code == Code.Newobj &&
            i.Operand is MethodReference ctor && ctor.DeclaringType.Name == "MarketSync" && ctor.Parameters.Count == 0),
            "the market projection must not require a Classic transport");
        var market = module.MainModule.Types.Single(t => t.Name == "MarketSync");
        var stock = market.Methods.Single(m => m.Name == "TickHost").Body.Instructions.ToList();
        int Call(string name) => stock.FindIndex(i => i.Operand is MethodReference method && method.Name == name);
        Assert(Call("TryApplyNativeMarketContinuation") >= 0 && Call("SendMod") > Call("TryApplyNativeMarketContinuation"),
            "the economy leader must apply the server's market clocks before it publishes stock");
        // The market and the Economy Overhaul adapter talk only to the server session.
        foreach (var type in module.MainModule.Types.Where(t => t.Name == "MarketSync" || t.Name == "MarketPatches" ||
            t.Name == "EconomyOverhaulCompat").SelectMany(t => t.NestedTypes.Concat(new[] { t })))
        {
            Assert(type.Fields.All(f => f.FieldType.Name != "CoopNet"), "a market keeps a Classic transport: " + type.Name);
            foreach (var method in type.Methods)
                Assert(method.Parameters.All(p => p.ParameterType.Name != "CoopNet") && (!method.HasBody ||
                    !method.Body.Instructions.Any(i => i.Operand is MethodReference called &&
                        (called.DeclaringType.Name == "CoopNet" || called.ReturnType.Name == "CoopNet"))),
                    "a market path reaches the Classic transport: " + type.Name + "." + method.Name);
        }
    }
}
