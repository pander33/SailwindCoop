using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ShipyardComposition()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = assembly.MainModule;
        var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
        var yard = module.GetType("SailwindCoop.Sync.ShipyardSync");
        MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(method => method.Name == name);
        bool Calls(MethodDefinition method, string type, string name) => method.Body.Instructions.Any(
            instruction => instruction.Operand is MethodReference call && call.DeclaringType.Name == type &&
                           call.Name == name);

        var compose = Find(coop, "Awake").Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Single(call => call.DeclaringType.Name == "ShipyardSync" && call.Name == ".ctor");
        Assert(compose.Parameters.Count == 0 && yard.Methods.Any(m => m.IsConstructor &&
                   m.Parameters.Count == 2 && m.Parameters[0].ParameterType.Name == "CoopNet"),
            "production refits must start without a Classic carrier, while the explicit legacy constructor remains");

        var classic = Find(yard, "get_ClassicTransport");
        var relay = Find(yard, "BroadcastRefit");
        var ready = Find(yard, "get_RefitWorldReady");
        Assert(Calls(classic, "CoopBehaviour", "get_HasDedicatedSceneOrTransition") &&
               Calls(ready, "ShipyardSync", "get_Connected") &&
               Calls(Find(yard, "get_Connected"), "SessionGateway", "IsConnected") &&
               Calls(relay, "SessionGateway", "get_IsDedicatedPlaying") &&
               Calls(relay, "SessionGateway", "Send") && Calls(relay, "ShipyardSync", "get_ClassicHost") &&
               Calls(Find(yard, "SendBaseline"), "ShipyardSync", "get_ClassicHost") &&
               Calls(Find(yard, "RequestDedicatedPurchase"), "DedicatedClientSession", "Send"),
            "admission, refit fanout, ownership and legacy baseline must use their exact routes");
    }
}