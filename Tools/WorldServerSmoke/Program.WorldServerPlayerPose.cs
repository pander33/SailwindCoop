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
        Test("Scoped WorldServer player poses follow the admitted bubble and a normal rejoin", () => PlayerPoseRouting(root, true));
        Test("Compatible WorldServer without scoped authority keeps the direct player pose route", () => PlayerPoseRouting(root, false));
    }

    private static void PlayerPoseRouting(string root, bool scoped)
    {
        const uint actor = 67, near = 68, far = 69, returned = 70;
        var cfg = new ServerConfig
        {
            WorldId = scoped ? "player-pose-scoped" : "player-pose-direct",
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
                NetId = host.Sessions.ById[actor].NetId, Tick = tick, Frame = CoordFrame.World,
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
        SendAndObserve(near, 200);

        host.OnPeerDisconnected(near, "pose fixture reconnect");
        Begin(returned, shore + new Vector3(2f, 0, 0), observer);
        Settle();
        Assert(!host.Sessions.ById.ContainsKey(near) && Bubble(actor) == Bubble(returned), "Roster replaces the ended route");
        SendAndObserve(returned, 300);
    }
}
