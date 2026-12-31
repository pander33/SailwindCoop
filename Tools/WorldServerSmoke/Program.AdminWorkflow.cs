using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private const long WorkflowDayMs = 86400000L;
    private static long WorkflowNow => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // A starter boat of one player in a crew of their own, last seen some days ago.
    private static VesselRecord WorkflowBoat(WorldDatabase db, Vector3 pos, string owner, double daysAgo, int prefab = 40)
    {
        var v = db.AddStarterVessel(prefab, pos);
        var player = new PlayerRecord { PlayerId = Guid.NewGuid(), Name = owner, CrewId = Guid.NewGuid(),
            LastSeenUtcMs = WorkflowNow - (long)(daysAgo * WorkflowDayMs) };
        db.Players[player.PlayerId] = player;
        db.Crews[player.CrewId] = new CrewRecord { CrewId = player.CrewId, Name = owner + "'s crew", LeaderPlayerId = player.PlayerId,
            MemberPlayerIds = new List<Guid> { player.PlayerId } };
        v.OriginalOwnerPlayerId = player.PlayerId;
        v.OwnerCrewId = player.CrewId;
        v.IsStarterVessel = true;
        return v;
    }

    private static Vector3 NearSunspire(float metres)
    {
        Assert(WorldPortCatalog.TryGetPort(16, out var port), "Sunspire is catalogued");
        return new Vector3(port.X + metres * .6f, 0, port.Z + metres * .8f);
    }

    private static List<Row> VesselRows(WorldServerHost host, string sort = null, int limit = 50, int offset = 0)
    {
        var request = new Row { ["entity"] = "vessel", ["mode"] = "list", ["limit"] = limit, ["offset"] = offset };
        if (sort != null) request["sort"] = sort;
        var reply = host.RunPanelRpc(request);
        Assert(!reply.ContainsKey("error"), "ship list " + SimpleJson.SerializeObject(reply, false));
        return (List<Row>)reply["rows"];
    }

    private static void TestWorkflowShipTable(string root)
    {
        var cfg = new ServerConfig { WorldId = "workflow-table", Port = 0 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var db = host.Database;
        foreach (var old in db.Vessels.Values.ToList()) { db.VesselByBoatIndex.Remove(old.BoatIndex); db.Vessels.Remove(old.VesselId); }
        var fresh = WorkflowBoat(db, NearSunspire(1500), "Boris", 0.1);
        var stale = WorkflowBoat(db, NearSunspire(100), "Anna", 40);
        fresh.HullDamage = .5f;
        stale.WaterLevel = .4f;
        for (uint i = 0; i < 3; i++)
            db.Items[500 + i] = new ItemRecord { ItemId = 500 + i, PrefabIndex = 1, VesselId = i == 2 ? Guid.Empty : stale.VesselId,
                Placement = i == 2 ? ItemPlacementKind.Container : ItemPlacementKind.VesselDeck, ParentItemId = i == 2 ? 500u : 0u };
        db.Items[600] = new ItemRecord { ItemId = 600, PrefabIndex = 1, VesselId = fresh.VesselId, Placement = ItemPlacementKind.Tombstone };
        string a = stale.VesselId.ToString("N"), b = fresh.VesselId.ToString("N");

        Assert(WorldServerHost.GetWorldAdminCapabilities().Contains("vessels.table"), "the panel can see the table is supported");
        var rows = VesselRows(host, "activity");
        Assert((string)rows[0]["id"] == a && (string)rows[1]["id"] == b, "oldest activity first");
        Assert((int)rows[0]["items"] == 3 && (int)rows[1]["items"] == 0, "an item in a container counts, a tombstone does not");
        Assert((string)rows[0]["portName"] == "Sunspire" && Math.Abs((double)rows[0]["portDistance"] - 100) < 1 &&
            Math.Abs((double)rows[1]["portDistance"] - 1500) < 5, "place " + SimpleJson.SerializeObject(new Row { ["rows"] = rows }, false));
        Assert(!(bool)rows[0]["crewOnline"] && !(bool)rows[0]["privateControls"], "flags");
        Assert(Math.Abs(WorkflowNow - (long)rows[0]["lastActivityUtcMs"] - 40 * WorkflowDayMs) < 60000, "last seen");
        Assert((string)VesselRows(host)[0]["id"] == b && (string)VesselRows(host, "boat")[0]["id"] == b, "default order is the boat number");
        Assert((string)VesselRows(host, "items")[0]["id"] == a, "most items first");
        Assert((string)VesselRows(host, "items", 1, 1)[0]["id"] == b, "sorted before paging");
        Assert((string)VesselRows(host, "water")[0]["id"] == a && (string)VesselRows(host, "damage")[0]["id"] == b, "worst first");
        Assert(SimpleJson.GetString(host.RunPanelRpc(new Row { ["entity"] = "vessel", ["mode"] = "list", ["sort"] = "x" }), "error", "") == "invalid", "unknown order");

        // A manual restore counts as activity; a ship nobody knows anything about comes first.
        stale.LastManualRestoreUtcMs = WorkflowNow;
        Assert((string)VesselRows(host, "activity")[0]["id"] == b, "restore is activity");
        db.Players[stale.OriginalOwnerPlayerId].LastSeenUtcMs = 0;
        stale.LastManualRestoreUtcMs = 0;
        stale.RealPos = new Vector3(float.NaN, 0, 0);
        stale.PrivateControls = true;
        var lost = VesselRows(host, "activity")[0];
        Assert((string)lost["id"] == a && (long)lost["lastActivityUtcMs"] == 0L, "unknown activity first");
        Assert(lost["portDistance"] == null && (string)lost["portName"] == "" && (bool)lost["privateControls"], "no position");
        var detail = (Row)host.RunPanelRpc(new Row { ["entity"] = "vessel", ["mode"] = "detail", ["id"] = a })["vessel"];
        Assert((int)detail["items"] == 3 && detail.ContainsKey("lastActivityUtcMs"), "the card has the same fields");
    }

    private static string RpcError(Row reply) => SimpleJson.GetString(reply, "error", "");

    private static Row ApplyOf(Row request, Row preview) => new Row(request) { ["mode"] = "apply",
        ["fingerprint"] = preview["fingerprint"], ["operationId"] = Guid.NewGuid().ToString("N") };

    private static void TestWorkflowAccess(string root)
    {
        var cfg = new ServerConfig { WorldId = "workflow-access", Port = 0, CrewMode = ServerConfig.CrewModeSoloTeams, CheckpointIntervalSeconds = 3600 };
        string world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        var host = new WorldServerHost(world, wire, cfg);
        Guid boat, crewmate = Guid.NewGuid();
        Row apply;
        try
        {
            var db = host.Database;
            var v = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
            boat = v.VesselId;
            db.Players[crewmate] = new PlayerRecord { PlayerId = crewmate, Name = "Boris", CrewId = v.OwnerCrewId };
            db.Crews[v.OwnerCrewId].MemberPlayerIds.Add(crewmate);
            host.ExecuteAdminCommand("save");
            var peer = new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = crewmate, Stage = PeerJoinStage.Playing };
            peer.Routing.NetId = peer.NetId;
            host.Sessions.ById.Add(peer.SessionId, peer);
            host.Sessions.ByNetId.Add(peer.NetId, peer);

            Assert(WorldServerHost.GetWorldAdminCapabilities().Contains("vessels.access"), "capability");
            Assert(RpcError(host.RunPanelRpc(RescueRequest(boat, "access"))) == "invalid", "the wanted value is required");
            Assert(RpcError(host.RunPanelRpc(RescueRequest(boat, "access", new Row { ["restricted"] = "yes" }))) == "invalid", "and it is a Boolean");
            Assert(Blocks(host.RunPanelRpc(RescueRequest(boat, "access", new Row { ["restricted"] = false }))).SequenceEqual(new[] { "unchanged" }), "no change");

            var request = RescueRequest(boat, "access", new Row { ["restricted"] = true });
            var preview = host.RunPanelRpc(request);
            Assert(!(bool)preview["restrictedBefore"] && (bool)preview["restricted"] && Blocks(preview).Length == 0 &&
                (string)preview["owner"] == "Anna" && (string)preview["crew"] == "Anna's crew" && (int)preview["members"] == 2,
                "preview names the change " + SimpleJson.SerializeObject(preview, false));
            Assert(v.AllowsControls(crewmate), "a preview changes nothing");

            v.PrivateControls = true;
            Assert(RpcError(host.RunPanelRpc(ApplyOf(request, preview))) == "conflict", "the owner was faster");
            v.PrivateControls = false;

            wire.Sent.Clear();
            apply = RescueApply(host, request, preview);
            Assert(v.PrivateControls && !v.AllowsControls(crewmate) && v.AllowsControls(v.OriginalOwnerPlayerId), "only the owner");
            Assert(wire.Sent.Any(p => p.SessionId == 29 && p.Msg is CrewRosterStateMsg roster &&
                roster.BoatOwners.Any(b => b.VesselId == boat && b.PrivateControls)), "the crew learns it at once");
            ulong cut = db.LastOperationId;
            Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false) && db.LastOperationId == cut, "repeat is a no-op");
            apply["fingerprint"] = "other";
            Assert(RpcError(host.RunPanelRpc(apply)) == "conflict", "an operation belongs to one request");

            Guid owner = v.OriginalOwnerPlayerId;
            v.PrivateControls = false;
            v.OriginalOwnerPlayerId = Guid.Empty;
            Assert(Blocks(host.RunPanelRpc(RescueRequest(boat, "access", new Row { ["restricted"] = true }))).Contains("no_owner"), "nobody to restrict to");
            v.OriginalOwnerPlayerId = Guid.NewGuid(); // escrow or deleted player ID absent from db.Players
            Assert(Blocks(host.RunPanelRpc(RescueRequest(boat, "access", new Row { ["restricted"] = true }))).Contains("no_owner"), "missing player cannot be locked to");
            v.PrivateControls = true;
            Assert(Blocks(host.RunPanelRpc(RescueRequest(boat, "access", new Row { ["restricted"] = false }))).Length == 0, "ownerless locked ship can still be unlocked");
            v.OriginalOwnerPlayerId = owner;
        }
        finally { host.SimulateCrashDispose(); }

        using (var replay = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var v = replay.Database.Vessels[boat];
            Assert(v.PrivateControls, "a crash keeps the change");
            var hide = RescueRequest(boat, "quarantine", new Row { ["cargo"] = "with" });
            var preview = replay.RunPanelRpc(hide);
            hide["confirm"] = preview["confirmText"];
            RescueApply(replay, hide, preview);
            var open = RescueRequest(boat, "access", new Row { ["restricted"] = false });
            RescueApply(replay, open, replay.RunPanelRpc(open));
            Assert(v.IsStored && !v.PrivateControls, "a stored ship can be changed");
        }

        var offline = RescueRequest(boat, "access", new Row { ["restricted"] = true });
        var offlinePreview = WorldServerHost.OfflineVesselAdmin(world, cfg, offline);
        Assert(SimpleJson.GetBool(WorldServerHost.OfflineVesselAdmin(world, cfg, ApplyOf(offline, offlinePreview)), "applied", false), "stopped server");
        using (var check = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(check.Database.Vessels[boat].PrivateControls, "saved by the stopped path");

        var single = new ServerConfig { WorldId = "workflow-access-single", Port = 0, CrewMode = ServerConfig.CrewModeSingleCrew };
        using var one = new WorldServerHost(Path.Combine(root, single.WorldId), new NullTransport(), single);
        var shared = WorkflowBoat(one.Database, NearSunspire(100), "Anna", 0);
        Assert(Blocks(one.RunPanelRpc(RescueRequest(shared.VesselId, "access", new Row { ["restricted"] = true }))).Contains("single_crew"), "one crew");
    }

    // A save asked for during another save must not be forgotten.
    private static void TestWorkflowRequestedCheckpoint(string root)
    {
        var cfg = new ServerConfig { WorldId = "workflow-checkpoint", Port = 0, CrewMode = ServerConfig.CrewModeSoloTeams, CheckpointIntervalSeconds = 3600 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var v = WorkflowBoat(host.Database, NearSunspire(100), "Anna", 0);
        host.Tick(1000);
        var saved = new List<ulong>();
        using var watch = host.Events.Subscribe<SailwindCoop.Server.Contracts.CheckpointWrittenEvent>(e => saved.Add(e.LastOperationId));
        Assert(host.TryBeginPeriodicCheckpoint(), "a save is running");
        var request = RescueRequest(v.VesselId, "access", new Row { ["restricted"] = true });
        RescueApply(host, request, host.RunPanelRpc(request));
        ulong cut = host.Database.LastOperationId;
        for (int i = 0; i < 400 && saved.Count < 2; i++) { host.Tick(1100 + i * 10); System.Threading.Thread.Sleep(10); }
        Assert(saved.Count == 2 && saved[0] < cut && saved[1] >= cut, "the second save has the change: " + string.Join(",", saved) + " / " + cut);
        for (int i = 0; i < 30; i++) { host.Tick(6000 + i * 10); System.Threading.Thread.Sleep(5); }
        Assert(saved.Count == 2, "one request is one save");
    }

    private static WorldServerHost WorkflowEmptyWorld(string root, string name, out ServerConfig cfg, Action<ServerConfig> tune = null)
    {
        cfg = new ServerConfig { WorldId = name, Port = 0, CrewMode = ServerConfig.CrewModeSoloTeams };
        tune?.Invoke(cfg);
        var host = new WorldServerHost(Path.Combine(root, name), new NullTransport(), cfg);
        host.Database.Vessels.Clear();
        host.Database.VesselByBoatIndex.Clear();
        host.Database.Items.Clear();
        return host;
    }

    private static Row Attention(WorldServerHost host)
    {
        var reply = host.RunPanelRpc(new Row { ["entity"] = "attention", ["mode"] = "list" });
        Assert(!reply.ContainsKey("error"), "attention list " + SimpleJson.SerializeObject(reply, false));
        return reply;
    }

    private static Row Problem(Row list, object id) => ((List<Row>)list["rows"]).SingleOrDefault(r => (string)r["id"] ==
        (id is Guid g ? g.ToString("N") : id.ToString()));

    // "code+also,also", or "" for an object without a row.
    private static string Codes(Row list, object id)
    {
        Row row = Problem(list, id);
        if (row == null) return "";
        var also = (string[])row["also"];
        return (string)row["code"] + (also.Length == 0 ? "" : "+" + string.Join(",", also));
    }

    private static void TestWorkflowAttentionShips(string root)
    {
        using var host = WorkflowEmptyWorld(root, "workflow-attention", out var cfg);
        var db = host.Database;
        Assert(WorldServerHost.GetWorldAdminCapabilities().Contains("attention.v1"), "capability");
        Assert(RpcError(host.RunPanelRpc(new Row { ["entity"] = "attention", ["mode"] = "preview" })) == "invalid", "read only");
        Assert(((List<Row>)Attention(host)["rows"]).Count == 0, "an empty world has no problems");

        VesselRecord Boat(string owner, double days, Action<VesselRecord> tune = null)
        {
            var v = WorkflowBoat(db, NearSunspire(12000), owner, days);
            v.HasLeftStarterHarbour = true;
            tune?.Invoke(v);
            return v;
        }
        // The case from the live server: both boats left the harbour, the same player joined twice.
        var older = Boat("Anna", 40.5);
        var newer = Boat(" ANNA ", 30);
        var list = Attention(host);
        Assert(Codes(list, older.VesselId) == "vessel_duplicate+vessel_idle", "the older one is offered: " + SimpleJson.SerializeObject(list, false));
        Assert(Codes(list, newer.VesselId) == "vessel_idle", "the newer one stays");
        var row = Problem(list, older.VesselId);
        Assert((int)row["severity"] == 2 && (string)row["entity"] == "vessel" && (string)row["action"] == "quarantine" &&
            Convert.ToInt32(row["boat"]) == older.BoatIndex && Convert.ToInt32(row["other"]) == newer.BoatIndex &&
            (string)row["otherId"] == newer.VesselId.ToString("N") && (string)row["owner"] == "Anna", "the row names both ships");
        Assert(Math.Abs((double)row["days"] - 40.5) < .1 && ((string)row["place"]).Contains(" km ") && ((string)row["title"]).Length > 0, "place and days");
        Assert((int)((Row)list["counts"])["vessel_duplicate"] == 1 && (int)((Row)list["counts"])["vessel_idle"] == 1 && !(bool)list["truncated"], "totals");

        // Equal activity: the smaller number stays. Three boats of one player: two rows, both name the newest.
        db.Players[newer.OriginalOwnerPlayerId].LastSeenUtcMs = db.Players[older.OriginalOwnerPlayerId].LastSeenUtcMs;
        list = Attention(host);
        Assert(Codes(list, older.VesselId) == "vessel_idle" && Codes(list, newer.VesselId).StartsWith("vessel_duplicate"), "a tie keeps the smaller number");
        var third = Boat("anna", 1);
        list = Attention(host);
        Assert(new[] { older, newer }.All(v => Codes(list, v.VesselId).StartsWith("vessel_duplicate") &&
            Convert.ToInt32(Problem(list, v.VesselId)["other"]) == third.BoatIndex) && Codes(list, third.VesselId) == "", "three boats");
        older.StorageKind = 2;
        Assert(Codes(Attention(host), older.VesselId) == "", "a stored ship is no problem");
        older.StorageKind = 0;

        // Somebody is here, or the ship is in a shipyard.
        older.ActiveYardVisitId = Guid.NewGuid();
        Assert(Codes(Attention(host), older.VesselId) == "", "a shipyard visit");
        older.ActiveYardVisitId = Guid.Empty;
        var peer = new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = older.OriginalOwnerPlayerId, Stage = PeerJoinStage.Playing };
        host.Sessions.ById.Add(peer.SessionId, peer);
        list = Attention(host);
        Assert(Codes(list, older.VesselId) == "" && Convert.ToInt32(Problem(list, newer.VesselId)["other"]) == older.BoatIndex,
            "an online owner counts as the newest activity");
        host.Sessions.ById.Remove(peer.SessionId);
        foreach (var v in new[] { older, newer, third }) v.StorageKind = 2;

        // Players without a name are not each other's duplicates.
        var blank1 = Boat("", 1); var blank2 = Boat("  ", 1);
        list = Attention(host);
        Assert(Codes(list, blank1.VesselId) == "" && Codes(list, blank2.VesselId) == "", "empty names");
        blank2.OriginalOwnerPlayerId = blank1.OriginalOwnerPlayerId;
        Assert(((List<Row>)Attention(host)["rows"]).Count == 1, "but one player with two boats is");
        blank1.StorageKind = blank2.StorageKind = 2;

        // Idle.
        var idle = Boat("Boris", 13);
        Assert(Codes(Attention(host), idle.VesselId) == "", "13 days");
        db.Players[idle.OriginalOwnerPlayerId].LastSeenUtcMs = WorkflowNow - 14 * WorkflowDayMs - 1000;
        Assert(Codes(Attention(host), idle.VesselId) == "vessel_idle" && (int)Problem(Attention(host), idle.VesselId)["severity"] == 1, "14 days");
        cfg.StoreIdleStarterBoatAfterDays = 30;
        Assert(Codes(Attention(host), idle.VesselId) == "", "the server setting is longer");
        db.Players[idle.OriginalOwnerPlayerId].LastSeenUtcMs = WorkflowNow - 30 * WorkflowDayMs - 1000;
        Assert(Codes(Attention(host), idle.VesselId) == "vessel_idle", "30 days");
        cfg.StoreIdleStarterBoatAfterDays = 7;
        idle.IsStarterVessel = false;
        Assert(Codes(Attention(host), idle.VesselId) == "", "a bought ship is not an idle starter");
        idle.IsStarterVessel = true;
        db.Players[idle.OriginalOwnerPlayerId].LastSeenUtcMs = 0;
        Assert(Codes(Attention(host), idle.VesselId) == "", "unknown activity is not idle");
        idle.StorageKind = 2;

        // No owner: the owner and the crew are both gone.
        var lone = Boat("Vera", 1);
        db.Players.Remove(lone.OriginalOwnerPlayerId);
        Assert(Codes(Attention(host), lone.VesselId) == "", "the crew still has a member");
        db.Crews[lone.OwnerCrewId].MemberPlayerIds.Clear();
        Assert(Codes(Attention(host), lone.VesselId) == "vessel_no_owner", "nobody is left");
        lone.StorageKind = 2;

        // Water and place.
        var wet = Boat("Gleb", 1);
        wet.WaterLevel = .5f;
        Assert(Codes(Attention(host), wet.VesselId) == "vessel_flooding" && (string)Problem(Attention(host), wet.VesselId)["action"] == "drain", "flooding");
        peer.PlayerId = Guid.NewGuid(); peer.AboardBoatIndex = wet.BoatIndex;
        host.Sessions.ById.Add(peer.SessionId, peer);
        Assert(Codes(Attention(host), wet.VesselId) == "", "somebody aboard can pump");
        wet.WaterLevel = .95f;
        Assert(Codes(Attention(host), wet.VesselId) == "vessel_sunk", "a sunk ship is listed anyway");
        host.Sessions.ById.Remove(peer.SessionId);
        wet.WaterLevel = 0; wet.RealPos.y = -4.5f;
        Assert(Codes(Attention(host), wet.VesselId) == "vessel_sunk" && (string)Problem(Attention(host), wet.VesselId)["action"] == "rescue_bundle", "under water");
        wet.RealPos.y = 5000f;
        db.Items[900] = new ItemRecord { ItemId = 900, PrefabIndex = 1, VesselId = wet.VesselId, Placement = ItemPlacementKind.VesselDeck, LocalRot = Quaternion.identity };
        list = Attention(host);
        Assert(Codes(list, wet.VesselId) == "vessel_outlier" && (string)Problem(list, wet.VesselId)["action"] == "recover" &&
            Codes(list, 900) == "", "the ship is lost, not every item on it");
        wet.RealPos.x = float.NaN; wet.WaterLevel = 1;
        list = Attention(host);
        Assert(Codes(list, wet.VesselId) == "vessel_outlier+vessel_sunk" && (string)Problem(list, wet.VesselId)["place"] == "" &&
            Problem(list, wet.VesselId)["x"] == null, "no position");
        SimpleJson.SerializeObject(list, false);

        // The worst comes first, ships in the order of their numbers.
        foreach (var v in new[] { older, newer, third }) v.StorageKind = 0;
        var rows = (List<Row>)Attention(host)["rows"];
        Assert(rows.Select(r => (int)r["severity"]).SequenceEqual(rows.Select(r => (int)r["severity"]).OrderByDescending(x => x)) &&
            (string)rows[0]["id"] == wet.VesselId.ToString("N") && Convert.ToInt32(rows[1]["boat"]) < Convert.ToInt32(rows[2]["boat"]), "order");

        host.ExecuteAdminCommand("save");
        var stopped = WorldServerHost.OfflineVesselAdmin(Path.Combine(root, cfg.WorldId), cfg, new Row { ["entity"] = "attention", ["mode"] = "list" });
        Assert(((List<Row>)stopped["rows"]).Select(r => r["id"]).SequenceEqual(rows.Select(r => r["id"])), "the same list for a stopped world " +
            SimpleJson.SerializeObject(stopped, false));

        using var single = WorkflowEmptyWorld(root, "workflow-attention-single", out _, c => c.CrewMode = ServerConfig.CrewModeSingleCrew);
        WorkflowBoat(single.Database, NearSunspire(100), "Anna", 40);
        var ownerless = WorkflowBoat(single.Database, NearSunspire(100), "Anna", 40);
        ownerless.OriginalOwnerPlayerId = ownerless.OwnerCrewId = Guid.Empty;
        Assert(((List<Row>)Attention(single)["rows"]).Count == 0, "one shared crew has no owners to miss");
    }

    private static void TestWorkflowAttentionItems(string root)
    {
        using var host = WorkflowEmptyWorld(root, "workflow-attention-items", out _);
        var db = host.Database;
        var boat = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        ItemRecord Item(uint id, uint parent = 0, float y = 1)
            => db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1, ParentItemId = parent, LocalRot = Quaternion.identity,
                Placement = parent == 0 ? ItemPlacementKind.WorldShore : ItemPlacementKind.Container,
                LocalPos = parent == 0 ? NearSunspire(50) + new Vector3(0, y, 0) : Vector3.zero };

        Item(10);
        Assert(((List<Row>)Attention(host)["rows"]).Count == 0, "an ordinary item");
        Item(20, 0, 8008.7f); Item(21, 20); Item(22, 20); Item(23, 21);
        db.Items[20].OwnerPlayerId = boat.OriginalOwnerPlayerId;
        var list = Attention(host);
        var row = Problem(list, 20);
        Assert(Codes(list, 20) == "item_lost" && ((List<Row>)list["rows"]).Count == 1 && (int)row["severity"] == 3 &&
            (string)row["entity"] == "item" && (string)row["action"] == "move" && (string)row["owner"] == "Anna" &&
            ((string)row["title"]).Length > 0 && Math.Abs((double)row["y"] - 8008.7) < 1, "a lost crate once " + SimpleJson.SerializeObject(list, false));
        db.Items.Clear();

        Item(30, 999); Item(31, 30);                                      // missing parent
        Item(40).Placement = ItemPlacementKind.Tombstone; Item(41, 40);   // parent is gone
        Item(52, 51); Item(50, 52); Item(51, 50); Item(53, 51);           // cycle with one more inside
        var ghost = Item(60); ghost.Placement = ItemPlacementKind.VesselDeck; ghost.VesselId = Guid.NewGuid();
        Item(70).LocalPos.x = float.NaN;
        var deep = Item(80); deep.Placement = ItemPlacementKind.VesselDeck; deep.VesselId = boat.VesselId; deep.LocalPos.y = -5000;
        var hand = Item(90, 0, 8000); hand.Placement = ItemPlacementKind.PlayerHand; hand.HolderPlayerId = boat.OriginalOwnerPlayerId;
        Item(91, 90).LocalPos.x = float.NaN;
        Item(92, 0, 8000); db.Players[boat.OriginalOwnerPlayerId].BeltItemIds[0] = 92;
        list = Attention(host);
        Assert(string.Join(",", ((List<Row>)list["rows"]).Select(r => (string)r["id"])) == "30,41,50,60,70,80",
            "one row for each cause " + SimpleJson.SerializeObject(list, false));
        boat.StorageKind = 2;
        Assert(Codes(Attention(host), 80) == "", "not on a stored ship");
        Item(95, 0, 8000).SceneKey = "inv:101";
        Assert(Codes(Attention(host), 95) == "", "the carrier's storage has no place in the world");

        db.Items.Clear();
        for (uint i = 1001; i <= 1150; i++) Item(i, 0, 5000);
        list = Attention(host);
        Assert(((List<Row>)list["rows"]).Count == 100 && (bool)list["truncated"] && (int)((Row)list["counts"])["item_lost"] == 150, "at most 100 rows, full totals");
        list = host.RunPanelRpc(new Row { ["entity"] = "attention", ["mode"] = "list", ["limit"] = 150 });
        Assert(((List<Row>)list["rows"]).Count == 150 && !(bool)list["truncated"], "panel can fill gaps left by hidden rows");
        for (uint i = 1151; i <= 1601; i++) Item(i, 0, 5000);
        list = host.RunPanelRpc(new Row { ["entity"] = "attention", ["mode"] = "list", ["limit"] = 10000 });
        Assert(((List<Row>)list["rows"]).Count == 600 && (bool)list["truncated"], "panel overfetch stays bounded");
    }

    private static void TestWorkflowAttentionSpeed(string root)
    {
        using var host = WorkflowEmptyWorld(root, "workflow-attention-speed", out _);
        var db = host.Database;
        var boats = new List<VesselRecord>();
        for (int i = 0; i < 200; i++) boats.Add(WorkflowBoat(db, NearSunspire(100 + i * 5), "Player " + i % 150, i % 60));
        for (uint i = 1; i <= 20000; i++)
        {
            bool inside = i % 4 != 0;
            db.Items[i] = new ItemRecord { ItemId = i, PrefabIndex = 1, LocalRot = Quaternion.identity, ParentItemId = inside ? i - i % 4 + 4 : 0,
                VesselId = inside ? Guid.Empty : boats[(int)(i / 4) % 200].VesselId,
                Placement = inside ? ItemPlacementKind.Container : ItemPlacementKind.VesselDeck };
        }
        var ms = new List<double>();
        for (int i = 0; i < 25; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Attention(host);
            if (i >= 5) ms.Add(watch.Elapsed.TotalMilliseconds);
        }
        ms.Sort();
        Console.WriteLine($"  attention list, 200 ships and 20000 items: median {ms[10]:0.0} ms, worst {ms[19]:0.0} ms");
        Assert(ms[10] < 40, "the list must not hold the game thread: " + ms[10]);
    }
}
