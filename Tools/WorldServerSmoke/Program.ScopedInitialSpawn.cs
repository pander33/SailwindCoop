using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestScopedOverlappingFirstSpawn(string root, bool slow = false, bool automatic = false, bool three = false,
        bool returning = false, bool activeCutOnly = false, bool importOwner = false)
    {
        var cfg = new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"), Port = 0, ShareMods = false, UseRealStarterWorld = true,
            // In the slow test, keep the older fence alive past the former 30s selection wait.
            CatchUpMaxLoadSeconds = slow ? 90 : 30,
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
        var logs = new System.Collections.Generic.List<string>();
        host.LogSink = logs.Add;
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
        using var c = three || returning ? NewClient() : null;
        var clients = c != null ? new[] { a, b, c } : new[] { a, b };
        VesselRecord stored = null;
        if (returning)
        {
            var profile = host.Database.GetOrCreatePlayerWithOptions(c.Identity.PlayerId, "Returning skipper",
                "npc:auto|scoped", sharedTreasuryDefault: false, deferStarterGrant: true);
            profile.HasCompletedInitialSpawn = true;
            if (importOwner)
            {
                host.Config.ImportOwnerPlayerId = profile.PlayerId;
                VanillaOwnerImport.Capture(host.Database, new PlayerRecord { PlayerId = profile.PlayerId, Food = 74f },
                    Array.Empty<MissionEntry>());
                Assert(host.Economy.CanCompletePendingVanillaOwnerImport(profile.PlayerId),
                    "fixture includes a genuinely applicable owner import");
            }
            else
            {
                long wallMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert(host.Economy.ClaimStarterBoatLater(profile.PlayerId, 1, wallMs, out var boat, out var error),
                    "create a real starter boat to restore on return: " + error);
                Assert(host.Economy.StoreIdleStarterVessel(boat.VesselId, wallMs, out stored) && stored.IsStored,
                    "prepare a durable stored boat before the first bootstrap opens");
            }
        }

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
            Wait(() => Events(client, ScopedAuthorityOp.LiveGranted).Length == 1 ||
                Events(client, ScopedAuthorityOp.Resnapshot).Length != 0 || !host.Sessions.ById.ContainsKey(fence.Key.Session));
            Assert(Events(client, ScopedAuthorityOp.LiveGranted).Length == 1,
                "The peer must receive its live grant: " + string.Join(" | ", logs));
        }

        foreach (var client in clients)
            client.Connect(udp.BoundPort, cfg.WorldId, "First-spawn skipper");
        Wait(() => clients.All(c => c.Peer.ConnectionState == ConnectionState.Connected));
        a.SendHello(cfg.WorldId, "First-spawn skipper", host.Checkpoints.TemplateSha256);
        if (!automatic)
        {
            b.SendHello(cfg.WorldId, "First-spawn skipper", host.Checkpoints.TemplateSha256);
            if (three) c.SendHello(cfg.WorldId, "First-spawn skipper", host.Checkpoints.TemplateSha256);
            Wait(() => a.ReceivedSpawnOptions.Count == 1 && b.ReceivedSpawnOptions.Count == 1 &&
                (!three || c.ReceivedSpawnOptions.Count == 1));
            Assert(clients.All(client => client.BootstrapBegins == 0) &&
                host.Database.Players.Values.All(p => !p.HasCompletedInitialSpawn || (returning && p.PlayerId == c.Identity.PlayerId)),
                "canonical standalone does not create starter vessels before the explicit selection");
            a.Send(Pick(a, 0));
        }
        var keyA = BeginKey(a);
        Assert(host.Database.Players[a.Identity.PlayerId].HasCompletedInitialSpawn,
            "first legitimate spawn is durable");
        if (activeCutOnly)
        {
            // B is still at spawn selection: the return must wait because it
            // would write WAL, not because another client is already queued.
            bool MutationPending() => importOwner ? VanillaOwnerImport.HasPending(host.Database) : stored.IsStored;
            c.SendHello(cfg.WorldId, "Returning skipper", host.Checkpoints.TemplateSha256);
            Wait(() => host.Sessions.ById.Values.Any(s => s.PlayerId == c.Identity.PlayerId &&
                s.Stage == PeerJoinStage.WaitingScopedBootstrap));
            PumpAllClients(host, clients, 6);
            Assert(host.Sessions.ById[keyA.Session].Stage == PeerJoinStage.LoadingBootstrap &&
                host.Sessions.ById.Values.All(s => !s.DeferredInitialSpawn.HasValue) &&
                c.BootstrapBegins == 0 && MutationPending() && host.Database.LastOperationId == keyA.OpId,
                "a mutating return must not invalidate an active loading cut even without any spawn queued");
            Apply(a, SceneReady(a, keyA));
            var returned = BeginKey(c);
            Assert(!MutationPending() && returned.OpId == keyA.OpId + 1 &&
                (!importOwner || host.Database.Players[c.Identity.PlayerId].Food == 74f),
                "the pending mutation is committed once before advertising the returner's own cut");
            Apply(c, SceneReady(c, returned));
            Assert(host.PlayingCount == 2 && clients.All(client => Events(client, ScopedAuthorityOp.Resnapshot).Length == 0),
                "both exact cuts complete without resnapshot");
            return;
        }

        // Test a pending choice while A is either still loading or applying its exact fence.
        var fenceA = (slow || three || returning) ? SceneReady(a, keyA) : default;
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
        WorldClientSession cSession = null;
        if (returning)
        {
            c.SendHello(cfg.WorldId, "Returning skipper", host.Checkpoints.TemplateSha256);
            Wait(() => host.Sessions.ById.Values.Any(s => s.PlayerId == c.Identity.PlayerId &&
                s.Stage == PeerJoinStage.WaitingScopedBootstrap));
            cSession = host.Sessions.ById.Values.Single(p => p.PlayerId == c.Identity.PlayerId);
            PumpAllClients(host, clients, 6);
            Assert(cSession.DeferredReturningBootstrapOrder > bSession.DeferredInitialSpawn.Value.Order &&
                !cSession.DeferredInitialSpawn.HasValue && c.BootstrapBegins == 0 &&
                c.ReceivedSpawnOptions.Count == 0 && stored.IsStored && host.Database.LastOperationId == preSpawnB,
                "an authenticated return must wait before restoring a stored ship, without acquiring a new cut");
        }
        else if (three)
        {
            c.Send(Pick(c, 1));
            cSession = host.Sessions.ById.Values.Single(p => p.PlayerId == c.Identity.PlayerId);
            Wait(() => cSession.DeferredInitialSpawn.HasValue);
            host.Tick(host.CurrentLogicMsExternal() + 18000L);
        }
        else if (slow)
        {
            host.Tick(host.CurrentLogicMsExternal() + 31000L);
            PumpAllClients(host, clients, 6);
            Assert(b.ReceivedSpawnOptions.Count == 1 && bSession.DeferredInitialSpawn.HasValue &&
                bSession.DeferredInitialSpawn.Value.Selection.Region == 0 &&
                host.Database.LastOperationId == keyA.OpId && !host.Database.Players[b.Identity.PlayerId].HasCompletedInitialSpawn,
                "a valid slow active fence neither loses the original selection nor permits a shared WAL mutation");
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
        if (three)
        {
            // Delay the second copy's bootstrap. Do not retain a stale final
            // fence while the synthetic first player ignores its boat leases.
            host.Tick(host.CurrentLogicMsExternal() + 18000L);
            PumpAllClients(host, clients, 6);
            Assert(c.ReceivedSpawnOptions.Count == 1 && c.BootstrapBegins == 0 &&
                cSession.DeferredInitialSpawn.HasValue && cSession.DeferredInitialSpawn.Value.Selection.Region == 1 &&
                host.Database.LastOperationId == keyB.OpId,
                "the third player's choice survives over 30s across two progressing predecessors");
        }
        if (returning)
        {
            Assert(cSession.Stage == PeerJoinStage.WaitingScopedBootstrap && c.BootstrapBegins == 0 &&
                stored.IsStored && host.Database.LastOperationId == keyB.OpId,
                "the return may not jump the initial spawn even after its vessel mutation succeeds");
        }
        Apply(b, SceneReady(b, keyB));
        if (returning)
        {
            var keyC = BeginKey(c);
            Assert(!stored.IsStored && keyC.OpId == keyB.OpId + 1 &&
                c.ReceivedSpawnOptions.Count == 0 && cSession.DeferredReturningBootstrapOrder == 0,
                "the return restores only after the queued initial spawn joins and includes the mutation in its own cut");
            Apply(c, SceneReady(c, keyC));
        }
        else if (three)
        {
            var keyC = BeginKey(c);
            Assert(keyC.OpId == keyB.OpId + 1 &&
                host.Database.Vessels.Values.Any(v => v.OwnerCrewId == host.Database.Players[c.Identity.PlayerId].CrewId &&
                    v.IsStarterVessel && v.StarterRegion == 1),
                "the third selection commits exactly once and preserves its selected region");
            Apply(c, SceneReady(c, keyC));
        }
        Assert(host.PlayingCount == clients.Length && clients.All(client => Events(client, ScopedAuthorityOp.Resnapshot).Length == 0),
            "all exact scoped subscriptions complete without resnapshot");
    }
}
