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
        Guid otherId = Guid.Empty;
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
                v.NeedsInitialDockMooring && !v.AnchorSet && v.AnchorLength == 0f &&
                (int)host.RunPanelRpc(req)["berthIndex"] == 0, "pier rotation, mooring flags and self exclusion");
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
            otherId = other.VesselId;
            req = RescueRequest(v.VesselId, "teleport", new Row { ["x"] = other.RealPos.x, ["z"] = other.RealPos.z });
            var conflict = host.RunPanelRpc(req);
            Assert(((string[])conflict["blocked"]).Contains("occupied") && (double)conflict["conflictDistanceMeters"] == 0,
                "teleport collision");
            req["target"] = new Row { ["x"] = 240000, ["z"] = 100, ["yawDeg"] = 180 };
            RescueApply(host, req, host.RunPanelRpc(req));
            Assert(!v.NeedsInitialDockMooring && v.AnchorSet &&
                wire.Sent.Count(p => p.Msg is VesselLifecycleStateMsg m && m.VesselId == v.VesselId &&
                    m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && !m.UsedPierBerth && m.Manifest != null) == 2 &&
                v.SuppressPoseUpdatesUntilLogicMs > 0, "refloat and teleport notify live observers with UsedPierBerth=false");

            var otherPierReq = RescueRequest(other.VesselId, "recover", new Row { ["placement"] = "pier", ["portId"] = 21 });
            var otherPierPrev = host.RunPanelRpc(otherPierReq);
            Assert((string)otherPierPrev["resolvedPlacement"] == "pier", "other Chronos pier preview");
            RescueApply(host, otherPierReq, otherPierPrev);
            Assert(other.NeedsInitialDockMooring && !other.AnchorSet && other.AnchorLength == 0f &&
                wire.Sent.Any(p => p.Msg is VesselLifecycleStateMsg m && m.VesselId == other.VesselId &&
                    m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.UsedPierBerth &&
                    m.DestinationPortIndex == 21 && m.Manifest != null && m.Manifest.NeedsInitialDockMooring &&
                    m.Manifest.Anchor != null && !m.Manifest.Anchor.Set),
                "admin pier recover notifies live observers with UsedPierBerth=true and anchor stowed");

            // Admin restore with placement="pier" also clears anchor and sets NeedsInitialDockMooring.
            other.StorageKind = 1;
            var restorePierReq = RescueRequest(other.VesselId, "restore", new Row { ["placement"] = "pier", ["portId"] = 21 });
            var restorePierPrev = host.RunPanelRpc(restorePierReq);
            Assert((string)restorePierPrev["resolvedPlacement"] == "pier", "other Chronos pier restore preview");
            RescueApply(host, restorePierReq, restorePierPrev);
            Assert(!other.IsStored && other.NeedsInitialDockMooring && !other.AnchorSet && other.AnchorLength == 0f,
                "admin pier restore clears storage, stows anchor, and sets NeedsInitialDockMooring");

            host.Economy.CommitAdminVessel(other, "repair", Guid.NewGuid().ToString("N"),
                Convert.ToBase64String(new byte[32]), "", default, default, 123);
        }
        finally { host.SimulateCrashDispose(); }
        using var replay = new WorldServerHost(world, new NullTransport(), cfg);
        var saved = replay.Database.Vessels[v.VesselId];
        var savedPier = replay.Database.Vessels[otherId];
        Assert(replay.ReplayedWalRecords >= 2 && saved.RealPos.x == 240000 && !saved.NeedsInitialDockMooring && saved.AnchorSet &&
            savedPier.NeedsInitialDockMooring && !savedPier.AnchorSet && savedPier.AnchorLength == 0f &&
            (saved.Rot * Vector3.forward + Vector3.forward).sqrMagnitude < .0001f &&
            saved.Generation == v.Generation && saved.AdminOperation == v.AdminOperation, "legacy + V2 journal replay preserves pier and anchorage flags");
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

    private static void TestRescueAlerts(string root)
    {
        var logs = new List<string>();
        var monitor = new VesselIncidentMonitor(logs.Add);
        var v = new VesselRecord { BoatIndex = 40, VesselId = Guid.NewGuid(), PrefabIndex = 40,
            RealPos = new Vector3(7079, -5, 38113), Rot = new Quaternion(0,0,1,0), WaterLevel = .95f };
        monitor.Observe(v, 0);
        monitor.Observe(v, 1999);
        Assert(logs.Count == 3, "tilt must persist");
        monitor.Observe(v, 2000, true);
        Assert(logs.Count == 5 && new[] { "Flooding50", "FloodingCritical", "Submerged", "Capsized", "ParkedFlooded" }
            .All(name => logs.Count(s => s.Contains("event=" + name)) == 1), "one alert per threshold");
        v.RealPos.y = -2; v.WaterLevel = .2f;
        monitor.Observe(v, 2500);
        v.RealPos.y = -5; v.WaterLevel = 1;
        monitor.Observe(v, 2600);
        monitor.Observe(v, 4700);
        Assert(logs.Count == 5, "hysteresis suppresses chatter");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) monitor.Observe(v, 5000 + i);
        Assert(GC.GetAllocatedBytesForCurrentThread() == before, "no steady state allocation");
        for (int i = 0; i < 20; i++)
        {
            v.RealPos.y = 0; v.WaterLevel = 0; v.Rot = Quaternion.identity;
            monitor.Observe(v, 7000 + i * 3000);
            v.RealPos.y = -5; v.WaterLevel = 1; v.Rot = new Quaternion(0,0,1,0);
            monitor.Observe(v, 7100 + i * 3000);
            monitor.Observe(v, 9100 + i * 3000);
        }
        Assert(logs.Count == 85 && monitor.Recent().Count == 50 && monitor.Recent(41).Count == 0, "bounded alert ring");

        var waveLogs = new List<string>();
        var waveMonitor = new VesselIncidentMonitor(waveLogs.Add);
        var drySailing = new VesselRecord { BoatIndex = 42, VesselId = Guid.NewGuid(), PrefabIndex = 40,
            RealPos = new Vector3(40000, -6.5f, -50000), Rot = Quaternion.identity, WaterLevel = .11f };
        waveMonitor.Observe(drySailing, 0);
        waveMonitor.Observe(drySailing, 1000, true);
        Assert(waveLogs.Count == 0, "dry vessel in storm wave trough must not alert");
        drySailing.RealPos.y = -13f;
        waveMonitor.Observe(drySailing, 2000);
        Assert(waveLogs.Count == 1 && waveLogs[0].Contains("event=Submerged"), "deeply submerged dry vessel alerts");

        using var host = new WorldServerHost(Path.Combine(root, "rescue-alerts"), new NullTransport(), new ServerConfig { Port = 0 });
        var db = host.Database;
        db.Vessels[v.VesselId] = v;
        db.VesselByBoatIndex[40] = v.VesselId;
        host.Incidents.Observe(v, 0);
        var climate = new ClimateStateMsg { Day = db.GameDay, Cells = new[]
        {
            new ClimateCellState { Origin = new Vector2(39.23f, .79f), Velocity = new Vector2(1,0),
                SpawnDay = db.GameDay - 1, LifespanDays = 2, Intensity = -2, Radius = .1f, MoistureDelta = 3 },
            new ClimateCellState { SpawnDay = db.GameDay - 4, LifespanDays = 2, Intensity = -9, Radius = 50 }
        } };
        var writer = new LiteNetLib.Utils.NetDataWriter();
        climate.Serialize(writer);
        using var bytes = new MemoryStream();
        using var bw = new BinaryWriter(bytes);
        bw.Write(0x534D4331); bw.Write(writer.Length); bw.Write(writer.CopyData());
        db.Sidecars["compat:climate"] = bytes.ToArray();
        var detail = (Row)host.RunPanelRpc(new Row { ["entity"] = "vessel", ["mode"] = "detail",
            ["id"] = v.VesselId.ToString("N") })["vessel"];
        var storm = (Row)detail["climateStorm"];
        Assert((double)storm["nearestDistanceDeg"] < .01 && (float)storm["minIntensity"] == -2 &&
            (double)detail["tiltDeg"] > 179 && ((List<object>)detail["recentAlerts"]).Count == 3, "active storm, tilt and alerts");
        var status = host.BuildPanelStatusObject("running", 7777, 0, "test");
        Assert((string)status["worldEpoch"] == db.WorldEpoch.ToString() &&
            ((List<object>)status["recentVesselAlerts"]).Count == 3, "status alerts and stable epoch");
    }

    private static void TestRescueHistory(string root)
    {
        Assert(!new ServerConfig().ToJson().Contains("CheckpointRetainTenMinSlots") &&
            ServerConfig.FromJson("{\"CheckpointRetainTenMinSlots\":18}").CheckpointRetainTenMinSlots == 12 &&
            ServerConfig.FromJson("{\"CheckpointRetainTenMinSlots\":-2}").CheckpointRetainTenMinSlots == 0, "history config");
        string dir = Path.Combine(root, "rescue-retention");
        using var cp = new CheckpointWriter(dir);
        cp.AcquireWorldLock();
        var world = WorldDatabase.CreateStarterWorld("rescue-retention");
        for (int i = 1; i <= 70; i++)
        {
            world.LastOperationId = (ulong)i;
            var manifest = cp.WriteCheckpoint(world, new List<OperationReceiptRecord>());
            Assert(manifest.CreatedUtcMs > 0, "new generation timestamp");
            string file = Path.Combine(dir, "generations", i.ToString("D6"), "manifest.json");
            long stamp = 1_800_000_000_000L + (i - 1) * 60_000L;
            manifest.CreatedUtcMs = i == 20 ? 0 : stamp;
            File.WriteAllText(file, manifest.ToJson());
            if (i == 20)
            {
                Assert(!manifest.ToJson().Contains("CreatedUtcMs"), "legacy manifest shape");
                File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeMilliseconds(stamp).UtcDateTime);
            }
        }
        int pruned = cp.PruneOldGenerations(10, out var min, 6);
        var ids = Directory.GetDirectories(Path.Combine(dir, "generations")).Select(p => int.Parse(Path.GetFileName(p))).OrderBy(x => x);
        Assert(pruned == 54 && min == 10 && ids.SequenceEqual(new[] { 10,20,30,40,50,60 }.Concat(Enumerable.Range(61,10))),
            "last ten plus six completed buckets including legacy mtime, pruned=" + pruned + ", min=" + min);
        Assert(cp.PruneOldGenerations(10, out _) == 6, "two-argument retention disables thinning");
    }

    private static void TestRescueBundle(string root)
    {
        TestRescueBundle(root, interrupted: false);
        TestRescueBundle(root, interrupted: true);
    }

    private static void TestRescueBundle(string root, bool interrupted)
    {
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), Port = 0 };
        var world = Path.Combine(root, cfg.WorldId);
        var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true);
        var db = host.Database;
        var v = db.AddStarterVessel(40, new Vector3(7079, -32.57f, 38113));
        v.WaterLevel = 1;
        v.HullDamage = .7f;
        var player = db.GetOrCreatePlayer(Guid.NewGuid(), "Survivor", "");
        player.SupportPos = v.RealPos + Vector3.right * 190;
        player.SupportKind = SupportAnchorKind.Shore;
        v.OriginalOwnerPlayerId = player.PlayerId;
        for (uint id = 100; id < 105; id++)
            db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1,
                LocalPos = v.RealPos + Vector3.right * (id - 98), Placement = ItemPlacementKind.WorldShore };
        db.Items[106] = new ItemRecord { ItemId = 106, PrefabIndex = 1,
            Placement = ItemPlacementKind.Container, ParentItemId = 100 };
        var target = new Row { ["mode"] = "refloat", ["repair"] = true, ["includeOfflineCrew"] = true,
            ["crewDestination"] = "deck", ["includeNearbyItems"] = true, ["itemDestination"] = "deck" };
        if (interrupted)
        {
            target["mode"] = "port";
            target["portId"] = 21;
            target["placement"] = "pier";
            v.AnchorSet = v.AnchorHeld = true;
            v.AnchorLength = .7f;
        }
        var req = RescueRequest(v.VesselId, "rescue_bundle", target);
        Row apply;
        try
        {
            // WriteAdminBaseline publishes both current and previous pointers from one snapshot.
            long baseline = host.Checkpoints.CurrentGeneration;
            var preview = host.RunPanelRpc(req);
            Assert(((List<Row>)preview["players"]).Count == 1 && ((List<Row>)preview["items"]).Count == 5 &&
                ((List<string>)preview["itemIds"]).Count == 5 && !(bool)preview["truncatedItems"], "root and crew selection");
            target["itemIds"] = preview["itemIds"];
            db.Items[101].LifecycleRevision++;
            var stale = host.RunPanelRpc(new Row(req) { ["mode"] = "apply", ["fingerprint"] = preview["fingerprint"],
                ["operationId"] = Guid.NewGuid().ToString("N") });
            Assert(SimpleJson.GetString(stale, "error", "") == "conflict" && host.Checkpoints.CurrentGeneration == baseline &&
                v.WaterLevel == 1, "stale cargo blocks before baseline");
            db.Items[101].LifecycleRevision--;
            apply = new Row(req) { ["mode"] = "apply", ["fingerprint"] = preview["fingerprint"], ["operationId"] = Guid.NewGuid().ToString("N") };
            ulong before = db.LastOperationId;
            if (interrupted)
            {
                host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination after rescue WAL flush");
                bool failed = false;
                try { host.RunPanelRpc(apply); } catch (IOException) { failed = true; }
                Assert(failed && host.RequiresStorageRecovery && v.WaterLevel == 1 && db.Items[106].VesselId == Guid.Empty &&
                    player.SupportVesselId == Guid.Empty && EconomyEngine.FindAdminReceipt(db, (string)apply["operationId"]) == null,
                    "no partial world before reducer");
            }
            else
            {
                Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false), "bundle applied");
                Assert(db.LastOperationId == before + 1, "one durable rescue transaction");
                Assert(host.Checkpoints.CurrentGeneration == baseline + 2 && v.HullDamage == 0 && v.WaterLevel == 0 &&
                    v.RealPos.y == -.6f && player.SupportVesselId == v.VesselId && player.SupportPos.y == 1.8f &&
                    db.Items[106].ParentItemId == 100 && db.Items[106].VesselId == v.VesselId &&
                    db.Items.Values.Where(i => i.ItemId >= 100 && i.ItemId < 105).Select(i => i.LocalPos).Distinct().Count() == 5,
                    "one admin baseline, rescued crew, preserved container and distinct cargo slots");
                ulong cut = db.LastOperationId;
                Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "idempotent", false) && db.LastOperationId == cut &&
                    host.Checkpoints.CurrentGeneration == baseline + 2, "repeat apply is a no-op");
            }
        }
        finally { host.SimulateCrashDispose(); }
        if (interrupted && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SAILWIND_RESCUE_BASELINE_DLL")))
        {
            // Run the previous released reducer on this test-only world, not a real save.
            string previous = Environment.GetEnvironmentVariable("SAILWIND_RESCUE_BASELINE_DLL");
            string config = Path.Combine(root, "rescue-baseline.config.json");
            cfg.Save(config);
            var before = M4FileSnapshot(world);
            int exit = RunOldServer(previous, out string output, new[] { "--config", config }.Concat(SmokeBoot(world)).ToArray());
            string changed = ChangedFiles(world, before);
            Assert(exit != 0 && output.Contains("unsupported facts format") && changed == "", "old reader refuses the compound facts without writes: " + output + " changed " + changed);
            Console.WriteLine("  exact pre-rescue baseline refused unsupported WAL, exit=" + exit + ", changed files=0");
        }
        using var replay = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true);
        var recovered = replay.Database.Vessels[v.VesselId];
        var dock = replay.Ports.GetAllBerthsForPort(21)[0];
        Assert(interrupted
            ? recovered.RealPos == dock.Pos && Math.Abs(Quaternion.Dot(recovered.Rot, dock.Rot)) > .999f &&
              recovered.NeedsInitialDockMooring && !recovered.AnchorSet && !recovered.AnchorHeld && recovered.AnchorLength == 0f
            : recovered.AnchorSet && !recovered.NeedsInitialDockMooring,
            "bundle replay preserves the resolved pier or refloat anchor state");
        Assert(replay.ReplayedWalRecords == 1 && replay.Database.Items[106].VesselId == v.VesselId &&
            replay.Database.Items[106].ParentItemId == 100 && replay.Database.Vessels[v.VesselId].WaterLevel == 0 &&
            replay.Database.Players[player.PlayerId].SupportVesselId == v.VesselId &&
            EconomyEngine.FindAdminReceipt(replay.Database, (string)apply["operationId"]) == (string)apply["fingerprint"] &&
            SimpleJson.GetBool(replay.RunPanelRpc(apply), "idempotent", false), "one complete rescue replays, even after flush-before-apply");
    }

    // The pre-bundle writer serialized hull/player/cargo and its final receipt separately.
    // These are its unchanged entry points. Do not infer completion of a legacy partial rescue.
    private static void TestLegacyRescueReplay(string root)
    {
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), Port = 0 };
        string world = Path.Combine(root, cfg.WorldId);
        var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true);
        var ship = host.Database.AddStarterVessel(40, NearSunspire(20));
        var player = AddShorePlayer(host, "Survivor", ship.RealPos);
        ship.OriginalOwnerPlayerId = player.PlayerId;
        ship.WaterLevel = .8f;
        const uint crate = 700, child = 701;
        host.Database.Items[crate] = new ItemRecord { ItemId = crate, PrefabIndex = 1, Placement = ItemPlacementKind.WorldShore, LocalPos = ship.RealPos };
        host.Database.Items[child] = new ItemRecord { ItemId = child, PrefabIndex = 1, Placement = ItemPlacementKind.Container, ParentItemId = crate };
        string operation = NewOp(), fingerprint = "legacy-rescue";
        var apply = RescueRequest(ship.VesselId, "rescue_bundle", new Row { ["mode"] = "refloat" });
        apply["mode"] = "apply"; apply["operationId"] = operation; apply["fingerprint"] = fingerprint;
        try
        {
            Assert(host.Checkpoints.WriteAdminBaseline(host.Database.CloneSnapshot(), host.Receipts.Snapshot()) != null, "legacy baseline");
            host.Economy.CommitAdminVesselV2(ship, "refloat", NewOp(), "hull", "", ship.RealPos, ship.Rot, AdminVesselV2Flags.Drain, WorkflowNow);
            host.Economy.CommitAdminPlayerEvacuateToVessel(NewOp(), "crew", WorkflowNow, player.PlayerId, ship.VesselId, ship.BoatIndex,
                Vector3.up, Quaternion.identity);
            host.Economy.CommitAdminItemMove(NewOp(), "cargo", WorkflowNow, crate, ItemPlacementKind.VesselDeck, ship.VesselId, 0,
                "", Vector3.right, Quaternion.identity, true, new uint[] { crate, child });
            host.Economy.CommitAdminReceiptOnly(operation, fingerprint, WorkflowNow);
        }
        finally { host.SimulateCrashDispose(); }

        using var replay = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true);
        Assert(replay.ReplayedWalRecords == 4 && replay.Database.Vessels[ship.VesselId].WaterLevel == 0 &&
            replay.Database.Players[player.PlayerId].SupportVesselId == ship.VesselId && replay.Database.Items[child].ParentItemId == crate &&
            replay.Database.Items[child].VesselId == ship.VesselId && EconomyEngine.FindAdminReceipt(replay.Database, operation) == fingerprint,
            "legacy hull, player, item and summary frames still replay");
        ulong cut = replay.Database.LastOperationId;
        Assert(SimpleJson.GetBool(replay.RunPanelRpc(apply), "idempotent", false) && replay.Database.LastOperationId == cut,
            "legacy summary still deduplicates a retried rescue");
    }

    private static void TestRescuePierBundle(string root)
    {
        var cfg = new ServerConfig { WorldId = "rescue-pier-bundle", Port = 0 };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var peer = new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = Guid.NewGuid(), Stage = PeerJoinStage.Playing };
        peer.Routing.NetId = peer.NetId;
        host.Sessions.ById.Add(peer.SessionId, peer);
        host.Sessions.ByNetId.Add(peer.NetId, peer);
        var db = host.Database;
        var v = db.AddStarterVessel(40, new Vector3(7079, -32, 38113));
        v.WaterLevel = 1;
        var player = db.GetOrCreatePlayer(Guid.NewGuid(), "Captain", "");
        player.SupportKind = SupportAnchorKind.Vessel;
        player.SupportVesselId = v.VesselId;
        player.SupportBoatIndex = v.BoatIndex;
        player.SupportPos = new Vector3(1, 2, 1);
        v.OwnerCrewId = player.CrewId;
        v.OriginalOwnerPlayerId = player.PlayerId;
        for (uint id = 100; id < 151; id++)
            db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1,
                LocalPos = v.RealPos + Vector3.right * (id - 100), Placement = ItemPlacementKind.WorldShore };
        var target = new Row { ["mode"] = "port", ["portId"] = 21, ["placement"] = "pier",
            ["includeOfflineCrew"] = true, ["crewDestination"] = "pier",
            ["includeNearbyItems"] = true, ["itemDestination"] = "pier" };
        var request = RescueRequest(v.VesselId, "rescue_bundle", target);
        Row Json(Row row) => SimpleJson.ParseObject(SimpleJson.SerializeObject(row, false));
        var all = host.RunPanelRpc(Json(request));
        Assert((bool)all["truncatedItems"] && ((List<string>)all["itemIds"]).Count == 50 &&
            ((string[])all["blocked"]).Contains("pier_full"), "50 root cap and 40 pier slots");
        target["itemIds"] = new[] { "102", "103", "104" };
        var preview = host.RunPanelRpc(Json(request));
        Assert(((List<Row>)preview["items"]).Count == 3 && ((List<Row>)preview["players"]).Count == 1, "explicit cargo");
        RescueApply(host, Json(request), preview);
        var dock = host.Ports.GetAllBerthsForPort(21)[0].ToBerth();
        Assert(v.NeedsInitialDockMooring && !v.AnchorSet && wire.Sent.Any(p => p.Msg is VesselLifecycleStateMsg m &&
            m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.VesselId == v.VesselId &&
            m.UsedPierBerth && m.DestinationPortIndex == 21 && m.Manifest.NeedsInitialDockMooring && !m.Manifest.Anchor.Set),
            "bundle publishes the resolved pier and port with anchor stowed");
        Assert(v.RealPos == dock.BoatPos && player.SupportKind == SupportAnchorKind.Shore && player.LastVisitedPort == 21 &&
            (player.SupportPos - dock.PlayerDockPos).sqrMagnitude <= 1 &&
            db.Items[100].LocalPos.y == -32 && (db.Items[102].LocalPos - dock.PlayerDockPos).sqrMagnitude <= 1,
            "only selected cargo and the captain follow to Chronos");
        v.PrefabIndex = 30;
        var fallback = RescueRequest(v.VesselId, "rescue_bundle", new Row { ["mode"] = "port", ["portId"] = 16, ["placement"] = "pier" });
        RescueApply(host, fallback, host.RunPanelRpc(fallback));
        Assert(!v.NeedsInitialDockMooring && v.AnchorSet && wire.Sent.Any(p => p.Msg is VesselLifecycleStateMsg m &&
            m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.VesselId == v.VesselId &&
            !m.UsedPierBerth && m.DestinationPortIndex == 16 && !m.Manifest.NeedsInitialDockMooring && m.Manifest.Anchor.Set),
            "bundle publishes anchorage fallback when the requested pier is too small");
        v.IsStored = true;
        var restore = RescueRequest(v.VesselId, "restore", new Row { ["portId"] = 21, ["placement"] = "pier" });
        Assert(((string[])host.RunPanelRpc(restore)["blocked"]).Contains("no_free_berth"), "large hull at pier-only port");
        v.PrefabIndex = 40;
        host.Sessions.ById.Remove(peer.SessionId);
        host.Sessions.ByNetId.Remove(peer.NetId);
        v.StorageNote = "held";
        v.StoredAtUtcMs = 123;
        v.IsStarterVessel = true;
        v.WaterLevel = 1;
        var anchorage = RescueRequest(v.VesselId, "restore", new Row { ["portId"] = 16 });
        Assert(VesselSpawnService.TryFindSurveyedAnchoragePose(db, 16, 18f, out var anchoragePos, out var anchorageRot,
            excludeVesselId: v.VesselId, portCatalog: host.Ports), "Sunspire anchorage");
        RescueApply(host, anchorage, host.RunPanelRpc(anchorage));
        Assert(!v.IsStored && v.StoredAtUtcMs == 0 && v.StorageNote == "" && v.LastManualRestoreUtcMs > 0 &&
            v.RealPos == anchoragePos && Math.Abs(Quaternion.Dot(v.Rot, anchorageRot)) > .999f && v.WaterLevel == 0,
            "restore clears storage and applies the surveyed anchorage rotation");
        var point = RescueRequest(v.VesselId, "rescue_bundle", new Row { ["mode"] = "point",
            ["x"] = 250000, ["z"] = 300000, ["drain"] = false, ["repair"] = false });
        v.WaterLevel = .33f;
        v.HullDamage = .5f;
        RescueApply(host, point, host.RunPanelRpc(point));
        Assert(v.RealPos.x == 250000 && v.RealPos.z == 300000 && v.WaterLevel == .33f && v.HullDamage == .5f,
            "map point bundle respects optional maintenance");
        var slots = new List<Vector3>();
        for (int i = 0; i < 6; i++)
        {
            Assert(AdminItemPlacementLayout.TryDeck(999, null, slots, out var slot, out var warning) &&
                warning == "unknown_hull_use_pier" && !slots.Contains(slot), "bounded mod hull fallback");
            slots.Add(slot);
        }
        Assert(!AdminItemPlacementLayout.TryDeck(999, null, slots, out _, out _), "unknown hull has six slots");
    }
}
