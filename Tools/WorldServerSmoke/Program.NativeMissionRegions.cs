using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPreparedMissionNativeRegions(string root)
    {
        var ports = new PortCatalogService();
        for (int id = 22; id <= 25; id++)
        {
            Assert(ports.TryGetPort(id, out var market) && market.Region == 3 &&
                PreparedMissionPorts.TryResolve(ports, id, true, out var port) && port.Region == 1,
                "Freight follows the native Port.region at each Lagoon port without changing market regions");
            Assert(!PreparedMissionPorts.TryResolve(ports, id, false, out _),
                "A non-surveyed client must not inherit the native Lagoon correction");
        }
        ports.RegisterCustomPort(new CustomPortRegistration { PortIndex = 22, Region = 2,
            Name = "Operator override", Position = new Vector3(110f, 0f, 120f) });
        Assert(ports.TryGetPort(22, out var custom) && custom.Region == 2 &&
            !PreparedMissionPorts.TryResolve(ports, 22, true, out _),
            "An overridden endpoint must not silently settle in native or operator-defined currency");

        CheckPreparedMissionNativeReward(root, originId: 0, destId: 22, originRegion: 0, currency: 1);
        CheckPreparedMissionNativeReward(root, originId: 23, destId: 0, originRegion: 1, currency: 0);
        CheckPreparedMissionNativeReward(root, originId: 24, destId: 9, originRegion: 1, currency: 1);
        CheckPreparedMissionNativeReward(root, originId: 25, destId: 0, originRegion: 1, currency: 0, gameVersion: "1.0.3");
        CheckPreparedMissionNativeReward(root, originId: 0, destId: 24, originRegion: 0, currency: 1, gameVersion: "1.0.3");
        CheckNativeFallbackRegions(root, origin: 22, destination: 0, originRegion: 1, destinationRegion: 0);
        CheckNativeFallbackRegions(root, origin: 0, destination: 22, originRegion: 0, destinationRegion: 1);
        foreach (byte parcel in new byte[] { 1, 2, 5 })
            CheckNativeFallbackRegions(root, origin: 22, destination: 0, originRegion: 1, destinationRegion: 0, postalKind: parcel);
        CheckNativeFallbackRegions(root, origin: 22, destination: 0, originRegion: -1, destinationRegion: 0, postalKind: 3);
    }

    private static void CheckNativeFallbackRegions(string root, int origin, int destination, int originRegion, int destinationRegion,
        byte postalKind = 0)
    {
        string world = "mission-native-fallback-region-" + origin + "-" + destination + "-" + postalKind;
        var cfg = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, cfg);
        host.Database.AddStarterVessel(10, WorldServerHost.GoldRockHandInCenter);
        var identity = IdentityCrypto.GenerateIdentity();
        const uint sid = 86;
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery;
        uint net = AuthenticateModClient(host, tx, sid, identity, "Freighter", null, out bool rejected,
            gameVersion: "1.0.3", coreFeatures: flags);
        Assert(!rejected && net != 0, "fallback actor has a surveyed vanilla scene");
        var actor = host.Database.Players[identity.PlayerId];
        var crew = host.Database.Crews[actor.CrewId];
        var legacy = new MissionEntry { MissionIndex = 2, OriginPort = origin, DestinationPort = destination,
            GoodPrefabIndex = 55, GoodCount = 2, TotalPrice = 70, Distance = 4f, DueDay = host.Database.GameDay };
        var bound = legacy;
        bound.MissionIndex = 0;
        Assert(host.Economy.AcceptFreight(actor, crew, bound, Guid.NewGuid(), host.ClockMs), "slot zero already has bound freight");
        legacy.PostalKind = postalKind;
        crew.SavedMissions.Add(legacy);
        var after = legacy;
        after.DeliveredGoods++;
        var rep = actor.Reputation.ToArray();
        SendModWireMsg(host, sid, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = legacy.MissionIndex,
            Op = CrewMissionOp.DeliverCargo, DeliveredIncrement = 1, BaseMissions = new[] { bound, legacy },
            Missions = new[] { bound, after }, CurrencyRegion = (byte)destinationRegion, RepRegion = (byte)destinationRegion,
            RepAmount = 6, RewardAmount = 35 });
        Assert(crew.SavedMissions.SequenceEqual(new[] { bound, after }),
            "native backup path advances the actual slot despite a different bound mission in slot zero");
        for (int i = 0; i < rep.Length; i++)
            Assert(actor.Reputation[i] == rep[i] + (i == originRegion || i == destinationRegion ? 6 : 0),
                "legacy hand-in uses native Lagoon source and destination reputation");
    }

    private static void CheckPreparedMissionNativeReward(string root, int originId, int destId, int originRegion, int currency,
        string gameVersion = "1.0.2")
    {
        string world = "native-mission-region-" + originId + "-" + destId + "-" + gameVersion;
        var cfg = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, world), tx, cfg);
        Assert(WorldPortCatalog.TryGetPort(destId, out var destination), "canonical hand-in position");
        var pos = destId == 0 ? WorldServerHost.GoldRockHandInCenter : new Vector3(destination.X, 2f, destination.Z);
        host.Database.AddStarterVessel(10, pos);
        var id = IdentityCrypto.GenerateIdentity();
        var actor = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
        actor.SupportKind = SupportAnchorKind.Shore;
        actor.SupportPos = pos;
        const uint sid = 86;
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery |
            HelloExtClientFeatures.CrewPreparedMissionDelivery;
        uint net = AuthenticateModClient(host, tx, sid, id, "Sailor", null, out bool rejected,
            gameVersion: gameVersion, coreFeatures: flags);
        Assert(!rejected && net != 0 && host.SessionsByIdInternal[sid].SupportsCrewPreparedMissionDelivery,
            "the surveyed vanilla mission client negotiated prepared delivery: " + gameVersion);
        SendModWireMsg(host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
            Pos = pos, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == net, "ship area has a lead simulator");

        var crew = host.Database.Crews[actor.CrewId];
        var mission = new MissionEntry { MissionIndex = 1, OriginPort = originId, DestinationPort = destId,
            GoodPrefabIndex = 55, GoodCount = 1, TotalPrice = 37, Distance = 3f, DueDay = host.Database.GameDay };
        crew.SavedMissions.Add(mission);
        const uint itemId = 7732;
        host.Database.Items[itemId] = new ItemRecord { ItemId = itemId, PrefabIndex = 55, MissionIndex = 1,
            LocalPos = pos, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId };
        var walletBefore = actor.Currencies.ToArray();
        var repBefore = actor.Reputation.ToArray();
        var before = host.Database.CloneSnapshot();

        tx.Sent.Clear();
        for (int i = 0; i < 2; i++)
            SendModWireMsg(host, sid, new MissionDeliverMsg { InstanceId = (int)itemId, PrefabIndex = 55,
                PortIndex = destId, RequestId = 0x80000075u });
        Assert(tx.Sent.Count(p => p.SessionId == sid && p.Msg is MissionDeliverResultMsg ack && ack.Delivered) == 1 &&
            host.Database.Items[itemId].Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Count == 0 &&
            host.Database.LastOperationId == before.LastOperationId + 1,
            "The duplicate cannot settle twice; payout, crate and journal are one WAL change");

        void ExpectNativeEconomy(PlayerRecord p)
        {
            for (int r = 0; r < walletBefore.Length; r++)
                Assert(p.Currencies[r] == walletBefore[r] + (r == currency ? 37 : 0), "payout uses the native destination currency only");
            for (int r = 0; r < repBefore.Length; r++)
                Assert(p.Reputation[r] == repBefore[r] + (r == originRegion || r == currency ? 9 : 0),
                    "reputation uses both native Port.region values, counted once if equal");
        }
        ExpectNativeEconomy(actor);
        WalJournal.ScanReadOnly(Path.Combine(root, world), before.LastOperationId, out var records);
        new EconomyEngine(before, host.Wal, new ReceiptCache()).ApplyWalReplay(records.Single());
        ExpectNativeEconomy(before.Players[id.PlayerId]);
        Assert(tx.Sent.Any(p => p.SessionId == sid && p.Msg is WalletStateMsg w &&
            w.Currency[currency] == walletBefore[currency] + 37), "client wallet projects the native payout currency");
    }
}
