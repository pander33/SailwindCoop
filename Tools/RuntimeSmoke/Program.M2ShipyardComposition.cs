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
        var all = yard.NestedTypes.Concat(new[] { yard }).ToArray();
        bool Classic(MemberReference member) => member != null && member.FullName.Contains("SailwindCoop.Net.CoopNet");
        Assert(compose.Parameters.Count == 0 && yard.Methods.Count(m => m.IsConstructor && !m.IsStatic) == 1 &&
               !all.SelectMany(t => t.Fields).Any(f => f.FieldType.Name == "CoopNet") &&
               !all.SelectMany(t => t.Methods).Any(m => m.HasBody && m.Body.Instructions.Any(i => Classic(i.Operand as MemberReference))) &&
               !yard.Methods.Any(m => m.Name == "SendBaseline" || m.Name == "RequestClassicRental"),
            "refits, purchases and rentals keep no Classic transport");

        var ready = Find(yard, "get_RefitWorldReady");
        var request = Find(yard, "OnRefitRequest");
        Assert(Calls(ready, "ShipyardSync", "get_Connected") &&
               Calls(Find(yard, "get_Connected"), "SessionGateway", "IsConnected") &&
               Calls(Find(yard, "CommitLocal"), "SessionGateway", "Send") &&
               Calls(request, "SessionGateway", "IsBubbleLeader") && Calls(request, "SessionGateway", "SenderNetId") &&
               Calls(request, "SessionGateway", "Send") &&
               all.SelectMany(t => t.Methods).Any(m => m.HasBody && Calls(m, "CoopBehaviour", "IsCurrentDedicatedDispatch")) &&
               Calls(Find(yard, "RequestDedicatedPurchase"), "DedicatedClientSession", "Send"),
            "admission, refit results and purchases must use the server route");
    }
}