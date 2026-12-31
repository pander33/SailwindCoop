using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static void TestWorldAdminStages3to5(string tempRoot)
    {
        TestA1A2A3AndCatalog(tempRoot);
        TestStage3aItemInspectorAndGraph(tempRoot);
        TestStage3bItemMoveAndOwnership(tempRoot);
        TestStage3cOfflineHardDeleteAndCompatPrune(tempRoot);
        TestStage4SweepBatchAndSyncCheckpoint(tempRoot);
        TestStage5HousesPlayersTransferAndDice(tempRoot);
        TestReviewCycle1Regressions(tempRoot);
    }

    private static void TestA1A2A3AndCatalog(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-a1-a2-a3");
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, ItemCatalogService.OverrideFileName),
            "{\"items\":[{\"prefabIndex\":999,\"name\":\"Custom Astrolabe\",\"category\":\"navigation\",\"isContainer\":false}]}");

        var cfg = new ServerConfig { WorldId = "wa-caps-world", Port = 0, CrewMode = "solo_teams" };
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            // A1: Reserved actions cannot be registered by plugins
            bool threw = false;
            try
            {
                host.PanelExtensions.RegisterRpcHandler(new PanelRpcRegistration
                {
                    PluginGuid = "com.test.shadow",
                    ActionName = "delete",
                    Handler = _ => new Row { ["hijacked"] = true },
                });
            }
            catch (InvalidOperationException) { threw = true; }
            Assert(threw, "A1: plugin must not register reserved action 'delete'");

            // Even if someone calls internal RegisterPanelRpcHandler directly, built-in entity routing wins!
            host.RegisterPanelRpcHandler("delete", _ => new Row { ["hijacked"] = true });
            host.RegisterPanelRpcHandler("my_custom_ping", _ => new Row { ["pong"] = true });

            var pingRes = host.RunPanelRpc(new Row { ["action"] = "my_custom_ping" });
            Assert(SimpleJson.GetBool(pingRes, "pong", false), "Non-reserved plugin RPC must still work");

            var shadowRes = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "list" });
            Assert(!shadowRes.ContainsKey("hijacked") && shadowRes.ContainsKey("rows"), "A1: entity=item must route to built-in ItemAdmin");

            var reservedDirect = host.RunPanelRpc(new Row { ["action"] = "delete" });
            Assert(!reservedDirect.ContainsKey("hijacked"), "A1: reserved action name must not invoke custom handler");

            // A2: PanelStatus advertises vesselAdminVersion=2 and worldAdminCapabilities
            var status = host.BuildPanelStatusObject("running", 7777, 10, "0.13.0");
            Assert(SimpleJson.GetInt(status, "vesselAdminVersion", 0) == 2, "A2: vesselAdminVersion must be 2");
            Assert(status.TryGetValue("worldAdminCapabilities", out object capsObj) && capsObj is List<string> caps &&
                   caps.Contains("items.inspect") && caps.Contains("items.move") && caps.Contains("items.delete.offline") &&
                   caps.Contains("vessels.purge.offline") && caps.Contains("sweep.preview") && caps.Contains("batch.v1") &&
                   caps.Contains("houses.v1") && caps.Contains("players.evacuate") && caps.Contains("dice.close"),
                "A2: worldAdminCapabilities missing expected flags");

            // ItemCatalogService embedded + override + fallback
            Assert(host.ItemCatalog.DescribeItem(1) == "Salmon", "Catalog must load embedded vanilla good #1");
            Assert(host.ItemCatalog.DescribeItem(999) == "Custom Astrolabe", "Catalog must apply world override");
            Assert(host.ItemCatalog.DescribeItem(88888) == "Prefab #88888", "Catalog must fall back to Prefab #N");
        }
    }

    private static void TestStage3aItemInspectorAndGraph(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-stage3a");
        var cfg = new ServerConfig { WorldId = "wa-3a", Port = 0, CrewMode = "solo_teams" };
        Guid aliceId = Guid.NewGuid();
        Guid vActiveId, vStoredId;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            var alice = db.GetOrCreatePlayer(aliceId, "Alice", "");
            var vActive = db.Vessels.Values.First();
            vActiveId = vActive.VesselId;
            vActive.OwnerCrewId = alice.CrewId;
            vActive.OriginalOwnerPlayerId = aliceId;

            vStoredId = Guid.NewGuid();
            var vStored = new VesselRecord
            {
                VesselId = vStoredId, BoatIndex = 1005, PrefabIndex = 20,
                OwnerCrewId = alice.CrewId, OriginalOwnerPlayerId = aliceId,
                StorageKind = 2, RealPos = new Vector3(10, 0, 10),
            };
            db.Vessels[vStoredId] = vStored;
            db.VesselByBoatIndex[1005] = vStoredId;

            // 1. Deck crate + 2 nested levels
            db.Items[100] = new ItemRecord { ItemId = 100, PrefabIndex = 1, Placement = ItemPlacementKind.VesselDeck, VesselId = vActiveId, LocalPos = new Vector3(0, 1, 0) };
            db.Items[101] = new ItemRecord { ItemId = 101, PrefabIndex = 2, Placement = ItemPlacementKind.Container, VesselId = vActiveId, ParentItemId = 100 };
            db.Items[102] = new ItemRecord { ItemId = 102, PrefabIndex = 3, Placement = ItemPlacementKind.Container, VesselId = vActiveId, ParentItemId = 101 };
            // 2. Stored vessel item
            db.Items[103] = new ItemRecord { ItemId = 103, PrefabIndex = 5, Placement = ItemPlacementKind.VesselDeck, VesselId = vStoredId };
            // 3. A native cart ID is not a market ID. Gold Rock's cart is 1, but its market is 0.
            Assert(WorldPortCatalog.TryGetPort(0, out var goldRock), "Gold Rock market is catalogued");
            Vector3 cart = new Vector3(goldRock.X + 32f, 4f, goldRock.Z - 14f);
            db.Items[104] = new ItemRecord { ItemId = 104, PrefabIndex = 10, Placement = ItemPlacementKind.WorldShore,
                SceneKey = "inv:101", LocalPos = cart };
            db.Items[113] = new ItemRecord { ItemId = 113, PrefabIndex = 10, Placement = ItemPlacementKind.WorldShore,
                SceneKey = "inv:101", LocalPos = new Vector3(0f, 3f, -250f) };
            db.Items[114] = new ItemRecord { ItemId = 114, PrefabIndex = 10, Placement = ItemPlacementKind.WorldShore,
                SceneKey = "inv:101" };
            // 4. House item parent:201
            db.Items[105] = new ItemRecord { ItemId = 105, PrefabIndex = 11, Placement = ItemPlacementKind.WorldShore, SceneKey = "parent:201" };
            // 5. Offline hand + belt + tombstone
            db.Items[106] = new ItemRecord { ItemId = 106, PrefabIndex = 12, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = aliceId };
            db.Items[107] = new ItemRecord { ItemId = 107, PrefabIndex = 13, Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = aliceId };
            alice.BeltItemIds[0] = 107;
            db.Items[108] = new ItemRecord { ItemId = 108, PrefabIndex = 14, Placement = ItemPlacementKind.Tombstone, TombstoneReason = "Sold" };
            // 6. Anomalies: cycle (109<->110), missing parent (111), NaN pose (112)
            db.Items[109] = new ItemRecord { ItemId = 109, PrefabIndex = 20, Placement = ItemPlacementKind.Container, ParentItemId = 110 };
            db.Items[110] = new ItemRecord { ItemId = 110, PrefabIndex = 20, Placement = ItemPlacementKind.Container, ParentItemId = 109 };
            db.Items[111] = new ItemRecord { ItemId = 111, PrefabIndex = 21, Placement = ItemPlacementKind.Container, ParentItemId = 99999 };
            db.Items[112] = new ItemRecord { ItemId = 112, PrefabIndex = 22, Placement = ItemPlacementKind.WorldShore, LocalPos = new Vector3(float.NaN, 0, 0) };
            db.NextItemId = 200;

            host.ExecuteAdminCommand("save");

            var liveAll = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "list" });
            Assert(SimpleJson.GetInt(liveAll, "total", 0) == 14, "Default item list excludes tombstone (14 active)");
            var liveCart = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "list", ["filters"] = new Row { ["placement"] = "warehouse" } });
            var cartRows = ((List<Row>)liveCart["rows"]).ToDictionary(r => Convert.ToInt32(r["id"]));
            Assert(cartRows.Count == 3 && cartRows.Values.All(r => SimpleJson.GetString(r, "locationKind", "") == "PortWarehouse"),
                "existing warehouse filter and location kind still find all carts");
            Assert(SimpleJson.GetInt(cartRows[104], "cargoCarrierId", -1) == 1 &&
                SimpleJson.GetInt(cartRows[104], "portId", -1) == 0 &&
                SimpleJson.GetString(cartRows[104], "portName", "") == "Gold Rock City" &&
                Convert.ToSingle(cartRows[104]["x"]) == cart.x && Convert.ToSingle(cartRows[104]["y"]) == cart.y &&
                Convert.ToSingle(cartRows[104]["z"]) == cart.z,
                "cart position and nearby market must derive from the shore pose, not market with matching numeric ID");
            Assert(SimpleJson.GetInt(cartRows[113], "portId", -1) == -1 && cartRows[113]["x"] != null &&
                SimpleJson.GetInt(cartRows[114], "portId", -1) == -1 && cartRows[114]["x"] == null,
                "distant and unlocated carts must not list a market or invent coordinates");

            var liveStored = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "list", ["filters"] = new Row { ["storage"] = "stored_only" } });
            Assert(SimpleJson.GetInt(liveStored, "total", 0) == 1, "stored_only must return quarantined vessel item #103");

            var liveAnom = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "list", ["filters"] = new Row { ["anomaliesOnly"] = true } });
            Assert(SimpleJson.GetInt(liveAnom, "total", 0) >= 5, "anomaliesOnly must find offline_hand, cycle x2, missing_parent, non_finite_pose");

            var liveDetail = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "detail", ["id"] = "102" });
            var parents = (List<Row>)liveDetail["parentChain"];
            Assert(parents.Count == 2 && Convert.ToUInt32(parents[0]["id"]) == 101 && Convert.ToUInt32(parents[1]["id"]) == 100,
                "Detail for #102 must return full parentChain [101, 100]");
        }

        // Offline inspection must match live without writing WAL or checkpoints
        var offlineList = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row { ["entity"] = "item", ["mode"] = "list" });
        Assert(SimpleJson.GetInt(offlineList, "total", 0) == 14, "Offline item list must match live total=14");
        var offlineCart = (Row)WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "item", ["mode"] = "detail", ["id"] = "104",
        })["item"];
        Assert(SimpleJson.GetInt(offlineCart, "cargoCarrierId", -1) == 1 &&
            SimpleJson.GetInt(offlineCart, "portId", -1) == 0 &&
            SimpleJson.GetString(offlineCart, "portName", "") == "Gold Rock City",
            "offline inspection uses the same independent cart and market identities");
        var offlineDetail = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row { ["entity"] = "item", ["mode"] = "detail", ["id"] = "105" });
        var itemObj = (Row)offlineDetail["item"];
        Assert(SimpleJson.GetString(itemObj, "locationKind", "") == "House" && SimpleJson.GetInt(itemObj, "houseSceneIndex", 0) == 201,
            "House item parent:201 must classify as House #201");
    }

    private static void TestStage3bItemMoveAndOwnership(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-stage3b");
        var cfg = new ServerConfig { WorldId = "wa-3b", Port = 0, CrewMode = "solo_teams" };
        Guid aliceId = Guid.NewGuid(), bobId = Guid.NewGuid();
        Guid vStoredId = Guid.NewGuid();
        using (var host = new WorldServerHost(world, new CapturingTransport(), cfg))
        {
            var db = host.Database;
            var alice = db.GetOrCreatePlayer(aliceId, "Alice", "");
            var bob = db.GetOrCreatePlayer(bobId, "Bob", "");
            var vActive = db.Vessels.Values.First();
            vActive.OwnerCrewId = alice.CrewId;

            db.Vessels[vStoredId] = new VesselRecord
            {
                VesselId = vStoredId, BoatIndex = 1010, PrefabIndex = 20,
                OwnerCrewId = bob.CrewId, OriginalOwnerPlayerId = bobId,
                StorageKind = 2, RealPos = new Vector3(50, 0, 50),
            };
            db.VesselByBoatIndex[1010] = vStoredId;

            // 3-level crate on quarantined vessel (foreign cargo unlock scenario!)
            db.Items[500] = new ItemRecord { ItemId = 500, PrefabIndex = 1, Placement = ItemPlacementKind.VesselDeck, VesselId = vStoredId, OwnerPlayerId = aliceId, AccessMode = ItemAccessMode.Personal };
            db.Items[501] = new ItemRecord { ItemId = 501, PrefabIndex = 2, Placement = ItemPlacementKind.Container, VesselId = vStoredId, ParentItemId = 500 };
            db.Items[502] = new ItemRecord { ItemId = 502, PrefabIndex = 3, Placement = ItemPlacementKind.Container, VesselId = vStoredId, ParentItemId = 501 };
            // Mission item
            db.Items[503] = new ItemRecord { ItemId = 503, PrefabIndex = 20, Placement = ItemPlacementKind.VesselDeck, VesselId = vActive.VesselId, MissionIndex = 0 };
            db.NextItemId = 600;
            host.ExecuteAdminCommand("save");

            // 1. Block moving into stored vessel
            var blockedPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "preview", ["action"] = "move", ["id"] = "503",
                ["target"] = new Row { ["kind"] = "vessel_deck", ["vesselId"] = vStoredId.ToString("N") },
            });
            Assert(((string[])blockedPrev["blocked"]).Contains("target_stored"), "Moving into stored vessel must be blocked");

            // 2. Block moving container into its own descendant (cycle)
            var cyclePrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "preview", ["action"] = "move", ["id"] = "500",
                ["target"] = new Row { ["kind"] = "container", ["parentItemId"] = 502 },
            });
            Assert(((string[])cyclePrev["blocked"]).Contains("cycle"), "Moving container into descendant must be blocked with cycle");

            // 3. Block SetOwner on active mission cargo
            var missionPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "preview", ["action"] = "set-owner", ["id"] = "503",
                ["target"] = new Row { ["accessMode"] = "public" },
            });
            Assert(((string[])missionPrev["blocked"]).Contains("mission"), "SetOwner on mission cargo must be blocked");

            // 4. Move 3-level crate FROM stored vessel TO Port Pier #0 (Al'Ankh)
            var movePrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "preview", ["action"] = "move", ["id"] = "500",
                ["target"] = new Row { ["kind"] = "port_pier", ["portId"] = 0 },
            });
            Assert(((string[])movePrev["blocked"]).Length == 0, "Move from stored vessel to pier must be allowed");
            string op1 = Guid.NewGuid().ToString("N");
            var moveApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "apply", ["action"] = "move", ["id"] = "500",
                ["target"] = new Row { ["kind"] = "port_pier", ["portId"] = 0 },
                ["operationId"] = op1, ["fingerprint"] = SimpleJson.GetString(movePrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(moveApply, "applied", false), "Move apply must succeed");
            Assert(db.Items[500].Placement == ItemPlacementKind.WorldShore && db.Items[500].VesselId == Guid.Empty, "Root #500 must be WorldShore");
            Assert(db.Items[501].VesselId == Guid.Empty && db.Items[502].VesselId == Guid.Empty, "Descendants must clear VesselId");
            Assert(db.Items[500].ItemRevision >= 2 && db.Items[502].ItemRevision >= 2, "ItemRevision must increment on move");

            // 5. SetOwner on #500 with applyToChildren=true
            var ownPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "preview", ["action"] = "set-owner", ["id"] = "500",
                ["target"] = new Row { ["accessMode"] = "crew", ["ownerCrewId"] = bob.CrewId.ToString("N"), ["applyToChildren"] = true },
            });
            Assert(((string[])ownPrev["blocked"]).Length == 0, "SetOwner preview must pass");
            string op2 = Guid.NewGuid().ToString("N");
            var ownApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "item", ["mode"] = "apply", ["action"] = "set-owner", ["id"] = "500",
                ["target"] = new Row { ["accessMode"] = "crew", ["ownerCrewId"] = bob.CrewId.ToString("N"), ["applyToChildren"] = true },
                ["operationId"] = op2, ["fingerprint"] = SimpleJson.GetString(ownPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(ownApply, "applied", false), "SetOwner apply must succeed");
            Assert(db.Items[502].AccessMode == ItemAccessMode.Crew && db.Items[502].OwnerCrewId == bob.CrewId, "Child #502 must inherit Crew owner");
        }

        // Crash-recovery replay verification (no shutdown checkpoint written after SetOwner; WAL replays both!)
        using (var reopened = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(reopened.Database.Items[500].Placement == ItemPlacementKind.WorldShore, "WAL replay must preserve AdminItemMove");
            Assert(reopened.Database.Items[502].AccessMode == ItemAccessMode.Crew && reopened.Database.Items[502].OwnerCrewId == bobId == false, "WAL replay sanity");
            Assert(reopened.Database.Items[502].AccessMode == ItemAccessMode.Crew, "WAL replay must preserve AdminItemMove SetOwner");
        }
    }

    private static void TestStage3cOfflineHardDeleteAndCompatPrune(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-stage3c");
        var cfg = new ServerConfig { WorldId = "wa-3c", Port = 0, CrewMode = "solo_teams" };
        Guid aliceId = Guid.NewGuid();
        Guid cloneTrashId = Guid.NewGuid();
        Guid sceneTrashId;
        int aliceInitialGold;

        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            var alice = db.GetOrCreatePlayer(aliceId, "Alice", "");
            alice.Currencies[0] = 500;
            aliceInitialGold = 500;

            var sceneHull = db.Vessels.Values.First();
            sceneTrashId = sceneHull.VesselId;
            sceneHull.StorageKind = 3; // Scene hull in trash - MUST NOT be purgeable!

            var cloneHull = new VesselRecord
            {
                VesselId = cloneTrashId, BoatIndex = 1020, PrefabIndex = 20,
                OwnerCrewId = alice.CrewId, OriginalOwnerPlayerId = aliceId,
                StorageKind = 3, PurchasePriceGold = 2500, RealPos = new Vector3(10, 0, 10),
            };
            db.Vessels[cloneTrashId] = cloneHull;
            db.VesselByBoatIndex[1020] = cloneTrashId;
            db.Crews[alice.CrewId].OwnedVesselIds.Add(cloneTrashId);

            // Standalone 3-level item tree for item.delete
            db.Items[700] = new ItemRecord { ItemId = 700, PrefabIndex = 1, Placement = ItemPlacementKind.WorldShore, LocalPos = new Vector3(5, 1, 5) };
            db.Items[701] = new ItemRecord { ItemId = 701, PrefabIndex = 2, Placement = ItemPlacementKind.Container, ParentItemId = 700 };
            db.Items[702] = new ItemRecord { ItemId = 702, PrefabIndex = 3, Placement = ItemPlacementKind.Container, ParentItemId = 701 };
            // Item attached to trashed clone #1020
            db.Items[703] = new ItemRecord { ItemId = 703, PrefabIndex = 4, Placement = ItemPlacementKind.VesselDeck, VesselId = cloneTrashId };
            db.NextItemId = 800;

            // Populate compat sidecar entries for #1020 and #700/#703
            var sender = new ModCompatSenderContext { SessionId = 1, NetId = 2, PlayerId = aliceId, IsPlaying = true, IsBubbleLeader = true, ModFeatures = ~ModFeatures.None };
            host.ModCompat.HandleModMessage(new BoatColorStateMsg { Key = "1020:hull", R = 1, G = 0, B = 0, A = 1 }, sender, null, null);
            host.ModCompat.HandleModMessage(new BoatColorStateMsg { Key = "vessel:" + cloneTrashId.ToString("N") + " trim", R = 1 }, sender, null, null);
            Assert(!ServerModCompatCoordinator.TryFindBoatNumber("vessel:1020abcde12345678901234567890123 hull", out _, out _, out _),
                "a numeric GUID prefix is not a boat slot");
            host.ModCompat.HandleModMessage(new AlarmClockStateMsg { Action = AlarmClockAction.Setting, InstanceId = 700, PrefabIndex = 1, Minute = 360, Enabled = true }, sender, null, null);
            host.ModCompat.HandleModMessage(new HookAttachmentMsg { Kind = HookAttachmentKind.Item, Attached = true, BoatIndex = 1020, HookId = 703, ItemId = 700 }, sender, null, null);

            // Live server MUST reject item.delete and vessel.purge with offlineOnly!
            var liveDel = host.RunPanelRpc(new Row { ["entity"] = "item", ["mode"] = "preview", ["action"] = "delete", ["id"] = "700" });
            Assert(SimpleJson.GetString(liveDel, "error", "") == "offlineOnly", "item.delete must be rejected live");
            var livePurge = host.RunPanelRpc(new Row { ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "purge", ["id"] = cloneTrashId.ToString("N") });
            Assert(SimpleJson.GetString(livePurge, "error", "") == "offlineOnly", "vessel.purge must be rejected live");

            host.ExecuteAdminCommand("save");
        }

        // Offline: scene hull (< 1000) in trash MUST be rejected with transition!
        var scenePurge = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "purge", ["id"] = sceneTrashId.ToString("N"),
        });
        Assert(SimpleJson.GetString(scenePurge, "error", "") == "transition", "Scene hull < 1000 must never be purgeable");

        // Offline item.delete 3-level tree
        var delPrev = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "item", ["mode"] = "preview", ["action"] = "delete", ["id"] = "700",
        });
        Assert(((string[])delPrev["blocked"]).Length == 0 && SimpleJson.GetBool(delPrev, "requiresBackup", false), "Offline item.delete preview must pass");
        string delOp = Guid.NewGuid().ToString("N");
        // Missing backupId must fail with backupRequired!
        var delNoBkp = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "item", ["mode"] = "apply", ["action"] = "delete", ["id"] = "700",
            ["operationId"] = delOp, ["fingerprint"] = SimpleJson.GetString(delPrev, "fingerprint", ""), ["confirm"] = "DELETE",
        });
        Assert(SimpleJson.GetString(delNoBkp, "error", "") == "backupRequired", "item.delete without backupId must return backupRequired");

        var delApply = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "item", ["mode"] = "apply", ["action"] = "delete", ["id"] = "700",
            ["operationId"] = delOp, ["fingerprint"] = SimpleJson.GetString(delPrev, "fingerprint", ""), ["confirm"] = "DELETE",
            ["backupId"] = "pre-cleanup-test.zip",
        });
        Assert(SimpleJson.GetBool(delApply, "applied", false) && SimpleJson.GetInt(delApply, "deleted", 0) == 3, "item.delete must delete all 3 nested items");

        // Offline vessel.purge clone #1020
        var purgePrev = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "purge", ["id"] = cloneTrashId.ToString("N"),
        });
        Assert(((string[])purgePrev["blocked"]).Length == 0 && SimpleJson.GetString(purgePrev, "confirmText", "") == "PURGE 1020",
            "Offline clone purge preview must pass and require PURGE 1020");
        string purgeOp = Guid.NewGuid().ToString("N");
        var purgeApply = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "vessel", ["mode"] = "apply", ["action"] = "purge", ["id"] = cloneTrashId.ToString("N"),
            ["operationId"] = purgeOp, ["fingerprint"] = SimpleJson.GetString(purgePrev, "fingerprint", ""),
            ["confirm"] = "PURGE 1020", ["backupId"] = "pre-cleanup-test2.zip",
        });
        Assert(SimpleJson.GetBool(purgeApply, "applied", false) && SimpleJson.GetBool(purgeApply, "purged", false), "Clone purge must succeed");

        // Verify persisted state: Tombstone items (NOT removed), clone gone, zero gold refund, compat pruned!
        using (var check = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = check.Database;
            Assert(!db.Vessels.ContainsKey(cloneTrashId) && !db.VesselByBoatIndex.ContainsKey(1020), "Purged clone must be removed from DB");
            Assert(db.Players[aliceId].Currencies[0] == aliceInitialGold, "Purge must NOT refund gold");
            Assert(db.Items[700].Placement == ItemPlacementKind.Tombstone &&
                   db.Items[701].Placement == ItemPlacementKind.Tombstone &&
                   db.Items[702].Placement == ItemPlacementKind.Tombstone &&
                   db.Items[703].Placement == ItemPlacementKind.Tombstone,
                "Deleted/purged items must be Tombstones, never raw-removed");
            // Check compat sidecar pruning
            var baselines = check.ModCompat.BuildBaselineMessages(~ModFeatures.None);
            Assert(!baselines.Any(b => b.Message is BoatColorStateMsg bc && bc.Key == "1020:hull"), "A6: compat:boatcolors must be pruned");
            Assert(!baselines.Any(b => b.Message is BoatColorStateMsg bc && bc.Key == "vessel:" + cloneTrashId.ToString("N") + " trim"),
                "A6: purging a vessel must remove its own paint");
            Assert(!baselines.Any(b => b.Message is AlarmClockStateMsg ac && ac.InstanceId == 700), "A6: compat:alarmclock must be pruned");
            Assert(!baselines.Any(b => b.Message is HookAttachmentMsg hk && hk.BoatIndex == 1020), "A6: compat:hookshangmore must be pruned");
        }
    }

    private static void TestStage4SweepBatchAndSyncCheckpoint(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-stage4");
        var cfg = new ServerConfig { WorldId = "wa-4", Port = 0, CrewMode = "solo_teams", StoreIdleStarterBoatAfterDays = 7 };
        Guid p1 = Guid.NewGuid(), p2 = Guid.NewGuid();
        Guid v1Id = Guid.NewGuid(), v2Id = Guid.NewGuid();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            long tenDaysAgo = DateTimeOffset.UtcNow.AddDays(-10).ToUnixTimeMilliseconds();
            long oneDayAgo = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
            var pr1 = db.GetOrCreatePlayer(p1, "OldSailor", ""); pr1.LastSeenUtcMs = tenDaysAgo;
            var pr2 = db.GetOrCreatePlayer(p2, "RecentSailor", ""); pr2.LastSeenUtcMs = oneDayAgo;
            WorldDatabase.GetRegionStarterSpec(0, out _, out Vector3 pierPos, out _, out _, out _, out _, out _, out _, out _, out _);

            db.Vessels[v1Id] = new VesselRecord
            {
                VesselId = v1Id, BoatIndex = 1030, PrefabIndex = 20, IsStarterVessel = true, StarterRegion = 0,
                OwnerCrewId = pr1.CrewId, OriginalOwnerPlayerId = p1, RealPos = pierPos,
            };
            db.VesselByBoatIndex[1030] = v1Id;
            db.Vessels[v2Id] = new VesselRecord
            {
                VesselId = v2Id, BoatIndex = 1031, PrefabIndex = 20, IsStarterVessel = true, StarterRegion = 0,
                OwnerCrewId = pr2.CrewId, OriginalOwnerPlayerId = p2, RealPos = pierPos,
            };
            db.VesselByBoatIndex[1031] = v2Id;
            host.ExecuteAdminCommand("save");

            // 1. Deterministic sweep preview -> make v2 eligible AFTER preview -> apply only sweeps v1!
            var swPrev = host.RunPanelRpc(new Row { ["entity"] = "sweep", ["mode"] = "preview" });
            var fixedIds = (List<string>)swPrev["ids"];
            Assert(fixedIds.Count == 1 && fixedIds[0] == v1Id.ToString("N"), "Sweep preview must select only eligible v1");
            pr2.LastSeenUtcMs = tenDaysAgo; // becomes eligible AFTER preview!
            string swOp = Guid.NewGuid().ToString("N");
            var swApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "sweep", ["mode"] = "apply",
                ["ids"] = fixedIds.Cast<object>().ToList(),
                ["operationId"] = swOp, ["fingerprint"] = SimpleJson.GetString(swPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(swApply, "applied", false) && SimpleJson.GetInt(swApply, "appliedCount", 0) == 1, "Sweep must apply 1 vessel");
            Assert(db.Vessels[v1Id].StorageKind == 1 && db.Vessels[v2Id].StorageKind == 0, "v2 must NOT be swept silently");

            // 2. Batch limit enforcement (> 10 vessels -> batchLimit)
            var tooMany = Enumerable.Range(0, 11).Select(_ => (object)Guid.NewGuid().ToString("N")).ToList();
            var limitRes = host.RunPanelRpc(new Row
            {
                ["entity"] = "batch", ["mode"] = "preview", ["action"] = "repair",
                ["ids"] = tooMany, ["target"] = new Row { ["entity"] = "vessel" },
            });
            Assert(SimpleJson.GetString(limitRes, "error", "") == "batchLimit", "Batch > 10 vessels must return batchLimit");

            // 3. Valid batch repair on 2 vessels
            db.Vessels[v2Id].HullDamage = 0.5f;
            var mainVessel = db.Vessels.Values.First(v => !v.IsStored && v.VesselId != v2Id);
            mainVessel.HullDamage = 0.4f;
            var bIds = new List<object> { mainVessel.VesselId.ToString("N"), v2Id.ToString("N") };
            var bPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "batch", ["mode"] = "preview", ["action"] = "repair",
                ["ids"] = bIds, ["target"] = new Row { ["entity"] = "vessel" },
            });
            Assert(SimpleJson.GetInt(bPrev, "readyCount", 0) == 2 && SimpleJson.GetString(bPrev, "confirmText", "") == "CONFIRM",
                "Batch preview of 2 vessels must require CONFIRM");
            string bOp = Guid.NewGuid().ToString("N");
            var bApply = ApplyLiveVesselBatch(host, "repair", bIds, bOp, bPrev);
            Assert(SimpleJson.GetBool(bApply, "applied", false) && !SimpleJson.GetBool(bApply, "partial", false) &&
                SimpleJson.GetInt(bApply, "appliedCount", 0) == 2, "Batch repair must apply both");
            Assert(mainVessel.HullDamage == 0f && db.Vessels[v2Id].HullDamage == 0f, "Both vessels must be repaired");

            // 4. Synchronous live checkpoint RPC (mode="checkpoint")
            long genBefore = host.Checkpoints.CurrentGeneration;
            var cpRes = host.RunPanelRpc(new Row { ["mode"] = "checkpoint" });
            Assert(SimpleJson.GetBool(cpRes, "ok", false) && SimpleJson.GetInt(cpRes, "generation", 0) > genBefore,
                "mode=checkpoint must synchronously write a new generation");
        }
    }

    // A live batch over its tick budget (a slow disk) defers the rest. Applied vessels have changed,
    // so the same operation continues with the fingerprint of a fresh preview.
    private static Row ApplyLiveVesselBatch(WorldServerHost host, string action, List<object> ids, string operation, Row preview)
    {
        Row Request(string mode) => new Row
        {
            ["entity"] = "batch", ["mode"] = mode, ["action"] = action,
            ["ids"] = ids, ["target"] = new Row { ["entity"] = "vessel" },
        };
        for (int run = 0; ; run++)
        {
            Row apply = Request("apply");
            apply["operationId"] = operation;
            apply["fingerprint"] = SimpleJson.GetString(preview, "fingerprint", "");
            apply["confirm"] = "CONFIRM";
            Row result = host.RunPanelRpc(apply);
            if (!SimpleJson.GetBool(result, "partial", false) || run == ids.Count) return result;
            preview = host.RunPanelRpc(Request("preview"));
        }
    }

    private static void TestStage5HousesPlayersTransferAndDice(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-stage5");
        var cfg = new ServerConfig { WorldId = "wa-5", Port = 0, CrewMode = "solo_teams" };
        Guid aliceId = Guid.NewGuid(), bobId = Guid.NewGuid();
        Guid transferVesselId;
        var capture = new CapturingTransport();
        using (var host = new WorldServerHost(world, capture, cfg))
        {
            var db = host.Database;
            var alice = db.GetOrCreatePlayer(aliceId, "Alice", "");
            var bob = db.GetOrCreatePlayer(bobId, "Bob", "");
            alice.Currencies[0] = 777;
            alice.BeltItemIds[0] = 900;
            db.Items[900] = new ItemRecord { ItemId = 900, PrefabIndex = 10, Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = aliceId };

            var vessel = db.Vessels.Values.First();
            transferVesselId = vessel.VesselId;
            vessel.OwnerCrewId = alice.CrewId;
            vessel.OriginalOwnerPlayerId = aliceId;
            db.Crews[alice.CrewId].OwnedVesselIds.Add(transferVesselId);
            alice.SupportKind = SupportAnchorKind.Vessel;
            alice.SupportVesselId = transferVesselId;
            alice.SupportBoatIndex = vessel.BoatIndex;

            // House 201 owned by Alice's crew
            db.OwnedHouses[201] = alice.CrewId;
            db.OwnedHouseOriginalBuyers[201] = aliceId;
            db.PersistHousesSidecar();

            // 1. House reassign -> Bob's crew, then unclaim
            var hPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "house", ["mode"] = "preview", ["action"] = "reassign", ["id"] = "201",
                ["target"] = new Row { ["crewId"] = bob.CrewId.ToString("N") },
            });
            string hOp = Guid.NewGuid().ToString("N");
            var hApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "house", ["mode"] = "apply", ["action"] = "reassign", ["id"] = "201",
                ["target"] = new Row { ["crewId"] = bob.CrewId.ToString("N") },
                ["operationId"] = hOp, ["fingerprint"] = SimpleJson.GetString(hPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(hApply, "applied", false), "House reassign must succeed");
            Assert(db.OwnedHouses[201] == bob.CrewId && db.OwnedHouseOriginalBuyers[201] == bobId, "House dual-dictionary must update together");

            var huPrev = host.RunPanelRpc(new Row { ["entity"] = "house", ["mode"] = "preview", ["action"] = "unclaim", ["id"] = "201" });
            string huOp = Guid.NewGuid().ToString("N");
            var huApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "house", ["mode"] = "apply", ["action"] = "unclaim", ["id"] = "201",
                ["operationId"] = huOp, ["fingerprint"] = SimpleJson.GetString(huPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(huApply, "applied", false) && !db.OwnedHouses.ContainsKey(201) && !db.OwnedHouseOriginalBuyers.ContainsKey(201),
                "House unclaim must clear both dictionaries");

            // 2. Player evacuate (non-destructive!)
            var session = new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = aliceId, Stage = PeerJoinStage.Playing };
            session.Routing.NetId = session.NetId;
            host.Sessions.ById.Add(session.SessionId, session);
            host.Sessions.ByNetId.Add(session.NetId, session);
            host.Sessions.OnlineByPlayerId.Add(aliceId, session.SessionId);
            var evPrev = host.RunPanelRpc(new Row { ["entity"] = "player", ["mode"] = "preview", ["action"] = "evacuate", ["id"] = aliceId.ToString("N"), ["port"] = 9 });
            string evOp = Guid.NewGuid().ToString("N");
            var evApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "player", ["mode"] = "apply", ["action"] = "evacuate", ["id"] = aliceId.ToString("N"), ["port"] = 9,
                ["operationId"] = evOp, ["fingerprint"] = SimpleJson.GetString(evPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(evApply, "applied", false), "Player evacuate must succeed");
            Assert(alice.SupportKind == SupportAnchorKind.Shore && alice.SupportVesselId == Guid.Empty && alice.Currencies[0] == 777 && alice.BeltItemIds[0] == 900,
                "Player evacuate must move anchor to shore while preserving money & belt");

            var landing = capture.Sent.Where(x => x.SessionId == session.SessionId).Select(x => x.Msg)
                .OfType<VesselLifecycleStateMsg>().Single(m => m.IsPanelLanding);
            Assert(landing.DestinationPortIndex == 9 && alice.LastVisitedPort == 9 &&
                (landing.RealPos - alice.SupportPos).sqrMagnitude < 0.01f && landing.AdvancesPose(0) &&
                !landing.AdvancesPose(landing.PoseEpoch) && !landing.AdvancesPose(landing.PoseEpoch + 1),
                "Panel landing must carry the pier and reject duplicate and older epochs");
            Assert(VesselLifecycleStateMsg.IsNewPoseEpoch(1, uint.MaxValue) &&
                !VesselLifecycleStateMsg.IsNewPoseEpoch(uint.MaxValue, 1), "Epoch wrap preserves serial order");
            foreach (var request in new uint[] { 1, 0x80000000 })
                Assert(!new VesselLifecycleStateMsg { Kind = landing.Kind, Succeeded = true, PoseEpoch = 1,
                    DestinationPortIndex = 9, RequestId = request }.IsPanelLanding, "Local recovery keeps its own route");
            Assert(!new VesselLifecycleStateMsg { Kind = landing.Kind, Succeeded = true, PoseEpoch = 1,
                DestinationPortIndex = 9, BoatIndex = 3 }.IsPanelLanding, "Passenger stays on vessel route");
            var pose = typeof(WorldServerHost).GetMethod("UpdatePlayerPoseFromState",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var state = new PlayerStateMsg { Frame = CoordFrame.World, Pos = landing.RealPos + new Vector3(900, 0, 0) };
            string ApplyPose() => pose.Invoke(host, new object[] { session, state }).ToString();
            Assert(ApplyPose() == "WrongEpoch", "Pre-evacuation pose rejected");
            session.PendingTeleportGuardUntilMs = 0;
            state.PoseEpoch = landing.PoseEpoch;
            Assert(ApplyPose() == "Rejected", "Loading pose rejected even after the ordinary guard expires");
            var oldPosition = vessel.RealPos;
            vessel.RealPos = landing.RealPos;
            state.Frame = CoordFrame.Boat;
            state.BoatIndex = vessel.BoatIndex;
            state.Pos = Vector3.zero;
            session.PendingTeleportGuardUntilMs = long.MaxValue;
            Assert(ApplyPose() == "Rejected" && session.AwaitingPanelLanding, "Early deck frame cannot confirm landing");
            session.PendingTeleportGuardUntilMs = 0;
            Assert(ApplyPose() != "Rejected" && !session.AwaitingPanelLanding && session.AboardBoatIndex == vessel.BoatIndex,
                "Boarding after lost pier snapshots must resume pose routing");
            vessel.RealPos = oldPosition;

            // Pre-Playing session evacuation must not arm AwaitingPanelLanding or send premature VesselLifecycleStateMsg.
            session.Stage = PeerJoinStage.WaitingSpawnChoice;
            uint epochBeforePrePlaying = session.PlayerPoseEpoch;
            int sentBeforePrePlaying = capture.Sent.Count;
            var prePrev = host.RunPanelRpc(new Row { ["entity"] = "player", ["mode"] = "preview", ["action"] = "evacuate", ["id"] = aliceId.ToString("N"), ["port"] = 9 });
            var preApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "player", ["mode"] = "apply", ["action"] = "evacuate", ["id"] = aliceId.ToString("N"), ["port"] = 9,
                ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = SimpleJson.GetString(prePrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(preApply, "applied", false) && !session.AwaitingPanelLanding &&
                session.PlayerPoseEpoch == epochBeforePrePlaying &&
                capture.Sent.Skip(sentBeforePrePlaying).All(x => !(x.Msg is VesselLifecycleStateMsg)),
                "Pre-Playing panel evacuation updates support without arming AwaitingPanelLanding or advancing epoch");
            session.Stage = PeerJoinStage.Playing;

            var repeat = new Row { ["entity"] = "player", ["mode"] = "preview", ["action"] = "evacuate",
                ["id"] = aliceId.ToString("N"), ["port"] = 9 };
            string fingerprint = SimpleJson.GetString(host.RunPanelRpc(repeat), "fingerprint", "");
            repeat["mode"] = "apply";
            repeat["operationId"] = Guid.NewGuid().ToString("N");
            repeat["fingerprint"] = fingerprint;
            Assert(SimpleJson.GetBool(host.RunPanelRpc(repeat), "applied", false) && session.AwaitingPanelLanding &&
                ApplyPose() == "WrongEpoch", "Repeat evacuation supersedes the last boarding epoch");
            state = new PlayerStateMsg { Frame = CoordFrame.World, PoseEpoch = session.PlayerPoseEpoch, PoseSequence = 1 };
            state.Pos = landing.RealPos;
            Assert(ApplyPose() != "Rejected" && !session.AwaitingPanelLanding, "Pier pose confirms evacuation");
            host.Sessions.ById.Remove(session.SessionId);
            host.Sessions.ByNetId.Remove(session.NetId);
            host.Sessions.OnlineByPlayerId.Remove(aliceId);

            // 3. Vessel transfer Alice -> Bob
            var trPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "transfer", ["id"] = transferVesselId.ToString("N"),
                ["target"] = new Row { ["crewId"] = bob.CrewId.ToString("N") },
            });
            string trOp = Guid.NewGuid().ToString("N");
            var trApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "vessel", ["mode"] = "apply", ["action"] = "transfer", ["id"] = transferVesselId.ToString("N"),
                ["target"] = new Row { ["crewId"] = bob.CrewId.ToString("N") },
                ["operationId"] = trOp, ["fingerprint"] = SimpleJson.GetString(trPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(trApply, "applied", false) && vessel.OwnerCrewId == bob.CrewId, "Vessel transfer must assign Bob's crew");

            // 4. Dice table list & close with stake refund
            bob.Currencies[0] = 500;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            host.Dice.HandleRequest(aliceId, 2, "Alice", 1, new DiceRequestMsg { Action = DiceAction.Place, BoatIndex = vessel.BoatIndex }, now, out uint tid);
            host.Dice.HandleRequest(aliceId, 2, "Alice", 1, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid }, now);
            host.Dice.HandleRequest(bobId, 3, "Bob", 1, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid }, now);
            host.Dice.HandleRequest(aliceId, 2, "Alice", 1, new DiceRequestMsg { Action = DiceAction.SetStake, TableId = tid, Stake = 100, Mask = 0 }, now);
            host.Dice.HandleRequest(bobId, 3, "Bob", 1, new DiceRequestMsg { Action = DiceAction.Ready, TableId = tid, Flag = true }, now);
            host.Dice.HandleRequest(aliceId, 2, "Alice", 1, new DiceRequestMsg { Action = DiceAction.Start, TableId = tid }, now);
            Assert(alice.Currencies[0] == 677 && bob.Currencies[0] == 400, "Stakes must be collected on dice start");

            var dList = host.RunPanelRpc(new Row { ["entity"] = "dice", ["mode"] = "list" });
            Assert(SimpleJson.GetInt(dList, "total", 0) == 1, "Dice list must show 1 active table");
            var dPrev = host.RunPanelRpc(new Row { ["entity"] = "dice", ["mode"] = "preview", ["action"] = "close", ["id"] = tid.ToString() });
            string dOp = Guid.NewGuid().ToString("N");
            var dApply = host.RunPanelRpc(new Row
            {
                ["entity"] = "dice", ["mode"] = "apply", ["action"] = "close", ["id"] = tid.ToString(),
                ["operationId"] = dOp, ["fingerprint"] = SimpleJson.GetString(dPrev, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(dApply, "applied", false) && !host.Dice.HasTableOn(vessel.BoatIndex), "Dice close must remove table");
            Assert(alice.Currencies[0] == 777 && bob.Currencies[0] == 500, "Dice close must refund stakes");

            host.ExecuteAdminCommand("save");
        }

        // 5. Offline player purge (tombstones belt item #900 instead of raw Remove)
        var ppPrev = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row { ["entity"] = "player", ["mode"] = "preview", ["action"] = "purge", ["id"] = aliceId.ToString("N") });
        Assert(((string[])ppPrev["blocked"]).Length == 0 && SimpleJson.GetInt(ppPrev, "tombstoneItems", 0) == 1, "Player purge preview must find belt item #900");
        string ppOp = Guid.NewGuid().ToString("N");
        var ppApply = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "player", ["mode"] = "apply", ["action"] = "purge", ["id"] = aliceId.ToString("N"),
            ["operationId"] = ppOp, ["fingerprint"] = SimpleJson.GetString(ppPrev, "fingerprint", ""),
            ["confirm"] = "PURGE", ["backupId"] = "pre-cleanup-player.zip",
        });
        Assert(SimpleJson.GetBool(ppApply, "applied", false), "Offline player purge must succeed");
        using (var reopened = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(!reopened.Database.Players.ContainsKey(aliceId), "Purged player must be gone");
            Assert(reopened.Database.Items[900].Placement == ItemPlacementKind.Tombstone &&
                   reopened.Database.Items[900].TombstoneReason == "AdminPlayerPurged",
                "Purged player's belt item must be Tombstoned, never raw-removed");
        }
    }

    private static void TestReviewCycle1Regressions(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wa-review1");
        var cfg = new ServerConfig { WorldId = "wa-rev1", Port = 0, CrewMode = "solo_teams" };
        Guid pId = Guid.NewGuid();
        Guid v1Id = Guid.NewGuid(), v2Id = Guid.NewGuid();
        string batchOp = Guid.NewGuid().ToString("N");

        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            var pr = db.GetOrCreatePlayer(pId, "Captain", "");
            var v0 = db.Vessels.Values.First();
            v0.OwnerCrewId = Guid.Empty;

            // Two ships belonging to Captain's crew, moored to each other!
            db.Vessels[v1Id] = new VesselRecord
            {
                VesselId = v1Id, BoatIndex = 1040, PrefabIndex = 20,
                OwnerCrewId = pr.CrewId, OriginalOwnerPlayerId = pId, RealPos = new Vector3(10, 0, 10),
            };
            db.VesselByBoatIndex[1040] = v1Id;
            db.Vessels[v2Id] = new VesselRecord
            {
                VesselId = v2Id, BoatIndex = 1041, PrefabIndex = 20,
                OwnerCrewId = pr.CrewId, OriginalOwnerPlayerId = pId, RealPos = new Vector3(25, 0, 10),
            };
            db.VesselByBoatIndex[1041] = v2Id;
            db.Vessels[v2Id].Moorings.Add(new MooringLinkDto { MooringIndex = 0, IsVesselTarget = true, TargetBoatIndex = 1040, IsActive = true });
            db.Crews[pr.CrewId].OwnedVesselIds.Add(v1Id);
            db.Crews[pr.CrewId].OwnedVesselIds.Add(v2Id);

            // Offline-hand mission item (should NOT allow forceMission bypass because offline_hand is not structural)
            db.Items[810] = new ItemRecord { ItemId = 810, PrefabIndex = 1, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = pId, MissionIndex = 0 };
            // Parent + child crate for batch item delete dedup
            db.Items[820] = new ItemRecord { ItemId = 820, PrefabIndex = 1, Placement = ItemPlacementKind.WorldShore, LocalPos = new Vector3(1, 1, 1) };
            db.Items[821] = new ItemRecord { ItemId = 821, PrefabIndex = 2, Placement = ItemPlacementKind.Container, ParentItemId = 820 };
            host.ExecuteAdminCommand("save");

            // 1. Batch quarantine of BOTH ships (moored to each other, hiding crew's last ships!)
            var bPrev = host.RunPanelRpc(new Row
            {
                ["entity"] = "batch", ["mode"] = "preview", ["action"] = "quarantine",
                ["ids"] = new List<object> { v1Id.ToString("N"), v2Id.ToString("N") },
                ["target"] = new Row { ["entity"] = "vessel" },
            });
            Assert(SimpleJson.GetBool(bPrev, "hidesLastVessel", false), "Review1: batch hiding crew's all ships must set hidesLastVessel");
            Assert(SimpleJson.GetString(bPrev, "world", "") == "wa-rev1", "Review1: preview must return worldId");
            var bApply = ApplyLiveVesselBatch(host, "quarantine",
                new List<object> { v1Id.ToString("N"), v2Id.ToString("N") }, batchOp, bPrev);
            Assert(SimpleJson.GetBool(bApply, "applied", false) && SimpleJson.GetInt(bApply, "appliedCount", 0) == 2,
                "Review1: batch quarantine of mutually moored last ships must apply both without mid-batch conflict");
            // Do NOT save checkpoint here — simulate crash immediately after WAL commit!
        }

        // 2. Crash recovery: verify batchOp receipt survived in WAL (AdminReceipt = 48)!
        using (var recovered = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var opCheck = recovered.RunPanelRpc(new Row { ["mode"] = "operation", ["operationId"] = batchOp });
            Assert(SimpleJson.GetBool(opCheck, "applied", false), "Review1: AdminReceipt WAL op must survive crash before checkpoint");
            recovered.ExecuteAdminCommand("save");
        }

        // 3. Offline: forceMission on offline_hand mission item #810 MUST remain blocked
        var fmPrev = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "item", ["mode"] = "preview", ["action"] = "delete", ["id"] = "810",
            ["target"] = new Row { ["forceMission"] = true },
        });
        Assert(((string[])fmPrev["blocked"]).Contains("mission"), "Review1: offline_hand alone must not allow forceMission bypass");
        Assert(SimpleJson.GetString(fmPrev, "world", "") == "wa-rev1", "Review1: item preview must include worldId");

        // 4. Offline batch item.delete selecting BOTH parent #820 and child #821 -> clean dedup!
        var biPrev = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "batch", ["mode"] = "preview", ["action"] = "delete",
            ["ids"] = new List<object> { "820", "821" },
            ["target"] = new Row { ["entity"] = "item" },
        });
        Assert(SimpleJson.GetInt(biPrev, "readyCount", 0) == 2, "Review1: parent+child batch preview must mark both ready");
        string biOp = Guid.NewGuid().ToString("N");
        var biApply = WorldServerHost.OfflineVesselAdmin(world, cfg, new Row
        {
            ["entity"] = "batch", ["mode"] = "apply", ["action"] = "delete",
            ["ids"] = new List<object> { "820", "821" },
            ["target"] = new Row { ["entity"] = "item" },
            ["operationId"] = biOp, ["fingerprint"] = SimpleJson.GetString(biPrev, "fingerprint", ""),
            ["confirm"] = "DELETE", ["backupId"] = "pre-cleanup-batch.zip",
        });
        Assert(SimpleJson.GetBool(biApply, "applied", false) && SimpleJson.GetInt(biApply, "appliedCount", 0) == 2 && SimpleJson.GetInt(biApply, "skippedCount", 0) == 0,
            "Review1: parent+child batch delete must cleanly report covered_by_parent without skipped errors");

        // 5. Review2: ItemGraphAnalyzer marks child inside deck crate as HeldByOnlinePlayer if referenced in online player's BeltItemIds
        using (var r2 = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = r2.Database;
            Guid onlinePid = Guid.NewGuid();
            var op = db.GetOrCreatePlayer(onlinePid, "OnlineBelter", "");
            db.Items[830] = new ItemRecord { ItemId = 830, PrefabIndex = 1, Placement = ItemPlacementKind.WorldShore, LocalPos = new Vector3(1, 1, 1) };
            db.Items[831] = new ItemRecord { ItemId = 831, PrefabIndex = 2, Placement = ItemPlacementKind.Container, ParentItemId = 830 };
            op.BeltItemIds[0] = 831;
            var snap = ItemGraphAnalyzer.Build(db, r2.Ports, r2.VesselCatalog, null, new HashSet<Guid> { onlinePid });
            Assert(snap.Nodes[831].HeldByOnlinePlayer, "Review2: child referenced in online player's BeltItemIds must set HeldByOnlinePlayer=true");

            // Review2: vessel.transfer with no fallback vessel places displaced offline player on safe shore, NOT open ocean!
            Guid oceanVid = Guid.NewGuid(), bobPid = Guid.NewGuid();
            var bob = db.GetOrCreatePlayer(bobPid, "OceanBob", "");
            db.Vessels[oceanVid] = new VesselRecord
            {
                VesselId = oceanVid, BoatIndex = 1045, PrefabIndex = 20,
                OwnerCrewId = op.CrewId, OriginalOwnerPlayerId = onlinePid,
                RealPos = new Vector3(12000f, 0f, 12000f), // open ocean!
            };
            db.VesselByBoatIndex[1045] = oceanVid;
            db.Crews[op.CrewId].OwnedVesselIds.Add(oceanVid);
            op.SupportKind = SupportAnchorKind.Vessel;
            op.SupportVesselId = oceanVid;
            op.SupportBoatIndex = 1045;
            var tp = r2.RunPanelRpc(new Row
            {
                ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "transfer", ["id"] = oceanVid.ToString("N"),
                ["target"] = new Row { ["crewId"] = bob.CrewId.ToString("N") },
            });
            var ta = r2.RunPanelRpc(new Row
            {
                ["entity"] = "vessel", ["mode"] = "apply", ["action"] = "transfer", ["id"] = oceanVid.ToString("N"),
                ["target"] = new Row { ["crewId"] = bob.CrewId.ToString("N") },
                ["operationId"] = Guid.NewGuid().ToString("N"),
                ["fingerprint"] = SimpleJson.GetString(tp, "fingerprint", ""),
            });
            Assert(SimpleJson.GetBool(ta, "applied", false), "Review2: ocean vessel transfer must succeed");
            Assert(op.SupportKind == SupportAnchorKind.Shore &&
                   (op.SupportPos - new Vector3(12000f, 0f, 12000f)).sqrMagnitude > 1000f,
                "Review2: displaced offline player must land on safe shore, not open ocean vessel pos");
        }
    }
}
