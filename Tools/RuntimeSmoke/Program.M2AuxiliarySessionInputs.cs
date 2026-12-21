using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2AuxiliarySessionInputs()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            TypeDefinition Find(string name) => plugin.MainModule.Types.Single(type => type.Name == name);
            MethodDefinition Method(string type, string name) => Find(type).Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string type, string name) => m.Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.DeclaringType.Name == type && call.Name == name);

            var dice = Find("DiceSync");
            var overlay = Find("DebugOverlay");
            var wildlife = Find("SeaLifeCompat");
            foreach (var method in new[] { dice, overlay, wildlife }.SelectMany(t => t.Methods).Where(m => m.HasBody))
                Assert(!Calls(method, "CoopNet", "get_Clock") && !Calls(method, "CoopNet", "get_Registry"),
                    method.FullName + " must never access the transport-owned clock or registry");

            var awake = Method("CoopBehaviour", "Awake");
            var diceNew = awake.Body.Instructions.Single(i => i.OpCode.Code == Code.Newobj &&
                i.Operand is MethodReference call && call.DeclaringType.Name == "DiceSync");
            Assert(diceNew.Previous.OpCode.Code == Code.Ldnull &&
                Calls(awake, "CoopBehaviour", "get_SessionClock") && Calls(awake, "CoopBehaviour", "get_SessionRegistry"),
                "the WorldServer runtime must create DiceSync without a Classic transport");
            foreach (string entry in new[] { "Tick", "InvalidateHull", "PlayerLeft", "SendBaseline", "Receive", "Request" })
                Assert(Calls(Method("DiceSync", entry), "DiceSync", "get_IsLegacyHost"),
                    entry + " must guard legacy Dice mutations behind its explicit optional host");

            Assert(!overlay.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
                Calls(Method("DebugOverlay", "RefreshSnapshot"), "SessionGateway", "IsConnected"),
                "overlay must derive connection from the WorldServer session");
            var tick = Method("SeaLifeCompat", "Tick");
            Assert(Calls(tick, "CoopBehaviour", "get_SessionClock") && Calls(tick, "CoopBehaviour", "get_SessionRegistry") &&
                !Calls(tick, "CoopBehaviour", "get_Net") && Calls(tick, "SessionGateway", "IsHostOrBubbleLeader"),
                "Sea Life projection uses the session clock and registry without a Classic connection");
        }
    }
}
