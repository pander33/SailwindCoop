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
    private static void TestSingleWavePrewarmSource(string temp)
    {
        var config = new ServerConfig { WorldId = "single-wave-source", Port = 0, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(temp, "single-wave-source"), tx, config);
        VesselRecord home = host.Database.AddStarterVessel(10, Vector3.zero);
        VesselRecord east = host.Database.AddStarterVessel(20, new Vector3(8000f, 0f, 0f));
        VesselRecord west = host.Database.AddStarterVessel(30, new Vector3(-8000f, 0f, 0f));

        uint Join(uint sid, VesselRecord vessel, string name)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var profile = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            profile.SupportKind = SupportAnchorKind.Vessel;
            profile.SupportVesselId = vessel.VesselId;
            profile.SupportBoatIndex = vessel.BoatIndex;
            profile.SupportPos = Vector3.zero;
            uint netId = AuthenticateModClient(host, tx, sid, id, name, null, out bool rejected);
            Assert(!rejected, name + " admitted");
            SendModWireMsg(host, sid, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex,
                Rot = Quaternion.identity });
            return netId;
        }

        long tick = 1000;
        host.Tick(tick);
        uint homeNetId = Join(80u, home, "Observer");
        uint eastNetId = Join(81u, east, "First source");
        uint westNetId = Join(82u, west, "Second source");
        host.Tick(tick += 500L);
        Assert(host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == homeNetId) &&
            host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == eastNetId) &&
            host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == westNetId), "three separate active bubbles");

        void Cycle(uint sid, float time) =>
            SendModWireMsg(host, sid, new EnvStateMsg { Tick = 100, HasCrest = true, CrestOceanTime = time,
                HostTimeScale = 1f, CrestWindWavesWeight = 0.6f, WindRot = Quaternion.identity, WavesRot = Quaternion.identity });

        void Phases(uint sid, float value) =>
            SendModWireMsg(host, sid, new WavePhasesMsg { Sets = new[] { new[] { value, 0.8f } } });

        void Waves(uint sid, float time)
        {
            Cycle(sid, time);
            Phases(sid, time / 100f);
        }

        void Move(uint sid, VesselRecord vessel, float x)
        {
            var msg = new FarBoatStateMsg { BoatIndex = vessel.BoatIndex, Generation = vessel.Generation,
                Tick = tick, RealPos = new Vector3(x, 0f, 0f), Rot = Quaternion.identity };
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            host.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.Unreliable, msg.Type,
                new ArraySegment<byte>(writer.CopyData()));
            SendModWireMsg(host, sid, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex,
                Rot = Quaternion.identity });
            host.Tick(tick += 500L);
        }

        BubblePrewarmMsg[] ToHome() => tx.Sent.Where(p => p.SessionId == 80u).Select(p => p.Msg).OfType<BubblePrewarmMsg>().ToArray();
        Waves(81u, 32f);
        Waves(82u, 64f);

        tx.Sent.Clear();
        Move(81u, east, 1700f);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == eastNetId && p.Cycle.CurrentTime == 32f &&
            p.PhasesWindAndInertia.Length > 0 && p.IncomingVessels.Any(v => v.BoatIndex == east.BoatIndex)), "first source chosen");

        tx.Sent.Clear();
        Move(82u, west, -1700f);
        var other = ToHome().Single(p => p.IncomingVessels.Any(v => v.BoatIndex == west.BoatIndex));
        Assert(other.TargetLeaderNetId == 0u && other.Cycle.CurrentTime < 0f && other.PhasesWindAndInertia.Length == 0 &&
            ToHome().All(p => p.TargetLeaderNetId != westNetId), "second active source preloads boats without replacing the wave target");

        tx.Sent.Clear();
        Move(81u, east, 8000f);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == westNetId && p.Cycle.CurrentTime == 64f &&
            p.PhasesWindAndInertia.Length > 0 && p.IncomingVessels.Any(v => v.BoatIndex == west.BoatIndex)),
            "once the first source leaves, an already preloaded second source is selected and sent again");

        uint firstSpare = Join(83u, west, "West spare one");
        uint secondSpare = Join(84u, west, "West spare two");
        host.Tick(tick += 500L);
        uint WestLeader() => host.Clusterer.CurrentBubbles.Values.Single(b => b.SimulatedBoatIndices.Contains(west.BoatIndex)).LeaderNetId;
        Assert(WestLeader() == westNetId, "joining spare players retains the original wave producer");

        uint ReplaceProducer(uint sessionId)
        {
            tx.Sent.Clear();
            host.OnPeerDisconnected(sessionId, "wave cache fixture");
            host.Tick(tick += 500L);
            uint replacement = WestLeader();
            var proposals = ToHome().Where(p => p.TargetLeaderNetId == replacement).ToArray();
            Assert((replacement == firstSpare || replacement == secondSpare) && proposals.Length > 0 &&
                proposals.All(p => p.Cycle.CurrentTime < 0f && p.PhasesWindAndInertia.Length == 0),
                "replacement source's prewarm must not carry any sample from the departed leader");
            return host.Sessions.ByNetId[replacement].SessionId;
        }

        uint phaseOnly = ReplaceProducer(82u);
        tx.Sent.Clear();
        Phases(phaseOnly, 0.23f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime < 0f &&
            p.PhasesWindAndInertia.SequenceEqual(new[] { 0.23f, 0.8f })),
            "the first new leader can supply its phases before it has sent wind or a cycle");

        uint latest = ReplaceProducer(phaseOnly);
        tx.Sent.Clear();
        Cycle(latest, 96f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime == 96f &&
            p.PhasesWindAndInertia.Length == 0), "the latest leader's cycle is not combined with the previous phase-only cache");

        tx.Sent.Clear();
        Phases(latest, 0.92f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime == 96f &&
            p.PhasesWindAndInertia.SequenceEqual(new[] { 0.92f, 0.8f })),
            "prewarm resumes with both samples from the same current leader");
    }
}
