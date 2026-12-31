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

        host.Sessions.ById[observer].ModFeatures |= ModFeatures.HooksHangMore;
        host.ModCompat.HandleModMessage(new HookAttachmentMsg { Kind = HookAttachmentKind.Item, Attached = true,
            HookId = (int)crate, HookPrefab = 53, ItemId = (int)inside, ItemPrefab = 54 },
            new ModCompatSenderContext { IsPlaying = true, SessionId = 80, NetId = first, ModFeatures = ModFeatures.HooksHangMore }, null, null);
        wire.Sent.Clear();
        var apply = RescueApply(host, TrashItem(crate, "in the way"), host.RunPanelRpc(TrashItem(crate, "in the way")));
        Assert(wire.Sent.Any(s => s.SessionId == observer && s.Msg is HookAttachmentMsg h && !h.Attached && h.HookId == (int)crate),
            "trash releases the surviving client's hook tracker");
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
        Assert(Blocks(host.RunPanelRpc(new Row(TrashItem(105)) { ["action"] = "move", ["target"] = ToSunspire })).Contains("pending_trade"),
            "an uncommitted purchase is absent from the admin checkpoint");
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
        Assert(Blocks(host.RunPanelRpc(TrashRestore(entry, new Row { ["kind"] = "port_pier", ["portId"] = 33 }))).Contains("port") &&
            TrashEntries(host).Count == 1, "a known port without any surveyed pier cannot receive items");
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

    private static Row TrashBatch(string action, IEnumerable<uint> ids, Row target = null) => new Row { ["entity"] = "batch", ["mode"] = "preview",
        ["action"] = action, ["ids"] = ids.Select(id => (object)id.ToString()).ToList(), ["confirm"] = "CONFIRM",
        ["target"] = new Row(target ?? new Row()) { ["entity"] = "item" } };

    private static List<Row> BatchRows(Row reply) => (List<Row>)reply["results"];
    private static string BatchStatus(Row reply, uint id) => (string)BatchRows(reply).Single(r => (string)r["id"] == id.ToString())["status"];

    // A slow disk may put off a part of a live batch: it is chosen again, as in the panel.
    private static void FinishBatch(WorldServerHost host, string action, List<uint> ids, Row target)
    {
        for (int run = 0; ids.Count > 0; run++)
        {
            Assert(run < 20, "the batch goes on");
            var request = TrashBatch(action, ids, target);
            var preview = host.RunPanelRpc(request);
            Assert((int)preview["readyCount"] == ids.Count, "all ready " + SimpleJson.SerializeObject(preview, false));
            var reply = host.RunPanelRpc(ApplyOf(request, preview));
            Assert(SimpleJson.GetBool(reply, "applied", false) && SimpleJson.GetBool(reply, "settled", false) &&
                BatchRows(reply).All(r => (string)r["status"] == "applied" || (string)r["status"] == "deferred"), "progress " + SimpleJson.SerializeObject(reply, false));
            ids = BatchRows(reply).Where(r => (string)r["status"] == "deferred").Select(r => uint.Parse((string)r["id"])).ToList();
            Assert(SimpleJson.GetBool(reply, "partial", false) == ids.Count > 0, "partial means that something is left");
        }
    }

    private static void TestItemTrashBatch(string root)
    {
        using var host = WorkflowEmptyWorld(root, "item-trash-batch", out _, c => c.CheckpointIntervalSeconds = 3600);
        var db = host.Database;
        Vector3 shore = NearSunspire(20);
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        Guid anna = ship.OriginalOwnerPlayerId;
        host.Sessions.ById.Add(29, new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = anna, Stage = PeerJoinStage.Playing });
        TrashCrate(db, 100, shore); TrashCrate(db, 101, Vector3.zero, 100); TrashCrate(db, 102, Vector3.zero, 101);
        void Hold(uint id) { var held = TrashCrate(db, id, shore); held.Placement = ItemPlacementKind.PlayerHand; held.HolderPlayerId = anna; }
        Hold(103); TrashCrate(db, 104, Vector3.zero, 103);

        // 102 lies in 101, which is not chosen, which lies in 100.
        var request = TrashBatch("trash", new uint[] { 100, 102, 103, 104 });
        var preview = host.RunPanelRpc(request);
        Assert((int)preview["readyCount"] == 2 && (string)preview["confirmText"] == "" && !(bool)preview["requiresBackup"], "two of four " +
            SimpleJson.SerializeObject(preview, false));
        Assert(((List<Row>)preview["rows"]).Single(r => (string)r["id"] == "104")["blocked"] is string[] why && why.SequenceEqual(new[] { "held_online" }),
            "what lies in a blocked crate stays for the same reason");
        ulong before = db.LastOperationId;
        var apply = ApplyOf(request, preview);
        var reply = host.RunPanelRpc(apply);
        Assert(BatchStatus(reply, 100) == "applied" && BatchStatus(reply, 102) == "covered_by_parent" && BatchStatus(reply, 103) == "skipped" &&
            BatchStatus(reply, 104) == "skipped" && SimpleJson.GetBool(reply, "settled", false) && !SimpleJson.GetBool(reply, "partial", false), "one result each " +
            SimpleJson.SerializeObject(reply, false));
        Assert(db.LastOperationId == before + 1 && TrashEntries(host).Count == 1 && (int)TrashEntries(host)[0]["count"] == 3, "one record");
        Assert(db.Items[103].Placement == ItemPlacementKind.PlayerHand && db.Items[104].Placement == ItemPlacementKind.Container, "the held one stays");
        Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false) && db.LastOperationId == before + 1 && TrashEntries(host).Count == 1, "repeat is a no-op");

        // One item under two spellings is one item, and a loop has no outermost item to hide behind.
        TrashCrate(db, 120, shore); TrashCrate(db, 121, shore, 122); TrashCrate(db, 122, shore, 121);
        request = TrashBatch("trash", new uint[] { 120, 121, 122 });
        ((List<object>)request["ids"]).Add("0120");
        reply = host.RunPanelRpc(ApplyOf(request, host.RunPanelRpc(request)));
        Assert((int)reply["appliedCount"] == 1 && BatchRows(reply).Count == 3 && BatchStatus(reply, 121) == "skipped" && TrashEntries(host).Count == 2, "once " +
            SimpleJson.SerializeObject(reply, false));

        // A changed item sends the admin back to the preview, and nothing is thrown away.
        TrashCrate(db, 110, shore); TrashCrate(db, 111, shore);
        request = TrashBatch("trash", new uint[] { 110, 111 });
        preview = host.RunPanelRpc(request);
        db.Items[111].ItemRevision++;
        Assert(RpcError(host.RunPanelRpc(ApplyOf(request, preview))) == "conflict" && db.Items[110].Placement == ItemPlacementKind.WorldShore, "all or nothing");

        // Only as many as there is room for.
        AdminItemTrash.Write(db, Enumerable.Range(0, AdminItemTrash.MaxRows - 1).Select(i => new AdminItemTrash.Entry { Id = Guid.NewGuid(),
            Rows = new[] { new ItemRecord { ItemId = (uint)(50000 + i), PrefabIndex = 53 } } }).ToList());
        preview = host.RunPanelRpc(request);
        Assert((int)preview["readyCount"] == 1 && ((List<Row>)preview["rows"]).Count(r => r["blocked"] is string[] b && b.SequenceEqual(new[] { "trash_full" })) == 1, "one place");
        AdminItemTrash.Write(db, new List<AdminItemTrash.Entry>());

        // Ten things on a pier, each on its own place.
        var ten = Enumerable.Range(200, 10).Select(i => (uint)i).ToList();
        foreach (uint id in ten) TrashCrate(db, id, shore);
        FinishBatch(host, "move", ten, ToSunspire);
        for (int i = 0; i < ten.Count; i++)
            for (int j = 0; j < i; j++)
            {
                Vector3 gap = db.Items[ten[i]].LocalPos - db.Items[ten[j]].LocalPos;
                Assert(gap.x * gap.x + gap.z * gap.z >= .55f * .55f, "separate places");
            }
        Assert((db.Items[200].LocalPos - shore).magnitude > 10, "moved");

        // A crate and what lies in it move as one.
        TrashCrate(db, 300, shore); TrashCrate(db, 301, Vector3.zero, 300);
        request = TrashBatch("move", new uint[] { 300, 301 }, new Row { ["kind"] = "vessel_deck", ["vesselId"] = ship.VesselId.ToString("N") });
        reply = host.RunPanelRpc(ApplyOf(request, host.RunPanelRpc(request)));
        Assert(BatchStatus(reply, 301) == "covered_by_parent" && db.Items[301].ParentItemId == 300 && db.Items[300].VesselId == ship.VesselId, "still inside");

        // A new owner for ten. Without "with its content" what lies inside is a thing of its own.
        var toAnna = new Row { ["accessMode"] = "personal", ["ownerPlayerId"] = anna.ToString("N") };
        FinishBatch(host, "set-owner", ten, toAnna);
        Assert(ten.All(id => db.Items[id].OwnerPlayerId == anna && db.Items[id].AccessMode == ItemAccessMode.Personal), "ten owners");
        FinishBatch(host, "set-owner", new List<uint> { 300, 301 }, toAnna);
        Assert(db.Items[300].OwnerPlayerId == anna && db.Items[301].OwnerPlayerId == anna, "both");
        request = TrashBatch("set-owner", new uint[] { 300, 301 }, new Row { ["accessMode"] = "public", ["applyToChildren"] = true });
        reply = host.RunPanelRpc(ApplyOf(request, host.RunPanelRpc(request)));
        Assert(BatchStatus(reply, 301) == "covered_by_parent" && db.Items[301].AccessMode == ItemAccessMode.Public, "with its content");

        // Large world: one look at all items, and all fifty go at once.
        for (uint id = 100000; id < 120000; id++) TrashCrate(db, id, shore);
        request = TrashBatch("trash", Enumerable.Range(100000, 50).Select(i => (uint)i));
        int builds = ItemGraphAnalyzer.Builds;
        preview = host.RunPanelRpc(request);
        Assert(ItemGraphAnalyzer.Builds == builds + 1, "one graph for a preview, not " + (ItemGraphAnalyzer.Builds - builds));
        reply = host.RunPanelRpc(ApplyOf(request, preview));
        Assert(ItemGraphAnalyzer.Builds == builds + 2 && (int)reply["appliedCount"] == 50 && TrashEntries(host).Count == 50, "one graph for an apply, all fifty gone");

        // Regression: batch fingerprint includes per-item blocked state (unblocking a trash_full item between preview and apply conflicts).
        TrashCrate(db, 2001, shore); TrashCrate(db, 2002, shore);
        AdminItemTrash.Write(db, Enumerable.Range(0, AdminItemTrash.MaxRows - 1).Select(i => new AdminItemTrash.Entry { Id = Guid.NewGuid(),
            Rows = new[] { new ItemRecord { ItemId = (uint)(60000 + i), PrefabIndex = 53 } } }).ToList());
        var toctou = TrashBatch("trash", new uint[] { 2001, 2002 });
        var toctouPrev = host.RunPanelRpc(toctou);
        Assert((int)toctouPrev["readyCount"] == 1, "only 2001 ready while trash has 1 slot");
        AdminItemTrash.Write(db, new List<AdminItemTrash.Entry>()); // trash freed; 2002 becomes unblocked without changing ItemRevision
        Assert(RpcError(host.RunPanelRpc(ApplyOf(toctou, toctouPrev))) == "conflict", "unblocking between preview and apply must conflict");
        Assert(db.Items[2001].Placement != ItemPlacementKind.Tombstone && db.Items[2002].Placement != ItemPlacementKind.Tombstone, "conflict leaves batch untouched");

        // Regression: bound mission crate owned by another crew is still protected from trash.
        var crewA = MissionTeam(db, true, out _, out _);
        var crewB = MissionTeam(db, false, out _, out _);
        TakeMission(host, crewA, MissionOf(db, 1, 1), shore, 2100);
        ItemAccessPolicyEngine.SetAccess(db.Items[2100], ItemAccessMode.Crew, crewB.CrewId);
        Assert(Blocks(host.RunPanelRpc(TrashItem(2100))).Contains("mission"), "cross-crew bound mission crate cannot be trashed");
        db.Items[2100].MissionIndex = -1;
        Assert(Blocks(WorldServerHost.DispatchBuiltInAdminRpc(db, null, host.Config,
            new Row(TrashItem(2100)) { ["action"] = "delete" })).Contains("mission"), "the durable freight list protects a crate with a lost slot");

        // A root with a missing parent and too many children can only be removed alone.
        // The grandchild sorts before both ancestors, but belongs to exactly one trash entry.
        TrashCrate(db, 3200, shore, 999999);
        TrashCrate(db, 3100, shore, 3200);
        TrashCrate(db, 3000, shore, 3100);
        for (uint id = 3300; id < 3365; id++) TrashCrate(db, id, shore, 3200);
        request = TrashBatch("set-owner", new uint[] { 3200, 3364 }, new Row { ["accessMode"] = "public", ["applyToChildren"] = true });
        Assert((int)host.RunPanelRpc(request)["readyCount"] == 0, "a partial tree cannot be reassigned");
        request = TrashBatch("trash", new uint[] { 3000, 3100, 3200 });
        preview = host.RunPanelRpc(request);
        Assert((int)preview["affectedCount"] == 3 && (int)preview["readyCount"] == 3, "three distinct items");
        reply = host.RunPanelRpc(ApplyOf(request, preview));
        Assert(BatchStatus(reply, 3000) == "covered_by_parent" && AdminItemTrash.Read(db)
            .SelectMany(e => e.Rows).Count(i => i.ItemId == 3000) == 1, "no duplicate after restoring both entries");

        var offline = new WorldDatabase { IsNewWorld = true };
        var cfg = new ServerConfig { OwnerBoundFinancedCargo = true };
        _ = new ServerModCompatCoordinator(offline, cfg);
        TrashCrate(offline, 1, shore);
        Assert(Blocks(WorldServerHost.DispatchBuiltInAdminRpc(offline, null, cfg, TrashItem(1))).Length == 0,
            "offline warnings use the same loan book as the eligibility check");

        string folder = Path.Combine(root, "offline-admin-catalogs");
        Directory.CreateDirectory(folder);
        WriteCarrierBackupFixture(folder);
        string trade = Path.Combine(folder, CargoTradeCatalog.FileName);
        WriteTradeBackupFixture(trade);
        var plain = new WorldDatabase();
        var options = new ServerConfig { AuthoritativeCargoTrade = true, AuthoritativeCargoCarrierFees = true };
        plain.Sidecars[CargoTradeCatalog.PinKey] = System.Text.Encoding.ASCII.GetBytes(CargoTradeCatalog.Read(trade).Digest);
        plain.Sidecars[CargoCarrierFeeCatalog.PinKey] = System.Text.Encoding.ASCII.GetBytes(
            CargoCarrierFeeCatalog.Read(Path.Combine(folder, CargoCarrierFeeCatalog.FileName)).Digest);
        plain.ReadOfflineAdminCatalogs(folder);
        Assert(plain.OfflineTradeWithoutCredit, "a pinned trade catalog need not enable credit");
        var cart = TrashCrate(plain, 1, shore);
        string[] CartBlocks(int slot)
        {
            cart.SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + slot);
            return Blocks(WorldServerHost.DispatchBuiltInAdminRpc(plain, null, options, TrashItem(1)));
        }
        Assert(CartBlocks(5).Contains("carrier") && !CartBlocks(6).Contains("carrier"), "only the pinned cart is managed offline");
        var plainCrew = MissionTeam(plain, true, out _, out _);
        plainCrew.SavedMissions.Add(MissionOf(plain, 1, 1));
        var settle = Settle(MissionId(plainCrew, 1));
        bool CreditBlocked() => Blocks(WorldServerHost.DispatchBuiltInAdminRpc(plain, null, options, settle)).Contains("mod_rules");
        Assert(!CreditBlocked(), "no credit guard for trade alone");
        plain.ReadOfflineAdminCatalogs(Path.Combine(folder, "missing"));
        Assert(CreditBlocked() && CartBlocks(6).Contains("carrier"), "a missing catalog cannot reuse an earlier exemption");
    }

    private static void TestBrokenDeleteBatch(string root)
    {
        var cfg = new ServerConfig { WorldId = "broken-delete", Port = 0 };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new NullTransport(), cfg,
            prelockedCheckpoints: null, offlineMaintenanceMode: true);
        var db = host.Database;
        TrashCrate(db, 5000, Vector3.zero, 999999);
        for (uint id = 4000; id < 4064; id++) TrashCrate(db, id, Vector3.zero, 5000);
        var request = TrashBatch("delete", new uint[] { 4000, 5000 });
        var preview = host.RunPanelRpc(request);
        var apply = ApplyOf(request, preview);
        apply["backupId"] = "before.zip";
        apply["confirm"] = preview["confirmText"];
        var result = host.RunPanelRpc(apply);
        Assert(BatchStatus(result, 4000) == "applied" && BatchStatus(result, 5000) == "skipped" &&
            db.Items[4001].Placement == ItemPlacementKind.Container, "a repaired tree cannot expand a confirmed root-only delete");
    }

    private static void TestItemTrashEmpty(string root)
    {
        string world;
        Row empty = new Row { ["entity"] = "trash", ["mode"] = "preview", ["action"] = "empty" };
        ServerConfig cfg;
        using (var host = WorkflowEmptyWorld(root, "item-trash-empty", out cfg))
        {
            world = Path.Combine(root, "item-trash-empty");
            TrashCrate(host.Database, 100, NearSunspire(20)); TrashCrate(host.Database, 101, Vector3.zero, 100); TrashCrate(host.Database, 102, NearSunspire(20));
            RescueApply(host, TrashBatch("trash", new uint[] { 100, 102 }), host.RunPanelRpc(TrashBatch("trash", new uint[] { 100, 102 })));
            Assert(RpcError(host.RunPanelRpc(empty)) == "offlineOnly", "not while people play");
        }
        var preview = WorldServerHost.OfflineVesselAdmin(world, cfg, empty);
        Assert((int)preview["entries"] == 2 && (int)preview["affectedCount"] == 3 && (bool)preview["requiresBackup"] && (bool)preview["offlineOnly"] &&
            (string)preview["confirmText"] == "DELETE" && Blocks(preview).Length == 0, "what goes for good " + SimpleJson.SerializeObject(preview, false));
        Row Ask(string confirm, string backup)
        {
            var apply = ApplyOf(empty, preview);
            apply["confirm"] = confirm; apply["backupId"] = backup;
            return apply;
        }
        Assert(RpcError(WorldServerHost.OfflineVesselAdmin(world, cfg, Ask("", "b.zip"))) == "conflict", "typed word");
        Assert(RpcError(WorldServerHost.OfflineVesselAdmin(world, cfg, Ask("DELETE", ""))) == "backupRequired", "backup");
        var last = Ask("DELETE", "b.zip");
        Assert(SimpleJson.GetBool(WorldServerHost.OfflineVesselAdmin(world, cfg, last), "applied", false), "empty");
        Assert(SimpleJson.GetBool(WorldServerHost.OfflineVesselAdmin(world, cfg, last), "applied", false), "repeat is a no-op");
        Assert(Blocks(WorldServerHost.OfflineVesselAdmin(world, cfg, empty)).SequenceEqual(new[] { "none_ready" }), "nothing left");
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(!host.Database.Sidecars.ContainsKey(AdminItemTrash.Key) && host.Database.Items[100].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[101].Placement == ItemPlacementKind.Tombstone, "the record is gone, the numbers stay used");
            // The same record after a crash.
            TrashCrate(host.Database, 200, NearSunspire(20));
            RescueApply(host, TrashItem(200), host.RunPanelRpc(TrashItem(200)));
            host.Economy.CommitAdminItemTrashEmpty(Guid.NewGuid().ToString("N"), "fp", WorkflowNow, AdminItemTrash.Read(host.Database).Select(e => e.Id).ToArray());
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(TrashEntries(host).Count == 0 && host.Database.Items[200].Placement == ItemPlacementKind.Tombstone, "replayed");
    }
}
