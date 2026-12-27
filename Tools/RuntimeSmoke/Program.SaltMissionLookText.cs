using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifySaltMissionLookText()
    {
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(AssemblyDefinition asm, string type, string method) => asm.MainModule.Types
                .Single(t => t.Name == type).Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

            // Game 1.0.7 recalculates the salt label without ever reading Good's mission.
            var salt = Find(game, "ShipItemSalt", "UpdateLookText");
            Assert(!Calls(salt, "GetMissionIndex") &&
                salt.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "lookText") &&
                Calls(Find(game, "ShipItemSalt", "OnLoad"), "UpdateStats"),
                "the native salt formatter and load path overwrite its look text independently of cargo binding");
            Assert(Calls(Find(game, "GoPointer", "LateUpdate"), "ShowLookText") &&
                Calls(Find(game, "GoPointer", "LateUpdate"), "ShowHoldText"), "both pointer presentation paths exist");
            var look = Find(plugin, "ItemPatches", "PostShowLookText");
            var hold = Find(plugin, "ItemPatches", "PostShowHoldText");
            Assert(Calls(look, "AppendCargoLookText") && Calls(hold, "AppendCargoLookText"),
                "mission salt route and deadline must be projected after the native world and hand formatters");
            var append = Find(plugin, "ItemPatches", "AppendCargoLookText");
            Assert(Calls(append, "TryGetSaltMission") && Calls(append, "FormatOwnerLabel") &&
                Calls(append, "GetDueText") && Calls(append, "GetPortName") &&
                !Calls(append, "UpdateLookText") && !Calls(append, "RegisterToMission"),
                "draw the current verified mission while preserving native owner, amount, and deadline policy");
            var proof = Find(plugin, "MissionSync", "TryGetSaltMission");
            Assert(Calls(proof, "TrySharedIdentity") && Calls(proof, "TryMissionAttribution") &&
                Calls(proof, "CanPresentMission") && Calls(proof, "get_SessionId") && Calls(proof, "get_WorldEpoch") &&
                Calls(proof, "get_FreightProjectionPending") && Calls(proof, "IsTombstoned") && !Calls(proof, "RegisterToMission") &&
                !Calls(proof, "Send") && !Calls(proof, "UpdateLookText"),
                "formatting is read-only and uses authoritative item/crew/journal identity");
            Assert(Calls(proof, "IsExplicitPublicMissionCargo"),
                "ownerless public legacy cargo needs distinct proof before it can acquire this crew's route");
        }
    }
    private static void VerifySaltMissionTextFormatting()
    {
        const string port = "Alchemist's Island";
        string Render(string native, string due = "in 2 days") =>
            SailwindCoop.Sync.MissionCargoLookText.Salt(native, "salt", port, due);
        string normal = "salt\nto " + port + "\ndue: in 2 days";
        Assert(Render("salt\n") == normal, "positive salt keeps the name without an extra blank line");
        Assert(Render("salt\n0 %") == "salt\n0 %\nto " + port + "\ndue: in 2 days",
            "the native empty barrel percentage remains visible");
        Assert(Render("28") == "28\nto " + port + "\ndue: in 2 days",
            "a native load/amount change still shows the mission without losing native text");
        Assert(Render("") == normal && Render(normal) == normal, "empty and repeated UI projections are safe");
        Assert(Render(normal, "No deadline") == "salt\nto " + port + "\ndue: No deadline",
            "the current native deadline replaces a previously formatted terminal pair");
        Assert(Render(normal, "tomorrow") == "salt\nto " + port + "\ndue: tomorrow",
            "a new day does not leave an old due line");
    }

}
