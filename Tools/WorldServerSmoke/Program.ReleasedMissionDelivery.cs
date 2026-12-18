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
            var flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
                HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo;
            if (enabled) flags |= HelloExtClientFeatures.ReleasedMissionDelivery;
            nets[index] = AuthenticateModClient(host, tx, sid, key, sailor.Name, null, out bool rejected,
                gameVersion: index == 1 ? "1.0.3" : "1.0.2", coreFeatures: flags);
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
        void Pose(bool held, uint request, float offset = 0, int cargoId = id)
        {
            var row = host.Database.Items[(uint)cargoId];
            SendModWireMsg(host, active, new ItemStateMsg { InstanceId = cargoId, PrefabIndex = prefab, Sold = true,
                Frame = CoordFrame.World, Pos = center + new Vector3(offset, 0, 0), Rot = Quaternion.identity,
                Revision = ++rev, HolderNetId = held ? nets[2] : 0, Requester = nets[2], RequestId = request });
            Assert(row.ItemRevision == rev && row.Placement == (held ? ItemPlacementKind.PlayerHand : ItemPlacementKind.WorldShore),
                "leader pose accepted by item ledger");
        }
        MissionDeliverMsg Release(uint request, bool submit = true, float offset = 0, bool reordered = false, int cargoId = id)
        {
            var row = host.Database.Items[(uint)cargoId];
            Pose(true, request - 1, cargoId: cargoId);
            if (submit)
                SendModWireMsg(host, holder, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = request,
                    InstanceId = cargoId, PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true });
            if (reordered)
            {
                var motion = new ItemStateMsg { InstanceId = cargoId, PrefabIndex = prefab, Sold = true,
                    Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Tick = 200,
                    Revision = ++rev, Requester = nets[2], RequestId = request };
                var wire = new NetDataWriter();
                motion.Serialize(wire);
                host.OnPacketReceived(active, PeerExt.ChannelFor(motion.Type), DeliveryMethod.Unreliable,
                    motion.Type, new ArraySegment<byte>(wire.CopyData()));
                Assert(row.Placement == ItemPlacementKind.WorldShore && row.ItemRevision == rev,
                    "newer loose motion arrives first");
                motion.Tick = 100;
                motion.Pos = center + new Vector3(22, 0, 0);
                SendModWireMsg(host, active, motion);
                Assert((row.LocalPos - center).sqrMagnitude < 0.1f, "late reliable ACK cannot rewind the accepted loose pose");
            }
            else Pose(false, request, offset, cargoId);
            return new MissionDeliverMsg { InstanceId = cargoId, PrefabIndex = prefab, PortIndex = 0,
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

        ItemRecord NewCargo(int cargoId) => new ItemRecord
        {
            ItemId = (uint)cargoId, PrefabIndex = prefab, MissionIndex = mission.MissionIndex,
            AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId, LocalPos = center,
            Placement = ItemPlacementKind.WorldShore,
        };
        Guid Bind(MissionEntry entry, params int[] cargoIds)
        {
            var token = Guid.NewGuid();
            Assert(host.SessionsByIdInternal[holder].SupportsBoundMissionCargo &&
                host.Economy.AcceptFreight(actor, crew, entry, token, host.ClockMs), "fixture accepts a bound freight generation");
            foreach (int cargoId in cargoIds)
                Assert(host.Economy.RegisterFreight(actor, NewCargo(cargoId), token, host.ClockMs, out _),
                    "fixture registers an exact freight crate");
            return token;
        }

        // Both valid Drops reach the server before either native trigger witness.
        var multi = mission;
        multi.GoodCount = 2;
        multi.TotalPrice = 160;
        Bind(multi, 26001, 26002);
        var first = Release(30, cargoId: 26001);
        var second = Release(32, cargoId: 26002);
        cash = actor.Currencies[0];
        ulong before = host.Database.LastOperationId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, first);
        Assert(crew.SavedMissions.Single().DeliveredGoods == 1 && host.Database.Items[26001].Placement == ItemPlacementKind.Tombstone,
            "the first released crate advances the same bound mission");
        SendModWireMsg(host, active, second);
        SendModWireMsg(host, active, first);
        SendModWireMsg(host, active, second);
        Assert(crew.SavedMissions.Count == 0 && actor.Currencies[0] == cash + 160 &&
            host.Database.Items[26002].Placement == ItemPlacementKind.Tombstone && host.Database.LastOperationId == before + 2 &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == 0) == 2,
            "each stacked release settles exactly once after progress on the same bound freight");

        var old = Bind(mission, 26003);
        var cancelled = Release(34, cargoId: 26003);
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, FreightId = old, BaseMissions = new[] { mission } });
        Assert(crew.SavedMissions.Count == 0 && host.Database.Items[26003].TombstoneReason == "MissionAbandon",
            "abandon retires released cargo before its witness can settle");
        var replacement = Bind(mission, 26004);
        Assert(replacement != old, "identical journal terms have a different freight generation");
        cash = actor.Currencies[0];
        before = host.Database.LastOperationId;
        SendModWireMsg(host, active, cancelled);
        Assert(crew.SavedMissions.Single().Equals(mission) && actor.Currencies[0] == cash &&
            host.Database.LastOperationId == before && host.Database.Items[26004].Placement != ItemPlacementKind.Tombstone,
            "a stale release cannot settle the replacement in the same slot");
        SendModWireMsg(host, active, Release(36, cargoId: 26004));
        Assert(crew.SavedMissions.Count == 0 && actor.Currencies[0] == cash + 80, "fresh bound release still settles");

        // Imported/legacy freight has no identity to prove continuity across journal changes.
        crew.SavedMissions.Add(multi);
        host.Database.Items[26005] = NewCargo(26005);
        host.Database.Items[26006] = NewCargo(26006);
        var legacyFirst = Release(38, cargoId: 26005);
        var legacySecond = Release(40, cargoId: 26006);
        SendModWireMsg(host, active, legacyFirst);
        cash = actor.Currencies[0];
        before = host.Database.LastOperationId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, legacySecond);
        SendModWireMsg(host, active, legacySecond);
        Assert(actor.Currencies[0] == cash && host.Database.LastOperationId == before &&
            crew.SavedMissions.Single().DeliveredGoods == 1 && host.Database.Items[26006].Placement != ItemPlacementKind.Tombstone &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && !m.Delivered &&
                m.RequestId == 0 && m.Text.Contains("try again")) == 1,
            "changed legacy journal is conservative and tells the dropper once to retry");
        SendModWireMsg(host, active, Release(42, cargoId: 26006));
        Assert(crew.SavedMissions.Count == 0 && actor.Currencies[0] == cash + 80, "fresh legacy evidence can settle");

        crew.SavedMissions.Add(mission);
        host.Database.Items[26007] = NewCargo(26007);
        var replacedLegacy = Release(44, cargoId: 26007);
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, BaseMissions = new[] { mission } });
        Assert(crew.SavedMissions.Count == 0, "legacy journal actually abandoned");
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AcceptOrUpdateSlot, Missions = new[] { mission } });
        Assert(crew.SavedMissions.Count == 0, "an old two-step cross-crew setup cannot save a phantom mission");
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId,
            Op = CrewMissionOp.SyncSnapshot, Missions = new[] { mission } });
        cash = actor.Currencies[0];
        before = host.Database.LastOperationId;
        SendModWireMsg(host, active, replacedLegacy);
        Assert(crew.SavedMissions.Single().Equals(mission) && actor.Currencies[0] == cash &&
            host.Database.LastOperationId == before && host.Database.Items[26007].Placement != ItemPlacementKind.Tombstone,
            "legacy journal disappearance invalidates a witness even if identical terms later reuse its slot");

        // A leader of the same crew observes the trigger on its own journal.
        // Match that observation to the verified Drop, not to the leader's wallet.
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, BaseMissions = new[] { mission } });
        var leaderPlayer = host.Database.Players[players[1].PlayerId];
        long wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(actor.PlayerId, "Released freight", false, wall, out string err), err);
        Assert(host.Economy.JoinCrew(leaderPlayer.PlayerId, actor.CrewId, wall, out err), err);
        var odd = mission;
        odd.TotalPrice = 81;
        Bind(odd, 26008);
        Release(46, cargoId: 26008);
        int leaderCash = leaderPlayer.Currencies[0];
        cash = actor.Currencies[0];
        tx.Sent.Clear();
        var ownJournal = new MissionDeliverMsg { InstanceId = 26008, PrefabIndex = prefab, PortIndex = 0,
            PrepareOnly = true, RequestId = 0x80000083u };
        SendModWireMsg(host, active, ownJournal);
        SendModWireMsg(host, active, ownJournal);
        Assert(host.Database.Items[26008].Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Count == 0 &&
            actor.Currencies[0] == cash + 41 && leaderPlayer.Currencies[0] == leaderCash + 40 &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionRewardMsg m && m.IsPreparedActorLog) == 1 &&
            !tx.Sent.Any(p => p.SessionId == active && p.Msg is MissionRewardMsg m && m.IsPreparedActorLog),
            "same crew shakeout: the remainder and actor history belong to the crew member who actually released the crate");
    }
}
