using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyExactMoneyOfferUi()
    {
        using (var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string name, string method) => assembly.MainModule.Types
                .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
            var update = Find("MoneyHandUI", "Update").Body.Instructions.ToList();
            var draw = Find("MoneyHandUI", "Draw").Body.Instructions;
            Assert(draw.Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "_renderedTerms") &&
                draw.Any(i => i.Operand is MethodReference m && m.Name == "get_type") &&
                update.Any(i => i.Operand is MethodReference m && m.Name == "Same") &&
                update.Any(i => i.Operand is MethodReference m && m.Name == "TakeDisplayedOffer") &&
                !update.Any(i => i.Operand is MethodReference m && m.Name == "Take"),
                "the input confirms only the terms last drawn, not the current network quote");
            var receive = Find("WalletSync", "OnMoneyOffer").Body.Instructions.ToList();
            int check = receive.FindIndex(i => i.Operand is MethodReference m && m.Name == "AllowsTake");
            int give = receive.FindIndex(i => i.Operand is MethodReference m && m.Name == "Give");
            Assert(check >= 0 && check < give && receive.Skip(check).Take(give - check)
                .Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "_offerActive") &&
                receive.Skip(check).Take(give - check).Any(i => i.Operand is MethodReference m && m.Name == "GetOfferDeliveryState"),
                "a valid take requires a matching recipient reply and consumes the offer before the existing transfer");
            Assert(update.Any(i => i.Operand is MethodReference m && m.Name == "GetOfferDeliveryState") &&
                update.Any(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "Recipient needs a SailwindCoop update") &&
                update.Any(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "No reply to the offer") &&
                update.Any(i => i.OpCode.Code == Code.Ldstr && ((string)i.Operand).Contains("No money sent.")),
                "Classic and dedicated giver see why the amount was never transferred");
            Assert(receive.Any(i => i.OpCode.Code == Code.Ldstr && ((string)i.Operand).Contains("Transfer requested:")) &&
                receive.Any(i => i.OpCode.Code == Code.Ldstr && ((string)i.Operand).Contains("Check with the recipient before retrying.")) &&
                !receive.Any(i => i.OpCode.Code == Code.Ldstr && ((string)i.Operand).Contains("You gave ")),
                "Classic distinguishes a routed request from a confirmed credit and warns against retrying blindly");
            var direct = Find("DedicatedClientSession", "SendWalletTransfer").Body.Instructions.ToList();
            int phase = direct.FindIndex(i => i.Operand is MethodReference m && m.Name == "get_HasPublishedWorldSession");
            int connected = direct.FindIndex(i => i.Operand is MethodReference m && m.Name == "get_IsConnected");
            int scoped = direct.FindIndex(i => i.Operand is MethodReference m && m.Name == "CanSendScopedMessage");
            int transport = direct.FindIndex(i => i.Operand is MethodReference m && m.Name == "SendDedicatedWalletTransfer");
            Assert(phase >= 0 && connected > phase && scoped > connected && transport > scoped,
                "the dedicated wallet transport is gated until scoped gameplay is granted");
            var giveBody = Find("WalletSync", "Give").Body.Instructions.ToList();
            int flush = giveBody.FindIndex(i => i.Operand is MethodReference m && m.Name == "FlushDedicatedDelta");
            int send = giveBody.FindIndex(i => i.Operand is MethodReference m && m.Name == "SendWalletTransfer");
            Assert(flush >= 0 && send > flush &&
                Find("DedicatedClientSession", "SendWalletTransfer").Body.Instructions.Any(i =>
                    i.Operand is MethodReference m && m.Name == "SendDedicatedWalletTransfer"),
                "the player path flushes native changes before enqueuing the dedicated transfer");
        }
    }
}
