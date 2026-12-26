using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunWorldServerPlayerPoseRouting(string root)
    {
        RunPlayerGeometryTests(root);
        Test("Scoped WorldServer player poses follow the admitted bubble and a normal rejoin", () => PlayerPoseRouting(root, true));
        Test("Compatible WorldServer without scoped authority keeps the direct player pose route", () => PlayerPoseRouting(root, false));
        foreach (bool scoped in new[] { true, false })
        {
            Test($"Player poses preserve boarding and order across clock correction and wrap (scoped={scoped})",
                () => PlayerPoseRouting(root, scoped, "order"));
            Test($"Player poses reject stale and interim shore recovery packets (scoped={scoped})",
                () => PlayerPoseRouting(root, scoped, "rescue"));
            Test($"Player poses fence repeated crew joins and generation changes (scoped={scoped})",
                () => PlayerPoseRouting(root, scoped, "join"));
            Test($"Player poses relay valid unsold held preview and reject invalid payload (scoped={scoped})",
                () => PlayerPoseRouting(root, scoped, "unsold-held"));
        }
    }

    private static void PlayerPoseRouting(string root, bool scoped, string scenario = "route")
    {
        const uint actor = 67, near = 68, far = 69, returned = 70;
        var cfg = new ServerConfig
        {
            WorldId = (scoped ? "player-pose-scoped-" : "player-pose-direct-") + scenario,
            AllowCrewVesselTeleport = true,
            Port = 0, RequireScopedAuthorityV1 = scoped, UseRealStarterWorld = false,
        };
        var modern = new CapturingTransport();
        var compatible = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId),
            scoped ? (IWorldServerTransport)modern : compatible, cfg);
        host.Tick(50);
        var shore = new Vector3(15, 0, 0);
        long step = 1000;

        void Begin(uint sid, Vector3 pos, ClientIdentity identity)
        {
            if (scoped)
            {
                var key = ScopedBegin(host, cfg, modern, sid, pos, reuseIdentity: identity);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(modern, key)));
            }
            else
            {
                var row = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "npc:auto");
                row.SupportKind = SupportAnchorKind.Shore;
                row.SupportPos = pos;
                row.HasCompletedInitialSpawn = true;
                AuthenticateModClient(host, compatible, sid, identity, "Sailor " + sid, null, out bool rejected);
                Assert(!rejected, "Direct WorldServer admitted the sailor");
            }
            Assert(host.Sessions.ById[sid].Stage == PeerJoinStage.Playing, "The ordinary admission reached Playing");
        }

        void Settle()
        {
            for (int i = 0; i < 16; i++, step += 250) host.StepClustering(step, forceRun: true);
        }
        uint Bubble(uint sid) => host.Sessions.ById[sid].Routing.BubbleId;

        void SendAndObserve(uint receiver, long tick)
        {
            modern.Sent.Clear();
            compatible.Sent.Clear();
            var pose = new PlayerStateMsg
            {
                NetId = host.Sessions.ById[actor].NetId, PoseSequence = (uint)tick, Tick = tick, Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue, Pos = shore, Rot = Quaternion.identity, HeadRot = Quaternion.identity,
                Hands = PlayerStateMsg.HandRight, HandR = new Vector3(1, 2, 3), Emote = 1, EmoteTick = tick - 20,
            };
            var frame = Protocol.Write(pose).CopyData();
            host.OnPacketReceived(actor, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                MsgType.PlayerState, new ArraySegment<byte>(frame, 1, frame.Length - 1));
            var packets = scoped
                ? modern.Sent.Select(p => (p.SessionId, p.Channel, p.Method, p.Msg))
                : compatible.Sent.Select(p => (p.SessionId, p.Channel, p.Method, p.Msg));
            var received = packets.Where(p => p.Msg is PlayerStateMsg).ToArray();
            Assert(received.Length == 1 && received[0].SessionId == receiver &&
                received[0].Channel == PeerExt.InteractiveChannel && received[0].Method == DeliveryMethod.Unreliable &&
                Protocol.Write(received[0].Msg).CopyData().SequenceEqual(frame),
                "Exactly the current nearby observer receives the intact pose and animation sample, without the sender or a distant crew");
        }

        var observer = IdentityCrypto.GenerateIdentity();
        Begin(actor, shore, IdentityCrypto.GenerateIdentity());
        Begin(near, shore + new Vector3(2f, 0, 0), observer);
        Begin(far, new Vector3(6500f, 0, 0), IdentityCrypto.GenerateIdentity());
        Settle();
        Assert(Bubble(actor) != 0 && Bubble(actor) == Bubble(near) && Bubble(actor) != Bubble(far),
            "The active roster contains the nearby observer but not the other shore");
        var session = host.Sessions.ById[actor];
        var profile = host.Database.Players[session.PlayerId];
        INetMessage[] To(uint sid) => scoped
            ? modern.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).ToArray()
            : compatible.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).ToArray();
        int Pose(uint seq, long tick, Vector3 pos, ushort boat = ushort.MaxValue, uint epoch = 0)
        {
            modern.Sent.Clear();
            compatible.Sent.Clear();
            var pose = new PlayerStateMsg
            {
                PoseSequence = seq, PoseEpoch = epoch, Tick = tick, NetId = session.NetId,
                Frame = boat == ushort.MaxValue ? CoordFrame.World : CoordFrame.Boat,
                BoatIndex = boat, Pos = pos, Rot = Quaternion.identity, HeadRot = Quaternion.identity,
            };
            byte[] frame = Protocol.Write(pose).CopyData();
            host.OnPacketReceived(actor, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                pose.Type, new ArraySegment<byte>(frame, 1, frame.Length - 1));
            var sent = scoped
                ? modern.Sent.Select(p => (p.SessionId, p.Channel, p.Method, p.Msg))
                : compatible.Sent.Select(p => (p.SessionId, p.Channel, p.Method, p.Msg));
            var relays = sent.Where(p => p.Msg is PlayerStateMsg).ToArray();
            Assert(relays.All(p => p.SessionId == near && p.Channel == PeerExt.InteractiveChannel &&
                p.Method == DeliveryMethod.Unreliable && Protocol.Write(p.Msg).CopyData().SequenceEqual(frame)),
                "only the current observer receives an intact pose on the original channel");
            return relays.Length;
        }
        if (scenario == "order")
        {
            var boat = host.Database.AddStarterVessel(101, shore);
            var local = new Vector3(1, 2, 3);
            Assert(Pose(uint.MaxValue, 1300, local, boat.BoatIndex) == 1, "initial boarding");
            var aboard = session.Routing.RealPos;
            Assert(Pose(uint.MaxValue - 1, 1250, shore) == 0 && Pose(uint.MaxValue, 1400, shore) == 0 &&
                Pose(0x7fffffffu, 1450, shore) == 0, "late, duplicate and half-range packets dropped");
            Assert(session.AboardBoatIndex == boat.BoatIndex && profile.SupportKind == SupportAnchorKind.Vessel &&
                profile.SupportVesselId == boat.VesselId && profile.SupportPos == local &&
                session.Routing.RealPos == aboard && session.MirrorPoseVessel == boat.VesselId, "no split support");
            Assert(Pose(0, 1100, shore) == 1 && session.AboardBoatIndex == 0 &&
                profile.SupportKind == SupportAnchorKind.Shore && session.MirrorPoseVessel == Guid.Empty &&
                session.MirrorPose == shore, "wrap and backward clock allow fresh landing");
            Assert(Pose(5, 1510, shore) == 1 && Pose(3, 1500, local, boat.BoatIndex) == 0, "gap and delayed board");
            return;
        }
        if (scenario == "rescue")
        {
            var port = WorldPortCatalog.Ports[0];
            var target = new Vector3(port.X, 1.5f, port.Z);
            SendModWireMsg(host, near, new PlayerStateMsg { Pos = target, Tick = 1, Frame = CoordFrame.World,
                Rot = Quaternion.identity, HeadRot = Quaternion.identity });
            SendModWireMsg(host, actor, new RecoverVesselRequestMsg { Mode = RecoverVesselRequestMsg.ModePlayerOnly,
                DestinationPortIndex = (ushort)port.PortIndex, ClientRequestId = 1 });
            uint epoch = To(actor).OfType<VesselLifecycleStateMsg>().Single(m => m.RequestId == 1).PoseEpoch;
            Settle();
            Assert(epoch != 0 && session.PendingTeleportGuardUntilMs > 0 && Bubble(actor) == Bubble(near),
                "successful recovery with live observer");
            Assert(Pose(11, 1400, target + new Vector3(600,0,0), epoch: epoch) == 0 &&
                session.Routing.RealPos == target, "rejected frame stays private");
            var interim = target + new Vector3(1,0,0);
            Assert(Pose(10, 1300, interim, epoch: epoch) == 0 && session.Routing.RealPos == interim &&
                profile.SupportPos == target && !session.HasMirrorPose, "routing-only stage preserves anchor");
            host.Tick(session.PendingTeleportGuardUntilMs + 1);
            Assert(Pose(12, 1500, shore) == 0 && Pose(9, 1250, target, epoch: epoch) == 0,
                "old epoch and older interim packet remain fenced after timeout");
            Assert(Pose(13, 1600, interim, epoch: epoch) == 1 && profile.SupportPos == interim &&
                session.HasMirrorPose, "first valid post-recovery pose resumes delivery");
            return;
        }
        if (scenario == "join")
        {
            var vessel = host.Database.AddStarterVessel(101, shore);
            vessel.OwnerCrewId = profile.CrewId;
            uint Join()
            {
                modern.Sent.Clear();
                compatible.Sent.Clear();
                SendModWireMsg(host, actor, new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel,
                    TargetVesselId = vessel.VesselId });
                return To(actor).OfType<SpawnGrantMsg>().Single().PoseEpoch;
            }
            uint first = Join();
            SendModWireMsg(host, actor, new CrewActionRequestMsg { Action = CrewActionKind.CancelVesselTeleport,
                TargetVesselId = vessel.VesselId });
            uint cancel = To(actor).OfType<VesselLifecycleStateMsg>().Single(m =>
                m.Kind == VesselLifecycleStateMsg.KindVesselJoinCancelled).PoseEpoch;
            Assert(first != cancel && Pose(1, 100, Vector3.zero, vessel.BoatIndex, first) == 0 &&
                Pose(2, 110, shore, epoch: cancel) == 1, "cancel fences the old target and unlocks source");
            uint next = Join();
            Assert(Pose(3, 120, Vector3.zero, vessel.BoatIndex, first) == 0 &&
                session.PendingTeleportVesselId == vessel.VesselId, "first grant cannot confirm next join");
            vessel.Generation++;
            Assert(Pose(4, 130, Vector3.zero, vessel.BoatIndex, next) == 0 &&
                session.PendingTeleportVesselId == Guid.Empty && profile.SupportKind == SupportAnchorKind.Shore,
                "changed generation aborts pending join");
            uint expired = Join();
            host.StepClustering(session.PendingTeleportGuardUntilMs + 1, forceRun: true);
            uint restored = To(actor).OfType<VesselLifecycleStateMsg>().Single(m =>
                m.Kind == VesselLifecycleStateMsg.KindVesselJoinCancelled).PoseEpoch;
            Assert(session.PendingTeleportVesselId == Guid.Empty && restored != expired &&
                Pose(5, 140, Vector3.zero, vessel.BoatIndex, expired) == 0 &&
                Pose(6, 150, shore, epoch: restored) == 1, "timeout without a pose restores source and fences late arrival");
            uint last = Join();
            Assert(Pose(7, 160, Vector3.zero, vessel.BoatIndex, last) == 1 &&
                session.PendingTeleportVesselId == Guid.Empty && profile.SupportVesselId == vessel.VesselId,
                "current grant commits the correct vessel");
            return;
        }
        if (scenario == "unsold-held")
        {
            int SendCustom(uint seq, long tick, int prefab, Vector3 uPos, Quaternion uRot)
            {
                modern.Sent.Clear();
                compatible.Sent.Clear();
                var pose = new PlayerStateMsg
                {
                    PoseSequence = seq, Tick = tick, NetId = session.NetId,
                    Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                    Pos = shore, Rot = Quaternion.identity, HeadRot = Quaternion.identity,
                    UnsoldHeldPrefab = prefab, UnsoldHeldPos = uPos, UnsoldHeldRot = uRot,
                };
                byte[] frame = Protocol.Write(pose).CopyData();
                host.OnPacketReceived(actor, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                    pose.Type, new ArraySegment<byte>(frame, 1, frame.Length - 1));
                var relays = (scoped
                    ? modern.Sent.Select(p => (p.SessionId, p.Msg))
                    : compatible.Sent.Select(p => (p.SessionId, p.Msg)))
                    .Where(p => p.Msg is PlayerStateMsg).ToArray();
                if (relays.Length == 1)
                    Assert(relays[0].SessionId == near && Protocol.Write(relays[0].Msg).CopyData().SequenceEqual(frame),
                        "unsold held preview must relay intact to the nearby observer");
                return relays.Length;
            }

            Quaternion q90 = new Quaternion(0f, 0.7071068f, 0f, 0.7071068f);
            Assert(SendCustom(1, 100, 160, new Vector3(0.2f, 0.4f, 0.6f), q90) == 1,
                "valid unsold held preview relays within bubble");
            Assert(SendCustom(2, 120, 160, new Vector3(0.2f, 0.4f, 0.6f), new Quaternion(0f, 0f, 0f, 0f)) == 0,
                "zero-length unsold held quaternion is rejected");
            Assert(SendCustom(3, 140, 160, new Vector3(10f, 0f, 0f), q90) == 0,
                "out-of-reach unsold held offset (>5m) is rejected");
            Assert(SendCustom(4, 160, 160, new Vector3(float.NaN, 0f, 0f), q90) == 0,
                "non-finite unsold held offset is rejected");
            Assert(SendCustom(5, 180, 0, Vector3.zero, Quaternion.identity) == 1,
                "clearing unsold held preview relays normally");
            return;
        }
        SendAndObserve(near, 200);

        host.OnPeerDisconnected(near, "pose fixture reconnect");
        Begin(returned, shore + new Vector3(2f, 0, 0), observer);
        Settle();
        Assert(!host.Sessions.ById.ContainsKey(near) && Bubble(actor) == Bubble(returned), "Roster replaces the ended route");
        SendAndObserve(returned, 300);
    }
}
