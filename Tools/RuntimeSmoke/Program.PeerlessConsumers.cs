using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    // Consumers whose only route is the WorldServer session. The retired transport is never created,
    // so a reference to it here is an unreachable second route that hides which one is in force.
    private static readonly string[] PeerlessConsumers =
    {
        "ThrowingHooksCompat",
        "PostalExpansionCompat",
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

    // The mail board is a request to the simulator, so everything that changes the answer asks again.
    private static void VerifyPostalBoardFollowsTheSimulator()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            bool Refreshes(MethodDefinition method, string name) => method.Body.Instructions.Any(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == "PostalExpansionCompat" && m.Name == name);
            var journal = plugin.MainModule.Types.Single(t => t.Name == "MissionSync").Methods.Single(m => m.Name == "OnCrewMissionState");
            Assert(Refreshes(journal, "RefreshGuestBoard"), "an applied crew journal redraws an open guest board");
            var notified = WithNested(plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour")).SelectMany(t => t.Methods)
                .Where(m => m.HasBody && Refreshes(m, "OnLeaderReplaced")).ToArray();
            Assert(notified.Length == 1 && notified[0].Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.Name == "OnDedicatedAuthorityRouteChanged"),
                "a follower whose simulator was replaced restarts its own board request");
        }
        WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var postal = asm.GetType("SailwindCoop.Sync.PostalExpansionCompat", true);
            var pending = postal.GetField("_pendingBoard", hidden);
            var letters = (IDictionary)postal.GetField("PendingLetters", hidden).GetValue(null);
            pending.SetValue(null, Activator.CreateInstance(pending.FieldType));
            letters.Add(7u, Activator.CreateInstance(postal.GetNestedType("PendingLetter", BindingFlags.NonPublic)));
            postal.GetMethod("OnLeaderReplaced", hidden).Invoke(null, null);
            Assert(pending.GetValue(null) == null && letters.Count == 0,
                "requests the departed simulator never answered do not hold the board or a waiting letter");
        });
    }

    private static IEnumerable<TypeDefinition> WithNested(TypeDefinition type) =>
        new[] { type }.Concat(type.NestedTypes.SelectMany(WithNested));
}
