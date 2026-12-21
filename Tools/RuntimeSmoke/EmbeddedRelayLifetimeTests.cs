using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using SailwindCoop.Net;

// Managed controller-like owner/ACL inputs and two fake I/O edges. No actual
// EmbeddedHostController, WorldServer, Steam SDK, or sockets are instantiated.
internal static class EmbeddedRelayLifetimeTests
{
    private sealed class Client : IEmbeddedRelayPeer
    {
        public ulong Account { get; }
        public uint Handle { get; }
        internal readonly List<byte> Sent = new List<byte>();
        internal Client(ulong account, uint handle) { Account = account; Handle = handle; }
        public bool TrySendUnreliable(byte[] datagram) { Sent.Add(datagram[0]); return true; }
    }

    private sealed class Loopback : IEmbeddedWorldDatagrams
    {
        public IPEndPoint LocalEndpoint { get; }
        internal readonly List<byte> Sent = new List<byte>();
        internal readonly Queue<byte> Replies = new Queue<byte>();
        internal int Closes;
        internal Loopback(int port) { LocalEndpoint = new IPEndPoint(IPAddress.Loopback, port); }
        public bool TrySend(byte[] bytes) { Check(Closes == 0, "send on closed port"); Sent.Add(bytes[0]); return true; }
        public bool TryRead(byte[] buffer, out int length)
        {
            Check(Closes == 0, "read on closed port");
            length = 0;
            if (Replies.Count == 0) return false;
            buffer[0] = Replies.Dequeue(); length = 1; return true;
        }
        internal Action Closing;
        public void Dispose()
        {
            Closes++;
            Closing?.Invoke();
        }
    }

    private sealed class Scenario
    {
        internal readonly EmbeddedRelayLifetime Gate;
        internal readonly object Ticket;
        internal readonly List<Loopback> Ports = new List<Loopback>();
        internal EmbeddedRelayLifetime.Attempt Attempt;
        internal EmbeddedRelayLifetime.OwnerPermit Permit;
        internal bool Alive = true, Allows = true, Playing;
        internal int Factories;
        internal Action Opening, Creating;
        private int _port = 21500;

        internal Scenario(EmbeddedRelayLifetime gate = null, object ticket = null)
        {
            Gate = gate ?? new EmbeddedRelayLifetime();
            Ticket = ticket ?? new object();
            Check(Gate.TryStage(Ticket, () => Alive, () => Allows, CreateAdapter, out Attempt), "stage exact world");
        }

        private EmbeddedRelayAdapter CreateAdapter()
        {
            Factories++;
            Creating?.Invoke();
            return new EmbeddedRelayAdapter(() =>
            {
                var socket = new Loopback(++_port);
                Ports.Add(socket);
                Opening?.Invoke();
                return socket;
            }, () => 0);
        }

        internal bool Publish(long generation) => Gate.TryConfirmPublishedOwner(Attempt, generation, () => Playing, out Permit);

        internal EmbeddedRelayAdapter.Binding Register(Client client, EmbeddedRelayAdapter.Binding old = null)
        {
            Check(Gate.TryRegisterGuest(Permit, client, old, Allowed, out var route), "register exact guest");
            return route;
        }

        internal void Pump()
        {
            Gate.PumpToWorld(Attempt);
            Gate.FlushToGuests(Attempt);
        }
    }

    internal static void Run(Action<string, Action> test)
    {
        EmbeddedRelayClientTests.Run(test);
        EmbeddedRelayGuestRouteTests.Run(test);
        test("M6 lifetime: staging is lazy and only a published owner enables guest offers", Pending);
        test("M6 lifetime: owner reconnect preserves lease on existing guests and rejects stale permits", OwnerRefresh);
        test("M6 lifetime: lock and per-connection policy do not open ports or close current guests", Policy);
        test("M6 lifetime: policy reentry during UDP allocation cannot replace the old route", ReentrantBind);
        test("M6 lifetime: terminal cleanup and stale callbacks cannot reach successor world", Terminal);
        test("M6 lifetime: reentrant stage and stop wait for both routes, even if a port throws", TerminalReentry);
        test("M6 lifetime: aborted adapter creation and off-thread calls are inert", Ownership);
        test("M6 lifetime: reentrant health/access queries cannot grant or kill a world", ReentrantObservation);
    }

    private static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }
    private static bool Allowed() => true;
    private static bool Refused() => false;

    private static void Pending()
    {
        var f = new Scenario(); var g = f.Gate; var guest = new Client(21, 8);
        Check(f.Factories == 0 && !g.MayAdvertise(null) && !f.Publish(1) &&
            !g.TryRegisterGuest(f.Permit, guest, null, Allowed, out _) &&
            g.ClassifySource(f.Attempt, new IPEndPoint(IPAddress.Loopback, 7777), out _) == EmbeddedRelayOrigin.Unavailable,
            "a live pending world has no relay routes, origin, or advertisement");
        f.Pump();
        Check(f.Factories == 0 && f.Ports.Count == 0, "no I/O while pending");
        f.Playing = true;
        Check(f.Publish(1) && g.MayAdvertise(f.Permit) && f.Factories == 1 && f.Ports.Count == 0,
            "an exact publication permits work, but activation alone opens no UDP endpoint");
        var first = f.Register(guest);
        var other = new Client(22, 9); var second = f.Register(other);
        Check(first.Port != second.Port &&
            g.FromGuest(f.Attempt, first, guest, new byte[] { 1 }, 1) &&
            g.FromGuest(f.Attempt, second, other, new byte[] { 2 }, 1), "two distinct ingress leases");
        f.Ports[0].Replies.Enqueue(3); f.Ports[1].Replies.Enqueue(4);
        f.Pump();
        Check(f.Ports[0].Sent.SequenceEqual(new byte[] { 1 }) && f.Ports[1].Sent.SequenceEqual(new byte[] { 2 }) &&
            guest.Sent.SequenceEqual(new byte[] { 3 }) && other.Sent.SequenceEqual(new byte[] { 4 }),
            "exact bidirectional isolation through the real managed adapter");
        g.Stop(f.Attempt);
    }

    private static void OwnerRefresh()
    {
        var f = new Scenario { Playing = true }; var g = f.Gate;
        Check(f.Publish(10), "publish local owner");
        var oldPermit = f.Permit; var p = new Client(27, 4); var first = f.Register(p);
        f.Playing = false;
        Check(!g.MayAdvertise(oldPermit) && !g.TryRegisterGuest(oldPermit, p, first, Allowed, out _) &&
            g.FromGuest(f.Attempt, first, p, new byte[] { 2 }, 1), "owner loss blocks new entries, not the existing data plane");
        f.Pump();
        f.Playing = true;
        Check(!g.MayAdvertise(oldPermit) && !f.Publish(10) && f.Publish(11) && g.MayAdvertise(f.Permit) &&
            !g.WithdrawOwner(oldPermit) && f.Factories == 1 && f.Ports[0].Closes == 0,
            "an old join cannot reauthorize itself or withdraw the new owner, and the adapter stays the same");
        var newer = new Client(27, 4);
        var fresh = f.Register(newer, first);
        Check(fresh.Generation > first.Generation && fresh.Port != first.Port && f.Ports[0].Closes == 1 &&
            g.ClassifySource(f.Attempt, f.Ports[0].LocalEndpoint, out _) == EmbeddedRelayOrigin.Retired &&
            !g.FromGuest(f.Attempt, first, p, new byte[] { 7 }, 1) && !g.RetireGuest(f.Attempt, first),
            "old UDP provenance and delayed Steam callbacks stay fenced across owner reconnect");
        g.Stop(f.Attempt);
    }

    private static void Policy()
    {
        var f = new Scenario { Playing = true }; var g = f.Gate;
        Check(f.Publish(1), "initial published owner");
        var p = new Client(15, 2); var key = f.Register(p);
        var other = new Client(16, 3);
        Check(!g.TryRegisterGuest(f.Permit, other, null, Refused, out _) && f.Ports.Count == 1,
            "exact connection policy rejection happens before any allocation");
        f.Allows = false;
        Check(!g.MayAdvertise(f.Permit) && !g.TryRegisterGuest(f.Permit, other, null, Allowed, out _) &&
            g.ClassifySource(f.Attempt, f.Ports[0].LocalEndpoint, out var resolved) == EmbeddedRelayOrigin.Current &&
            ReferenceEquals(resolved, key), "locking keeps route provenance but blocks new registrations and announcements");
        f.Ports[0].Replies.Enqueue(8);
        f.Pump();
        Check(p.Sent.SequenceEqual(new byte[] { 8 }) && f.Ports[0].Closes == 0 && f.Ports.Count == 1,
            "locking leaves a connected guest alone");
        f.Allows = true;
        Check(g.MayAdvertise(f.Permit), "unlock may resume only the same live proved route");
        g.Stop(f.Attempt);
    }

    private static void ReentrantBind()
    {
        var f = new Scenario { Playing = true }; var g = f.Gate;
        Check(f.Publish(1), "owner before old guest");
        var p = new Client(18, 19);
        var old = f.Register(p); var next = new Client(18, 19);
        bool individual = true;
        f.Opening = () => individual = false;
        Check(!g.TryRegisterGuest(f.Permit, next, old, () => individual, out _) &&
            f.Ports.Count == 2 && f.Ports[0].Closes == 0 && f.Ports[1].Closes == 1 &&
            g.ClassifySource(f.Attempt, f.Ports[0].LocalEndpoint, out var exact) == EmbeddedRelayOrigin.Current &&
            ReferenceEquals(exact, old), "withdrawal during port allocation closes only the tentative port");
        f.Opening = () => g.WithdrawOwner(f.Permit);
        Check(!g.TryRegisterGuest(f.Permit, next, old, Allowed, out _) && f.Ports[0].Closes == 0 &&
            f.Ports[2].Closes == 1 && !g.MayAdvertise(f.Permit), "explicit owner loss before commit preserves the previous guest");
        Check(g.FromGuest(f.Attempt, old, p, new byte[] { 9 }, 1), "old lawful route remains usable");
        f.Pump();
        f.Opening = null;
        Check(f.Publish(2), "fresh exact owner and policy");
        bool revokedDuringClose = false;
        f.Ports[0].Closing = () => revokedDuringClose = g.WithdrawOwner(f.Permit);
        Check(!g.TryRegisterGuest(f.Permit, next, old, Allowed, out _) && revokedDuringClose &&
            f.Ports[0].Closes == 1 && f.Ports[3].Closes == 1 && !g.MayAdvertise(f.Permit) &&
            g.ClassifySource(f.Attempt, f.Ports[3].LocalEndpoint, out _) != EmbeddedRelayOrigin.Current &&
            !g.FromGuest(f.Attempt, old, p, new byte[] { 10 }, 1),
            "withdrawal during old Dispose prevents new publication without reviving the old route");
        Check(f.Publish(3), "new owner can bind again after the interrupted replacement");
        var installed = f.Register(next);
        Check(installed.Generation > old.Generation && f.Ports[0].Closes == 1 &&
            f.Ports[0].Sent.SequenceEqual(new byte[] { 9 }), "only the next verified generation is returned");
        g.Stop(f.Attempt);
    }

    private static void Terminal()
    {
        var first = new Scenario { Playing = true }; var g = first.Gate;
        Check(first.Publish(1), "first owner");
        var a = new Client(19, 20); var route = first.Register(a);
        first.Ports[0].Replies.Enqueue(7);
        first.Alive = false; // M3 failure/disposal, not a guest departure.
        Check(!g.MayAdvertise(first.Permit) && first.Ports[0].Closes == 1 && !g.RetireTicket(first.Ticket),
            "lost world lease revokes every carrier once");
        var next = new Scenario(g) { Playing = true };
        Check(next.Publish(1), "independent successor starts its own generation");
        var b = new Client(19, 20); var fresh = next.Register(b);
        Check(!g.RetireTicket(first.Ticket) && !g.TryRegisterGuest(first.Permit, a, null, Allowed, out _) &&
            !g.FromGuest(first.Attempt, route, a, new byte[] { 8 }, 1) && !g.RetireGuest(next.Attempt, route) &&
            g.ClassifySource(first.Attempt, first.Ports[0].LocalEndpoint, out _) == EmbeddedRelayOrigin.Unavailable,
            "old world callbacks never resurrect or remove a successor even with reused native labels");
        Check(g.FromGuest(next.Attempt, fresh, b, new byte[] { 9 }, 1), "successor still carries bytes");
        next.Pump();
        Check(next.Ports[0].Sent.SequenceEqual(new byte[] { 9 }) && a.Sent.Count == 0,
            "pending old world reply was not forwarded");
        Check(g.RetireTicket(next.Ticket) && !g.Stop(next.Attempt), "explicit scope cancellation is single-use");
        Check(next.Ports[0].Closes == 1 && first.Ports[0].Closes == 1 &&
            !g.TryStage(first.Ticket, Allowed, Allowed, () => throw new Exception("old creator"), out _) &&
            !g.TryStage(next.Ticket, Allowed, Allowed, () => throw new Exception("old creator"), out _),
            "stop/cancel is terminal for a previously seen ticket even after a second world closed");
    }

    private static void TerminalReentry()
    {
        var old = new Scenario { Playing = true }; var g = old.Gate;
        Check(old.Publish(1), "old host has a published owner");
        var first = new Client(23, 24); var second = new Client(25, 26);
        var firstRoute = old.Register(first); var secondRoute = old.Register(second);
        Check(g.FromGuest(old.Attempt, secondRoute, second, new byte[] { 70 }, 1), "one queued ingress before shutdown");
        old.Ports[0].Replies.Enqueue(71);
        var nextTicket = new object();
        bool staged = false, stopped = false, revoked = false;
        int callbacks = 0, rejectedDatagrams = 0;
        var injected = new InvalidOperationException("supplied loopback disposal failed");
        void AttemptReentry()
        {
            callbacks++;
            staged |= g.TryStage(nextTicket, Allowed, Allowed, () => throw new Exception("candidate must stay dormant"), out _);
            stopped |= g.Stop(old.Attempt);
            revoked |= g.RetireTicket(old.Ticket);
            if (!g.FromGuest(old.Attempt, firstRoute, first, new byte[] { 72 }, 1)) rejectedDatagrams++;
        }

        old.Ports[0].Closing = () => { AttemptReentry(); throw injected; };
        old.Ports[1].Closing = AttemptReentry;
        Exception observed = null;
        try { g.Stop(old.Attempt); }
        catch (InvalidOperationException failure) { observed = failure; }
        old.Pump();
        Check(ReferenceEquals(injected, observed) && callbacks == 2 && !staged && !stopped && !revoked && rejectedDatagrams == 2 &&
            old.Ports.All(x => x.Closes == 1 && x.Sent.Count == 0) && first.Sent.Count == 0 && second.Sent.Count == 0,
            "both exact resources released once, including the one following a throwing callback; old queues cannot send");

        var next = new Scenario(g, nextTicket) { Playing = true };
        Check(next.Publish(1), "the same successor ticket can be explicitly recognized after the failed cleanup returns");
        var guest = new Client(23, 24);
        var current = next.Register(guest);
        Check(!g.Stop(old.Attempt) && !g.RetireTicket(old.Ticket) && g.MayAdvertise(next.Permit) &&
            g.FromGuest(next.Attempt, current, guest, new byte[] { 73 }, 1), "late stop is exact and cannot close the successor");
        next.Pump();
        Check(next.Ports[0].Sent.SequenceEqual(new byte[] { 73 }) &&
            g.Stop(next.Attempt) && !g.Stop(next.Attempt) && next.Ports[0].Closes == 1, "successor retires on its own exact stop only");
    }

    private static void ReentrantObservation()
    {
        var g = new EmbeddedRelayLifetime();
        var ticket = new object();
        EmbeddedRelayLifetime.OwnerPermit permit = null;
        bool nested = false, observe = false, withdraw = false, withdrew = false;
        int reads = 0;
        bool WorldAlive()
        {
            if (observe)
            {
                reads++;
                nested |= g.MayAdvertise(permit);
            }
            return true;
        }
        bool MayAccept()
        {
            if (withdraw) withdrew |= g.WithdrawOwner(permit);
            return true;
        }
        Check(g.TryStage(ticket, WorldAlive, MayAccept, () => new EmbeddedRelayAdapter(
            () => throw new Exception("no UDP allocation expected"), () => 0), out var attempt) &&
            g.TryConfirmPublishedOwner(attempt, 1, Allowed, out permit), "publish initially");
        observe = true;
        Check(g.MayAdvertise(permit) && !nested && reads > 0, "nested query is inert and outer proof remains valid");
        withdraw = true;
        Check(!g.MayAdvertise(permit) && withdrew && !g.MayAdvertise(permit) && g.RetireTicket(ticket),
            "reentrant withdrawal prevents the outer result without pretending the world was stopped");
    }

    private static void Ownership()
    {
        var f = new Scenario { Playing = true }; var g = f.Gate;
        f.Creating = () => throw new InvalidOperationException("optional carrier unavailable");
        Check(!f.Publish(1) && f.Ports.Count == 0 && !g.MayAdvertise(f.Permit),
            "an optional carrier failure does not publish or open UDP");
        f.Creating = () => g.Stop(f.Attempt);
        Check(!f.Publish(1) && f.Ports.Count == 0 && !g.MayAdvertise(f.Permit),
            "reentry during creation aborts the old scope before arming");
        var next = new Scenario(g) { Playing = true };
        Check(next.Publish(1), "new world permitted after the aborted one");
        bool otherThread = true;
        var worker = new Thread(() =>
        {
            otherThread = g.MayAdvertise(next.Permit) ||
                g.TryRegisterGuest(next.Permit, new Client(2, 4), null, Allowed, out _) ||
                g.RetireTicket(next.Ticket) || g.Stop(next.Attempt);
        }) { IsBackground = true };
        worker.Start();
        Check(worker.Join(3000) && !otherThread && g.MayAdvertise(next.Permit) && next.Ports.Count == 0,
            "non-owner threads cannot arm, route or retire a live world");
        Check(g.WithdrawOwner(next.Permit) && !g.WithdrawOwner(next.Permit) && !next.Publish(1),
            "explicit withdrawal is one-way for the generation");
        g.Stop(next.Attempt);
    }
}
