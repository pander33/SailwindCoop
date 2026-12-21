using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWalletRestart(string root)
    {
        var config = new ServerConfig { WorldId = "receipt-restart", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var id = IdentityCrypto.GenerateIdentity();
        string dir = Path.Combine(root, config.WorldId);
        for (int run = 0; run < 3; run++)
        {
            var tx = new ModApiSmokeTransport();
            using var host = new WorldServerHost(dir, tx, config);
            AuthenticateModClient(host, tx, 61, id, "Trader", null, out bool rejected);
            Assert(!rejected, "first trader joined");
            var wallet = host.Database.Players[id.PlayerId].Currencies;
            if (run == 0) wallet[0] = 100;
            Assert(wallet[0] == 100 - run * 30, "prior expense durable after restart " + run);
            if (run == 2) break;
            var expense = new WalletDeltaMsg { Seq = 1, Delta = new[] { -30, 0, 0, 0 } };
            for (int attempt = 0; attempt < 2; attempt++)
            {
                tx.Sent.Clear();
                SendModWireMsg(host, 61, expense);
                Assert(wallet[0] == 70 - run * 30 && tx.Sent.Any(p => p.SessionId == 61 &&
                    p.Msg is WalletStateMsg state && state.AckSeq == 1 && state.Currency[0] == wallet[0]),
                    "one charge and canonical acknowledgement even on a duplicate, run " + run);
            }
            tx.Sent.Clear();
            SendModWireMsg(host, 61, new MoneyTransferMsg { ToNetId = 97, Currency = 0, Amount = 80 });
            Assert(tx.Sent.Any(p => p.SessionId == 61 && p.Msg is MoneyTransferMsg t && t.Returned) &&
                tx.Sent.Any(p => p.SessionId == 61 && p.Msg is WalletStateMsg w && w.Currency[0] == wallet[0]),
                "returned transfer carries authoritative balance, not an additive refund");
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
        }
    }

    private static void TestMissionDeliveryRoute(string root)
    {
        TestPreparedReputationWire();
        TestMissionDeliveryRoute(root, false);
        TestMissionDeliveryRoute(root, true);
        TestCrewPreparedMissionDelivery(root);
    }

    private static void TestPreparedReputationWire()
    {
        byte[] Body(INetMessage msg)
        {
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            return writer.CopyData();
        }

        void Invalid(INetMessage msg, byte[] body)
        {
            try { msg.Deserialize(new NetDataReader(body)); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Truncated reputation supplement must be rejected");
        }

        var journal = new CrewMissionStateMsg { CrewId = Guid.NewGuid(), RepAmount = 8, RepRegion = 2 };
        byte[] oldJournal = Body(journal);
        journal.ReputationGeneration = 0x1234567887654321UL;
        journal.AbsoluteReputation = new[] { 10, 20, 30, 40 };
        byte[] projected = Body(journal);
        Assert(projected.Length == oldJournal.Length + sizeof(ulong) + 4 * sizeof(int) &&
            projected.Take(oldJournal.Length).SequenceEqual(oldJournal), "ready observers get an additive private journal suffix");
        var readJournal = new CrewMissionStateMsg();
        readJournal.Deserialize(new NetDataReader(projected));
        Assert(readJournal.ReputationGeneration == journal.ReputationGeneration &&
            readJournal.AbsoluteReputation.SequenceEqual(journal.AbsoluteReputation), "absolute journal supplement round trips");
        readJournal.Deserialize(new NetDataReader(oldJournal));
        Assert(readJournal.ReputationGeneration == 0 && readJournal.AbsoluteReputation == null && readJournal.RepAmount == 8,
            "legacy journal needs no extension and resets prior optional fields");
        Invalid(new CrewMissionStateMsg(), projected.Take(projected.Length - 1).ToArray());

        var character = new PlayerCharacterStateMsg();
        byte[] oldCharacter = Body(character);
        byte[] oldTerminal = CharacterDepartureWire.Write(character);
        character.ReputationGeneration = journal.ReputationGeneration;
        byte[] updated = Body(character);
        Assert(oldCharacter.Length == PlayerCharacterStateMsg.WireBytes &&
            updated.Length == oldCharacter.Length + sizeof(ulong) &&
            updated.Take(oldCharacter.Length).SequenceEqual(oldCharacter) &&
            CharacterDepartureWire.Write(character).SequenceEqual(oldTerminal) &&
            oldTerminal.Length == oldCharacter.Length + sizeof(uint), "ordinary and terminal legacy character wire remain identical");
        var readCharacter = new PlayerCharacterStateMsg();
        readCharacter.Deserialize(new NetDataReader(updated));
        Assert(readCharacter.ReputationGeneration == journal.ReputationGeneration, "current character supplement round trips");
        readCharacter.Deserialize(new NetDataReader(oldCharacter));
        Assert(readCharacter.ReputationGeneration == 0, "legacy report remains unacknowledged");
        Invalid(new PlayerCharacterStateMsg(), updated.Take(updated.Length - 1).ToArray());
    }

    private static void TestCrewPreparedMissionDelivery(string root)
    {
        var config = new ServerConfig { WorldId = "mission-crew-prepared", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        string dir = Path.Combine(root, config.WorldId);
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery |
            HelloExtClientFeatures.CrewPreparedMissionDelivery | HelloExtClientFeatures.PreparedMissionReputationFence;
        var ids = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var journal = new MissionEntry { MissionIndex = 0, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = 55,
            GoodCount = 2, TotalPrice = 50, Distance = 2f, DueDay = 7 };
        var center = WorldServerHost.GoldRockHandInCenter;
        var away = center + new Vector3(22f, 0f, 0f);
        var tx = new ModApiSmokeTransport();
        Guid crewId = Guid.Empty;
        int originalLeaderCash = 0, originalMateCash = 0;
        var nativeLeaderRequest = new MissionDeliverMsg { InstanceId = 581, PrefabIndex = 55, PortIndex = 0, RequestId = 0x80000081 };
        var nativeMemberRequest = new MissionDeliverMsg { InstanceId = 582, PrefabIndex = 55, PortIndex = 0, RequestId = 0x80000082 };
        var host = new WorldServerHost(dir, tx, config);
        PlayerRecord Auth(int i, int sid, HelloExtClientFeatures features, Action beforeCatchUpAck = null)
        {
            var id = ids[i];
            var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Crew" + i, "");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = center;
            uint net = AuthenticateModClient(host, tx, (uint)sid, id, p.Name, null, out bool denied,
                gameVersion: "1.0.2", coreFeatures: features, beforeCatchUpAck: beforeCatchUpAck);
            if (net != 0)
                SendModWireMsg(host, (uint)sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                    Pos = center, Rot = Quaternion.identity });
            var accepted = tx.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!denied && net != 0 &&
                ((accepted.ServerFlags & (uint)HelloExtServerFlags.CrewPreparedMissionDelivery) != 0) ==
                ((features & HelloExtClientFeatures.CrewPreparedMissionDelivery) != 0) &&
                ((accepted.ServerFlags & (uint)HelloExtServerFlags.PreparedMissionReputationFence) != 0) ==
                ((features & HelloExtClientFeatures.PreparedMissionReputationFence) != 0), "match audited mode-1 feature acknowledgement");
            return p;
        }
        try
        {
            host.Database.AddStarterVessel(10, center);
            var leader = Auth(0, 94, flags);
            var member = Auth(1, 95, flags);
            var older = Auth(2, 96, HelloExtClientFeatures.PreparedMissionDelivery);
            ulong firstGeneration = host.SessionsByIdInternal[94].RequiredReputationGeneration;
            Assert(firstGeneration != 0 && host.SessionsByIdInternal[96].RequiredReputationGeneration == 0,
                "join opens a private fenced projection only for negotiated peers");
            leader.Reputation[0] = 999998;
            host.Tick(host.ClockMs + 2000L);
            Assert(host.Clusterer.CurrentBubbles.Values.Single().MemberNetIds.Count == 3, "all crew present");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(host.Economy.CreateOrRenameCrew(leader.PlayerId, "Same crew", false, now, out string err), err);
            crewId = leader.CrewId;
            Assert(host.Economy.JoinCrew(member.PlayerId, crewId, now, out err) &&
                host.Economy.JoinCrew(older.PlayerId, crewId, now, out err), err);
            var crew = host.Database.Crews[crewId];
            crew.SavedMissions.Add(journal);
            var first = new ItemRecord { ItemId = 581, PrefabIndex = 55, MissionIndex = 0,
                LocalPos = away, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crewId };
            var second = new ItemRecord { ItemId = 582, PrefabIndex = 55, MissionIndex = 0,
                Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = member.PlayerId, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crewId };
            host.Database.Items.Add(first.ItemId, first);
            host.Database.Items.Add(second.ItemId, second);
            host.Database.Items[583] = new ItemRecord { ItemId = 583, PrefabIndex = 55, MissionIndex = 0,
                Placement = ItemPlacementKind.WorldShore, LocalPos = center, AccessMode = ItemAccessMode.Public };
            originalLeaderCash = leader.Currencies[0];
            originalMateCash = member.Currencies[0];
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());

            tx.Sent.Clear();
            SendModWireMsg(host, 96, new MissionDeliverMsg { InstanceId = 581, PrefabIndex = 55, PortIndex = 0, RequestId = 0x80000084 });
            var legacyEnvelope = tx.Sent.Where(x => x.SessionId == 94).Select(x => x.Msg).OfType<RelayStampedEnvelopeMsg>()
                .Single(x => x.InnerMsgType == MsgType.MissionDeliver);
            var oldWire = new MissionDeliverMsg();
            oldWire.Deserialize(new NetDataReader(legacyEnvelope.InnerPayload));
            Assert(!oldWire.PrepareOnly, "cross-crew-only builds keep the legacy same-crew path");
            SendModWireMsg(host, 94, new MissionDeliverResultMsg { RequestId = oldWire.RequestId, Delivered = false, Text = "retry" });
            host.OnPeerDisconnected(96, "test departure");
            host.Tick(host.ClockMs + 2000L);
            ulong before = host.Database.LastOperationId;
            tx.Sent.Clear();
            SendModWireMsg(host, 94, nativeLeaderRequest);
            SendModWireMsg(host, 94, nativeMemberRequest);
            SendModWireMsg(host, 94, new MissionDeliverMsg { InstanceId = 583, PrefabIndex = 55, PortIndex = 0, RequestId = 0x80000083 });
            host.Tick(host.ClockMs + 3000L);
            Assert(tx.Sent.Count(x => x.SessionId == 94 && x.Msg is MissionDeliverResultMsg r && !r.Delivered) == 3 &&
                host.Database.LastOperationId == before && second.Placement == ItemPlacementKind.PlayerHand &&
                first.Placement != ItemPlacementKind.Tombstone && host.Database.Items[583].Placement == ItemPlacementKind.WorldShore,
                "leader cannot settle a crate away from the trigger, another player's held crate, or an unattributed import");

            first.LocalPos = center;
            tx.Sent.Clear();
            SendModWireMsg(host, 95, nativeMemberRequest);
            var e = tx.Sent.Where(x => x.SessionId == 94).Select(x => x.Msg).OfType<RelayStampedEnvelopeMsg>()
                .Single(x => x.InnerMsgType == MsgType.MissionDeliver);
            var route = new MissionDeliverMsg();
            route.Deserialize(new NetDataReader(e.InnerPayload));
            Assert(route.PrepareOnly && second.Placement == ItemPlacementKind.PlayerHand &&
                host.Database.LastOperationId == before, "member request has no effect until leader confirms");
            tx.Sent.Clear();
            SendModWireMsg(host, 94, nativeLeaderRequest);
            Assert(tx.Sent.Any(x => x.SessionId == 94 && x.Msg is MissionDeliverResultMsg r && !r.Delivered) &&
                first.Placement != ItemPlacementKind.Tombstone && host.Database.LastOperationId == before,
                "simultaneous direct hand-in waits without consuming either crate");

            var prepared = new MissionDeliverResultMsg { RequestId = route.RequestId, Delivered = true, Text = "PREPARED_DELIVER:0:0" };
            SendModWireMsg(host, 94, prepared);
            SendModWireMsg(host, 94, prepared);
            Assert(second.Placement == ItemPlacementKind.Tombstone && host.Database.LastOperationId == before + 1 &&
                crew.SavedMissions.Single().DeliveredGoods == 1 && leader.Currencies[0] == originalLeaderCash + 12 &&
                member.Currencies[0] == originalMateCash + 13, "member commits once, sharing odd reward with the leader");
            tx.Sent.Clear();
            first.LocalPos = away;
            SendModWireMsg(host, 94, nativeLeaderRequest);
            Assert(first.Placement != ItemPlacementKind.Tombstone && host.Database.LastOperationId == before + 1,
                "hand-in waits when the last periodic pose is still far from the surveyed trigger");
            SendModWireMsg(host, 94, new ItemStateMsg { InstanceId = 581, PrefabIndex = 55, Frame = CoordFrame.World,
                Pos = center, Sold = true, Rot = Quaternion.identity, Revision = 1, Tick = 123 });
            host.Tick(host.ClockMs + 4000L);
            SendModWireMsg(host, 94, nativeLeaderRequest);
            Assert(!tx.Sent.Any(x => x.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.MissionDeliver) &&
                tx.Sent.Count(x => x.SessionId == 94 && x.Msg is MissionDeliverResultMsg r && r.Delivered) == 1 &&
                first.Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Count == 0 &&
                leader.Currencies[0] == originalLeaderCash + 25 && member.Currencies[0] == originalMateCash + 25 &&
                host.Database.LastOperationId == before + 2, "leader commits once, no self relay/native callback");

            var leaderSession = host.SessionsByIdInternal[94];
            var projection = tx.Sent.Where(x => x.SessionId == 94).Select(x => x.Msg).OfType<CrewMissionStateMsg>()
                .Single(x => x.ReputationGeneration != 0);
            Assert(projection.ReputationGeneration > firstGeneration &&
                projection.AbsoluteReputation.SequenceEqual(new[] { 999999, 6, 0, 0 }),
                "single replayable absolute projection retains both regions and applies the native cap");
            var stale = new PlayerCharacterStateMsg { ReputationGeneration = firstGeneration, Food = 77f };
            long wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 12000L; // Beyond legacy five-second guard.
            host.HandlePlayerCharacterStateExternal(leaderSession, stale, host.ClockMs + 15000L, wall);
            Assert(leader.Food == 77f && leader.Reputation[0] == 999999 && leader.Reputation[1] == 6 &&
                host.Database.LastOperationId == before + 2, "late character state still updates needs, never overwrites committed rep");
            var updated = new PlayerCharacterStateMsg
            {
                ReputationGeneration = projection.ReputationGeneration, Food = 76f,
                Reputation = new[] { 999999, 6, 5, 0, 0, 0, 0, 0 },
            };
            // Both the ordered packet stream and Embedded's direct flush share
            // this same generation fence. The direct application bypasses timing limits.
            var departure = new NetDataReader(CharacterDepartureWire.Write(updated));
            Assert(CharacterDepartureWire.TryRead(departure, out var departing) && departing.ReputationGeneration == 0,
                "fixed terminal snapshot remains backward compatible");
            Assert(host.ApplyFinalCharacterState(leaderSession, updated, departing: false) &&
                leader.Food == 76f && leader.Reputation[2] == 5,
                "native changes after accepting the absolute projection are honored");
            host.HandlePlayerCharacterStateExternal(leaderSession, stale, host.ClockMs + 20000L, wall + 10000L);
            Assert(leader.Reputation[2] == 5 && leader.Reputation[0] == 999999 && leader.Reputation[1] == 6,
                "even after current reports are accepted, a late older generation cannot regress reputation");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(dir, tx, config);
        try
        {
            var liveCrew = host.Database.Crews[crewId];
            Assert(host.Database.Items[581].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[582].Placement == ItemPlacementKind.Tombstone && liveCrew.SavedMissions.Count == 0 &&
                host.Database.Players[ids[0].PlayerId].Currencies[0] == originalLeaderCash + 25 &&
                host.Database.Players[ids[1].PlayerId].Currencies[0] == originalMateCash + 25 &&
                host.Database.Players[ids[0].PlayerId].Reputation[0] >= 6 &&
                host.Database.Players[ids[1].PlayerId].Reputation[1] >= 6 && host.ReplayedWalRecords >= 2,
                "checkpoint and WAL recover both hand-ins, wallets, and reputation after abrupt shutdown");
            var returning = Auth(0, 97, flags, beforeCatchUpAck: () =>
            {
                Assert(host.SessionsByIdInternal[97].Stage == PeerJoinStage.WaitingCatchUpAck,
                    "bootstrap snapshot has already been sent");
                host.Economy.ApplyCrewMissionReputation(ids[0].PlayerId, crewId, 1, 7,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            });
            var afterCatchUp = tx.Sent.Where(x => x.SessionId == 97).Select(x => x.Msg).OfType<CrewMissionStateMsg>()
                .Single(x => x.ReputationGeneration != 0);
            Assert(afterCatchUp.AbsoluteReputation.SequenceEqual(new[] { 999999, 13, 5, 0 }),
                "Playing baseline refreshes reputation changes committed during scene loading");
            SendModWireMsg(host, 97, new PlayerCharacterStateMsg { Reputation = new[] { 999999, 6, 5, 0, 0, 0, 0, 0 } });
            Assert(returning.Reputation[1] == 13, "an older bootstrap report before applying the Playing baseline cannot overwrite it");
            host.Tick(host.ClockMs + 2000L);
            ulong beforeRetry = host.Database.LastOperationId;
            liveCrew.SavedMissions.Add(journal); // An active, identical-shaped slot still cannot re-use the retired ID.
            SendModWireMsg(host, 97, nativeLeaderRequest);
            Assert(returning.Currencies[0] == originalLeaderCash + 25 &&
                beforeRetry == host.Database.LastOperationId && liveCrew.SavedMissions.Single().DeliveredGoods == 0,
                "reconnect replay cannot credit a tombstoned crate even in a reused mission slot");
        }
        finally { host.Dispose(); }
    }

    private static void TestMissionDeliveryRoute(string root, bool prepared)
    {
        var config = new ServerConfig { WorldId = prepared ? "mission-prepared" : "mission-roundtrip", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), tx, config);
        var position = prepared ? WorldServerHost.GoldRockHandInCenter : EconomyEngine.MerchantAnchor(0);
        host.Database.AddStarterVessel(10, position);
        var people = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var nets = new uint[3];
        for (int i = 0; i < 3; i++)
        {
            var id = people[i];
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor" + i, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = position;
            nets[i] = AuthenticateModClient(host, tx, (uint)(90 + i), id, "Sailor" + i, null, out bool rejected,
                gameVersion: prepared ? "1.0.2" : "",
                coreFeatures: prepared ? HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery |
                    HelloExtClientFeatures.CrewPreparedMissionDelivery : HelloExtClientFeatures.None);
            Assert(!rejected, "mission fixture admitted");
            SendModWireMsg(host, (uint)(90 + i), new PlayerStateMsg { NetId = nets[i], Frame = CoordFrame.World,
                Pos = position, Rot = Quaternion.identity });
        }
        host.Tick(host.ClockMs + 2000L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(nets[1]));
        Assert(bubble.LeaderNetId == nets[0] && bubble.MemberNetIds.Count == 3, "three players with a separate leader");
        var actor = host.Database.Players[people[1].PlayerId];
        var neighbor = host.Database.Players[people[2].PlayerId];
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(actor.PlayerId, "Freighters", false, now, out string err), err);
        var crew = host.Database.Crews[actor.CrewId];
        var fourth = IdentityCrypto.GenerateIdentity();
        var teammate = host.Database.GetOrCreatePlayer(fourth.PlayerId, "Teammate", "");
        teammate.SupportKind = SupportAnchorKind.Shore;
        teammate.SupportPos = position + new Vector3(4000f, 0f, 0f);
        AuthenticateModClient(host, tx, 93, fourth, "Teammate", null, out bool offline);
        Assert(!offline && host.Economy.JoinCrew(teammate.PlayerId, crew.CrewId, now, out err), err);
        int mateRep = teammate.Reputation[1], mateEndRep = teammate.Reputation[0];
        var other = host.Database.Crews[neighbor.CrewId];
        var journal = new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0,
            GoodPrefabIndex = 55, GoodCount = 2, TotalPrice = prepared ? 50 : 80, Distance = 2f, DueDay = 7 };
        crew.SavedMissions.Add(journal);
        var unrelated = journal;
        unrelated.DestinationPort = 2;
        other.SavedMissions.Add(unrelated);
        host.Database.Items[376] = new ItemRecord { ItemId = 376, PrefabIndex = 55, MissionIndex = 1,
            LocalPos = position, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
        tx.Sent.Clear();
        SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 376, PrefabIndex = 55, PortIndex = 0,
            RequestId = 0x80000042 });
        var envelope = tx.Sent.Where(p => p.SessionId == 90).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
            .Single(e => e.InnerMsgType == MsgType.MissionDeliver);
        var request = new MissionDeliverMsg();
        request.Deserialize(new NetDataReader(envelope.InnerPayload));
        Assert(request.RequestId != 0 && request.RequestId != 0x80000042 && envelope.TrueSenderNetId == nets[1],
            "server assigns a one-time return route for the physical crate");
        Assert(request.PrepareOnly == prepared, "prepare requires both client and leader support");
        if (prepared)
        {
            var item = host.Database.Items[376];
            item.LocalPos = position;
            host.Database.Items[379] = new ItemRecord { ItemId = 379, PrefabIndex = 55, MissionIndex = 1,
                LocalPos = position, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
            tx.Sent.Clear();
            SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 379, PrefabIndex = 55, PortIndex = 0,
                RequestId = 0x80000043 });
            Assert(!tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg m && m.InnerMsgType == MsgType.MissionDeliver) &&
                tx.Sent.Any(p => p.Msg is MissionDeliverResultMsg m && !m.Delivered),
                "a second physical crate cannot race a pending settlement");
            var snapshot = host.Database.CloneSnapshot();
            var step = journal;
            step.DeliveredGoods++;
            int payer = actor.Currencies[0], mate = teammate.Currencies[0];
            tx.Sent.Clear();
            for (int retry = 0; retry < 2; retry++)
                SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
                    Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
            Assert(tx.Sent.Single(p => p.Msg is MissionDeliverResultMsg).Msg is MissionDeliverResultMsg confirmation &&
                confirmation.Delivered && confirmation.RequestId == 0x80000042 && !confirmation.Text.StartsWith("SOLO_DELIVER:"),
                "native client credit is suppressed for a canonical settlement");
            Assert(item.Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Single().Equals(step) &&
                actor.Currencies[0] == payer + 13 && teammate.Currencies[0] == mate + 12 &&
                teammate.Reputation[1] == mateRep + 3 && teammate.Reputation[0] == mateEndRep + 3 &&
                tx.Sent.Count(p => p.SessionId == 90 && p.Msg is DespawnObjectMsg m && m.InstanceId == 376) == 1,
                "one settlement retires the physical crate on the leader and credits journal, wallet and rep once");
            WalJournal.ScanReadOnly(Path.Combine(root, config.WorldId), snapshot.LastOperationId, out var records);
            Assert(records.Count == 1, "settlement made exactly one WAL mutation");
            new EconomyEngine(snapshot, host.Wal, new ReceiptCache()).ApplyWalReplay(records.Single());
            Assert(snapshot.Items[376].Placement == ItemPlacementKind.Tombstone &&
                snapshot.Crews[crew.CrewId].SavedMissions.Single().Equals(step) &&
                snapshot.Players[actor.PlayerId].Currencies[0] == payer + 13 &&
                snapshot.Players[teammate.PlayerId].Currencies[0] == mate + 12 &&
                snapshot.Players[teammate.PlayerId].Reputation[1] == mateRep + 3,
                "pre-hand-in snapshot plus one WAL record reconstructs the whole hand-in");
            tx.Sent.Clear();
            SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 379, PrefabIndex = 55, PortIndex = 0,
                RequestId = 0x80000044 });
            var retryEnvelope = tx.Sent.Where(p => p.SessionId == 90).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
                .Single(e => e.InnerMsgType == MsgType.MissionDeliver);
            request.Deserialize(new NetDataReader(retryEnvelope.InnerPayload));
            crew.SavedMissions.Clear();
            SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
                Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
            Assert(host.Database.Items[379].Placement != ItemPlacementKind.Tombstone &&
                actor.Currencies[0] == payer + 13 && crew.SavedMissions.Count == 0,
                "superseded journal vetoes the entire operation, leaving the other physical crate untouched");
            crew.SavedMissions.Add(step);
            var departing = host.Database.Items[379];
            var away = position + new Vector3(22f, 0f, 0f);
            var changes = new[] { "loose moved", "holder moved", "neighbor picked up", "stored" };
            for (int change = 0; change < changes.Length; change++)
            {
                bool hand = change != 0;
                departing.Placement = hand ? ItemPlacementKind.PlayerHand : ItemPlacementKind.WorldShore;
                departing.HolderPlayerId = hand ? actor.PlayerId : Guid.Empty;
                departing.LocalPos = position;
                tx.Sent.Clear();
                SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 379, PrefabIndex = 55, PortIndex = 0,
                    RequestId = (uint)(0x80000046 + change) });
                var moveEnvelope = tx.Sent.Where(p => p.SessionId == 90).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
                    .Single(e => e.InnerMsgType == MsgType.MissionDeliver);
                request.Deserialize(new NetDataReader(moveEnvelope.InnerPayload));
                if (change == 0) departing.LocalPos = away;
                else if (change == 1)
                    SendModWireMsg(host, 91, new PlayerStateMsg { NetId = nets[1], Frame = CoordFrame.World,
                        Pos = away, Rot = Quaternion.identity });
                else if (change == 2) departing.HolderPlayerId = neighbor.PlayerId;
                else
                {
                    departing.Placement = ItemPlacementKind.Container;
                    departing.HolderPlayerId = Guid.Empty;
                }
                ulong beforeMoveReply = host.Database.LastOperationId;
                SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
                    Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
                Assert(host.Database.LastOperationId == beforeMoveReply && departing.Placement != ItemPlacementKind.Tombstone &&
                    crew.SavedMissions.Single().Equals(step) && actor.Currencies[0] == payer + 13 &&
                    tx.Sent.Any(p => p.SessionId == 91 && p.Msg is MissionDeliverResultMsg m && !m.Delivered),
                    "a crate leaving the hand-in during the round trip is not consumed: " + changes[change]);
                departing.Placement = ItemPlacementKind.PlayerHand;
                departing.HolderPlayerId = actor.PlayerId;
                SendModWireMsg(host, 91, new PlayerStateMsg { NetId = nets[1], Frame = CoordFrame.World,
                    Pos = position, Rot = Quaternion.identity });
            }
            host.Database.GameDay = 17;
            tx.Sent.Clear();
            SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 379, PrefabIndex = 55, PortIndex = 0,
                RequestId = 0x80000045 });
            var finalEnvelope = tx.Sent.Where(p => p.SessionId == 90).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
                .Single(e => e.InnerMsgType == MsgType.MissionDeliver);
            request.Deserialize(new NetDataReader(finalEnvelope.InnerPayload));
            SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
                Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
            Assert(host.Database.Items[379].Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Count == 0 &&
                actor.Currencies[0] == payer + 19 && teammate.Currencies[0] == mate + 18 &&
                teammate.Reputation[1] == mateRep + 3 && teammate.Reputation[0] == mateEndRep + 3,
                "late final crate: vanilla 50% penalty, 12.5 rounds to even, no more reputation");
            return;
        }
        tx.Sent.Clear();
        for (int retry = 0; retry < 2; retry++)
            SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
                Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
        var reply = tx.Sent.Single(p => p.Msg is MissionDeliverResultMsg);
        Assert(reply.SessionId == 91 && ((MissionDeliverResultMsg)reply.Msg).RequestId == 0x80000042 &&
            other.SavedMissions.Single().Equals(unrelated), "only B, not C, gets a completion, exactly once");
        int sourceRep = actor.Reputation[1], endRep = actor.Reputation[0];
        var next = journal;
        next.DeliveredGoods = 1;
        SendModWireMsg(host, 91, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId,
            BaseMissions = new[] { journal }, Missions = new[] { next }, Op = CrewMissionOp.DeliverCargo,
            Slot = 1, DeliveredIncrement = 1, RepRegion = 0, RepAmount = 3 });
        Assert(actor.Reputation[1] == sourceRep + 3 && actor.Reputation[0] == endRep + 3 &&
            crew.SavedMissions.Single().DeliveredGoods == 1 && other.SavedMissions.Single().Equals(unrelated),
            "accepted inter-region cargo grants reputation at both ports without touching C");
        Assert(teammate.Reputation[1] == mateRep + 3 && teammate.Reputation[0] == mateEndRep + 3 &&
            tx.Sent.Count(p => p.SessionId == 93 && p.Msg is CrewMissionStateMsg m && m.RepAmount == 3) == 2,
            "remote crew receives both reputation notices");
        int a = actor.Currencies[0], b = teammate.Currencies[0], c = neighbor.Currencies[0];
        SendModWireMsg(host, 91, new MissionRewardMsg { Region = 0, Amount = 25, OriginRegion = 1, DestinationRegion = 0 });
        Assert(actor.Currencies[0] == a + 13 && teammate.Currencies[0] == b + 12 && neighbor.Currencies[0] == c,
            "non-leader delivery splits only within the delivering crew");

        // Older Dedicated clients omit the client request identity on regular cargo.
        // The server still correlates by its local token and restores zero for the UI.
        host.Database.Items[378] = new ItemRecord { ItemId = 378, PrefabIndex = 55, MissionIndex = 1,
            AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
        tx.Sent.Clear();
        SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 378, PrefabIndex = 55, PortIndex = 0 });
        var legacy = tx.Sent.Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
            .Single(e => e.InnerMsgType == MsgType.MissionDeliver);
        request.Deserialize(new NetDataReader(legacy.InnerPayload));
        Assert(request.RequestId != 0, "legacy UI still uses a server round-trip token");
        SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
            Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
        Assert(tx.Sent.Single(p => p.Msg is MissionDeliverResultMsg m && m.RequestId == 0).SessionId == 91,
            "legacy client receives a compatible direct response, not a bubble broadcast");

        // A late confirmation must not advance a replacement entry in the same slot.
        host.Database.Items[377] = new ItemRecord { ItemId = 377, PrefabIndex = 55, MissionIndex = 1,
            AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
        tx.Sent.Clear();
        SendModWireMsg(host, 91, new MissionDeliverMsg { InstanceId = 377, PrefabIndex = 55, PortIndex = 0 });
        var late = tx.Sent.Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
            .Single(e => e.InnerMsgType == MsgType.MissionDeliver);
        request.Deserialize(new NetDataReader(late.InnerPayload));
        journal.DueDay += 1;
        crew.SavedMissions[0] = journal;
        SendModWireMsg(host, 90, new MissionDeliverResultMsg { Delivered = true,
            Text = "SOLO_DELIVER:1:0", RequestId = request.RequestId });
        Assert(!tx.Sent.Any(p => p.Msg is MissionDeliverResultMsg), "late result rejected on journal replacement");

        crew.UseSharedTreasury = true;
        crew.Treasury[0] = 100;
        tx.Sent.Clear();
        SendModWireMsg(host, 93, new WalletDeltaMsg { Seq = 0x80000001u, Delta = new[] { -60, 0, 0, 0 } });
        Assert(crew.Treasury[0] == 40 && tx.Sent.Any(p => p.SessionId == 91 && p.Msg is WalletStateMsg w &&
            w.Shared && w.Currency[0] == 40), "giver sees their crewmate's intervening expense");
        tx.Sent.Clear();
        SendModWireMsg(host, 91, new MoneyTransferMsg { ToNetId = nets[2], Currency = 0, Amount = 80 });
        Assert(crew.Treasury[0] == 40 && neighbor.Currencies[0] == c && tx.Sent.Any(p => p.SessionId == 91 &&
            p.Msg is MoneyTransferMsg t && t.Returned) && tx.Sent.Any(p => p.SessionId == 91 &&
            p.Msg is WalletStateMsg w && w.Shared && w.Currency[0] == 40),
            "rejected transfer sends an absolute 40, never a local 80 refund on top of that snapshot");
    }
}
