using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestMissionSceneProfileNegotiation(string root)
    {
        const HelloExtClientFeatures all = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.ReleasedMissionDelivery | HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo;
        const HelloExtServerFlags optional = HelloExtServerFlags.CrewPreparedMissionDelivery | HelloExtServerFlags.ReleasedMissionDelivery |
            HelloExtServerFlags.PreparedMissionReputationFence | HelloExtServerFlags.BoundMissionCargo;
        var cfg = new ServerConfig { WorldId = "mission-scene-profiles", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        uint sid = 69;
        uint Expect(string version, HelloExtClientFeatures offered, HelloExtServerFlags expected, ModCapabilityEntry[] caps = null)
        {
            uint session = sid++;
            uint net = AuthenticateModClient(host, tx, session, IdentityCrypto.GenerateIdentity(), "Sailor", null, out bool rejected,
                capabilities: caps, gameVersion: version, coreFeatures: offered);
            var ack = tx.Sent.Where(p => p.SessionId == session).Select(p => p.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!rejected && net != 0 && ((HelloExtServerFlags)ack.ServerFlags & optional) == expected,
                "only supported mission dependencies may be acknowledged for game " + version + " (" + offered + ")");
            Assert(ack.PreparedMissionPortMask.HasValue == ((offered & HelloExtClientFeatures.MissionPortPolicy) != 0),
                "only an opting-in client receives the optional mode-one mask");
            if (ack.PreparedMissionPortMask.HasValue)
                Assert(MissionPortPolicy.Allows(ack.PreparedMissionPortMask.Value, 22, 0) &&
                    !MissionPortPolicy.Allows(ack.PreparedMissionPortMask.Value, 7, 0),
                    "the policy admits surveyed Laguna and excludes the unsupported native-only port");
            return session;
        }

        uint capable = Expect("1.0.3", all, optional);
        uint legacy = Expect("1.0.3", all & ~HelloExtClientFeatures.MissionPortPolicy, HelloExtServerFlags.None);
        uint betterPorts = Expect("1.0.3", all, HelloExtServerFlags.PreparedMissionReputationFence,
            new[] { new ModCapabilityEntry { Guid = MissionPortPolicy.BetterPortsGuid, Version = "fixture", FeatureFlags = 0 } });
        Assert(host.SessionsByIdInternal[betterPorts].UnderstandsBoundMissionCargo &&
            !host.SessionsByIdInternal[betterPorts].SurveyedVanillaMissionScene,
            "BetterPorts presence with a failed adapter denies native scene rights, not bound identity decoding");
        Expect("1.0.4", all, optional);
        Expect("1.0.5", all, HelloExtServerFlags.None);
        Expect("27456040", all, HelloExtServerFlags.None);
        Expect("", all, HelloExtServerFlags.None);
        Expect("1.0.3", HelloExtClientFeatures.None, HelloExtServerFlags.None);
        Expect("1.0.3", all & ~HelloExtClientFeatures.CrewPreparedMissionDelivery, HelloExtServerFlags.PreparedMissionReputationFence);
        Expect("1.0.3", all & ~HelloExtClientFeatures.PreparedMissionDelivery, HelloExtServerFlags.PreparedMissionReputationFence);
        Expect("1.0.3", all & ~HelloExtClientFeatures.PreparedMissionReputationFence,
            HelloExtServerFlags.CrewPreparedMissionDelivery | HelloExtServerFlags.ReleasedMissionDelivery);

        var records = tx.Sent.Where(p => p.SessionId == capable).Select(p => p.Msg).ToList();
        int atPolicy = records.FindIndex(m => m is ModStateDeltaMsg d && ReadPolicyDelta(d, out _));
        int atJournal = records.FindIndex(m => m is CrewMissionStateMsg);
        Assert(atPolicy >= 0 && atJournal > atPolicy, "fresh join puts latest port policy before first crew journal");

        tx.Sent.Clear();
        RegisterPolicyFixturePort(host, 22);
        Assert(tx.Sent.Any(p => p.SessionId == capable && p.Msg is ModStateDeltaMsg d && ReadPolicyDelta(d, out ulong mask) &&
            !MissionPortPolicy.Allows(mask, 22, 0) && MissionPortPolicy.Allows(mask, 9, 0)) &&
            !tx.Sent.Any(p => p.SessionId == legacy && p.Msg is ModStateDeltaMsg d && ReadPolicyDelta(d, out _)),
            "runtime override is delivered only to negotiated peers without disabling unrelated routes");
        tx.Sent.Clear();
        host.Ports.UnregisterOwner("policy-fixture");
        Assert(tx.Sent.Any(p => p.SessionId == capable && p.Msg is ModStateDeltaMsg d && ReadPolicyDelta(d, out ulong mask) &&
            MissionPortPolicy.Allows(mask, 22, 0)), "removing a runtime override restores eligibility");

        var ackFixture = new HelloExtAckMsg { Mode = 1, WorldEpoch = 5 };
        var writer = new NetDataWriter();
        ackFixture.Serialize(writer);
        int legacyLength = writer.Length;
        ackFixture.PreparedMissionPortMask = MissionPortPolicy.PortBit(0);
        writer.Reset(); ackFixture.Serialize(writer);
        var decoded = new HelloExtAckMsg();
        var reader = new NetDataReader(writer.CopyData());
        decoded.Deserialize(reader);
        Assert(writer.Length == legacyLength + 12 && reader.EndOfData && decoded.PreparedMissionPortMask == ackFixture.PreparedMissionPortMask,
            "the negotiated mode-one tail is fixed and fully decoded without a protocol bump");
        ackFixture.Mode = 0;
        writer.Reset(); ackFixture.Serialize(writer);
        reader = new NetDataReader(writer.CopyData());
        decoded.Deserialize(reader);
        Assert(reader.EndOfData && !decoded.PreparedMissionPortMask.HasValue,
            "mode zero never contains the new payload and reused objects clear it");
    }
    private static bool ReadPolicyDelta(ModStateDeltaMsg state, out ulong mask)
    {
        mask = 0;
        return state.SourceNetId == 1 && state.ModId == WorldServerHost.SystemServerEndpointsModId &&
            MissionPortPolicy.TryDecode(state.Entries.SingleOrDefault(e => e.KeyId == MissionPortPolicy.SystemKey)?.Value, out mask);
    }

    private static void RegisterPolicyFixturePort(WorldServerHost host, int endpoint)
    {
        Assert(WorldPortCatalog.TryGetPort(endpoint, out var port), "fixture catalog endpoint");
        host.Ports.RegisterCustomPort(new CustomPortRegistration { PortIndex = endpoint, Name = "Policy fixture",
            Region = port.Region, Position = new Vector3(port.X, 0f, port.Z) }, "policy-fixture");
    }

    private static void TestMissionPortPolicyRouting(string root)
    {
        foreach (bool betterPortsLeader in new[] { false, true })
        {
            var cfg = new ServerConfig { WorldId = betterPortsLeader ? "freight-policy-mixed" : "freight-policy-reload",
                Port = 0, CrewMode = ServerConfig.CrewModeSoloTeams, UseRealStarterWorld = false, ShareMods = false };
            var tx = new ModApiSmokeTransport();
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
            var position = WorldServerHost.GoldRockHandInCenter;
            host.Database.AddStarterVessel(10, position);
            const uint leaderSession = 301, actorSession = 302;
            const int itemId = 581, prefab = 55;
            const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy |
                HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery;
            PlayerRecord Join(uint sid, ModCapabilityEntry[] caps, out uint net)
            {
                var id = IdentityCrypto.GenerateIdentity();
                var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = position;
                net = AuthenticateModClient(host, tx, sid, id, player.Name, null, out bool rejected,
                    capabilities: caps, gameVersion: "1.0.3", coreFeatures: flags);
                Assert(!rejected, "mission policy fixture admitted");
                SendModWireMsg(host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                    Pos = position, Rot = Quaternion.identity });
                return player;
            }
            var owner = Join(leaderSession, betterPortsLeader
                ? new[] { new ModCapabilityEntry { Guid = MissionPortPolicy.BetterPortsGuid, Version = "fixture" } } : null,
                out uint leaderNet);
            var actor = Join(actorSession, null, out _);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(host.Economy.CreateOrRenameCrew(owner.PlayerId, "Freighters", false, now, out string err), err);
            Assert(host.Economy.JoinCrew(actor.PlayerId, owner.CrewId, now, out err), err);
            host.Tick(host.ClockMs + 2000L);
            Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == leaderNet, "fixture leader participates");
            var crew = host.Database.Crews[actor.CrewId];
            var journal = new MissionEntry { MissionIndex = 0, OriginPort = 22, DestinationPort = 0,
                GoodPrefabIndex = prefab, GoodCount = 1, TotalPrice = 80, Distance = 2f, DueDay = host.Database.GameDay };
            crew.SavedMissions.Add(journal);
            host.Database.Items[itemId] = new ItemRecord { ItemId = itemId, PrefabIndex = prefab, LocalPos = position,
                MissionIndex = 0, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
            var request = new MissionDeliverMsg { InstanceId = itemId, PrefabIndex = prefab, PortIndex = 0,
                RequestId = 0x80000081u, PrepareOnly = true };
            ulong before = host.Database.LastOperationId;
            tx.Sent.Clear();
            SendModWireMsg(host, actorSession, request);
            if (betterPortsLeader)
            {
                Assert(tx.Sent.Any(p => p.SessionId == actorSession && p.Msg is MissionDeliverResultMsg refuse &&
                    !refuse.Delivered && refuse.RequestId == request.RequestId) &&
                    !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.MissionDeliver),
                    "strict request never falls back through a leader whose scene is not qualified");
                request.PrepareOnly = false;
                request.RequestId++;
                tx.Sent.Clear();
                SendModWireMsg(host, actorSession, request);
            }
            var envelope = tx.Sent.Where(p => p.SessionId == leaderSession).Select(p => p.Msg)
                .OfType<RelayStampedEnvelopeMsg>().Single(e => e.InnerMsgType == MsgType.MissionDeliver);
            var relayed = new MissionDeliverMsg();
            relayed.Deserialize(new NetDataReader(envelope.InnerPayload));
            Assert(relayed.PrepareOnly != betterPortsLeader,
                "known ordinary cargo can use legacy with a non-vanilla leader, otherwise the exact scene uses preparation");
            if (!betterPortsLeader)
            {
                RegisterPolicyFixturePort(host, journal.OriginPort);
                SendModWireMsg(host, leaderSession, new MissionDeliverResultMsg
                {
                    RequestId = relayed.RequestId, Delivered = true, Text = "PREPARED_DELIVER:0:0",
                });
                Assert(tx.Sent.Any(p => p.SessionId == actorSession && p.Msg is MissionDeliverResultMsg refuse &&
                    !refuse.Delivered && refuse.RequestId == request.RequestId),
                    "server revalidates the live origin after an accepted preparation round trip");
            }
            Assert(host.Database.LastOperationId == before && crew.SavedMissions.Single().Equals(journal) &&
                host.Database.Items[itemId].Placement != ItemPlacementKind.Tombstone,
                "no unintended wallet, journal, or cargo mutation before legitimate final settlement");
        }
    }
}
