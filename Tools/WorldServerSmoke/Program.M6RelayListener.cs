using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Real signed clients, the real Relay listener and carriers, a real WorldServer. Only Steam is a fake.
    private static void M6RelayGuestsLoopback(string root, bool menuStop, bool mixed = false)
    {
        const string modId = "com.test.sailwindcoop.relay-catalog", passcode = "synthetic-relay";
        const ulong host = 76561198000040000UL;
        string ownerKey = M4LocalOwner(root, out Guid ownerId);
        var owner = IdentityCrypto.ReadExistingKeyFile(ownerKey);
        var players = new[] { owner, IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(),
            IdentityCrypto.GenerateIdentity() };
        string worlds = Path.Combine(root, "relay-worlds"), ownerPublic = IdentityCrypto.ToHex(owner.PublicKey);
        Guid world = Guid.NewGuid();
        string worldId = world.ToString("N"), directory = Path.Combine(worlds, worldId);
        var db = WorldDatabase.CreateDefault(worldId);
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        EmbeddedWorldOrigin.RecordNew(db, ownerId, ownerPublic);
        var boat = db.Vessels.Values.Single(v => v.PrefabIndex == 101);
        foreach (var player in players)
        {
            var profile = db.GetOrCreatePlayer(player.PlayerId, "Relay sailor", "npc:auto|scoped");
            profile.SupportKind = SupportAnchorKind.Vessel;
            profile.SupportVesselId = boat.VesselId;
            profile.SupportBoatIndex = boat.BoatIndex;
            profile.SupportPos = Vector3.zero;
            profile.HasCompletedInitialSpawn = true;
            if (mixed) profile.Currencies[0] = 100;
        }
        using (var writer = new CheckpointWriter(directory))
        {
            writer.AcquireWorldLock();
            writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
            writer.EnsureTemplate();
            writer.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        File.WriteAllText(Path.Combine(directory, "server.config.json"), new ServerConfig
        {
            WorldId = worldId, WorldDirectory = ".", Port = 0, MaxClients = mixed ? 4 : 3,
            RequireScopedAuthorityV1 = true, Passcode = passcode, ShareMods = false
        }.ToJson());
        string plugins = Path.Combine(root, "relay-plugins"), inert = Path.Combine(plugins, "Fixture.dll");
        Directory.CreateDirectory(plugins);
        File.WriteAllText(inert, "Inert fixture catalog data; never loaded.");

        using var candidate = new EmbeddedStartCandidates();
        Assert(candidate.TryPrepare(directory, PlayableWorldSelection.ForOwnedWorld(
                EmbeddedOwnedWorld.SelectCurrent(worlds, world, ownerKey)), out var ticket) && candidate.TryOpen(ticket) &&
            candidate.TryPrepareOwnerCatalog(ticket, catalog => catalog.ConfigureExplicitHostPlugins(plugins,
                () => new List<LoadedPlugin> { new LoadedPlugin { Guid = modId, Version = "1.0", Name = "Inert fixture", Location = inert } },
                () => Array.Empty<string>(), () => false)), "open the owned world");
        Assert(candidate.TryBindOwnerLoopbackWithLocalGuests(ticket, ownerId, ownerPublic, out int port, out var admission),
            "bind a temporary port");

        var steam = new FakeRelaySteam(host);
        var lifetime = new EmbeddedRelayLifetime();
        EmbeddedRelayLifetime.OwnerPermit permit = null;
        Assert(candidate.TryObserveBoundSocket(ticket, port, out var socketOpen), "observe the socket");
        Assert(lifetime.TryStage(ticket, socketOpen, () => candidate.CanAcceptEmbeddedRelayGuests(ticket),
            () => EmbeddedRelayAdapter.ForLoopbackWorld(new IPEndPoint(IPAddress.Loopback, port), 0), out var attempt), "stage");
        var directSources = new Dictionary<int, IPAddress>();
        bool allowDirect = mixed;
        var sources = new SailwindCoop.Runtime.EmbeddedRelayGuestSources(lifetime, attempt, socketOpen,
            () => allowDirect, route => steam.Friends.Contains(route.Account));
        Assert(admission.TryInstallGuestSourceClassifier(ticket, (IPAddress address, int source, out EmbeddedGuestAdmission.GuestTransportLease lease) =>
        {
            // Keep every real socket on loopback. Substitute only the *source address* for the two
            // direct clients of this fixture. The real classifier, WorldServer and packets are unchanged.
            if (IPAddress.IsLoopback(address) && directSources.TryGetValue(source, out var simulated)) address = simulated;
            return sources.Classify(address, source, out lease);
        }), "ordinary guest classification");
        using var listener = RelayHostListener.Open(steam, lifetime, attempt, () => permit);
        Assert(listener != null, "listen");

        var guests = new List<FakeRelayGuest>();
        TestUdpClient Client(ClientIdentity identity) => new TestUdpClient(identity)
        {
            SupportsInteractiveSpawn = true, PendingGameBuild = "1.0.6",
            PendingNativeDomains = NativeDomainContract.All, PendingDeckCharts = true, PendingCompleteNativeConsumption = true,
            PendingPasscode = passcode, AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
            PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1
        };
        void Start(TestUdpClient client)
        {
            client.Net.IPv6Enabled = false;
            Assert(client.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "client socket");
        }
        void Tick()
        {
            Assert(listener.Poll(), "the listener lives as long as Steam");
            lifetime.PumpToWorld(attempt);
            Assert(candidate.TryPollOwner(ticket, () => true), "the same world");
            lifetime.FlushToGuests(attempt);
            foreach (var guest in guests) guest.Tick();
        }
        void Wait(TestUdpClient client, Func<bool> done, string phase)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && !client.WasDisconnected && clock.ElapsedMilliseconds < 8000)
            {
                Tick();
                client.Net.PollEvents();
                System.Threading.Thread.Sleep(3);
            }
            Assert(done(), phase + " did not complete (" + client.LastRejectReason + ").");
        }
        ScopedJoinKey Join(TestUdpClient client, string label, Action beforeProceed = null) =>
            M4SignedLoopbackJoin(client, worldId, modId, label, Wait, beforeProceed);
        ScopedJoinKey PublishOwner(TestUdpClient client, object link, long generation)
        {
            Start(client);
            int source = client.Net.LocalPort;
            bool Carrier() => client.Net.IsRunning && client.Net.LocalPort == source && !client.WasDisconnected;
            Assert(admission.TryArmOwner(ticket, link, generation, source, Carrier), "reserve the owner's seat");
            client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port), LiteNetLibWorldTransport.ConnectionKey);
            var scope = Join(client, "Owner " + generation);
            bool Published() => Carrier() && candidate.MatchesOwnerRoute(ticket, port, source, ownerId, worldId, client.AssignedNetId, scope);
            Assert(admission.TryPublishOwner(ticket, link, generation, client.AssignedNetId, scope, Published) &&
                lifetime.TryConfirmPublishedOwner(attempt, generation, Published, out permit), "publish the owner");
            return scope;
        }
        FakeRelayGuest Dial(TestUdpClient client, ulong account)
        {
            Start(client);
            var guest = new FakeRelayGuest(steam, client, account);
            guests.Add(guest);
            Wait(client, () => client.Peer != null || guest.Ended, "Steam connection");
            return guest;
        }

        void Direct(TestUdpClient client, string address)
        {
            Start(client);
            directSources.Add(client.Net.LocalPort, IPAddress.Parse(address));
            client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port), LiteNetLibWorldTransport.ConnectionKey);
        }

        using var a = Client(owner);
        var firstLink = new object();
        var firstScope = PublishOwner(a, firstLink, 1);

        // Access ends while the guest compares mods. WorldServer never accepts that guest.
        using (var revoked = Client(players[3]))
        {
            var guest = Dial(revoked, host + 3);
            Wait(revoked, () => revoked.Peer.ConnectionState == ConnectionState.Connected, "revoked guest connection");
            revoked.SendHello(worldId, "Revoked", "", autoCacheBypass: false);
            Wait(revoked, () => revoked.ReceivedAll.OfType<ModManifestMsg>().Any(), "mod comparison");
            steam.Friends.Remove(host + 3);
            revoked.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            Wait(revoked, () => revoked.WasDisconnected, "refusal");
            Assert(revoked.AssignedNetId == 0 && revoked.LastRejectReason == RejectReason.SessionLocked &&
                !revoked.ReceivedAll.OfType<HelloExtAckMsg>().Any(m => m.Mode != 0), "the changed rule applies before admission");
            guest.Leave();
            steam.Friends.Add(host + 3);
        }

        if (mixed)
        {
            // Changing direct admission while a guest compares mods must not publish that guest.
            using var paused = Client(players[3]);
            Direct(paused, "192.0.2.31");
            Wait(paused, () => paused.Peer.ConnectionState == ConnectionState.Connected, "direct at mod comparison");
            paused.SendHello(worldId, "Pending direct", "", autoCacheBypass: false);
            Wait(paused, () => paused.ReceivedAll.OfType<ModManifestMsg>().Any(), "direct signed manifest");
            allowDirect = false;
            paused.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            Wait(paused, () => paused.WasDisconnected, "withdrawn direct admission");
            Assert(paused.AssignedNetId == 0 && paused.LastRejectReason == RejectReason.SessionLocked,
                "changed direct policy was applied before publication");
            directSources.Remove(paused.Net.LocalPort);
            allowDirect = true;
        }

        using var b = Client(players[1]);
        if (mixed)
        {
            steam.SignedOut = true;
            var unavailable = steam.Dial(host + 1);
            Tick();
            Assert(!listener.Current && unavailable.Link == RelayLink.Ended, "offline Steam cannot accept a new Relay guest");
            Direct(b, "10.0.0.21");
        }
        else Dial(b, host + 1);
        // Temporary loss of Steam neither opens another route nor blocks an explicitly allowed direct guest.
        var bScope = Join(b, mixed ? "Direct guest B" : "Relay guest B");
        steam.SignedOut = false;
        using var distant = mixed ? Client(players[4]) : null;
        ScopedJoinKey distantScope = default;
        if (mixed)
        {
            Direct(distant, "192.0.2.22");
            distantScope = Join(distant, "Direct guest from another network");
        }
        using var c = Client(players[2]);
        var cGuest = Dial(c, host + 2);
        var cScope = Join(c, "Relay guest C");
        Assert(b.AssignedNetId != c.AssignedNetId && bScope.Session != cScope.Session && !b.WasDisconnected && !a.WasDisconnected,
            "distinct guests play beside the owner");
        if (mixed)
        {
            var server = (WorldServerHost)typeof(EmbeddedStartCandidates).GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(candidate);
            var all = new[] { a, b, distant, c };
            var scopes = new[] { firstScope, bScope, distantScope, cScope };
            Assert(server.PlayingCount == 4 && server.Database.WorldId == worldId &&
                scopes.Select(x => x.Session).Distinct().Count() == 4 &&
                scopes.All(x => x.WorldEpoch == firstScope.WorldEpoch) &&
                all.All(x => server.Sessions.ByNetId[x.AssignedNetId].PlayerId == x.Identity.PlayerId &&
                    server.Sessions.ByNetId[x.AssignedNetId].Routing.IsPlaying),
                "two direct paths and a Relay path share the same world, playing roster and distinct actors");
            M6MixedHandTransfer(b, c, distant, server, Wait);
        }

        void RefuseFull(string when)
        {
            using var extra = Client(players[3]);
            var guest = Dial(extra, host + 3);
            Wait(extra, () => extra.WasDisconnected, when);
            Assert(extra.AssignedNetId == 0 && extra.LastRejectReason == RejectReason.ServerFull, when + ": " + extra.LastRejectReason);
            guest.Leave();
        }
        RefuseFull("a full world refuses another Relay guest");

        // The owner's link is lost in the full world and returns. No guest gets the owner's seat.
        permit = null;
        admission.RetireOwner(ticket, firstLink, 1);
        using (var early = Client(players[3]))
        {
            Start(early);
            var guest = new FakeRelayGuest(steam, early, host + 3);
            guests.Add(guest);
            Tick();
            Assert(guest.Ended && early.Peer == null, "no new route while the owner is away");
            guest.Leave();
        }
        using var again = Client(owner);
        var second = PublishOwner(again, new object(), 2);
        Wait(again, () => { a.Net.PollEvents(); return a.WasDisconnected; }, "the old owner connection ends");
        for (int i = 0; i < 20; ++i) { Tick(); b.Net.PollEvents(); c.Net.PollEvents(); again.Net.PollEvents(); }
        distant?.Net.PollEvents();
        Assert(!again.WasDisconnected && !b.WasDisconnected && !c.WasDisconnected && distant?.WasDisconnected != true &&
            second.Session != bScope.Session,
            "the owner has one connection again and both guests kept theirs");
        RefuseFull("the owner's return does not free a guest seat");

        // B leaves. C returns before Steam or WorldServer noticed the end of C's old route.
        b.Peer.Disconnect();
        Wait(b, () => b.WasDisconnected, "B leaves");
        using var cAgain = Client(players[2]);
        guests.Remove(cGuest);
        Dial(cAgain, host + 2);
        var cNew = Join(cAgain, "Relay guest C again");
        steam.Hint(cGuest.HostHandle);
        for (int i = 0; i < 20; ++i) { Tick(); cAgain.Net.PollEvents(); again.Net.PollEvents(); }
        distant?.Net.PollEvents();
        Assert(cNew.Session != cScope.Session && !cAgain.WasDisconnected && !again.WasDisconnected && distant?.WasDisconnected != true,
            "a late end of the old route does not touch the new session");

        // The world stops. "Save and stop" drains it first; every other stop drains inside the release.
        steam.LoseUnreliable = true;
        cAgain.Peer.Send(new byte[] { 255 }, DeliveryMethod.ReliableOrdered); // Still on its way.
        cAgain.Net.TriggerUpdate();
        System.Threading.Thread.Sleep(30);
        if (menuStop)
        {
            object server = typeof(EmbeddedStartCandidates).GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(candidate);
            var stop = candidate.GetMenuStopTarget(ticket);
            object[] save = { true, null, null };
            Assert(stop.TryPrepare() && (bool)typeof(WorldServerHost).GetMethod("TrySaveAndDrainForMenu",
                BindingFlags.Instance | BindingFlags.NonPublic).Invoke(server, save) && stop.HasConfirmedDrain, "final save: " + save[2]);
            Assert(!candidate.CanAcceptEmbeddedRelayGuests(ticket) && !candidate.TryPollOwner(ticket, () => true), "a drained world admits and polls nobody");
        }
        permit = null;
        bool departed = false;
        Assert(candidate.TryCancel(ticket, () =>
        {
            Assert(socketOpen(), "the world's socket is still open for the farewell");
            Assert(listener.Current, "still the listener of this world");
            listener.BeginDeparture();
            Assert(!listener.Current, "no guest or invitation from here on");
            lifetime.FlushDeparture(attempt);
            Assert(listener.CloseGuests(), "the last data needs the listen socket");
            lifetime.RetireTicket(ticket);
            departed = true;
        }) && departed && !socketOpen(), "stop the world");
        var late = steam.Dial(host + 1);
        Assert(listener.PollDeparture() && late.Link == RelayLink.Ended && steam.ListenCloses == 0, "nobody new while it departs");
        var goodbye = Stopwatch.StartNew();
        while (!(cAgain.ReceivedFinalServerDrain && again.ReceivedFinalServerDrain && (distant?.ReceivedFinalServerDrain ?? true)) &&
            goodbye.ElapsedMilliseconds < 5000)
        {
            foreach (var guest in guests) guest.Tick();
            cAgain.Net.PollEvents();
            again.Net.PollEvents();
            distant?.Net.PollEvents();
            System.Threading.Thread.Sleep(3);
        }
        Assert(again.ReceivedFinalServerDrain, "the owner hears why the world ends");
        Assert(cAgain.ReceivedFinalServerDrain && (distant?.ReceivedFinalServerDrain ?? true),
            "Relay and direct guests hear the same final drain");
        listener.DepartureMs = 0;
        Assert(!listener.PollDeparture(), "the wait is over");
        listener.Dispose();
        listener.Dispose();
        Assert(steam.Faults.Count == 0 && steam.OpenHostEnds == 0 && steam.ListenCloses == 1 && steam.Disposed == 1,
            "native handles: " + string.Join("; ", steam.Faults) + " open " + steam.OpenHostEnds);
    }

    // The host's side of a fake Steam network. A connection has one record for both ends.
    private sealed class FakeRelaySteam : IRelaySockets
    {
        internal sealed class Pipe
        {
            internal uint Host;
            internal ulong Guest;
            internal long Stamp = -1;
            internal RelayLink Link = RelayLink.Connecting;
            internal readonly Queue<byte[]> ToHost = new Queue<byte[]>(), ToGuest = new Queue<byte[]>();
        }

        internal readonly HashSet<ulong> Friends = new HashSet<ulong>();
        internal readonly List<string> Faults = new List<string>();
        internal int ListenCloses, Disposed;
        internal bool LoseUnreliable, SignedOut;
        private readonly ulong _account;
        private readonly List<Pipe> _lingering = new List<Pipe>();
        private readonly Dictionary<uint, Pipe> _pipes = new Dictionary<uint, Pipe>();
        private Action<uint> _hint;
        private uint _next = 10;

        internal FakeRelaySteam(ulong host)
        {
            _account = host;
            for (ulong i = 1; i <= 3; ++i) Friends.Add(host + i);
        }

        internal int OpenHostEnds => _pipes.Count;
        internal void Hint(uint handle) => _hint(handle);
        internal Pipe Dial(ulong guest)
        {
            var pipe = new Pipe { Host = ++_next, Guest = guest };
            _pipes.Add(pipe.Host, pipe);
            _hint(pipe.Host);
            return pipe;
        }

        public bool Alive => Disposed == 0;
        public ulong Account => SignedOut ? 0UL : _account;
        public bool IsFriend(ulong account) => Friends.Contains(account);
        public uint Listen(int virtualPort, Action<uint> hint) { _hint = hint; return 5; }
        public uint Dial(ulong account, int virtualPort) => 0;
        public bool TryInfo(uint handle, out RelayLinkInfo info)
        {
            info = default;
            if (!_pipes.TryGetValue(handle, out var pipe)) return false;
            info = new RelayLinkInfo { Link = pipe.Link, Account = pipe.Guest, Listen = 5, Stamp = pipe.Stamp };
            return true;
        }
        public bool TryStamp(uint handle, long stamp) { _pipes[handle].Stamp = stamp; return true; }
        public bool Accept(uint handle) { _pipes[handle].Link = RelayLink.Connected; return true; }
        public EmbeddedRelaySendResult Send(uint handle, byte[] datagram, int length, bool reliable)
        {
            var pipe = _pipes[handle];
            if (pipe.Link != RelayLink.Connected) return EmbeddedRelaySendResult.ConnectionLost;
            if (reliable || !LoseUnreliable) pipe.ToGuest.Enqueue(datagram.AsSpan(0, length).ToArray());
            return EmbeddedRelaySendResult.Sent;
        }
        public int Receive(uint handle, long stamp, RelayDatagram sink)
        {
            if (!_pipes.TryGetValue(handle, out var pipe) || pipe.Stamp != stamp) return -1;
            int taken = 0;
            for (; taken < 8 && pipe.ToHost.Count > 0; ++taken)
            {
                byte[] data = pipe.ToHost.Dequeue();
                var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                try { sink(pin.AddrOfPinnedObject(), data.Length); }
                finally { pin.Free(); }
            }
            return taken;
        }
        public void Close(uint handle)
        {
            if (!_pipes.Remove(handle, out var pipe)) { Faults.Add("closed twice: " + handle); return; }
            pipe.Link = RelayLink.Ended;
            _lingering.Add(pipe);
        }
        public void CloseListen(uint socket)
        {
            ListenCloses++;
            foreach (var pipe in _lingering) pipe.ToGuest.Clear(); // Accepted connections end "ungracefully".
        }
        public void Dispose() => Disposed++;
    }

    // A guest's machine: the plugin's own carrier between its loopback client and Steam.
    private sealed class FakeRelayGuest
    {
        private readonly FakeRelaySteam.Pipe _pipe;
        private readonly TestUdpClient _client;
        private readonly EmbeddedRelayClient _relay = EmbeddedRelayClient.ForBoundLocalClient();
        private readonly EmbeddedRelayClient.Attempt _attempt;
        private readonly object _native = new object();
        private EmbeddedRelayClient.Binding _binding;

        internal bool Ended => _pipe.Link == RelayLink.Ended;
        internal uint HostHandle => _pipe.Host;

        internal FakeRelayGuest(FakeRelaySteam steam, TestUdpClient client, ulong account)
        {
            _client = client;
            Assert(EmbeddedSteamRelayTarget.TryCreate(steam.Account, RelaySockets.VirtualPort, out var target) &&
                _relay.TryBegin(target, new IPEndPoint(IPAddress.Loopback, client.Net.LocalPort), null,
                    () => client.Net.IsRunning, (_, _) => { }, out _attempt), "guest attempt");
            _pipe = steam.Dial(account);
        }

        internal void Tick()
        {
            if (_binding == null && _pipe.Link == RelayLink.Connected)
            {
                Assert(_relay.TryBind(_attempt, _native, 1, _attempt.Target.Account, () => true, (data, length) =>
                {
                    if (_pipe.Link != RelayLink.Connected) return EmbeddedRelaySendResult.Dropped;
                    _pipe.ToHost.Enqueue(data.AsSpan(0, length).ToArray());
                    return EmbeddedRelaySendResult.Sent;
                }, out _binding) && _relay.TryGetLoopbackEndpoint(_binding, out _), "guest carrier");
                _relay.TryGetLoopbackEndpoint(_binding, out var endpoint);
                _client.Peer = _client.Net.Connect(endpoint, LiteNetLibWorldTransport.ConnectionKey);
            }
            if (_binding == null) return;
            while (_pipe.ToGuest.Count > 0)
            {
                byte[] data = _pipe.ToGuest.Dequeue();
                var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                try { _relay.FromSteam(_binding, _native, 1, pin.AddrOfPinnedObject(), data.Length); }
                finally { pin.Free(); }
            }
            _relay.Pump(_binding);
        }

        internal void Leave() { if (!Ended) _pipe.Link = RelayLink.Ended; _relay.Stop(_attempt); _binding = null; }
    }
}
