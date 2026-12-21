using System;
using System.Linq;
using System.Reflection;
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
            }
            finally
            {
                interactionInstance?.GetSetMethod(true).Invoke(null, new[] { previousInteraction });
                windInstance?.GetSetMethod(true).Invoke(null, new[] { previousWind });
            }
        });
    }
}
