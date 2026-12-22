using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldServerForage(string root)
    {
        const int renewing = 31, permanent = 32;
        var cfg = new ServerConfig { WorldId = "forage-worldserver", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
        var world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        void Join(WorldServerHost host, CapturingTransport transport, ScopedJoinKey key)
        {
            ScopedSceneReady(host, key);
            ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(transport, key)));
            Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "Ordinary authenticated scoped join");
        }
        ForageTakenMsg[] Takes(CapturingTransport transport, uint sid) => transport.Sent
            .Where(p => p.SessionId == sid && p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered)
            .Select(p => p.Msg).OfType<ForageTakenMsg>().ToArray();
        void Replay(CapturingTransport transport, uint sid)
        {
            var takes = Takes(transport, sid);
            Assert(takes.Single(f => f.Spawner == renewing).Cooldown > 0 &&
                takes.Single(f => f.Spawner == permanent).Cooldown == -999f,
                "The next player receives both the remaining cooldown and the permanent take");
        }
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            host.Tick(50);
            var first = ScopedBegin(host, cfg, wire, 67, Vector3.zero);
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = 48 });
            Assert(!host.ForageRespawnHoursInternal.ContainsKey(renewing), "An unadmitted collector cannot change cooldown");
            Join(host, wire, first);
            var mate = ScopedBegin(host, cfg, wire, 68, new Vector3(15, 0, 0));
            Join(host, wire, mate);
            for (int i = 0; i < 16; i++) host.StepClustering(1000 + i * 250, forceRun: true);
            int items = host.Database.Items.Count;
            wire.Sent.Clear();
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = 48 });
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = permanent, Cooldown = -999 });
            var takes = Takes(wire, mate.Session);
            Assert(takes.Single(f => f.Spawner == renewing).Cooldown == 48 &&
                takes.Single(f => f.Spawner == permanent).Cooldown == -999 &&
                Takes(wire, first.Session).Length == 0,
                "Both native cooldown shapes relay across the bubble; the original click is not echoed");
            Assert(host.Database.Items.Count == items && double.IsPositiveInfinity(host.ForageRespawnHoursInternal[permanent]),
                "Cooldown updates do not spawn, consume or change ownership of any picked item");
            var visitor = ScopedBegin(host, cfg, wire, 69, new Vector3(9000, 0, 0));
            Join(host, wire, visitor);
            Replay(wire, visitor.Session);
            Assert(host.WriteEmbeddedCheckpoint().Generation > 0, "Save the server's real cooldown state");
            host.SimulateCrashDispose();
        }
        var freshWire = new CapturingTransport();
        using (var restart = new WorldServerHost(world, freshWire, cfg))
        {
            restart.Tick(50);
            var next = ScopedBegin(restart, cfg, freshWire, 70, Vector3.zero);
            Join(restart, freshWire, next);
            Replay(freshWire, next.Session);
        }
    }
}
