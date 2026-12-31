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
    private const int MissionGood = 55;

    private static string MissionId(CrewRecord crew, int slot) => crew.CrewId.ToString("N") + ":" + slot;

    private static List<Row> MissionRows(WorldServerHost host, bool problemsOnly = false, string crew = "") =>
        (List<Row>)host.RunPanelRpc(new Row { ["entity"] = "mission", ["mode"] = "list", ["problemsOnly"] = problemsOnly, ["crewId"] = crew })["rows"];

    private static Row Mission(WorldServerHost host, string id) => MissionRows(host).SingleOrDefault(r => (string)r["id"] == id);
    private static string[] MissionTrouble(Row row) => (string[])row["problems"];
    private static int Crates(Row row, string what) => (int)((Row)row["crates"])[what];

    private static Row MissionAsk(string action, string id, Row target = null) => new Row { ["entity"] = "mission", ["mode"] = "preview",
        ["action"] = action, ["id"] = id, ["target"] = target ?? new Row() };

    private static Row Attach(string id, params uint[] items) => MissionAsk("rebind", id,
        new Row { ["items"] = items.Select(i => (object)(long)i).ToList() });

    private static MissionEntry MissionOf(WorldDatabase db, byte slot, int count, int good = MissionGood) => new MissionEntry { MissionIndex = slot,
        OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = good, GoodCount = count, TotalPrice = count * 40, Distance = count * 2f, DueDay = db.GameDay + 10 };

    // An accepted mission of the game: the server knows its crates by number.
    private static Guid TakeMission(WorldServerHost host, CrewRecord crew, MissionEntry entry, Vector3 at, params uint[] crates)
    {
        var actor = host.Database.Players[crew.LeaderPlayerId];
        Guid id = Guid.NewGuid();
        Assert(host.Economy.AcceptFreight(actor, crew, entry, id, WorkflowNow), "accepted");
        foreach (uint crate in crates)
        {
            var item = new ItemRecord { ItemId = crate, PrefabIndex = entry.GoodPrefabIndex, MissionIndex = entry.MissionIndex, AccessMode = ItemAccessMode.Crew,
                OwnerCrewId = crew.CrewId, Placement = ItemPlacementKind.WorldShore, LocalPos = at, LastConfirmedPos = at };
            Assert(host.Economy.RegisterFreight(actor, item, id, WorkflowNow, out _), "crate " + crate);
        }
        return id;
    }

    // As the game leaves it behind: a delivered crate keeps its number in the record.
    private static void DeliverOne(WorldDatabase db, CrewRecord crew, byte slot, uint crate)
    {
        int i = crew.SavedMissions.FindIndex(m => m.MissionIndex == slot);
        var entry = crew.SavedMissions[i];
        entry.DeliveredGoods++;
        crew.SavedMissions[i] = entry;
        db.Items[crate].Placement = ItemPlacementKind.Tombstone;
        db.Items[crate].TombstoneReason = "MissionDeliver";
    }

    private static void LoseCrate(WorldDatabase db, uint crate)
    {
        db.Items[crate].Placement = ItemPlacementKind.Tombstone;
        db.Items[crate].TombstoneReason = "Lost";
    }

    private static ItemRecord LooseCrate(WorldDatabase db, uint id, Vector3 pos, int good = MissionGood) => TrashCrate(db, id, pos, prefab: good);

    private static void TestMissionList(string root)
    {
        using var host = WorkflowEmptyWorld(root, "mission-list", out var cfg);
        var db = host.Database;
        Assert(WorldServerHost.GetWorldAdminCapabilities().Contains("missions.v1") && MissionRows(host).Count == 0, "capability, empty world");
        Vector3 shore = NearSunspire(20);
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        var crew = db.Crews[ship.OwnerCrewId];
        TakeMission(host, crew, MissionOf(db, 2, 3), shore, 100, 101, 102);
        string id = MissionId(crew, 2);
        var m = Mission(host, id);
        Assert(MissionTrouble(m).Length == 0 && Crates(m, "live") == 3 && MissionRows(host, true).Count == 0, "nothing is wrong " + SimpleJson.SerializeObject(m, false));
        Assert((string)m["kind"] == "native" && (string)m["source"] == "journal" && (string)m["crew"] == crew.Name && (string)m["crewId"] == crew.CrewId.ToString("N") &&
            ((string)m["good"]).Length > 0 && (int)m["total"] == 3 && (int)m["price"] == 120 && (int)m["daysLeft"] == 10, "what it is");
        Assert(host.Ports.TryGetPort(9, out var from) && host.Ports.TryGetPort(0, out var to) && (string)m["from"] == from.Name && (string)m["to"] == to.Name, "from and to");

        DeliverOne(db, crew, 2, 100);
        LoseCrate(db, 101);
        db.Items[102].VesselId = ship.VesselId; db.Items[102].Placement = ItemPlacementKind.VesselDeck;
        m = Mission(host, id);
        Assert((int)m["delivered"] == 1 && Crates(m, "live") == 1 && Crates(m, "missing") == 1 && MissionTrouble(m).SequenceEqual(new[] { "crates_missing" }), "list explains it");
        var problem = Problem(Attention(host), id);
        Assert(problem != null && (string)problem["code"] == "mission_blocked" && (string)problem["entity"] == "mission" && (int)problem["severity"] == 2 &&
            (string)problem["action"] == "" && (string)problem["owner"] == crew.Name, "it needs attention");
        ship.StorageKind = 2;
        Assert(Crates(Mission(host, id), "hidden") == 1 && Crates(Mission(host, id), "live") == 0, "on a hidden ship");
        ship.StorageKind = 0;
        db.Items[102].Placement = ItemPlacementKind.PlayerHand; db.Items[102].HolderPlayerId = crew.LeaderPlayerId;
        Assert(Crates(Mission(host, id), "held") == 1, "in a hand");
        db.Items[102].Placement = ItemPlacementKind.WorldShore; db.Items[102].HolderPlayerId = Guid.Empty; db.Items[102].VesselId = Guid.Empty;
        ItemAccessPolicyEngine.SetAccess(db.Items[102], ItemAccessMode.Public, Guid.Empty);
        Assert(MissionTrouble(Mission(host, id)).SequenceEqual(new[] { "crates_missing", "crate_access" }), "a crate that nobody may hand in");

        // Late, unless there are no deadlines.
        var late = crew.SavedMissions[0]; late.DueDay = db.GameDay - 2;
        int due = crew.SavedMissions[0].DueDay;
        crew.SavedMissions[0] = late;
        Assert(MissionTrouble(Mission(host, id)).Contains("overdue") && (int)Mission(host, id)["daysLeft"] == -2, "late");
        host.Config.MissionTimerMode = ServerConfig.NoDeadline;
        Assert(!MissionTrouble(Mission(host, id)).Contains("overdue") && Mission(host, id)["daysLeft"] == null, "no deadlines");
        host.Config.MissionTimerMode = ServerConfig.WorldTime;
        late.DueDay = due; crew.SavedMissions[0] = late;

        // Mail, mods and contracts are shown but not judged.
        var mail = MissionOf(db, 3, 1); mail.PostalKind = 3; mail.PostalLetterId = "x";
        var modded = MissionOf(db, 4, 4); modded.ModFlags = 1;
        crew.SavedMissions.Add(mail); crew.SavedMissions.Add(modded);
        Guid contract = Guid.NewGuid();
        db.Contracts[contract] = new ContractRecord { ContractId = contract, CrewId = crew.CrewId, IsCrewContract = true, GoodPrefabIndex = MissionGood, GoodCount = 2,
            DueDay = db.GameDay + 1, CargoItemIds = new List<uint> { 100, 101 } };
        Assert((string)Mission(host, MissionId(crew, 3))["kind"] == "postal" && (string)Mission(host, MissionId(crew, 4))["kind"] == "modded" &&
            MissionTrouble(Mission(host, MissionId(crew, 4))).Length == 0, "other kinds");
        var paper = MissionRows(host).Single(r => (string)r["source"] == "contract");
        Assert((string)paper["kind"] == "contract" && (string)paper["id"] == contract.ToString("N"), "contract");
        foreach (string other in new[] { MissionId(crew, 3), MissionId(crew, 4), contract.ToString("N") })
            Assert(Blocks(host.RunPanelRpc(Attach(other, 102))).SequenceEqual(new[] { "unsupported_mission" }), "cannot be changed here " + other);
        Assert(MissionRows(host, true).Count == 1 && MissionRows(host, crew: Guid.NewGuid().ToString("N")).Count == 0 && MissionRows(host, crew: crew.CrewId.ToString("N")).Count == 4, "filters");
        Assert(((List<Row>)Attention(host)["rows"]).Count(r => (string)r["code"] == "mission_blocked") == 1, "only what can be repaired");

        // What could fill the place, the nearest use first.
        LooseCrate(db, 200, NearSunspire(9000)); LooseCrate(db, 201, shore + new Vector3(1, 0, 0));
        LooseCrate(db, 202, shore); db.Items[202].VesselId = ship.VesselId; db.Items[202].Placement = ItemPlacementKind.VesselDeck;
        LooseCrate(db, 203, shore, good: 54); LooseCrate(db, 204, shore).IsSold = false; LooseCrate(db, 205, shore).Nailed = true;
        TrashCrate(db, 206, Vector3.zero, 201, prefab: MissionGood);
        var detail = host.RunPanelRpc(new Row { ["entity"] = "mission", ["mode"] = "detail", ["id"] = id });
        var found = ((List<Row>)detail["candidates"]).Select(r => Convert.ToUInt32(r["id"])).ToArray();
        // 102 belongs to the mission, 202 is on the ship of the crew, 201 or 200 is nearer to the destination.
        Assert(found.Length == 4 && found[0] == 102 && found[1] == 202 && found.Skip(2).OrderBy(x => x).SequenceEqual(new uint[] { 200, 201 }), "candidates " + string.Join(",", found));
        var crates = (List<Row>)detail["crates"];
        Assert(crates.Count == 1 && Convert.ToUInt32(crates[0]["id"]) == 102 && (string)crates[0]["problem"] == "crate_access" && ((string)crates[0]["place"]).Length > 0 &&
            (string)((Row)detail["mission"])["id"] == id && (int)detail["free"] == 1, "crates " + SimpleJson.SerializeObject(detail, false));
        Assert(RpcError(host.RunPanelRpc(new Row { ["entity"] = "mission", ["mode"] = "detail", ["id"] = MissionId(crew, 0) })) == "invalid" &&
            RpcError(host.RunPanelRpc(Attach("x", 1))) == "invalid" && RpcError(host.RunPanelRpc(MissionAsk("rebind", id))) == "invalid" &&
            RpcError(host.RunPanelRpc(MissionAsk("other", id))) == "invalid", "wrong requests");

        // Seed the physical contract after checking unrelated cargo candidates.
        ContractRecord known = db.Contracts[contract];
        known.GoodCount = 5; known.DeliveredCount = 1;
        known.CargoItemIds = new List<uint> { 600, 601, 602, 603, 604 };
        LooseCrate(db, 600, shore);
        var heldContract = LooseCrate(db, 601, shore); heldContract.Placement = ItemPlacementKind.PlayerHand; heldContract.HolderPlayerId = ship.OriginalOwnerPlayerId;
        var hiddenContract = LooseCrate(db, 602, shore); hiddenContract.Placement = ItemPlacementKind.VesselDeck; hiddenContract.VesselId = ship.VesselId;
        ship.StorageKind = 1;
        var delivered = LooseCrate(db, 604, shore); delivered.Placement = ItemPlacementKind.Tombstone; delivered.TombstoneReason = "MissionDeliver";
        Row Counts() => (Row)Mission(host, contract.ToString("N"))["crates"];
        Row counts = Counts();
        Assert((int)counts["live"] == 1 && (int)counts["held"] == 1 && (int)counts["hidden"] == 1 && (int)counts["missing"] == 1,
            "contract cargo categories exclude delivered and distinguish held, stored, missing");
        known.CargoItemIds.Clear(); // a plugin contract without server-tracked physical crate IDs
        Assert(Counts().Values.All(value => value == null), "unknown physical contract cargo is not zero");
    }

    private static void TestMissionAttach(string root)
    {
        string world = Path.Combine(root, "mission-attach");
        var host = WorkflowEmptyWorld(root, "mission-attach", out var cfg, c => c.CheckpointIntervalSeconds = 3600);
        var db = host.Database;
        Vector3 shore = NearSunspire(20);
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        var crew = db.Crews[ship.OwnerCrewId];
        var anna = db.Players[crew.LeaderPlayerId];
        var other = WorkflowBoat(db, NearSunspire(200), "Boris", 0);
        Guid freight = TakeMission(host, crew, MissionOf(db, 2, 3), shore, 100, 101, 102);
        DeliverOne(db, crew, 2, 100); LoseCrate(db, 101);
        host.ExecuteAdminCommand("save");
        string id = MissionId(crew, 2);

        var loose = LooseCrate(db, 200, shore);
        LegacyMissionCargoFence.Record(db, new uint[] { 200 });
        LooseCrate(db, 201, shore); LooseCrate(db, 202, shore, good: 54);
        LooseCrate(db, 203, shore).Nailed = true;
        LooseCrate(db, 204, shore).ParentItemId = 201; db.Items[204].Placement = ItemPlacementKind.Container;
        var held = LooseCrate(db, 205, shore); held.Placement = ItemPlacementKind.PlayerHand; held.HolderPlayerId = anna.PlayerId;
        TakeMission(host, db.Crews[other.OwnerCrewId], MissionOf(db, 2, 2), shore, 210);
        LooseCrate(db, 206, shore).UnpaidPurchase = true;
        LooseCrate(db, 207, shore).VesselId = other.VesselId; db.Items[207].Placement = ItemPlacementKind.VesselDeck; other.StorageKind = 2;
        void Only(string code, params uint[] items)
        {
            var got = Blocks(host.RunPanelRpc(Attach(id, items)));
            Assert(got.SequenceEqual(new[] { code }), code + " / " + string.Join(",", got));
        }
        host.Sessions.ById.Add(29, new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = anna.PlayerId, Stage = PeerJoinStage.Playing });
        Only("count", 200, 201); Only("wrong_good", 202); Only("not_loose", 203); Only("not_loose", 204); Only("held_online", 205);
        Only("other_mission", 210); Only("pending_trade", 206); Only("target_stored", 207); Only("invalid", 999); Only("unchanged", 102);
        var session = host.Sessions.ById[29];
        session.SpawningFreight[2] = new WorldClientSession.FreightSpawnLease { Id = freight, Crew = crew.CrewId, Subscription = session.SubscriptionId, WaitUntilTick = db.ServerTick + 100 };
        Only("delivery_pending", 200);
        Assert(!MissionTrouble(Mission(host, id)).Contains("crates_missing"), "its crates are still arriving");
        session.SpawningFreight[2] = default;
        host.Sessions.ById.Clear();
        var trade = typeof(WorldServerHost).GetField("_cargoTradeCatalog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        trade.SetValue(host, new CargoTradeCatalog { Credit = (CargoCreditSchedule)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CargoCreditSchedule)) });
        Only("mod_rules", 200);
        trade.SetValue(host, null);

        var preview = host.RunPanelRpc(Attach(id, 200));
        DeliverOne(db, crew, 2, 102);
        Assert(RpcError(host.RunPanelRpc(ApplyOf(Attach(id, 200), preview))) == "conflict" && loose.MissionIndex == -1, "a delivery in between");
        var apply = RescueApply(host, Attach(id, 200), host.RunPanelRpc(Attach(id, 200)));
        var crate = db.Items[200];
        Assert(crate.MissionIndex == 2 && crate.AccessMode == ItemAccessMode.Crew && crate.OwnerCrewId == crew.CrewId && crate.ItemRevision == 6 && crate.LifecycleRevision == 4, "crew cargo");
        Assert(host.Economy.IsBoundFreightItem(crate) && host.Economy.CanDeliverCargo(anna, crate, MissionGood, 0) && !LegacyMissionCargoFence.Contains(db, 200), "can be delivered");
        Assert(EconomyEngine.FreightLists(db, crew.CrewId, 2, 100, out _) && EconomyEngine.FreightLists(db, crew.CrewId, 2, 102, out _) &&
            !EconomyEngine.FreightLists(db, crew.CrewId, 2, 101, out _) && host.Economy.FreightId(crew.CrewId, 2) == freight, "the delivered stay in the record, the lost one is replaced");
        Assert(MissionTrouble(Mission(host, id)).Length == 0 && Blocks(host.RunPanelRpc(Attach(id, 201))).SequenceEqual(new[] { "count" }), "full again");
        ulong op = db.LastOperationId;
        Assert(SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false) && db.LastOperationId == op, "repeat is a no-op");

        // A crate of this mission that somebody else owns takes no place.
        ItemAccessPolicyEngine.SetAccess(crate, ItemAccessMode.Personal, other.OriginalOwnerPlayerId);
        Assert(MissionTrouble(Mission(host, id)).SequenceEqual(new[] { "crate_access" }), "another owner");
        RescueApply(host, Attach(id, 200), host.RunPanelRpc(Attach(id, 200)));
        Assert(db.Items[200].OwnerCrewId == crew.CrewId && MissionTrouble(Mission(host, id)).Length == 0, "owner repaired");

        // A mission from an old save has no record, and gets none.
        crew.SavedMissions.Add(MissionOf(db, 3, 2));
        string old = MissionId(crew, 3);
        Assert(Crates(Mission(host, old), "missing") == 2, "nothing of it is there");
        RescueApply(host, Attach(old, 201), host.RunPanelRpc(Attach(old, 201)));
        Assert(host.Economy.FreightId(crew.CrewId, 3) == Guid.Empty && Crates(Mission(host, old), "live") == 1 &&
            host.Economy.CanDeliverCargo(anna, db.Items[201], MissionGood, 0), "attached without a record");

        // The slot holds another mission by now.
        LooseCrate(db, 208, shore);
        preview = host.RunPanelRpc(Attach(old, 208));
        crew.SavedMissions.RemoveAll(m => m.MissionIndex == 3);
        crew.SavedMissions.Add(MissionOf(db, 3, 5));
        Assert(RpcError(host.RunPanelRpc(ApplyOf(Attach(old, 208), preview))) == "conflict", "a new mission in the slot");
        host.SimulateCrashDispose();

        int lost;
        // Everything of the record is in the journal, also what the last save does not know.
        using (host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            db = host.Database; crew = db.Crews[crew.CrewId];
            Assert(db.Items[200].MissionIndex == 2 && db.Items[200].OwnerCrewId == crew.CrewId && EconomyEngine.FreightLists(db, crew.CrewId, 2, 200, out _) &&
                db.Items[201].MissionIndex == 3 && host.Economy.FreightId(crew.CrewId, 2) == freight && db.NextItemId > 201, "after a crash");
            lost = db.Items.Values.Count(i => i.TombstoneReason == "Lost");
        }

        // The tool of the check in the game.
        using (new FileStream(Path.Combine(world, "anything.tmp"), FileMode.Create)) { }
        Assert(LoseMissionCrate(world) == 0, "loses one");
        using (host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.Database.Items.Values.Count(i => i.TombstoneReason == "Lost") == lost + 1, "exactly one");
            Assert(LoseMissionCrate(world) != 0, "never in a world that is in use");
        }
    }

    private static void TestMissionAttachLive(string root)
    {
        var cfg = new ServerConfig { WorldId = "mission-live", Port = 0, ShareMods = false, UseRealStarterWorld = true, CheckpointIntervalSeconds = 3600, CrewMode = ServerConfig.CrewModeSoloTeams };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var db = host.Database;
        uint net = AuthenticateModClient(host, wire, 80, IdentityCrypto.GenerateIdentity(), "A", null, out bool rejected, gameVersion: "1.0.3",
            coreFeatures: HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.BoundMissionCargo);
        Vector3 shore = NearSunspire(5) + new Vector3(0, 2, 0);
        SendModWireMsg(host, 80, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var player = db.Players.Values.Single(p => p.Name == "A");
        var crew = db.Crews[player.CrewId];
        Assert(!rejected, "player");
        TakeMission(host, crew, MissionOf(db, 1, 2), shore, 7000);
        LooseCrate(db, 7001, shore);
        var inside = LooseCrate(db, 7002, Vector3.zero, good: 54); inside.Placement = ItemPlacementKind.Container; inside.ParentItemId = 7001;
        wire.Sent.Clear();
        RescueApply(host, Attach(MissionId(crew, 1), 7001), host.RunPanelRpc(Attach(MissionId(crew, 1), 7001)));
        var got = wire.Sent.Where(s => s.SessionId == 80).Select(s => s.Msg).ToList();
        int journal = got.FindIndex(m => m is CrewMissionStateMsg), gone = got.FindIndex(m => m is DespawnObjectMsg d && d.InstanceId == 7001),
            back = got.FindIndex(m => m is SpawnObjectMsg s && s.InstanceId == 7001);
        Assert(got.FindLastIndex(m => m is SpawnObjectMsg s && s.InstanceId == 7002) > back, "with what is inside");
        Assert(journal >= 0 && journal < gone && gone < back && ((SpawnObjectMsg)got[back]).MissionIndex == 1, "the journal first, then the crate: " + journal + "," + gone + "," + back);
    }
}
