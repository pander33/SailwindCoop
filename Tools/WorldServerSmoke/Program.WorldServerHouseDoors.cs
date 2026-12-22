using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldServerHouseDoors(string root)
    {
        const ushort door = 0x2A03;
        const uint owner = 67, witness = 68, visitor = 69;
        var cfg = new ServerConfig { WorldId = "door-worldserver", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
        var world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            host.Tick(50);
            var first = ScopedBegin(host, cfg, wire, owner, Vector3.zero);
            ScopedSend(host, owner, new HouseDoorMsg { Door = door, Open = true });
            Assert(!host.HouseDoorStatesInternal.ContainsKey(door),
                "A bootstrapping player cannot publish a door target");
            void Join(ScopedJoinKey key)
            {
                ScopedSceneReady(host, key);
                ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
                Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "The player is admitted by WorldServer");
            }
            Join(first);
            Join(ScopedBegin(host, cfg, wire, witness, new Vector3(15f, 0f, 0f)));
            for (int i = 0; i < 16; i++) host.StepClustering(1000 + i * 250, forceRun: true);
            Assert(host.Sessions.ById[owner].Routing.BubbleId != 0 &&
                host.Sessions.ById[owner].Routing.BubbleId == host.Sessions.ById[witness].Routing.BubbleId,
                "The two players share a bubble");
            void Expect(uint sid, bool open) => Assert(wire.Sent.Any(p => p.SessionId == sid &&
                p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered &&
                p.Msg is HouseDoorMsg m && m.Door == door && m.Open == open),
                "WorldServer must send the absolute " + (open ? "open" : "closed") + " target to " + sid);

            wire.Sent.Clear();
            ScopedSend(host, owner, new HouseDoorMsg { Door = door, Open = true });
            Expect(witness, true);
            Assert(!wire.Sent.Any(p => p.SessionId == owner && p.Msg is HouseDoorMsg), "The player's local click is not echoed");
            wire.Sent.Clear();
            ScopedSend(host, witness, new HouseDoorMsg { Door = door, Open = false });
            Expect(owner, false);
            Assert(!host.HouseDoorStatesInternal[door], "The server retains the closed target, not merely open markers");

            Join(ScopedBegin(host, cfg, wire, visitor, new Vector3(9000f, 0f, 0f)));
            Expect(visitor, false);
            long generation = host.WriteEmbeddedCheckpoint().Generation;
            Assert(generation > 0, "Checkpoint the actual retained door state");
            host.SimulateCrashDispose(); // Do not exercise the shutdown save.
        }

        var restartedWire = new CapturingTransport();
        using (var restarted = new WorldServerHost(world, restartedWire, cfg))
        {
            restarted.Tick(50);
            var key = ScopedBegin(restarted, cfg, restartedWire, 70, Vector3.zero);
            ScopedSceneReady(restarted, key);
            ScopedSend(restarted, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(restartedWire, key)));
            Assert(!restarted.HouseDoorStatesInternal[door] &&
                restartedWire.Sent.Any(p => p.SessionId == key.Session && p.Msg is HouseDoorMsg m && m.Door == door && !m.Open),
                "After a restart the next scoped join receives the saved closed target");
        }
    }
}
