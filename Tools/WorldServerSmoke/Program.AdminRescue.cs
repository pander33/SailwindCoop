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
    private static Row RescueRequest(Guid id, string action, Row target = null, string entity = "vessel")
        => new Row { ["entity"] = entity, ["mode"] = "preview", ["id"] = id.ToString("N"),
            ["action"] = action, ["target"] = target ?? new Row() };

    private static Row RescueApply(WorldServerHost host, Row request, Row preview)
    {
        Assert(preview.ContainsKey("fingerprint") && !((string[])preview["blocked"]).Any(),
            "Ready rescue preview " + SimpleJson.SerializeObject(preview, false));
        var apply = new Row(request) { ["mode"] = "apply", ["fingerprint"] = preview["fingerprint"],
            ["operationId"] = Guid.NewGuid().ToString("N") };
        var result = host.RunPanelRpc(apply);
        Assert(SimpleJson.GetBool(result, "applied", false), "Rescue apply " + SimpleJson.SerializeObject(result, false));
        return apply;
    }

    private static void TestRescueBoats(string root)
    {
        var cfg = new ServerConfig { WorldId = "rescue-boats", Port = 0 };
        var world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        var host = new WorldServerHost(world, wire, cfg);
        var db = host.Database;
        var v = db.AddStarterVessel(40, new Vector3(7079, -32.57f, 38113));
        try
        {
            var ports = (List<Row>)host.RunPanelRpc(new Row { ["mode"] = "list", ["entity"] = "vessel" })["ports"];
            Assert(ports.Count == 31 && ports.Count(p => (bool)p["hasAnchorage"]) == 21 &&
                ports.All(p => (bool)p["hasPier"]) && host.Ports.HasAnySurveyedAnchorage(16) &&
                !host.Ports.HasAnySurveyedAnchorage(21), "All surveyed ports, including Chronos");
            var dock = host.Ports.GetAllBerthsForPort(16)[0];
            var req = RescueRequest(v.VesselId, "recover", new Row { ["placement"] = "pier", ["portId"] = 16 });
            var preview = host.RunPanelRpc(req);
            Assert((string)preview["resolvedPlacement"] == "pier", "Sunspire pier");
            RescueApply(host, req, preview);
            Assert(v.RealPos == dock.Pos && Math.Abs(Quaternion.Dot(v.Rot, dock.Rot)) > .999f &&
                (int)host.RunPanelRpc(req)["berthIndex"] == 0, "pier rotation and self exclusion");
            foreach (var b in host.Ports.GetAllBerthsForPort(16))
                db.AddStarterVessel(10, b.Pos + Vector3.right * 9);
            v.PrefabIndex = 50;
            var medium = host.RunPanelRpc(req);
            Assert((string)medium["resolvedPlacement"] == "anchorage" && (string)medium["fallbackReason"] == "pier_occupied",
                "Brig extended clearance");
            v.PrefabIndex = 30;
            Assert((string)host.RunPanelRpc(req)["fallbackReason"] == "pier_too_small", "Ganja clearance");
            v.PrefabIndex = 40;
            req["port"] = 21;
            Assert((string)host.RunPanelRpc(req)["resolvedPlacement"] == "pier", "Chronos pier");
            req["target"] = new Row();
            Assert(((string[])host.RunPanelRpc(req)["blocked"]).Contains("port_no_anchorage"), "Chronos anchorage absent");

            var peer = new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = Guid.NewGuid(), Stage = PeerJoinStage.Playing };
            peer.Routing.NetId = peer.NetId;
            host.Sessions.ById.Add(peer.SessionId, peer);
            host.Sessions.ByNetId.Add(peer.NetId, peer);
            v.RealPos = new Vector3(7079, -32.57f, 38113);
            v.Rot = new Quaternion(.7071068f, 0, .7071068f, 0);
            v.WaterLevel = 1;
            v.HullDamage = .7f;
            v.LinearVel = Vector3.up;
            v.RopeLengths = new[] { .1f };
            req = RescueRequest(v.VesselId, "refloat");
            preview = host.RunPanelRpc(req);
            Assert((bool)preview["sailsWarning"], "sail warning");
            RescueApply(host, req, preview);
            Assert(v.RealPos.y == -.6f && v.WaterLevel == 0 && v.HullDamage == 0 && v.LinearVel == Vector3.zero &&
                (v.Rot * Vector3.up - Vector3.up).sqrMagnitude < .0001f &&
                (v.Rot * Vector3.forward - Vector3.right).sqrMagnitude < .0001f, "level inverted hull and retain yaw");
            Assert((WorldServerHost.ExtractLevelYaw(new Quaternion(.5f,.5f,-.5f,.5f)) * Vector3.forward -
                Vector3.right).sqrMagnitude < .0001f, "vertical forward uses right axis");
            var other = db.Vessels.Values.First(b => b != v);
            req = RescueRequest(v.VesselId, "teleport", new Row { ["x"] = other.RealPos.x, ["z"] = other.RealPos.z });
            var conflict = host.RunPanelRpc(req);
            Assert(((string[])conflict["blocked"]).Contains("occupied") && (double)conflict["conflictDistanceMeters"] == 0,
                "teleport collision");
            req["target"] = new Row { ["x"] = 240000, ["z"] = 100, ["yawDeg"] = 180 };
            RescueApply(host, req, host.RunPanelRpc(req));
            Assert(wire.Sent.Count(p => p.Msg is VesselLifecycleStateMsg m && m.VesselId == v.VesselId &&
                m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.Manifest != null) == 2 &&
                v.SuppressPoseUpdatesUntilLogicMs > 0, "refloat and teleport notify live observers");
            host.Economy.CommitAdminVessel(other, "repair", Guid.NewGuid().ToString("N"),
                Convert.ToBase64String(new byte[32]), "", default, default, 123);
        }
        finally { host.SimulateCrashDispose(); }
        using var replay = new WorldServerHost(world, new NullTransport(), cfg);
        var saved = replay.Database.Vessels[v.VesselId];
        Assert(replay.ReplayedWalRecords >= 2 && saved.RealPos.x == 240000 &&
            (saved.Rot * Vector3.forward + Vector3.forward).sqrMagnitude < .0001f &&
            saved.Generation == v.Generation && saved.AdminOperation == v.AdminOperation, "legacy + V2 journal replay");
    }

    private static void TestRescueItems(string root)
    {
        foreach (int prefab in new[] { 10, 20, 30, 40, 50, 70, 80, 90 })
        {
            Assert(WorldPortCatalog.TryGetVanillaDeckStandPose(prefab, out var stand) &&
                WorldPortCatalog.ConvertHullLocalToBodyLocal(prefab, stand, Quaternion.identity, out var body, out _) &&
                WorldServerHost.IsReasonablePos(body) && body.y >= 1.8f, "standing frame " + prefab);
        }
        var cfg = new ServerConfig { WorldId = "rescue-items", Port = 0 };
        var world = Path.Combine(root, cfg.WorldId);
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        var db = host.Database;
        var v = db.AddStarterVessel(40, new Vector3(7079, 0, 38113));
        var player = db.GetOrCreatePlayer(Guid.NewGuid(), "Survivor", "");
        v.OriginalOwnerPlayerId = player.PlayerId;
        var deckRequest = RescueRequest(player.PlayerId, "evacuate", new Row { ["vesselId"] = v.VesselId.ToString("N") }, "player");
        try
        {
            for (uint id = 1; id <= 17; id++)
                db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1,
                    LocalPos = v.RealPos + new Vector3(id, id > 9 ? -33 : 0, 0),
                    Placement = id <= 13 ? ItemPlacementKind.WorldShore : ItemPlacementKind.Container,
                    ParentItemId = id <= 13 ? 0u : 1u };
            var filter = new Row { ["mode"] = "list", ["entity"] = "item", ["nearVesselId"] = v.VesselId.ToString("N") };
            var rows = (List<Row>)host.RunPanelRpc(filter)["rows"];
            Assert(rows.Count == 17 && (int)rows[0]["childCount"] == 4 &&
                rows.Select(r => (double)r["distanceMeters"]).SequenceEqual(rows.Select(r => (double)r["distanceMeters"]).OrderBy(d => d)),
                "all shore items with resolved container positions, sorted by distance");
            filter["underwaterOnly"] = true;
            rows = (List<Row>)host.RunPanelRpc(filter)["rows"];
            Assert(rows.Count == 4 && rows.All(r => (bool)r["underwater"] && (float)r["y"] == -33), "four sunken roots");
            filter.Remove("nearVesselId");
            filter["nearX"] = v.RealPos.x;
            filter["nearZ"] = v.RealPos.z;
            filter["radiusMeters"] = 10;
            Assert((int)host.RunPanelRpc(filter)["total"] == 1, "inclusive coordinate radius");

            var ids = Enumerable.Range(100, 15).Select(n => (uint)n).ToArray();
            foreach (uint id in ids)
                db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1, Placement = ItemPlacementKind.WorldShore };
            foreach (string kind in new[] { "port_pier", "vessel_deck" })
            {
                var batch = new Row { ["entity"] = "batch", ["action"] = "move", ["mode"] = "preview",
                    ["ids"] = ids.Select(n => (object)n.ToString()).ToList(), ["confirm"] = "CONFIRM",
                    ["target"] = new Row { ["entity"] = "item", ["kind"] = kind, ["portId"] = 21,
                        ["vesselId"] = v.VesselId.ToString("N") } };
                var preview = host.RunPanelRpc(batch);
                Assert((int)preview["readyCount"] == 15, "batch ready " + kind);
                // The live batch budget can defer a tail, especially on cold JIT or slow disks.
                while (true)
                {
                    var result = host.RunPanelRpc(new Row(batch) { ["mode"] = "apply",
                        ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = preview["fingerprint"] });
                    Assert(SimpleJson.GetBool(result, "applied", false), "batch progress " + kind);
                    var deferred = ((List<Row>)result["results"]).Where(r => (string)r["status"] == "deferred")
                        .Select(r => r["id"]).ToList();
                    if (deferred.Count == 0) break;
                    batch["ids"] = deferred;
                    preview = host.RunPanelRpc(batch);
                }
                foreach (uint id in ids)
                {
                    var item = db.Items[id];
                    if (kind == "vessel_deck")
                        Assert(item.VesselId == v.VesselId && WorldPortCatalog.ConvertBodyLocalToHullLocal(40,
                            item.LocalPos, item.LocalRot, out var local, out _) && Math.Abs(local.x) < 1.51f &&
                            Math.Abs(local.z) < .76f && Math.Abs(local.y - .5f) < .01f, "Cog deck in body frame");
                    else Assert((item.LocalPos - host.Ports.GetAllBerthsForPort(21)[0].ToBerth().PlayerDockPos).sqrMagnitude < 10,
                        "Chronos cargo uses dock");
                    foreach (uint prev in ids.Where(x => x < id))
                    {
                        Vector3 d = item.LocalPos - db.Items[prev].LocalPos;
                        Assert(d.x * d.x + d.z * d.z >= .55f * .55f, kind + " separation");
                    }
                }
            }
            v.PrefabIndex = 999;
            Assert(((string[])host.RunPanelRpc(deckRequest)["blocked"]).Contains("unsupported_deck_frame"), "unknown deck");
            v.PrefabIndex = 40;
            v.WaterLevel = .99f;
            Assert(((string[])host.RunPanelRpc(deckRequest)["blocked"]).Contains("vessel_sunk"), "flooded deck");
            v.WaterLevel = 0;
            host.Sessions.ById.Add(1, new WorldClientSession { SessionId = 1, PlayerId = player.PlayerId });
            Assert(((string[])host.RunPanelRpc(deckRequest)["blocked"]).Contains("online"), "online evacuation denied");
            host.Sessions.ById.Remove(1);
            player.IsSleeping = true;
            RescueApply(host, deckRequest, host.RunPanelRpc(deckRequest));
            Assert(!player.IsSleeping && player.SupportPos.y == 1.8f, "awake in hull frame");
        }
        finally { host.SimulateCrashDispose(); }
        using var replay = new WorldServerHost(world, new NullTransport(), cfg);
        var p = replay.Database.Players[player.PlayerId];
        Assert(replay.ReplayedWalRecords > 0 && p.SupportVesselId == v.VesselId && p.SupportBoatIndex == v.BoatIndex &&
            p.SupportKind == SupportAnchorKind.Vessel && p.SupportPos == player.SupportPos, "deck evacuation replay");
    }
}
