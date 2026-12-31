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
    private static Row TrashItem(uint id, string note = "") => new Row { ["entity"] = "item", ["mode"] = "preview", ["action"] = "trash",
        ["id"] = id.ToString(), ["note"] = note };

    private static Row TrashRestore(string entry, Row target) => new Row { ["entity"] = "trash", ["mode"] = "preview", ["action"] = "restore",
        ["id"] = entry, ["target"] = target };

    private static Row TrashList(WorldServerHost host, int limit = 50, int offset = 0) =>
        host.RunPanelRpc(new Row { ["entity"] = "trash", ["mode"] = "list", ["limit"] = limit, ["offset"] = offset });

    private static List<Row> TrashEntries(WorldServerHost host) => (List<Row>)TrashList(host)["rows"];
    private static readonly Row ToSunspire = new Row { ["kind"] = "port_pier", ["portId"] = 16 };
    private static string[] Warnings(Row preview) => (string[])preview["warnings"];

    private static ItemRecord TrashCrate(WorldDatabase db, uint id, Vector3 pos, uint parent = 0, Guid vessel = default(Guid), int prefab = 53)
    {
        var item = new ItemRecord { ItemId = id, PrefabIndex = prefab, ItemRevision = 5, LifecycleRevision = 3, LocalPos = pos, Health = 77, Amount = 4,
            VesselId = vessel, ParentItemId = parent, LastConfirmedPos = pos,
            Placement = parent != 0 ? ItemPlacementKind.Container : vessel != Guid.Empty ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore };
        db.Items[id] = item;
        if (db.NextItemId <= id) db.NextItemId = id + 1;
        return item;
    }

    private static void TestItemTrashLive(string root)
    {
        var cfg = new ServerConfig { WorldId = "item-trash-live", Port = 0, ShareMods = false, UseRealStarterWorld = true, CheckpointIntervalSeconds = 3600 };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var db = host.Database;
        uint first = AuthenticateModClient(host, wire, 80, IdentityCrypto.GenerateIdentity(), "A", null, out bool rejected);
        uint second = AuthenticateModClient(host, wire, 81, IdentityCrypto.GenerateIdentity(), "B", null, out bool rejectedToo);
        Assert(!rejected && !rejectedToo && WorldPortCatalog.TryGetPort(16, out _), "two players");
        Vector3 shore = NearSunspire(5) + new Vector3(0, 2, 0);
        SendModWireMsg(host, 80, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        SendModWireMsg(host, 81, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first) && x.MemberNetIds.Contains(second));
        uint leader = bubble.LeaderNetId == first ? 80u : 81u, observer = leader == 80u ? 81u : 80u;
        Guid owner = db.Players.Values.Single(p => p.Name == "A").PlayerId;

        uint crate = db.AllocateItemId(), inside = db.AllocateItemId();
        var saved = TrashCrate(db, crate, shore);
        saved.AccessMode = ItemAccessMode.Personal; saved.OwnerPlayerId = owner;
        TrashCrate(db, inside, new Vector3(.1f, .2f, .3f), crate, prefab: 54);

        Assert(WorldServerHost.GetWorldAdminCapabilities().Contains("items.trash"), "capability");
        var preview = host.RunPanelRpc(TrashItem(crate, "in the way"));
        Assert(Blocks(preview).Length == 0 && (int)preview["affectedCount"] == 2 && Warnings(preview).Length == 0 &&
            !(bool)preview["offlineOnly"] && !(bool)preview["requiresBackup"] && (string)preview["confirmText"] == "",
            "a plain crate needs no stop " + SimpleJson.SerializeObject(preview, false));

        // The leader moved it in between.
        saved.ItemRevision++;
        Assert(RpcError(host.RunPanelRpc(ApplyOf(TrashItem(crate, "in the way"), preview))) == "conflict" &&
            saved.Placement == ItemPlacementKind.WorldShore && TrashEntries(host).Count == 0, "a changed item is previewed again");

        wire.Sent.Clear();
        var apply = RescueApply(host, TrashItem(crate, "in the way"), host.RunPanelRpc(TrashItem(crate, "in the way")));
        Assert(db.Items[crate].Placement == ItemPlacementKind.Tombstone && db.Items[inside].Placement == ItemPlacementKind.Tombstone &&
            db.Items[crate].TombstoneReason == "AdminTrashed", "gone");
        foreach (uint session in new uint[] { 80, 81 })
            Assert(wire.Sent.Where(s => s.SessionId == session).Select(s => s.Msg).OfType<DespawnObjectMsg>().Select(m => m.InstanceId)
                .SequenceEqual(new[] { (int)inside, (int)crate }), "both players, inside first");
        ulong cut = db.LastOperationId;
        Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false) && db.LastOperationId == cut && TrashEntries(host).Count == 1, "repeat is a no-op");

        // A client that still has the crate cannot bring it back.
        wire.Sent.Clear();
        SendModWireMsg(host, leader, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)crate, PrefabIndex = 53, Revision = 90,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = shore, Rot = Quaternion.identity, Amount = 4, Health = 77, Sold = true,
            CargoPort = -1, InventorySlot = -1, MissionIndex = -1 });
        SendModWireMsg(host, leader, new ItemStateMsg { InstanceId = (int)crate, Revision = 91, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = shore, Rot = Quaternion.identity, InventorySlot = -1, CargoPort = -1 });
        Assert(!wire.Sent.Any(s => s.SessionId == observer && (s.Msg is SpawnObjectMsg || s.Msg is ItemStateMsg || s.Msg is RelayStampedEnvelopeMsg)) &&
            db.Items[crate].Placement == ItemPlacementKind.Tombstone, "a stale client is not relayed");

        var entry = TrashEntries(host).Single();
        Assert((int)entry["count"] == 2 && (string)entry["note"] == "in the way" && (string)entry["owner"] == "A" && ((string)entry["name"]).Length > 0 &&
            Math.Abs((long)entry["utcMs"] - WorkflowNow) < 60000, "the entry says what it is " + SimpleJson.SerializeObject(entry, false));
        var list = TrashList(host);
        Assert((int)list["total"] == 1 && (int)list["itemRows"] == 2 && (int)list["limitRows"] == 1000, "room");
        var items = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "list" });
        Assert((int)items["trashRows"] == 2 && ((List<string>)items["capabilities"]).Contains("items.trash"), "the item list knows it");

        var request = TrashRestore((string)entry["id"], ToSunspire);
        preview = host.RunPanelRpc(request);
        Assert((int)preview["affectedCount"] == 2 && (string)preview["targetSummary"] == "Sunspire" && Warnings(preview).Length == 0, "restore preview");
        wire.Sent.Clear();
        apply = ApplyOf(request, preview);
        var restored = host.RunPanelRpc(apply);
        var ids = ((List<object>)restored["itemIds"]).Select(x => Convert.ToUInt32(x)).ToArray();
        var top = db.Items[ids[0]]; var child = db.Items[ids[1]];
        Assert(ids.Length == 2 && ids.All(id => id > inside) && db.Items[crate].Placement == ItemPlacementKind.Tombstone, "new identities");
        Assert(top.Placement == ItemPlacementKind.WorldShore && top.ParentItemId == 0 && top.Amount == 4 && top.Health == 77 &&
            top.OwnerPlayerId == owner && top.AccessMode == ItemAccessMode.Personal && top.ItemRevision == 1 && top.LifecycleRevision == 1 &&
            child.ParentItemId == ids[0] && child.Placement == ItemPlacementKind.Container && child.LocalPos == new Vector3(.1f, .2f, .3f) && child.PrefabIndex == 54,
            "everything about it is kept");
        Vector3 dock = host.Ports.GetAllBerthsForPort(16)[0].ToBerth().PlayerDockPos;
        Assert((top.LocalPos - dock).magnitude < 6 && TrashEntries(host).Count == 0 && !db.Sidecars.ContainsKey(AdminItemTrash.Key), "on the pier, out of the trash");
        var spawned = wire.Sent.Where(s => s.SessionId == observer).Select(s => s.Msg).OfType<SpawnObjectMsg>().Select(m => m.InstanceId).ToArray();
        Assert(spawned.SequenceEqual(ids.Select(id => (int)id)), "players see it, the crate first: " + string.Join(",", spawned));
        Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false), "repeat is a no-op");
        Assert(RpcError(host.RunPanelRpc(ApplyOf(request, preview))) == "invalid" && db.Items.Values.Count(i => i.Placement != ItemPlacementKind.Tombstone &&
            i.PrefabIndex == 54) == 1, "an entry is restored once");
    }

    private static void TestItemTrashReplay(string root)
    {
        var cfg = new ServerConfig { WorldId = "item-trash-replay", Port = 0, CrewMode = ServerConfig.CrewModeSoloTeams, CheckpointIntervalSeconds = 3600 };
        string world = Path.Combine(root, cfg.WorldId);
        Vector3 shore = NearSunspire(20);
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        host.ExecuteAdminCommand("save");
        // The last save does not know these two.
        TrashCrate(host.Database, 7100, shore);
        TrashCrate(host.Database, 7101, Vector3.zero, 7100);
        RescueApply(host, TrashItem(7100), host.RunPanelRpc(TrashItem(7100)));
        host.SimulateCrashDispose();

        uint[] ids;
        host = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(host.Database.Items[7100].Placement == ItemPlacementKind.Tombstone && host.Database.Items[7101].Placement == ItemPlacementKind.Tombstone &&
            host.Database.NextItemId > 7101, "a crash keeps it gone, also when the save never knew it");
        var request = TrashRestore((string)TrashEntries(host).Single()["id"], ToSunspire);
        var reply = host.RunPanelRpc(ApplyOf(request, host.RunPanelRpc(request)));
        ids = ((List<object>)reply["itemIds"]).Select(x => Convert.ToUInt32(x)).ToArray();
        host.SimulateCrashDispose();

        using (host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var live = host.Database.Items.Values.Where(i => i.ItemId > 7101 && i.Placement != ItemPlacementKind.Tombstone).Select(i => i.ItemId).OrderBy(i => i);
            Assert(live.SequenceEqual(ids) && TrashEntries(host).Count == 0 && host.Database.NextItemId > ids.Max(), "restored exactly once");
        }

        // The same with the server stopped.
        var offline = TrashItem(ids[0]);
        var preview = WorldServerHost.OfflineVesselAdmin(world, cfg, offline);
        Assert(SimpleJson.GetBool(WorldServerHost.OfflineVesselAdmin(world, cfg, ApplyOf(offline, preview)), "applied", false), "stopped trash");
        var listed = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row { ["entity"] = "trash", ["mode"] = "list" });
        request = TrashRestore((string)((List<Row>)listed["rows"]).Single()["id"], ToSunspire);
        preview = WorldServerHost.OfflineVesselAdmin(world, cfg, request);
        Assert(SimpleJson.GetBool(WorldServerHost.OfflineVesselAdmin(world, cfg, ApplyOf(request, preview)), "applied", false), "stopped restore");
        using (host = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(host.Database.Items.Values.Count(i => i.ItemId > 7101 && i.Placement != ItemPlacementKind.Tombstone) == 2, "saved by the stopped path");
    }

    private static void TestItemTrashBlocks(string root)
    {
        using var host = WorkflowEmptyWorld(root, "item-trash-blocks", out _);
        var db = host.Database;
        Vector3 shore = NearSunspire(20);
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        var crew = db.Crews[ship.OwnerCrewId];
        Guid anna = ship.OriginalOwnerPlayerId;
        string[] Why(uint id) => Blocks(host.RunPanelRpc(TrashItem(id)));
        void Only(uint id, string code) => Assert(Why(id).SequenceEqual(new[] { code }), "#" + id + " " + code + " / " + string.Join(",", Why(id)));

        var held = TrashCrate(db, 100, shore); held.Placement = ItemPlacementKind.PlayerHand; held.HolderPlayerId = anna;
        Assert(Why(100).Length == 0, "the hand of somebody who left");
        host.Sessions.ById.Add(29, new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = anna, Stage = PeerJoinStage.Playing });
        Only(100, "held_online");
        host.Sessions.ById.Clear();
        TrashCrate(db, 101, shore); db.Players[anna].BeltItemIds[0] = 101;
        Only(101, "held_belt");
        TrashCrate(db, 102, shore); TrashCrate(db, 103, Vector3.zero, 102); db.Players[anna].BeltItemIds[1] = 103;
        Only(102, "held_belt"); // it is inside
        TrashCrate(db, 104, shore).NativeSocket = NativeSocketKind.VanillaLamp;
        Only(104, "item_fixture");
        TrashCrate(db, 105, shore).UnpaidPurchase = true;
        Only(105, "pending_trade");
        TrashCrate(db, 106, shore, 107); TrashCrate(db, 107, shore, 106);
        Assert(Why(106).Contains("container"), "a loop");
        TrashCrate(db, 108, shore, vessel: ship.VesselId);
        ship.ActiveYardVisitId = Guid.NewGuid();
        Only(108, "yard");
        ship.ActiveYardVisitId = Guid.Empty;
        Assert(RpcError(host.RunPanelRpc(TrashItem(9999))) == "invalid", "no such item");

        // The crate of an open mission stays, the crate of a closed one can go at last.
        ItemRecord Cargo(uint id) { var c = TrashCrate(db, id, shore); c.MissionIndex = 2; c.AccessMode = ItemAccessMode.Crew; c.OwnerCrewId = crew.CrewId; return c; }
        crew.SavedMissions.Add(new MissionEntry { MissionIndex = 2, GoodPrefabIndex = 53, GoodCount = 3, DestinationPort = 1 });
        Cargo(200);
        Only(200, "mission");
        TrashCrate(db, 201, shore); TrashCrate(db, 202, Vector3.zero, 201); Cargo(202).Placement = ItemPlacementKind.Container; db.Items[202].ParentItemId = 201;
        Only(201, "mission");
        TrashCrate(db, 203, shore);
        db.Contracts[Guid.NewGuid()] = new ContractRecord { ContractId = Guid.NewGuid(), CargoItemIds = new List<uint> { 203 } };
        Only(203, "mission");
        LegacyMissionCargoFence.Record(db, new uint[] { 200 });
        Assert(Why(200).Length == 0, "cargo of an earlier mission in the same slot");
        crew.SavedMissions.Clear();
        Assert(Why(202).Length == 0, "closed mission");

        // After a restore it does not join the next mission in that slot and does not become goods.
        RescueApply(host, TrashItem(202), host.RunPanelRpc(TrashItem(202)));
        crew.SavedMissions.Add(new MissionEntry { MissionIndex = 2, GoodPrefabIndex = 53, GoodCount = 3, DestinationPort = 1 });
        var request = TrashRestore((string)TrashEntries(host).Single()["id"], ToSunspire);
        var ids = (List<object>)host.RunPanelRpc(ApplyOf(request, host.RunPanelRpc(request)))["itemIds"];
        var back = db.Items[Convert.ToUInt32(ids[0])];
        Assert(back.MissionIndex == 2 && !host.Economy.CanDeliverCargo(db.Players[anna], back, 53, 1) && !host.Economy.CanSellCargo(db.Players[anna], back),
            "neither delivered nor sold");

        // An item whose container is gone leaves alone.
        TrashCrate(db, 300, shore).Placement = ItemPlacementKind.Tombstone;
        TrashCrate(db, 301, Vector3.zero, 300); TrashCrate(db, 302, Vector3.zero, 300);
        RescueApply(host, TrashItem(301), host.RunPanelRpc(TrashItem(301)));
        Assert(db.Items[301].Placement == ItemPlacementKind.Tombstone && db.Items[302].Placement != ItemPlacementKind.Tombstone, "not its former neighbours");

        // A full trash.
        var full = Enumerable.Range(0, AdminItemTrash.MaxRows - 1).Select(i => new AdminItemTrash.Entry { Id = Guid.NewGuid(), UtcMs = i, Note = "",
            Rows = new[] { new ItemRecord { ItemId = (uint)(50000 + i), PrefabIndex = 53 } } }).ToList();
        AdminItemTrash.Write(db, full);
        TrashCrate(db, 400, shore); TrashCrate(db, 401, Vector3.zero, 400);
        Only(400, "trash_full");
        Assert(Why(401).Length == 0, "one place is left");
        var page = TrashList(host, 2, 1);
        Assert((int)page["total"] == 999 && ((List<Row>)page["rows"]).Select(r => (long)r["utcMs"]).SequenceEqual(new long[] { 997, 996 }), "newest first, in pages");
    }

    private static void TestItemTrashRestoreTargets(string root)
    {
        using var host = WorkflowEmptyWorld(root, "item-trash-targets", out _, c => c.CheckpointIntervalSeconds = 3600);
        var db = host.Database;
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        Guid boris = Guid.NewGuid();
        db.Players[boris] = new PlayerRecord { PlayerId = boris, Name = "Boris" };
        var item = TrashCrate(db, 100, NearSunspire(20));
        item.AccessMode = ItemAccessMode.Personal; item.OwnerPlayerId = boris; item.Nailed = true; item.SlotKey = 3;
        var deck = new Row { ["kind"] = "vessel_deck", ["vesselId"] = ship.VesselId.ToString("N") };
        RescueApply(host, TrashItem(100), host.RunPanelRpc(TrashItem(100)));
        db.Players.Remove(boris);
        string entry = (string)TrashEntries(host).Single()["id"];

        ship.StorageKind = 2;
        Assert(Blocks(host.RunPanelRpc(TrashRestore(entry, deck))).Contains("target_stored"), "not onto a hidden ship");
        ship.StorageKind = 0;
        Assert(Blocks(host.RunPanelRpc(TrashRestore(entry, new Row { ["kind"] = "container", ["parentItemId"] = 1 }))).Contains("target_unsupported"), "a pier or a deck");
        Assert(Blocks(host.RunPanelRpc(TrashRestore(entry, new Row { ["kind"] = "port_pier", ["portId"] = 9999 }))).Contains("port"), "a real port");
        Assert(RpcError(host.RunPanelRpc(TrashRestore("x", deck))) == "invalid" && RpcError(host.RunPanelRpc(TrashRestore(Guid.NewGuid().ToString("N"), deck))) == "invalid", "a real entry");
        var preview = host.RunPanelRpc(TrashRestore(entry, deck));
        Assert(Warnings(preview).SequenceEqual(new[] { "owner_gone" }), "the owner is gone");
        ship.Generation++;
        Assert(RpcError(host.RunPanelRpc(ApplyOf(TrashRestore(entry, deck), preview))) == "conflict" && TrashEntries(host).Count == 1, "the ship changed");
        var reply = host.RunPanelRpc(ApplyOf(TrashRestore(entry, deck), host.RunPanelRpc(TrashRestore(entry, deck))));
        var back = db.Items[Convert.ToUInt32(((List<object>)reply["itemIds"]).Single())];
        Assert(back.AccessMode == ItemAccessMode.Public && back.OwnerPlayerId == Guid.Empty && back.VesselId == ship.VesselId && !back.Nailed && back.SlotKey == 0 &&
            back.Placement == ItemPlacementKind.VesselDeck && back.LastConfirmedKind == SupportAnchorKind.Vessel && back.LastConfirmedVesselId == ship.VesselId, "on the deck, public");

        // Data that belongs to the old number is lost, so the admin is told first.
        Assert(Warnings(host.RunPanelRpc(TrashItem(back.ItemId))).Length == 0, "nothing to lose");
        var paintings = (Dictionary<int, PaintingStateMsg>)typeof(ServerModCompatCoordinator)
            .GetField("_paintings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(host.ModCompat);
        paintings[(int)back.ItemId] = new PaintingStateMsg();
        Assert(Warnings(host.RunPanelRpc(TrashItem(back.ItemId))).SequenceEqual(new[] { "linked_data" }), "a painting is lost");
        RescueApply(host, TrashItem(back.ItemId), host.RunPanelRpc(TrashItem(back.ItemId)));
        Assert(!host.ModCompat.HasItemData(back.ItemId), "and does not stay behind");
        host.ModApi.PruneOrphanedState(db);
        Assert(TrashEntries(host).Count == 1, "cleaning up mod data does not touch the trash");

        // Private to this server.
        Assert(!OwnerExportView.Create(db, ship.OriginalOwnerPlayerId).Database.Sidecars.ContainsKey(AdminItemTrash.Key), "not in the owner's own game");
        Assert(!host.ModCompat.TryGetSidecarBlob(AdminItemTrash.Key, out _) && !host.ModCompat.SetCustomSidecar(AdminItemTrash.Key, new byte[1]), "hidden from mods");
        Assert(AdminItemTrash.IsReserved(AdminItemTrash.Key) && !AdminItemTrash.IsReserved("x"), "reserved name");
    }
}
