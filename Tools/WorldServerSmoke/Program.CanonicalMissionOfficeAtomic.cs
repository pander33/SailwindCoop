using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCanonicalMissionOfficeAtomic(string root)
    {
        const HelloExtClientFeatures native = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo |
            HelloExtClientFeatures.CanonicalMissionAcceptV1;
        var cfg = new ServerConfig { WorldId = "canonical-office-atomic", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        string dir = Path.Combine(root, cfg.WorldId);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "native origin port");
        Vector3 dock = new Vector3(port.X, 2f, port.Z);
        var actor = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        WorldServerHost host = new WorldServerHost(dir, tx, cfg);
        EconomyStateMsg Snapshot() => host.ModCompat.BuildBaselineMessages(ModFeatures.None)
            .Select(i => i.Message).OfType<EconomyStateMsg>().Single();
        int Count(EconomyStateMsg state, int good) => state.Offices.Single(o => o.Port == 0).Goods.Count(g => g == good);
        CanonicalMissionAcceptRequest req = null, mail = null;
        Guid crewId = Guid.Empty;
        ulong operation = 0, revision = 0;
        uint[] ids = null, partialIds = null, mailIds = null;
        try
        {
            var player = host.Database.GetOrCreatePlayer(actor.PlayerId, "A", "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = dock;
            uint net = AuthenticateModClient(host, tx, 91, actor, "A", null, out _, gameVersion: "1.0.4", coreFeatures: native);
            SendModWireMsg(host, 91, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = dock, Rot = Quaternion.identity });
            var session = host.SessionsByIdInternal[91];
            Assert(session.SupportsCanonicalMissionAcceptV1 && tx.Sent.Any(s => s.SessionId == 91 &&
                s.Msg is HelloExtAckMsg ack && ack.Mode == 0 &&
                (ack.EffectiveModFeatures & HelloExtMsg.AtomicMissionOfficeOffer) != 0),
                "server offers atomic office negotiation without changing legacy acknowledgement capabilities");
            crewId = player.CrewId;
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            host.ModCompat.SetPrimaryEconomyLeader(net);
            var context = new ModCompatSenderContext { SessionId = 91, NetId = net, PlayerId = actor.PlayerId,
                BubbleId = 1, IsPlaying = true, IsBubbleLeader = true, ModFeatures = ModFeatures.None };
            bool State(EconomyStateMsg msg) => host.ModCompat.HandleModMessage(msg, context, tx, new[] { context });
            CanonicalMissionAcceptRequest Request(int prefab, int count, bool atomic = true) => new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), WorldEpoch = host.Database.WorldEpoch, CrewId = crewId,
                JournalRevision = host.Database.DomainRevision, DockPosition = dock, DockRotation = Quaternion.identity, AtomicOffice = atomic,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = prefab, GoodCount = count,
                    TotalPrice = 80, DueDay = 9 }
            };
            OperationReceiptMsg Result(uint sid)
            {
                var msg = tx.Sent.Where(s => s.SessionId == sid).Select(s => s.Msg).OfType<WorldAdminEnvelopeMsg>()
                    .Last(m => m.SubType == (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1);
                Assert(CanonicalMissionAcceptRequest.TryReadReceipt(msg, out var receipt), "canonical receipt decodes");
                return receipt;
            }
            req = Request(26, 2);
            operation = host.Database.LastOperationId;
            int itemCount = host.Database.Items.Count;
            SendModWireMsg(host, 91, req.Pack());
            Assert(Result(91).Status == (byte)OperationReceiptStatus.Conflict &&
                host.Database.LastOperationId == operation && host.Database.Items.Count == itemCount &&
                host.Database.Crews[crewId].SavedMissions.Count == 0, "fresh unrecorded office waits for authoritative state; no effect");
            var offices = new[] { new MissionOffice { Port = 0, Slot = 0, Goods = new[] { 26, 26, 26, 26, 6, 54 } } };
            Assert(State(new EconomyStateMsg { VanillaStock = true, Ports = new[] { new MarketPort {
                Port = 0, Supply = new float[65], Bonus = float.NaN } }, Offices = offices }), "seed office after checkpoint");
            var before = Snapshot();
            Assert(Count(before, 26) == 4, "seeded four goods");
            revision = before.MarketRevision;
            Assert(CanonicalMissionAcceptRequest.TryRead(req.Pack(), out var decoded) && decoded.AtomicOffice,
                "new request round-trips the exact optional marker");
            var legacyWire = Request(6, 1, false).Pack();
            Assert(legacyWire.Payload.Length + sizeof(uint) == req.Pack().Payload.Length &&
                CanonicalMissionAcceptRequest.TryRead(legacyWire, out var legacyRead) && !legacyRead.AtomicOffice,
                "legacy request remains byte-shape compatible");
            var invalid = req.Pack();
            invalid.Payload[invalid.Payload.Length - 1] ^= 1;
            Assert(!CanonicalMissionAcceptRequest.TryRead(invalid, out _), "unknown atomic request trailer is refused");
            // Do not observe or project any receipt. The server must spend the office in the grant itself.
            SendModWireMsg(host, 91, req.Pack());
            var after = Snapshot();
            Assert(host.Database.LastOperationId == operation + 1 && host.Database.Crews[crewId].SavedMissions.Count == 1,
                "the canonical operation owns one grant");
            Assert(Count(after, 26) == 2 && Count(after, 6) == 1 && after.MarketRevision == revision + 1,
                "the receipt-independent canonical commit must debit exactly two office goods and advance market revision");
            Assert(tx.Sent.Any(sent => sent.SessionId == 91 && sent.Msg is EconomyStateMsg changed &&
                changed.MarketRevision == revision + 1 && changed.Offices != null && Count(changed, 26) == 2),
                "the authoritative office publication reaches the actor independently of personal receipt projection");
            Assert(CanonicalMissionAcceptRequest.TryReadAccepted(Result(91).ResultPayload, out _, out _, out _, out ids, out bool atomic) &&
                atomic && ids.All(host.Database.Items.ContainsKey), "receipt proves actual atomic office debit");
            Assert(ids.Length == 2, "exact issued identities");
            SendModWireMsg(host, 91, req.Pack());
            Assert(host.Database.LastOperationId == operation + 1 && Count(Snapshot(), 26) == 2,
                "duplicate request never spends the same office twice");
            Assert(!State(new EconomyStateMsg { VanillaStock = true, MarketRevision = revision, Offices = offices }) &&
                Count(Snapshot(), 26) == 2, "stale leadership snapshot cannot restore the spent goods");
            req.AtomicOffice = false;
            SendModWireMsg(host, 91, req.Pack());
            Assert(Result(91).Status == (byte)OperationReceiptStatus.Conflict && Count(Snapshot(), 26) == 2,
                "a cached atomic receipt cannot be relabelled as a legacy contract");
            req.AtomicOffice = true;

            var missing = Request(1, 1);
            itemCount = host.Database.Items.Count;
            SendModWireMsg(host, 91, missing.Pack());
            Assert(Result(91).Status == (byte)OperationReceiptStatus.Conflict && host.Database.LastOperationId == operation + 1 &&
                host.Database.Items.Count == itemCount && Snapshot().MarketRevision == revision + 1,
                "exhausted or absent good cannot create cargo without debit");

            var partial = Request(224, 2); // Prefab 224 maps to Good 54, only one place remains.
            SendModWireMsg(host, 91, partial.Pack());
            var partialReceipt = Result(91);
            Assert(partialReceipt.Status == (byte)OperationReceiptStatus.Applied &&
                CanonicalMissionAcceptRequest.TryReadAccepted(partialReceipt.ResultPayload, out _, out _, out _, out partialIds, out bool partialAtomic) &&
                partialAtomic && partialIds.Length == 2 && Count(Snapshot(), 54) == 0 && Count(Snapshot(), 6) == 1 &&
                Snapshot().MarketRevision == revision + 2, "native clamp spends the remaining place using surveyed good index, not prefab ID");

            // Native mail is generated independently of the warehouse goods array.
            // Good 51 is absent, as in an ordinary mission office.
            // An active Postal Expansion special mail on the same route (also prefab 221)
            // must not block accepting ordinary mail, while a second ordinary mail is refused.
            host.Database.Crews[crewId].SavedMissions.Add(new MissionEntry
            {
                MissionIndex = 4, OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 221,
                GoodCount = 1, TotalPrice = 120, DueDay = 9, PostalKind = 5,
            });
            var beforeMail = Snapshot();
            mail = Request(221, 1);
            SendModWireMsg(host, 91, mail.Pack());
            var mailReceipt = Result(91);
            Assert(mailReceipt.Status == (byte)OperationReceiptStatus.Applied &&
                CanonicalMissionAcceptRequest.TryReadAccepted(mailReceipt.ResultPayload, out _, out _, out _, out mailIds, out bool mailAtomic) &&
                mailAtomic && mailIds.Length == 1 && host.Database.Items[mailIds[0]].PrefabIndex == 221 &&
                Count(Snapshot(), 51) == 0 && Snapshot().Offices.Single().Goods.SequenceEqual(beforeMail.Offices.Single().Goods) &&
                Snapshot().MarketRevision == revision + 2,
                "surveyed native mail must be accepted alongside special mail on the same route without a positive Good 51 office amount");
            SendModWireMsg(host, 91, Request(221, 1).Pack());
            Assert(Result(91).Status == (byte)OperationReceiptStatus.Conflict &&
                host.Database.LastOperationId == operation + 3,
                "a second ordinary mail on the same route is still rejected");
            host.Database.Crews[crewId].SavedMissions.RemoveAll(m => m.MissionIndex == 4 && m.PostalKind == 5);
            SendModWireMsg(host, 91, mail.Pack());
            Assert(Result(91).Status == (byte)OperationReceiptStatus.DuplicateCached &&
                host.Database.LastOperationId == operation + 3 && Snapshot().MarketRevision == revision + 2,
                "duplicate mail retains its original receipt and office revision");
        }
        finally { host.SimulateCrashDispose(); }
        tx = new ModApiSmokeTransport();
        using (host = new WorldServerHost(dir, tx, cfg))
        {
            Assert(host.Database.Crews[crewId].SavedMissions.Count == 3 && ids.Concat(partialIds).Concat(mailIds).All(host.Database.Items.ContainsKey) &&
                Count(Snapshot(), 26) == 2 && Count(Snapshot(), 54) == 0 && Snapshot().MarketRevision == revision + 2,
                "cold WAL replay restores both cargo and the office even though the original basis was never checkpointed");
            Assert(AuthenticateModClient(host, tx, 191, actor, "A", null, out _, gameVersion: "1.0.4", coreFeatures: native) != 0,
                "actor rejoins after lost result");
            SendModWireMsg(host, 191, req.Pack());
            SendModWireMsg(host, 191, mail.Pack());
            Assert(host.Database.LastOperationId == operation + 3 && Count(Snapshot(), 26) == 2 && Count(Snapshot(), 51) == 0 &&
                host.Database.Items[mailIds[0]].PrefabIndex == 221 && Snapshot().MarketRevision == revision + 2,
                "freight and zero-stock mail retries after reconnect and cold restart cannot grant again");
            var legacy = new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), WorldEpoch = host.Database.WorldEpoch, CrewId = crewId, JournalRevision = host.Database.DomainRevision,
                DockPosition = dock, DockRotation = Quaternion.identity,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 6, GoodCount = 1, TotalPrice = 20, DueDay = 9 }
            };
            SendModWireMsg(host, 191, legacy.Pack());
            Assert(host.Database.LastOperationId == operation + 4 && Count(Snapshot(), 6) == 1,
                "V1 acceptance remains the legacy grant with separate report, not a second hidden debit");
            var s = host.SessionsByIdInternal[191];
            var ctx = new ModCompatSenderContext { SessionId = 191, NetId = s.NetId, PlayerId = actor.PlayerId,
                IsPlaying = true, IsBubbleLeader = true, BubbleId = 1 };
            Assert(host.ModCompat.HandleModMessage(new EconomyDeltaMsg { Seq = 1, Takes = new[]
            { new MissionOfficeTake { Port = 0, Good = 6, Count = 1 } } }, ctx, tx, new[] { ctx }) &&
                Count(Snapshot(), 6) == 0, "legacy report still debits the office");
        }
    }
}
