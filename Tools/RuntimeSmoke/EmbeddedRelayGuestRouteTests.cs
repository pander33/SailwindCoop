using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using SailwindCoop.Net;

// Exercises the same managed route object that Facepunch uses. No SDK, real UDP, or game.
internal static class EmbeddedRelayGuestRouteTests
{
    private sealed class Wire
    {
        internal readonly ulong Account;
        internal readonly uint Handle;
        internal readonly List<byte> Attempts = new List<byte>();
        internal EmbeddedRelaySendResult Result = EmbeddedRelaySendResult.Sent;

        internal Wire(ulong account, uint handle) { Account = account; Handle = handle; }
        internal EmbeddedRelaySendResult Send(byte[] data) { Attempts.Add(data[0]); return Result; }
    }

    private sealed class Port : IEmbeddedWorldDatagrams
    {
        public IPEndPoint LocalEndpoint { get; }
        internal readonly List<byte> Sent = new List<byte>();
        internal readonly Queue<byte> Replies = new Queue<byte>();
        internal int Closes;

        internal Port(int port) { LocalEndpoint = new IPEndPoint(IPAddress.Loopback, port); }
        public void Dispose() => Closes++;
        public bool TrySend(byte[] bytes) { Check(Closes == 0, "send on retired UDP port"); Sent.Add(bytes[0]); return true; }
        public bool TryRead(byte[] buffer, out int length)
        {
            Check(Closes == 0, "read on retired UDP port");
            length = 0;
            if (Replies.Count == 0) return false;
            buffer[0] = Replies.Dequeue();
            length = 1;
            return true;
        }
    }

    private sealed class Fixture
    {
        internal readonly EmbeddedRelayLifetime Lifetime;
        internal readonly EmbeddedRelayLifetime.Attempt Attempt;
        internal EmbeddedRelayLifetime.OwnerPermit Permit;
        internal readonly List<Port> Ports = new List<Port>();
        internal bool Published, Allows = true;

        internal Fixture(EmbeddedRelayLifetime lifetime = null)
        {
            Lifetime = lifetime ?? new EmbeddedRelayLifetime();
            Check(Lifetime.TryStage(new object(), () => true, () => Allows, () =>
                new EmbeddedRelayAdapter(() =>
                {
                    var port = new Port(25001 + Ports.Count);
                    Ports.Add(port);
                    return port;
                }, () => 0), out Attempt), "stage exact world");
        }

        internal bool Publish(long generation) =>
            Lifetime.TryConfirmPublishedOwner(Attempt, generation, () => Published, out Permit);

        internal bool TryBind(Wire wire, EmbeddedRelayGuestRoute previous, out EmbeddedRelayGuestRoute next,
            Func<bool> mayAccept = null) =>
            EmbeddedRelayGuestRoute.TryRegister(Lifetime, Permit, wire.Account, wire.Handle, previous,
                mayAccept ?? (() => true), wire.Send, out next);

        internal EmbeddedRelayGuestRoute Bind(Wire wire, EmbeddedRelayGuestRoute previous = null)
        {
            Check(TryBind(wire, previous, out var next), "expected exact route");
            return next;
        }

        internal void Pump()
        {
            Lifetime.PumpToWorld(Attempt);
            Lifetime.FlushToGuests(Attempt);
        }

        internal EmbeddedRelayOrigin Origin(Port port, out EmbeddedRelayAdapter.Binding binding) =>
            Lifetime.ClassifySource(Attempt, port.LocalEndpoint, out binding);
    }

    internal static void Run(Action<string, Action> test)
    {
        test("M6 guest route: one gated registration and isolated borrowed datagrams on two connections", GateAndCopy);
        test("M6 guest route: reused native ID requires the exact predecessor and retains no old packets", Replace);
        test("M6 guest route: backpressure drops only a datagram; carrier loss retires only that route", DropAndClose);
        test("M6 guest route: a retired attempt cannot bind, deliver or close the next attempt", OldWorld);
    }

    internal static void RunScope(Action<string, Action> test)
    {
        test("HostThisGame T13: standard LAN and mixed entry both install a scoped classifier", () =>
        {
            using var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var host = asm.MainModule.Types.Single(t => t.Name == "EmbeddedHostController");
            var bind = host.NestedTypes.Single(t => t.Name == "StandardOwnerPreparation").Methods.Single(m => m.Name == "TryBind");
            var calls = bind.Body.Instructions.Select(i => (i.Operand as Mono.Cecil.MethodReference)?.Name).ToArray();
            Check(calls.Contains("StartDirectGuestScope") && calls.Contains("TryInstallGuestSourceClassifier"), "LAN path installs classifier");
            var mixed = host.Methods.Single(m => m.Name == "TryStageSteamRelay");
            Check(mixed.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "StartDirectGuestScope"), "mixed path uses policy");
        });
    }

    private static void GateAndCopy()
    {
        var f = new Fixture();
        var a = new Wire(21, 100);
        var b = new Wire(22, 101);
        Check(!f.Publish(1) && !f.TryBind(a, null, out _) && f.Ports.Count == 0,
            "no registration or UDP before owner publication");
        f.Published = true;
        Check(f.Publish(1), "publish exact owner");
        f.Allows = false;
        Check(!f.TryBind(a, null, out _) && !f.Lifetime.MayAdvertise(f.Permit), "locked transport refuses new guests");
        f.Allows = true;
        Check(!f.TryBind(a, null, out _, () => false) && f.Ports.Count == 0,
            "a rejected connection never opens a UDP endpoint");

        var first = f.Bind(a);
        var second = f.Bind(b);
        Check(!f.TryBind(a, null, out _) && !f.TryBind(new Wire(23, a.Handle), null, out _) &&
            !f.TryBind(b, first, out _) && f.Ports.Count == 2, "one registration only; identities cannot borrow another route");
        Check(!Borrow(first, a.Account, b.Handle, 1) && !Borrow(first, b.Account, a.Handle, 2) &&
            !first.OnBorrowedDatagram(a.Handle, a.Account, IntPtr.Zero, 1), "misattributed SDK callbacks are inert");
        Check(Borrow(first, a.Account, a.Handle, 3) && Borrow(second, b.Account, b.Handle, 4), "managed ingress");
        f.Ports[0].Replies.Enqueue(5); f.Ports[1].Replies.Enqueue(6);
        f.Pump();
        Check(first.Binding.Port != second.Binding.Port &&
            f.Origin(f.Ports[0], out var captured) == EmbeddedRelayOrigin.Current && ReferenceEquals(captured, first.Binding) &&
            f.Ports[0].Sent.SequenceEqual(new byte[] { 3 }) && f.Ports[1].Sent.SequenceEqual(new byte[] { 4 }) &&
            a.Attempts.SequenceEqual(new byte[] { 5 }) && b.Attempts.SequenceEqual(new byte[] { 6 }),
            "exact bidirectional isolation and copy before SDK buffer reuse");
        Check(f.Lifetime.Stop(f.Attempt), "stop exact world");
    }

    private static void Replace()
    {
        var f = new Fixture { Published = true };
        Check(f.Publish(1), "initial published owner");
        var wire = new Wire(31, 120);
        var old = f.Bind(wire);
        var other = f.Bind(new Wire(32, 121));
        var successor = new Wire(wire.Account, wire.Handle);
        var oldPort = f.Ports[0];
        Check(Borrow(old, wire.Account, wire.Handle, 7), "queue old ingress");
        oldPort.Replies.Enqueue(8);
        f.Published = false;
        Check(!f.TryBind(successor, old, out _) && old.IsCurrent && oldPort.Closes == 0,
            "lost owner allows no replacement but does not close an already live guest");
        f.Published = true;
        Check(f.Publish(2), "fresh owner generation");
        var fresh = f.Bind(successor, old);
        Check(oldPort.Closes == 1 && fresh.Binding.Generation > old.Binding.Generation &&
            fresh.Binding.Port != old.Binding.Port && f.Origin(oldPort, out _) == EmbeddedRelayOrigin.Retired,
            "explicit predecessor only, with a different UDP port and later generation");
        Check(!Borrow(old, wire.Account, wire.Handle, 9) && !old.OnClosed() &&
            !f.TryBind(successor, old, out _) && fresh.IsCurrent && other.IsCurrent,
            "a delayed message, close, or replacement of the prior life cannot affect its successor");
        Check(Borrow(fresh, successor.Account, successor.Handle, 10), "the new exact instance remains usable");
        f.Pump();
        Check(oldPort.Sent.Count == 0 && wire.Attempts.Count == 0 &&
            f.Ports[2].Sent.SequenceEqual(new byte[] { 10 }), "old queued datagrams were not retagged");
        Check(f.Lifetime.Stop(f.Attempt), "stop exact world");
    }

    private static void DropAndClose()
    {
        var f = new Fixture { Published = true };
        Check(f.Publish(1), "published owner");
        var wire = new Wire(41, 140) { Result = EmbeddedRelaySendResult.Dropped };
        var otherWire = new Wire(42, 141);
        var a = f.Bind(wire);
        var b = f.Bind(otherWire);
        f.Ports[0].Replies.Enqueue(11);
        f.Pump();
        f.Pump();
        Check(a.IsCurrent && f.Ports[0].Closes == 0 && wire.Attempts.SequenceEqual(new byte[] { 11 }),
            "a dropped datagram is never retried and does not close the carrier");

        wire.Result = EmbeddedRelaySendResult.ConnectionLost;
        f.Ports[0].Replies.Enqueue(12); f.Ports[0].Replies.Enqueue(13);
        f.Ports[1].Replies.Enqueue(14);
        f.Pump();
        Check(!a.IsCurrent && !a.OnClosed() && !Borrow(a, wire.Account, wire.Handle, 15) &&
            f.Ports[0].Closes == 1 && wire.Attempts.SequenceEqual(new byte[] { 11, 12 }) &&
            f.Origin(f.Ports[0], out _) == EmbeddedRelayOrigin.Retired &&
            b.IsCurrent && otherWire.Attempts.SequenceEqual(new byte[] { 14 }),
            "terminal send loss drops only the exact route, including its remaining queue");
        Check(b.OnClosed() && !b.OnClosed() && f.Ports[1].Closes == 1 &&
            f.Lifetime.Stop(f.Attempt) && f.Ports[0].Closes == 1 && f.Ports[1].Closes == 1,
            "a native close or stop can release each UDP route only once");
    }

    private static void OldWorld()
    {
        var original = new Fixture { Published = true };
        Check(original.Publish(1), "first owner");
        var wire = new Wire(51, 160);
        var old = original.Bind(wire);
        Check(original.Lifetime.Stop(original.Attempt) && original.Ports[0].Closes == 1, "stop first exact attempt");

        var next = new Fixture(original.Lifetime) { Published = true };
        Check(next.Publish(1) && !next.TryBind(wire, old, out _) && next.Ports.Count == 0,
            "an exact-looking native label is not a predecessor across host attempts");
        var fresh = next.Bind(wire);
        Check(!old.OnClosed() && !Borrow(old, wire.Account, wire.Handle, 16) &&
            Borrow(fresh, wire.Account, wire.Handle, 17), "late callbacks are scoped to the original attempt");
        next.Pump();
        Check(next.Ports[0].Sent.SequenceEqual(new byte[] { 17 }) && next.Lifetime.Stop(next.Attempt),
            "only the verified successor receives data and can be stopped");
    }

    private static bool Borrow(EmbeddedRelayGuestRoute route, ulong account, uint handle, byte value)
    {
        IntPtr borrowed = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(borrowed, value);
            bool accepted = route.OnBorrowedDatagram(handle, account, borrowed, 1);
            Marshal.WriteByte(borrowed, (byte)(value + 1));
            return accepted;
        }
        finally { Marshal.FreeHGlobal(borrowed); }
    }

    private static void Check(bool success, string reason) { if (!success) throw new Exception(reason); }
}
