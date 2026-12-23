using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Mission Rework hands cargo in from the port's receiving area. The crates are loose, the
    // office can be far from them, and ordinary (unbound) crates of one mission go one by one.
    private static void TestStagedMissionDelivery(string root)
    {
        CheckStagedMissionDelivery(root, "staged-both", leaderMod: true, foreign: false);
        CheckStagedMissionDelivery(root, "staged-vanilla-leader", leaderMod: false, foreign: false);
        CheckStagedMissionDelivery(root, "staged-foreign-leader", leaderMod: true, foreign: true);
    }

    private static void CheckStagedMissionDelivery(string root, string world, bool leaderMod, bool foreign)
    {
        const uint leader = 91, member = 92, economy = 93;
        const int prefab = 55, first = 700, second = 701, own = 702, blocked = 703;
        var config = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false, PinFirstClientMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, config);
        var office = WorldServerHost.GoldRockHandInCenter;
        var area = office + new Vector3(30f, 0f, 0f);
        host.Database.AddStarterVessel(10, office);
        PlayerRecord Join(uint sid, ModFeatures mod, string guid)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Stevedore " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = area;
            uint netId = AuthenticateModClient(host, tx, sid, id, player.Name, null, out bool rejected,
                capabilities: mod == ModFeatures.None ? null : new[] { new ModCapabilityEntry { Guid = guid,
                    Version = "1.0.3", FeatureFlags = (ulong)mod } },
                gameVersion: "1.0.3", coreFeatures: HelloExtClientFeatures.MissionPortPolicy |
                    HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
                    HelloExtClientFeatures.PreparedMissionReputationFence);
            Assert(!rejected && netId != 0 && (host.SessionsByIdInternal[sid].ModFeatures & mod) == mod,
                "staged hand-in fixture joins with its mod");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = area, Rot = Quaternion.identity });
            return player;
        }
        const string rework = "com.nandbrew.missionrework";
        var captain = Join(leader, leaderMod ? ModFeatures.MissionRework : ModFeatures.None, rework);
        var actor = Join(member, ModFeatures.MissionRework, rework);
        var trader = Join(economy, ModFeatures.EconomyOverhaul, "DogEggz.EconomyOverhaul");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(actor.PlayerId, "Stevedores", false, now, out string err), err);
        Assert(host.Economy.JoinCrew(trader.PlayerId, actor.CrewId, now, out err), err);
        if (!foreign) Assert(host.Economy.JoinCrew(captain.PlayerId, actor.CrewId, now, out err), err);
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == host.SessionsByIdInternal[leader].NetId,
            "fixture has a separate current leader");

        void Contract(PlayerRecord owner, byte slot, int count)
        {
            host.Database.Crews[owner.CrewId].SavedMissions.Add(new MissionEntry { MissionIndex = slot, OriginPort = 9,
                DestinationPort = 0, GoodPrefabIndex = prefab, GoodCount = count, TotalPrice = 40 * count, Distance = 2f,
                DueDay = host.Database.GameDay });
        }
        void Crate(PlayerRecord owner, int id, byte slot) => host.Database.Items[(uint)id] = new ItemRecord
        {
            ItemId = (uint)id, PrefabIndex = prefab, MissionIndex = slot, AccessMode = ItemAccessMode.Crew,
            OwnerCrewId = owner.CrewId, Placement = ItemPlacementKind.WorldShore, LocalPos = area,
        };
        Contract(actor, 1, 2);
        Crate(actor, first, 1);
        Crate(actor, second, 1);
        MissionEntry? Slot(PlayerRecord owner, byte slot) => host.Database.Crews[owner.CrewId].SavedMissions
            .Where(m => m.MissionIndex == slot).Select(m => (MissionEntry?)m).SingleOrDefault();
        void Send(uint sid, int cargo, uint request, bool prepare = true)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sid, new MissionDeliverMsg { InstanceId = cargo, PrefabIndex = prefab, PortIndex = 0,
                RequestId = request, StagedCargo = true, PrepareOnly = prepare });
        }
        MissionDeliverMsg Relayed()
        {
            var envelope = tx.Sent.Where(p => p.SessionId == leader).Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>()
                .SingleOrDefault(e => e.InnerMsgType == MsgType.MissionDeliver);
            if (envelope == null) return null;
            var wire = new MissionDeliverMsg();
            wire.Deserialize(new NetDataReader(envelope.InnerPayload));
            return wire;
        }
        MissionDeliverResultMsg Result(uint sid, uint request) => tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
            .OfType<MissionDeliverResultMsg>().SingleOrDefault(m => m.RequestId == request);
        void Confirm(MissionDeliverMsg wire) => SendModWireMsg(host, leader, new MissionDeliverResultMsg
            { RequestId = wire.RequestId, Delivered = true, Text = (foreign ? "SOLO_DELIVER:1:0" : "PREPARED_DELIVER:1:0") });

        int cash = actor.Currencies[0];
        ulong before = host.Database.LastOperationId;
        Send(member, first, 0x80000001u);
        var one = Relayed();
        Assert(one != null && one.PrepareOnly && one.StagedCargo && one.InstanceId == first,
            world + ": the leader is asked to check the staged crate, not to deliver it");
        Send(member, second, 0x80000002u);
        Assert(Relayed() == null && Result(member, 0x80000002u)?.Delivered == false,
            world + ": ordinary crates of one mission are settled one at a time");
        Assert(host.Database.LastOperationId == before && Slot(actor, 1).Value.DeliveredGoods == 0,
            world + ": asking changes nothing");

        tx.Sent.Clear();
        Confirm(one);
        Confirm(one);
        Assert(Result(member, 0x80000001u)?.Delivered == true && host.Database.LastOperationId == before + 1 &&
            Slot(actor, 1).Value.DeliveredGoods == 1 && host.Database.Items[first].Placement == ItemPlacementKind.Tombstone &&
            actor.Currencies[0] > cash,
            world + ": the server settles a crate from the receiving area once, away from the office");
        Send(member, second, 0x80000003u);
        Confirm(Relayed());
        Assert(Result(member, 0x80000003u)?.Text.Contains("Mission complete") == true && Slot(actor, 1) == null &&
            host.Database.LastOperationId == before + 2, world + ": the next crate completes the mission");

        // The leader's own hand-in is settled by the server as well.
        if (leaderMod)
        {
            Contract(captain, 2, 2);
            Crate(captain, own, 2);
            Send(leader, own, 0x80000004u);
            Assert(Relayed() == null && Result(leader, 0x80000004u)?.Delivered == true &&
                Slot(captain, 2).Value.DeliveredGoods == 1 && host.Database.Items[own].Placement == ItemPlacementKind.Tombstone,
                world + ": the leader gets a server receipt for its own crate");
            Send(leader, own, 0x80000005u);
            Assert(Result(leader, 0x80000005u)?.Delivered == false && Slot(captain, 2).Value.DeliveredGoods == 1,
                world + ": a repeated request for a settled crate is refused");
        }

        Contract(actor, 3, 2);
        Crate(actor, blocked, 3);
        before = host.Database.LastOperationId;
        Send(economy, blocked, 0x80000006u);
        Assert(Relayed() == null && Result(economy, 0x80000006u)?.Delivered == false && host.Database.LastOperationId == before,
            world + ": another economy's prices are not replaced by the vanilla reward");
        host.Database.Items[blocked].MissionIndex = 4;
        Send(member, blocked, 0x80000007u);
        Assert(Relayed() == null && Result(member, 0x80000007u)?.Delivered == false,
            world + ": a crate of no current mission gets an answer, not silence");
        host.Database.Items[blocked].MissionIndex = 3;
        if (!foreign)
        {
            Send(member, blocked, 0u, prepare: false);
            Assert(Relayed()?.PrepareOnly == false, world + ": an older client's staged request keeps its route");
        }
    }
}
