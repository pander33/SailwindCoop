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
    private static void TestPrivatePreparedMissionHistory(string root)
    {
        CheckCombinedHistoryAcknowledgement();
        const string world = "prepared-private-history";
        const uint actor = 91, mate = 92, nearby = 93;
        const int prefab = 55, itemId = 612;
        const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionHistory;
        var cfg = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        string dir = Path.Combine(root, world);
        var tx = new ModApiSmokeTransport();
        var people = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var location = WorldServerHost.GoldRockHandInCenter;
        var host = new WorldServerHost(dir, tx, cfg);
        (PlayerRecord player, uint net) Join(uint sid, int account, bool history = true)
        {
            var id = people[account];
            var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Freighter " + account, "");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = location;
            var offered = history ? flags : flags & ~HelloExtClientFeatures.PreparedMissionHistory;
            uint netId = AuthenticateModClient(host, tx, sid, id, p.Name, null, out bool rejected,
                gameVersion: "1.0.3", coreFeatures: offered);
            Assert(!rejected && netId != 0 && tx.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg)
                .OfType<HelloExtAckMsg>().Any(x => x.Mode == 1 && x.PreparedMissionHistory == history),
                "private history requires its authenticated capability");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = location, Rot = Quaternion.identity });
            return (p, netId);
        }

        PreparedMissionBook ReadHistory(uint sid, Guid viewer)
        {
            var snapshot = tx.Sent.Where(x => x.SessionId == sid && x.Method == DeliveryMethod.ReliableOrdered)
                .Select(x => x.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Last(x => x.SubType == (ushort)WorldAdminSubType.PreparedMissionHistory);
            var active = host.SessionsByIdInternal[sid];
            var hist = PreparedMissionBook.ReadProjection(snapshot.Payload, host.Database.WorldEpoch, viewer, active.SubscriptionId);
            Assert(hist != null &&
                PreparedMissionBook.ReadProjection(snapshot.Payload, host.Database.WorldEpoch, viewer, active.SubscriptionId + 1) == null &&
                PreparedMissionBook.ReadProjection(snapshot.Payload, host.Database.WorldEpoch, Guid.NewGuid(), active.SubscriptionId) == null &&
                PreparedMissionBook.ReadProjection(snapshot.Payload, host.Database.WorldEpoch + 1, viewer, active.SubscriptionId) == null,
                "a history projection is tied to the exact private viewer and current link");
            return hist;
        }

        int cashA = 0, cashB = 0;
        ulong handIn = 0;
        Guid crewId = Guid.Empty;
        try
        {
            host.Database.AddStarterVessel(10, location);
            var a = Join(actor, 0);
            var b = Join(mate, 1, history: false);
            var c = Join(nearby, 2);
            host.Tick(host.ClockMs + 2000L);
            Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == a.net, "fixture leader");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(host.Economy.CreateOrRenameCrew(a.player.PlayerId, "Prepared history", false, now, out string err), err);
            crewId = a.player.CrewId;
            Assert(host.Economy.JoinCrew(b.player.PlayerId, crewId, now, out err), err);
            var crew = host.Database.Crews[crewId];
            crew.SavedMissions.Add(new MissionEntry { MissionIndex = 2, OriginPort = 9, DestinationPort = 0,
                GoodPrefabIndex = prefab, GoodCount = 1, TotalPrice = 100, Distance = 2f, DueDay = 16 });
            host.Database.GameDay = 21;
            host.Database.Items[itemId] = new ItemRecord { ItemId = itemId, PrefabIndex = prefab,
                MissionIndex = 2, Placement = ItemPlacementKind.WorldShore, LocalPos = location,
                AccessMode = ItemAccessMode.Crew, OwnerCrewId = crewId };
            var snapshot = host.Database.CloneSnapshot();
            host.Checkpoints.WriteCheckpoint(snapshot, host.Receipts.Snapshot());
            cashA = a.player.Currencies[0];
            cashB = b.player.Currencies[0];
            tx.Sent.Clear();
            var request = new MissionDeliverMsg { InstanceId = itemId, PrefabIndex = prefab, PortIndex = 0, RequestId = 0x80000081u };
            SendModWireMsg(host, actor, request);
            SendModWireMsg(host, actor, request);

            var aBook = ReadHistory(actor, a.player.PlayerId);
            var bBook = PreparedMissionBook.Decode(host.Economy.PreparedHistoryFor(b.player.PlayerId));
            handIn = host.Database.LastOperationId;
            Assert(handIn == snapshot.LastOperationId + 1 &&
                aBook.Recent.Single().Operation == handIn && bBook.Recent.Single().Operation == handIn &&
                aBook.Recent.Single().Day == 21 && bBook.Recent.Single().Day == 21 &&
                aBook.AllTime[0].Expected == 51 && aBook.AllTime[0].Actual == 38 &&
                bBook.AllTime[0].Expected == 49 && bBook.AllTime[0].Actual == 37 &&
                crew.SavedMissions.Count == 0 && host.Database.Items[itemId].Placement == ItemPlacementKind.Tombstone,
                "history and exact odd late-fee split are part of the one committed hand-in");
            Assert(tx.Sent.Count(x => x.Msg is WorldAdminEnvelopeMsg h &&
                h.SubType == (ushort)WorldAdminSubType.PreparedMissionHistory) == 1 &&
                !tx.Sent.Any(x => x.SessionId == nearby && x.Msg is WorldAdminEnvelopeMsg h &&
                    h.SubType == (ushort)WorldAdminSubType.PreparedMissionHistory) &&
                tx.Sent.Count(x => x.SessionId == mate && x.Msg is MissionRewardMsg m &&
                    !m.LocalDelivery && m.Amount == 37 && m.ExpectedReward == 49) == 1 &&
                !tx.Sent.Any(x => x.SessionId == actor && x.Msg is MissionRewardMsg m && !m.LocalDelivery) &&
                c.player.Currencies[0] == snapshot.Players[c.player.PlayerId].Currencies[0],
                "new peer receives typed history only; older entitled teammate keeps its one compatible projection");

            // Pre-extension WAL still restores the original authority and makes
            // no invented history entry if the record did not persist its day.
            WalJournal.ScanReadOnly(dir, snapshot.LastOperationId, out var records);
            var old = records.Single();
            int footerBytes = sizeof(uint) + sizeof(int) + sizeof(byte) +
                System.Text.Encoding.UTF8.GetByteCount(aBook.Missions[0].Destination);
            old.Facts = old.Facts.Take(old.Facts.Length - footerBytes).ToArray();
            new EconomyEngine(snapshot, host.Wal, new ReceiptCache()).ApplyWalReplay(old);
            Assert(snapshot.Crews[crewId].SavedMissions.Count == 0 &&
                snapshot.Players[a.player.PlayerId].Currencies[0] == cashA + 38 &&
                !snapshot.Sidecars.Keys.Any(x => x.StartsWith("mission-history:v1:", StringComparison.Ordinal)),
                "do not reconstruct an old receipt by looking at the current day or wallet");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        using (host = new WorldServerHost(dir, tx, cfg))
        {
            Assert(host.Database.LastOperationId == handIn && host.Database.Crews[crewId].SavedMissions.Count == 0,
                "restart replays exactly the committed op");
            host.Database.GameDay = 23;
            Join(96, 0);
            Join(97, 1);
            Join(98, 2);
            var aBook = ReadHistory(96, people[0].PlayerId);
            var bBook = ReadHistory(97, people[1].PlayerId);
            var cBook = ReadHistory(98, people[2].PlayerId);
            Assert(aBook.Recent.Single().Day == 21 && aBook.Recent.Single().Operation == handIn &&
                bBook.AllTime[0].Actual == 37 && cBook.LastOperation == 0 &&
                host.Database.Players[people[0].PlayerId].Currencies[0] == cashA + 38 &&
                host.Database.Players[people[1].PlayerId].Currencies[0] == cashB + 37 &&
                !tx.Sent.Any(x => x.Msg is MissionRewardMsg),
                "each entitled rejoin gets its private original day; restart neither pays again nor replays a toast");
        }
        CheckScopedPreparedMissionHistory(root);
    }

    private static void CheckCombinedHistoryAcknowledgement()
    {
        var ack = new HelloExtAckMsg { Mode = 1, WorldEpoch = 4, NativeRescueV2 = true, HandTransfersV1 = true,
            CanonicalMissionAcceptV1 = true, PreparedMissionHistory = true, PreparedMissionPortMask = 7 };
        var writer = new NetDataWriter();
        ack.Serialize(writer);
        var reader = new NetDataReader(writer.CopyData());
        var decoded = new HelloExtAckMsg();
        decoded.Deserialize(reader);
        Assert(reader.EndOfData && decoded.NativeRescueV2 && decoded.HandTransfersV1 &&
            decoded.CanonicalMissionAcceptV1 && decoded.PreparedMissionHistory && decoded.PreparedMissionPortMask == 7,
            "all four independent acknowledgements share one ordered CAP1 trailer");
        writer.Reset();
        new HelloExtAckMsg { Mode = 0, PreparedMissionHistory = true }.Serialize(writer);
        reader = new NetDataReader(writer.CopyData());
        decoded.Deserialize(reader);
        Assert(reader.EndOfData && !decoded.PreparedMissionHistory && !decoded.CanonicalMissionAcceptV1,
            "a challenge advertises no granted private history or mission acceptance");
    }

    private static void CheckScopedPreparedMissionHistory(string root)
    {
        const uint sid = 93;
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "scoped-private-mission-history", Port = 0,
            RequireScopedAuthorityV1 = true, UseRealStarterWorld = false, ShareMods = false };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var shore = WorldServerHost.GoldRockHandInCenter;
        host.Database.AddStarterVessel(10, shore);
        var id = IdentityCrypto.GenerateIdentity();
        var actor = host.Database.GetOrCreatePlayer(id.PlayerId, "Freighter", "");
        actor.SupportKind = SupportAnchorKind.Shore;
        actor.SupportPos = shore;
        actor.HasCompletedInitialSpawn = true;
        var book = new PreparedMissionBook();
        book.Append(new PreparedMissionBook.Receipt { Operation = 1, Day = 21, Region = 0, Prefab = 55,
            Expected = 33, Actual = 30, Count = 1, Destination = "Gold Rock City" });
        host.Database.Sidecars["mission-history:v1:" + actor.PlayerId.ToString("N")] = book.Encode();
        ScopedHello(host, cfg, wire, sid, id, ScopedTestFeatures | HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionHistory, requiresScope: true, gameVersion: "1.0.3");
        ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        var begin = ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single();
        Assert(ScopedAuthorityWire.TryKey(begin, out var key), "history fixture has a negotiated scoped key");
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        bool IsHistory(INetMessage msg) => msg is WorldAdminEnvelopeMsg w &&
            w.SubType == (ushort)WorldAdminSubType.PreparedMissionHistory;
        Assert(!wire.Sent.Any(x => IsHistory(x.Msg)), "never send private history during the scoped loading cut");
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        var projected = wire.Sent.Single(x => IsHistory(x.Msg));
        var frame = (WorldAdminEnvelopeMsg)projected.Msg;
        Assert(projected.SessionId == sid && projected.Channel == PeerExt.MarketChannel &&
            PreparedMissionBook.ReadProjection(frame.Payload, key.WorldEpoch, actor.PlayerId, key.Subscription)
                ?.Recent.Single().Day == 21,
            "scoped private history appears only after the actual grant and binds to scoped subscription");
    }
}
