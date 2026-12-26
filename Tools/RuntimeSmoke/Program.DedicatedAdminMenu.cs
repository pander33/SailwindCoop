using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestDedicatedAdminMenuParity()
    {
        object link = new object();
        var run = System.Guid.NewGuid();
        var actions = new[] { "catalog.list", "observe.status" };
        Assert(AdminMenuScope.Capture(null, 4L, 10UL, run, 2, false, actions) == null &&
            AdminMenuScope.Capture(link, 4L, 0UL, run, 2, false, actions) == null &&
            AdminMenuScope.Capture(link, 4L, 10UL, System.Guid.Empty, 2, false, actions) == null &&
            AdminMenuScope.Capture(link, 4L, 10UL, run, 0, false, actions) == null &&
            AdminMenuScope.Capture(link, 4L, 10UL, run, 2, false, System.Array.Empty<string>()) == null,
            "no usable authenticated grant may open an admin scope");
        var scope = AdminMenuScope.Capture(link, 4L, 10UL, run, 2, false, actions);
        Assert(scope != null && scope.Matches(link, 4L, 10UL, run, 2, false, new[] { "observe.status", "catalog.list" }),
            "normal refreshed capability grants preserve page state regardless of ordering");
        Assert(!scope.Matches(new object(), 4L, 10UL, run, 2, false, actions) &&
            !scope.Matches(link, 5L, 10UL, run, 2, false, actions) &&
            !scope.Matches(link, 4L, 11UL, run, 2, false, actions) &&
            !scope.Matches(link, 4L, 10UL, System.Guid.NewGuid(), 2, false, actions) &&
            !scope.Matches(link, 4L, 10UL, run, 1, false, actions) &&
            !scope.Matches(link, 4L, 10UL, run, 2, true, actions) &&
            !scope.Matches(link, 4L, 10UL, run, 2, false, null),
            "link, ticket, session, server run, role, lab or expired grant changes invalidate a visit");
        actions[0] = "catalog.other";
        Assert(!scope.Matches(link, 4L, 10UL, run, 2, false, actions),
            "grant action-list changes revoke pending page actions; snapshot must not alias mutable input");

        var redacted = AdminAuditText.Clean(new string('a', 50) + "\r\n" + new string('b', 300) + "\t<action>");
        string[] auditPages = AdminAuditText.Pages(redacted);
        Assert(auditPages.Length >= 2 && auditPages.All(p => p.Split('\n').Length <= AdminAuditText.LinesPerPage) &&
            auditPages.SelectMany(p => p.Split('\n')).All(line => line.Length <= AdminAuditText.Width),
            "long redacted operation summaries must be paged without overflowing the native body");
        Assert(string.Concat(auditPages).Replace("\n", "") == redacted.Replace("\n", "") &&
            !redacted.Contains("<") && !redacted.Contains("\r"),
            "audit summaries must preserve every safe character across pages and sanitize markup/control characters");
        Assert(AdminAuditText.Plain("Count < 5\r\nCheck > 3") == "Count < 5\nCheck > 3",
            "plain native admin details preserve meaningful angle brackets without control characters");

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

            // Admin workbench is a native subpage, not an unconditional debug switch.
            // Detect the real assembly wiring (including both host entry paths).
            var adminEntry = Find("GameMenuUI", "AddAdminToolsEntry");
            Assert(Calls(Find("GameMenuUI", "Refresh"), "GameMenuUI", "AddAdminToolsEntry") &&
                Calls(Find("GameMenuUI", "Hosting"), "GameMenuUI", "AddAdminToolsEntry") &&
                Calls(Find("GameMenuUI", "HostControls"), "GameMenuUI", "AddAdminToolsEntry"),
                "Joined and both host menus must offer the authorized workbench");
            Assert(Calls(adminEntry, "GameMenuUI", "CanOpenAdminTools") &&
                Calls(Find("GameMenuUI", "Tick"), "GameMenuUI", "CheckAdminScope") &&
                Calls(Find("GameMenuUI", "CloseSubPages"), "GameMenuUI", "CloseAdminTools") &&
                Calls(Find("GameMenuUI", "TakeMenuKey"), "GameMenuUI", "BackAdminTools"),
                "workbench entry, revocation, closing and native escape must be wired");
            Assert(Calls(Find("GameMenuUI", "Show"), "GameMenuUI", "GuardAdminEntries") &&
                Calls(Find("GameMenuUI", "Refresh"), "GameMenuUI", "RefreshAdminCapabilities"),
                "all native workbench buttons must check authorization again at the moment of activation");
            Assert(Calls(Find("GameMenuUI", "Show"), "GameMenuUI", "SetAdminPlainTextMode") &&
                Calls(Find("GameMenuUI", "CloseAdminTools"), "GameMenuUI", "SetAdminPlainTextMode"),
                "native rich text flags must be restored after displaying plain remote admin details");
            Assert(Calls(Find("GameMenuUI", "CloseAdminMenuToGame"), "GameMenuUI", "RestorePauseAfterSettingsFault") &&
                Calls(Find("GameMenuUI", "CloseAdminMenuToGame"), "GameMenuUI", "MatchesAdminScope"),
                "native transition failure must restore the pause menu and not start a camera mode without the original scope");

            Assert(Calls(Find("GameMenuUI", "RequestAdminAudit"), "AdminWorkbenchClient", "Send") &&
                Calls(Find("GameMenuUI", "BuildAdminAudit"), "AdminWorkbenchClient", "TryTake") &&
                Calls(Find("GameMenuUI", "BuildAdminAudit"), "GameMenuUI", "SetPager"),
                "activity log must use the authenticated query/receipt path with native pagination");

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
