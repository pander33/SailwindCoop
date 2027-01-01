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
            Calls("OnCloneCreated", "ReplayPending") && Calls("TickClientCutter", "EnsureConfirmedCutterProjected"),
            "reliable state must survive absent local body and be replayed when it is available");
        Assert(Calls("PreCutterLaunch", "SimulatesLeopard") && Calls("PreCutterHoist", "SimulatesLeopard") &&
            Calls("PostCutterToggle", "SimulatesLeopard") && Calls("HandleOnHost", "SimulatesLeopard") &&
            Calls("SimulatesLeopard", "SimulatesBoat") && Calls("SimulatesLeopard", "IsHandoverAwaitingSnapshot"), "native and forwarded actions must require the current hull simulator");
        Assert(Calls("TrySendInitialSnapshot", "BroadcastCutterToggle") && Calls("BroadcastCutterToggle", "NextWireTick") &&
            Calls("TickHostCutter", "NextWireTick"),
            "first reliable cutter lifecycle cut must include transition timing even when hoisted");
        Assert(Calls("Tick", "EnsureConfirmedCutterProjected") && Calls("TrySendInitialSnapshot", "TryCaptureCutterPose") && Calls("BroadcastCutterToggle", "TryCaptureCutterPose"),
            "promotion must wait for confirmed cutter projection and never publish an absent active body");
        Assert(Calls("PreTrapdoorActivate", "SimulatesLeopard") && Calls("PreCarriageActivate", "SimulatesLeopard") && Calls("PreCannonActivate", "SimulatesLeopard") && Calls("PreCarriageMove", "SimulatesLeopard") && Calls("PreCannonFire", "SimulatesLeopard") && Calls("PostCarriageMove", "SimulatesLeopard") && Calls("PostCannonFire", "SimulatesLeopard"),
            "local mutations and state publication must require granted hull simulation");
        Assert(Calls("HandleOnHost", "HandleGunportToggleRequest") && Calls("HandleGunportToggleRequest", "OnActivate") && Calls("HandleGunportToggleRequest", "ToggleCloneGunportGroup") && Calls("HandleGunportToggleRequest", "Send"),
            "forwarded guest requests must publish actual gunport state for canonical and clone paths even when projection callbacks are suppressed");
        Assert(Calls("BroadcastCutterToggle", "TryClear") && Calls("BroadcastCutterToggle", "Reset"),
            "successful authoritative local cutter transitions supersede completed inherited cuts before initial snapshot");
    }
}