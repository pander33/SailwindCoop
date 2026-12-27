using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using SailwindCoop.Server;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static void TestPanelWorkbench(string root)
    {
        string world = Path.Combine(root, "web-workbench");
        var cfg = new ServerConfig { WorldId = "web-workbench", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        string oldRun, operation;
        Row delayed;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            int calls = 0;
            Row Call(string mode, params (string key, object value)[] fields)
            {
                if (calls++ > 0 && calls % 10 == 0) System.Threading.Thread.Sleep(1050); // respect the local RPC budget
                var req = new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = mode };
                foreach (var f in fields) req[f.key] = f.value;
                return host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(req)));
            }
            var status = Call("status");
            Assert(!status.ContainsKey("error") && Guid.TryParseExact((string)status["runId"], "N", out _), "live world workbench advertises exact run");
            oldRun = (string)status["runId"];
            Assert(((List<string>)host.BuildPanelStatusObject("running", 0, 0, "")["worldAdminCapabilities"]).Contains("workbench.environment.v1"), "live status publishes new capability");
            Assert(Call("checkpoint").ContainsKey("error"), "reserved entity does not fall through to generic checkpoint mode");
            Assert(Call("status", ("actor", Guid.NewGuid().ToString("N"))).ContainsKey("error"), "panel cannot supply a game principal");
            var list = Call("list", ("action", "map"), ("kind", "vessel"), ("offset", 0), ("limit", 1));
            Assert(list.TryGetValue("rows", out var rows) && ((List<Row>)rows).Count <= 1, "map paginates exact server data");
            Assert(Call("list", ("action", "map"), ("kind", "vessel"), ("limit", 100)).ContainsKey("error"), "reject unbounded page");
            bool initialPause = (bool)status["paused"];
            operation = Guid.NewGuid().ToString("N");
            Row Preview(string id, bool pause) => Call("preview", ("action", "pause"), ("runId", oldRun), ("operationId", id), ("paused", pause));
            Row Apply(string id, bool pause, Row p, string confirm) => Call("apply", ("action", "pause"), ("runId", oldRun), ("operationId", id),
                ("paused", pause), ("fingerprint", p["fingerprint"]), ("confirm", confirm));
            string command = !initialPause ? "PAUSE" : "RESUME";
            var preview = Preview(operation, !initialPause);
            Assert(preview.ContainsKey("fingerprint") && (string)preview["confirmText"] == command, "preview uses explicit intent");
            Assert((bool)Call("status")["paused"] == initialPause, "preview does not mutate");
            Assert(Apply(operation, initialPause, preview, command).ContainsKey("error"), "apply must match typed target");
            Assert(Apply(operation, !initialPause, preview, "WRONG").ContainsKey("error"), "explicit confirmation required");
            Assert((bool)Call("status")["paused"] == initialPause, "mismatched apply cannot mutate");
            var applied = Apply(operation, !initialPause, preview, command);
            Assert(SimpleJson.GetBool(applied, "applied", false), "exact confirmed preview applies");
            var changed = Call("status");
            Assert((bool)changed["paused"] == !initialPause, "same authoritative pause state");
            Assert(SimpleJson.GetBool(Apply(operation, !initialPause, preview, command), "applied", false), "duplicate apply returns same receipt");
            Assert(Convert.ToUInt32(Call("status")["pauseRevision"]) == Convert.ToUInt32(changed["pauseRevision"]), "replay cannot bump pause revision");
            Assert(SimpleJson.GetBool(Call("operation", ("runId", oldRun), ("operationId", operation)), "applied", false), "lost ACK recovers without mutation");
            // Ordinary console changes invalidate a prepared action, even when the value returns.
            string stale = Guid.NewGuid().ToString("N");
            var staleP = Preview(stale, initialPause);
            host.ExecuteAdminCommand(initialPause ? "pause on" : "pause off");
            host.ExecuteAdminCommand(initialPause ? "pause off" : "pause on");
            Assert(Apply(stale, initialPause, staleP, (string)staleP["confirmText"]).ContainsKey("error"), "ABA pause revision invalidates stale preview");
            string delayedId = Guid.NewGuid().ToString("N");
            var prior = Preview(delayedId, initialPause);
            delayed = new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "apply",
                ["action"] = "pause", ["runId"] = oldRun, ["operationId"] = delayedId, ["paused"] = initialPause,
                ["fingerprint"] = prior["fingerprint"], ["confirm"] = prior["confirmText"] };
            Assert(Call("list", ("action", "audit"), ("offset", 0), ("limit", 10)).ContainsKey("rows"), "bounded redacted audit");
            // Absolute calendar requires a real paused world and advances at most 365 days.
            host.ExecuteAdminCommand("pause off");
            var clock = Call("status");
            int day = (int)clock["gameDay"];
            float hour = (float)clock["timeOfDay"];
            Row Calendar(string mode, string id, int targetDay, float targetHour, Row p = null)
            {
                var fields = new List<(string, object)> { ("action","calendar"), ("runId",oldRun), ("operationId",id),
                    ("day",targetDay), ("hour",targetHour) };
                if (p != null) { fields.Add(("fingerprint",p["fingerprint"])); fields.Add(("confirm","ADVANCE")); }
                return Call(mode, fields.ToArray());
            }
            Assert(Calendar("preview", Guid.NewGuid().ToString("N"), day + 1, hour).ContainsKey("error"),
                "unpaused calendar refused");
            host.ExecuteAdminCommand("pause on");
            Assert(Calendar("preview", Guid.NewGuid().ToString("N"), day, hour).ContainsKey("error"),
                "calendar cannot rewind or no-op");
            Assert(Calendar("preview", Guid.NewGuid().ToString("N"), day + 366, hour).ContainsKey("error"),
                "calendar cannot jump over 365 days");
            string calendarOp = Guid.NewGuid().ToString("N");
            var calendarPreview = Calendar("preview", calendarOp, day + 1, hour);
            Assert(calendarPreview.ContainsKey("fingerprint") && host.Database.GameDay == day, "calendar preview is read only");
            var calendar = Calendar("apply", calendarOp, day + 1, hour, calendarPreview);
            Assert(SimpleJson.GetBool(calendar,"applied",false) && host.Database.GameDay == day + 1 &&
                host.Database.TimeOfDay == hour, "shared typed A5 calendar kernel advances exact clock");
            Assert(SimpleJson.GetBool(Calendar("apply", calendarOp, day + 1, hour, calendarPreview),"applied",false) &&
                host.Database.GameDay == day + 1, "duplicate calendar action never advances time a second time");
            // Real panel file entry point, local IPC. No identity in JSON.
            string config = Path.Combine(world, "server.config.json");
            string id = Guid.NewGuid().ToString("N");
            string dir = Path.Combine(world, "logs", "panel-rpc");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, id + ".req.json"), "{\"version\":1,\"entity\":\"workbench\",\"mode\":\"status\"}");
            var req = PanelFileRpcHost.ReadRequest(config, id);
            PanelFileRpcHost.PublishResponse(req, host.RunPanelRpc(req.Body));
            var response = SimpleJson.ParseObject(File.ReadAllText(Path.Combine(dir, id + ".res.json")));
            Assert((string)response["runId"] == oldRun, "real file RPC request and response retains run");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.RunPanelRpc(delayed).ContainsKey("error"), "captured outstanding Apply rejected after server restart");
            var res = host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "operation", ["runId"] = oldRun, ["operationId"] = operation });
            Assert(SimpleJson.GetString(res, "error", "") == "unknown", "session-only lost receipt after restart explicitly unknown");
        }
        var offline = WorldServerHost.OfflineVesselAdmin(world, cfg, delayed);
        Assert(SimpleJson.GetString(offline, "error", "") == "unsupported", "offline process cannot execute live workbench actions");
    }

    private static void TestPanelWorkbenchRotation(string root)
    {
        string world = Path.Combine(root, "web-workbench-rotation");
        using var host = new WorldServerHost(world, new NullTransport(), new ServerConfig { WorldId = "web-workbench-rotation", Port = 0, UseRealStarterWorld = false, ShareMods = false });
        var status = host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "status" });
        string run = (string)status["runId"];
        bool target = !(bool)status["paused"];
        string first = Guid.NewGuid().ToString("N");
        Row Request(string id, string epoch) => new Row
        {
            ["version"] = 1, ["entity"] = "workbench", ["mode"] = "preview", ["action"] = "pause",
            ["runId"] = epoch, ["operationId"] = id, ["paused"] = target
        };
        // Same private dispatch and domain methods, a controlled monotonic clock:
        // no 60-second wall-clock delay or production time override.
        var invoke = typeof(WorldServerHost).GetMethod("RunPanelWorkbenchMutation",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Row Mutation(Row req, bool preview, long at) => (Row)invoke.Invoke(host, new object[] { req, preview, at });
        var firstReceipt = Mutation(Request(first, run), true, 1);
        Assert(firstReceipt.ContainsKey("fingerprint"), "first preview created");
        for (int i = 1; i < 2048; i++)
            Assert(Mutation(Request(Guid.NewGuid().ToString("N"), run), true, 1).ContainsKey("fingerprint"), "fill preview ledger");
        Assert(SimpleJson.GetString(Mutation(Request(Guid.NewGuid().ToString("N"), run), true, 1), "error", "") == "busy",
            "capacity protects active previews");
        var oldApply = Request(first, run);
        oldApply["mode"] = "apply"; oldApply["confirm"] = firstReceipt["confirmText"]; oldApply["fingerprint"] = firstReceipt["fingerprint"];
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "expired", "expired preview cannot apply");
        var next = Mutation(Request(Guid.NewGuid().ToString("N"), run), true, 60001);
        string nextRun = (string)next["runId"];
        Assert(nextRun != run && SimpleJson.GetString(next, "error", "") == "conflict", "full terminal/expired ledger rotates with no lifetime lockout");
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "unknown", "captured old apply cannot execute");
        oldApply["runId"] = nextRun;
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "unknown", "rewritten run without exact new preview denied");
        var newPreview = Mutation(Request(first, nextRun), true, 60001);
        Assert(newPreview.ContainsKey("fingerprint") && newPreview["fingerprint"].ToString() != oldApply["fingerprint"].ToString(), "new explicit preview binds fresh nonce");
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "conflict", "old token never matches new run preview");
        oldApply["fingerprint"] = newPreview["fingerprint"];
        Assert(SimpleJson.GetBool(Mutation(oldApply, false, 60001), "applied", false), "new confirmed action works after rotation");
        Assert(SimpleJson.GetString(host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "operation",
            ["runId"] = run, ["operationId"] = first }), "error", "") == "unknown", "old-run receipt cannot alias identical operation in new run");
    }
}
