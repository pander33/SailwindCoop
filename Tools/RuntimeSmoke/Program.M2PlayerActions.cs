using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2PlayerActions()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var awake = module.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        var knock = module.GetType("SailwindCoop.Sync.PlayerKnockdown");
        var item = module.GetType("SailwindCoop.Sync.ItemCatchSync");
        var sound = module.GetType("SailwindCoop.Sync.PlayerActionSoundSync");

        static bool Calls(MethodDefinition method, string type, string name) =>
            method.HasBody && method.Body.Instructions.Any(i => i.Operand is MethodReference called &&
                called.DeclaringType.Name == type && called.Name == name);
        static MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        foreach (var type in new[] { knock, item, sound })
        {
            Assert(awake.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Newobj &&
                i.Operand is MethodReference ctor && ctor.DeclaringType.FullName == type.FullName &&
                ctor.Parameters.Count == 0),
                type.Name + " production construction must not depend on Classic");
        }
        foreach (var type in new[] { knock, item })
        {
            Assert(type.Fields.All(field => field.FieldType.FullName != "SailwindCoop.Net.CoopNet") &&
                type.Methods.Where(m => m.IsConstructor).All(m => m.Parameters.Count == 0),
                type.Name + " retains a dead transport dependency");
        }
        Assert(Calls(Find(knock, "Tick"), "SessionGateway", "IsGameplayConnected") &&
            Calls(Find(item, "CanCatchNow"), "SessionGateway", "IsGameplayConnected") &&
            Calls(Find(item, "CanCatchNow"), "CoopBehaviour", "get_PlayingCoop"),
            "knockdown/catch retain their native path only after admitted gameplay");

        var notifyCalls = Find(sound, "NotifyLocal").Body.Instructions.Select(i => i.Operand)
            .OfType<MethodReference>().Select(m => m.Name).ToList();
        Assert(notifyCalls.IndexOf("NotifyLocalActionVisual") >= 0 &&
            notifyCalls.IndexOf("NotifyLocalActionVisual") < notifyCalls.IndexOf("TryGetLocalNetworkActor") &&
            notifyCalls.IndexOf("TryGetLocalNetworkActor") < notifyCalls.IndexOf("Send"),
            "native local action visuals run even when the network actor is not admitted");
        var outbound = Find(sound, "TryGetLocalNetworkActor");
        var incoming = Find(sound, "TryPrepareIncoming");
        Assert(Calls(outbound, "SessionGateway", "IsGameplayConnected") &&
            Calls(outbound, "SessionGateway", "LocalNetId") &&
            Calls(incoming, "SessionGateway", "IsGameplayConnected") &&
            Calls(incoming, "SessionGateway", "IsFromServer") &&
            Calls(incoming, "CoopNet", "IsP2PHost") &&
            Calls(Find(sound, "OnMessage"), "PlayerActionSoundSync", "TryPrepareIncoming"),
            "network audio requires current gameplay and verified ingress; optional Classic must be an actual host");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = asm.GetType(sound.FullName, true);
            var singleton = type.GetProperty("Instance");
            var previous = singleton.GetValue(null);
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var instance = coopType.GetProperty("Instance");
            var oldInstance = instance.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var session = FormatterServices.GetUninitializedObject(sessionType);
            coopType.GetProperty("Dedicated").SetValue(coop, session);
            var state = sessionType.GetProperty("State");
            var reconnect = coopType.GetField("_fastReconnectInFlight", Hidden);
            var soundMsg = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.PlayerSoundMsg", true));
            var getActor = type.GetMethod("TryGetLocalNetworkActor", BindingFlags.Static | BindingFlags.NonPublic);
            var prepare = type.GetMethod("TryPrepareIncoming", Hidden);
            try
            {
                foreach (var action in new[] { knock, item })
                    Assert(Activator.CreateInstance(asm.GetType(action.FullName, true)) != null,
                        action.Name + " must construct without supplying any network transport");
                var sync = Activator.CreateInstance(type);
                foreach (string phase in new[] { "Solo", "Connecting", "LoadingBootstrap", "WaitingCatchUp", "Playing",
                             "Failed", "Idle", "Solo" })
                {
                    bool solo = phase == "Solo";
                    instance.SetValue(null, solo ? null : coop);
                    state.SetValue(session, Enum.Parse(state.PropertyType, solo ? "Idle" : phase));
                    reconnect.SetValue(coop, phase == "Playing");
                    object[] args = { solo ? null : coop, 0u };
                    Assert(!(bool)getActor.Invoke(null, args) && (uint)args[1] == 0u &&
                        !(bool)prepare.Invoke(sync, new[] { soundMsg, null }),
                        "staged/unbound and detached callbacks cannot send or project sound at " + phase);
                }
            }
            finally
            {
                instance.SetValue(null, oldInstance);
                singleton.SetValue(null, previous);
            }
        });
    }
}
