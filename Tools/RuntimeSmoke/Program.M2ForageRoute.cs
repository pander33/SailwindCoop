using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ForageRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "ForageSync");
        var awake = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        var ctor = awake.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Single(m => m.DeclaringType.FullName == type.FullName && m.Name == ".ctor");
        MethodDefinition Find(string name) => type.Methods.Single(m => m.Name == name);
        static bool Calls(MethodDefinition method, string owner, string name) =>
            method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Any(m => m.DeclaringType.Name == owner && m.Name == name);
        Assert(ctor.Parameters.Count == 0 &&
            Calls(Find("get_CanUseClassicHost"), "CoopBehaviour", "get_HasDedicatedSceneOrTransition") &&
            Calls(Find("get_CanUseClassicHost"), "CoopNet", "IsP2PHost"),
            "live forage must not carry a Classic host, and an explicit compatibility route may not shadow WorldServer");
        var local = Find("OnLocalTaken");
        Assert(Calls(local, "SessionGateway", "Send") &&
            Calls(local, "ItemSync", "NotifyFirstNativeCoconutPickup") &&
            Calls(local, "ItemSync", "NotifyClientAuthored"),
            "normal withdrawal still publishes the original authoring/cooldown callbacks");
        var remote = Find("OnForageTaken");
        Assert(Calls(remote, "CoopBehaviour", "get_PacketDiagnosticRole") &&
            Calls(remote, "ForagePatches", "SetCooldown") &&
            Calls(remote, "ForagePatches", "RemoveSpawned") &&
            Calls(Find("SendBaseline"), "ForageSync", "get_CanUseClassicHost"),
            "remote replay and no-spot diagnostics stay on their corresponding paths");
    }
}