using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static string HistoryFile(string root, string name) => Path.Combine(root, name + "-logs", "world-history", WorldEventHistory.FileNameFor(name) + ".jsonl");

    private static List<Row> HistoryRows(string file)
    {
        if (!File.Exists(file)) return new List<Row>();
        // As the panel reads it: while the server has it.
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd().Split('\n').Where(l => l.Length > 0).Select(SimpleJson.ParseObject).ToList();
    }

    private static string Kinds(IEnumerable<Row> rows) => string.Join(",", rows.Select(r => (string)r["kind"]));
    private static string Text(Row row) => SimpleJson.GetString(row, "text", "");

    private static void TestAdminHistory(string root)
    {
        var cfg = new ServerConfig { WorldId = "history-live", Port = 0, ShareMods = false, UseRealStarterWorld = false, CheckpointIntervalSeconds = 3600, CrewMode = ServerConfig.CrewModeSoloTeams };
        string file = HistoryFile(root, cfg.WorldId);
        var logs = new List<string>();
        var wire = new ModApiSmokeTransport();
        Guid player, boat;
        using (var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg))
        {
            var db = host.Database;
            host.History = new WorldEventHistory(file, logs.Add);
            var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
            boat = ship.VesselId;
            host.Tick(host.ClockMs);
            Assert(File.Exists(file) && HistoryRows(file).Count == 0, "the first look only remembers, and the panel sees that there is a history");

            uint net = AuthenticateModClient(host, wire, 80, IdentityCrypto.GenerateIdentity(), "Eve\nX", null, out bool denied, gameVersion: "1.0.3");
            Assert(!denied && net != 0, "player");
            player = host.SessionsByIdInternal[80].PlayerId;
            host.PublishVesselLifecycleEvent("stored", ship);
            host.PublishVesselLifecycleEvent("restored", ship);
            host.PublishVesselLifecycleEvent("updated", ship); // the comparison reports what it was
            ship.WaterLevel = .63f;
            host.Incidents.Observe(ship, 1);
            host.Incidents.Observe(ship, 2);
            var boris = new PlayerRecord { PlayerId = Guid.NewGuid(), Name = "Boris", CrewId = ship.OwnerCrewId };
            db.Players[boris.PlayerId] = boris;
            ship.OriginalOwnerPlayerId = boris.PlayerId; ship.PrivateControls = true;
            Guid old = ship.OwnerCrewId;
            ship.OwnerCrewId = db.Players[player].CrewId;
            host.OnPeerDisconnected(80, "bye");
            host.History.ObserveOwnership(db);
            boris.CrewId = db.Players[player].CrewId;
            db.Vessels.Remove(boat);
            host.History.ObserveOwnership(db);
            host.History.Flush();
            var rows = HistoryRows(file);
            string label = WorldPortCatalog.DescribeHull(ship.PrefabIndex);
            Assert(Kinds(rows.Where(r => (string)r["kind"] != "spawned")) == "joined,stored,restored,Flooding50,left,owner,crew,access,removed,player_crew", "events " + Kinds(rows));
            Row Of(string kind) => rows.Single(r => (string)r["kind"] == kind);
            Assert((string)Of("joined")["playerId"] == player.ToString("N") && !((string)Of("joined")["name"]).Contains('\n') && Text(Of("left")) == "bye", "player");
            Assert((string)Of("stored")["vesselId"] == boat.ToString("N") && SimpleJson.GetInt(Of("stored"), "boat", 0) == ship.BoatIndex && (string)Of("stored")["name"] == label && !Of("stored").ContainsKey("op"), "ship");
            Assert(Text(Of("Flooding50")) == "63" && Text(Of("owner")) == "Anna → Boris" && Text(Of("access")) == "owner" &&
                Text(Of("crew")) == db.Crews[old].Name + " → " + db.Crews[ship.OwnerCrewId].Name.Replace('\n', ' ') && (string)Of("player_crew")["playerId"] == boris.PlayerId.ToString("N") &&
                (string)Of("removed")["name"] == label, "what changed");
            Assert(rows.All(r => r.ContainsKey("utcMs")) && !Regex.IsMatch(File.ReadAllText(file), @"\d+\.\d+\.\d+\.\d+") && logs.Count == 0, "no address");
            WorkflowBoat(db, NearSunspire(200), "Clara", 0).CustomName = "Pearl";
        }
        int before = HistoryRows(file).Count;
        using (var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg))
        {
            Assert(host.History == null, "only a dedicated server keeps one");
            host.PublishVesselLifecycleEvent("stored", host.Database.Vessels.Values.First());
            host.Tick(host.ClockMs);
            host.History = new WorldEventHistory(file, logs.Add);
            host.Tick(host.ClockMs);
            Assert(HistoryRows(file).Count == before, "nothing after a start");
            host.Database.Vessels.Values.First(v => v.CustomName == "Pearl").PrivateControls = true;
        }
        var all = HistoryRows(file);
        Assert(all.Count == before + 1 && (string)all.Last()["kind"] == "access" && (string)all.Last()["name"] == "Pearl", "the end of the server writes the rest");
    }

    private static void TestAdminHistoryActions(string root)
    {
        using var host = WorkflowEmptyWorld(root, "history-actions", out var cfg, c => c.StoreIdleStarterBoatAfterDays = 7);
        var db = host.Database;
        string file = HistoryFile(root, cfg.WorldId);
        host.History = new WorldEventHistory(file, null);
        List<Row> New(ref int seen) { host.History.Flush(); var rows = HistoryRows(file); var fresh = rows.Skip(seen).ToList(); seen = rows.Count; return fresh; }
        int at = 0;
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        var other = WorkflowBoat(db, NearSunspire(200), "Boris", 0);
        db.Players[ship.OriginalOwnerPlayerId].Currencies[0] = 5;

        // A player did this before the admin came; it is not the work of the admin.
        host.History.ObserveOwnership(db);
        ship.PrivateControls = true;
        var transfer = new Row { ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "transfer", ["id"] = ship.VesselId.ToString("N"),
            ["target"] = new Row { ["crewId"] = other.OwnerCrewId.ToString("N") } };
        var apply = RescueApply(host, transfer, host.RunPanelRpc(transfer));
        var rows = New(ref at);
        string op = (string)apply["operationId"];
        Assert(rows.Count >= 3 && (string)rows[0]["kind"] == "access" && !rows[0].ContainsKey("op") && rows.Skip(1).All(r => (string)r["op"] == op && (string)r["vesselId"] == ship.VesselId.ToString("N")) &&
            rows.Count(r => (string)r["kind"] == "admin" && Text(r) == "vessel.transfer") == 1 && rows.Count(r => (string)r["kind"] == "crew") == 1, "transfer " + Kinds(rows));
        host.RunPanelRpc(apply);
        host.RunPanelRpc(new Row { ["mode"] = "checkpoint" });
        host.RunPanelRpc(new Row(transfer) { ["mode"] = "apply", ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = "wrong" });
        Assert(New(ref at).Count == 0 && host.History.Operation == "", "a repeat, a save and a refusal write nothing");

        // Several objects, one operation.
        LooseCrate(db, 300, NearSunspire(20)); LooseCrate(db, 301, NearSunspire(20));
        var batch = new Row { ["entity"] = "batch", ["mode"] = "preview", ["action"] = "trash", ["target"] = new Row { ["entity"] = "item" }, ["ids"] = new List<object> { "300", "301" } };
        op = (string)RescueApply(host, batch, host.RunPanelRpc(batch))["operationId"];
        rows = New(ref at);
        Assert(rows.Count == 2 && rows.All(r => (string)r["kind"] == "admin" && Text(r) == "item.trash" && (string)r["op"] == op) && rows.Select(r => (string)r["name"]).OrderBy(x => x).SequenceEqual(new[] { "300", "301" }), "batch " + Kinds(rows));
        var idle = Enumerable.Range(0, 3).Select(i =>
        {
            var v = WorkflowBoat(db, Vector3.zero, "Idle" + i, 90, 20);
            WorldDatabase.GetRegionStarterSpec(0, out _, out Vector3 pier, out _, out _, out _, out _, out _, out _, out _, out _);
            v.StarterRegion = 0; v.RealPos = pier;
            return v;
        }).ToList();
        var sweep = new Row { ["entity"] = "sweep", ["mode"] = "preview" };
        var preview = host.RunPanelRpc(sweep);
        sweep["ids"] = ((List<string>)preview["ids"]).Cast<object>().ToList();
        op = Guid.NewGuid().ToString("N");
        var reply = host.RunPanelRpc(new Row(sweep) { ["mode"] = "apply", ["operationId"] = op, ["fingerprint"] = preview["fingerprint"] });
        rows = New(ref at);
        var admin = rows.Where(r => (string)r["kind"] == "admin").ToList();
        Assert(SimpleJson.GetInt(reply, "appliedCount", 0) == 3 && admin.Count == 3 && admin.All(r => (string)r["op"] == op && Text(r) == "sweep") && idle.All(v => admin.Any(r => (string)r["vesselId"] == v.VesselId.ToString("N"))), "sweep " + Kinds(rows));

        idle[0].CustomName = "Ghost";
        var hide = HideRequest(idle[0], "trash", "with");
        var asks = host.RunPanelRpc(hide);
        hide["confirm"] = asks["confirmText"]; // the last ship of its owner
        RescueApply(host, hide, asks);
        rows = New(ref at);
        Assert(rows.Count(r => Text(r) == "vessel.trash" && (string)r["name"] == "Ghost" && (string)r["vesselId"] == idle[0].VesselId.ToString("N")) == 1, "trash " + Kinds(rows));

        // A player.
        Guid boris = other.OriginalOwnerPlayerId;
        var evacuate = new Row { ["entity"] = "player", ["mode"] = "preview", ["action"] = "evacuate", ["id"] = boris.ToString("N"), ["target"] = new Row { ["vesselId"] = other.VesselId.ToString("N") } };
        RescueApply(host, evacuate, host.RunPanelRpc(evacuate));
        rows = New(ref at);
        Assert(rows.Count == 1 && Text(rows[0]) == "player.evacuate" && (string)rows[0]["playerId"] == boris.ToString("N") && (string)rows[0]["name"] == "Boris", "player " + Kinds(rows));
    }

    private static void TestAdminHistoryFile(string root)
    {
        Assert(WorldEventHistory.FileNameFor("My_world-1") == "My_world-1", "plain name");
        foreach (string bad in new[] { "../x", "a/b", "мир", "", "a.b", new string('a', 101), "a\n" })
            Assert(Regex.IsMatch(WorldEventHistory.FileNameFor(bad), "^[0-9a-f]{64}$"), "stays in its folder: " + bad);

        string file = Path.Combine(root, "history-file", "w.jsonl"), prev = Path.Combine(root, "history-file", "w.prev.jsonl");
        var logs = new List<string>();
        var history = new WorldEventHistory(file, logs.Add, maxBytes: 2000);
        for (int i = 0; i < 30; i++) { history.Append("stored", Guid.Empty, 1, Guid.Empty, "ship", i.ToString()); history.Flush(); }
        Assert(new FileInfo(file).Length <= 2000 && File.Exists(prev) && new FileInfo(prev).Length <= 2000 && Text(HistoryRows(file).Last()) == "29" &&
            int.Parse(Text(HistoryRows(prev).Last())) + 1 == int.Parse(Text(HistoryRows(file).First())), "a new file at the limit");

        // The end of a line is missing after a crash.
        File.AppendAllText(file, "{\"utcMs\":1,\"ki");
        history.Append("restored", Guid.Empty, 1, Guid.Empty, "", new string('x', 500) + "\r\n");
        history.Flush();
        string last = File.ReadAllText(file).TrimEnd('\n').Split('\n').Last();
        Assert(Text(SimpleJson.ParseObject(last)).Length == 200, "the next line stands alone");

        // A folder that cannot be written.
        string blocked = Path.Combine(root, "history-blocked");
        File.WriteAllText(blocked, "a file, not a folder");
        history = new WorldEventHistory(Path.Combine(blocked, "w.jsonl"), logs.Add);
        for (int i = 0; i < 1500; i++) history.Append("stored", Guid.Empty, 1, Guid.Empty, "", i.ToString());
        history.Flush(); history.Flush();
        Assert(logs.Count == 1, "said once: " + logs.Count);
        File.Delete(blocked);
        history.Dispose();
        var kept = HistoryRows(Path.Combine(blocked, "w.jsonl"));
        Assert(kept.Count == 1000 && Text(kept[0]) == "500", "the last thousand are kept");
    }
}
