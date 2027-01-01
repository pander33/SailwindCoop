using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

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
               Calls(request, "SessionGateway", "IsBubbleLeader") && Calls(request, "SessionGateway", "SenderNetId") &&
               all.SelectMany(t => t.Methods).Any(m => m.HasBody && Calls(m, "CoopBehaviour", "IsCurrentDedicatedDispatch")) &&
               Calls(Find(yard, "RequestDedicatedPurchase"), "DedicatedClientSession", "Send"),
            "admission and purchases must use the server route");

        // From the given instruction to the end of its straight run of code.
        bool SendsNext(MethodDefinition method, System.Func<Instruction, bool> start) => method.Body.Instructions
            .SkipWhile(i => !start(i)).TakeWhile(i => i.OpCode.FlowControl != FlowControl.Branch && i.OpCode.FlowControl != FlowControl.Return)
            .Any(i => i.Operand is MethodReference call && call.DeclaringType.Name == "SessionGateway" && call.Name == "Send");
        bool NewGeneration(Instruction i) => i.Operand is MethodReference call &&
            call.DeclaringType.Name == "BoatGenerationBook" && call.Name == "Next";
        bool NewRequest(Instruction i) => i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.Name == "RefitRequestMsg";
        var commit = Find(yard, "CommitLocal");
        Assert(SendsNext(commit, NewGeneration), "the leader must send its own refit to the crew");
        Assert(commit.Body.Instructions.SkipWhile(i => !NewRequest(i)).Any(i => i.Operand is MethodReference call &&
                   call.DeclaringType.Name == "SessionGateway" && call.Name == "Send"),
            "a follower must send its refit to the leader");
        Assert(Calls(request,"ShipyardSync","StageDelegatedRefit") && !request.Body.Instructions.Any(NewGeneration) &&
            Calls(request,"SessionGateway","Send") &&
            Calls(Find(yard,"TrySettleDelegatedRefit"),"BoatGenerationBook","Set"),
            "the leader sends the resulting proposal, then adopts its generation only on the matching server commit");
        Assert(Find(yard, "Copy").Body.Instructions.Count(i => i.Operand is MemberReference member && member.Name.EndsWith("ModRig")) == 2,
            "a refit must carry the mod rig");
    }
}