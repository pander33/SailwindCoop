using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestMissionCalendar(string root)
    {
        foreach (var mode in new[] { ServerConfig.WorldTime, ServerConfig.CrewOnlineTime, ServerConfig.NoDeadline })
        {
            var cfg = new ServerConfig { WorldId = "timer-" + mode, Port = 0, UseRealStarterWorld = false,
                MissionTimerMode = mode, PauseWhenEmpty = true, TicksPerSecond = 20 };
            var dir = Path.Combine(root, cfg.WorldId);
            Guid crewId;
            int expected = mode == ServerConfig.CrewOnlineTime ? 6 : 5;
            using (var host = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
            {
                crewId = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Offline", "").CrewId;
                var crew = host.Database.Crews[crewId];
                crew.SavedMissions.Add(new MissionEntry { GoodCount = 1, GoodPrefabIndex = 55, DueDay = 5 });
                crew.SavedMissions.Add(new MissionEntry { MissionIndex = 1, GoodCount = 1, GoodPrefabIndex = 55, PostalKind = 1, DueDay = 5 });
                host.Database.TimeOfDay = 23.9999f;
                host.Tick(host.ClockMs + 100);
                Assert(host.Database.GameDay == 1 && crew.SavedMissions[0].DueDay == 5, "paused empty clock");
                cfg.PauseWhenEmpty = false;
                host.Tick(host.ClockMs + 100);
                Assert(host.Database.GameDay == 2 && crew.SavedMissions[0].DueDay == expected &&
                    crew.SavedMissions[1].DueDay == 5, "only offline crew freight extends under crew time");
                host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            }
            using var restored = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg);
            Assert(restored.Database.Crews[crewId].SavedMissions[0].DueDay == expected, "no double extension on restart");
        }
    }

    private static void TestBoundFreight(string root)
    {
        var config = new ServerConfig { WorldId = "mission-bound-freight", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        Assert(ServerConfig.FromJson("{}").MissionTimerMode == ServerConfig.WorldTime, "legacy world clock");
        foreach (var mode in new[] { ServerConfig.WorldTime, ServerConfig.NoDeadline, ServerConfig.CrewOnlineTime })
        {
            config.MissionTimerMode = mode;
            Assert(ServerConfig.FromJson(config.ToJson()).MissionTimerMode == mode, "timer round-trip");
        }
        string dir = Path.Combine(root, config.WorldId);
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery |
            HelloExtClientFeatures.CrewPreparedMissionDelivery | HelloExtClientFeatures.PreparedMissionReputationFence |
            HelloExtClientFeatures.BoundMissionCargo;
        var id = IdentityCrypto.GenerateIdentity();
        var journal = new MissionEntry { MissionIndex = 0, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = 55,
            GoodCount = 2, TotalPrice = 50, Distance = 2f, DueDay = 7 };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var center = WorldServerHost.GoldRockHandInCenter;
        var tx = new ModApiSmokeTransport();
        var host = new WorldServerHost(dir, tx, config);
        Guid crewId = Guid.Empty;
        PlayerRecord Auth(string gameVersion = "1.0.2")
        {
            var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = center;
            uint net = AuthenticateModClient(host, tx, 94, id, p.Name, null, out bool denied,
                gameVersion: gameVersion, coreFeatures: flags);
            Assert(!denied && net != 0 && host.SessionsByIdInternal[94].SupportsBoundMissionCargo,
                "bound freight negotiated under the requested game profile");
            SendModWireMsg(host, 94, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 2000L);
            // Exercise exact readers alongside the old incremental writer.
            host.SessionsByIdInternal[94].UnderstandsExactMissionCargo = true;
            SendModWireMsg(host, 94, new CrewMissionRequestMsg { Op = CrewMissionOp.RequestFullState });
            return p;
        }
        void Accept(Guid token) => SendModWireMsg(host, 94, new CrewMissionRequestMsg { SourceCrewId = crewId,
            Op = CrewMissionOp.AcceptOrUpdateSlot, Missions = new[] { journal }, FreightId = token });
        void Spawn(int number, Guid token) => SendModWireMsg(host, 94, new SpawnObjectMsg {
            InstanceId = number, PrefabIndex = 55, MissionIndex = 0, Kind = (byte)NetObjKind.Item, Frame = CoordFrame.World,
            Rot = Quaternion.identity, Pos = center, Sold = true, Amount = 1, Revision = 1, FreightId = token });
        void Cancel(MissionEntry current, Guid token) => SendModWireMsg(host, 94, new CrewMissionRequestMsg
        {
            SourceCrewId = crewId, Op = CrewMissionOp.AbandonSlot, BaseMissions = new[] { current }, FreightId = token
        });
        int rep = 0, cash = 0;
        try
        {
            host.Database.AddStarterVessel(10, center);
            var player = Auth();
            crewId = player.CrewId;
            var crew = host.Database.Crews[crewId];
            player.Reputation[1] = 1000;
            host.Database.Items[583] = new ItemRecord { ItemId = 583, PrefabIndex = 55, MissionIndex = 0,
                Placement = ItemPlacementKind.WorldShore, LocalPos = center, AccessMode = ItemAccessMode.Public };
            host.Database.Items[584] = new ItemRecord { ItemId = 584, PrefabIndex = 55, MissionIndex = 0,
                Placement = ItemPlacementKind.WorldShore, LocalPos = center, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = player.PlayerId };
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            RegisterPolicyFixturePort(host, journal.DestinationPort);
            Accept(first);
            Spawn(580, first);
            Assert(crew.SavedMissions.Count == 0 && host.Economy.FreightId(crewId, 0) == Guid.Empty &&
                !host.Database.Items.ContainsKey(580),
                "a newly ineligible route cannot bind a native acceptance or create a tagged crate");
            host.Ports.UnregisterOwner("policy-fixture");
            Accept(first);
            Assert(crew.SavedMissions.Count == 1 && host.Economy.FreightId(crewId, 0) == first, "first identity accepted");
            Spawn(581, first);
            Cancel(journal, first);
            Assert(crew.SavedMissions.Count == 1 && host.Database.Items[581].Placement != ItemPlacementKind.Tombstone,
                "abandon waits for the remaining native coroutine spawns");
            Spawn(582, first);
            SendModWireMsg(host, 94, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 582 });
            Assert(host.Database.Items[582].Placement != ItemPlacementKind.Tombstone, "legacy despawn cannot retire bound cargo");
            Spawn(584, first);
            Assert(host.Database.Items.ContainsKey(581) && host.Database.Items.ContainsKey(582) &&
                !host.Economy.CanDeliverCargo(player, host.Database.Items[584], 55, 0) &&
                !host.Economy.CanDeliverCargo(player, host.Database.Items[583], 55, 0), "bind only actual, fresh cargo");
            SendModWireMsg(host, 94, new MissionDeliverMsg { InstanceId = 581, PrefabIndex = 55, PortIndex = 0, RequestId = 0x80000081 });
            Assert(crew.SavedMissions.Single().DeliveredGoods == 1 && host.Database.Items[581].Placement == ItemPlacementKind.Tombstone,
                "partial hand-in through the native dedicated entry point");
            var peer = host.SessionsByIdInternal[94];
            int initialDay = host.Database.GameDay;
            host.Database.GameDay++;
            host.AdvanceMissionTimers(initialDay);
            Assert(crew.SavedMissions.Single().DueDay == 7, "playing crew uses world time");
            peer.Stage = PeerJoinStage.LoadingBootstrap;
            host.Database.GameDay += 3;
            host.AdvanceMissionTimers(initialDay + 1);
            Assert(crew.SavedMissions.Single().DueDay == 10 &&
                host.Economy.CanDeliverCargo(player, host.Database.Items[582], 55, 0), "extended partial freight still matches");
            rep = player.Reputation[1];
            cash = player.Currencies[0];
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(dir, tx, config);
        try
        {
            var player = Auth("1.0.3");
            var crew = host.Database.Crews[crewId];
            var current = crew.SavedMissions.Single();
            Assert(current.DueDay == 10 && host.Database.GameDay == 5, "crash replays offline days and calendar once");
            Assert(current.DeliveredGoods == 1 && host.Database.Items.ContainsKey(582) &&
                tx.Sent.Select(x => x.Msg).OfType<CrewMissionStateMsg>().Last().FreightIds?[0] == first &&
                tx.Sent.Select(x => x.Msg).OfType<CrewMissionStateMsg>().Last().FreightCargoItemIds?[0].SequenceEqual(new[] { 582u }) == true,
                "fresh auth projects the recovered generation and only its live item IDs");
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            ulong before = host.Database.LastOperationId;
            Cancel(current, Guid.Empty);
            Cancel(current, second);
            Assert(host.Database.LastOperationId == before && crew.SavedMissions.Count == 1, "reject unbound or wrong-generation cancellation");
            var author = host.SessionsByIdInternal[94];
            var priorGeneration = author.RequiredReputationGeneration;
            Cancel(current, first);
            var projection = tx.Sent.Select(x => x.Msg).OfType<CrewMissionStateMsg>().Last();
            var writer = new LiteNetLib.Utils.NetDataWriter();
            projection.Serialize(writer);
            var wire = new CrewMissionStateMsg();
            wire.Deserialize(new LiteNetLib.Utils.NetDataReader(writer.CopyData()));
            Assert(wire.ReputationGeneration > priorGeneration && wire.AbsoluteReputation[1] == rep - 100 &&
                wire.FreightIds?[0] == Guid.Empty && wire.FreightCargoItemIds?[0].Length == 0,
                "actor receives the penalty and an empty journal/cargo generation");
            host.HandlePlayerCharacterStateExternal(author, new PlayerCharacterStateMsg {
                Reputation = new[] { 0, rep, 0, 0 }, ReputationGeneration = priorGeneration },
                host.ClockMs + 20000L, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10000L);
            Cancel(current, first);
            Assert(host.Database.LastOperationId == before + 1 && crew.SavedMissions.Count == 0 &&
                host.Database.Items[582].TombstoneReason == "MissionAbandon" &&
                host.Database.Items[581].TombstoneReason == "MissionDeliver" && player.Reputation[1] == rep - 100 &&
                player.Currencies[0] == cash, "cancel once, preserving already delivered payment");
        }
        finally { host.SimulateCrashDispose(); }
        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(dir, tx, config);
        try
        {
            var player = Auth();
            var crew = host.Database.Crews[crewId];
            Assert(crew.SavedMissions.Count == 0 && player.Reputation[1] == rep - 100 && player.Currencies[0] == cash &&
                host.Database.Items[582].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[583].Placement == ItemPlacementKind.WorldShore &&
                host.Database.Items[584].Placement == ItemPlacementKind.WorldShore, "cancel survives replay; unknown rows preserved");
            Accept(second);
            Spawn(585, first);
            Spawn(586, second);
            Cancel(journal, first);
            Assert(!host.Database.Items.ContainsKey(585) && crew.SavedMissions.Single().Equals(journal) &&
                !host.Economy.CanDeliverCargo(player, host.Database.Items[584], 55, 0) &&
                host.Economy.CanDeliverCargo(player, host.Database.Items[586], 55, 0),
                "identical slot reuse rejects delayed old spawn, cancellation and old cargo");
            Spawn(587, second);
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            host.Database.Items[587].Placement = ItemPlacementKind.Tombstone;
            host.Database.Items[587].TombstoneReason = "BubbleDespawn";
            Cancel(journal, second);
        }
        finally { host.SimulateCrashDispose(); }
        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(dir, tx, config);
        try
        {
            Assert(host.Database.Items[587].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[586].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Crews[crewId].SavedMissions.Count == 0,
                "a non-WAL disappearance before cancel cannot return as a live crate on restart");

            var leader = Auth();
            var mate = IdentityCrypto.GenerateIdentity();
            var p = host.Database.GetOrCreatePlayer(mate.PlayerId, "Crewmate", "");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = center;
            uint net = AuthenticateModClient(host, tx, 95, mate, p.Name, null, out bool denied,
                gameVersion: "1.0.2", coreFeatures: flags);
            Assert(!denied && net != 0, "teammate joined");
            SendModWireMsg(host, 95, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 4000L);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(host.Economy.CreateOrRenameCrew(leader.PlayerId, "Freight team", false, now, out string err) &&
                host.Economy.JoinCrew(p.PlayerId, crewId, now, out err), err);
            p.Reputation[1] = 900;
            int leaderRep = leader.Reputation[1];
            Guid stalled = Guid.NewGuid();
            Accept(stalled);
            Spawn(588, stalled);
            var row = host.Database.Items[588];
            Assert(tx.Sent.Any(s => s.SessionId == 95 && s.Msg is SpawnObjectMsg m && m.InstanceId == 588 &&
                m.FreightId == Guid.Empty), "relay strips the private spawn tag");
            var abandon = new CrewMissionRequestMsg { SourceCrewId = crewId, Op = CrewMissionOp.AbandonSlot,
                BaseMissions = new[] { journal }, FreightId = stalled };
            var author = host.SessionsByIdInternal[94];
            author.Stage = PeerJoinStage.LoadingBootstrap;
            int day = host.Database.GameDay++;
            host.AdvanceMissionTimers(day);
            Assert(host.Database.Crews[crewId].SavedMissions.Single().DueDay == journal.DueDay,
                "another playing crew member keeps the mission timer running");
            author.Stage = PeerJoinStage.Playing;
            long expires = author.SpawningFreight[0].WaitUntilTick;
            Assert(expires > host.Database.ServerTick, "new freight has a bounded spawn grace period");
            host.Database.ServerTick = expires - 1;
            SendModWireMsg(host, 95, abandon);
            Assert(host.Database.Crews[crewId].SavedMissions.Count == 1, "other players also wait during active spawning");
            host.Database.ServerTick = expires;
            row.Placement = ItemPlacementKind.PlayerHand;
            row.HolderPlayerId = leader.PlayerId;
            SendModWireMsg(host, 95, abandon);
            Assert(host.Database.Crews[crewId].SavedMissions.Count == 1 && p.Reputation[1] == 900,
                "cannot retire a crate in someone's hand");
            row.Placement = ItemPlacementKind.WorldShore;
            row.HolderPlayerId = Guid.Empty;
            SendModWireMsg(host, 95, abandon);
            Spawn(589, stalled);
            Assert(host.Database.Crews[crewId].SavedMissions.Count == 0 && p.Reputation[1] == 700 &&
                leader.Reputation[1] == leaderRep && host.Database.Items[588].Placement == ItemPlacementKind.Tombstone &&
                !host.Database.Items.ContainsKey(589) &&
                tx.Sent.Any(s => s.SessionId == 94 && s.Msg is DespawnObjectMsg m && m.InstanceId == 588) &&
                tx.Sent.Any(s => s.SessionId == 95 && s.Msg is DespawnObjectMsg m && m.InstanceId == 588),
                "after a stalled coroutine a teammate may cancel, paying the penalty once with no late spawn");

            // The leader changes between the two crates of one mission.
            Guid split = Guid.NewGuid();
            Accept(split);
            Spawn(590, split);
            author.LeaderLink.RecordHeartbeat(1);
            author.LeaderLink.RecordHeartbeat(2);
            host.Tick(host.ClockMs + 9000L);
            Assert(!author.Routing.IsBubbleLeader && host.SessionsByIdInternal[95].Routing.IsBubbleLeader, "the teammate leads now");
            Spawn(591, split);
            Spawn(591, split);
            Spawn(592, split);
            Assert(host.Economy.CanDeliverCargo(leader, host.Database.Items[590], 55, 0) &&
                host.Database.Items.TryGetValue(591, out var lateCrate) && host.Economy.CanDeliverCargo(leader, lateCrate, 55, 0),
                "the second crate still belongs to the mission");
            Assert(tx.Sent.Count(s => s.SessionId == 95 && s.Msg is SpawnObjectMsg m && m.InstanceId == 591 && m.FreightId == Guid.Empty) == 1,
                "the new leader learns the crate once, without the private tag");
            Assert(!host.Database.Items.ContainsKey(592) &&
                tx.Sent.Any(s => s.SessionId == 94 && s.Msg is DespawnObjectMsg m && m.InstanceId == 592),
                "a crate beyond the mission is refused and taken back from its creator");
        }
        finally { host.SimulateCrashDispose(); }
    }
}
