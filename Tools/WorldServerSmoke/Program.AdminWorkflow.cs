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
}
