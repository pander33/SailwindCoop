using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // The client may start the scene for 15 s, load it for 60 s and catch up for 45 s.
    // The server must not give up earlier, and must free the slot soon after.
    private static void TestScopedSlowSceneLoad(string root)
    {
        foreach (int seconds in new[] { 31, 61, 124, 126 })
        {
            using var world = new ScopedUdpWorld(root, 1);
            var client = world.Clients[0];
            var key = world.Begin(client);
            world.SendReady(client, key);
            var fence = world.Fence(client);

            long granted = world.Host.CurrentLogicMsExternal();
            world.SendReady(client, key); // a repeat must not restart the clock
            world.Pump();
            world.Host.Tick(granted + seconds * 1000L);
            bool inTime = seconds * 1000L <= ScopedJoinTiming.SceneApplyMs;
            Assert(world.Host.Sessions.ById.ContainsKey(key.Session) == inTime, "scene load of " + seconds + " s: kept=" + !inTime);
            if (!inTime) continue;
            world.Apply(client, fence);
            Assert(world.Host.PlayingCount == 1 && world.Events(client, ScopedAuthorityOp.Resnapshot).Length == 0, "a slow scene still joins");
        }
    }

    // A recorded refusal changes nothing a joining player can see, so it must not cost them the load.
    private static void TestScopedJoinDuringModRefusals(string root)
    {
        using var world = new ScopedUdpWorld(root, 2);
        var host = world.Host;
        TestUdpClient actor = world.Clients[0], guest = world.Clients[1];
        var actorKey = world.Begin(actor);
        world.SendReady(actor, actorKey);
        world.Apply(actor, world.Fence(actor));
        var session = host.Sessions.ById[actorKey.Session];

        void Refuse()
        {
            ulong before = host.Database.LastOperationId;
            Assert(host.Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var bubble), "the actor has an area");
            var reply = host.Economy.TransactModWorldOperation(host.ModApi, session.PlayerId, session.NetId, bubble, 11, 1,
                new ModWorldOperationWire.Request { Id = Guid.NewGuid(), BubbleEpoch = bubble.BubbleEpoch,
                    Consumed = new[] { new ModWorldOperationWire.Item { Id = 999999, Revision = 1 } } },
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), () => true, _ => false, out var change);
            Assert(reply.Durable && change == null && host.Database.LastOperationId == before + 1, "a refusal is recorded without an effect: " + reply.Error);
        }

        var key = world.Begin(guest);
        Refuse();
        world.SendReady(guest, key);
        var fence = world.Fence(guest);
        Refuse();
        world.Apply(guest, fence);
        Assert(world.Events(guest, ScopedAuthorityOp.Resnapshot).Length == 0 && host.PlayingCount == 2, "the guest joined on the first attempt");
    }

    private static TestUdpClient NewReturningClient() => new TestUdpClient
    {
        SupportsInteractiveSpawn = true, PendingCompleteNativeConsumption = true, PendingDeckCharts = true,
        PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
            HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
            HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
        PendingGameBuild = "1.0.4",
    };

    private static void TestScopedOverlappingFinalFence(string root, bool expire = false, bool three = false)
    {
        var cfg = new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"), Port = 0, ShareMods = false, UseRealStarterWorld = true,
            CatchUpMaxLoadSeconds = expire ? 300 : 30, // keeps the older fence alive for the whole queue wait
        };
        using var udp = new LiteNetLibWorldTransport(10, 10000);
        Assert(udp.Start("127.0.0.1", 0, 4), "bind Dedicated loopback UDP");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), udp, cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        using var a = NewReturningClient();
        using var b = NewReturningClient();
        using var third = three ? NewReturningClient() : null;
        var clients = three ? new[] { a, b, third } : new[] { a, b };

        BubbleControlEnvelopeMsg[] Events(TestUdpClient client, ScopedAuthorityOp op) =>
            client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == (ushort)op).ToArray();
        void Wait(Func<bool> done) => PumpUntilAll(done, 5000, host, clients);
        ScopedJoinKey Key(TestUdpClient client)
        {
            Wait(() => client.BootstrapEnds == 1 && Events(client, ScopedAuthorityOp.JoinBegin).Length == 1);
            Assert(ScopedAuthorityWire.TryKey(Events(client, ScopedAuthorityOp.JoinBegin).Single(), out var key), "exact join cut");
            return key;
        }
        void SendReady(TestUdpClient client, ScopedJoinKey key, long tickOffset = 0L) =>
            client.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick + tickOffset });
        ScopedJoinFence Fence(TestUdpClient client, ScopedJoinKey key)
        {
            Wait(() => client.CatchUpBarriers == 3 && Events(client, ScopedAuthorityOp.JoinFence).Length == 1);
            Assert(ScopedAuthorityWire.TryFence(Events(client, ScopedAuthorityOp.JoinFence).Single(), out var fence) &&
                key.Equals(fence.Key), "catch-up receipt must still bind the exact advertised baseline");
            return fence;
        }
        void Apply(TestUdpClient client, ScopedJoinFence fence)
        {
            client.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Wait(() => Events(client, ScopedAuthorityOp.LiveGranted).Length == 1);
        }

        foreach (var client in clients)
        {
            var p = host.Database.GetOrCreatePlayer(client.Identity.PlayerId, "Returning skipper", "npc:auto|scoped");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = new Vector3(50f, 0f, 25000f);
            p.HasCompletedInitialSpawn = true;
            // Already-issued returning accounts must return without any pre-bootstrap belt mutation.
            host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(client.Identity.PlayerId)] = BitConverter.GetBytes(1u);
            client.Connect(udp.BoundPort, cfg.WorldId, "Returning skipper");
        }
        Wait(() => clients.All(c => c.Peer.ConnectionState == ConnectionState.Connected));
        foreach (var client in clients)
            client.SendHello(cfg.WorldId, "Returning skipper", host.Checkpoints.TemplateSha256);
        var keyA = Key(a);
        var keyB = Key(b);
        var keyC = three ? Key(third) : default;
        Assert(keyA.OpId == keyB.OpId && keyA.DomainRevision == keyB.DomainRevision &&
            (!three || (keyA.OpId == keyC.OpId && keyA.DomainRevision == keyC.DomainRevision)) &&
            clients.All(c => c.ReceivedSpawnOptions.Count == 0), "all accounts return without an initial spawn mutation");

        // A's Apply phase starts late relative to B's original load deadline.
        host.Tick(host.CurrentLogicMsExternal() + 20000L);
        SendReady(a, keyA);
        var fenceA = Fence(a, keyA);
        SendReady(b, keyB);
        SendReady(b, keyB, 100L); // duplicate must not replace the exact ready or re-order admission
        var waiting = host.Sessions.ById[keyB.Session];
        Wait(() => waiting.DeferredScopedSceneReady.HasValue);
        WorldClientSession thirdSession = null;
        if (three)
        {
            SendReady(third, keyC);
            thirdSession = host.Sessions.ById[keyC.Session];
            Wait(() => thirdSession.DeferredScopedSceneReady.HasValue);
        }
        PumpAllClients(host, clients, 6);
        Assert(waiting.Stage == PeerJoinStage.LoadingBootstrap && waiting.Routing.BubbleId == 0 &&
            Events(b, ScopedAuthorityOp.JoinFence).Length == 0 &&
            host.Sessions.ById[keyA.Session].Routing.BubbleEpoch == fenceA.Epoch,
            "a second ready must not join the provisional roster or invalidate the sent fence");

        host.Tick(host.CurrentLogicMsExternal() + (three ? 24000L : 11000L));
        PumpAllClients(host, clients, 6);
        Assert(host.Sessions.ById.ContainsKey(keyB.Session) && waiting.DeferredScopedSceneReady.HasValue,
            "a ready peer must not expire on its old load clock while waiting for an earlier valid fence");

        if (expire)
        {
            long enqueuedAt = waiting.DeferredScopedSceneReady.Value.EnqueuedAtMs;
            SendReady(b, keyB);
            PumpAllClients(host, clients, 6);
            Assert(waiting.DeferredScopedSceneReady.Value.EnqueuedAtMs == enqueuedAt,
                "a duplicate ready cannot renew a queued peer's budget");
            host.Tick(enqueuedAt + ScopedJoinTiming.ReadyQueueWaitMs);
            Assert(!host.Sessions.ById.ContainsKey(keyB.Session) &&
                host.Sessions.ById[keyA.Session].Routing.BubbleEpoch == fenceA.Epoch,
                "queued ready expiry removes only the waiting session, not the active fence");
            Apply(a, fenceA);
            Assert(host.PlayingCount == 1, "the older fence still applies exactly after the waiting peer is removed");
            return;
        }

        Apply(a, fenceA);
        var fenceB = Fence(b, keyB);
        Assert(fenceB.Bubble == fenceA.Bubble && fenceB.Epoch > fenceA.Epoch,
            "the second exact fence uses the route after the first admission");
        if (three)
        {
            host.Tick(host.CurrentLogicMsExternal() + 24000L);
            PumpAllClients(host, clients, 6);
            Assert(host.Sessions.ById.ContainsKey(keyC.Session) && thirdSession.DeferredScopedSceneReady.HasValue &&
                Events(third, ScopedAuthorityOp.JoinFence).Length == 0,
                "the third ready waits through two valid fences beyond the former server and client deadlines");
        }
        Apply(b, fenceB);
        if (three)
        {
            var fenceC = Fence(third, keyC);
            Assert(fenceC.Bubble == fenceB.Bubble && fenceC.Epoch == fenceB.Epoch,
                "the third exact fence is produced after the second admission on the same leader epoch");
            Apply(third, fenceC);
        }
        Assert(host.PlayingCount == clients.Length && host.Database.LastOperationId == keyA.OpId &&
            clients.All(c => Events(c, ScopedAuthorityOp.Resnapshot).Length == 0),
            "all returning accounts enter without a resnapshot or shared WAL mutation");
    }
}
