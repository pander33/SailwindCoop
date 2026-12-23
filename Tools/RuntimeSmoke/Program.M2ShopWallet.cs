using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2ShopWalletRoutes()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string name) =>
            plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        int Call(MethodDefinition method, string target, string owner) =>
            method.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference call &&
                call.Name == target && call.DeclaringType.Name == owner);

        void Precedes(MethodDefinition method, string earlier, string earlierOwner, string later, string laterOwner)
        {
            int first = Call(method, earlier, earlierOwner);
            Assert(first >= 0 && Call(method, later, laterOwner) > first,
                method.Name + ": " + earlier + " must precede " + later);
        }

        Assert(Find("CoopBehaviour", "Awake").Body.Instructions.Any(i => i.Operand is MethodReference ctor &&
            ctor.Name == ".ctor" && ctor.DeclaringType.Name == "ShopSync" && ctor.Parameters.Count == 0),
            "production shelf synchronization must not take a mandatory Classic transport");
        foreach (string name in new[] { "ShopSync", "FinancedCargoSync", "EnvironmentSync", "BoatSync", "CustomPaintingsCompat" })
        {
            var type = plugin.MainModule.Types.Single(t => t.Name == name);
            Assert(!type.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
                !type.Methods.Any(m => m.Name == "SendBaseline" || m.Parameters.Any(p => p.ParameterType.Name == "CoopNet") ||
                    m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.DeclaringType.Name == "CoopNet")),
                name + " must use only the WorldServer session");
        }
        // A notice left over from a session that has ended must not reach the shelves of the next world.
        Precedes(Find("ShopSync", "OnShopTaken"), "get_IsDedicatedActive", "SessionGateway", "Record", "ShelfPurchaseReplay");
        Precedes(Find("ShopSync", "BeforeShelfUpdate"), "NativeShelfIsCooling", "DedicatedClientSession",
            "get_HasShelfReplay", "ShopSync");
        Precedes(Find("WalletSync", "OnMoneyTransfer"), "Receive", "WalletSync", "HostRoute", "WalletSync");
        Precedes(Find("WalletSync", "OnWalletState"), "get_IsDedicatedCatchingUp", "SessionGateway",
            "get_ClassicClient", "WalletSync");
        Precedes(Find("WalletSync", "OnWalletState"), "ApplyDedicatedSnapshot", "WalletSync", "get_ClassicClient", "WalletSync");
        Precedes(Find("WalletSync", "get_ClassicHost"), "get_ClassicTransport", "WalletSync", "IsP2PHost", "CoopNet");
        Precedes(Find("WalletSync", "get_ClassicClient"), "get_ClassicTransport", "WalletSync", "get_Role", "CoopNet");

        var offer = Find("WalletSync", "OnMoneyOffer");
        Precedes(offer, "get_IsDedicatedPlaying", "SessionGateway", "get_ClassicHost", "WalletSync");
        Precedes(offer, "IsServerPushInDedicated", "SessionGateway", "LocalNetId", "SessionGateway");
        Precedes(offer, "LocalNetId", "SessionGateway", "AllowsTake", "MoneyOfferTerms");

        var role = Find("WalletSync", "get_WalletRoleLabel");
        Precedes(role, "get_InWorldServerScene", "WalletSync", "get_Role", "CoopNet");
        Assert(role.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "WorldServerClient") &&
            Call(Find("WalletSync", "Remember"), "get_WalletRoleLabel", "WalletSync") >= 0 &&
            Call(Find("WalletSync", "TakeDisplayedOffer"), "get_WalletRoleLabel", "WalletSync") >= 0,
            "both actual wallet diagnostics must identify the WorldServer session without its dormant Classic role");
    }
}
