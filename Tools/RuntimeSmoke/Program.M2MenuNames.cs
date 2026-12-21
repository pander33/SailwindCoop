using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2MenuNamesWithoutClassic()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = assembly.MainModule;
        var settings = module.GetType("SailwindCoop.Runtime.GameCoopSettingsUI");
        var hand = module.GetType("SailwindCoop.Runtime.MoneyHandUI");
        var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");

        MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(method => method.Name == name);
        int Count(MethodDefinition method, string type, string name) => method.Body.Instructions.Count(
            instruction => instruction.Operand is MethodReference call && call.DeclaringType.Name == type &&
                           call.Name == name);

        var open = Find(settings, "OnPlayerNamePressed");
        var commit = Find(settings, "CommitNameDraft");
        var refresh = Find(settings, "RefreshGeneral");
        var draft = Find(settings, "CanCommitNameDraft");
        Assert(new[] { open, commit, refresh, draft }.All(method => Count(method, "CoopBehaviour", "get_Net") == 0) &&
               Count(open, "CoopBehaviour", "get_CanManageClientProfile") == 1 &&
               Count(open, "CoopBehaviour", "get_ClientProfileRevision") == 1 &&
               Count(commit, "GameCoopSettingsUI", "CanCommitNameDraft") == 1 &&
               Count(refresh, "GameCoopSettingsUI", "CanCommitNameDraft") == 1 &&
               Count(draft, "CoopBehaviour", "get_CanManageClientProfile") == 1 &&
               Count(draft, "CoopBehaviour", "get_ClientProfileRevision") == 1,
            "opening, drawing and committing a name draft must use the same local profile, not a Classic socket");

        var drawOffer = Find(hand, "Update");
        var resolve = Find(coop, "ResolveMoneyHandPlayerName");
        Assert(drawOffer.Parameters.All(parameter => parameter.ParameterType.Name != "CoopNet") &&
               Count(drawOffer, "CoopBehaviour", "ResolveMoneyHandPlayerName") == 3 &&
               Count(resolve, "SessionGateway", "GetPlayerName") == 1 &&
               Count(resolve, "CoopBehaviour", "get_HasDedicatedSceneOrTransition") == 1 &&
               Count(drawOffer, "WalletSync", "TakeDisplayedOffer") == 1 &&
               Count(drawOffer, "MoneyOfferTerms", "Same") == 1,
            "all three displays resolve names without requiring Classic; accepting still checks rendered exact terms");
    }
}