using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCanonicalMissionAccept(string root)
    {
        const HelloExtClientFeatures native = HelloExtClientFeatures.MissionPortPolicy |
            HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo;
        var cfg = new ServerConfig { WorldId = "canonical-dedicated-accept", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false, ReceiptRetentionHours = 1 };
        string dir = Path.Combine(root, cfg.WorldId);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "native origin port");
        Vector3 dock = new Vector3(port.X, 2f, port.Z);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var legacy = IdentityCrypto.GenerateIdentity();
        Guid crewId = Guid.Empty, actorId = Guid.Empty, firstFreight = Guid.Empty, secondFreight = Guid.Empty;
        uint[] firstIds = Array.Empty<uint>(), secondIds = Array.Empty<uint>();
        uint actorSessionId = 0;
        CanonicalMissionAcceptRequest first = null, second = null;
        long originalNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        ModApiSmokeTransport tx = new ModApiSmokeTransport();
        WorldServerHost host = new WorldServerHost(dir, tx, cfg);
        try
        {
            void Prepare(uint sid, Guid id, string name, Func<uint> auth)
            {
                var player = host.Database.GetOrCreatePlayer(id, name, "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = dock;
                uint net = auth();
                Assert(net != 0, "test player authenticated");
                SendModWireMsg(host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                    Pos = dock, Rot = Quaternion.identity });
            }
            Prepare(91, a.PlayerId, "A", () => AuthenticateModClient(host, tx, 91, a, "A", null, out _,
                gameVersion: "1.0.4", coreFeatures: native | HelloExtClientFeatures.CanonicalMissionAcceptV1));
            Prepare(92, b.PlayerId, "B", () => AuthenticateModClient(host, tx, 92, b, "B", null, out _,
                gameVersion: "1.0.4", coreFeatures: native | HelloExtClientFeatures.CanonicalMissionAcceptV1));
            Prepare(93, legacy.PlayerId, "Legacy", () => AuthenticateModClient(host, tx, 93, legacy, "Legacy", null, out _,
                gameVersion: "1.0.3", coreFeatures: native));
            host.Tick(host.ClockMs + 4000L);
            var active = new[] { host.SessionsByIdInternal[91], host.SessionsByIdInternal[92] };
            var actor = active.First(s => !s.Routing.IsBubbleLeader);
            actorSessionId = actor.SessionId;
            actorId = actor.PlayerId;
            crewId = host.Database.Players[actorId].CrewId;
            var crew = host.Database.Crews[crewId];
            Assert(actor.Routing.BubbleId != 0 && active.All(s => s.SupportsCanonicalMissionAcceptV1) &&
                !host.SessionsByIdInternal[93].SupportsCanonicalMissionAcceptV1,
                "only negotiated clients may accept, and a follower needs no simulation authority");
            Assert(tx.Sent.Any(s => s.SessionId == actorSessionId && s.Msg is HelloExtAckMsg ack &&
                ack.Mode == 1 && ack.CanonicalMissionAcceptV1), "server's authenticated capability");
            Assert(!tx.Sent.Any(s => s.SessionId == 93 && s.Msg is HelloExtAckMsg ack && ack.CanonicalMissionAcceptV1),
                "legacy clients keep the old acknowledgement shape");

            var previous = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 26,
                GoodCount = 1, DueDay = 7 };
            crew.SavedMissions.Add(previous); // Slot 0 already belongs to an unrelated earlier mission.
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            first = new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), CrewId = crewId, WorldEpoch = host.Database.WorldEpoch,
                JournalRevision = host.Database.DomainRevision, DockPosition = dock,
                DockRotation = Quaternion.identity,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 26,
                    GoodCount = 8, TotalPrice = 80, DueDay = 9 },
            };
            ulong op0 = host.Database.LastOperationId;
            SendModWireMsg(host, 93, first.Pack());
            Assert(host.Database.LastOperationId == op0, "old client cannot mint a canonical mission");
            SendModWireMsg(host, actorSessionId, first.Pack());
            OperationReceiptMsg Applied(out byte s, out Guid generation, out uint[] ids)
            {
                var envelope = tx.Sent.Where(x => x.SessionId == actorSessionId).Select(x => x.Msg)
                    .OfType<WorldAdminEnvelopeMsg>().Last(x => x.SubType == (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1);
                Assert(CanonicalMissionAcceptRequest.TryReadReceipt(envelope, out var receipt), "typed receipt is readable");
                Assert(CanonicalMissionAcceptRequest.TryReadAccepted(receipt.ResultPayload, out var owner,
                    out generation, out s, out ids) && owner == crewId, "receipt binds the actual crew");
                return receipt;
            }
            var accepted = Applied(out byte slot, out firstFreight, out firstIds);
            Assert(slot == 1 && firstIds.Length == 8 && accepted.Status == (byte)OperationReceiptStatus.Applied &&
                host.Database.LastOperationId == op0 + 1 && crew.SavedMissions[0].Equals(previous),
                "one WAL operation applies the whole batch and ignores occupied slot 0");
            Assert(firstIds.All(id => host.Database.Items[id].OwnerPlayerId == actorId &&
                host.Database.Items[id].MissionIndex == 1 && host.Database.Items[id].Amount == 0f &&
                host.Database.Items[id].Health == 0f &&
                host.Economy.CanDeliverCargo(host.Database.Players[actorId], host.Database.Items[id], 26, 31)),
                "all items are personal to the requesting follower and bound to the exact server mission");
            Assert((host.Database.Items[firstIds[7]].LocalPos - (dock + new Vector3(0f, 1f, 0f))).sqrMagnitude < 0.0001f,
                "server matches the native position after the seventh crate");
            Assert(tx.Sent.Select(x => x.Msg).OfType<SpawnObjectMsg>()
                .Where(x => firstIds.Contains((uint)x.InstanceId)).All(x => x.Amount == 0f && x.Health == 0f),
                "ordinary single-piece cargo sends its native scalar state to the actual recipient");
            int published = tx.Sent.Count(x => x.Msg is SpawnObjectMsg spawn && firstIds.Contains((uint)spawn.InstanceId));
            Assert(published > 0, "commit projects server-owned item spawns to nearby clients");
            SendModWireMsg(host, actorSessionId, first.Pack());
            var duplicate = Applied(out slot, out Guid duplicateFreight, out var duplicateIds);
            Assert(slot == 1 && duplicateFreight == firstFreight && duplicateIds.SequenceEqual(firstIds) &&
                duplicate.OperationId == accepted.OperationId && duplicate.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                tx.Sent.Count(x => x.Msg is SpawnObjectMsg spawn && firstIds.Contains((uint)spawn.InstanceId)) == published,
                "receipt retry never respawns the committed cargo");

            second = new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), CrewId = crewId, WorldEpoch = first.WorldEpoch,
                JournalRevision = host.Database.DomainRevision, DockPosition = dock, DockRotation = Quaternion.identity,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 6,
                    GoodCount = 4, TotalPrice = 40, DueDay = 10 },
            };
            SendModWireMsg(host, actorSessionId, second.Pack());
            var secondReceipt = Applied(out slot, out secondFreight, out secondIds);
            Assert(slot == 2 && secondFreight != firstFreight && secondIds.Length == 4 &&
                !secondIds.Intersect(firstIds).Any() && secondReceipt.OperationId == op0 + 2 &&
                secondIds.All(i => host.Database.Items[i].Amount == 16f && host.Database.Items[i].Health == 0f),
                "a fresh accept in slot 2 gets a distinct exact generation and batch");
            Assert(!host.Economy.CanDeliverCargo(host.Database.Players[actorId], host.Database.Items[firstIds[0]], 6, 31),
                "a different product cannot satisfy the second mission");
            var barrel = new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), CrewId = crewId, WorldEpoch = first.WorldEpoch,
                JournalRevision = host.Database.DomainRevision, DockPosition = dock, DockRotation = Quaternion.identity,
                Offer = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 11,
                    GoodCount = 1, TotalPrice = 80, InsuranceLevel = .5f, Distance = 45f, DueDay = 10 },
            };
            SendModWireMsg(host, actorSessionId, barrel.Pack());
            var barrelReceipt = Applied(out slot, out _, out var barrelIds);
            var barrelRow = host.Database.Items[barrelIds.Single()];
            Assert(barrelReceipt.Status == (byte)OperationReceiptStatus.Applied && slot == 3 &&
                barrelRow.Amount == 2f && barrelRow.Health == 60f &&
                tx.Sent.Select(x => x.Msg).OfType<SpawnObjectMsg>().Any(s =>
                    s.InstanceId == (int)barrelRow.ItemId && s.Amount == 2f && s.Health == 60f),
                "server accepts a full native rum barrel, publishes the correct liquid and volume");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        using (host = new WorldServerHost(dir, tx, cfg))
        {
            var crew = host.Database.Crews[crewId];
            Assert(crew.SavedMissions.Count == 4 && host.Economy.FreightId(crewId, 1) == firstFreight &&
                host.Economy.FreightId(crewId, 2) == secondFreight &&
                firstIds.Concat(secondIds).All(id => host.Database.Items[id].OwnerPlayerId == actorId) &&
                firstIds.All(id => host.Database.Items[id].Amount == 0f) &&
                secondIds.All(id => host.Database.Items[id].Amount == 16f) &&
                host.Database.Items.Values.Any(i => i.PrefabIndex == 11 && i.Amount == 2f && i.Health == 60f),
                "crash replays the complete batches, exact identities and the pre-existing mission");
            ulong op = host.Database.LastOperationId;
            var savedDuplicate = host.Economy.AcceptCanonicalMission(actorId, first, originalNow + 1000, out var noNew,
                routeAvailable: false);
            Assert(savedDuplicate.Status == (byte)OperationReceiptStatus.DuplicateCached && noNew.Length == 0,
                "WAL replay restores the original receipt even if the route is now unavailable");
            var expiredDuplicate = host.Economy.AcceptCanonicalMission(actorId, first,
                originalNow + 2 * 3600000, out noNew);
            Assert(expiredDuplicate.Status == (byte)OperationReceiptStatus.Conflict && noNew.Length == 0 &&
                host.Database.LastOperationId == op && crew.SavedMissions.Count == 4,
                "old accept remains fenced even after receipt retention expires");

            // A different operation's stored result must never be labelled a mission confirmation.
            var occupied = new CanonicalMissionAcceptRequest { RequestId = Guid.NewGuid(), CrewId = crewId,
                WorldEpoch = first.WorldEpoch };
            host.Receipts.Add(new OperationReceiptRecord { PlayerId = actorId, ClientRequestGuid = occupied.RequestId,
                OpKind = (ushort)WalOpKind.WalletTransfer, ResultPayload = savedDuplicate.ResultPayload,
                UtcMs = originalNow });
            Assert(host.Economy.AcceptCanonicalMission(actorId, occupied, originalNow, out noNew).Status ==
                (byte)OperationReceiptStatus.Conflict && noNew.Length == 0 && host.Database.LastOperationId == op,
                "same request key of a different stored operation cannot reach the mission receipt path");

        }
    }
}
