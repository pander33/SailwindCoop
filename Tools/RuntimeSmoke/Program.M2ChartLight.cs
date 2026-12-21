using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2ChartLightClock()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var types = plugin.MainModule.Types;
        var awake = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");

        void VerifySync(string name, string[] ctorTypes, params System.Tuple<string, string>[] consumers)
        {
            var sync = types.Single(t => t.Name == name);
            var ctor = sync.Methods.Single(m => m.IsConstructor && !m.IsStatic &&
                m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(ctorTypes));
            Assert(ctor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(ctorTypes),
                name + " must receive NetClock explicitly");

            var site = awake.Body.Instructions.Single(i => i.OpCode.Code == Code.Newobj &&
                i.Operand is MethodReference m && m.DeclaringType.Name == name);
            Assert((site.Previous.Operand is MethodReference clock && clock.Name == "get_SessionClock" &&
                    clock.DeclaringType.Name == "CoopBehaviour") ||
                (site.Previous.Operand is FieldReference field && field.Name == "SessionClock" &&
                    field.DeclaringType.Name == "CoopBehaviour"),
                name + " must receive the real session clock in Awake");

            foreach (var consumer in consumers)
            {
                var instructions = sync.Methods.Single(m => m.Name == consumer.Item1).Body.Instructions;
                Assert(instructions.Any(i => i.Operand is MethodReference call && call.Name == consumer.Item2 &&
                    call.DeclaringType.Name == "NetClock" && i.Previous.Operand is FieldReference load &&
                    load.Name == "_clock" && load.DeclaringType.Name == name),
                    name + "." + consumer.Item1 + " must read the injected clock");
            }

            Assert(!sync.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Any(i => i.Operand is FieldReference f && f.DeclaringType.Name == "CoopNet" && f.Name == "Clock"),
                name + " must not read the Classic carrier clock");
        }

        VerifySync("ChartSync", new[] { "NetClock" },
            System.Tuple.Create("OnCursor", "get_HasSample"), System.Tuple.Create("OnCursor", "get_RttMs"),
            System.Tuple.Create("OnCursor", "get_ServerTimeMs"), System.Tuple.Create("EvaluateBufferedCursor", "get_ServerTimeMs"));
        VerifySync("LightSync", new[] { "NetClock" },
            System.Tuple.Create("get_LightText", "get_ServerTick"), System.Tuple.Create("Remember", "get_ServerTick"));
    }
}
