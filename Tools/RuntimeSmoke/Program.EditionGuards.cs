using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void TestReloadAndOfferEditionGuards()
    {
        // The DLL under test, plus the Thunderstore build that the ModApi parity check also reads.
        string thunderstore = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_THUNDERSTORE");
        if (string.IsNullOrWhiteSpace(thunderstore))
            thunderstore = Path.Combine(FindRepoRoot(), "bin", "Thunderstore", "SailwindCoop.dll");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(ItemReliabilityTests.PluginPath()) };
        if (File.Exists(thunderstore)) paths.Add(Path.GetFullPath(thunderstore));
        foreach (string path in paths) VerifyReloadEditionGuards(path);
    }

    private static void VerifyReloadEditionGuards(string path)
    {
        using var plugin = AssemblyDefinition.ReadAssembly(path);
        var module = plugin.MainModule;
        string edition = (string)module.GetType("SailwindCoop.Plugin").Fields.Single(f => f.Name == "Edition").Constant;
        Assert(edition == "Full" || edition == "Thunderstore", "expected a shipping edition");
        bool full = edition == "Full";

        var host = module.GetType("SailwindCoop.WorldServer.WorldServerHost");
        var code = host.Methods.Single(m => m.Name == "ExecuteCommittedAdminCommand").Body.Instructions.ToList();
        int Text(string value) => code.FindIndex(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == value);
        int Call(string name, int from) => code.FindIndex(from, i => i.Operand is MethodReference m && m.Name == name);
        int detail = Text("Server mod requirements changed. Reconnect to check them."), reason = Text("mod-catalog-reloaded");
        int applied = Call("ConfigureWorldPrefabs", 0);
        Assert(applied >= 0 && detail > applied && reason > detail, edition + " retires waiting peers after applying requirements");
        int rejected = Call("DisconnectJoinPeer", detail), removed = Call("OnPeerDisconnected", reason);
        Assert(rejected > detail && rejected < reason && removed > reason && removed - reason <= 2,
            edition + " rejects the transport peer and then removes its session");
        Assert((byte)module.GetType("SailwindCoop.WorldServer.PeerJoinStage").Fields.Single(f => f.Name == "CheckingMods").Constant == 7, "CheckingMods stage");
        var loop = code.GetRange(applied, detail - applied);
        Assert(loop.Any(i => i.OpCode.Code == Code.Newobj && ((MethodReference)i.Operand).DeclaringType.Name == "List`1") &&
            loop.Any(i => i.Operand is FieldReference f && f.Name == "Stage") && loop.Any(i => i.OpCode.Code == Code.Ldc_I4_7),
            edition + " iterates over a copy and selects CheckingMods only");

        bool Field(string type, string name) => module.GetType(type).Fields.Any(f => f.Name == name);
        foreach (string name in new[] { "Items", "ResolvedSourceDir", "Stamp", "TotalFiles", "TotalBytes" })
            Assert(Field("SailwindCoop.WorldServer.ServerModCatalogSnapshot", name) == full, edition + " catalog field " + name);
        foreach (string name in new[] { "ShareMods", "ClientModsDirectory" })
            Assert(Field("SailwindCoop.WorldServer.ServerConfig", name) == full, edition + " config field " + name);
        Assert((module.GetType("SailwindCoop.WorldServer.OfferedModItem") != null) == full, edition + " offered file type");
        foreach (string value in new[] { "reload-mods", "reloadmods", "Reloaded client mods: catalog=", ", shareMods=" })
            Assert((Text(value) >= 0) == full, edition + " command text " + value);
        Assert(code.Any(i => i.Operand is MethodReference m && (m.Name == "AbortAllUploads" || m.Name == "Invalidate")) == full,
            edition + " transfer cancellation");

        var prefabOffer = host.Methods.Single(m => m.Name == "PrefabOffer");
        var offerCode = prefabOffer.Body.Instructions;
        Assert(offerCode.Any(i => i.Operand is MethodReference m && m.Name == "AccumulateCatalogTotals") == full,
            edition + " PrefabOffer total recalculation helper");
        var sharing = module.GetType("SailwindCoop.WorldServer.ServerModSharing");
        Assert(sharing.Methods.Any(m => m.Name == "AccumulateCatalogTotals") == full,
            edition + " ServerModSharing.AccumulateCatalogTotals presence");
    }
}
