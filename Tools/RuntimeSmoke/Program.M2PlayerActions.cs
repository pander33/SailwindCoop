using System;
using System.Collections;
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
        var music = module.GetType("SailwindCoop.Sync.CrewMusic");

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
        foreach (var type in new[] { knock, item, sound, music })
        {
            Assert(type.Fields.All(field => field.FieldType.FullName != "SailwindCoop.Net.CoopNet") &&
                type.Methods.Where(m => m.IsConstructor).All(m => m.Parameters.Count == 0),
                type.Name + " retains a dead transport dependency");
        }
        foreach (var type in new[] { sound, music })
        {
            Assert(type.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand).OfType<MethodReference>().All(m =>
                    m.DeclaringType.FullName != "SailwindCoop.Net.CoopNet" &&
                    !(m.DeclaringType.Name == "CoopBehaviour" && m.Name == "get_Net")),
                type.Name + " cannot relay a Classic peer or reach the retired transport");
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
            Calls(incoming, "SessionGateway", "LocalNetId") &&
            Calls(Find(sound, "OnMessage"), "PlayerActionSoundSync", "TryPrepareIncoming"),
            "native remote audio requires current gameplay, the WorldServer peer, and the self-echo filter");
        Assert(Calls(Find(music, "get_Active"), "SessionGateway", "IsGameplayConnected") &&
            Calls(Find(music, "Send"), "SessionGateway", "LocalNetId") &&
            Calls(Find(music, "Send"), "ItemSync", "TrySharedIdentity") &&
            Calls(Find(music, "Send"), "SessionGateway", "Send") &&
            Calls(Find(music, "Receive"), "SessionGateway", "IsFromServer") &&
            Calls(Find(music, "Receive"), "SessionGateway", "LocalNetId"),
            "crew instruments reuse the admitted route and shared item IDs; no adapter or asset changes");
        var service = module.GetType("SailwindCoop.WorldServer.CrewDomainService");
        foreach (string handler in new[] { "HandlePlayerSound", "HandleCrewNote" })
        {
            var path = Find(service, handler);
            Assert(Calls(path, "WorldServerHost", "BroadcastWithinBubbleInternal") &&
                path.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                    i.Operand is FieldReference field && field.Name == (handler == "HandlePlayerSound" ? "ActorNetId" : "Actor")),
                handler + " retains the WorldServer's authenticated actor and bubble scope");
        }

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
            var type = asm.GetType(sound.FullName, true);
            var crew = asm.GetType(music.FullName, true);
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
            soundMsg.GetType().GetField("ActorNetId").SetValue(soundMsg, 7u);
            var crewMsg = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.CrewNoteMsg", true));
            crewMsg.GetType().GetField("Actor").SetValue(crewMsg, 7u);
            crewMsg.GetType().GetField("Playing").SetValue(crewMsg, true);
            var noteKind = crewMsg.GetType().GetField("Kind");
            noteKind.SetValue(crewMsg, Enum.Parse(noteKind.FieldType, "Strike"));
            var playStates = (IDictionary)crew.GetField("ActorPlays", PrivateStatic).GetValue(null);
            var musicActive = crew.GetProperty("Active", PrivateStatic);
            var musicReceive = crew.GetMethod("Receive", PrivateStatic);
            var getActor = type.GetMethod("TryGetLocalNetworkActor", PrivateStatic);
            var prepare = type.GetMethod("TryPrepareIncoming", PrivateStatic);
            try
            {
                foreach (var action in new[] { knock, item })
                    Assert(Activator.CreateInstance(asm.GetType(action.FullName, true)) != null,
                        action.Name + " must construct without supplying any network transport");
                Activator.CreateInstance(type);
                Assert((bool)type.GetMethod("IsLoop", PrivateStatic).Invoke(null,
                    new[] { Enum.Parse(soundMsg.GetType().GetField("Kind").FieldType, "RodReel") }) &&
                    !(bool)type.GetMethod("IsLoop", PrivateStatic).Invoke(null,
                    new[] { Enum.Parse(soundMsg.GetType().GetField("Kind").FieldType, "Drink") }),
                    "keep loop edges on the reliable path, unlike one-shot sounds");
                foreach (string phase in new[] { "Solo", "Connecting", "LoadingBootstrap", "WaitingCatchUp", "Playing",
                             "Failed", "Idle", "Solo" })
                {
                    bool solo = phase == "Solo";
                    instance.SetValue(null, solo ? null : coop);
                    state.SetValue(session, Enum.Parse(state.PropertyType, solo ? "Idle" : phase));
                    reconnect.SetValue(coop, phase == "Playing");
                    object[] args = { solo ? null : coop, 0u };
                    Assert(!(bool)getActor.Invoke(null, args) && (uint)args[1] == 0u &&
                        !(bool)prepare.Invoke(null, new[] { soundMsg, null }),
                        "staged/unbound and detached callbacks cannot send or project sound at " + phase);
                    musicReceive.Invoke(null, new[] { crewMsg, null });
                    Assert(!(bool)musicActive.GetValue(null) && playStates.Count == 0,
                        "staged/unbound and detached notes cannot start instrument playback at " + phase);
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
