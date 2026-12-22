using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyWorldServerNpcClock()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        VerifyM2NpcClockDependencies(module, module.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "Awake"));
    }

    private static void VerifyM2NpcClockDependencies(ModuleDefinition module, MethodDefinition awake)
    {
        var npc = module.GetType("SailwindCoop.Sync.NpcBoatSync");
        var production = npc.Methods.Single(m => m.IsConstructor && !m.IsStatic);
        Assert(production.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock" }) &&
            production.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                i.Operand is FieldReference f && f.Name == "_clock") &&
            awake.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Newobj &&
                i.Operand is MethodReference ctor && ctor.DeclaringType.FullName == npc.FullName &&
                ctor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock" })),
            "the live NPC constructor consumes the shared clock, never CoopNet");
        static System.Collections.Generic.IEnumerable<MethodDefinition> MethodsIncludingNested(TypeDefinition type)
        {
            foreach (var method in type.Methods) yield return method;
            foreach (var nested in type.NestedTypes)
                foreach (var method in MethodsIncludingNested(nested)) yield return method;
        }
        Assert(!npc.Fields.Any(f => f.FieldType.Name == "CoopNet" || f.Name == "_pendingClassicBaselines") &&
            !npc.Methods.Any(m => m.Name == "QueueClassicBaseline") &&
            MethodsIncludingNested(npc).Where(m => m.HasBody).All(m =>
                m.Body.Instructions.All(i => !(i.Operand is MemberReference member) ||
                    member.DeclaringType?.FullName != "SailwindCoop.Net.CoopNet")),
            "native NPC timing and playback cannot use a second transport, including generated code");
        static bool Calls(MethodDefinition method, string type, string name) =>
            method.HasBody && method.Body.Instructions.Any(i =>
                i.Operand is MethodReference called && called.DeclaringType.Name == type && called.Name == name);
        var flush = npc.Methods.Single(m => m.Name == "FlushNpcBaselines");
        var drain = npc.Methods.Single(m => m.Name == "DrainNpcBaseline");
        var publish = npc.Methods.Single(m => m.Name == "PublishNpcState");
        Assert(Calls(flush, "SessionGateway", "get_IsDedicatedPlaying") &&
            Calls(flush, "NpcBoatSync", "DrainNpcBaseline") &&
            Calls(drain, "NpcBoatSync", "PublishNpcState") && !Calls(drain, "NetPeer", "Send") &&
            Calls(publish, "DedicatedClientSession", "get_SupportsStampedNpcBoats") &&
            Calls(publish, "DedicatedClientSession", "Send") && Calls(publish, "SessionGateway", "Send") &&
            Calls(npc.Methods.Single(m => m.Name == "SendNpcBatch"), "NetClock", "get_ServerTick") &&
            Calls(npc.Methods.Single(m => m.Name == "DrainNpcBaseline"), "NetClock", "get_ServerTick") &&
            Calls(npc.Methods.Single(m => m.Name == "OnNpcBoatState"), "NetClock", "get_LocalTimeMs") &&
            Calls(npc.Methods.Single(m => m.Name == "ApplyRemote"), "NetClock", "get_OffsetMs"),
            "The same bounded WorldServer publisher handles ready baselines, negotiated stamped peers and older direct samples");
        Assert(Calls(npc.Methods.Single(m => m.Name == "OnDedicatedAuthorityRouteChanged"), "NpcBoatSync", "Clear") &&
            Calls(npc.Methods.Single(m => m.Name == "OnDedicatedProducerChanged"), "NpcBoatSync", "ReleaseSlavedBoats") &&
            Calls(npc.Methods.Single(m => m.Name == "OnNpcBoatState"), "SessionGateway", "IsFromServer") &&
            Calls(npc.Methods.Single(m => m.Name == "Engage"), "NpcBoatLocator", "OwnsSlot"),
            "existing handoff, server-only application and native slot identity are preserved");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var instanceType = asm.GetType(npc.FullName, true);
            var clock = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetClock", true));
            var singleton = instanceType.GetProperty("Instance");
            var previous = singleton.GetValue(null);
            try
            {
                var sync = Activator.CreateInstance(instanceType, clock);
                Assert(ReferenceEquals(instanceType.GetField("_clock", Hidden).GetValue(sync), clock) &&
                    (int)instanceType.GetProperty("SlavedCount").GetValue(sync) == 0,
                    "The NPC manager starts with the session clock and no replicas");
                var dedicatedCursor = instanceType.GetField("_dedicatedBaselineCursor", Hidden);
                Assert((int)dedicatedCursor.GetValue(sync) == -1, "An offline NPC manager has no baseline to drain");
                instanceType.GetMethod("QueueDedicatedBaseline", Hidden).Invoke(sync, null);
                Assert((int)dedicatedCursor.GetValue(sync) == 0, "WorldServer authority schedules its own baseline");
            }
            finally { singleton.SetValue(null, previous); }
        });
    }
}
