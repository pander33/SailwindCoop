using System;
using System.IO;
using LiteNetLib;
using LiteNetLib.Utils;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestReleasedMissionDelivery(string root)
    {
        const uint leader = 91, next = 92, member = 93;
        const int prefab = 55, id = 598;
        var cfg = new ServerConfig { WorldId = "mission-release", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        var center = WorldServerHost.GoldRockHandInCenter;
        host.Database.AddStarterVessel(10, center);
        var players = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var nets = new uint[3];
        void Join(uint sid, int index, bool enabled = true)
        {
            var key = players[index];
            var sailor = host.Database.GetOrCreatePlayer(key.PlayerId, "Sailor" + index, "");
            sailor.SupportKind = SupportAnchorKind.Shore;
            sailor.SupportPos = center;
            var flags = HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery;
            if (enabled) flags |= HelloExtClientFeatures.ReleasedMissionDelivery;
            nets[index] = AuthenticateModClient(host, tx, sid, key, sailor.Name, null, out bool rejected,
                gameVersion: "1.0.2", coreFeatures: flags);
            var ack = tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!rejected && nets[index] != 0 &&
                ((ack.ServerFlags & (uint)HelloExtServerFlags.ReleasedMissionDelivery) != 0) == enabled,
                "release witness requires a matching hello extension");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = nets[index], Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
        }
        Join(leader, 0);
        Join(next, 1);
        Join(member, 2);
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == nets[0], "release fixture leader");
        var actor = host.Database.Players[players[2].PlayerId];
        var crew = host.Database.Crews[actor.CrewId];
        var mission = new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = prefab,
            GoodCount = 1, TotalPrice = 80, Distance = 2f, DueDay = host.Database.GameDay };
        crew.SavedMissions.Add(mission);
        var item = new ItemRecord { ItemId = id, PrefabIndex = prefab, MissionIndex = 1, AccessMode = ItemAccessMode.Crew,
            OwnerCrewId = crew.CrewId, LocalPos = center };
        host.Database.Items[id] = item;
        uint rev = 1, active = leader, holder = member;
        void Pose(bool held, uint request, float offset = 0)
        {
            SendModWireMsg(host, active, new ItemStateMsg { InstanceId = id, PrefabIndex = prefab, Sold = true,
                Frame = CoordFrame.World, Pos = center + new Vector3(offset, 0, 0), Rot = Quaternion.identity,
                Revision = ++rev, HolderNetId = held ? nets[2] : 0, Requester = nets[2], RequestId = request });
            Assert(item.ItemRevision == rev && item.Placement == (held ? ItemPlacementKind.PlayerHand : ItemPlacementKind.WorldShore),
                "leader pose accepted by item ledger");
        }
        MissionDeliverMsg Release(uint request, bool submit = true, float offset = 0, bool reordered = false)
        {
            Pose(true, request - 1);
            if (submit)
                SendModWireMsg(host, holder, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = request,
                    InstanceId = id, PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true });
            if (reordered)
            {
                var motion = new ItemStateMsg { InstanceId = id, PrefabIndex = prefab, Sold = true,
                    Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Tick = 200,
                    Revision = ++rev, Requester = nets[2], RequestId = request };
                var wire = new NetDataWriter();
                motion.Serialize(wire);
                host.OnPacketReceived(active, PeerExt.ChannelFor(motion.Type), DeliveryMethod.Unreliable,
                    motion.Type, new ArraySegment<byte>(wire.CopyData()));
                Assert(item.Placement == ItemPlacementKind.WorldShore && item.ItemRevision == rev,
                    "newer loose motion arrives first");
                motion.Tick = 100;
                motion.Pos = center + new Vector3(22, 0, 0);
                SendModWireMsg(host, active, motion);
                Assert((item.LocalPos - center).sqrMagnitude < 0.1f, "late reliable ACK cannot rewind the accepted loose pose");
            }
            else Pose(false, request, offset);
            return new MissionDeliverMsg { InstanceId = id, PrefabIndex = prefab, PortIndex = 0,
                RequestId = request, ReleaseActor = nets[2], ReleaseRevision = rev };
        }
        int cash = actor.Currencies[0];
        void MustNotSettle(uint sender, MissionDeliverMsg witness)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sender, witness);
            Assert(actor.Currencies[0] == cash && crew.SavedMissions.Single().Equals(mission) &&
                item.Placement != ItemPlacementKind.Tombstone &&
                !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.MissionDeliver),
                "invalid or stale release witness cannot commit or fall back: " + witness.RequestId);
        }

        MustNotSettle(leader, Release(10, submit: false));
        MustNotSettle(leader, Release(12, offset: 21));
        var witness = Release(14);
        MustNotSettle(member, witness);
        witness.PortIndex = 9;
        MustNotSettle(leader, witness);
        witness.PortIndex = 0;
        Pose(true, 15);
        MustNotSettle(leader, witness);
        witness = Release(18);
        host.Tick(host.ClockMs + 8000L);
        MustNotSettle(leader, witness);
        witness = Release(20);
        host.OnPeerDisconnected(leader, "leader handoff");
        host.Tick(host.ClockMs + 10000L);
        active = next;
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == nets[1], "new release fixture leader");
        MustNotSettle(next, witness);
        witness = Release(22);
        host.OnPeerDisconnected(member, "member reconnect");
        holder = 94;
        Join(holder, 2, enabled: false);
        host.Tick(host.ClockMs + 12000L);
        MustNotSettle(next, witness);
        MustNotSettle(next, Release(24));
        host.OnPeerDisconnected(holder, "updated member");
        holder = 95;
        Join(holder, 2);
        host.Tick(host.ClockMs + 14000L);
        witness = Release(26);
        item.LifecycleRevision++;
        MustNotSettle(next, witness);
        witness = Release(28, reordered: true);
        tx.Sent.Clear();
        SendModWireMsg(host, next, witness);
        SendModWireMsg(host, next, witness);
        Assert(actor.Currencies[0] == cash + 80 && crew.SavedMissions.Count == 0 &&
            item.Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == 0) == 1 &&
            !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.MissionDeliver),
            "fresh foreign crew drop after handoff: one atomic hand-in, actor notice, no native relay");
    }
}
