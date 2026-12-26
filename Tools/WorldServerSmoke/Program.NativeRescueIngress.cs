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
    private static void TestNativeRescueLease(string tempRoot)
    {
        const uint sid = 44u;
        var cfg = new ServerConfig { WorldId = "rescue-scoped-lease", Port = 0, RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSingleCrew };
        string world = Path.Combine(tempRoot, cfg.WorldId);
        var features = DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1;
        var db = WorldDatabase.CreateDefault(cfg.WorldId);
        db.InitializeDurableCommandWorld(features);
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(features);
            seed.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg, prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true);
        host.Tick(50);
        Assert(NativeRecoveryCatalog.TryKnown(0, out var port), "verified site for scoped recovery");
        var ship = host.Database.AddStarterVessel(101, port.RealPos + new Vector3(15, 0, 0));
        ship.WaterLevel = 0.8f;
        var key = ScopedBegin(host, cfg, wire, sid, port.RealPos, nativeRescue: true);
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        var s = host.Sessions.ById[sid];
        var actor = host.Database.Players[s.PlayerId];
        ship.OwnerCrewId = actor.CrewId;
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        host.Tick(100);
        var offer = ScopedSent(wire, sid, ScopedAuthorityOp.LeasePrepare).LastOrDefault();
        Assert(ScopedAuthorityWire.TryLease(offer, out var lease) && lease.Vessel == ship.VesselId,
            "actual scoped vessel offer for the recovery target");
        ScopedSend(host, sid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(s, ship.BoatIndex), "simulator owns the exact pre-rescue generation");

        var sample = NativeRescueWire.Sample(db.WorldEpoch, 0, 1, new PlayerStateMsg { Frame = CoordFrame.World,
            BoatIndex = ushort.MaxValue, Pos = port.RealPos, Rot = Quaternion.identity, HeadRot = Quaternion.identity });
        var serialized = new NetDataWriter();
        sample.Serialize(serialized);
        host.OnPacketReceived(sid, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, sample.Type,
            new ArraySegment<byte>(serialized.CopyData()));
        Assert(s.NativeRescue.HasPose, "accepted live actor pose");
        NativeRescueWire.ReplyBody Command(NativeRescueRequest kind, Guid id)
        {
            var req = kind == NativeRescueRequest.Prepare
                ? NativeRescueWire.Request(kind, key.WorldEpoch, id, ship.VesselId, ship.BoatIndex, ship.Generation)
                : NativeRescueWire.Request(kind, key.WorldEpoch, id);
            ScopedSend(host, sid, req, PeerExt.MarketChannel);
            var result = wire.Sent.Where(p => p.SessionId == sid && p.Channel == PeerExt.MarketChannel)
                .Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>().Last(e => e.SubType == NativeRescueWire.ReplySubtype);
            Assert(NativeRescueWire.TryReply(result, out var reply) && reply.Id == id && reply.Kind == kind,
                "same actor receives the native lease decision");
            return reply;
        }
        var prepared = Command(NativeRescueRequest.Prepare, Guid.NewGuid());
        Assert(prepared.Status == NativeRescueResult.Prepared, "prepare holds the current lease");
        var recovered = Command(NativeRescueRequest.Confirm, prepared.Ticket);
        Assert(recovered.Status == NativeRescueResult.Committed && recovered.Result.Outcome == NativeRescueOutcome.VesselAndShore &&
            recovered.Result.Generation == lease.Generation + 1 && ship.Generation == recovered.Result.Generation &&
            !host.CanPublishScopedVessel(s, ship.BoatIndex), "a committed move cannot leave the old simulator live");
        var after = ship.RealPos;
        var delayed = new BubbleCheckpointMsg
        {
            BubbleId = lease.Bubble, BubbleEpoch = lease.Epoch, Tick = Math.Max(10000L, lease.SampleTick) + 1,
            Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex,
                Generation = ship.Generation, RealPos = after + new Vector3(250f, 0f, 0f), Rot = Quaternion.identity } }
        };
        ScopedSend(host, sid, delayed, stamps: new[] { new ScopedPoseStamp(lease) });
        Assert(ship.RealPos == after && ship.WaterLevel == 0f,
            "even a packet naming the new generation cannot reuse the old scope");
    }

    private static void TestNativeRescueIngress(string tempRoot)
    {
        const uint noMissionDeadlineBit = 1u << 10; // develop 6361d3e9
        foreach (byte mode in new byte[] { 0, 1 })
        {
            foreach (bool rescue in new[] { false, true })
            foreach (ulong? mask in new ulong?[] { null, 0, (1UL << 0) | (1UL << 32) })
            {
                var ack = new HelloExtAckMsg { Mode = mode, WorldEpoch = 314u, ServerFlags = noMissionDeadlineBit,
                    PreparedMissionPortMask = mask, NativeRescueV2 = rescue };
                var w = new NetDataWriter();
                ack.Serialize(w);
                byte[] bytes = w.CopyData();
                var parsed = (HelloExtAckMsg)Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(bytes));
                ulong? expectedMask = mode == 0 ? null : mask;
                Assert(parsed != null && parsed.ServerFlags == noMissionDeadlineBit && parsed.NativeRescueV2 == rescue &&
                    parsed.WorldEpoch == (mode == 0 ? 0u : 314u) && parsed.PreparedMissionPortMask == expectedMask,
                    "rescue capability is independent from untimed missions and authenticated world epoch");
                if (rescue)
                {
                    var legacyReader = new NetDataReader(bytes.Take(bytes.Length - 8).ToArray());
                    var oldShape = (HelloExtAckMsg)Protocol.ReadBody(MsgType.HelloExtAck, legacyReader);
                    Assert(oldShape.ServerFlags == noMissionDeadlineBit && !oldShape.NativeRescueV2 &&
                        oldShape.PreparedMissionPortMask == expectedMask,
                        "the pre-extension reader sees the same mission policy and flags without the new mode");
                    for (int cut = 1; cut < 8; cut++)
                        Assert(Protocol.ReadBody(MsgType.HelloExtAck,
                            new NetDataReader(bytes.Take(bytes.Length - cut).ToArray())) == null,
                            "partial CAP1 never admits the session");
                    byte[] duplicate = bytes.Concat(new byte[] { 1, 0 }).ToArray();
                    duplicate[bytes.Length - 4] = 2; // count
                    Assert(Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(duplicate)) == null,
                        "duplicate capability is malformed");
                    if (expectedMask.HasValue)
                    {
                        byte[] swapped = bytes.Take(bytes.Length - 20).Concat(bytes.Skip(bytes.Length - 8))
                            .Concat(bytes.Skip(bytes.Length - 20).Take(12)).ToArray();
                        Assert(Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(swapped)) == null,
                            "the canonical order is epoch, per-port mask, then capability list");
                    }
                }
            }
        }
        const string worldId = "rescue-adapter";
        string world = Path.Combine(tempRoot, worldId);
        var cfg = new ServerConfig { WorldId = worldId, UseRealStarterWorld = false };
        var id = IdentityCrypto.GenerateIdentity();
        var witness = IdentityCrypto.GenerateIdentity();
        Assert(NativeRecoveryCatalog.TryKnown(0, out var port), "verified Gold Rock site");
        var incident = port.RealPos + new Vector3(15f, 0f, 0f);
        var features = DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1;
        var db = WorldDatabase.CreateDefault(worldId);
        db.InitializeDurableCommandWorld(features);
        Guid crewId = Guid.NewGuid();
        var crew = new CrewRecord { CrewId = crewId, LeaderPlayerId = id.PlayerId, UseSharedTreasury = false };
        crew.MemberPlayerIds.Add(id.PlayerId);
        db.Crews.Add(crewId, crew);
        db.Players.Add(id.PlayerId, new PlayerRecord { PlayerId = id.PlayerId, CrewId = crewId, HasCompletedInitialSpawn = true,
            SupportPos = incident, Currencies = new[] { 100, 50, 0, 0 }, Water = 10f, Food = 30f });
        db.Players.Add(witness.PlayerId, new PlayerRecord
        { PlayerId = witness.PlayerId, HasCompletedInitialSpawn = true, SupportPos = incident + new Vector3(1f, 0f, 2f) });
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(features);
            seed.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }

        AssertLayoutRefused(() => { using var forbidden = new WorldServerHost(world, new NullTransport(), cfg); });
        ulong epoch = db.WorldEpoch, flushedOperation;
        Guid crashTicket;
        const uint actorSid = 10u, witnessSid = 11u;
        uint Connect(WorldServerHost host, ModApiSmokeTransport wire, uint peer, ClientIdentity identity, string hash = NativeRecoveryCatalog.GameAssemblyDigest, string version = NativeRecoveryCatalog.CompatibleGameVersion,
            string scene = NativeRecoveryCatalog.GameSceneDigest, bool expectedReject = false)
        {
            uint netId = AuthenticateModClient(host, wire, peer, identity, "Native Sailor", Array.Empty<ModRegistrationRecord>(),
                out bool reject, gameVersion: version,
                coreFeatures: HelloExtClientFeatures.NativeRescueV2 | HelloExtClientFeatures.MissionPortPolicy, nativeRescueGame: hash, nativeRescueScene: scene);
            Assert(reject == expectedReject && wire.Sent.Any(p => p.SessionId == peer && p.Msg is HelloExtAckMsg a &&
                a.Mode == 0 && a.NativeRescueV2) &&
                (expectedReject || wire.Sent.Any(p => p.SessionId == peer && p.Msg is HelloExtAckMsg a && a.Mode == 1 && a.NativeRescueV2 && a.PreparedMissionPortMask.HasValue)),
                "both challenges advertise the dedicated capability and only exact native build combinations join");
            return netId;
        }
        static void Send(WorldServerHost host, uint peer, INetMessage msg, byte channel, DeliveryMethod method)
        {
            var w = new NetDataWriter();
            msg.Serialize(w);
            var b = new ArraySegment<byte>(w.CopyData());
            host.OnPacketReceived(peer, channel, method, msg.Type, b);
        }
        void Command(WorldServerHost host, uint peer, NativeRescueRequest kind, Guid key, ulong applied = 0)
            => Send(host, peer, NativeRescueWire.Request(kind, epoch, key, appliedOperation: applied),
                PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
        void Pose(WorldServerHost host, uint peer, uint sequence, ulong op, Vector3 pos)
            => Send(host, peer, NativeRescueWire.Sample(epoch, op, sequence, new PlayerStateMsg { Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue, Pos = pos, Rot = Quaternion.identity, HeadRot = Quaternion.identity }),
                PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
        NativeRescueWire.ReplyBody Find(ModApiSmokeTransport wire, uint peer, Guid key, NativeRescueRequest kind)
        {
            var packets = wire.Sent.Where(p => p.SessionId == peer && p.Channel == PeerExt.MarketChannel);
            foreach (var p in packets.Reverse())
                if (p.Msg is BubbleControlEnvelopeMsg env && NativeRescueWire.TryReply(env, out var result) &&
                    result.Id == key && result.Kind == kind) return result;
            throw new Exception("missing typed recovery reply: " + kind);
        }
        Guid Prepare(WorldServerHost host, ModApiSmokeTransport wire)
        {
            Guid nonce = Guid.NewGuid();
            Command(host, actorSid, NativeRescueRequest.Prepare, nonce);
            var offer = Find(wire, actorSid, nonce, NativeRescueRequest.Prepare);
            Assert(offer.Status == NativeRescueResult.Prepared, "accepted rescue has exact incident evidence");
            Command(host, actorSid, NativeRescueRequest.Prepare, nonce);
            Assert(Find(wire, actorSid, nonce, NativeRescueRequest.Prepare).Ticket == offer.Ticket,
                "same nonce reads the original terms despite throttling");
            Send(host, actorSid, NativeRescueWire.Request(NativeRescueRequest.Prepare, epoch, nonce,
                Guid.NewGuid(), 22, 1), PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            Assert(Find(wire, actorSid, nonce, NativeRescueRequest.Prepare).Status == NativeRescueResult.Refused,
                "same nonce cannot substitute a hull for a player-only request");
            return offer.Ticket;
        }

        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, cfg, prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            Assert(Connect(host, transport, 7u, id, new string('0', 64), expectedReject: true) == 0u &&
                   Connect(host, transport, 8u, id, scene: new string('f', 64), expectedReject: true) == 0u &&
                   Connect(host, transport, 9u, id, version: "1.0.2", expectedReject: true) == 0u,
                "old or mixed build combinations cannot join required layout");
            Assert(Connect(host, transport, actorSid, id) > 0u &&
                   Connect(host, transport, witnessSid, witness) > 0u,
                "test lane is available only through admitted, ready sessions");
            var player = host.Database.Players[id.PlayerId];
            var session = host.Sessions.ById[actorSid];
            session.LastCharStateLogicMs = -10000L;
            Send(host, actorSid, NativeRescueWire.Sample(epoch, 0, 1, new PlayerCharacterStateMsg
            { LastVisitedPort = 15, Food = 30f, Water = 10f }), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            Assert(player.LastVisitedPort == -1, "an independently unwitnessed last-visit hint never becomes a recovery destination");
            Guid noPose = Guid.NewGuid();
            Command(host, actorSid, NativeRescueRequest.Prepare, noPose);
            Assert(Find(transport, actorSid, noPose, NativeRescueRequest.Prepare).Status == NativeRescueResult.Refused,
                "no fresh canonical pose means no durable ticket");
            session.NativeRescue.NextPrepareMs = 0;
            Pose(host, actorSid, 1u, 0, incident);
            Assert(session.HasPlayerPoseSequence && session.LastPlayerPoseSequence == 1u,
                "The decoded pose takes its sequence from the accepted rescue envelope");
            Pose(host, actorSid, 2u, 0, incident);
            Assert(player.LastVisitedPort == 0, "observed native shore vicinity gives a server-owned port witness");

            Guid ticket = Prepare(host, transport);
            // Real ordinary wallet delta queued before Confirm on the same Market lane.
            Send(host, actorSid, new WalletDeltaMsg { Seq = 1u, Delta = new[] { 20, 0, 0, 0 } },
                PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            Command(host, actorSid, NativeRescueRequest.Confirm, ticket);
            var receipt = Find(transport, actorSid, ticket, NativeRescueRequest.Confirm);
            Assert(receipt.Status == NativeRescueResult.Committed && receipt.CanProject && receipt.Result.Port == 0 &&
                receipt.Result.Debits[0] == 6 && player.Currencies[0] == 114 && player.Water == 100f &&
                player.SupportPos == port.RealPos && receipt.Wallet != null &&
                receipt.Wallet.Currency[0] == 114 && receipt.Wallet.AckSeq == 1u,
                "the admitted shore, centering, needs and market-ordered canonical wallet change once");
            Command(host, actorSid, NativeRescueRequest.Confirm, ticket);
            var duplicate = Find(transport, actorSid, ticket, NativeRescueRequest.Confirm);
            Assert(duplicate.Operation == receipt.Operation && duplicate.CanProject && player.Currencies[0] == 114 &&
                host.Database.LastOperationId == receipt.Operation, "a lost confirmation reads the same result and never charges twice");
            var terminal = new PlayerCharacterStateMsg { RecoveryEpoch = epoch, RecoverySession = actorSid,
                RecoveryOperation = receipt.Operation, RecoverySequence = 4, Water = 85f, ReputationGeneration = 17 };
            byte[] final = CharacterDepartureWire.Write(terminal);
            for (int length = 0; length < final.Length; length++)
                Assert(!CharacterDepartureWire.TryRead(new NetDataReader(final.Take(length).ToArray()), out _),
                    "a partial stamped departure must not downgrade");
            Assert(CharacterDepartureWire.TryRead(new NetDataReader(final), out var restored) &&
                restored.ReputationGeneration == 0 && restored.Water == 85f &&
                !host.ApplyFinalCharacterState(session, restored, departing: false),
                "a terminal sample cannot overwrite the unprojected recovery on disconnect or embedded save");
            long relaysBefore = transport.Sent.Count(p => p.SessionId == witnessSid && p.Msg is PlayerStateMsg);
            Pose(host, actorSid, 3u, 0, incident);
            Send(host, actorSid, new PlayerStateMsg { Frame = CoordFrame.World, Pos = incident, Rot = Quaternion.identity },
                PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
            Send(host, actorSid, NativeRescueWire.Sample(epoch, 0, 2, new PlayerCharacterStateMsg { Water = 1f }),
                PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            Send(host, actorSid, NativeRescueWire.Sample(epoch, receipt.Operation, 3, new PlayerCharacterStateMsg { Water = 2f }),
                PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            Send(host, actorSid, new WalletDeltaMsg { Seq = 2u, Delta = new[] { 999, 0, 0, 0 } },
                PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            Assert(player.SupportPos == port.RealPos && player.Water == 100f && player.Currencies[0] == 114 &&
                transport.Sent.Count(p => p.SessionId == witnessSid && p.Msg is PlayerStateMsg) == relaysBefore,
                "pre-recovery and unprojected frames cannot overwrite or relay post-recovery state");
            Pose(host, actorSid, 4u, receipt.Operation, port.RealPos + new Vector3(100f, 0f, 0f));
            Assert(session.NativeRescue.WaitingForShore, "a cursor alone cannot confirm a wrong shore pose");
            Pose(host, actorSid, 5u, receipt.Operation, port.RealPos + new Vector3(1f, 0f, 0f));
            Command(host, actorSid, NativeRescueRequest.Applied, ticket, receipt.Operation);
            Assert(!session.NativeRescue.WaitingForShore && !session.NativeRescue.HoldingWallet,
                "verified post-recovery pose opens needs; ordered applied ticket opens wallet");
            restored.RecoverySession++;
            Assert(!host.ApplyFinalCharacterState(session, restored, departing: false),
                "the prior session cannot stamp a character after rejoin");
            restored.RecoverySession = actorSid;
            restored.RecoveryOperation = 0;
            Assert(!host.ApplyFinalCharacterState(session, restored, departing: false) &&
                !host.ApplyFinalCharacterState(session, new PlayerCharacterStateMsg { Water = 4f }, departing: false),
                "unstamped and pre-rescue data are stale even after both fences open");
            restored.RecoveryOperation = receipt.Operation;
            Assert(host.ApplyFinalCharacterState(session, restored, departing: false) && player.Water == 85f &&
                !host.ApplyFinalCharacterState(session, restored, departing: false),
                "the correct terminal sample applies once, even inside the normal throttle window");
            Command(host, actorSid, NativeRescueRequest.Status, ticket);
            var historical = Find(transport, actorSid, ticket, NativeRescueRequest.Status);
            Assert(historical.Operation == receipt.Operation && !historical.CanProject && player.Currencies[0] == 114,
                "old positive status does not project over a newer live position");
            Command(host, witnessSid, NativeRescueRequest.Status, ticket);
            Assert(Find(transport, witnessSid, ticket, NativeRescueRequest.Status).Status == NativeRescueResult.Unknown,
                "receipt remains private to the authenticated actor");

            session.NativeRescue.NextPrepareMs = 0;
            crashTicket = Prepare(host, transport);
            flushedOperation = host.Database.LastOperationId + 1;
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination after durable rescue flush");
            Command(host, actorSid, NativeRescueRequest.Confirm, crashTicket);
            Assert(Find(transport, actorSid, crashTicket, NativeRescueRequest.Confirm).Status == NativeRescueResult.Uncertain &&
                player.Currencies[0] == 114, "uncertain durability never produces a positive reply or live deduction");
            host.SimulateCrashDispose();
        }
        Guid movedTicket, movedVessel, linkedVessel;
        ulong movedOperation;
        uint movedGeneration;
        int finalBalance;
        var reconnectWire = new ModApiSmokeTransport();
        using (var reopened = new WorldServerHost(world, reconnectWire, cfg, prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            Assert(Connect(reopened, reconnectWire, 23u, id) > 0u, "same actor can rejoin with a different connection");
            Command(reopened, 23u, NativeRescueRequest.Status, crashTicket);
            var status = Find(reconnectWire, 23u, crashTicket, NativeRescueRequest.Status);
            Assert(status.Status == NativeRescueResult.Committed && status.Operation == flushedOperation &&
                !status.CanProject && reopened.Database.Players[id.PlayerId].Currencies[0] == 108 &&
                reopened.Sessions.ById[23u].NativeRescue.AppliedOperation == 0,
                "bootstrap contains crash-replayed state; read-only status never resets that avatar or its new cursor");
            Command(reopened, 23u, NativeRescueRequest.Confirm, crashTicket);
            Assert(Find(reconnectWire, 23u, crashTicket, NativeRescueRequest.Confirm).Operation == flushedOperation,
                "a duplicate Confirm after restart receives the same operation as status");

            const uint sailor = 23, passenger = 24;
            Assert(Connect(reopened, reconnectWire, passenger, witness) > 0u, "second sailor rejoined");
            var actor = reopened.Database.Players[id.PlayerId];
            var live = reopened.Sessions.ById[sailor];
            var other = reopened.Sessions.ById[passenger];
            var target = reopened.Database.AddStarterVessel(101, port.RealPos + new Vector3(12, 0, 0));
            target.OwnerCrewId = actor.CrewId;
            target.WaterLevel = 0.9f;
            var linked = reopened.Database.AddStarterVessel(102, port.RealPos + new Vector3(13, 0, 0));
            linked.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = target.BoatIndex });
            linked.Moorings.Add(new MooringLinkDto { MooringIndex = 1, TargetDockId = 42, IsActive = true });
            movedVessel = target.VesselId;
            linkedVessel = linked.VesselId;
            uint generation = target.Generation;
            Pose(reopened, sailor, 1u, 0, port.RealPos);

            Guid PrepareHull()
            {
                live.NativeRescue.NextPrepareMs = 0;
                var nonce = Guid.NewGuid();
                Send(reopened, sailor, NativeRescueWire.Request(NativeRescueRequest.Prepare, epoch, nonce,
                    target.VesselId, target.BoatIndex, target.Generation), PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
                var ack = Find(reconnectWire, sailor, nonce, NativeRescueRequest.Prepare);
                Assert(ack.Status == NativeRescueResult.Prepared,
                    $"owned nearby hull with current generation prepares: crew={actor.CrewId}, pose={live.NativeRescue.HasPose}, " +
                    $"holding={live.NativeRescue.HoldingWallet}, waiting={live.NativeRescue.WaitingForShore}, aboard={live.AboardBoatIndex}, " +
                    $"target={target.BoatIndex} gen={target.Generation} sim={target.SimState} bubble={target.AssignedBubbleId}");
                return ack.Ticket;
            }

            ulong before = reopened.Database.LastOperationId;
            Guid changed = PrepareHull();
            target.Generation++;
            Command(reopened, sailor, NativeRescueRequest.Confirm, changed);
            Assert(Find(reconnectWire, sailor, changed, NativeRescueRequest.Confirm).Status == NativeRescueResult.Refused &&
                reopened.Database.LastOperationId == before && target.WaterLevel == 0.9f && actor.Currencies[0] == 108,
                "replacement of the accepted hull before append prevents move and fee");
            target.Generation = generation;
            other.AboardBoatIndex = target.BoatIndex;
            Guid occupied = PrepareHull();
            Command(reopened, sailor, NativeRescueRequest.Confirm, occupied);
            var landed = Find(reconnectWire, sailor, occupied, NativeRescueRequest.Confirm);
            Assert(landed.Status == NativeRescueResult.Committed && landed.Result.Outcome == NativeRescueOutcome.ShoreOnlyOccupied &&
                target.Generation == generation && target.WaterLevel == 0.9f && linked.Moorings.Count == 2,
                "occupied native rescue strands neither the other sailor nor the moored hull");
            other.AboardBoatIndex = 0;
            Command(reopened, sailor, NativeRescueRequest.Applied, occupied, landed.Operation);
            Pose(reopened, sailor, 2u, landed.Operation, port.RealPos);
            // Simulate the same verified incident at a parked, unassigned hull.
            // Active unscoped simulators are not permitted to move it.
            foreach (var bubble in reopened.Clusterer.CurrentBubbles.Values)
                bubble.SimulatedBoatIndices.Remove(target.BoatIndex);
            target.AssignedBubbleId = 0;
            target.SimState = VesselSimState.Parked;
            reopened.WriteEmbeddedCheckpoint();
            movedTicket = PrepareHull();
            Command(reopened, sailor, NativeRescueRequest.Confirm, movedTicket);
            var moved = Find(reconnectWire, sailor, movedTicket, NativeRescueRequest.Confirm);
            Assert(moved.Status == NativeRescueResult.Committed && moved.Result.Outcome == NativeRescueOutcome.VesselAndShore &&
                moved.Result.Vessel == movedVessel && moved.Result.Boat == target.BoatIndex && moved.Result.Generation == generation + 1 &&
                target.Generation == generation + 1 && target.WaterLevel == 0f && linked.Moorings.Count == 1 &&
                linked.Moorings[0].TargetDockId == 42 && actor.Currencies[0] == 98,
                "an unoccupied parked vessel, only the affected lines, and the sailor move in one paid operation");
            movedOperation = moved.Operation;
            movedGeneration = target.Generation;
            finalBalance = actor.Currencies[0];
            reopened.SimulateCrashDispose(); // lost reply; no client projection or checkpoint after commit
        }
        Guid unconfirmedNonce = Guid.NewGuid(), unconfirmed = Guid.Empty;
        var finalWire = new ModApiSmokeTransport();
        using (var after = new WorldServerHost(world, finalWire, cfg, prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            Assert(Connect(after, finalWire, 35, id) > 0u, "same player after lost vessel reply");
            Command(after, 35, NativeRescueRequest.Confirm, movedTicket);
            var recovered = Find(finalWire, 35, movedTicket, NativeRescueRequest.Confirm);
            Assert(!recovered.CanProject && recovered.Operation == movedOperation &&
                after.Database.Vessels[movedVessel].Generation == movedGeneration &&
                after.Database.Vessels[linkedVessel].Moorings.Single().TargetDockId == 42 &&
                after.Database.Players[id.PlayerId].Currencies[0] == finalBalance,
                "a lost vessel receipt followed by restart cannot move or charge again");
            Pose(after, 35, 1, 0, port.RealPos);
            Command(after, 35, NativeRescueRequest.Prepare, unconfirmedNonce);
            unconfirmed = Find(finalWire, 35, unconfirmedNonce, NativeRescueRequest.Prepare).Ticket;
            Assert(unconfirmed != Guid.Empty, "a new rescue can be prepared after bootstrap");
            after.SimulateCrashDispose(); // no Confirm and no append
        }

        // Exercise the real LiteNetLib final datagram on the negotiated channel.
        // No game process, active profile or external interface is involved.
        cfg.Port = 0;
        using (var wire = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(wire.Start("127.0.0.1", 0, 4), "native recovery loopback transport");
            using var host = new WorldServerHost(world, wire, cfg, prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true);
            using var client = new TestUdpClient(id) { AutoCompleteChallenge = false };
            client.Connect(wire.BoundPort, worldId, "Native Sailor");
            void Pump(Func<bool> done) => PumpUntilAll(done, 5000, host, client);
            Pump(() => client.Peer?.ConnectionState == ConnectionState.Connected);
            client.SendHello(worldId, "Native Sailor", host.Checkpoints.TemplateSha256);
            Pump(() => client.ReceivedAll.OfType<HelloExtAckMsg>().Any(m => m.Mode == 0));
            var challenge = client.ReceivedAll.OfType<HelloExtAckMsg>().Single(m => m.Mode == 0);
            Assert(challenge.NativeRescueV2, "loopback challenge requires the qualified adapter");
            var proof = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, worldId, id.PublicKey, challenge.ChallengeOrAck);
            client.Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = worldId, PlayerName = "Native Sailor",
                GameBuild = NativeRecoveryCatalog.CompatibleGameVersion, AuthSignature = IdentityCrypto.Sign(id.PrivateKey, proof),
                IdentityPubKey = id.PublicKey, CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                CoreFeatures = HelloExtClientFeatures.NativeRescueV2 | HelloExtClientFeatures.MissionPortPolicy,
                NativeRescueGameAssembly = NativeRecoveryCatalog.GameAssemblyDigest, NativeRescueSceneDigest = NativeRecoveryCatalog.GameSceneDigest,
            });
            Pump(() => client.BootstrapEnds == 1);
            var ack = client.ReceivedAll.OfType<HelloExtAckMsg>().Single(m => m.Mode == 1);
            Assert(ack.NativeRescueV2 && ack.PreparedMissionPortMask.HasValue && ack.WorldEpoch == epoch &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.CharacterOnDisconnect) != 0,
                "combined MFP1 and CAP1 negotiated over UDP");
            client.Send(new ClientBootstrapReadyMsg { SessionId = ack.SessionId, AppliedBaselineTick = client.BaselineTick, SceneLoadOk = true });
            Pump(() => client.SpawnGrants == 1 && client.CatchUpBarriers == 3);
            client.Send(new CatchUpAckMsg { SubscriptionId = client.SubscriptionId, LastSeq = client.MaxBarrierSeq });
            Pump(() => host.PlayingCount == 1);

            void Control(NativeRescueRequest kind, Guid key, ulong op = 0)
            {
                var packet = NativeRescueWire.Request(kind, epoch, key, appliedOperation: op);
                client.Peer.Send(Protocol.Write(packet), PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            }
            NativeRescueWire.ReplyBody ReadReply(NativeRescueRequest kind, Guid key)
            {
                NativeRescueWire.ReplyBody found = null;
                Pump(() => client.ReceivedChannelMessages.Any(p => p.Channel == PeerExt.MarketChannel &&
                    p.Msg is BubbleControlEnvelopeMsg e && NativeRescueWire.TryReply(e, out found) &&
                    found.Kind == kind && found.Id == key));
                return found;
            }
            var sailor = host.Database.Players[id.PlayerId];
            var cursor = host.Sessions.ById[(uint)ack.SessionId].NativeRescue;
            Control(NativeRescueRequest.Confirm, unconfirmed);
            Assert(ReadReply(NativeRescueRequest.Confirm, unconfirmed).Status == NativeRescueResult.Unknown &&
                sailor.Currencies[0] == finalBalance, "a lost prepare is not a usable ticket after restart");

            void LivePose(uint seq, ulong op) =>
                client.Send(NativeRescueWire.Sample(epoch, op, seq, new PlayerStateMsg { Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue, Pos = port.RealPos, Rot = Quaternion.identity, HeadRot = Quaternion.identity }),
                    DeliveryMethod.Unreliable);
            LivePose(1, 0);
            Pump(() => cursor.HasPose);
            Guid nonce = Guid.NewGuid();
            Control(NativeRescueRequest.Prepare, nonce);
            Guid ticket = ReadReply(NativeRescueRequest.Prepare, nonce).Ticket;
            Assert(ticket != Guid.Empty, "UDP recovery got an actor-bound ticket");
            Control(NativeRescueRequest.Confirm, ticket);
            var committed = ReadReply(NativeRescueRequest.Confirm, ticket);
            Assert(committed.CanProject && committed.Result.Outcome == NativeRescueOutcome.ShoreOnly &&
                sailor.Currencies[0] == finalBalance - 5, "UDP player-only recovery committed exactly once");
            finalBalance = sailor.Currencies[0];
            Control(NativeRescueRequest.Applied, ticket, committed.Operation);
            LivePose(2, committed.Operation);
            Pump(() => !cursor.WaitingForShore && !cursor.HoldingWallet);
            client.Peer.Disconnect(CharacterDepartureWire.Write(new PlayerCharacterStateMsg
            {
                RecoveryEpoch = epoch, RecoverySession = ack.SessionId, RecoveryOperation = committed.Operation,
                RecoverySequence = 1, Food = 74f, Water = 88f, LastVisitedPort = 14,
                Reputation = Enumerable.Repeat(700, PlayerCharacterStateMsg.ReputationSlotCount).ToArray(),
            }));
            client.Net.Stop(sendDisconnectMessages: false);
            Pump(() => host.PlayingCount == 0);
            Assert(sailor.Food == 74f && sailor.Water == 88f && sailor.LastVisitedPort == 0 &&
                !sailor.Reputation.Any(value => value == 700), "terminal needs accepted without reputation or destination override");
            host.DrainAndSave();
        }
        using var last = new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true);
        var persisted = last.Database.Players[id.PlayerId];
        Assert(persisted.Currencies[0] == finalBalance && persisted.Food == 74f && persisted.Water == 88f,
            "a clean terminal departure and last recovery survive the checkpoint");
    }
}
