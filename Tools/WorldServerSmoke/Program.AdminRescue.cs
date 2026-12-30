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
}
