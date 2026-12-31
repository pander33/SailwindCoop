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

    private static void TestForeignBubbleLeaderMissionOwnershipSync(string root)
    {
        const uint leaderSid = 91, carrierSid = 92;
        const int prefab = 26;
        string world = "foreign-leader-mission-ownership";
        var config = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, config);
        Vector3 destPos = WorldServerHost.GoldRockHandInCenter;
        Assert(host.Ports.TryGetPort(9, out var originPort), "origin port 9 exists");
        Vector3 originPos = new Vector3(originPort.X, 2f, originPort.Z);
        var leaderVessel = host.Database.AddStarterVessel(10, destPos);
        var carrierVessel = host.Database.AddStarterVessel(10, originPos);

        var features = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery |
            HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.ReleasedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionReputationFence |
            HelloExtClientFeatures.BoundMissionCargo |
            HelloExtClientFeatures.CanonicalMissionAcceptV1;

        PlayerRecord Join(uint sid, string name, Vector3 pos, VesselRecord boat)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = pos;
            uint netId = AuthenticateModClient(host, tx, sid, id, player.Name, null, out bool rejected,
                gameVersion: "1.0.4", coreFeatures: features);
            Assert(!rejected && netId != 0, name + " joins");
            boat.OwnerCrewId = player.CrewId;
            boat.OriginalOwnerPlayerId = player.PlayerId;
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = pos, Rot = Quaternion.identity });
            return player;
        }

        var leaderPlayer = Join(leaderSid, "DestLeader", destPos, leaderVessel);
        var carrierPlayer = Join(carrierSid, "DistantCarrier", originPos, carrierVessel);
        long now = host.ClockMs + 2000L;
        host.Tick(now);
        Assert(host.SessionsByIdInternal[leaderSid].Routing.BubbleId !=
            host.SessionsByIdInternal[carrierSid].Routing.BubbleId, "players start in separate bubbles");

        // 1. Canonical mission accept (2 crates) at distant origin port does not send ItemOwnershipMsg to leader at destination.
        tx.Sent.Clear();
        var accept = new CanonicalMissionAcceptRequest
        {
            RequestId = Guid.NewGuid(), WorldEpoch = host.Database.WorldEpoch, CrewId = carrierPlayer.CrewId,
            JournalRevision = host.Database.DomainRevision,
            Offer = new MissionEntry { OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = prefab,
                GoodCount = 2, TotalPrice = 80, Distance = 2f, DueDay = host.Database.GameDay + 2 },
            DockPosition = originPos, DockRotation = Quaternion.identity,
        };
        host.HandleCanonicalMissionAccept(host.SessionsByIdInternal[carrierSid], accept.Pack(), now);
        var crates = host.Database.Items.Values.Where(i => i.PrefabIndex == prefab && i.MissionIndex >= 0)
            .OrderBy(i => i.ItemId).ToArray();
        Assert(crates.Length == 2, "two mission crates minted");
        var firstCrate = crates[0];
        var secondCrate = crates[1];
        Guid expectedOwner = firstCrate.AccessMode == ItemAccessMode.Crew ? firstCrate.OwnerCrewId : firstCrate.OwnerPlayerId;
        Assert(!tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ItemOwnershipMsg o && o.ItemId == firstCrate.ItemId),
            "distant destination leader did not receive shore-scoped ownership on canonical accept");

        // Also place an ordinary owned non-mission item + a simulated evicted container subtree on carrierVessel.
        const uint ordinaryOwnedId = 9001u, evictedParentId = 9002u, evictedChildId = 9004u;
        host.Database.Items[ordinaryOwnedId] = new ItemRecord
        {
            ItemId = ordinaryOwnedId, PrefabIndex = 12, MissionIndex = -1,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = carrierPlayer.PlayerId,
            Placement = ItemPlacementKind.VesselDeck, VesselId = carrierVessel.VesselId,
            LocalPos = Vector3.zero, LocalRot = Quaternion.identity, ItemRevision = 2,
        };
        host.Database.Items[evictedParentId] = new ItemRecord
        {
            ItemId = evictedParentId, PrefabIndex = 12, MissionIndex = -1,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = carrierPlayer.PlayerId,
            Placement = ItemPlacementKind.VesselDeck, VesselId = carrierVessel.VesselId,
            LocalPos = Vector3.zero, LocalRot = Quaternion.identity, ItemRevision = 3,
        };
        host.Database.Items[evictedChildId] = new ItemRecord
        {
            ItemId = evictedChildId, PrefabIndex = 12, MissionIndex = -1,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = carrierPlayer.PlayerId,
            Placement = ItemPlacementKind.Container, VesselId = carrierVessel.VesselId,
            ParentItemId = evictedParentId, LocalPos = Vector3.zero, LocalRot = Quaternion.identity, ItemRevision = 3,
        };
        host.SessionsByIdInternal[leaderSid].EvictedLiveItems = new System.Collections.Generic.HashSet<uint>
        {
            evictedParentId, evictedChildId,
        };

        // 2. Carrier loads crates onto boat and sails into prewarm range (~2 km):
        //    - Mission cargo gets ItemOwnershipMsg strictly before BubblePrewarmMsg on InteractiveChannel ReliableOrdered.
        //    - Ordinary non-mission owned deck items are NOT spammed as ItemOwnershipMsg.
        //    - Previously evicted nested container subtree gets parent-first explicit baseline restores + ownership.
        foreach (var c in crates)
        {
            c.Placement = ItemPlacementKind.VesselDeck;
            c.VesselId = carrierVessel.VesselId;
            c.LocalPos = Vector3.zero;
            c.LocalRot = Quaternion.identity;
        }
        Vector3 prewarmPos = destPos + new Vector3(2000f, 0f, 0f);
        carrierVessel.RealPos = prewarmPos;
        SendModWireMsg(host, carrierSid, new PlayerStateMsg { NetId = host.SessionsByIdInternal[carrierSid].NetId,
            Frame = CoordFrame.World, Pos = prewarmPos, Rot = Quaternion.identity });
        tx.Sent.Clear();
        host.Tick(now += 2000L);
        var leaderPackets = tx.Sent.Where(p => p.SessionId == leaderSid).ToList();
        int prewarmOwnIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is ItemOwnershipMsg o && o.ItemId == firstCrate.ItemId &&
            o.Mode == (byte)firstCrate.AccessMode && o.Owner == expectedOwner && o.MissionIndex == firstCrate.MissionIndex);
        int prewarmIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is BubblePrewarmMsg bp &&
            bp.IncomingVessels.Any(v => v.BoatIndex == carrierVessel.BoatIndex && v.DeckItems.Any(d => d.ItemId == firstCrate.ItemId)));
        Assert(prewarmOwnIdx >= 0 && prewarmIdx > prewarmOwnIdx,
            "prewarm manifest sends mission cargo ItemOwnershipMsg strictly before BubblePrewarmMsg on InteractiveChannel");
        Assert(!leaderPackets.Any(p => p.Msg is ItemOwnershipMsg o && o.ItemId == ordinaryOwnedId),
            "prewarm manifest does not emit ownership spam for ordinary non-mission deck items");
        int reviveParentIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is SpawnObjectMsg sp && sp.InstanceId == (int)evictedParentId && sp.IsBaselineItem && sp.IsSnapshot);
        int reviveChildIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is SpawnObjectMsg sp && sp.InstanceId == (int)evictedChildId && sp.CrateId == (int)evictedParentId &&
            sp.IsBaselineItem && sp.IsSnapshot);
        Assert(reviveParentIdx >= 0 && reviveChildIdx > reviveParentIdx && prewarmIdx > reviveChildIdx &&
            !host.SessionsByIdInternal[leaderSid].EvictedLiveItems.Contains(evictedParentId) &&
            !host.SessionsByIdInternal[leaderSid].EvictedLiveItems.Contains(evictedChildId),
            "previously evicted container subtree revives parent-first before BubblePrewarmMsg");

        // 2b. Evicted shore item revives with explicit baseline restore when leader is within nearby shore hydration range.
        const uint evictedShoreId = 9005u;
        host.Database.Items[evictedShoreId] = new ItemRecord
        {
            ItemId = evictedShoreId, PrefabIndex = 12, MissionIndex = -1,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = carrierPlayer.PlayerId,
            Placement = ItemPlacementKind.WorldShore, LocalPos = destPos + new Vector3(5f, 0f, 0f),
            LocalRot = Quaternion.identity, ItemRevision = 4,
        };
        host.SessionsByIdInternal[leaderSid].EvictedLiveItems.Add(evictedShoreId);
        // Shift leader slightly (>40m reset not needed after 15s scan interval; advance 16s to rescan shore grid).
        tx.Sent.Clear();
        host.Tick(now += 16000L);
        Assert(tx.Sent.Any(p => p.SessionId == leaderSid && p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is SpawnObjectMsg sp && sp.InstanceId == (int)evictedShoreId && sp.IsBaselineItem && sp.IsSnapshot) &&
            !host.SessionsByIdInternal[leaderSid].EvictedLiveItems.Contains(evictedShoreId),
            "nearby shore hydration revives evicted shore item with explicit baseline restore");

        // 3. Carrier enters leader's bubble at destination port; leader stays bubble leader.
        carrierVessel.RealPos = destPos + new Vector3(20f, 0f, 0f);
        SendModWireMsg(host, carrierSid, new PlayerStateMsg { NetId = host.SessionsByIdInternal[carrierSid].NetId,
            Frame = CoordFrame.World, Pos = destPos, Rot = Quaternion.identity });
        host.Tick(now += 2000L);
        uint mergedBubble = host.SessionsByIdInternal[leaderSid].Routing.BubbleId;
        Assert(mergedBubble != 0 && mergedBubble == host.SessionsByIdInternal[carrierSid].Routing.BubbleId &&
            host.Clusterer.CurrentBubbles[mergedBubble].LeaderNetId == host.SessionsByIdInternal[leaderSid].NetId,
            "carrier joined destination leader's bubble");

        // 4. ForwardMissionDelivery pushes ItemOwnershipMsg strictly before relayed MissionDeliverMsg,
        //    and completing SOLO_DELIVER settles crate 1 cleanly.
        firstCrate.Placement = ItemPlacementKind.PlayerHand;
        firstCrate.HolderPlayerId = carrierPlayer.PlayerId;
        firstCrate.VesselId = Guid.Empty;
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new MissionDeliverMsg { InstanceId = (int)firstCrate.ItemId, PrefabIndex = prefab,
            PortIndex = 0, RequestId = 0x80000091u, PrepareOnly = true });
        leaderPackets = tx.Sent.Where(p => p.SessionId == leaderSid).ToList();
        int deliverOwnIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is ItemOwnershipMsg o && o.ItemId == firstCrate.ItemId &&
            o.Mode == (byte)firstCrate.AccessMode && o.Owner == expectedOwner && o.MissionIndex == firstCrate.MissionIndex);
        int deliverEnvIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.MissionDeliver);
        Assert(deliverOwnIdx >= 0 && deliverEnvIdx > deliverOwnIdx,
            "ForwardMissionDelivery sends ItemOwnershipMsg strictly before MissionDeliver on InteractiveChannel");
        var deliverWire = new MissionDeliverMsg();
        deliverWire.Deserialize(new NetDataReader(((RelayStampedEnvelopeMsg)leaderPackets[deliverEnvIdx].Msg).InnerPayload));
        Assert(deliverWire.PrepareOnly && deliverWire.InstanceId == (int)firstCrate.ItemId && deliverWire.PortIndex == 0,
            "decoded MissionDeliver matches crate and destination");
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSid, new MissionDeliverResultMsg
        {
            RequestId = deliverWire.RequestId, Delivered = true, Text = "SOLO_DELIVER:" + firstCrate.MissionIndex + ":0",
        });
        Assert(host.Database.Items[firstCrate.ItemId].Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Any(p => p.SessionId == carrierSid && p.Msg is MissionDeliverResultMsg r &&
                r.RequestId == 0x80000091u && r.Delivered),
            "foreign leader prepared delivery settles crate 1");

        // 5. ObserveMissionRelease pushes ItemOwnershipMsg strictly before relayed Drop ItemRequestMsg on crate 2,
        //    and NEVER turns an evicted PlayerHand item into a loose world-frame baseline SpawnObjectMsg.
        secondCrate.Placement = ItemPlacementKind.PlayerHand;
        secondCrate.HolderPlayerId = carrierPlayer.PlayerId;
        secondCrate.VesselId = Guid.Empty;
        host.SessionsByIdInternal[leaderSid].EvictedLiveItems.Add(secondCrate.ItemId);
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new ItemRequestMsg { Action = ItemAction.Drop, InstanceId = (int)secondCrate.ItemId,
            PrefabIndex = prefab, RequestId = 42u, Pos = destPos, Rot = Quaternion.identity });
        leaderPackets = tx.Sent.Where(p => p.SessionId == leaderSid).ToList();
        int dropOwnIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is ItemOwnershipMsg o && o.ItemId == secondCrate.ItemId &&
            o.Mode == (byte)secondCrate.AccessMode && o.Owner == expectedOwner && o.MissionIndex == secondCrate.MissionIndex);
        int dropEnvIdx = leaderPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
            p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.ItemRequest);
        Assert(dropOwnIdx >= 0 && dropEnvIdx > dropOwnIdx &&
            !leaderPackets.Any(p => p.Msg is SpawnObjectMsg sp && sp.InstanceId == (int)secondCrate.ItemId),
            "ObserveMissionRelease sends ItemOwnershipMsg before Drop without emitting loose world spawn for PlayerHand");
        var dropWire = new ItemRequestMsg();
        dropWire.Deserialize(new NetDataReader(((RelayStampedEnvelopeMsg)leaderPackets[dropEnvIdx].Msg).InnerPayload));
        Assert(dropWire.Action == ItemAction.Drop && dropWire.InstanceId == (int)secondCrate.ItemId && dropWire.RequestId == 42u,
            "decoded Drop ItemRequest matches crate 2");

        // 6. Foreign crew cannot claim an ambiguous imported public mission crate.
        const uint publicCrateId = 9003u;
        var legacyJournal = new MissionEntry { MissionIndex = 3, OriginPort = 9, DestinationPort = 0,
            GoodPrefabIndex = prefab, GoodCount = 1, TotalPrice = 60, Distance = 2f, DueDay = host.Database.GameDay + 2 };
        host.Database.Crews[leaderPlayer.CrewId].SavedMissions.Add(legacyJournal);
        host.Database.Crews[carrierPlayer.CrewId].SavedMissions.Add(legacyJournal);
        host.Database.Items[publicCrateId] = new ItemRecord
        {
            ItemId = publicCrateId, PrefabIndex = prefab, MissionIndex = 3,
            AccessMode = ItemAccessMode.Public, Placement = ItemPlacementKind.WorldShore, LocalPos = destPos,
        };
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new MissionDeliverMsg { InstanceId = (int)publicCrateId, PrefabIndex = prefab,
            PortIndex = 0, RequestId = 0x80000099u, PrepareOnly = true });
        Assert(!tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.MissionDeliver) &&
            tx.Sent.Any(p => p.SessionId == carrierSid && p.Msg is MissionDeliverResultMsg r &&
                r.RequestId == 0x80000099u && !r.Delivered) &&
            host.Database.Items[publicCrateId].Placement != ItemPlacementKind.Tombstone,
            "foreign crew cannot steal or destroy an ambiguous public mission crate");
    }

    // An item removed from a client while its row stays live must come back as soon as that client can see it again.
    private static void TestEvictedLiveCargoRevival(string root)
    {
        const uint leaderSid = 93, carrierSid = 94;
        const int prefab = 26;
        string world = "evicted-live-cargo-revival";
        var config = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, config);
        Vector3 destPos = WorldServerHost.GoldRockHandInCenter;
        Vector3 prewarmPos = destPos + new Vector3(2000f, 0f, 0f);
        var leaderVessel = host.Database.AddStarterVessel(10, destPos);
        var carrierVessel = host.Database.AddStarterVessel(10, prewarmPos);
        // The hull can be announced as early as authentication. Seed this row
        // before any manifest so the first compact prewarm is also exercised.
        const uint unsoldDeck = 9160u;
        host.Database.Items[unsoldDeck] = new ItemRecord
        {
            ItemId = unsoldDeck, PrefabIndex = prefab, IsSold = false, ItemRevision = 2,
            Placement = ItemPlacementKind.VesselDeck, VesselId = carrierVessel.VesselId,
            LocalPos = new Vector3(1f, 0f, 0f), LocalRot = Quaternion.identity,
        };
        var features = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.ReleasedMissionDelivery | HelloExtClientFeatures.PreparedMissionReputationFence |
            HelloExtClientFeatures.BoundMissionCargo;

        PlayerRecord Join(uint sid, string name, Vector3 pos, VesselRecord boat)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = pos;
            uint netId = AuthenticateModClient(host, tx, sid, id, player.Name, null, out bool rejected,
                gameVersion: "1.0.4", coreFeatures: features);
            Assert(!rejected && netId != 0, name + " joins");
            boat.OwnerCrewId = player.CrewId;
            boat.OriginalOwnerPlayerId = player.PlayerId;
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = pos, Rot = Quaternion.identity });
            return player;
        }

        Join(leaderSid, "AreaLeader", destPos, leaderVessel);
        var carrier = Join(carrierSid, "CargoCarrier", prewarmPos, carrierVessel);
        var leaderSession = host.SessionsByIdInternal[leaderSid];
        var carrierSession = host.SessionsByIdInternal[carrierSid];

        ItemRecord Add(uint id, ItemPlacementKind placement, Guid vessel, Vector3 pos, uint parent = 0u) =>
            host.Database.Items[id] = new ItemRecord
            {
                ItemId = id, PrefabIndex = prefab, MissionIndex = -1, AccessMode = ItemAccessMode.Personal,
                OwnerPlayerId = carrier.PlayerId, Placement = placement, VesselId = vessel, ParentItemId = parent,
                LocalPos = pos, LocalRot = Quaternion.identity, ItemRevision = 2,
            };
        void Evict(params uint[] ids)
        {
            foreach (uint id in ids)
                host.PublishItemUpdateExternal(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)id });
        }
        bool Evicted(uint id) => leaderSession.EvictedLiveItems?.Contains(id) == true;
        int Restored(uint id) => tx.Sent.FindIndex(p => p.SessionId == leaderSid && p.Channel == PeerExt.InteractiveChannel &&
            p.Msg is SpawnObjectMsg s && s.InstanceId == (int)id && s.IsBaselineItem && s.IsSnapshot);

        const uint crate = 9101u, child = 9102u, dead = 9103u;
        Add(crate, ItemPlacementKind.VesselDeck, carrierVessel.VesselId, Vector3.zero);
        Add(child, ItemPlacementKind.Container, carrierVessel.VesselId, Vector3.zero, crate).IsSold = false;
        Add(dead, ItemPlacementKind.VesselDeck, carrierVessel.VesselId, Vector3.zero);
        long now = host.ClockMs + 2000L;
        host.Tick(now);
        host.Tick(now += 2000L);
        Assert(leaderSession.Routing.BubbleId != carrierSession.Routing.BubbleId &&
            tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is BubblePrewarmMsg m &&
                m.IncomingVessels.Any(v => v.BoatIndex == carrierVessel.BoatIndex)),
            "the approaching boat is already prewarmed for a separate area leader");
        Assert(Restored(unsoldDeck) >= 0 && !((SpawnObjectMsg)tx.Sent[Restored(unsoldDeck)].Msg).Sold,
            "compact prewarm manifest is supplemented with the exact unsold deck baseline");

        // 1. Every removal of a live row is remembered, whichever server path sent it. A removal of a dead row is final.
        host.Database.Items[dead].Placement = ItemPlacementKind.Tombstone;
        tx.Sent.Clear();
        Evict(child, crate, dead);
        Assert(Evicted(crate) && Evicted(child) && !Evicted(dead), "only live rows wait for a restore");

        // 2. The boat is already known, so no new manifest is due. Its evicted cargo still comes back, parent first.
        host.Tick(now += 2000L);
        Assert(Restored(crate) >= 0 && Restored(child) > Restored(crate) && Restored(dead) < 0 &&
            !Evicted(crate) && !Evicted(child),
            "cargo evicted after the prewarm returns without a new boat manifest");
        Assert(((SpawnObjectMsg)tx.Sent[Restored(crate)].Msg).Sold &&
            !((SpawnObjectMsg)tx.Sent[Restored(child)].Msg).Sold &&
            !host.Database.Items[child].IsSold,
            "restoring visible cargo must preserve both sold flags in the original durable rows");
        tx.Sent.Clear();
        host.Tick(now += 2000L);
        Assert(Restored(crate) < 0 && Restored(child) < 0, "a restored item is not restored again");

        // 3. Shore cargo returns at the same distance at which the original move is announced, and not farther.
        const uint near = 9104u, far = 9105u;
        Add(near, ItemPlacementKind.WorldShore, Guid.Empty, destPos + new Vector3(0f, 0f, 900f));
        Add(far, ItemPlacementKind.WorldShore, Guid.Empty, destPos + new Vector3(0f, 0f, 1500f));
        Evict(near, far);
        tx.Sent.Clear();
        host.Tick(now += 2000L);
        Assert(Restored(near) >= 0 && !Evicted(near) && Restored(far) < 0 && Evicted(far),
            "evicted shore cargo follows the shore announcement radius");

        // 4a. The arriving carrier still holds mission cargo; the new area leader must see it before any action.
        //    Player movement has advanced since the last accepted hand pose in the carrier's former bubble.
        var arrivingJournal = new MissionEntry { MissionIndex = 4, OriginPort = 9, DestinationPort = 0,
            GoodPrefabIndex = prefab, GoodCount = 1, TotalPrice = 40, Distance = 2f, DueDay = host.Database.GameDay + 2 };
        host.Database.Crews[carrier.CrewId].SavedMissions.Add(arrivingJournal);
        uint arrivingId = host.Database.AllocateItemId();
        var arriving = Add(arrivingId, ItemPlacementKind.WorldShore, Guid.Empty, prewarmPos);
        arriving.MissionIndex = arrivingJournal.MissionIndex;
        Assert(host.Clusterer.CurrentBubbles[carrierSession.Routing.BubbleId].LeaderNetId == carrierSession.NetId,
            "carrier leads its former area");
        SendModWireMsg(host, carrierSid, new ItemStateMsg { InstanceId = (int)arrivingId, PrefabIndex = prefab,
            Revision = 3, Tick = now, HolderNetId = carrierSession.NetId, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = prewarmPos + new Vector3(0, 1, 0), Rot = Quaternion.identity,
            Health = 100f, Amount = 1f, Sold = true });
        Assert(arriving.Placement == ItemPlacementKind.PlayerHand && arriving.HolderPlayerId == carrier.PlayerId &&
            !Evicted(arrivingId), "ordinary pickup was accepted in the former area; new leader never evicted it");
        // The other hand carries ordinary unassigned cargo. Its stale-pose policy must stay unchanged.
        uint ordinaryId = host.Database.AllocateItemId();
        var ordinary = Add(ordinaryId, ItemPlacementKind.WorldShore, Guid.Empty, prewarmPos);
        SendModWireMsg(host, carrierSid, new ItemStateMsg { InstanceId = (int)ordinaryId, PrefabIndex = prefab,
            Revision = 3, Tick = now, HolderNetId = carrierSession.NetId, Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = prewarmPos + new Vector3(1, 1, 0), Rot = Quaternion.identity,
            Health = 100f, Amount = 1f, Sold = true });
        Assert(ordinary.Placement == ItemPlacementKind.PlayerHand, "ordinary unassigned cargo is held in the other hand");
        tx.Sent.Clear();
        // The carrier reaches the new area before a fresh hand sample is available.
        SendModWireMsg(host, carrierSid, new PlayerStateMsg { NetId = carrierSession.NetId, Frame = CoordFrame.World,
            Pos = destPos, Rot = Quaternion.identity });
        host.Tick(now += 2000L);
        Assert(host.Clusterer.CurrentBubbles[carrierSession.Routing.BubbleId].LeaderNetId == leaderSession.NetId,
            "carrier enters area led by a different player");
        bool IsArrivingHand(SpawnObjectMsg s) => PublicHandSnapshot.IsSnapshot(s) && s.InstanceId == (int)arrivingId;
        var arrivingPushes = tx.Sent.Where(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg s && IsArrivingHand(s)).ToArray();
        Assert(arrivingPushes.Length == 1 && arrivingPushes[0].Msg is SpawnObjectMsg hand &&
            hand.HolderNetId == carrierSession.NetId && hand.Revision == arriving.ItemRevision && hand.Frame == CoordFrame.World &&
            (hand.Pos - destPos).sqrMagnitude < 1f && hand.Vel == Vector3.zero,
            "new leader sees arriving held mission crate before any drop or hand-in");
        Assert(!tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg s &&
            s.InstanceId == (int)ordinaryId && PublicHandSnapshot.IsSnapshot(s)),
            "stale ordinary hand still waits for a new pose");
        Assert(arriving.LocalPos == prewarmPos && arriving.HolderPlayerId == carrier.PlayerId &&
            arriving.OwnerPlayerId == carrier.PlayerId, "visual replay does not change durable placement or custody");
        tx.Sent.Clear();
        host.Tick(now += 2000L);
        Assert(!tx.Sent.Any(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg s && IsArrivingHand(s)),
            "unchanged area does not replay the arriving hand again");
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new ItemRequestMsg { Action = ItemAction.Drop, InstanceId = (int)arrivingId,
            PrefabIndex = prefab, RequestId = 44u, Pos = destPos, Rot = Quaternion.identity });
        Assert(tx.Sent.Count(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.ItemRequest) == 1,
            "ordinary drop reaches new leader exactly once");
        int rowCount = host.Database.Items.Count;
        SendModWireMsg(host, leaderSid, new ItemStateMsg { InstanceId = (int)arrivingId, PrefabIndex = prefab,
            Revision = 4, Tick = now + 1, HolderNetId = 0, Requester = carrierSession.NetId, RequestId = 44u,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = destPos, Rot = Quaternion.identity,
            Health = 100f, Amount = 1f, Sold = true });
        Assert(arriving.Placement == ItemPlacementKind.WorldShore && arriving.HolderPlayerId == Guid.Empty &&
            host.Database.Items.Count == rowCount && arriving.MissionIndex == arrivingJournal.MissionIndex,
            "the same mission crate settles on shore with no duplicate item");
        tx.Sent.Clear();

        // 4. The carrier takes evicted cargo in hand into the leader's area. The leader gets a held copy before
        //    the hand-in and before the drop, never a loose one.
        SendModWireMsg(host, carrierSid, new PlayerStateMsg { NetId = carrierSession.NetId, Frame = CoordFrame.World,
            Pos = destPos, Rot = Quaternion.identity });
        host.Tick(now += 2000L);
        uint bubble = leaderSession.Routing.BubbleId;
        Assert(bubble != 0 && bubble == carrierSession.Routing.BubbleId &&
            host.Clusterer.CurrentBubbles[bubble].LeaderNetId == leaderSession.NetId, "the carrier joined the leader's area");
        var journal = new MissionEntry { MissionIndex = 2, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = prefab,
            GoodCount = 2, TotalPrice = 60, Distance = 2f, DueDay = host.Database.GameDay + 2 };
        host.Database.Crews[carrier.CrewId].SavedMissions.Add(journal);
        const uint handIn = 9106u, dropped = 9107u;
        foreach (uint id in new[] { handIn, dropped })
        {
            var held = Add(id, ItemPlacementKind.PlayerHand, Guid.Empty, destPos);
            held.HolderPlayerId = carrier.PlayerId;
            held.MissionIndex = journal.MissionIndex;
        }
        void Hold(uint id, Vector3? samplePos = null) => carrierSession.PublicHands = new System.Collections.Generic.List<PublicHandSample>
        {
            new PublicHandSample { Producer = carrierSession.NetId, State = new ItemStateMsg { InstanceId = (int)id,
                PrefabIndex = prefab, HolderNetId = carrierSession.NetId, Revision = 2, Frame = CoordFrame.World,
                Pos = samplePos ?? destPos, Rot = Quaternion.identity, Sold = true, InventorySlot = -1, CargoPort = -1 } },
        };
        void CheckHeldFirst(uint id, MsgType relayed, string label)
        {
            var sent = tx.Sent.Where(p => p.SessionId == leaderSid && p.Channel == PeerExt.InteractiveChannel).ToList();
            int hand = sent.FindIndex(p => p.Msg is SpawnObjectMsg s && s.InstanceId == (int)id && !s.IsBaselineItem &&
                s.HolderNetId == carrierSession.NetId && (s.Pos - destPos).sqrMagnitude < 1f);
            int ownership = sent.FindIndex(p => p.Msg is ItemOwnershipMsg o && o.ItemId == id && o.MissionIndex == journal.MissionIndex);
            int relay = sent.FindIndex(p => p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == relayed);
            Assert(hand >= 0 && ownership > hand && relay > ownership && !Evicted(id) && Restored(id) < 0, label);
        }

        Evict(handIn, dropped);
        host.Tick(now += 2000L);
        Assert(Evicted(handIn) && Restored(handIn) < 0, "held cargo is never restored as loose cargo");
        Hold(handIn);
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new MissionDeliverMsg { InstanceId = (int)handIn, PrefabIndex = prefab,
            PortIndex = 0, RequestId = 0x800000A1u, PrepareOnly = true });
        CheckHeldFirst(handIn, MsgType.MissionDeliver, "the leader gets the evicted held crate before its hand-in");
        // Even if the holder walked >32 m along the pier without fresh leader ItemState updates,
        // SendMissionCargoIdentity still revives the held crate at the holder's current position with zero velocity.
        Hold(dropped, destPos + new Vector3(50f, 0f, 0f));
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new ItemRequestMsg { Action = ItemAction.Drop, InstanceId = (int)dropped,
            PrefabIndex = prefab, RequestId = 43u, Pos = destPos, Rot = Quaternion.identity });
        CheckHeldFirst(dropped, MsgType.ItemRequest, "the leader gets the evicted held crate before its drop after walking >32m");

        // 5. Even without eviction history (e.g. newly joined leader), a stale boat-frame held crate whose boat left
        //    the simulated set is still sent at the holder's current world position before delivery/drop.
        var boatJournal = new MissionEntry { MissionIndex = 3, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = prefab,
            GoodCount = 1, TotalPrice = 40, Distance = 2f, DueDay = host.Database.GameDay + 2 };
        host.Database.Crews[carrier.CrewId].SavedMissions.Add(boatJournal);
        const uint unEvictedBoatHand = 9108u;
        var boatHeld = Add(unEvictedBoatHand, ItemPlacementKind.PlayerHand, carrierVessel.VesselId, Vector3.zero);
        boatHeld.HolderPlayerId = carrier.PlayerId;
        boatHeld.MissionIndex = boatJournal.MissionIndex;
        Assert(!Evicted(unEvictedBoatHand), "new leader has no eviction record for this held crate");
        carrierSession.PublicHands = new System.Collections.Generic.List<PublicHandSample>
        {
            new PublicHandSample
            {
                Producer = carrierSession.NetId,
                VesselId = carrierVessel.VesselId,
                VesselGeneration = carrierVessel.Generation + 1u, // stale generation -> boat frame no longer valid
                State = new ItemStateMsg
                {
                    InstanceId = (int)unEvictedBoatHand, PrefabIndex = prefab, HolderNetId = carrierSession.NetId,
                    Revision = 2, Frame = CoordFrame.Boat, BoatIndex = carrierVessel.BoatIndex,
                    Pos = new Vector3(1f, 1f, 1f), Rot = Quaternion.identity, Vel = new Vector3(5f, 0f, 0f),
                    Sold = true, InventorySlot = -1, CargoPort = -1,
                },
            },
        };
        tx.Sent.Clear();
        SendModWireMsg(host, carrierSid, new MissionDeliverMsg { InstanceId = (int)unEvictedBoatHand, PrefabIndex = prefab,
            PortIndex = 0, RequestId = 0x800000A2u, PrepareOnly = true });
        var boatSent = tx.Sent.Where(p => p.SessionId == leaderSid && p.Channel == PeerExt.InteractiveChannel).ToList();
        int boatHandIdx = boatSent.FindIndex(p => p.Msg is SpawnObjectMsg s && s.InstanceId == (int)unEvictedBoatHand &&
            !s.IsBaselineItem && s.HolderNetId == carrierSession.NetId && s.Frame == CoordFrame.World &&
            s.BoatIndex == 0 && (s.Pos - destPos).sqrMagnitude < 1f && s.Vel == Vector3.zero);
        int boatOwnIdx = boatSent.FindIndex(p => p.Msg is ItemOwnershipMsg o && o.ItemId == unEvictedBoatHand && o.MissionIndex == boatJournal.MissionIndex);
        int boatRelIdx = boatSent.FindIndex(p => p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.MissionDeliver);
        Assert(boatHandIdx >= 0 && boatOwnIdx > boatHandIdx && boatRelIdx > boatOwnIdx,
            "new leader without eviction history receives world-frame hand fallback for obsolete boat sample");

        // 6. A fresh ordinary hand aboard a simulated boat still uses its exact hull-local pose on rejoin.
        SendModWireMsg(host, carrierSid, new PlayerStateMsg { NetId = carrierSession.NetId,
            Frame = CoordFrame.Boat, BoatIndex = leaderVessel.BoatIndex, Pos = Vector3.zero, Rot = Quaternion.identity });
        uint freshDeckId = host.Database.AllocateItemId();
        var deckHand = Add(freshDeckId, ItemPlacementKind.VesselDeck, leaderVessel.VesselId, Vector3.zero);
        Vector3 handOnDeck = new Vector3(1f, 1.5f, 2f);
        SendModWireMsg(host, leaderSid, new ItemStateMsg { InstanceId = (int)freshDeckId, PrefabIndex = prefab,
            Revision = 3, Tick = now + 2, HolderNetId = carrierSession.NetId, Frame = CoordFrame.Boat,
            BoatIndex = leaderVessel.BoatIndex, Pos = handOnDeck, Rot = Quaternion.identity,
            Health = 100f, Amount = 1f, Sold = true });
        Assert(deckHand.Placement == ItemPlacementKind.PlayerHand && deckHand.VesselId == leaderVessel.VesselId,
            "a normal held item aboard the simulated boat records hull-relative custody");
        const uint viewerSid = 95;
        tx.Sent.Clear();
        Join(viewerSid, "DeckObserver", destPos, host.Database.AddStarterVessel(10, destPos));
        var freshPushes = tx.Sent.Where(p => p.SessionId == viewerSid && p.Msg is SpawnObjectMsg s &&
            PublicHandSnapshot.IsSnapshot(s) && s.InstanceId == (int)freshDeckId).ToArray();
        Assert(freshPushes.Length == 1 && freshPushes[0].Msg is SpawnObjectMsg deck &&
            deck.HolderNetId == carrierSession.NetId && deck.Frame == CoordFrame.Boat &&
            deck.BoatIndex == leaderVessel.BoatIndex && deck.Pos == handOnDeck,
            "new observer receives the exact boat-local hand snapshot, not shore fallback");
    }
}
