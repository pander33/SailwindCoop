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
            var diceCtor = (MethodReference)diceNew.Operand;
            Assert(diceCtor.Parameters.Count == 1 && diceCtor.Parameters[0].ParameterType.Name == "NetClock" &&
                diceNew.Previous.Operand is MethodReference clock && clock.Name == "get_SessionClock",
                "the Dice presentation receives the real shared clock and no transport or registry");
            Assert(!dice.Fields.Any(f => f.FieldType.Name == "CoopNet" || f.FieldType.Name == "NetRegistry") &&
                dice.Methods.Where(m => m.HasBody).All(m => m.Body.Instructions.All(i => !(i.Operand is MemberReference member) ||
                    member.DeclaringType?.Name != "CoopNet" && member.DeclaringType?.Name != "WalletSync")),
                "DiceSync is a presentation only, with no legacy host or local settlement");
            var resetDice = Method("DiceSync", "Clear");
            Assert(resetDice.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference field &&
                field.Name == "JournalText" && Equals(i.Previous.Operand, "Match history is not available on this WorldServer.")),
                "world teardown resets the text instead of retaining the prior world's history");
            var tickDice = Method("DiceSync", "Tick");
            var request = Method("DiceSync", "Request");
            var receive = Method("DiceSync", "Receive");
            Assert(Calls(tickDice, "NetClock", "get_ServerTick") &&
                Calls(tickDice, "SessionGateway", "IsGameplayConnected") && Calls(tickDice, "SessionGateway", "Send") &&
                Calls(request, "SessionGateway", "IsGameplayConnected") && Calls(request, "SessionGateway", "Send") &&
                Calls(receive, "SessionGateway", "IsFromServer"),
                "baseline and input wait for the real Playing session; projections require the current peer");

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
