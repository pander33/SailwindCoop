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
        // Existing history from an earlier version stays intact.
        const string oldLine = "{\"kind\":\"admin\",\"utcMs\":1,\"text\":\"old command\"}";
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        File.WriteAllText(file, oldLine + "\n");
        host.History = new WorldEventHistory(file, null);
        int at = 1;
        List<Row> New()
        {
            // Periodic ownership checks must not bring a recorded change back as a gameplay event.
            host.History.ObserveOwnership(db);
            host.History.Flush();
            var rows = HistoryRows(file);
            var fresh = rows.Skip(at).ToList();
            at = rows.Count;
            return fresh;
        }
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        var other = WorkflowBoat(db, NearSunspire(200), "Boris", 0);
        db.Players[ship.OriginalOwnerPlayerId].Currencies[0] = 5;

        // A player did this before the admin came; it must not be lost.
        host.History.ObserveOwnership(db);
        ship.PrivateControls = true;
        var transfer = new Row { ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "transfer", ["id"] = ship.VesselId.ToString("N"),
            ["target"] = new Row { ["crewId"] = other.OwnerCrewId.ToString("N") } };
        var apply = RescueApply(host, transfer, host.RunPanelRpc(transfer));
        var rows = New();
        string op = (string)apply["operationId"];
        Assert(ship.OwnerCrewId == other.OwnerCrewId && EconomyEngine.FindAdminReceipt(db, op) == (string)apply["fingerprint"], "transfer and receipt");
        Assert(rows.Count == 1 && (string)rows[0]["kind"] == "access" && !rows[0].ContainsKey("op"), "player event only: " + Kinds(rows));
        Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false), "repeat applies from receipt");
        host.RunPanelRpc(new Row { ["mode"] = "checkpoint" });
        host.RunPanelRpc(new Row(transfer) { ["mode"] = "apply", ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = "wrong" });
        Assert(New().Count == 0, "a repeat, a save and a refusal write nothing");

        // Several objects, one operation.
        LooseCrate(db, 300, NearSunspire(20)); LooseCrate(db, 301, NearSunspire(20));
        var batch = new Row { ["entity"] = "batch", ["mode"] = "preview", ["action"] = "trash", ["target"] = new Row { ["entity"] = "item" }, ["ids"] = new List<object> { "300", "301" } };
        var appliedBatch = RescueApply(host, batch, host.RunPanelRpc(batch));
        Assert(db.Items[300].Placement == ItemPlacementKind.Tombstone && db.Items[301].Placement == ItemPlacementKind.Tombstone &&
            EconomyEngine.FindAdminReceipt(db, (string)appliedBatch["operationId"]) == (string)appliedBatch["fingerprint"] && New().Count == 0,
            "trash commits without an event");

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
        var appliedSweep = new Row(sweep) { ["mode"] = "apply", ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = preview["fingerprint"] };
        var reply = host.RunPanelRpc(appliedSweep);
        Assert(SimpleJson.GetInt(reply, "appliedCount", 0) == 3 && idle.All(v => v.IsStored) &&
            EconomyEngine.FindAdminReceipt(db, (string)appliedSweep["operationId"]) == (string)appliedSweep["fingerprint"] && New().Count == 0,
            "sweep commits without an event");

        idle[0].CustomName = "Ghost";
        var hide = HideRequest(idle[0], "trash", "with");
        var asks = host.RunPanelRpc(hide);
        hide["confirm"] = asks["confirmText"]; // the last ship of its owner
        var appliedHide = RescueApply(host, hide, asks);
        Assert(idle[0].AdminStored && EconomyEngine.FindAdminReceipt(db, (string)appliedHide["operationId"]) == (string)appliedHide["fingerprint"] &&
            New().Count == 0, "ship trash commits without an event");

        // A player.
        Guid boris = other.OriginalOwnerPlayerId;
        var evacuate = new Row { ["entity"] = "player", ["mode"] = "preview", ["action"] = "evacuate", ["id"] = boris.ToString("N"), ["target"] = new Row { ["vesselId"] = other.VesselId.ToString("N") } };
        var appliedEvac = RescueApply(host, evacuate, host.RunPanelRpc(evacuate));
        Assert(db.Players[boris].SupportKind == SupportAnchorKind.Vessel && db.Players[boris].SupportVesselId == other.VesselId &&
            EconomyEngine.FindAdminReceipt(db, (string)appliedEvac["operationId"]) == (string)appliedEvac["fingerprint"] &&
            New().Count == 0, "player evacuation commits without an event");

        // The same server-owned operation can also run without the panel RPC wrapper.
        bool restricted = !other.PrivateControls;
        var access = new Row { ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "access", ["id"] = other.VesselId.ToString("N"),
            ["target"] = new Row { ["restricted"] = restricted } };
        var appliedAccess = new Row(access) { ["mode"] = "apply", ["fingerprint"] = host.RunVesselAdmin(access)["fingerprint"],
            ["operationId"] = Guid.NewGuid().ToString("N") };
        Assert(SimpleJson.GetBool(host.RunVesselAdmin(appliedAccess), "applied", false) && other.PrivateControls == restricted &&
            EconomyEngine.FindAdminReceipt(db, (string)appliedAccess["operationId"]) == (string)appliedAccess["fingerprint"] &&
            New().Count == 0, "direct administration commits without an event");
        // Afterwards the next player action is visible, and the historical line was never rewritten.
        other.PrivateControls = !other.PrivateControls;
        rows = New();
        Assert(Kinds(rows) == "access" && !rows[0].ContainsKey("op") && File.ReadLines(file).First() == oldLine, "ordinary history stays");
        Guid shipId = ship.VesselId, ownerCrew = other.OwnerCrewId, otherId = other.VesselId;
        host.Dispose();
        using var replay = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        replay.History = new WorldEventHistory(file, null);
        replay.History.ObserveOwnership(replay.Database);
        replay.History.Flush();
        Assert(replay.Database.Vessels[shipId].OwnerCrewId == ownerCrew && replay.Database.Items[300].Placement == ItemPlacementKind.Tombstone &&
            EconomyEngine.FindAdminReceipt(replay.Database, op) == (string)apply["fingerprint"] &&
            SimpleJson.GetBool(replay.RunPanelRpc(apply), "applied", false), "receipt and world after restart");
        replay.Database.Vessels[otherId].PrivateControls = !replay.Database.Vessels[otherId].PrivateControls;
        replay.History.ObserveOwnership(replay.Database);
        replay.History.Flush();
        var all = HistoryRows(file);
        Assert(all.Count == at + 1 && Kinds(all.Skip(1)) == "access,access,access" &&
            all.Skip(1).All(r => !r.ContainsKey("op")) && File.ReadLines(file).First() == oldLine, "history after restart");
    }

    private static void TestAdminHistoryConsoleCrew(string root)
    {
        using var host = WorkflowEmptyWorld(root, "history-cli-crew", out var cfg);
        var db = host.Database;
        var a = WorkflowBoat(db, NearSunspire(101), "Anna", 0);
        var b = WorkflowBoat(db, NearSunspire(202), "Boris", 0);
        var c = WorkflowBoat(db, NearSunspire(303), "Cara", 0);
        var player = new PlayerRecord { PlayerId = Guid.NewGuid(), Name = "Dana" };
        db.Players[player.PlayerId] = player;
        string file = HistoryFile(root, cfg.WorldId);
        host.History = new WorldEventHistory(file, null);
        host.History.ObserveOwnership(db);

        a.PrivateControls = !a.PrivateControls; // An ordinary action waiting for the periodic scan.
        string assignment = host.ExecuteAdminCommand("crew assign-boat " + a.BoatIndex + " " + b.OwnerCrewId.ToString("N"));
        Assert(a.OwnerCrewId == b.OwnerCrewId, "console assignment: " + assignment);
        string joined = host.ExecuteAdminCommand("crew join " + player.PlayerId.ToString("N") + " " + b.OwnerCrewId.ToString("N"));
        Assert(player.CrewId == b.OwnerCrewId, "console crew join: " + joined);
        string left = host.ExecuteAdminCommand("crew leave " + player.PlayerId.ToString("N"));
        Assert(player.CrewId != Guid.Empty && player.CrewId != b.OwnerCrewId, "console crew leave: " + left);
        string reset = host.ExecuteAdminCommand("reset-player " + c.OriginalOwnerPlayerId.ToString("N"));
        Assert(!db.Vessels.ContainsKey(c.VesselId), "console reset: " + reset);
        host.History.ObserveOwnership(db);
        host.History.Flush();
        Assert(Kinds(HistoryRows(file)) == "access", "only preceding player action, got " + Kinds(HistoryRows(file)));

        // Same transaction as accepting an ordinary crew invitation.
        Assert(host.Economy.JoinCrew(player.PlayerId, b.OwnerCrewId, WorkflowNow, out string why), why);
        host.Dispose();
        using var replay = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        Assert(replay.Database.Vessels[a.VesselId].OwnerCrewId == b.OwnerCrewId &&
            !replay.Database.Vessels.ContainsKey(c.VesselId) && replay.Database.Players[player.PlayerId].CrewId == b.OwnerCrewId,
            "both administrative and gameplay state persisted");
        replay.History = new WorldEventHistory(file, null);
        replay.History.ObserveOwnership(replay.Database);
        replay.History.Flush();
        Assert(Kinds(HistoryRows(file)) == "access,player_crew", "only ordinary crew change survives restart: " + Kinds(HistoryRows(file)));
    }

    private static void TestAdminHistoryConsoleDeparture(string root)
    {
        var cfg = new ServerConfig { WorldId = "history-cli-departure", Port = 0, ShareMods = false, UseRealStarterWorld = false,
            AccessChangesSessionOnly = true, CrewMode = ServerConfig.CrewModeSoloTeams };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        string file = HistoryFile(root, cfg.WorldId);
        host.History = new WorldEventHistory(file, null);
        host.History.ObserveOwnership(host.Database);
        uint Join(uint sid, string name)
        {
            uint net = AuthenticateModClient(host, wire, sid, IdentityCrypto.GenerateIdentity(), name, null, out bool denied, gameVersion: "1.0.3");
            Assert(!denied && net != 0, "join " + name);
            return net;
        }
        uint k = Join(80, "K"); var ban = Join(81, "B"); Join(82, "S");
        string kicked = host.ExecuteAdminCommand("kick " + k);
        string banned = host.ExecuteAdminCommand("ban " + ban);
        Assert(!host.SessionsByIdInternal.ContainsKey(80) && !host.SessionsByIdInternal.ContainsKey(81), kicked + "; " + banned);
        host.OnPeerDisconnected(82, "client-disconnect");
        host.History.Flush();
        var departures = HistoryRows(file).Where(r => (string)r["kind"] == "left").ToList();
        Assert(departures.Count == 1 && (string)departures[0]["name"] == "S" && Text(departures[0]) == "client-disconnect",
            "ordinary disconnect only: " + string.Join(",", departures.Select(Text)));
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
