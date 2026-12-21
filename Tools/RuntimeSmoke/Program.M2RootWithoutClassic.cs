using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2RootWithoutClassic()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var root = module.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
        var awake = root.Methods.Single(method => method.Name == "Awake");
        var calls = awake.Body.Instructions.Select(instruction => instruction.Operand).OfType<MethodReference>().ToArray();
        Assert(!calls.Any(call => call.DeclaringType.Name == "CoopNet" && call.Name == ".ctor") &&
               !calls.Any(call => call.DeclaringType.Name == "CoopBehaviour" && call.Name == "set_Net") &&
               calls.Any(call => call.DeclaringType.Name == "DedicatedClientSession" && call.Name == ".ctor"),
            "ordinary client startup must compose the real Dedicated session and never allocate a Classic carrier");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var joinType = assembly.GetType("SailwindCoop.Runtime.JoinTarget", true);
            var transportType = assembly.GetType("SailwindCoop.Runtime.JoinTransport", true);
            var label = coopType.GetMethod("ResolveHostDisplayName", privateInstance);
            var target = Activator.CreateInstance(joinType, new object[] {
                Enum.Parse(transportType, "Lan"), "127.0.0.1", 7777, "Fixture Owner", "Fixture World", true });
            Assert((string)label.Invoke(coop, new[] { target }) == "Fixture World",
                "a direct Dedicated join must still record its host display label when no Classic or discovery exists");
            Assert((string)label.Invoke(coop, new object[] { null }) == "",
                "a missing target must not look up a Classic roster on the carrier-free root");
        });
    }
}