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
            v.OriginalOwnerPlayerId = Guid.Empty;
            Assert(Blocks(host.RunPanelRpc(RescueRequest(boat, "access", new Row { ["restricted"] = false }))).Contains("no_owner"), "nobody to restrict to");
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
}
