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
    private static Row Settle(string id, Guid player = default) => MissionAsk("settle", id,
        player == Guid.Empty ? null : new Row { ["playerId"] = player.ToString("N") });

    private static MissionEntry SetMission(CrewRecord crew, byte slot, Func<MissionEntry, MissionEntry> change)
    {
        int i = crew.SavedMissions.FindIndex(m => m.MissionIndex == slot);
        return crew.SavedMissions[i] = change(crew.SavedMissions[i]);
    }

    // Anna leads, Boris belongs to the crew too.
    private static CrewRecord MissionTeam(WorldDatabase db, bool shared, out PlayerRecord anna, out PlayerRecord boris)
    {
        var ship = WorkflowBoat(db, NearSunspire(100), "Anna", 0);
        var crew = db.Crews[ship.OwnerCrewId];
        anna = db.Players[crew.LeaderPlayerId];
        boris = new PlayerRecord { PlayerId = Guid.NewGuid(), Name = "Boris", CrewId = crew.CrewId };
        db.Players[boris.PlayerId] = boris;
        crew.MemberPlayerIds.Add(boris.PlayerId);
        crew.UseSharedTreasury = shared;
        return crew;
    }

    private static void TestMissionSettle(string root)
    {
        string world = Path.Combine(root, "mission-settle");
        var host = WorkflowEmptyWorld(root, "mission-settle", out var cfg, c => c.CheckpointIntervalSeconds = 3600);
        var db = host.Database;
        Vector3 shore = NearSunspire(20);
        var crew = MissionTeam(db, true, out var anna, out var boris);
        crew.Treasury[0] = 30; anna.Reputation[0] = 100; boris.Reputation[0] = 5; boris.Reputation[1] = 7;
        // Vanilla float arithmetic: 100 for one crate, 2 days late.
        MissionEntry Late(byte slot, int count) { var m = MissionOf(db, slot, count); m.TotalPrice = count * 101; m.Distance = count * 11.5f; m.DueDay = db.GameDay - 2; return m; }
        int from = WorldPortCatalog.TryGetPort(9, out var origin) ? origin.Region : -1;
        Assert(from > 0 && from < 4, "two regions");
        TakeMission(host, crew, Late(2, 3), shore, 100, 101, 102);
        DeliverOne(db, crew, 2, 100);
        host.ModCompat.HandleModMessage(new HookAttachmentMsg { Kind = HookAttachmentKind.Item, Attached = true,
            HookId = 700, HookPrefab = 1, ItemId = 101, ItemPrefab = MissionGood },
            new ModCompatSenderContext { IsPlaying = true, NetId = 2, SessionId = 29, ModFeatures = ModFeatures.HooksHangMore }, null, null);
        Assert(host.ModCompat.HasItemData(101), "fixture has a hook bond");
        host.ExecuteAdminCommand("save");
        string id = MissionId(crew, 2);
        EconomyEngine.CalculatePreparedFreightRewardV1(101, 34.5f, 2, out int each, out int rep);
        int oldFrom = anna.Reputation[from];

        var preview = host.RunPanelRpc(Settle(id));
        Assert(Blocks(preview).Length == 0 && (int)preview["money"] == 2 * each && (int)preview["currency"] == 0 && (int)preview["reputation"] == 2 * rep &&
            (int)preview["daysLate"] == 2 && (int)preview["cratesRemoved"] == 2 && (string)preview["recipient"] == crew.Name && (bool)preview["shared"] &&
            each > 0 && rep > 0 && each < 101, "preview " + SimpleJson.SerializeObject(preview, false));
        crew.Treasury[0] = 31;
        Assert(RpcError(host.RunPanelRpc(ApplyOf(Settle(id), preview))) == "conflict" && crew.Treasury[0] == 31, "the balance changed meanwhile");
        crew.Treasury[0] = 30;
        var apply = RescueApply(host, Settle(id), host.RunPanelRpc(Settle(id)));
        void Paid(WorldDatabase now, string what)
        {
            var c = now.Crews[crew.CrewId];
            Assert(c.Treasury[0] == 30 + 2 * each && now.Players[anna.PlayerId].Reputation[0] == 100 + 2 * rep && now.Players[boris.PlayerId].Reputation[0] == 5 + 2 * rep &&
                now.Players[anna.PlayerId].Reputation[from] == oldFrom + 2 * rep && now.Players[boris.PlayerId].Reputation[from] == (from == 1 ? 7 : 0) + 2 * rep, what + ": the two remaining crates, once");
            Assert(!c.SavedMissions.Any(m => m.MissionIndex == 2) && new uint[] { 101, 102 }.All(i => now.Items[i].Placement == ItemPlacementKind.Tombstone &&
                now.Items[i].TombstoneReason == "MissionDeliver"), what + ": closed");
        }
        Paid(db, "applied");
        Assert(!host.ModCompat.HasItemData(101), "closed cargo no longer occupies a hook");
        Assert(host.Economy.FreightId(crew.CrewId, 2) == Guid.Empty && SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false), "no record, repeat");
        Paid(db, "repeated");
        host.SimulateCrashDispose();
        host = new WorldServerHost(world, new NullTransport(), cfg);
        db = host.Database; crew = db.Crews[crew.CrewId]; anna = db.Players[anna.PlayerId]; boris = db.Players[boris.PlayerId];
        Paid(db, "after a crash");
        Assert(!host.ModCompat.HasItemData(101), "replay also releases the hook");
        Assert(host.Economy.FreightId(crew.CrewId, 2) == Guid.Empty && SimpleJson.GetBool(host.RunPanelRpc(apply), "applied", false), "repeat after a crash");
        Paid(db, "repeated after a crash");

        using (host)
        {
            // The slot is free for the next one.
            TakeMission(host, crew, MissionOf(db, 2, 2), shore, 110, 111);
            Assert(host.Economy.CanDeliverCargo(anna, db.Items[110], MissionGood, 0) && MissionTrouble(Mission(host, id)).Length == 0, "a new mission in the slot");

            // Everybody has a purse of their own.
            crew.UseSharedTreasury = false;
            var ask = host.RunPanelRpc(Settle(id));
            var people = (List<Row>)ask["recipients"];
            Assert(Blocks(ask).SequenceEqual(new[] { "recipient" }) && !(bool)ask["shared"] && people.Count == 2 && people.Any(p => (string)p["id"] == boris.PlayerId.ToString("N") && (string)p["name"] == "Boris" && !(bool)p["online"]), "who gets it?");
            Assert(Blocks(host.RunPanelRpc(Settle(id, Guid.NewGuid()))).SequenceEqual(new[] { "recipient" }), "a stranger");
            int purse = boris.Currencies[0], other = anna.Currencies[0];
            Assert((string)host.RunPanelRpc(Settle(id, boris.PlayerId))["recipient"] == "Boris", "named");
            RescueApply(host, Settle(id, boris.PlayerId), host.RunPanelRpc(Settle(id, boris.PlayerId)));
            Assert(boris.Currencies[0] == purse + 80 && anna.Currencies[0] == other && crew.Treasury[0] == 30 + 2 * each, "one purse");
            crew.UseSharedTreasury = true;

            // No deadlines, one region, and the ports whose region the catalogue has wrong.
            crew.SavedMissions.Add(Late(0, 1));
            host.Config.MissionTimerMode = ServerConfig.NoDeadline;
            ask = host.RunPanelRpc(Settle(MissionId(crew, 0)));
            Assert((int)ask["money"] == 101 && (int)ask["daysLate"] == 0, "no deadline");
            host.Config.MissionTimerMode = ServerConfig.WorldTime;
            int twin = Enumerable.Range(1, 40).First(p => PreparedMissionPorts.TryResolve(new PortCatalogService(), p, true, out var e) && e.Region == 0);
            SetMission(crew, 0, m => { m.OriginPort = (byte)twin; m.DueDay = db.GameDay + 1; return m; });
            int before = anna.Reputation[0];
            ask = host.RunPanelRpc(Settle(MissionId(crew, 0)));
            RescueApply(host, Settle(MissionId(crew, 0)), ask);
            Assert(anna.Reputation[0] == before + (int)ask["reputation"] && (int)ask["reputation"] > 0, "one region: once");
            var lagoon = MissionOf(db, 1, 1); lagoon.DestinationPort = 22;
            crew.SavedMissions.Add(lagoon);
            ask = host.RunPanelRpc(Settle(MissionId(crew, 1)));
            int emerald = crew.Treasury[1];
            RescueApply(host, Settle(MissionId(crew, 1)), ask);
            Assert((int)ask["currency"] == 1 && crew.Treasury[1] == emerald + 40, "Kicia Bay pays in the money of its region");
            lagoon.DestinationPort = 200;
            crew.SavedMissions.Add(lagoon);
            Assert(Blocks(host.RunPanelRpc(Settle(MissionId(crew, 1)))).SequenceEqual(new[] { "port" }), "an unknown port");
            crew.SavedMissions.Clear();

            // What stands in the way.
            Guid freight = TakeMission(host, crew, MissionOf(db, 3, 1), shore, 120);
            string open = MissionId(crew, 3);
            void Only(string code, string action)
            {
                var got = Blocks(host.RunPanelRpc(MissionAsk(action, open)));
                Assert(got.SequenceEqual(new[] { code }), action + " " + code + " / " + string.Join(",", got));
            }
            foreach (string action in new[] { "settle", "cancel" })
            {
                TrashCrate(db, 130, Vector3.zero, 120);
                Only("container", action);
                db.Items.Remove(130);
                host.Sessions.ById.Add(29, new WorldClientSession { SessionId = 29, NetId = 2, PlayerId = anna.PlayerId, Stage = PeerJoinStage.Playing });
                db.Items[120].Placement = ItemPlacementKind.PlayerHand; db.Items[120].HolderPlayerId = anna.PlayerId;
                Only("held_online", action);
                db.Items[120].Placement = ItemPlacementKind.WorldShore; db.Items[120].HolderPlayerId = Guid.Empty;
                var session = host.Sessions.ById[29];
                session.SpawningFreight[3] = new WorldClientSession.FreightSpawnLease { Id = freight, Crew = crew.CrewId, Subscription = session.SubscriptionId, WaitUntilTick = db.ServerTick + 100 };
                Only("delivery_pending", action);
                session.SpawningFreight[3] = default;
                host.Sessions.ById.Clear();
                SetMission(crew, 3, m => { m.PostalKind = 3; return m; });
                Only("unsupported_mission", action);
                SetMission(crew, 3, m => { m.PostalKind = 0; return m; });
            }
            Assert(RpcError(host.RunPanelRpc(MissionAsk("cancel", open, new Row { ["playerId"] = "x" }))) == "invalid" &&
                RpcError(host.RunPanelRpc(MissionAsk("settle", open, new Row { ["playerId"] = "x" }))) == "invalid", "wrong targets");
        }
    }

    private static void TestMissionCancel(string root)
    {
        string world = Path.Combine(root, "mission-cancel");
        var host = WorkflowEmptyWorld(root, "mission-cancel", out var cfg, c => c.CheckpointIntervalSeconds = 3600);
        var db = host.Database;
        var crew = MissionTeam(db, true, out var anna, out var boris);
        crew.Treasury[0] = 30; anna.Reputation[0] = 100;
        var hidden = WorkflowBoat(db, NearSunspire(200), "Clara", 0);
        TakeMission(host, crew, MissionOf(db, 1, 3), NearSunspire(20), 100, 101, 102);
        crew.SavedMissions.Add(MissionOf(db, 2, 1)); // from an old save
        LooseCrate(db, 103, NearSunspire(20)).MissionIndex = 2; ItemAccessPolicyEngine.SetAccess(db.Items[103], ItemAccessMode.Crew, crew.CrewId);
        LooseCrate(db, 104, NearSunspire(20)).MissionIndex = 2; // nobody's
        db.Items[101].Placement = ItemPlacementKind.VesselDeck; db.Items[101].VesselId = hidden.VesselId; hidden.StorageKind = 2;
        db.Items[102].Placement = ItemPlacementKind.PlayerBelt; db.Items[102].HolderPlayerId = boris.PlayerId; boris.BeltItemIds[1] = 102;
        host.ExecuteAdminCommand("save");
        var cancelAsk = MissionAsk("cancel", MissionId(crew, 1));
        cancelAsk.Remove("target"); // the panel omits target when it has no fields
        var preview = host.RunPanelRpc(cancelAsk);
        Assert((int)preview["cratesRemoved"] == 3 && !preview.ContainsKey("money"), "preview");
        RescueApply(host, cancelAsk, preview);
        RescueApply(host, MissionAsk("cancel", MissionId(crew, 2)), host.RunPanelRpc(MissionAsk("cancel", MissionId(crew, 2))));
        for (int pass = 0; pass < 2; pass++)
        {
            Assert(new uint[] { 100, 101, 102, 103 }.All(i => db.Items[i].Placement == ItemPlacementKind.Tombstone && db.Items[i].TombstoneReason == "MissionAbandon" && db.Items[i].HolderPlayerId == Guid.Empty) &&
                db.Items[104].Placement == ItemPlacementKind.WorldShore && db.Players[boris.PlayerId].BeltItemIds[1] == 0, "crates " + pass);
            Assert(db.Crews[crew.CrewId].SavedMissions.Count == 0 && db.Crews[crew.CrewId].Treasury[0] == 30 && db.Players[anna.PlayerId].Reputation[0] == 100 &&
                host.Economy.FreightId(crew.CrewId, 1) == Guid.Empty, "nothing else changes " + pass);
            if (pass > 0) break;
            host.SimulateCrashDispose();
            host = new WorldServerHost(world, new NullTransport(), cfg);
            db = host.Database;
        }

        // Regression: crew membership change between settle preview and apply conflicts.
        var crew2 = MissionTeam(db, true, out var c2a, out _);
        TakeMission(host, crew2, MissionOf(db, 1, 1), NearSunspire(20), 190);
        var settleAsk = Settle(MissionId(crew2, 1));
        var settlePrev = host.RunPanelRpc(settleAsk);
        Assert(Blocks(settlePrev).Length == 0, "settle preview ready");
        var newcomer = new PlayerRecord { PlayerId = Guid.NewGuid(), Name = "Charlie", CrewId = crew2.CrewId };
        db.Players[newcomer.PlayerId] = newcomer;
        crew2.MemberPlayerIds.Add(newcomer.PlayerId);
        Assert(RpcError(host.RunPanelRpc(ApplyOf(settleAsk, settlePrev))) == "conflict", "crew roster change must conflict settle");

        // Regression: rebind rejects VesselDeck crate whose VesselId is missing or whose pose is non-finite.
        var orphanDeck = LooseCrate(db, 191, Vector3.zero);
        orphanDeck.Placement = ItemPlacementKind.VesselDeck;
        orphanDeck.VesselId = Guid.NewGuid();
        var nanShore = LooseCrate(db, 192, new Vector3(float.NaN, 0f, 0f));
        Assert(Blocks(host.RunPanelRpc(Attach(MissionId(crew2, 1), 191))).Contains("not_loose"), "missing vessel deck crate blocked");
        Assert(Blocks(host.RunPanelRpc(Attach(MissionId(crew2, 1), 192))).Contains("not_loose"), "non-finite pose crate blocked");

        // Everything works in a stopped world too.
        crew = db.Crews[crew.CrewId];
        TakeMission(host, crew, MissionOf(db, 1, 2), NearSunspire(20), 110);
        LooseCrate(db, 111, NearSunspire(20));
        host.ExecuteAdminCommand("save");
        host.Dispose();
        foreach (Row ask in new[] { Attach(MissionId(crew, 1), 111), Settle(MissionId(crew, 1)) })
        {
            preview = WorldServerHost.OfflineVesselAdmin(world, cfg, ask);
            var reply = WorldServerHost.OfflineVesselAdmin(world, cfg, ApplyOf(ask, preview));
            Assert(SimpleJson.GetBool(reply, "applied", false), "stopped " + SimpleJson.SerializeObject(preview, false) + SimpleJson.SerializeObject(reply, false));
        }
        using (host = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(host.Database.Crews[crew.CrewId].Treasury[0] == 30 + 80 && host.Database.Crews[crew.CrewId].SavedMissions.Count == 0 &&
                host.Database.Items[111].TombstoneReason == "MissionDeliver", "settled in a stopped world");
    }

    // The same mission on the same day: handed in at Gold Rock by a player, or counted by an admin.
    private static void TestMissionSettleLikeDelivery(string root)
    {
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery |
            HelloExtClientFeatures.CrewPreparedMissionDelivery | HelloExtClientFeatures.BoundMissionCargo;
        string Run(string name, bool admin, HelloExtClientFeatures features)
        {
            var cfg = new ServerConfig { WorldId = name, Port = 0, UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false,
                PauseWhenEmpty = false, CheckpointIntervalSeconds = 3600 };
            var wire = new ModApiSmokeTransport();
            using var host = new WorldServerHost(Path.Combine(root, name), wire, cfg);
            var db = host.Database;
            Vector3 at = WorldServerHost.GoldRockHandInCenter;
            var id = IdentityCrypto.GenerateIdentity();
            var player = db.GetOrCreatePlayer(id.PlayerId, "A", "");
            player.SupportKind = SupportAnchorKind.Shore; player.SupportPos = at;
            uint net = AuthenticateModClient(host, wire, 94, id, "A", null, out bool denied, gameVersion: "1.0.2", coreFeatures: features);
            Assert(!denied, "player");
            SendModWireMsg(host, 94, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 2000);
            host.SessionsByIdInternal[94].LeaderLink.RecordHeartbeat(host.CurrentLogicMsExternal());
            host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
            var crew = db.Crews[player.CrewId];
            db.GameDay = 20;
            var entry = new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = MissionGood, GoodCount = 2, TotalPrice = 303, Distance = 61f, DueDay = 17 };
            TakeMission(host, crew, entry, at, 7000, 7001);
            int[] money = (int[])host.Economy.ResolveActiveWallet(player, out _).Clone();
            var fame = player.Reputation.Take(4).ToArray();
            wire.Sent.Clear();
            if (admin)
            {
                bool shared = (bool)host.RunPanelRpc(Settle(MissionId(crew, 1)))["shared"];
                var ask = Settle(MissionId(crew, 1), shared ? Guid.Empty : player.PlayerId);
                RescueApply(host, ask, host.RunPanelRpc(ask));
                Assert(new[] { 7000, 7001 }.All(i => wire.Sent.Any(s => s.Msg is DespawnObjectMsg d && d.InstanceId == i)), "the crates disappear");
            }
            else
                foreach (int crate in new[] { 7000, 7001 })
                    SendModWireMsg(host, 94, new MissionDeliverMsg { InstanceId = crate, PrefabIndex = MissionGood, PortIndex = 0, RequestId = (uint)(0x80001100 + crate) });
            Assert(crew.SavedMissions.Count == 0, name + ": closed " + string.Join("|", wire.Sent.Select(s => s.Msg).OfType<MissionDeliverResultMsg>().Select(m => m.Text)));
            var end = wire.Sent.Select(s => s.Msg).OfType<CrewMissionStateMsg>().Last();
            Assert(end.MissionCompleted && end.HasRewardNotice && (end.Missions == null || end.Missions.Length == 0) && wire.Sent.Any(s => s.Msg is WalletStateMsg), name + ": the player is told");
            string result = string.Join(",", host.Economy.ResolveActiveWallet(player, out _).Select((c, i) => c - money[i])) + " / " +
                string.Join(",", player.Reputation.Take(4).Select((r, i) => r - fame[i]));

            // A report that the client had written before it heard of it.
            host.HandlePlayerCharacterStateExternal(host.SessionsByIdInternal[94], new PlayerCharacterStateMsg { Food = 45, Water = 55, Reputation = fame },
                host.ClockMs + 20000L, WorkflowNow + 1000L);
            Assert(player.Reputation[0] - fame[0] > 0, name + ": an old report does not undo it");
            return result;
        }
        string real = Run("settle-real", false, flags), counted = Run("settle-admin", true, flags),
            fenced = Run("settle-admin-new", true, flags | HelloExtClientFeatures.PreparedMissionReputationFence);
        Assert(real == counted && counted == fenced && !real.StartsWith("0,0,0,0"), "same reward: " + real + " | " + counted + " | " + fenced);
    }
}
