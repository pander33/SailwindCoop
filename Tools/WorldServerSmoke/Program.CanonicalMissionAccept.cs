using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static int RunCanonicalMissionBoardOnly()
    {
        string root = Path.Combine(Path.GetTempPath(), "sailwind-mission-board-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Test("Canonical mission office debit survives lost result, retry and cold restart", () => TestCanonicalMissionOfficeAtomic(root));
            Test("Canonical Dedicated mission commit and passive lost-result board rejoin", () => TestCanonicalMissionAccept(root));
            Test("Mission board retries use the original request after timeout and accept late receipts", TestMissionBoardRetries);
            Test("Legacy mission advertisements never migrate to another item, crew or mission", TestLegacyMissionAdvertisement);
            Console.WriteLine("Canonical mission board: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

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
        var board = new CanonicalMissionAccepts<object>();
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

            var previous = new MissionEntry { OriginPort = 0, DestinationPort = 31, GoodPrefabIndex = 1,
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
            var started = board.StartOrRetry(first, new object(), crew.SavedMissions.ToArray(), 1f);
            var firstPoll = board.Tick(1f, out var firstSend);
            Assert(started == CanonicalMissionAccepts<object>.Start.Ready &&
                firstPoll == CanonicalMissionAccepts<object>.Poll.Send && ReferenceEquals(firstSend, first), "client sends the ordinary request");
            // Observe the response below only as server-side test evidence, never apply it to the client board.
            SendModWireMsg(host, actorSessionId, firstSend.Pack());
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
            int itemCount = host.Database.Items.Count;
            const uint reconnect = 191;
            var id = actorId == a.PlayerId ? a : b;
            board.Clear(); // New client scope after the private response was lost.
            Assert(AuthenticateModClient(host, tx, reconnect, id, "Returning", null, out bool rejected,
                    gameVersion: "1.0.4", coreFeatures: native | HelloExtClientFeatures.CanonicalMissionAcceptV1) != 0 &&
                !rejected && host.SessionsByIdInternal[reconnect].Stage == PeerJoinStage.Playing, "ordinary authenticated rejoin reaches Playing");
            var snapshot = tx.Sent.Where(x => x.SessionId == reconnect).Select(x => x.Msg).OfType<CrewMissionStateMsg>().Last();
            Assert(snapshot.CrewId == crewId && snapshot.FreightIds?.Length == CrewMissionStateMsg.MaxMissions &&
                snapshot.FreightIds[1] == firstFreight && snapshot.FreightIds[2] == secondFreight &&
                snapshot.FreightCargoItemIds[1].OrderBy(x => x).SequenceEqual(firstIds.OrderBy(x => x)) &&
                !tx.Sent.Any(x => x.SessionId == reconnect && x.Msg is WorldAdminEnvelopeMsg m &&
                    m.SubType == (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1),
                "the ordinary join sends exact crew facts, not a private accept receipt");

            var redrawn = new List<byte>();
            bool nativeMirrorReady = false, boardOpenAtPort = false;
            static void NoPersonalReceipt(CanonicalMissionAccepts<object>.Attempt attempt, bool active) =>
                throw new Exception("A crew journal cannot stand in for the actor's private receipt");
            bool Redraw(MissionEntry row, Func<bool> stillCurrent)
            {
                if (!stillCurrent() || !boardOpenAtPort || row.MissionIndex == 1 && !nativeMirrorReady) return false;
                Assert(row.OriginPort == first.Offer.OriginPort && row.GoodCount > row.DeliveredGoods,
                    "only active accepted port rows are redrawn");
                redrawn.Add(row.MissionIndex);
                return true;
            }
            void Observe(uint revision, MissionEntry[] rows, Guid[] generations) =>
                board.ObserveJournal(revision, rows, generations, NoPersonalReceipt, Redraw);

            Observe(snapshot.Revision, snapshot.Missions, null);
            var duplicate = (Guid[])snapshot.FreightIds.Clone();
            duplicate[2] = duplicate[1];
            Observe(snapshot.Revision, snapshot.Missions, duplicate);
            Observe(snapshot.Revision, snapshot.Missions.Concat(new[] { snapshot.Missions[1] }).ToArray(), snapshot.FreightIds);
            Assert(redrawn.Count == 0, "missing or ambiguous exact evidence does not redraw the board");

            Observe(snapshot.Revision, snapshot.Missions, snapshot.FreightIds);
            Assert(redrawn.Count == 0, "a closed or different board cannot consume the observed generations");
            int nestedDraws = 0;
            board.ObserveJournal(snapshot.Revision, snapshot.Missions, snapshot.FreightIds, NoPersonalReceipt,
                (row, oldView) =>
                {
                    Assert(oldView(), "redraw begins on the exact accepted journal");
                    board.Clear(); // Menu/route can change synchronously during native UI callbacks.
                    board.ObserveJournal(snapshot.Revision, snapshot.Missions, snapshot.FreightIds, NoPersonalReceipt,
                        (next, newView) => { nestedDraws++; return true; });
                    Assert(!oldView(), "obsolete redraw cannot continue on the replaced journal");
                    return true; // Even a misleading success can't consume the new view's generation.
                });
            Assert(nestedDraws == 0, "replacement does not recursively redraw controls from inside a prior native callback");
            boardOpenAtPort = true;
            Observe(snapshot.Revision, snapshot.Missions, snapshot.FreightIds);
            Assert(redrawn.OrderBy(x => x).SequenceEqual(new byte[] { 2, 3 }),
                "other verified crew rows redraw without treating a missing native mirror or an unbound mission as accepted locally");
            nativeMirrorReady = true;
            Observe(unchecked(snapshot.Revision - 1), snapshot.Missions, snapshot.FreightIds);
            Assert(redrawn.Count == 2, "stale revision is still ignored even when the native row is now present");
            Observe(snapshot.Revision, snapshot.Missions, snapshot.FreightIds);
            Observe(snapshot.Revision, snapshot.Missions, snapshot.FreightIds);
            Assert(redrawn.OrderBy(x => x).SequenceEqual(new byte[] { 1, 2, 3 }) && !board.HasOpen && !board.HasActive &&
                board.FindPending(first.RequestId) == null && board.Tick(10f, out _) == CanonicalMissionAccepts<object>.Poll.None &&
                board.StartOrRetry(first, new object(), snapshot.Missions, 11f) == CanonicalMissionAccepts<object>.Start.InJournal &&
                host.Database.LastOperationId == op && host.Database.Items.Count == itemCount,
                "same-port board catches up once per exact generation; no receipt or input is manufactured and no cargo is repeated");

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
