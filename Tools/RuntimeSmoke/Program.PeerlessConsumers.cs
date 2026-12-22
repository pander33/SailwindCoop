using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    // Consumers whose only route is the WorldServer session. The retired transport is never created,
    // so a reference to it here is an unreachable second route that hides which one is in force.
    private static readonly string[] PeerlessConsumers =
    {
        "ThrowingHooksCompat",
    };

    private static void VerifyPeerlessConsumers()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            bool Retired(TypeReference t) => t != null && (t.Name == "CoopNet" || t.Name == "NetPeer");
            foreach (string name in PeerlessConsumers)
            {
                var found = new List<string>();
                foreach (var type in WithNested(plugin.MainModule.Types.Single(t => t.Name == name)))
                {
                    found.AddRange(type.Fields.Where(f => Retired(f.FieldType)).Select(f => "field " + f.Name));
                    foreach (var method in type.Methods)
                    {
                        if (Retired(method.ReturnType) || method.Parameters.Any(p => Retired(p.ParameterType)))
                            found.Add("signature " + method.Name);
                        if (method.HasBody && method.Body.Instructions.Any(i => i.Operand is MemberReference m &&
                                (Retired(m.DeclaringType) || m is MethodReference call && Retired(call.ReturnType))))
                            found.Add("body " + method.Name);
                    }
                }
                Assert(found.Count == 0, name + " still names the retired peer transport: " + string.Join(", ", found));
            }
        }
    }

    private static IEnumerable<TypeDefinition> WithNested(TypeDefinition type) =>
        new[] { type }.Concat(type.NestedTypes.SelectMany(WithNested));
}
