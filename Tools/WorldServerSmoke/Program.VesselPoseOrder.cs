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
    private static void TestVesselPoseOrder(string temp)
    {
        var config = new ServerConfig { WorldId = "vessel-pose-order", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(temp, "vessel-pose-order"), tx, config);
        uint first = AuthenticateModClient(host, tx, 80u, IdentityCrypto.GenerateIdentity(), "First", null, out bool rejected);
        Assert(!rejected, "first vessel peer joined");
        uint second = AuthenticateModClient(host, tx, 81u, IdentityCrypto.GenerateIdentity(), "Second", null, out rejected);
        Assert(!rejected, "second vessel peer joined");
        Vector3 shore = host.Database.DefaultSpawnPos;
        SendModWireMsg(host, 80u, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        SendModWireMsg(host, 81u, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first) && x.MemberNetIds.Contains(second));
        var vessel = host.Database.Vessels.Values.First(v => bubble.SimulatedBoatIndices.Contains(v.BoatIndex));
        Vector3 origin = vessel.RealPos;
        Vector3 At(float x) => origin + new Vector3(x, 0f, 0f);
        uint leader = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint follower = leader == 80u ? 81u : 80u;

        void Far(uint sender, long tick, float x, uint? generation = null)
        {
            var msg = new FarBoatStateMsg { BoatIndex = vessel.BoatIndex, Generation = generation ?? vessel.Generation,
                Tick = tick, RealPos = At(x), Rot = Quaternion.identity, RealVel = new Vector3(x / 100f, 0f, 0f) };
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            host.OnPacketReceived(sender, PeerExt.ChannelFor(msg.Type), DeliveryMethod.Unreliable, msg.Type,
                new ArraySegment<byte>(writer.CopyData()));
        }

        void Checkpoint(long tick, float x, float rudder, float angular, Quaternion? rotation = null)
        {
            SendModWireMsg(host, leader, new BubbleCheckpointMsg
            {
                BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = tick,
                Vessels = new[] { new VesselCheckpointDto
                {
                    BoatIndex = vessel.BoatIndex, VesselId = vessel.VesselId, Generation = vessel.Generation,
                    RealPos = At(x), Rot = rotation ?? Quaternion.identity, LinearVel = new Vector3(x / 100f, 0f, 0f),
                    AngularVel = new Vector3(0f, angular, 0f), RudderInput = rudder,
                } },
            });
        }

        void ChangeLeader(out VesselHandoverFreezeMsg freeze)
        {
            // Drive the same topology output a recluster would deliver, without a clock- or ping-dependent election.
            var old = host.Sessions.ById[leader];
            var next = host.Sessions.ById[follower];
            bubble.BubbleEpoch++;
            bubble.LeaderNetId = next.NetId;
            old.Routing.BubbleEpoch = next.Routing.BubbleEpoch = bubble.BubbleEpoch;
            old.Routing.IsBubbleLeader = false;
            next.Routing.IsBubbleLeader = true;
            freeze = host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
                bubble.BubbleEpoch, old.NetId, next.NetId, host.ClockMs);
        }

        VesselHandoverSnapshotMsg Final(VesselHandoverFreezeMsg freeze, long tick, float x)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, leader, new VesselHandoverSnapshotMsg
            {
                HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch,
                BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, Tick = tick,
                RealPos = At(x), Rot = Quaternion.identity, RudderInput = 0.8f,
            });
            return tx.Sent.Where(p => p.SessionId == follower).Select(p => p.Msg)
                .OfType<VesselHandoverSnapshotMsg>().Single();
        }

        void Commit(VesselHandoverFreezeMsg freeze)
        {
            SendModWireMsg(host, follower, new VesselHandoverCommitMsg
            {
                HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch, BoatIndex = vessel.BoatIndex,
            });
            Assert(!host.Handovers.HasActiveHandover(vessel.BoatIndex), "candidate commits the expected proposal");
            (leader, follower) = (follower, leader);
        }

        Far(leader, 100, 1);
        Checkpoint(200, 2, 0.2f, 1f);
        Far(leader, 150, 3);
        Far(leader, 200, 4);
        Far(leader, 0, 5);
        Assert(vessel.RealPos == At(2) && vessel.LinearVel.x == 0.02f && vessel.AngularVel.y == 1f,
            "late, equal-priority-lower and unstamped Far cannot overwrite a checkpoint pose");

        Far(leader, 300, 6);
        Checkpoint(250, 7, 0.4f, 2f);
        Assert(vessel.RealPos == At(6) && vessel.LinearVel.x == 0.06f && vessel.AngularVel.y == 1f &&
            vessel.RudderInput == 0.4f && vessel.LastCheckpointTick == 250L,
            "older checkpoint can advance rig data but not contradict newer motion");
        Checkpoint(240, 8, 0.5f, 3f);
        Assert(vessel.RudderInput == 0.4f, "out-of-order checkpoint details do not roll back");
        Far(leader, 900, 9, vessel.Generation + 1);
        Far(follower, 901, 10);
        Checkpoint(300, 11, 0.6f, 4f);
        Assert(vessel.RealPos == At(6) && vessel.AngularVel.y == 1f && vessel.RudderInput == 0.6f,
            "conflicting equal-time checkpoint preserves the first motion but independently advances rig details");
        Checkpoint(300, 6, 0.7f, 5f, new Quaternion(0f, 0f, 0f, -1f));
        Assert(vessel.RealPos == At(6) && vessel.AngularVel.y == 5f && vessel.RudderInput == 0.6f,
            "compatible equal-time checkpoint can fill missing angular velocity only");
        Checkpoint(300, 6, 0.7f, 6f);
        Assert(vessel.AngularVel.y == 5f, "a second equal-time sample cannot overwrite existing angular velocity");

        Far(leader, 400, 12);
        ChangeLeader(out var freeze);
        var fallback = Final(freeze, 350, 13);
        Assert(fallback.RealPos == At(12) && vessel.RealPos == At(12),
            "stale final falls back to the freshest verified motion even when newer than the last checkpoint");
        Far(follower, 999, 14);
        Assert(vessel.RealPos == At(12), "candidate cannot publish before handover commit");
        Commit(freeze);

        Far(leader, 20, 15);
        Assert(vessel.RealPos == At(15), "new producer's clock is not compared with the previous producer");
        ChangeLeader(out freeze);
        var conflicting = Final(freeze, 20, 16);
        Assert(conflicting.RealPos == At(15) && vessel.RealPos == At(15), "conflicting same-time final offers the canonical pose");
        Commit(freeze);

        Far(leader, 5, 15);
        ChangeLeader(out freeze);
        var fresh = Final(freeze, 6, 16);
        Assert(fresh.RealPos == At(16) && vessel.RealPos == At(15), "fresh final is staged, not installed before commit");
        Commit(freeze);
        Assert(vessel.RealPos == At(16) && vessel.RudderInput == 0.8f, "matching commit installs final motion and details");

        // A new hull at the same scene index does not inherit the previous generation's high-water mark.
        Far(leader, 500, 17);
        vessel.Generation++;
        Far(leader, 1, 18);
        Assert(vessel.RealPos == At(18), "a new layout starts its own motion ordering");
    }
}
