using System;
using System.Net;
using System.Threading;
using LiteNetLib;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEmbeddedOwnerConnectData()
    {
        using (var ordinaryServer = new LiteNetLibWorldTransport())
        {
            var ordinaryProbe = new NetManager(new EventBasedNetListener());
            uint session = 0;
            ordinaryServer.PeerConnected += (id, _) => session = id;
            try
            {
                Assert(ordinaryServer.Start("127.0.0.1", 0, 1) &&
                    ordinaryProbe.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "bind normal Dedicated loopback probe");
                ordinaryProbe.Connect(new IPEndPoint(IPAddress.Loopback, ordinaryServer.BoundPort),
                    LiteNetLibWorldTransport.ConnectionKey);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (session == 0 && timer.ElapsedMilliseconds < 3000)
                {
                    ordinaryServer.PollEvents();
                    ordinaryProbe.PollEvents();
                    Thread.Sleep(3);
                }
                Assert(session != 0, "normal Dedicated transport accepts its unchanged public key");
            }
            finally { ordinaryProbe.Stop(); }
        }

        long now = 100;
        Guid profile = Guid.NewGuid();
        string key = new string('a', 64);
        var lifetime = new EmbeddedOwnerAttemptLifetime(profile, key, () => now, 10);
        var adapter = new EmbeddedOwnerConnectData(lifetime);
        var serverListener = new EventBasedNetListener();
        var clientListener = new EventBasedNetListener();
        var server = new NetManager(serverListener);
        var client = new NetManager(clientListener);
        var ordinaryClient = new NetManager(new EventBasedNetListener());
        uint serverSession = 0;
        uint ownerSession = 0;
        NetPeer ownerPeer = null, ordinaryPeer = null;
        EmbeddedOwnerRoute observed = null;
        int ordinaryRequests = 0, privateRequests = 0;
        bool deferClaim = false, observedPreClaimDrop = false;
        NetPeer announced = null;
        Action afterPrivateRequest = null;
        serverListener.ConnectionRequestEvent += request =>
        {
            string value = request.Data.GetString(64);
            if (adapter.TryHandle(request, value))
            {
                privateRequests++;
                afterPrivateRequest?.Invoke();
                return;
            }
            if (value == LiteNetLibWorldTransport.ConnectionKey)
            {
                ordinaryRequests++;
                ordinaryPeer = request.Accept();
            }
            else request.Reject();
        };
        serverListener.PeerConnectedEvent += peer =>
        {
            if (!ReferenceEquals(peer, ordinaryPeer)) announced = peer;
            if (!deferClaim && adapter.TryClaimAcceptedPeer(peer, ++serverSession, out var route))
            {
                observed = route;
                ownerPeer = peer;
                ownerSession = serverSession;
            }
        };
        serverListener.PeerDisconnectedEvent += (peer, _) =>
        {
            if (deferClaim && ReferenceEquals(announced, peer))
                observedPreClaimDrop = adapter.ObserveDisconnect(peer, 0);
            else adapter.ObserveDisconnect(peer, ownerSession);
        };
        void Until(Func<bool> done)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!done() && timer.ElapsedMilliseconds < 3000)
            {
                server.PollEvents();
                client.PollEvents();
                ordinaryClient.PollEvents();
                Thread.Sleep(3);
            }
            Assert(done(), "loopback callback did not arrive");
        }

        try
        {
            Assert(server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) &&
                client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) &&
                ordinaryClient.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0),
                "isolated loopback listeners");
            var ep = new IPEndPoint(IPAddress.Loopback, server.LocalPort);
            Assert(adapter.TryBegin(out var started, out var data), "begin owner route");
            ordinaryClient.Connect(ep, LiteNetLibWorldTransport.ConnectionKey);
            Until(() => ordinaryPeer != null && serverSession != 0);
            Assert(ownerSession == 0 && ordinaryRequests == 1, "ordinary key takes unchanged non-owner path");

            var local = client.Connect(ep, data);
            Until(() => ownerPeer != null);
            Assert(ReferenceEquals(started, observed) && ownerSession != 0 &&
                !ReferenceEquals(ordinaryPeer, ownerPeer) && !lifetime.IsOwnerPlaying &&
                !adapter.TryClaimAcceptedPeer(ordinaryPeer, ownerSession + 1, out _),
                "only exact accepted peer claims provenance; transport alone never admits owner");
            Assert(!lifetime.TryAcceptVerifiedIdentity(started, ownerSession, Guid.NewGuid(), key) &&
                lifetime.TryAcceptVerifiedIdentity(started, ownerSession, profile, key) &&
                lifetime.TryAcceptModCheck(started, ownerSession, profile, key) &&
                lifetime.TryAcceptPlaying(started, ownerSession, profile, key),
                "ordinary verified profile, mods, and readiness are still separate required cuts");
            local.Disconnect();
            Until(() => !lifetime.IsOwnerPlaying);

            Assert(adapter.TryBegin(out _, out _), "start a replacement after actual drop");
            now = 110;
            Assert(adapter.TryExpire(out var noPeer) && noPeer == null && !adapter.TryExpire(out _),
                "unclaimed lease expires with no peer to disconnect");
            Assert(adapter.TryBegin(out _, out var shortData), "replacement gets its own fresh route");
            ownerPeer = null;
            client.Connect(ep, shortData);
            Until(() => ownerPeer != null);
            now = 120;
            Assert(adapter.TryExpire(out var expired) && ReferenceEquals(expired, ownerPeer) &&
                !lifetime.IsOwnerPlaying && !adapter.TryClaimAcceptedPeer(expired, ownerSession + 1, out _),
                "expiry returns only the exact pending peer, with no route reuse");
            expired.Disconnect();
            Until(() => client.ConnectedPeersCount == 0);

            int handled = privateRequests, ordinary = ordinaryRequests;
            now = 130;
            Assert(adapter.TryBegin(out _, out var expiredData), "begin before late request");
            now = 140;
            client.Connect(ep, expiredData);
            Until(() => privateRequests == handled + 1);
            Assert(ordinaryRequests == ordinary && adapter.TryExpire(out var rejectedPeer) && rejectedPeer == null,
                "an expired matching connection is rejected privately, not downgraded to ordinary admission");

            now = 150;
            announced = null;
            afterPrivateRequest = () => now = 160;
            Assert(adapter.TryBegin(out _, out var delayedData), "begin before queued connected callback");
            client.Connect(ep, delayedData);
            Until(() => announced != null);
            afterPrivateRequest = null;
            Assert(adapter.TryExpire(out var delayedPeer) && ReferenceEquals(delayedPeer, announced) &&
                !adapter.TryClaimAcceptedPeer(announced, serverSession + 1, out _),
                "callback delivered after pre-claim expiry never receives owner route");
            delayedPeer.Disconnect();
            Until(() => client.ConnectedPeersCount == 0);

            now = 170;
            announced = null;
            NetPeer cancelledPeer = null;
            Assert(adapter.TryBegin(out var pendingRoute, out var cancelledData), "begin before queued cancellation");
            afterPrivateRequest = () =>
                Assert(adapter.TryCancel(pendingRoute, out cancelledPeer) && cancelledPeer != null,
                    "cancel owns an accepted peer even before a connected callback");
            client.Connect(ep, cancelledData);
            Until(() => announced != null);
            afterPrivateRequest = null;
            Assert(ReferenceEquals(announced, cancelledPeer) &&
                !adapter.TryClaimAcceptedPeer(announced, serverSession + 1, out _),
                "pending cancellation returns only its peer and its queued event cannot rebind");
            cancelledPeer.Disconnect();
            Until(() => client.ConnectedPeersCount == 0);

            now = 190;
            announced = null;
            deferClaim = true;
            Assert(adapter.TryBegin(out _, out var disconnectedData), "begin before queued disconnect");
            var dropping = client.Connect(ep, disconnectedData);
            Until(() => announced != null && client.ConnectedPeersCount != 0);
            dropping.Disconnect();
            Until(() => observedPreClaimDrop);
            Assert(!adapter.TryClaimAcceptedPeer(announced, serverSession + 1, out _) &&
                adapter.TryBegin(out _, out _), "observed pre-claim drop retires its exact route, allowing fresh registration");
        }
        finally
        {
            adapter.CloseGeneration()?.Disconnect();
            ordinaryClient.Stop();
            client.Stop();
            server.Stop();
        }
    }
}
