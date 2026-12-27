using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestStaleMissionRouteRetry(string root)
    {
        CheckStaleMissionRouteRetry(root, disconnectLeader: true);
        CheckStaleMissionRouteRetry(root, disconnectLeader: false);
        CheckStaleMissionRouteRetry(root, disconnectLeader: true, nextLeaderVersion: "1.0.3");
        CheckStaleMissionRouteRetry(root, disconnectLeader: false, requesterVersion: "1.0.3");
        CheckParallelBoundMissionDeliveries(root);
    }

    private static void TestModMissionHandIn(string root)
    {
        CheckModMissionHandIn(root, ModFeatures.PostalExpansion | ModFeatures.EconomyOverhaul);
        CheckModMissionHandIn(root, ModFeatures.PostalExpansion);
        CheckModMissionHandIn(root, ModFeatures.EconomyOverhaul);
        CheckModMissionHandIn(root, ModFeatures.None);
    }

    private static void CheckModMissionHandIn(string root, ModFeatures leaderMods)
    {
        const uint leader = 111, mate = 112, stranger = 113;
        const int prefab = 221, crate = 640;
        var config = new ServerConfig { WorldId = "mod-mission-hand-in-" + (ulong)leaderMods, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), tx, config);
        var position = WorldServerHost.GoldRockHandInCenter;
        host.Database.AddStarterVessel(10, position);
        PlayerRecord Join(uint sid)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Postman " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = position;
            uint netId = AuthenticateModClient(host, tx, sid, id, player.Name, null, out bool rejected,
                gameVersion: "1.0.3", coreFeatures: HelloExtClientFeatures.MissionPortPolicy |
                    HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery);
            Assert(!rejected && netId != 0, "fixture joins");
            host.SessionsByIdInternal[sid].ModFeatures = sid == leader ? leaderMods : ModFeatures.PostalExpansion | ModFeatures.EconomyOverhaul;
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = position, Rot = Quaternion.identity });
            return player;
        }
        var owner = Join(leader);
        var a = Join(mate);
        var other = Join(stranger);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(owner.PlayerId, "Postmen", false, now, out string err), err);
        Assert(host.Economy.JoinCrew(a.PlayerId, owner.CrewId, now, out err), err);
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == host.SessionsByIdInternal[leader].NetId,
            "fixture has a separate current leader");

        void Check(uint sid, PlayerRecord actor, byte postalKind, byte modFlags, uint requestId, bool relayed, bool staged = false)
        {
            var crew = host.Database.Crews[actor.CrewId];
            crew.SavedMissions.Clear();
            crew.SavedMissions.Add(new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = prefab,
                GoodCount = 1, TotalPrice = 50, Distance = 2f, DueDay = host.Database.GameDay, PostalKind = postalKind, ModFlags = modFlags });
            host.Database.Items[crate] = new ItemRecord { ItemId = crate, PrefabIndex = prefab, LocalPos = position,
                MissionIndex = 1, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
            tx.Sent.Clear();
            SendModWireMsg(host, sid, new MissionDeliverMsg { InstanceId = crate, PrefabIndex = prefab, PortIndex = 0, RequestId = requestId, StagedCargo = staged });
            var forwarded = tx.Sent.Where(p => p.SessionId == leader).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
                .Where(e => e.InnerMsgType == MsgType.MissionDeliver).ToArray();
            string label = "leader " + leaderMods + ", kind " + postalKind + ", flags " + modFlags + (staged ? ", staged" : "");
            Assert(forwarded.Length == (relayed ? 1 : 0), label + ": wrong route");
            bool refused = tx.Sent.Any(p => p.SessionId == sid && p.Msg is MissionDeliverResultMsg r && !r.Delivered);
            Assert(refused != relayed, label + ": a refusal must be told, a relay must not be refused");
            if (!relayed) return;
            var wire = new MissionDeliverMsg();
            wire.Deserialize(new NetDataReader(forwarded[0].InnerPayload));
            Assert(!wire.PrepareOnly && crew.SavedMissions.Count == 1, label + ": the leader's game pays it, not the server");
            // The leader's answer ends the route, so the next hand-in of this crate is a new one.
            SendModWireMsg(host, leader, new MissionDeliverResultMsg { RequestId = wire.RequestId, Delivered = false, Text = "retry" });
        }
        bool postal = (leaderMods & ModFeatures.PostalExpansion) != 0, economy = (leaderMods & ModFeatures.EconomyOverhaul) != 0;
        foreach (byte kind in new byte[] { 1, 2, 5 }) Check(mate, a, kind, 0, 0u, relayed: postal);
        Check(mate, a, 0, 1, 0u, relayed: economy);
        Check(mate, a, 5, 1, 0u, relayed: postal && economy);
        Check(mate, a, 5, 0, 0u, relayed: postal, staged: true);
        Check(stranger, other, 5, 0, 0x80000091u, relayed: false);
        Check(stranger, other, 0, 1, 0x80000092u, relayed: false);
    }

    private static void CheckParallelBoundMissionDeliveries(string root)
    {
        const uint leader = 91, first = 92, second = 93;
        const int prefab = 55, firstCrate = 600, secondCrate = 601;
        const string world = "simultaneous-bound-freight";
        var config = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, config);
        var position = WorldServerHost.GoldRockHandInCenter;
        host.Database.AddStarterVessel(10, position);
        PlayerRecord Join(uint sid)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Freighter " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = position;
            uint netId = AuthenticateModClient(host, tx, sid, id, player.Name, null, out bool rejected,
                gameVersion: "1.0.3", coreFeatures: HelloExtClientFeatures.MissionPortPolicy |
                    HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
                    HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo);
            Assert(!rejected && netId != 0, "bound hand-in fixture is eligible");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = position, Rot = Quaternion.identity });
            return player;
        }
        var owner = Join(leader);
        var a = Join(first);
        var b = Join(second);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(owner.PlayerId, "Freighters", false, now, out string err), err);
        Assert(host.Economy.JoinCrew(a.PlayerId, owner.CrewId, now, out err), err);
        Assert(host.Economy.JoinCrew(b.PlayerId, owner.CrewId, now, out err), err);
        long serverSim = host.ClockMs + 2000L;
        host.Tick(serverSim);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == host.SessionsByIdInternal[leader].NetId,
            "fixture has a separate current leader");
        var crew = host.Database.Crews[owner.CrewId];
        var journal = new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0,
            GoodPrefabIndex = prefab, GoodCount = 2, TotalPrice = 50, Distance = 2f, DueDay = host.Database.GameDay };
        Guid freight = Guid.NewGuid();
        Assert(host.Economy.AcceptFreight(owner, crew, journal, freight, now), "register tested freight generation");
        void AddCrate(uint item, PlayerRecord holder)
        {
            Assert(host.Economy.RegisterFreight(owner, new ItemRecord { ItemId = item, PrefabIndex = prefab,
                MissionIndex = 1, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId,
                Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = holder.PlayerId, LocalPos = position },
                freight, now, out _), "register exact crate in follower's hand");
        }
        AddCrate(firstCrate, a);
        AddCrate(secondCrate, b);
        var snapshot = host.Database.CloneSnapshot();
        int cashA = a.Currencies[0], cashB = b.Currencies[0], cashOwner = owner.Currencies[0];
        int repA = a.Reputation[0], repB = b.Reputation[1];
        MissionDeliverMsg Prepare(uint sid, int cargoId, uint requestId)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sid, new MissionDeliverMsg { InstanceId = cargoId, PrefabIndex = prefab,
                PortIndex = 0, RequestId = requestId, PrepareOnly = true });
            var envelope = tx.Sent.Where(p => p.SessionId == leader).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
                .Single(x => x.InnerMsgType == MsgType.MissionDeliver);
            var wire = new MissionDeliverMsg();
            wire.Deserialize(new NetDataReader(envelope.InnerPayload));
            Assert(wire.PrepareOnly && wire.InstanceId == cargoId, "confirm each physical crate without consuming it");
            return wire;
        }
        var one = Prepare(first, firstCrate, 0x80000081u);
        var two = Prepare(second, secondCrate, 0x80000082u);
        Assert(one.RequestId != two.RequestId && crew.SavedMissions.Single().DeliveredGoods == 0,
            "both actual crates await the leader concurrently");
        tx.Sent.Clear();
        foreach (var request in new[] { two, one, two, one })
            SendModWireMsg(host, leader, new MissionDeliverResultMsg { RequestId = request.RequestId,
                Delivered = true, Text = "PREPARED_DELIVER:1:0" });
        var confirmations = tx.Sent.Where(x => x.Msg is MissionDeliverResultMsg result && result.Delivered)
            .Select(x => (x.SessionId, (MissionDeliverResultMsg)x.Msg)).ToArray();
        Assert(confirmations.Length == 2 && confirmations[0].SessionId == second &&
            confirmations[0].Item2.Text.Contains("(1 / 2)") &&
            confirmations[1].SessionId == first && confirmations[1].Item2.Text.Contains("(2 / 2). Mission complete."),
            "both hand-ins succeed exactly once using the live progress and each gets a correct receipt");
        Assert(crew.SavedMissions.Count == 0 && host.Database.Items[firstCrate].Placement == ItemPlacementKind.Tombstone &&
            host.Database.Items[secondCrate].Placement == ItemPlacementKind.Tombstone && a.Currencies[0] == cashA + 17 &&
            b.Currencies[0] == cashB + 17 && owner.Currencies[0] == cashOwner + 16 &&
            a.Reputation[0] == repA + 6 && b.Reputation[1] == repB + 6,
            "no lost crate, payout or source and destination reputation");
        WalJournal.ScanReadOnly(Path.Combine(root, world), snapshot.LastOperationId, out var records);
        var engine = new EconomyEngine(snapshot, host.Wal, new ReceiptCache());
        Assert(records.Count == 2, "one durable commit per accepted crate");
        foreach (var record in records) engine.ApplyWalReplay(record);
        Assert(snapshot.Crews[crew.CrewId].SavedMissions.Count == 0 &&
            snapshot.Items[firstCrate].Placement == ItemPlacementKind.Tombstone &&
            snapshot.Items[secondCrate].Placement == ItemPlacementKind.Tombstone &&
            snapshot.Players[b.PlayerId].Currencies[0] == cashB + 17,
            "cold replay does not need the confirmation queue or pre-settlement journal");

        // A follower's native observation and periodic world pose have
        // independent arrival times. Do not lose a real arrival or credit a
        // crate which never reaches the surveyed hand-in after the round trip.
        journal.GoodCount = 1;
        journal.TotalPrice = 25;
        freight = Guid.NewGuid();
        Assert(host.Economy.AcceptFreight(owner, crew, journal, freight, now), "next delivery generation");
        AddCrate(602, a);
        void MoveA(Vector3 pos) => SendModWireMsg(host, first, new PlayerStateMsg
        {
            NetId = host.SessionsByIdInternal[first].NetId, Frame = CoordFrame.World,
            Pos = pos, Rot = Quaternion.identity,
        });
        MoveA(position + new Vector3(22f, 0f, 0f));
        ulong before = host.Database.LastOperationId;
        var pending = Prepare(first, 602, 0x80000083u);
        SendModWireMsg(host, leader, new MissionDeliverResultMsg { RequestId = pending.RequestId,
            Delivered = true, Text = "PREPARED_DELIVER:1:0" });
        Assert(host.Database.LastOperationId == before, "leader's reply alone is not an authoritative arrival sample");
        host.Tick(serverSim += 800L);
        Assert(host.Database.LastOperationId == before && tx.Sent.Any(p => p.SessionId == first &&
            p.Msg is MissionDeliverResultMsg m && m.RequestId == 0x80000083u && !m.Delivered),
            "a stale pose without a newer arrival reports a clean retry and retains the crate");
        pending = Prepare(first, 602, 0x80000084u);
        SendModWireMsg(host, leader, new MissionDeliverResultMsg { RequestId = pending.RequestId,
            Delivered = true, Text = "PREPARED_DELIVER:1:0" });
        MoveA(position);
        host.Tick(serverSim += 800L);
        Assert(host.Database.LastOperationId == before + 1 &&
            host.Database.Items[602].Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Any(p => p.SessionId == first && p.Msg is MissionDeliverResultMsg m &&
                m.RequestId == 0x80000084u && m.Delivered),
            "a late arrival sample settles automatically without a second trip through the trigger");
    }

    private static void CheckStaleMissionRouteRetry(string root, bool disconnectLeader, string nextLeaderVersion = "1.0.2",
        string requesterVersion = "1.0.2")
    {
        string world = (disconnectLeader ? "mission-retry-leader" : "mission-retry-requester") +
            "-" + nextLeaderVersion + "-" + requesterVersion;
        var config = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, config);
        var position = WorldServerHost.GoldRockHandInCenter;
        host.Database.AddStarterVessel(10, position);
        var players = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(),
            IdentityCrypto.GenerateIdentity() };
        var nets = new uint[3];
        const uint oldLeader = 91, nextLeader = 92, firstRequester = 93, reconnectedRequester = 94;
        const int firstCrate = 578, retryCrate = 579, prefab = 55;

        void Join(uint session, int index)
        {
            var id = players[index];
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor" + index, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = position;
            nets[index] = AuthenticateModClient(host, tx, session, id, player.Name, null, out bool rejected,
                gameVersion: index == 1 ? nextLeaderVersion : index == 2 ? requesterVersion : "1.0.2",
                coreFeatures: HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery);
            Assert(!rejected && nets[index] != 0 && host.SessionsByIdInternal[session].SupportsCrewPreparedMissionDelivery,
                "same or mixed surveyed mission cohort admitted");
            SendModWireMsg(host, session, new PlayerStateMsg { NetId = nets[index], Frame = CoordFrame.World,
                Pos = position, Rot = Quaternion.identity });
        }
        Join(oldLeader, 0);
        Join(nextLeader, 1);
        Join(firstRequester, 2);
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == nets[0], "initial freight leader");

        var actor = host.Database.Players[players[2].PlayerId];
        var crew = host.Database.Crews[actor.CrewId];
        crew.SavedMissions.Add(new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0,
            GoodPrefabIndex = prefab, GoodCount = 2, TotalPrice = 80, Distance = 2f, DueDay = host.Database.GameDay });
        foreach (int id in new[] { firstCrate, retryCrate })
            host.Database.Items[(uint)id] = new ItemRecord { ItemId = (uint)id, PrefabIndex = prefab,
                MissionIndex = 1, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId, LocalPos = position };

        MissionDeliverMsg ObservePreparation(uint sendSession, uint leaderSession, int cargoId, uint requestId)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sendSession, new MissionDeliverMsg { InstanceId = cargoId, PrefabIndex = prefab,
                PortIndex = 0, RequestId = requestId });
            var envelope = tx.Sent.Where(p => p.SessionId == leaderSession).Select(p => p.Msg)
                .OfType<RelayStampedEnvelopeMsg>().SingleOrDefault(e => e.InnerMsgType == MsgType.MissionDeliver);
            Assert(envelope != null, "current leader must see fresh hand-in for the same mission without waiting 30s");
            var request = new MissionDeliverMsg();
            request.Deserialize(new NetDataReader(envelope.InnerPayload));
            Assert(request.PrepareOnly && request.InstanceId == cargoId, "hand-in is prepared without consuming a crate");
            return request;
        }

        var stale = ObservePreparation(firstRequester, oldLeader, firstCrate, 0x80000081u);
        tx.Sent.Clear();
        SendModWireMsg(host, firstRequester, new MissionDeliverMsg { InstanceId = retryCrate, PrefabIndex = prefab,
            PortIndex = 0, RequestId = 0x80000082u });
        Assert(tx.Sent.Any(p => p.SessionId == firstRequester && p.Msg is MissionDeliverResultMsg m && !m.Delivered) &&
            !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg m && m.InnerMsgType == MsgType.MissionDeliver),
            "a live hand-in still reserves the same mission");

        uint requester = firstRequester, leader = oldLeader;
        if (disconnectLeader)
        {
            host.OnPeerDisconnected(oldLeader, "fixture leader disappeared");
            leader = nextLeader;
        }
        else
        {
            host.OnPeerDisconnected(firstRequester, "fixture requester reconnects");
            Join(reconnectedRequester, 2);
            requester = reconnectedRequester;
        }
        host.Tick(host.ClockMs + 4000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == nets[disconnectLeader ? 1 : 0],
            "updated freight topology after the disconnect");

        ulong before = host.Database.LastOperationId;
        int balance = actor.Currencies[0];
        var fresh = ObservePreparation(requester, leader, retryCrate, 0x80000083u);
        Assert(stale.RequestId != fresh.RequestId, "a fresh request receives a distinct transient token");
        SendModWireMsg(host, disconnectLeader ? oldLeader : leader, new MissionDeliverResultMsg
        {
            RequestId = stale.RequestId, Delivered = true, Text = "SOLO_DELIVER:1:0",
        });
        Assert(host.Database.LastOperationId == before && actor.Currencies[0] == balance &&
            crew.SavedMissions.Single().DeliveredGoods == 0 &&
            host.Database.Items[firstCrate].Placement != ItemPlacementKind.Tombstone,
            "a delayed reply for an invalidated route cannot consume cargo or change the journal or wallet");
        SendModWireMsg(host, leader, new MissionDeliverResultMsg
        {
            RequestId = fresh.RequestId, Delivered = true, Text = "SOLO_DELIVER:1:0",
        });
        Assert(host.Database.LastOperationId == before + 1 && actor.Currencies[0] == balance + 40 &&
            crew.SavedMissions.Single().DeliveredGoods == 1 &&
            host.Database.Items[retryCrate].Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Any(p => p.SessionId == requester && p.Msg is MissionDeliverResultMsg ok &&
                ok.RequestId == 0x80000083u && ok.Delivered),
            "the retry delivers exactly once under the current authority");
    }
}
