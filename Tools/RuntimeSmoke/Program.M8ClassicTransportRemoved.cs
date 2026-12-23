using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // The WorldServer session is the only transport. A leftover type or field would let an old
    // branch compile again and silently do nothing, as ResendBoatState did.
    private static void VerifyM8ClassicTransportRemoved()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var types = plugin.MainModule.Types;
        foreach (string retired in new[] { "SailwindCoop.Net.CoopNet", "SailwindCoop.Net.PeerSession",
            "SailwindCoop.Net.SessionMemberInfo", "SailwindCoop.Net.Role", "SailwindCoop.Net.LinkState",
            "SailwindCoop.Sync.SaveTransferSync" })
            Assert(types.All(t => t.FullName != retired), "retired Classic type is still shipped: " + retired);

        var coop = types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
        Assert(coop.Properties.All(p => p.Name != "Net" && p.Name != "SaveTransfer"),
            "CoopBehaviour must not expose the retired transport or save transfer");
        var protocol = types.Single(t => t.FullName == "SailwindCoop.Net.Protocol");
        foreach (string retired in new[] { "ClassicP2PVersion", "P2PConnectionKeyPrefix", "DedicatedRedirectMarker" })
            Assert(protocol.Fields.All(f => f.Name != retired), "Protocol keeps a Classic constant: " + retired);
        Assert(protocol.Methods.All(m => m.Name != "VersionForHost"), "there is one protocol version, not one per host kind");
        Assert(!plugin.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions).Any(i => i.OpCode == OpCodes.Ldstr &&
                    ((string)i.Operand).Contains("SW_REDIRECT_DEDICATED")),
            "no route may still ask a client to redirect from a Classic host");
    }

    // The leader puts a recovered boat somewhere else in one move. Its change-only streams have
    // nothing new to say, so without this the crew keeps the state it had before the move.
    private static void VerifyMovedBoatResend()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
        var resend = coop.Methods.Single(m => m.Name == "ResendBoatState");
        var calls = resend.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToList();
        int Index(string type, string name) => calls.FindIndex(c => c.DeclaringType.Name == type && c.Name == name);
        Assert(calls.All(c => c.Name != "get_Net"), "the resend must not depend on the retired transport");
        int leading = Index("SessionGateway", "IsHostOrBubbleLeader"), simulates = Index("SessionGateway", "SimulatesBoat");
        Assert(leading >= 0 && simulates > leading, "only the leader resends, and only boats it simulates");
        foreach (string stream in new[] { "ControlsSync", "AnchorSync", "MooringSync", "BoatDamageSync" })
            Assert(calls.FindIndex(c => c.Name == "Resync" && c.DeclaringType.Name == stream) > simulates,
                stream + " is not sent again after the boat was moved");
    }
}
