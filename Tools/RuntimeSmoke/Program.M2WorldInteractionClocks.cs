using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2WorldInteractionClocks()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        TypeDefinition Find(string name) => plugin.MainModule.Types.Single(t => t.Name == name);
        MethodDefinition Method(string owner, string name) => Find(owner).Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);
        bool Constructs(MethodDefinition method, string type, params string[] parameters) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == ".ctor" &&
                call.DeclaringType.Name == type && call.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(parameters));

        var awake = Method("CoopBehaviour", "Awake");
        var dedicatedCtor = Method("DedicatedClientSession", ".ctor");
        Assert(Constructs(awake, "InteractionSync", "NetClock") && Constructs(awake, "WindTotemSync", "NetClock") &&
            Constructs(dedicatedCtor, "CrestPhaseSlewer", "NetClock"),
            "every live constructor must take the WorldServer clock rather than the Classic transport");
        var interactionCode = Find("InteractionSync");
        Assert(!interactionCode.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
            interactionCode.Methods.Where(m => m.IsConstructor).All(m =>
                m.Parameters.All(p => p.ParameterType.Name != "CoopNet")) &&
            Method("InteractionSync", "SendInitialHatches").Parameters.Count == 0 &&
            Method("InteractionSync", "SendHatchState").Parameters.Count == 2 &&
            new[] { "SendInitialHatches", "SendHatchState" }.All(name =>
                Method("InteractionSync", name).Body.Instructions.Any(i => i.Operand is MethodReference call &&
                    call.DeclaringType.Name == "SessionGateway" && call.Name == "Send") &&
                !Method("InteractionSync", name).Body.Instructions.Any(i => i.Operand is MethodReference call &&
                    call.DeclaringType.Name == "PeerExt" && call.Name == "Send")),
            "both actual hatch targets and quiet snapshots must go through the WorldServer link");
        Assert(interactionCode.Methods.Concat(interactionCode.NestedTypes.SelectMany(t => t.Methods))
            .Where(m => m.HasBody).Any(m => Constructs(m, "InteractionSync", "NetClock", "Transform", "UInt16") &&
                m.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "_clock")),
            "per-hull interaction contexts must also take the same clock");
        var visual = Method("CrestPhaseSlewer", "ApplyVisualTarget");
        Assert(Calls(visual, "get_HasSample") && Calls(visual, "get_ServerTimeMs") &&
            Calls(visual, "MatchesFollowerSource") && Calls(visual, "RejectVisualTarget") &&
            Calls(Method("CrestPhaseSlewer", "Tick"), "get_ServerTimeMs") &&
            !Calls(visual, "get_Net") && !Calls(Method("CrestPhaseSlewer", "Tick"), "get_Net"),
            "phase samples keep their source, TTL and fallback while losing the transport dependency");
        var orbTick = Method("WindTotemSync", "TickOrbs");
        var orbSample = Method("WindTotemSync", "CaptureOrb");
        Assert(Calls(orbTick, "get_IsConnectedSession") && Calls(orbTick, "get_LocalTimeMs") &&
            Calls(orbTick, "get_OffsetMs") && Calls(orbTick, "ApplyCarriedPose") &&
            Calls(orbSample, "get_ServerTick") && !Calls(orbTick, "get_Clock") && !Calls(orbSample, "get_Clock"),
            "orb hand/parent playback continues on the shared local-plus-server-offset time");
        Assert(Calls(Method("InteractionSync", "ShouldBlockLocally"), "SimulatesBoat") &&
            Calls(Method("InteractionSync", "ApplyForces"), "IsBubbleLeader"),
            "clock injection must not bring a new hull authority path");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            Type clockType = assembly.GetType("SailwindCoop.Net.NetClock", true);
            object clock = Activator.CreateInstance(clockType);
            clockType.GetMethod("OnReply", new[] { typeof(long), typeof(long), typeof(long) })
                .Invoke(clock, new object[] { 10L, 123500L, 20L });
            object previousInteraction = null, previousWind = null;
            PropertyInfo interactionInstance = null, windInstance = null;
            object New(string name)
            {
                Type type = assembly.GetType("SailwindCoop.Sync." + name, true);
                return type.GetConstructor(hidden, null, new[] { clockType }, null).Invoke(new[] { clock });
            }
            try
            {
                interactionInstance = assembly.GetType("SailwindCoop.Sync.InteractionSync", true).GetProperty("Instance");
                windInstance = assembly.GetType("SailwindCoop.Sync.WindTotemSync", true).GetProperty("Instance");
                previousInteraction = interactionInstance.GetValue(null);
                previousWind = windInstance.GetValue(null);
                object interaction = New("InteractionSync"), wind = New("WindTotemSync"), crest = New("CrestPhaseSlewer");
                Assert(ReferenceEquals(interaction.GetType().GetField("_clock", hidden).GetValue(interaction), clock) &&
                    ReferenceEquals(wind.GetType().GetField("_clock", hidden).GetValue(wind), clock) &&
                    ReferenceEquals(crest.GetType().GetProperty("Clock", hidden).GetValue(crest), clock),
                    "consumers must keep the original sampled clock even without any transport or ambient session");
                interaction.GetType().GetMethod("Remember", hidden).Invoke(interaction, new object[] { "timing" });
                long tick = (long)interaction.GetType().GetField("_lastEventTick", hidden).GetValue(interaction);
                long now = (long)clockType.GetProperty("ServerTick").GetValue(clock);
                Assert(tick >= 123480L && now >= tick, "a direct interaction callback stamps server time, not the local clock");
                VerifyScopedHatchTargets(assembly, interaction);
            }
            finally
            {
                interactionInstance?.GetSetMethod(true).Invoke(null, new[] { previousInteraction });
                windInstance?.GetSetMethod(true).Invoke(null, new[] { previousWind });
            }
        });
    }

    private static void VerifyScopedHatchTargets(Assembly assembly, object interaction)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var active = coopType.GetProperty("Instance");
        var previous = active.GetValue(null);
        var coop = FormatterServices.GetUninitializedObject(coopType);
        var clientType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var auth = Activator.CreateInstance(assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true));
        var client = Activator.CreateInstance(clientType, auth, null, null, null);
        coopType.GetProperty("Dedicated").SetValue(coop, client);
        var phase = clientType.GetProperty("State");
        phase.SetValue(client, Enum.Parse(phase.PropertyType, "WaitingCatchUp"));
        var peerField = clientType.GetField("_serverPeer", hidden);
        var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var previousPeer = FormatterServices.GetUninitializedObject(peerField.FieldType);
        peerField.SetValue(client, current);
        var sync = interaction.GetType();
        var pending = (IDictionary)sync.GetField("_pendingHatches", hidden).GetValue(interaction);
        const ushort boat = 24, index = 47;

        void Apply(bool quick, bool open, object peer)
        {
            var type = assembly.GetType("SailwindCoop.Net." + (quick ? "ControlEventMsg" : "HatchSnapshotMsg"), true);
            var msg = Activator.CreateInstance(type);
            type.GetField("BoatIndex").SetValue(msg, boat);
            type.GetField("Index").SetValue(msg, index);
            type.GetField(quick ? "HatchOpen" : "Open").SetValue(msg, open);
            if (quick)
            {
                var kind = type.GetField("Kind");
                kind.SetValue(msg, Enum.Parse(kind.FieldType, "HatchState"));
            }
            sync.GetMethod(quick ? "OnControlEvent" : "OnHatchSnapshot").Invoke(interaction, new[] { msg, peer });
        }

        void AssertTarget(bool open, bool quick, string message)
        {
            var entry = ((IDictionary)pending[boat])[index];
            var target = entry.GetType().GetField("Target").GetValue(entry);
            Assert((bool)target.GetType().GetProperty("Target").GetValue(target) == open &&
                (bool)target.GetType().GetProperty("HasInteraction").GetValue(target) == quick, message);
        }

        try
        {
            active.SetValue(null, coop);
            Apply(quick: false, open: true, peer: previousPeer);
            Assert(pending.Count == 0, "a former server link cannot seed an unloaded hatch");
            Apply(quick: false, open: false, peer: current);
            AssertTarget(open: false, quick: false, "a snapshot seeds closed without playing an interaction");
            Apply(quick: true, open: true, peer: current);
            AssertTarget(open: true, quick: true, "an actual open event survives while the hull is being attached");
            Apply(quick: false, open: false, peer: current);
            AssertTarget(open: false, quick: true, "an updated snapshot cannot erase the queued real interaction");
        }
        finally { active.SetValue(null, previous); }
    }
}
