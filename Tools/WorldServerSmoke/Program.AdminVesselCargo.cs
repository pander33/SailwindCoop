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
    // Two boats near Sunspire, each with a crate (and an item inside it) that belongs to a stranger.
    private static (VesselRecord first, VesselRecord second) SeedForeignCargo(WorldDatabase db)
    {
        VesselRecord Boat(Vector3 pos, uint firstItem)
        {
            var v = db.AddStarterVessel(40, pos);
            v.OriginalOwnerPlayerId = Guid.NewGuid();
            db.Items[firstItem] = new ItemRecord { ItemId = firstItem, PrefabIndex = 1, VesselId = v.VesselId,
                Placement = ItemPlacementKind.VesselDeck, LocalPos = new Vector3(0, 1, 0), Nailed = true,
                AccessMode = ItemAccessMode.Personal, OwnerPlayerId = Guid.NewGuid() };
            db.Items[firstItem + 1] = new ItemRecord { ItemId = firstItem + 1, PrefabIndex = 1, VesselId = v.VesselId,
                Placement = ItemPlacementKind.Container, ParentItemId = firstItem };
            db.Items[firstItem + 2] = new ItemRecord { ItemId = firstItem + 2, PrefabIndex = 1, VesselId = v.VesselId,
                Placement = ItemPlacementKind.VesselDeck, LocalPos = new Vector3(1, 1, 0) };
            return v;
        }
        Assert(WorldPortCatalog.TryGetPort(16, out var port), "Sunspire is catalogued");
        return (Boat(new Vector3(port.X + 400, 0, port.Z), 100), Boat(new Vector3(port.X + 800, 0, port.Z), 200));
    }

    private static Row HideRequest(VesselRecord v, string action, string cargo = null)
        => RescueRequest(v.VesselId, action, cargo == null ? new Row() : new Row { ["cargo"] = cargo });

    private static string[] Blocks(Row preview) => (string[])preview["blocked"];

    private static void TestVesselHideWithCargo(string root)
    {
        var cfg = new ServerConfig { WorldId = "hide-with-cargo", Port = 0 };
        string world = Path.Combine(root, cfg.WorldId);
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        Guid boat;
        try
        {
            var db = host.Database;
            var (v, _) = SeedForeignCargo(db);
            boat = v.VesselId;
            db.Items[102].MissionIndex = 3;
            Assert(WorldServerHost.GetWorldAdminCapabilities().Contains("vessels.cargo-choice"), "the panel can see the choice is supported");
            var undecided = Blocks(host.RunPanelRpc(HideRequest(v, "quarantine")));
            Assert(undecided.Contains("foreign") && undecided.Contains("mission"), "no choice keeps the old refusal");
            Assert(SimpleJson.GetString(host.RunPanelRpc(HideRequest(v, "quarantine", "burn")), "error", "") == "invalid", "unknown choice");

            var request = HideRequest(v, "quarantine", "with");
            var preview = host.RunPanelRpc(request);
            Assert((int)preview["items"] == 3 && (int)preview["foreign"] == 1 && (int)preview["missions"] == 1, "the warning has its numbers");
            // Changing the choice after the preview is not what the operator confirmed.
            var swapped = HideRequest(v, "quarantine", "ashore");
            swapped["mode"] = "apply"; swapped["operationId"] = Guid.NewGuid().ToString("N"); swapped["fingerprint"] = preview["fingerprint"];
            Assert(SimpleJson.GetString(host.RunPanelRpc(swapped), "error", "") == "conflict", "the choice is part of the confirmation");
            RescueApply(host, request, preview);
            Assert(v.StorageKind == 2 && db.Items[100].VesselId == boat && db.Items[101].ParentItemId == 100 &&
                db.Items[102].VesselId == boat, "ship and cargo are hidden together");
        }
        finally { host.SimulateCrashDispose(); }
        using var replay = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(replay.Database.Vessels[boat].StorageKind == 2 && replay.Database.Items[100].VesselId == boat, "replay keeps cargo aboard");
    }

    private static void TestVesselHideCargoAshore(string root)
    {
        var cfg = new ServerConfig { WorldId = "hide-cargo-ashore", Port = 0 };
        string world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        var host = new WorldServerHost(world, wire, cfg);
        Guid boat;
        Row apply;
        Guid stranger;
        try
        {
            var db = host.Database;
            var (v, _) = SeedForeignCargo(db);
            boat = v.VesselId;
            stranger = db.Items[100].OwnerPlayerId;
            db.Items[102].MissionIndex = 3;
            var peer = new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = Guid.NewGuid(), Stage = PeerJoinStage.Playing };
            peer.Routing.NetId = peer.NetId;
            peer.Routing.RealPos = host.Ports.GetAllBerthsForPort(16)[0].ToBerth().PlayerDockPos;
            host.Sessions.ById.Add(peer.SessionId, peer);
            host.Sessions.ByNetId.Add(peer.NetId, peer);

            // An item and the hook it hangs on both go to the pier. Another ship keeps its hook.
            peer.ModFeatures = ModFeatures.HooksHangMore;
            var hanger = new ModCompatSenderContext { SessionId = 29, NetId = 2, IsPlaying = true, ModFeatures = ModFeatures.HooksHangMore };
            HookAttachmentMsg Hang(int hook, int item) => new HookAttachmentMsg { Kind = HookAttachmentKind.Item, Attached = true, BoatIndex = v.BoatIndex,
                HookId = hook, HookPrefab = 1, ItemId = item, ItemPrefab = 1 };
            host.ModCompat.HandleModMessage(Hang(102, 100), hanger, null, null);
            host.ModCompat.HandleModMessage(Hang(202, 200), hanger, null, null);

            var request = HideRequest(v, "trash", "ashore");
            var preview = host.RunPanelRpc(request);
            Assert((int)preview["cargoPortId"] == 16 && ((string)preview["cargoPortName"]).Length > 0, "nearest port gets the cargo");
            db.Items[102].LifecycleRevision++;
            Assert(SimpleJson.GetString(host.RunPanelRpc(new Row(request) { ["mode"] = "apply", ["fingerprint"] = preview["fingerprint"],
                ["operationId"] = Guid.NewGuid().ToString("N") }), "error", "") == "conflict" && !v.IsStored &&
                db.Items[100].VesselId == boat, "changed cargo is refused before anything moves");
            wire.Sent.Clear();
            ulong before = db.LastOperationId;
            apply = RescueApply(host, request, host.RunPanelRpc(request));
            Assert(db.LastOperationId == before + 2, "all cargo is one journal record, the hull is another");
            var hooks = host.ModCompat.BuildBaselineMessages(~ModFeatures.None).Select(b => b.Message).OfType<HookAttachmentMsg>()
                .Where(h => h.Kind == HookAttachmentKind.Item).ToList();
            Assert(hooks.Count == 1 && hooks[0].HookId == 202, "a hook on the pier holds nothing");
            Assert(wire.Sent.Any(s => s.Msg is HookAttachmentMsg h && !h.Attached && h.HookId == 102 && h.ItemId == 100), "players take the item off the hook");
            Vector3 dock = host.Ports.GetAllBerthsForPort(16)[0].ToBerth().PlayerDockPos;
            Assert(v.StorageKind == 3 && db.Items.Values.All(i => i.VesselId != boat), "the hidden hull is empty");
            Assert(db.Items[100].Placement == ItemPlacementKind.WorldShore && !db.Items[100].Nailed &&
                db.Items[100].OwnerPlayerId == stranger && db.Items[101].ParentItemId == 100 &&
                db.Items[102].Placement == ItemPlacementKind.WorldShore && db.Items[102].MissionIndex == 3 &&
                (db.Items[100].LocalPos - dock).magnitude < 6 && (db.Items[102].LocalPos - dock).magnitude < 6 &&
                db.Items[100].LocalPos != db.Items[102].LocalPos, "cargo stands on the pier, owners and contents kept");
            ulong cut = db.LastOperationId;
            Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false) && db.LastOperationId == cut, "repeat is a no-op");
        }
        finally { host.SimulateCrashDispose(); }
        using var replay = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(replay.Database.Vessels[boat].StorageKind == 3 && replay.Database.Items[100].Placement == ItemPlacementKind.WorldShore &&
            replay.Database.Items[101].VesselId == Guid.Empty, "replay keeps the cargo ashore");
        Assert(replay.ModCompat.BuildBaselineMessages(~ModFeatures.None).Select(b => b.Message).OfType<HookAttachmentMsg>()
            .Where(h => h.Kind == HookAttachmentKind.Item).Select(h => h.HookId).SequenceEqual(new[] { 202 }),
            "a crash after the move must not put the item back on its hook");
    }

    // A fresh batch unloads both boats, and the second one does not stack on the first.
    private static void TestVesselHideBatchCargo(string root)
    {
        var cfg = new ServerConfig { WorldId = "hide-batch-cargo", Port = 0 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var db = host.Database;
        var (a, b) = SeedForeignCargo(db);
        Row Batch(string cargo)
        {
            var target = new Row { ["entity"] = "vessel" };
            if (cargo != null) target["cargo"] = cargo;
            return new Row { ["entity"] = "batch", ["mode"] = "preview", ["action"] = "quarantine", ["target"] = target,
                ["ids"] = new List<object> { a.VesselId.ToString("N"), b.VesselId.ToString("N") } };
        }
        var undecided = host.RunPanelRpc(Batch(null));
        Assert(Blocks(undecided).Contains("none_ready") && (int)undecided["items"] == 6 && (int)undecided["foreign"] == 2,
            "a blocked batch still says what is aboard");
        var request = Batch("ashore");
        var preview = host.RunPanelRpc(request);
        Assert((int)preview["readyCount"] == 2, "both boats can be unloaded");
        var apply = new Row(request) { ["mode"] = "apply", ["fingerprint"] = preview["fingerprint"],
            ["operationId"] = Guid.NewGuid().ToString("N"), ["confirm"] = preview["confirmText"] };
        for (int i = 0; i < 3 && SimpleJson.GetBool(host.RunPanelRpc(apply), "partial", false); i++)
        {
            apply["fingerprint"] = host.RunPanelRpc(request)["fingerprint"];
            apply["operationId"] = Guid.NewGuid().ToString("N");
        }
        var ashore = db.Items.Values.Where(i => i.ItemId >= 100 && i.ItemId < 300 && i.ParentItemId == 0).ToList();
        Assert(a.StorageKind == 2 && b.StorageKind == 2 && ashore.Count == 4 &&
            ashore.All(i => i.Placement == ItemPlacementKind.WorldShore) && ashore.Select(i => i.LocalPos).Distinct().Count() == 4,
            "every crate has its own place on the pier");
    }

    // A crewmate may use up a plank whoever owns it, but not another crew's mission lumber.
    private static void TestUsedUpMaterialOwnership(string root)
    {
        var cfg = new ServerConfig { WorldId = "used-up-material", Port = 0 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var actor = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = Guid.NewGuid() };
        ItemRecord Item(int prefab, int mission, Guid crew) => new ItemRecord { ItemId = 5, PrefabIndex = prefab, MissionIndex = mission,
            AccessMode = crew == Guid.Empty ? ItemAccessMode.Personal : ItemAccessMode.Crew, OwnerCrewId = crew,
            OwnerPlayerId = crew == Guid.Empty ? Guid.NewGuid() : Guid.Empty };
        var use = new ItemRequestMsg { Action = ItemAction.Consume, IsInteraction = true, RequestId = 1u };
        var sale = new ItemRequestMsg { Action = ItemAction.Consume };
        Assert(host.MayRemove(use, actor, Item(641, -1, Guid.Empty)) && host.MayRemove(use, actor, Item(645, -1, Guid.Empty)), "another player's plank and pallet");
        Assert(!host.MayRemove(sale, actor, Item(641, -1, Guid.Empty)), "a sale still belongs to the owner");
        Assert(!host.MayRemove(use, actor, Item(217, 2, Guid.NewGuid())), "another crew's mission lumber stays");
        Assert(host.MayRemove(use, actor, Item(217, 2, actor.CrewId)), "the owner decides about its own cargo");
        Assert(host.MayRemove(use, actor, Item(55, 2, Guid.NewGuid())), "food is eaten as before");
        cfg.ItemOwnershipPolicy = ItemOwnershipPolicy.Open;
        Assert(host.MayRemove(sale, actor, Item(641, -1, Guid.Empty)), "an open world checks nothing");
    }

    // A port with one berth has 40 places, so the second loaded ship does not fit. The preview must say so.
    private static void TestVesselHideBatchPierRoom(string root)
    {
        var cfg = new ServerConfig { WorldId = "hide-batch-room", Port = 0 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var db = host.Database;
        var port = WorldPortCatalog.Ports.First(p => host.Ports.GetAllBerthsForPort(p.PortIndex).Count == 1);
        VesselRecord Boat(float away, uint firstItem)
        {
            var v = db.AddStarterVessel(40, new Vector3(port.X + away, 0, port.Z));
            for (uint id = firstItem; id < firstItem + 30; id++)
                db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1, VesselId = v.VesselId, Placement = ItemPlacementKind.VesselDeck };
            return v;
        }
        var a = Boat(20, 300);
        var b = Boat(60, 400);
        Assert((int)host.RunPanelRpc(HideRequest(a, "quarantine", "ashore"))["cargoPortId"] == port.PortIndex, "this port is the nearest");
        foreach (var ship in new[] { a, b })
            Assert(Blocks(host.RunPanelRpc(HideRequest(ship, "quarantine", "ashore"))).Length == 0, "either ship fits alone");
        var preview = host.RunPanelRpc(new Row { ["entity"] = "batch", ["mode"] = "preview", ["action"] = "quarantine",
            ["target"] = new Row { ["entity"] = "vessel", ["cargo"] = "ashore" },
            ["ids"] = new List<object> { a.VesselId.ToString("N"), b.VesselId.ToString("N") } });
        var rows = (List<Row>)preview["rows"];
        Assert((int)preview["readyCount"] == 1 && rows.Count(r => ((string[])r["blocked"]).Contains("pier_full")) == 1, "one of the two has no room");
    }

    private static void TestVesselPurgeCargoChoice(string root)
    {
        foreach (string cargo in new[] { "with", "ashore" })
        {
            var cfg = new ServerConfig { WorldId = "purge-cargo-" + cargo, Port = 0 };
            string world = Path.Combine(root, cfg.WorldId);
            Guid boat = Guid.NewGuid();
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var db = host.Database;
                var (v, _) = SeedForeignCargo(db);
                db.Vessels[boat] = new VesselRecord { VesselId = boat, BoatIndex = 1020, PrefabIndex = 40, StorageKind = 3, RealPos = v.RealPos };
                db.VesselByBoatIndex[1020] = boat;
                foreach (uint id in new uint[] { 100, 101, 102 }) db.Items[id].VesselId = boat;
                host.ExecuteAdminCommand("save");
            }
            Row Request(string choice)
            {
                var r = RescueRequest(boat, "purge", choice == null ? new Row() : new Row { ["cargo"] = choice });
                return r;
            }
            Assert(Blocks(WorldServerHost.OfflineVesselAdmin(world, cfg, Request(null))).Contains("foreign"), "no choice keeps the refusal");
            var request = Request(cargo);
            var preview = WorldServerHost.OfflineVesselAdmin(world, cfg, request);
            Assert(Blocks(preview).Length == 0, "purge is ready " + SimpleJson.SerializeObject(preview, false));
            request["mode"] = "apply"; request["fingerprint"] = preview["fingerprint"]; request["confirm"] = "PURGE 1020";
            request["operationId"] = Guid.NewGuid().ToString("N"); request["backupId"] = "before.zip";
            Assert(SimpleJson.GetBool(WorldServerHost.OfflineVesselAdmin(world, cfg, request), "purged", false), "purge applied");
            using var check = new WorldServerHost(world, new NullTransport(), cfg);
            var expected = cargo == "with" ? ItemPlacementKind.Tombstone : ItemPlacementKind.WorldShore;
            Assert(!check.Database.Vessels.ContainsKey(boat) && check.Database.Items[100].Placement == expected &&
                check.Database.Items[102].Placement == expected, "purge " + cargo);
        }
    }

    // One berth has 40 places. A loaded hull goes on along the other berths of the same port.
    private static void TestVesselUnloadUsesAllBerths(string root)
    {
        var cfg = new ServerConfig { WorldId = "unload-all-berths", Port = 0 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg);
        var db = host.Database;
        var (v, _) = SeedForeignCargo(db);
        Assert(host.Ports.GetAllBerthsForPort(16).Count > 1, "Sunspire has several berths");
        for (uint id = 300; id < 350; id++)
            db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 1, VesselId = v.VesselId, Placement = ItemPlacementKind.VesselDeck };
        var request = HideRequest(v, "quarantine", "ashore");
        RescueApply(host, request, host.RunPanelRpc(request));
        var spots = db.Items.Values.Where(i => i.ItemId >= 300 && i.ItemId < 350).Select(i => i.LocalPos).ToList();
        Assert(spots.Count == 50 && spots.Distinct().Count() == 50, "all crates found a place");
    }
}
