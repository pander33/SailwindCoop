using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPreparedMissionLog(string root, bool shared, bool zero, int threeWayPrice = 0, bool noDeadline = false)
    {
        bool lateSplit = threeWayPrice != 0;
        var config = new ServerConfig { WorldId = "mission-actor-log-" + shared + "-" + threeWayPrice, Port = 0,
            UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        if (noDeadline)
        {
            config.WorldId += "-untimed";
            config.MissionTimerMode = ServerConfig.NoDeadline;
        }
        string dir = Path.Combine(root, config.WorldId);
        var originator = IdentityCrypto.GenerateIdentity();
        var witness = IdentityCrypto.GenerateIdentity();
        var third = lateSplit ? IdentityCrypto.GenerateIdentity() : null;
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery |
            HelloExtClientFeatures.CrewPreparedMissionDelivery;
        var center = WorldServerHost.GoldRockHandInCenter;
        var tx = new ModApiSmokeTransport();
        var host = new WorldServerHost(dir, tx, config);
        var request = new MissionDeliverMsg { InstanceId = 591, PrefabIndex = 55, PortIndex = 0, RequestId = 0x80000081 };
        uint Join(uint sid, bool actor, ClientIdentity identity = null)
        {
            var id = identity ?? (actor ? originator : witness);
            var p = host.Database.GetOrCreatePlayer(id.PlayerId, actor ? "Freighter" : "Crewmate", "");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = center;
            uint net = AuthenticateModClient(host, tx, sid, id, p.Name, null, out bool rejected,
                gameVersion: actor && noDeadline ? "1.0.3" : "1.0.2",
                coreFeatures: actor ? flags : HelloExtClientFeatures.PreparedMissionDelivery);
            Assert(!rejected && net != 0, "shipping fixture admitted");
            var ack = tx.Sent.Where(s => s.SessionId == sid).Select(s => s.Msg).OfType<HelloExtAckMsg>().Last();
            Assert(((ack.ServerFlags & (uint)HelloExtServerFlags.NoMissionDeadline) != 0) == noDeadline,
                "client sees the server deadline policy");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
            return net;
        }
        int expectedPrice = zero ? 1 : lateSplit ? threeWayPrice : 25;
        int expectedPayout = zero ? 0 : lateSplit ? 2 : expectedPrice;
        int expectedRep = zero || lateSplit ? 0 : 6;
        Guid crewId = Guid.Empty;
        int treasuryBefore = 0, actorBefore = 0, witnessBefore = 0, thirdBefore = 0, repBefore = 0;
        var journal = new MissionEntry { MissionIndex = 0, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = 55,
            GoodCount = 1, TotalPrice = expectedPrice, Distance = 2f, DueDay = zero || lateSplit || noDeadline ? 1 : 180 };
        try
        {
            host.Database.AddStarterVessel(10, center);
            uint leader = Join(94, actor: true);
            uint observer = Join(95, actor: false);
            if (lateSplit) Join(99, actor: false, identity: third);
            host.Tick(host.ClockMs + 2000L);
            Assert(host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(observer)).LeaderNetId == leader,
                "fixture requires local actor and legacy crew observer");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(host.Economy.CreateOrRenameCrew(originator.PlayerId, "Freighters", shared, now, out string err), err);
            var actor = host.Database.Players[originator.PlayerId];
            var mate = host.Database.Players[witness.PlayerId];
            crewId = actor.CrewId;
            Assert(host.Economy.JoinCrew(witness.PlayerId, crewId, now, out err), err);
            if (lateSplit) Assert(host.Economy.JoinCrew(third.PlayerId, crewId, now, out err), err);
            var crew = host.Database.Crews[crewId];
            crew.SavedMissions.Add(journal);
            host.Database.GameDay = 21;
            var item = new ItemRecord { ItemId = (uint)request.InstanceId, PrefabIndex = 55, MissionIndex = 0,
                Placement = ItemPlacementKind.WorldShore, LocalPos = center, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crewId };
            host.Database.Items[item.ItemId] = item;
            treasuryBefore = crew.Treasury[0];
            actorBefore = actor.Currencies[0];
            witnessBefore = mate.Currencies[0];
            if (lateSplit) thirdBefore = host.Database.Players[third.PlayerId].Currencies[0];
            repBefore = actor.Reputation[0];
            Assert((host.Economy.ResolveActiveWallet(actor, out var wallet) == crew.Treasury) == shared &&
                (wallet != null) == shared, "fixture did not select the desired wallet");
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());

            tx.Sent.Clear();
            ulong opBefore = host.Database.LastOperationId;
            SendModWireMsg(host, 94, request);
            SendModWireMsg(host, 94, request);
            var projections = tx.Sent.Where(x => x.Msg is MissionRewardMsg m && m.IsPreparedActorLog).ToArray();
            Assert(projections.Length == 1 && projections[0].SessionId == 94 &&
                projections[0].Method == DeliveryMethod.ReliableOrdered,
                "send one actor projection and no duplicate to the witness or retry");
            var payload = (MissionRewardMsg)projections[0].Msg;
            Assert(payload.Region == 0 && payload.Amount == expectedPayout && payload.ExpectedReward == expectedPrice &&
                payload.GoodPrefabIndex == 55 && payload.RepAmount == expectedRep && payload.DestinationName.Length > 0,
                "project the settled price and expected price, including the zero paid after a late fee");

            if (lateSplit)
            {
                var logs = tx.Sent.Where(x => x.Msg is MissionRewardMsg).ToArray();
                var entries = logs.Select(x => (MissionRewardMsg)x.Msg).ToArray();
                Assert(logs.Select(x => x.SessionId).OrderBy(x => x).SequenceEqual(new[] { 94u, 95u, 99u }) &&
                    entries.All(x => x.ExpectedReward >= x.Amount) &&
                    entries.Sum(x => x.Amount) == 2 && entries.Sum(x => x.ExpectedReward) == expectedPrice &&
                    entries.Where(x => !x.IsPreparedActorLog).All(x => x.Amount == 0 && x.ExpectedReward == 0) &&
                    host.Database.Players[third.PlayerId].Currencies[0] == thirdBefore,
                    "the three-way split preserves both totals without turning a late fee into income");
            }

            // Read using the old layout, not the current Deserialize implementation.
            var writer = new NetDataWriter();
            payload.Serialize(writer);
            var legacy = new NetDataReader(writer.CopyData());
            Assert(legacy.GetInt() == 0 && legacy.GetInt() == expectedPayout && legacy.GetInt() == -1 &&
                legacy.GetInt() == -1 && legacy.GetInt() == expectedRep && legacy.GetInt() == 55 &&
                legacy.GetString() == payload.DestinationName && legacy.GetInt() == expectedPrice && !legacy.GetBool() &&
                legacy.GetInt() == 0 && legacy.GetInt() == 0 && !legacy.GetBool() && legacy.AvailableBytes == 0,
                "the original MissionReward wire reader must consume the exact payload");
            Assert(item.Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Count == 0 &&
                host.Database.LastOperationId == opBefore + 1 &&
                crew.Treasury[0] == treasuryBefore + (shared ? expectedPayout : 0) &&
                actor.Currencies[0] == actorBefore + (lateSplit ? expectedPayout : 0) && mate.Currencies[0] == witnessBefore &&
                actor.Reputation[0] == repBefore + expectedRep,
                "commit only once; the actor projection is not a second wallet or reputation operation");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        using (host = new WorldServerHost(dir, tx, config))
        {
            var crew = host.Database.Crews[crewId];
            var actor = host.Database.Players[originator.PlayerId];
            Assert(host.Database.Items[(uint)request.InstanceId].Placement == ItemPlacementKind.Tombstone &&
                crew.SavedMissions.Count == 0 && crew.Treasury[0] == treasuryBefore + (shared ? expectedPayout : 0) &&
                actor.Currencies[0] == actorBefore + (lateSplit ? expectedPayout : 0) && actor.Reputation[0] == repBefore + expectedRep,
                "replay canonical mission state without another client projection");
            Join(96, actor: true);
            host.Tick(host.ClockMs + 2000L);
            crew.SavedMissions.Add(journal);
            tx.Sent.Clear();
            SendModWireMsg(host, 96, request);
            Assert(!tx.Sent.Any(x => x.Msg is MissionRewardMsg) && crew.SavedMissions.Single().DeliveredGoods == 0,
                "do not reproject an already delivered item after reconnect");
        }
    }
}
