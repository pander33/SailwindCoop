using System;
using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyLeopardCutterClientWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var leopard = plugin.MainModule.GetType("SailwindCoop.Sync.LeopardCompat");
        MethodDefinition Method(string name) => leopard.Methods.Single(m => m.Name == name);
        bool Calls(string method, string target) => Method(method).Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == target);
        Assert(Calls("ApplyClientCutterPose", "AcceptPose") && Calls("ApplyClientCutterPose", "get_Known") &&
            !Calls("ApplyClientCutterPose", "ApplyClientCutter") && !Calls("ApplyClientCutterPose", "EnsureCutter"),
            "unreliable pose must not activate or instantiate a cutter on an observer");
        Assert(Calls("ApplyConfirmedCutter", "ApplyTransition") && Calls("ApplyConfirmedCutter", "ApplySnapshot") &&
            Calls("ApplyConfirmedCutter", "ApplyClientCutter"), "only confirmed reliable lifecycle projects active state");
        Assert(Calls("HandleOnClient", "ReplayPending") && Calls("ReplayPending", "ApplyPendingMessage") &&
            Calls("OnCloneCreated", "ReplayPending") && Calls("TickClientCutter", "ApplyClientCutter"),
            "reliable state must survive absent local body and be replayed when it is available");
        Assert(Calls("PreCutterLaunch", "SimulatesLeopard") && Calls("PreCutterHoist", "SimulatesLeopard") &&
            Calls("PostCutterToggle", "SimulatesLeopard") && Calls("HandleOnHost", "SimulatesLeopard") &&
            Calls("SimulatesLeopard", "SimulatesBoat") && Calls("SimulatesLeopard", "IsHandoverAwaitingSnapshot"), "native and forwarded actions must require the current hull simulator");
        Assert(Calls("TrySendInitialSnapshot", "BroadcastCutterToggle") && Calls("BroadcastCutterToggle", "NextWireTick") &&
            Calls("TickHostCutter", "NextWireTick"),
            "first reliable cutter lifecycle cut must include transition timing even when hoisted");
    }
}