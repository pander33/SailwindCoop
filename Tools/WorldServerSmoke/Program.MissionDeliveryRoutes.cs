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
