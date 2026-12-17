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
    private static void TestNativeRescueIngress(string tempRoot)
    {
        const uint noMissionDeadlineBit = 1u << 10; // develop 6361d3e9
        foreach (byte mode in new byte[] { 0, 1 })
        {
            foreach (bool rescue in new[] { false, true })
            {
                var ack = new HelloExtAckMsg { Mode = mode, WorldEpoch = 314u, ServerFlags = noMissionDeadlineBit, NativeRescueV2 = rescue };
                var w = new NetDataWriter();
                ack.Serialize(w);
                byte[] bytes = w.CopyData();
                var parsed = (HelloExtAckMsg)Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(bytes));
                Assert(parsed.ServerFlags == noMissionDeadlineBit && parsed.NativeRescueV2 == rescue &&
                    parsed.WorldEpoch == (mode == 0 ? 0u : 314u),
                    "rescue capability is independent from untimed missions and authenticated world epoch");
                if (rescue)
                {
                    var legacyReader = new NetDataReader(bytes.Take(bytes.Length - 8).ToArray());
                    var oldShape = (HelloExtAckMsg)Protocol.ReadBody(MsgType.HelloExtAck, legacyReader);
                    Assert(oldShape.ServerFlags == noMissionDeadlineBit && !oldShape.NativeRescueV2,
                        "the pre-extension reader sees the same legacy server flags without the new mode");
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
        db.Players.Add(id.PlayerId, new PlayerRecord { PlayerId = id.PlayerId, HasCompletedInitialSpawn = true,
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
                coreFeatures: HelloExtClientFeatures.NativeRescueV2, nativeRescueGame: hash, nativeRescueScene: scene);
            Assert(reject == expectedReject && wire.Sent.Any(p => p.SessionId == peer && p.Msg is HelloExtAckMsg a &&
                a.Mode == 0 && a.NativeRescueV2) &&
                (expectedReject || wire.Sent.Any(p => p.SessionId == peer && p.Msg is HelloExtAckMsg a && a.Mode == 1 && a.NativeRescueV2)),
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
            return offer.Ticket;
        }

        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, cfg, prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            Assert(Connect(host, transport, 7u, id, new string('0', 64), expectedReject: true) == 0u &&
                   Connect(host, transport, 8u, id, scene: NativeRecoveryCatalog.HotScene, expectedReject: true) == 0u,
                "old or mixed build combinations cannot join required layout");
            Assert(Connect(host, transport, actorSid, id) > 0u &&
                   Connect(host, transport, witnessSid, witness, NativeRecoveryCatalog.HotAssembly,
                       NativeRecoveryCatalog.HotGameVersion, NativeRecoveryCatalog.HotScene) > 0u,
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
        }
    }
}
