using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using SailwindCoop.Net;

// Same bounded transport handoff used by Facepunch, with no SDK, sockets, or Unity.
internal static class EmbeddedRelayClientTests
{
    private const ulong SteamAccount = 76561198000000020UL;

    private sealed class Wire
    {
        internal readonly uint Handle;
        internal bool Connected = true;
        internal ulong Account = SteamAccount;
        internal EmbeddedRelaySendResult Outcome = EmbeddedRelaySendResult.Sent;
        internal readonly List<byte> Sent = new List<byte>();

        internal Wire(uint handle) { Handle = handle; }
        internal Action DuringProof;
        internal bool StillConnected(ulong expected)
        {
            bool observed = Connected && Account == expected;
            DuringProof?.Invoke();
            return observed;
        }
        internal EmbeddedRelaySendResult Send(byte[] packet, int length)
        {
            Check(length == 1, "wrong datagram size sent to Steam");
            Sent.Add(packet[0]);
            return Outcome;
        }
    }

    private sealed class Port : IEmbeddedWorldDatagrams
    {
        public IPEndPoint LocalEndpoint { get; }
        internal int Closes;
        internal readonly List<byte> Received = new List<byte>();
        internal readonly Queue<int> LocalPackets = new Queue<int>();
        internal Port(int port) { LocalEndpoint = new IPEndPoint(IPAddress.Loopback, port); }
        public void Dispose() => Closes++;
        public bool TrySend(byte[] bytes)
        {
            Check(Closes == 0, "send on released client socket");
            Received.Add(bytes[0]);
            return true;
        }
        public bool TryRead(byte[] buffer, out int length)
        {
            Check(Closes == 0, "read on released client socket");
            length = 0;
            if (LocalPackets.Count == 0) return false;
            int value = LocalPackets.Dequeue();
            if (value < 0) { length = DatagramTunnel.MaxDatagram + 1; return true; }
            buffer[0] = (byte)value;
            length = 1;
            return true;
        }
    }

    private sealed class Fixture
    {
        internal readonly EmbeddedRelayClient Client;
        internal readonly IPEndPoint Local = new IPEndPoint(IPAddress.Loopback, 32545);
        internal readonly EmbeddedSteamRelayTarget Target;
        internal readonly List<int> Requests = new List<int>();
        internal readonly List<Port> Ports = new List<Port>();
        internal readonly List<Tuple<EmbeddedRelayClient.Attempt, EmbeddedRelayClientEnd>> Released =
            new List<Tuple<EmbeddedRelayClient.Attempt, EmbeddedRelayClientEnd>>();
        internal Action Opening, Releasing;
        internal int ForcePort;
        internal long Now;
        internal bool LocalHeld = true;

        internal Fixture()
        {
            Check(EmbeddedSteamRelayTarget.TryCreate(SteamAccount, 19, out Target), "valid typed Steam target");
            Client = new EmbeddedRelayClient(port =>
            {
                Requests.Add(port);
                var result = new Port(ForcePort == 0 ? 32600 + Ports.Count : ForcePort);
                Ports.Add(result);
                Opening?.Invoke();
                return result;
            }, () => Now);
        }

        internal void Retired(EmbeddedRelayClient.Attempt attempt, EmbeddedRelayClientEnd reason)
        { Released.Add(Tuple.Create(attempt, reason)); Releasing?.Invoke(); }

        internal bool HoldsLocal() => LocalHeld;

        internal EmbeddedRelayClient.Attempt Begin()
        {
            Check(Client.TryBegin(Target, Local, null, HoldsLocal, Retired, out var attempt), "new pending attempt");
            return attempt;
        }

        internal bool TryBind(EmbeddedRelayClient.Attempt attempt, Wire wire, out EmbeddedRelayClient.Binding binding) =>
            Client.TryBind(attempt, wire, wire.Handle, wire.Account,
                () => wire.StillConnected(Target.Account), wire.Send, out binding);

        internal EmbeddedRelayClient.Binding Bind(EmbeddedRelayClient.Attempt attempt, Wire wire)
        {
            Check(TryBind(attempt, wire, out var binding), "expected verified client handoff");
            return binding;
        }
    }

    internal static void Run(Action<string, Action> test)
    {
        test("M6 client relay: a typed target and exact connected peer gate a private local UDP endpoint", BindExact);
        test("M6 client relay: reconnect preserves the selected Steam route and rejects stale callbacks and ports", Reconnect);
        test("M6 client relay: bounded directions drop invalid/lost data while a terminal loss releases exactly once", PumpBounds);
        test("M6 client relay: a dial loss or revoked connection during socket creation publishes nothing", InterruptedBind);
        test("M6 client relay: recycled UDP ports are bounded and old teardown cannot install a successor", Exhaustion);
        test("M6 client relay: loss of the selected local UDP lease prevents binding or forwarding", LocalLeaseLost);
        test("M6 client relay: changing native proof stops data and only an exact lost attempt can retry", NativeProofAndRetry);
        test("M6 client relay: a failed native release cannot authorize a recovery dial", ReleaseFailure);
    }

    private static void BindExact()
    {
        var f = new Fixture();
        var c = f.Client;
        var wire = new Wire(201);
        Check(!EmbeddedSteamRelayTarget.TryCreate(0, 0, out _) &&
            !EmbeddedSteamRelayTarget.TryCreate(f.Target.Account, -1, out _) &&
            !EmbeddedSteamRelayTarget.TryCreate(f.Target.Account, 65536, out _) &&
            EmbeddedSteamRelayTarget.TryCreate(f.Target.Account, 0, out var defaults) && defaults.VirtualPort == 0 &&
            !c.TryBegin(default, f.Local, null, f.HoldsLocal, f.Retired, out _) &&
            !c.TryBegin(f.Target, new IPEndPoint(IPAddress.Any, f.Local.Port), null, f.HoldsLocal, f.Retired, out _),
            "an internal Steam target is neither a default value nor a wildcard local UDP socket");
        var attempt = f.Begin();
        int originalLocal = f.Local.Port;
        f.Local.Port++;
        Check(f.Ports.Count == 0 && c.IsPending(attempt) && !c.TryGetLoopbackEndpoint(null, out var pendingEndpoint) && pendingEndpoint == null &&
            !c.TryBind(attempt, wire, wire.Handle, f.Target.Account + 1, () => true, wire.Send, out _) &&
            f.Ports.Count == 0, "typed intent is dormant and a wrong peer does not allocate a socket");

        var binding = f.Bind(attempt, wire);
        Check(c.TryGetLoopbackEndpoint(binding, out var snapshot) && snapshot.Address.Equals(IPAddress.Loopback),
            "the exact verified binding can hand off an IPv4 loopback endpoint");
        int exactPort = snapshot.Port;
        snapshot.Port++;
        Check(c.TryGetLoopbackEndpoint(binding, out var current) && current.Port == exactPort &&
            binding.Attempt.Target.VirtualPort == 19 && f.Requests.SequenceEqual(new[] { originalLocal }) &&
            !f.TryBind(attempt, new Wire(wire.Handle), out _),
            "one immutable local handoff on the verified transport generation");
        var otherManager = new Wire(wire.Handle);
        Check(!Borrow(c, binding, otherManager, wire.Handle, 1) && !c.OnClosed(binding, otherManager) &&
            !Borrow(c, binding, wire, wire.Handle + 1, 2) &&
            Borrow(c, binding, wire, wire.Handle, 3), "only the captured manager and native handle can copy a packet");
        f.Ports[0].LocalPackets.Enqueue(4);
        c.Pump(binding);
        Check(f.Ports[0].Received.SequenceEqual(new byte[] { 3 }) && wire.Sent.SequenceEqual(new byte[] { 4 }),
            "socket to SDK and copied SDK buffer to local socket both traverse the bounded transport");
        Check(c.Stop(attempt) && !c.TryGetLoopbackEndpoint(binding, out var retired) && retired == null &&
            !c.OnDialLost(attempt) && !c.OnClosed(binding, wire) && f.Ports[0].Closes == 1 &&
            f.Released.Count == 1 && f.Released[0].Item2 == EmbeddedRelayClientEnd.Stop, "stop releases the exact attempt once");
    }

    private static void Reconnect()
    {
        var f = new Fixture();
        var c = f.Client;
        var wire = new Wire(202);
        var attempt = f.Begin();
        var old = f.Bind(attempt, wire);
        var oldPort = f.Ports[0];
        Check(c.TryGetLoopbackEndpoint(old, out var oldEndpoint) && Borrow(c, old, wire, wire.Handle, 10),
            "capture the exact old endpoint before queuing a Steam datagram");
        oldPort.LocalPackets.Enqueue(11);
        Check(c.TryReconnect(attempt, f.Local, f.HoldsLocal, f.Retired, out var next) &&
            next.Generation > attempt.Generation && next.Target.Account == attempt.Target.Account &&
            next.Target.VirtualPort == attempt.Target.VirtualPort && oldPort.Closes == 1 &&
            f.Released.Single().Item1 == attempt && f.Released[0].Item2 == EmbeddedRelayClientEnd.Replaced,
            "old socket and pending SDK ownership retire before a fresh exact attempt can dial the same destination");
        Check(!f.TryBind(next, wire, out _) && f.Ports.Count == 1 &&
            !c.TryReconnect(attempt, f.Local, f.HoldsLocal, f.Retired, out _), "the old manager and old reconnect request are spent");
        var successor = new Wire(wire.Handle);
        var fresh = f.Bind(next, successor);
        Check(c.TryGetLoopbackEndpoint(fresh, out var newEndpoint) && newEndpoint.Port != oldEndpoint.Port &&
            !c.TryGetLoopbackEndpoint(old, out var staleEndpoint) && staleEndpoint == null &&
            !Borrow(c, old, wire, wire.Handle, 12) && !c.OnClosed(old, wire) && !c.Stop(attempt) &&
            Borrow(c, fresh, successor, successor.Handle, 13), "same numeric Steam ID cannot retag old bytes or close new");
        c.Pump(old);
        c.Pump(fresh);
        Check(oldPort.Received.Count == 0 && wire.Sent.Count == 0 &&
            f.Ports[1].Received.SequenceEqual(new byte[] { 13 }) && c.Stop(next),
            "old queues are discarded, not flushed to a successor");
    }

    private static void PumpBounds()
    {
        var f = new Fixture();
        var c = f.Client;
        var wire = new Wire(203) { Outcome = EmbeddedRelaySendResult.Dropped };
        var attempt = f.Begin();
        var binding = f.Bind(attempt, wire);
        var port = f.Ports[0];
        for (int i = 0; i < EmbeddedRelayQueue.MaxPackets; i++)
            Check(Borrow(c, binding, wire, wire.Handle, 20), "bounded incoming copy");
        Check(!Borrow(c, binding, wire, wire.Handle, 21), "drop newest on ingress saturation");
        port.LocalPackets.Enqueue(-1);
        for (int i = 0; i < 10; i++) port.LocalPackets.Enqueue(22);
        c.Pump(binding);
        Check(port.Received.Count == EmbeddedRelayAdapter.BatchPerRoute &&
            wire.Sent.Count == EmbeddedRelayAdapter.BatchPerRoute - 1 && port.LocalPackets.Count == 3 &&
            c.TryGetLoopbackEndpoint(binding, out _),
            "both directions obey the per-pump cap; invalid payload counts against it and sends are not retried");
        f.Now = EmbeddedRelayQueue.MaxAgeMs;
        wire.Outcome = EmbeddedRelaySendResult.ConnectionLost;
        c.Pump(binding);
        Check(port.Received.Count == EmbeddedRelayAdapter.BatchPerRoute && wire.Sent.Count == EmbeddedRelayAdapter.BatchPerRoute &&
            !c.TryGetLoopbackEndpoint(binding, out _) && !c.OnClosed(binding, wire) && port.Closes == 1 &&
            f.Released.Count == 1 && f.Released[0].Item2 == EmbeddedRelayClientEnd.ConnectionLost,
            "expired backlog, terminal native send, and exact single cleanup");
    }

    private static void InterruptedBind()
    {
        var f = new Fixture();
        var c = f.Client;
        var pending = f.Begin();
        var wire = new Wire(204);
        f.Opening = () => Check(c.OnDialLost(pending), "exact native peer closed while a local port was being prepared");
        Check(!f.TryBind(pending, wire, out var aborted) && aborted == null && f.Ports[0].Closes == 1 &&
            f.Released.Single().Item2 == EmbeddedRelayClientEnd.ConnectionLost && !c.IsPending(pending),
            "a close callback during binding cannot leave a local endpoint behind");

        var next = f.Begin();
        Check(!f.TryBind(next, wire, out _) && f.Ports.Count == 1, "an aborted manager cannot attach to a fresh dial");
        var freshManager = new Wire(wire.Handle);
        f.Opening = () => freshManager.Connected = false;
        Check(!f.TryBind(next, freshManager, out var revoked) && revoked == null && f.Ports[1].Closes == 1 &&
            f.Released[1].Item2 == EmbeddedRelayClientEnd.ConnectionLost,
            "connection proof is rechecked after allocating a tentative port even without a close callback");
        var stopped = f.Begin();
        Check(c.OnDialLost(stopped) && c.Stop(stopped) && !c.Stop(stopped) && f.Ports.Count == 2 &&
            f.Released[2].Item2 == EmbeddedRelayClientEnd.ConnectionLost &&
            !c.TryReconnect(stopped, f.Local, f.HoldsLocal, f.Retired, out _),
            "a lost pending dial never creates UDP; an explicit stop cancels its detached retry without another release");
    }

    private static void Exhaustion()
    {
        var f = new Fixture();
        var c = f.Client;
        var first = f.Begin();
        var existing = f.Bind(first, new Wire(205));
        Check(c.TryGetLoopbackEndpoint(existing, out var oldEndpoint), "capture the old UDP port before retiring it");
        f.ForcePort = oldEndpoint.Port;
        f.Releasing = () =>
        {
            Check(!c.TryBegin(f.Target, f.Local, null, f.HoldsLocal, f.Retired, out _) && !c.Stop(first),
                "old teardown cannot create an overlapping successor or redeliver its stop");
        };
        Check(c.TryReconnect(first, f.Local, f.HoldsLocal, f.Retired, out var next), "reconnect after exact release");
        Check(!f.TryBind(next, new Wire(205), out var refused) && refused == null &&
            f.Ports.Count == 9 && f.Ports.All(p => p.Closes == 1) &&
            f.Released.Count == 2 && f.Released[1].Item2 == EmbeddedRelayClientEnd.LinkFailed &&
            !c.TryReconnect(next, f.Local, f.HoldsLocal, f.Retired, out _),
            "bounded eight attempts to find a fresh port; allocation failure is not an implicit retry");
        f.ForcePort = 0;
        var later = f.Begin();
        var ready = f.Bind(later, new Wire(205));
        Check(c.TryGetLoopbackEndpoint(ready, out var newEndpoint) && newEndpoint.Port != oldEndpoint.Port && c.Stop(later),
            "a later explicit attempt can use a genuinely fresh local port");
    }

    private static void LocalLeaseLost()
    {
        var f = new Fixture();
        var c = f.Client;
        f.LocalHeld = false;
        Check(!c.TryBegin(f.Target, f.Local, null, f.HoldsLocal, f.Retired, out _) &&
            f.Ports.Count == 0 && f.Released.Count == 0, "an unheld local selection takes no native or UDP ownership");
        f.LocalHeld = true;
        var pending = f.Begin();
        f.LocalHeld = false;
        Check(!f.TryBind(pending, new Wire(206), out _) && f.Ports.Count == 0 &&
            f.Released.Single().Item2 == EmbeddedRelayClientEnd.LocalEndpointLost,
            "a released local client cannot publish a valid-looking remote handoff");

        f.LocalHeld = true;
        var next = f.Begin();
        var wire = new Wire(206);
        var binding = f.Bind(next, wire);
        Check(Borrow(c, binding, wire, wire.Handle, 24), "queued while the exact local socket still belongs to this attempt");
        f.Ports[0].LocalPackets.Enqueue(25);
        f.LocalHeld = false;
        c.Pump(binding);
        Check(!c.TryGetLoopbackEndpoint(binding, out _) && !c.OnClosed(binding, wire) && f.Ports[0].Closes == 1 &&
            f.Ports[0].Received.Count == 0 && wire.Sent.Count == 0 &&
            f.Released.Count == 2 && f.Released[1].Item2 == EmbeddedRelayClientEnd.LocalEndpointLost,
            "no delayed data is forwarded to a numeric local endpoint after its original lease ends");
    }

    private static void NativeProofAndRetry()
    {
        var f = new Fixture();
        var c = f.Client;
        var first = f.Begin();
        var wire = new Wire(207);
        var original = f.Bind(first, wire);
        Check(Borrow(c, original, wire, wire.Handle, 26), "queued only for the initially verified peer");
        f.Ports[0].LocalPackets.Enqueue(27);
        wire.Account++;
        c.Pump(original);
        Check(!c.TryGetLoopbackEndpoint(original, out _) && f.Ports[0].Closes == 1 && f.Ports[0].Received.Count == 0 &&
            wire.Sent.Count == 0 && f.Released.Single().Item2 == EmbeddedRelayClientEnd.ConnectionLost,
            "changed verified account on the same manager/handle drops both directions before draining");

        wire.Account = f.Target.Account;
        Check(c.TryReconnect(first, f.Local, f.HoldsLocal, f.Retired, out var second) &&
            first.Target.Account == second.Target.Account && first.Target.VirtualPort == second.Target.VirtualPort &&
            second.Generation > first.Generation && !c.TryReconnect(first, f.Local, f.HoldsLocal, f.Retired, out _) &&
            !f.TryBind(second, wire, out _),
            "only one reconnect from this exact loss, always the originally selected target and a new manager");
        var freshManager = new Wire(wire.Handle);
        var fresh = f.Bind(second, freshManager);
        freshManager.Account++;
        Check(!Borrow(c, fresh, freshManager, freshManager.Handle, 28) && !c.TryGetLoopbackEndpoint(fresh, out _) &&
            f.Ports[1].Closes == 1 && f.Released[1].Item2 == EmbeddedRelayClientEnd.ConnectionLost,
            "native proof is checked on ingress even without pumping");

        Check(c.TryReconnect(second, f.Local, f.HoldsLocal, f.Retired, out var third) &&
            c.OnDialLost(third), "exact native failure before the next binding leaves one retry");
        Check(c.TryReconnect(third, f.Local, f.HoldsLocal, f.Retired, out var fourth),
            "a pending dial loss can reconnect without a prior UDP route");
        var closedManager = new Wire(wire.Handle);
        var closed = f.Bind(fourth, closedManager);
        bool closedDuringProof = false, retriedDuringProof = false;
        closedManager.DuringProof = () =>
        {
            closedDuringProof = c.OnClosed(closed, closedManager);
            retriedDuringProof = c.TryReconnect(fourth, f.Local, f.HoldsLocal, f.Retired, out _);
        };
        Check(!c.TryGetLoopbackEndpoint(closed, out var interruptedEndpoint) && interruptedEndpoint == null &&
            closedDuringProof && !retriedDuringProof && !c.OnClosed(closed, closedManager),
            "ordinary close can happen during a successful native sample, never letting that stale sample or reentry publish");

        f.LocalHeld = false;
        Check(!c.TryReconnect(fourth, f.Local, f.HoldsLocal, f.Retired, out _), "invalid local lease is not a new dial");
        f.LocalHeld = true;
        Check(c.TryReconnect(fourth, f.Local, f.HoldsLocal, f.Retired, out var fifth) &&
            !c.TryReconnect(fourth, f.Local, f.HoldsLocal, f.Retired, out _) &&
            c.Stop(fifth) && !c.TryReconnect(fifth, f.Local, f.HoldsLocal, f.Retired, out _),
            "a normal native close can recover; no stale retry can override another attempt or a deliberate stop");
    }

    private static void ReleaseFailure()
    {
        var f = new Fixture();
        var c = f.Client;
        var attempt = f.Begin();
        var wire = new Wire(208);
        var binding = f.Bind(attempt, wire);
        var failure = new InvalidOperationException("fake native cleanup failure");
        f.Releasing = () => throw failure;
        Exception observed = null;
        try { c.OnClosed(binding, wire); }
        catch (InvalidOperationException e) { observed = e; }
        Check(ReferenceEquals(observed, failure) && f.Ports[0].Closes == 1 && f.Released.Count == 1 &&
            !c.TryGetLoopbackEndpoint(binding, out _) && !c.OnClosed(binding, wire) &&
            !c.TryReconnect(attempt, f.Local, f.HoldsLocal, f.Retired, out _),
            "an exact loss with an unconfirmed cleanup cannot start another dial or repeat release");

        f.Releasing = null;
        var manual = f.Begin();
        Check(c.Stop(manual), "the owner may still deliberately choose a new lifecycle");
    }

    private static bool Borrow(EmbeddedRelayClient client, EmbeddedRelayClient.Binding binding, object lifetime, uint handle, byte value)
    {
        var pointer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(pointer, value);
            bool forwarded = client.FromSteam(binding, lifetime, handle, pointer, 1);
            Marshal.WriteByte(pointer, unchecked((byte)(value + 1)));
            return forwarded;
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    private static void Check(bool success, string reason) { if (!success) throw new Exception(reason); }
}
