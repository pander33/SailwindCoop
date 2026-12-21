using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2NpcClockDependencies(ModuleDefinition module, MethodDefinition awake)
    {
        var npc = module.GetType("SailwindCoop.Sync.NpcBoatSync");
        var production = npc.Methods.Single(m => m.IsConstructor && m.IsPublic);
        var optional = npc.Methods.Single(m => m.IsConstructor && m.IsAssembly);
        Assert(production.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock" }) &&
            optional.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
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
        Assert(MethodsIncludingNested(npc).Where(m => m.HasBody).All(m =>
                m.Body.Instructions.All(i => !(i.Operand is MemberReference member) ||
                    member.DeclaringType?.FullName != "SailwindCoop.Net.CoopNet" ||
                    member.Name != "Clock" && member.Name != "Registry" &&
                    member.Name != "get_Clock" && member.Name != "get_Registry")),
            "native NPC timestamps and playback must not read legacy clock/registry, including generated code");
        static bool Calls(MethodDefinition method, string type, string name) =>
            method.HasBody && method.Body.Instructions.Any(i =>
                i.Operand is MethodReference called && called.DeclaringType.Name == type && called.Name == name);
        var classicAllowed = npc.Methods.Single(m => m.Name == "get_CanSendClassicBaseline");
        Assert(Calls(classicAllowed, "SessionGateway", "get_IsDedicatedActive") &&
            Calls(classicAllowed, "CoopNet", "IsP2PHost") &&
            Calls(npc.Methods.Single(m => m.Name == "QueueClassicBaseline"), "NpcBoatSync", classicAllowed.Name) &&
            Calls(npc.Methods.Single(m => m.Name == "FlushNpcBaselines"), "NpcBoatSync", classicAllowed.Name) &&
            Calls(npc.Methods.Single(m => m.Name == "SendNpcBatch"), "NetClock", "get_ServerTick") &&
            Calls(npc.Methods.Single(m => m.Name == "DrainNpcBaseline"), "NetClock", "get_ServerTick") &&
            Calls(npc.Methods.Single(m => m.Name == "OnNpcBoatState"), "NetClock", "get_LocalTimeMs") &&
            Calls(npc.Methods.Single(m => m.Name == "ApplyRemote"), "NetClock", "get_OffsetMs"),
            "Dedicated send and receive share timing; only an explicit Classic host may drain its legacy queue");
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
                    !(bool)instanceType.GetProperty("CanSendClassicBaseline", Hidden).GetValue(sync) &&
                    (int)instanceType.GetProperty("SlavedCount").GetValue(sync) == 0,
                    "short-lived NPC manager without Classic transport has no legacy route or ghost replica");
                instanceType.GetMethod("QueueClassicBaseline", Hidden).Invoke(sync, new object[] { null });
                var classicQueue = (System.Collections.IDictionary)instanceType.GetField("_pendingClassicBaselines", Hidden).GetValue(sync);
                var dedicatedCursor = instanceType.GetField("_dedicatedBaselineCursor", Hidden);
                Assert(classicQueue.Count == 0 && (int)dedicatedCursor.GetValue(sync) == -1,
                    "the networkless legacy input leaves both baseline queues unchanged");
                instanceType.GetMethod("QueueDedicatedBaseline", Hidden).Invoke(sync, null);
                Assert((int)dedicatedCursor.GetValue(sync) == 0 && classicQueue.Count == 0,
                    "Dedicated schedules its baseline independently of the optional legacy route");
            }
            finally { singleton.SetValue(null, previous); }
        });
    }
}
