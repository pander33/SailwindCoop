using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestScopedOverlappingFirstSpawn(string root, bool timeout = false, bool automatic = false)
    {
        var cfg = new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"), Port = 0, ShareMods = false, UseRealStarterWorld = true,
            // Advance logic time to expire the queued request independently of the older cut.
            CatchUpMaxLoadSeconds = timeout ? 90 : 30,
            // Exercise the standalone policy against a copied pre-release config.
            // Only the isolated server fixture can use the internal automatic path.
            SpawnPolicy = ServerConfig.SpawnPolicyServerRegion,
            RequireScopedAuthorityV1 = automatic,
        };
        using var udp = new LiteNetLibWorldTransport(10, 10000);
        Assert(udp.Start("127.0.0.1", 0, 4), "bind Dedicated loopback UDP");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), udp, cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: !automatic);
        Assert(host.RequiresScopedAuthorityV1 &&
            cfg.NormalizedSpawnPolicy == (automatic ? ServerConfig.SpawnPolicyServerRegion : ServerConfig.SpawnPolicyPlayerChoice),
            "standalone Dedicated always requires interactive spawn selection, even with an old configuration");
        TestUdpClient NewClient() => new TestUdpClient
        {
            SupportsInteractiveSpawn = true,
            PendingCompleteNativeConsumption = !automatic,
            PendingDeckCharts = !automatic,
            PendingCoreFeatures = automatic ? ScopedTestFeatures :
                ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
            PendingGameBuild = "1.0.4",
        };
        using var a = NewClient();
        using var b = NewClient();
        var clients = new[] { a, b };

        BubbleControlEnvelopeMsg[] Events(TestUdpClient client, ScopedAuthorityOp op) =>
            client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == (ushort)op).ToArray();
        void Wait(Func<bool> done) => PumpUntilAll(done, 5000, host, clients);
        SpawnSelectMsg Pick(TestUdpClient client, int region)
        {
            var opt = client.ReceivedSpawnOptions.Last().Options.First(o => o.Kind == 0 && o.Region == region);
            return new SpawnSelectMsg { OptionId = opt.OptionId, Kind = opt.Kind, Region = opt.Region, VesselId = opt.VesselId };
        }
        ScopedJoinKey BeginKey(TestUdpClient client)
        {
            Wait(() => client.BootstrapEnds == 1 && Events(client, ScopedAuthorityOp.JoinBegin).Length == 1);
            Assert(ScopedAuthorityWire.TryKey(Events(client, ScopedAuthorityOp.JoinBegin).Single(), out var key), "decode first spawn cut");
            return key;
        }
        ScopedJoinFence SceneReady(TestUdpClient client, ScopedJoinKey key)
        {
            client.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
            Wait(() => client.CatchUpBarriers == 3 && Events(client, ScopedAuthorityOp.JoinFence).Length == 1);
            Assert(ScopedAuthorityWire.TryFence(Events(client, ScopedAuthorityOp.JoinFence).Single(), out var fence) &&
                key.Equals(fence.Key), "retain exact spawn baseline");
            return fence;
        }
        void Apply(TestUdpClient client, ScopedJoinFence fence)
        {
            client.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Wait(() => Events(client, ScopedAuthorityOp.LiveGranted).Length == 1);
        }

        foreach (var client in clients)
            client.Connect(udp.BoundPort, cfg.WorldId, "First-spawn skipper");
        Wait(() => clients.All(c => c.Peer.ConnectionState == ConnectionState.Connected));
        a.SendHello(cfg.WorldId, "First-spawn skipper", host.Checkpoints.TemplateSha256);
        if (!automatic)
        {
            b.SendHello(cfg.WorldId, "First-spawn skipper", host.Checkpoints.TemplateSha256);
            Wait(() => clients.All(c => c.ReceivedSpawnOptions.Count == 1));
            Assert(clients.All(c => c.BootstrapBegins == 0) &&
                host.Database.Players.Values.All(p => !p.HasCompletedInitialSpawn),
                "canonical standalone does not create starter vessels before the explicit selection");
            a.Send(Pick(a, 0));
        }
        var keyA = BeginKey(a);
        Assert(host.Database.Players[a.Identity.PlayerId].HasCompletedInitialSpawn,
            "first legitimate spawn is durable");
        // Test a pending choice while A is either still loading or applying its exact fence.
        var fenceA = timeout ? SceneReady(a, keyA) : default;
        if (automatic)
        {
            // Its authentication appends a separately witnessed private profile.
            b.SendHello(cfg.WorldId, "First-spawn skipper", host.Checkpoints.TemplateSha256);
            Wait(() => host.Sessions.ById.Values.Any(p => p.PlayerId == b.Identity.PlayerId &&
                p.DeferredInitialSpawn.HasValue));
        }
        else
        {
            b.Send(Pick(b, 0));
            b.Send(Pick(b, 1));
        }
        ulong preSpawnB = keyA.OpId + (automatic ? 1UL : 0UL);
        var bSession = host.Sessions.ById.Values.Single(p => p.PlayerId == b.Identity.PlayerId);
        Wait(() => bSession.DeferredInitialSpawn.HasValue);
        PumpAllClients(host, clients, 8);
        Assert(b.BootstrapBegins == 0 && host.Database.LastOperationId == preSpawnB &&
            !host.Database.Players[b.Identity.PlayerId].HasCompletedInitialSpawn &&
            (automatic ? bSession.DeferredInitialSpawn.Value.Selection == null : bSession.DeferredInitialSpawn.Value.Selection.Region == 0),
            "overlap cannot commit, stage a second baseline, or overwrite the first queued selection");
        if (timeout)
        {
            host.Tick(host.ClockMs + 31000L);
            Wait(() => b.ReceivedSpawnOptions.Count == 2);
            Assert(!bSession.DeferredInitialSpawn.HasValue && host.Database.LastOperationId == keyA.OpId &&
                !host.Database.Players[b.Identity.PlayerId].HasCompletedInitialSpawn,
                "time limit releases the UI but does not publish an invalidating WAL entry");
            b.Send(Pick(b, 0));
            Wait(() => bSession.DeferredInitialSpawn.HasValue);
        }
        else fenceA = SceneReady(a, keyA);

        Assert(b.BootstrapBegins == 0 && host.Database.LastOperationId == preSpawnB,
            "scene-ready alone cannot release the active apply fence");
        Apply(a, fenceA);
        var keyB = BeginKey(b);
        Assert(keyB.OpId == preSpawnB + 1 && host.Database.LastOperationId == keyB.OpId &&
            host.Database.Players[b.Identity.PlayerId].HasCompletedInitialSpawn &&
            host.Database.Vessels.Values.Any(v => v.OwnerCrewId == host.Database.Players[b.Identity.PlayerId].CrewId &&
                v.IsStarterVessel && v.StarterRegion == 0),
            "queued selection runs exactly once after A is admitted, preserving the original region");
        Apply(b, SceneReady(b, keyB));
        Assert(host.PlayingCount == 2 && clients.All(c => Events(c, ScopedAuthorityOp.Resnapshot).Length == 0),
            "both exact scoped subscriptions complete without resnapshot");
    }
}
