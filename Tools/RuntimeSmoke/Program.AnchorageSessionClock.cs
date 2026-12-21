using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

partial class Program
{
    private static void TestAnchorageSessionClock()
    {
        WithRuntimeAssembly(asm =>
        {
            var clockType = asm.GetType("SailwindCoop.Net.NetClock", true);
            var first = Activator.CreateInstance(clockType);
            var second = Activator.CreateInstance(clockType);
            foreach (string name in new[] { "AnchorSync", "MooringSync" })
            {
                var type = asm.GetType("SailwindCoop.Sync." + name, true);
                var factory = type.GetConstructor(new[] { clockType });
                var field = type.GetField("_clock", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert(factory != null && field != null && field.IsInitOnly && field.FieldType == clockType,
                    name + " requires a clock without constructing a transport or global fallback");
                Assert(ReferenceEquals(field.GetValue(factory.Invoke(new[] { first })), first) &&
                    ReferenceEquals(field.GetValue(factory.Invoke(new[] { second })), second),
                    name + " must keep the actual clock of each individual session");
                try
                {
                    factory.Invoke(new object[] { null });
                    Assert(false, name + " construction accepted a missing clock");
                }
                catch (TargetInvocationException e) when (e.InnerException is ArgumentNullException)
                {
                }
            }
        });

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var types = plugin.MainModule.Types;
            var awake = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
            foreach (string name in new[] { "AnchorSync", "MooringSync" })
            {
                var sync = types.Single(t => t.Name == name);
                var constructor = awake.Body.Instructions.Single(i => i.Operand is MethodReference r &&
                    r.DeclaringType.FullName == sync.FullName && r.Name == ".ctor");
                Assert(constructor.Previous.Operand is MethodReference clock && clock.Name == "get_SessionClock",
                    name + " production constructor must receive the current client clock");

                var create = sync.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).Single(m =>
                    m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.FullName == sync.FullName &&
                        r.Name == ".ctor" && r.Parameters.Count > 1 && r.Parameters[0].ParameterType.Name == "NetClock"));
                Assert(create.Body.Instructions.Any(i => i.Operand is FieldReference captured && captured.FieldType.Name == "NetClock") &&
                    !create.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == "NetClock" &&
                        r.Name == ".ctor"), name + " child context factory must use the captured clock, not allocate a clock or transport");
                Assert(!sync.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
                    !sync.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                        .Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == "CoopNet"),
                    name + " and its carry streams must not depend on CoopNet state");
            }
        }
    }
}
