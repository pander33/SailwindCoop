using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2NpcHorizonRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "NpcBoatPatches");
        var method = type.Methods.Single(m => m.Name == "PostDistanceCheck");
        var calls = method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToList();
        bool Calls(string owner, string name) =>
            calls.Any(m => m.DeclaringType.Name == owner && m.Name == name);
        Assert(!Calls("CoopBehaviour", "get_Net") &&
            Calls("CoopBehaviour", "get_Players") &&
            Calls("SessionGateway", "IsBubbleLeader") &&
            Calls("SessionGateway", "IsConnected") &&
            Calls("PlayerSync", "CollectRemotePositions"),
            "NPC horizon extension must use connected bubble authority and actual remote positions without a Classic carrier");
        Assert(calls.FindIndex(m => m.Name == "IsConnected") <
               calls.FindIndex(m => m.Name == "CollectRemotePositions"),
            "the native activation radius must not consult detached remote positions");
    }
}