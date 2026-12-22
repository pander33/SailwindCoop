using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyWorldServerReport()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var report = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopReport");
        var water = plugin.MainModule.GetType("SailwindCoop.Runtime.WaterDump");
        var reports = report.Methods.Concat(water.Methods).Where(m => m.HasBody).ToArray();
        Assert(reports.All(m => m.Body.Instructions.All(i => !(i.Operand is MemberReference member) ||
            member.DeclaringType?.Name != "CoopNet" &&
            !(member.DeclaringType?.Name == "CoopBehaviour" && member.Name == "get_Net"))),
            "Neither shipped report reads Classic role, clock or roster");
        static bool Calls(MethodDefinition m, string type, string name) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference member &&
                member.DeclaringType.Name == type && member.Name == name);
        var build = report.Methods.Single(m => m.Name == "Build");
        Assert(Calls(build, "CoopReport", "AppendWorldServerRoster") &&
            Calls(build, "CoopReport", "AppendWorldServerJoin") &&
            Calls(build, "CoopReport", "AppendWorldServerLink") &&
            Calls(water.Methods.Single(m => m.Name == "Write"), "CoopReport", "AppendWorldServerLink"),
            "The actual report writers use the same live link heading; roster belongs to the co-op report");
        Assert(Calls(report.Methods.Single(m => m.Name == "SessionRole"), "CoopBehaviour", "get_IsBubbleHosting"),
            "The role recognizes an actual Embedded host instead of assuming every WorldServer is remote");
        Assert(Calls(water.Methods.Single(m => m.Name == "Write"), "WaterDump", "WriteWaterReport") &&
            Calls(water.Methods.Single(m => m.Name == "WriteWaterReport"), "CoopReport", "WriteUniqueDebugFile") &&
            Calls(report.Methods.Single(m => m.Name == "Write"), "CoopReport", "WriteUniqueDebugFile"),
            "Both real writers reach the unique, create-only publication path");

        WithRuntimeAssembly(VerifyWorldServerReportProjection);
    }

    private static void VerifyWaterReportsDoNotReplaceEachOther() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags Method = BindingFlags.Static | BindingFlags.NonPublic;
        var water = asm.GetType("SailwindCoop.Runtime.WaterDump", true).GetMethod("WriteWaterReport", Method);
        var writeNew = asm.GetType("SailwindCoop.Runtime.CoopReport", true).GetMethod("WriteNewDebugFile", Method);
        var when = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Local);
        string root = Path.Combine(Path.GetTempPath(), "sw-water-report-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, "debug");
        string first = null, second = null;
        try
        {
            System.Threading.Tasks.Parallel.Invoke(
                () => first = (string)water.Invoke(null, new object[] { directory, "WorldServerClient", "Client A", when }),
                () => second = (string)water.Invoke(null, new object[] { directory, "WorldServerClient", "Client B", when }));
            Assert(Path.GetDirectoryName(first) == directory && Path.GetDirectoryName(second) == directory &&
                Path.GetFileName(first).StartsWith("water-worldserverclient-", StringComparison.Ordinal) &&
                Path.GetFileName(second).StartsWith("water-worldserverclient-", StringComparison.Ordinal) &&
                Path.GetExtension(first) == ".txt" && Path.GetExtension(second) == ".txt" &&
                first != second && File.ReadAllText(first) == "Client A" && File.ReadAllText(second) == "Client B",
                "Same-role exports with identical timestamps must coexist as debug/water-*.txt");
            bool refused = false;
            try { writeNew.Invoke(null, new object[] { first, "replacement" }); }
            catch (TargetInvocationException e) when (e.InnerException is IOException) { refused = true; }
            Assert(refused && File.ReadAllText(first) == "Client A", "Even an identical path cannot overwrite an existing report");
        }
        finally
        {
            if (first != null && Path.GetDirectoryName(Path.GetFullPath(first)) == directory) File.Delete(first);
            if (second != null && Path.GetDirectoryName(Path.GetFullPath(second)) == directory) File.Delete(second);
            if (Directory.Exists(directory)) Directory.Delete(directory);
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    });

    private static void VerifyWorldServerReportProjection(System.Reflection.Assembly asm)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags Method = BindingFlags.Static | BindingFlags.NonPublic;
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var reportType = asm.GetType("SailwindCoop.Runtime.CoopReport", true);
        var clock = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetClock", true));
        var authority = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
        var coop = FormatterServices.GetUninitializedObject(coopType);
        var session = Activator.CreateInstance(sessionType, authority, null, null, clock);
        coopType.GetProperty("Dedicated").SetValue(coop, session);
        coopType.GetField("<SessionClock>k__BackingField", Hidden).SetValue(coop, clock);
        var state = sessionType.GetProperty("State");
        var peerField = sessionType.GetField("_serverPeer", Hidden);
        var peer = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var link = peerField.FieldType.GetProperty("ConnectionState").PropertyType;
        peerField.FieldType.GetFields(Hidden | BindingFlags.Public).Single(f => f.FieldType == link)
            .SetValue(peer, Enum.Parse(link, "Connected"));
        var committed = sessionType.GetField("_joinCommitted", Hidden);
        var projecting = sessionType.GetField("_projectingScopedJoin", Hidden);
        var rosterType = asm.GetType("SailwindCoop.Net.CrewRosterStateMsg", true);
        var onlineType = asm.GetType("SailwindCoop.Net.OnlinePlayerEntryDto", true);
        var roster = Activator.CreateInstance(rosterType);
        var players = Array.CreateInstance(onlineType, 3);
        var playerId = Guid.NewGuid();
        var hiddenId = Guid.NewGuid();
        var bubbles = sessionType.GetProperty("Bubbles").GetValue(session);
        var bubbleMsgType = asm.GetType("SailwindCoop.Net.BubbleAssignMsg", true);
        var apply = bubbles.GetType().GetMethod("OnBubbleAssign");

        object Row(uint netId, string name, ushort ping)
        {
            var row = Activator.CreateInstance(onlineType);
            onlineType.GetField("NetId").SetValue(row, netId);
            onlineType.GetField("Name").SetValue(row, name);
            onlineType.GetField("PingMs").SetValue(row, ping);
            onlineType.GetField("PlayerId").SetValue(row, hiddenId);
            return row;
        }
        players.SetValue(Row(46, "Captain", 11), 0);
        players.SetValue(Row(72, "Mate\nWatch", 24), 1);
        players.SetValue(Row(91, "Distant Sailor", 80), 2);
        rosterType.GetField("OnlinePlayers").SetValue(roster, players);
        rosterType.GetField("LocalPlayerId").SetValue(roster, playerId);
        sessionType.GetProperty("LatestCrewRoster").SetValue(session, roster);
        sessionType.GetProperty("AssignedNetId").SetValue(session, 46u);
        sessionType.GetProperty("PlayerId").SetValue(session, playerId);

        void Roster(uint epoch, params uint[] rows)
        {
            var message = Activator.CreateInstance(bubbleMsgType);
            bubbleMsgType.GetField("BubbleId").SetValue(message, 6u);
            bubbleMsgType.GetField("BubbleEpoch").SetValue(message, epoch);
            bubbleMsgType.GetField("LeaderNetId").SetValue(message, 72u);
            bubbleMsgType.GetField("MemberNetIds").SetValue(message, rows);
            Assert((bool)apply.Invoke(bubbles, new[] { message, (object)46u, true }), "The real membership route accepts the roster");
        }
        void State(string value) => state.SetValue(session, Enum.Parse(state.PropertyType, value));
        string Capture(string roleKey = "net.role")
        {
            var sb = new StringBuilder();
            reportType.GetMethod("AppendWorldServerLink", Method).Invoke(null, new object[] { sb, coop, roleKey });
            reportType.GetMethod("AppendWorldServerJoin", Method).Invoke(null, new[] { (object)sb, session });
            reportType.GetMethod("AppendWorldServerRoster", Method).Invoke(null, new[] { (object)sb, session });
            return sb.ToString();
        }
        string Version() => (string)reportType.GetMethod("ActiveProtocolVersion", Method).Invoke(null, new[] { coop });
        void Expect(string reportText, string key, string value)
            => Assert(reportText.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries)
                .Contains(key + " = " + value), "Expected " + key + " = " + value + " in " + reportText);

        Roster(4, 72, 46, 61);
        string offline = Capture();
        Expect(offline, "net.role", "none");
        Expect(offline, "net.rtt.ms", "unknown");
        Expect(offline, "roster.count", "0");
        Assert(Version() == "none", "An idle client reports no active protocol");

        State("WaitingCatchUp");
        peerField.SetValue(session, peer);
        string waiting = Capture();
        Expect(waiting, "net.role", "WorldServerClient");
        Expect(waiting, "net.state", "WaitingCatchUp");
        Expect(waiting, "net.connected", "True");
        Expect(waiting, "join.bootstrapReady", "False");
        Expect(waiting, "net.published", "False");
        Expect(waiting, "roster.count", "0");
        Expect(waiting, "net.rtt.ms", "unknown");
        Assert(Version() != "none", "An actual WorldServer connection uses the WorldServer protocol");

        clock.GetType().GetMethod("OnReply", new[] { typeof(long), typeof(long), typeof(long) })
            .Invoke(clock, new object[] { 100L, 250L, 140L });
        State("Playing");
        committed.SetValue(session, true);
        projecting.SetValue(session, true);
        string provisional = Capture();
        Expect(provisional, "net.published", "False");
        Expect(provisional, "roster.count", "0");

        projecting.SetValue(session, false);
        string live = Capture("role");
        Expect(live, "role", "WorldServerClient");
        Expect(live, "net.published", "True");
        Expect(live, "net.rtt.ms", "40");
        Expect(live, "net.clockOffset.ms", "130");
        Expect(live, "net.bubble.epoch", "4");
        Expect(live, "net.peers", "2");
        Expect(live, "roster.count", "3");
        Expect(live, "roster.0", "id=46; name=Captain; local=True; bubbleLeader=False; ping=11");
        Expect(live, "roster.1", "id=61; name=unknown; local=False; bubbleLeader=False; ping=unknown");
        Expect(live, "roster.2", "id=72; name=Mate Watch; local=False; bubbleLeader=True; ping=24");
        Assert(!live.Contains("Distant Sailor") && !live.Contains(hiddenId.ToString()) && !live.Contains(playerId.ToString()),
            "Only the current bubble's display rows are included, never persistent identity values");

        var copy = (uint[])bubbles.GetType().GetMethod("CopyMemberNetIds", Hidden).Invoke(bubbles, null);
        copy[0] = 91;
        Assert(!Capture().Contains("Distant Sailor"), "Changing a detached roster result cannot change authority");
        Roster(5, 46);
        string departed = Capture();
        Expect(departed, "roster.count", "1");
        Assert(!departed.Contains("Mate Watch"), "A roster removal wins even with older public names available");

        rosterType.GetField("LocalPlayerId").SetValue(roster, hiddenId);
        Roster(6, 46, 72);
        string mismatch = Capture();
        Expect(mismatch, "roster.state", "membership only");
        Assert(!mismatch.Contains("Mate Watch"), "A prior player's roster cannot supply names or timing");

        peerField.SetValue(session, null);
        string lost = Capture();
        Expect(lost, "net.connected", "False");
        Expect(lost, "net.published", "False");
        Expect(lost, "roster.count", "0");
        Expect(lost, "net.rtt.ms", "unknown");
        State("Failed");
        sessionType.GetProperty("LastError").SetValue(session, "Server refused this game build.");
        var reason = sessionType.GetProperty("LastRejectReason");
        reason.SetValue(session, Enum.Parse(reason.PropertyType, "GameBuildMismatch"));
        string failed = Capture();
        Expect(failed, "net.role", "WorldServerClient");
        Expect(failed, "net.state", "Failed");
        Expect(failed, "net.lastReject", "GameBuildMismatch");
        Expect(failed, "net.hasErrorDetail", "True");
        Assert(Version() == "none" && !failed.Contains("join.bootstrapReady") &&
            !failed.Contains("Server refused this game build."),
            "A failed join exposes its canonical reason without live capabilities or arbitrary free-form details.");
    }
}
