using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestDedicatedAdminMenuParity()
    {
        var history = new DedicatedAdminReplyHistory();
        Assert(history.Snapshot().Length == 0, "new session must not show earlier replies");
        for (int i = 1; i <= 5; i++) history.Record("Reply " + i);
        string[] initial = history.Snapshot();
        history.Record("Reply 6");
        Assert(initial.SequenceEqual(new[] { "Reply 5", "Reply 4", "Reply 3", "Reply 2", "Reply 1" }),
            "history update must not change the IMGUI layout snapshot");
        Assert(history.Snapshot().SequenceEqual(new[] { "Reply 6", "Reply 5", "Reply 4", "Reply 3", "Reply 2" }),
            "history must retain only the last five replies, latest first");
        history.Clear();
        Assert(history.Snapshot().Length == 0, "disconnect must end reply history");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime." + type)
                    .Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition method, string type, string name) =>
                method.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);

            var admin = Find("CoopMenuUI", "DrawDedicatedAdminSection");
            Assert(Calls(admin, "CoopMenuUI", "SubmitAdminCommand") && Calls(admin, "CoopMenuUI", "AdminReplyPreview"),
                "F8 admin section must expose the command field and response history");
            Assert(Calls(Find("CoopMenuUI", "SubmitAdminCommand"), "CoopMenuUI", "SendAdmin") &&
                Calls(Find("CoopMenuUI", "SendAdmin"), "CoopBehaviour", "TrySendDedicatedAdminCommand") &&
                Calls(Find("CoopBehaviour", "TrySendDedicatedAdminCommand"), "DedicatedClientSession", "SendAdminCommand"),
                "F8 commands must use the existing server-verified route");
            Assert(Calls(Find("DedicatedClientSession", "HandleWorldAdminReply"), "DedicatedClientSession", "PresentAdminReply") &&
                Calls(Find("DedicatedClientSession", "RecordCanonicalPauseReply"), "DedicatedClientSession", "PresentAdminReply") &&
                Calls(Find("DedicatedClientSession", "PresentAdminReply"), "DedicatedAdminReplyHistory", "Record") &&
                !Calls(Find("DedicatedClientSession", "PresentAdminReply"), "DedicatedAdminReplyHistory", "CompleteCommand") &&
                Calls(Find("DedicatedClientSession", "Stop"), "DedicatedClientSession", "StopCore") &&
                Calls(Find("DedicatedClientSession", "EndLink"), "DedicatedClientSession", "StopCore") &&
                Calls(Find("DedicatedClientSession", "StopCore"), "DedicatedAdminReplyHistory", "Clear"),
                "reply history must follow the actual receive path and session lifecycle");

            var spawn = Find("GameMenuUI", "BuildSpawnSelection");
            Assert(Calls(Find("GameMenuUI", "Refresh"), "GameMenuUI", "BuildSpawnSelection") &&
                Calls(spawn, "GameMenuUI", "PaginateEntries"), "3D spawn must use accessible menu paging");
            Assert(Calls(Find("GameMenuUI", "BuildCrewSubPage"), "CrewMenu", "Build") &&
                Calls(Find("TeamMenu", "Choose"), "TeamMenu", "CanManageMember") &&
                Calls(Find("TeamMenu", "CanManageMember"), "CrewMenu", "CanManageMember"),
                "both team menus must share one check of the current team authority");
            foreach (string entry in new[] { "Refresh", "HostControls", "Hosting" })
                Assert(Calls(Find("GameMenuUI", entry), "GameMenuUI", "AddCrewEntries"), "players and teams must be one click away: " + entry);
            Assert(Calls(Find("GameMenuUI", "AddCrewEntries"), "GameMenuUI", "KeepRosterFresh") &&
                Calls(Find("GameMenuUI", "BuildCrewSubPage"), "GameMenuUI", "KeepRosterFresh"),
                "ping and the online count must be refreshed on the first page too");
        }
    }
}
