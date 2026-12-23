using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using SailwindCoop.Net;

// No Steam initialization, Unity load, real socket, sleeps, wall-clock dependencies or game process.
internal static class EmbeddedRelayAdapterTests
{
    private sealed class Steam : IEmbeddedRelayPeer
    {
        public ulong Account { get; }
        public uint Handle { get; }
        internal bool CanSend = true;
        internal readonly List<byte[]> Attempts = new List<byte[]>();
        internal Steam(ulong account, uint handle) { Account = account; Handle = handle; }
        public bool TrySendUnreliable(byte[] bytes) { Attempts.Add(bytes); return CanSend; }
    }

    private sealed class World : IEmbeddedWorldDatagrams
    {
        public IPEndPoint LocalEndpoint { get; }
        internal int Closes;
        internal bool CanSend = true;
        internal Action AfterRead, Closing;
        internal readonly List<byte[]> Attempts = new List<byte[]>();
        internal readonly Queue<byte[]> Replies = new Queue<byte[]>();
        internal World(int port) { LocalEndpoint = new IPEndPoint(IPAddress.Loopback, port); }
        public bool TrySend(byte[] bytes)
        {
            Check(Closes == 0, "send on released port");
            Attempts.Add(bytes);
            return CanSend;
        }
        public bool TryRead(byte[] buffer, out int length)
        {
            Check(Closes == 0, "read on released port");
            length = 0;
            if (Replies.Count == 0) return false;
            byte[] data = Replies.Dequeue();
            length = Math.Min(data.Length, buffer.Length);
            Buffer.BlockCopy(data, 0, buffer, 0, length);
            var callback = AfterRead;
            AfterRead = null;
            callback?.Invoke();
            return true;
        }
        public void Dispose() { Closes++; Closing?.Invoke(); }
    }

    private sealed class Host
    {
        internal readonly EmbeddedRelayAdapter Adapter;
        internal readonly List<World> Ports = new List<World>();
        internal readonly Queue<int> NextPorts = new Queue<int>();
        internal long Now;
        internal Action<World> Opening;
        private int _next = 21000;
        internal Host(bool start = true)
        {
            Adapter = new EmbeddedRelayAdapter(() =>
            {
                var socket = new World(NextPorts.Count == 0 ? ++_next : NextPorts.Dequeue());
                Ports.Add(socket);
                Opening?.Invoke(socket);
                return socket;
            }, () => Now);
            if (start) Check(Adapter.TryStart(), "start");
        }
        internal EmbeddedRelayAdapter.Binding Bind(Steam steam, long generation, EmbeddedRelayAdapter.Binding previous = null)
        {
            Check(Adapter.TryBind(steam, generation, previous, out var key), "bind " + generation);
            return key;
        }
    }

    private static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }
    private static byte[] Packet(byte tag, int length = 1) => Enumerable.Repeat(tag, length).ToArray();
    private static bool Bytes(List<byte[]> got, params byte[] tags) =>
        got.Select(a => a[0]).SequenceEqual(tags);

    internal static void Run(Action<string, Action> test)
    {
        test("M6 default-off, owner thread and host scopes", DefaultAndOwner);
        test("M6 two guests: opaque packets and endpoint provenance in both directions", Isolation);
        test("M6 reconnect fences old callbacks, queued bytes and in-flight UDP replies", Reconnect);
        test("M6 a throwing old port never publishes an unreachable replacement", OldPortCleanupFailure);
        test("M6 a throwing tentative port cannot strand the opening flag or mask the old failure", CandidateCleanupFailure);
        test("M6 retired UDP source ports are never reassigned, including exhaustion", PortReuse);
        test("M6 packet, byte, MTU and per-guest fairness bounds", QueueBounds);
        test("M6 loss/backpressure does not retry or grow, expired queues and idle routes", LossAndExpiry);
        test("M6 capacity, exact close, terminal stop and late callbacks", CapacityAndStop);
        test("M6 the last flush keeps the newest packets of a long backlog and carries nothing in", Departure);
        test("M6 after a pause of the main thread a guest gets fresh packets instead of the old backlog", Pause);
    }

    private static void Pause()
    {
        var h = new Host();
        var p = new Steam(1, 11);
        h.Bind(p, 1);
        h.Adapter.PumpWorld();
        for (int i = 0; i < 400; i++) h.Ports[0].Replies.Enqueue(Packet(1, 900));
        h.Ports[0].Replies.Enqueue(Packet(2, 900));
        h.Now += 1000;
        for (int frame = 0; frame < 6; frame++, h.Now += 16) { h.Adapter.PumpWorld(); h.Adapter.FlushSteam(); }
        Check(p.Attempts.Count <= EmbeddedRelayQueue.MaxPackets && p.Attempts.Last()[0] == 2, "fresh after " + p.Attempts.Count);
        for (int i = 0; i < 20; i++) h.Ports[0].Replies.Enqueue(Packet((byte)(10 + i)));
        p.Attempts.Clear();
        for (int frame = 0; frame < 3; frame++, h.Now += 16) { h.Adapter.PumpWorld(); h.Adapter.FlushSteam(); }
        Check(Bytes(p.Attempts, Enumerable.Range(10, 20).Select(i => (byte)i).ToArray()), "an ordinary frame keeps the order and drops nothing");
    }

    private static void Departure()
    {
        var host = new Host();
        Steam busy = new Steam(1, 11), quiet = new Steam(2, 12);
        var key = host.Bind(busy, 1);
        host.Bind(quiet, 2);
        Check(host.Adapter.FromSteam(key, busy, Packet(9), 1), "a guest's packet still waits");
        for (int i = 0; i < 600; i++) host.Ports[0].Replies.Enqueue(Packet((byte)(i < 300 ? 1 : 2), 1000));
        host.Ports[0].Replies.Enqueue(Packet(3, 1000));
        host.Ports[1].Replies.Enqueue(Packet(4));
        host.Adapter.FlushDeparture();
        Check(host.Ports[0].Replies.Count == 0 && host.Ports[0].Attempts.Count == 0, "all read, nothing carried in");
        Check(busy.Attempts.Last()[0] == 3 && busy.Attempts.All(a => a[0] != 1), "the oldest packets give way to the farewell");
        Check(busy.Attempts.Count == EmbeddedRelayQueue.MaxDepartureBytes / 1000, "bounded: " + busy.Attempts.Count);
        // The other side reads at most this many packets after the end of a connection.
        busy.Attempts.Clear();
        for (int i = 0; i < 600; i++) host.Ports[0].Replies.Enqueue(Packet(5));
        host.Ports[0].Replies.Enqueue(Packet(6));
        host.Adapter.FlushDeparture();
        Check(busy.Attempts.Count == EmbeddedRelayQueue.MaxDeparturePackets && busy.Attempts.Last()[0] == 6, "bounded in packets");
        Check(Bytes(quiet.Attempts, 4), "every guest is served");
    }

    private static void DefaultAndOwner()
    {
        // Merely constructing the real factory or starting/stopping without a bind opens no socket.
        var world = new IPEndPoint(IPAddress.Any, 7777);
        var dormant = EmbeddedRelayAdapter.ForLoopbackWorld(world, 0);
        Check(dormant.TryStart() && dormant.Stop(), "real factory is lazy");
        bool badMtu = false;
        try { EmbeddedRelayAdapter.ForLoopbackWorld(world, DatagramTunnel.MaxDatagram + 1); }
        catch (ArgumentOutOfRangeException) { badMtu = true; }
        Check(badMtu, "an impossible forced WorldServer MTU fails before I/O");
        bool badBind = false;
        try { EmbeddedRelayAdapter.ForLoopbackWorld(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 7777), 0); }
        catch (ArgumentException) { badBind = true; }
        Check(badBind, "a world pinned to a different interface is not a loopback target");
        var host = new Host(false);
        var p = new Steam(11, 5);
        var a = host.Adapter;
        Check(!a.TryBind(p, 1, null, out _) && host.Ports.Count == 0, "no implicit start or socket");
        a.PumpWorld(); a.FlushSteam();
        Check(a.TryStart() && !a.TryStart() && host.Ports.Count == 0, "start is explicit and lazy");
        var key = host.Bind(p, 1);
        bool workerBind = true, workerClose = true, workerPacket = true, workerStop = true;
        var worker = new Thread(() =>
        {
            workerBind = a.TryBind(new Steam(11, 5), 2, key, out _);
            workerPacket = a.FromSteam(key, p, Packet(1), 1);
            workerClose = a.Retire(key);
            workerStop = a.Stop();
            a.PumpWorld(); a.FlushSteam();
        });
        worker.Start();
        Check(worker.Join(3000) && !workerBind && !workerPacket && !workerClose && !workerStop && a.IsCurrent(key),
            "foreign thread cannot mutate, read through or stop SDK routes");
        var other = new Host();
        var key2 = other.Bind(new Steam(11, 5), 1);
        Check(!other.Adapter.Retire(key) && !a.IsCurrent(key2), "identical labels in another host are independent");
        Check(other.Adapter.Stop() && a.IsCurrent(key), "independent stop");
        a.Stop();
    }

    private static void Isolation()
    {
        var h = new Host(); var s1 = new Steam(11, 101); var s2 = new Steam(22, 202);
        var a = h.Adapter; var k1 = h.Bind(s1, 1); var k2 = h.Bind(s2, 2);
        var w1 = h.Ports[0]; var w2 = h.Ports[1];
        Check(k1.Port != k2.Port && a.ClassifySource(w1.LocalEndpoint, out var resolved) == EmbeddedRelayOrigin.Current &&
            ReferenceEquals(resolved, k1), "source bound before first packet");
        Check(a.ClassifySource(new IPEndPoint(IPAddress.Loopback.MapToIPv6(), k2.Port), out resolved) ==
            EmbeddedRelayOrigin.Current && ReferenceEquals(resolved, k2), "mapped address preserves route");
        Check(a.ClassifySource(new IPEndPoint(IPAddress.Loopback, 4321), out _) == EmbeddedRelayOrigin.Unmapped &&
            a.ClassifySource(new IPEndPoint(IPAddress.Parse("192.0.2.1"), k1.Port), out _) == EmbeddedRelayOrigin.Unmapped,
            "not all loopback packets are relay; unrelated interface is not this relay");
        var first = new byte[] { 1, 0, 254, 255 };
        var pinned = GCHandle.Alloc(first, GCHandleType.Pinned);
        try { Check(a.FromSteam(k1, s1, pinned.AddrOfPinnedObject(), first.Length), "copy borrowed native bytes"); }
        finally { pinned.Free(); }
        first[0] = 7;
        var second = new byte[] { 90, 8, 77 };
        Check(!a.FromSteam(k1, s2, second, 2) && a.FromSteam(k2, s2, second, 2), "cross-route sender rejected");
        second[0] = 0;
        w1.Replies.Enqueue(new byte[] { 5, 6 }); w2.Replies.Enqueue(new byte[] { 8, 9 });
        a.PumpWorld(); a.FlushSteam();
        Check(w1.Attempts.Single().SequenceEqual(new byte[] { 1, 0, 254, 255 }) &&
            w2.Attempts.Single().SequenceEqual(new byte[] { 90, 8 }), "byte exact, not caller-owned, distinct datagrams");
        Check(s1.Attempts.Single().SequenceEqual(new byte[] { 5, 6 }) &&
            s2.Attempts.Single().SequenceEqual(new byte[] { 8, 9 }), "distinct reverse routes");
        a.Stop();
    }

    private static void Reconnect()
    {
        var h = new Host(); var a = h.Adapter; var original = new Steam(12, 4); var other = new Steam(33, 6);
        var old = h.Bind(original, 1); var otherKey = h.Bind(other, 2); var former = h.Ports[0];
        former.Replies.Enqueue(Packet(2)); a.PumpWorld(); // Old egress queue, not yet sent.
        Check(a.FromSteam(old, original, Packet(3), 1), "old ingress queue, not yet sent");
        var next = new Steam(12, 4); // SDK has reused *both* numeric labels.
        Check(!a.TryBind(original, 3, old, out _) && !a.TryBind(next, 3, null, out _) && !a.TryBind(next, 3, otherKey, out _) &&
            !a.TryBind(new Steam(13, 4), 3, null, out _), "exact expected route and unique active handle");
        var fresh = h.Bind(next, 3, old);
        Check(former.Closes == 1 && a.ClassifySource(former.LocalEndpoint, out _) == EmbeddedRelayOrigin.Retired &&
            !a.IsCurrent(old) && a.IsCurrent(fresh) && a.IsCurrent(otherKey), "release old and retain other");
        Check(!a.FromSteam(old, original, Packet(4), 1) && !a.FromSteam(fresh, original, Packet(4), 1) &&
            !a.Retire(old) && !a.TryBind(original, 1, null, out _), "late data, close and bind are inert");
        var w = h.Ports.Last(); w.Replies.Enqueue(Packet(8));
        Check(a.FromSteam(fresh, next, Packet(7), 1), "fresh ingress");
        a.PumpWorld(); a.FlushSteam();
        Check(former.Attempts.Count == 0 && Bytes(w.Attempts, 7) && Bytes(next.Attempts, 8) &&
            original.Attempts.Count == 0 && other.Attempts.Count == 0, "no old queued bytes escape");

        // A callback replaces the route *while* a previous port returns an already-read UDP packet.
        var newest = new Steam(12, 8);
        EmbeddedRelayAdapter.Binding latest = null;
        w.AfterRead = () => latest = h.Bind(newest, 4, fresh);
        w.Replies.Enqueue(Packet(55)); a.PumpWorld(); a.FlushSteam();
        Check(latest != null && a.IsCurrent(latest) && w.Closes == 1 && Bytes(next.Attempts, 8) &&
            newest.Attempts.Count == 0 && a.IsCurrent(otherKey), "return from retired port cannot populate the successor queue");
        a.Stop();
    }

    private static void OldPortCleanupFailure()
    {
        var h = new Host(); var a = h.Adapter;
        var p = new Steam(13, 30); var q = new Steam(14, 31);
        var old = h.Bind(p, 1); var other = h.Bind(q, 2);
        var retired = h.Ports[0]; var next = new Steam(13, 30);
        retired.Replies.Enqueue(Packet(72));
        a.PumpWorld(); // Old egress and ingress are both pending.
        Check(a.FromSteam(old, p, Packet(73), 1), "old ingress accepted");
        var failure = new InvalidOperationException("old port dispose failed");
        bool freshVisibleDuringClose = true, nestedBind = true;
        retired.Closing = () =>
        {
            freshVisibleDuringClose = a.ClassifySource(h.Ports[2].LocalEndpoint, out _) == EmbeddedRelayOrigin.Current;
            nestedBind = a.TryBind(new Steam(16, 33), 4, null, out _);
            throw failure;
        };

        EmbeddedRelayAdapter.Binding unreturned = null;
        Exception observed = null;
        try { a.TryBind(next, 3, old, out unreturned); }
        catch (InvalidOperationException e) { observed = e; }
        a.FlushSteam();
        Check(ReferenceEquals(observed, failure) && unreturned == null && !freshVisibleDuringClose && !nestedBind &&
            retired.Closes == 1 && h.Ports[2].Closes == 1 && a.IsCurrent(other) &&
            a.ClassifySource(retired.LocalEndpoint, out _) == EmbeddedRelayOrigin.Retired &&
            a.ClassifySource(h.Ports[2].LocalEndpoint, out _) != EmbeddedRelayOrigin.Current &&
            !a.FromSteam(old, p, Packet(74), 1) && p.Attempts.Count == 0 && retired.Attempts.Count == 0,
            "a failed replacement keeps neither route live and does not conceal or repeat old cleanup");

        var resumed = h.Bind(next, 4);
        Check(a.FromSteam(resumed, next, Packet(75), 1), "retry can bind the same account/handle as a fresh generation");
        a.PumpWorld();
        Check(Bytes(h.Ports.Last().Attempts, 75) && a.IsCurrent(other), "retry and other guest are unaffected");
        a.Stop();
    }

    private static void CandidateCleanupFailure()
    {
        var h = new Host(); var a = h.Adapter;
        var p = new Steam(18, 38); var old = h.Bind(p, 1); var next = new Steam(18, 38);
        var candidateFailure = new InvalidOperationException("tentative port dispose failed");
        h.Opening = port => port.Closing = () => throw candidateFailure;
        Exception observed = null;
        try { a.TryBind(next, 2, old, () => false, out _); }
        catch (InvalidOperationException e) { observed = e; }
        Check(ReferenceEquals(observed, candidateFailure) && h.Ports[1].Closes == 1 && h.Ports[0].Closes == 0 &&
            a.IsCurrent(old), "precommit refusal closes only its candidate, even when that disposal fails");
        h.Opening = null;
        var latest = h.Bind(next, 3, old);
        Check(a.IsCurrent(latest), "opening flag reset after rejected candidate threw in finally");

        var oldFailure = new ArgumentException("previous port dispose also failed");
        h.Ports[2].Closing = () => throw oldFailure;
        h.Opening = port => port.Closing = () => throw candidateFailure;
        observed = null;
        try { a.TryBind(new Steam(18, 38), 4, latest, out _); }
        catch (AggregateException e) { observed = e; }
        Check(observed is AggregateException both && both.InnerExceptions.SequenceEqual(new Exception[] { oldFailure, candidateFailure }) &&
            h.Ports[2].Closes == 1 && h.Ports[3].Closes == 1 && !a.IsCurrent(latest),
            "if both disposals fail, preserve the old result and the cleanup error");

        // A port recycled by the OS is discarded inside the opening loop.
        // Disposal there must not be retried by the final cleanup block either.
        h.NextPorts.Enqueue(old.Port);
        observed = null;
        try { a.TryBind(new Steam(18, 38), 5, null, out _); }
        catch (InvalidOperationException e) { observed = e; }
        Check(ReferenceEquals(observed, candidateFailure) && h.Ports[4].Closes == 1 &&
            a.ClassifySource(h.Ports[4].LocalEndpoint, out _) == EmbeddedRelayOrigin.Retired,
            "discarding a recycled candidate invokes Dispose once");
        h.Opening = null;
        var resumed = h.Bind(new Steam(18, 38), 6);
        Check(a.IsCurrent(resumed) && h.Ports.Count == 6, "a next operation can succeed after both candidate cleanup failures");
        a.Stop();
    }

    private static void PortReuse()
    {
        var h = new Host(); var a = h.Adapter; var first = new Steam(9, 9); var old = h.Bind(first, 1);
        int port = old.Port; var original = h.Ports[0]; var next = new Steam(9, 10);
        Check(a.Retire(old) && original.Closes == 1, "freed socket");
        for (int i = 0; i < 32; i++) h.NextPorts.Enqueue(port);
        Check(!a.TryBind(next, 2, null, out _) && h.Ports.Count > 1 && h.Ports.Count < 32 &&
            h.Ports.All(x => x.Closes == 1), "bounded retries, every rejected candidate closed, no alias");
        Check(a.ClassifySource(original.LocalEndpoint, out _) == EmbeddedRelayOrigin.Retired, "late UDP is not direct");
        h.NextPorts.Clear(); h.NextPorts.Enqueue(port);
        var valid = h.Bind(next, 3);
        Check(valid.Port != port && h.Ports.Take(h.Ports.Count - 1).All(x => x.Closes == 1), "skip recycled port then recover");
        for (int i = 0; i < 32; i++) h.NextPorts.Enqueue(valid.Port);
        Check(!a.TryBind(new Steam(9, 11), 4, valid, out _) && a.IsCurrent(valid) &&
            !a.FromSteam(old, first, Packet(1), 1), "failed refresh preserves only the current route");
        a.Stop();

        int issued = 0;
        var finite = new EmbeddedRelayAdapter(() => new World(1 + issued++ % 65535), () => 0);
        Check(finite.TryStart(), "finite host starts");
        for (int i = 1; i <= 65535; i++)
            Check(finite.TryBind(first, i, null, out var one) && finite.Retire(one), "unique lifetime port");
        Check(!finite.TryBind(next, 65536, null, out _) && issued < 65535 + 32 &&
            finite.ClassifySource(new IPEndPoint(IPAddress.Loopback, 65535), out _) == EmbeddedRelayOrigin.Retired,
            "all 65,535 numeric ports exhausted: bounded refusal, not wraparound, reuse, or relabel");
        finite.Stop();
    }

    private static void QueueBounds()
    {
        var h = new Host(); var a = h.Adapter; var p = new Steam(1, 1); var other = new Steam(2, 2);
        var k = h.Bind(p, 1); var k2 = h.Bind(other, 2); var w = h.Ports[0]; var w2 = h.Ports[1];
        int n = EmbeddedRelayQueue.MaxPackets, mtu = DatagramTunnel.MaxDatagram, limit = EmbeddedRelayQueue.MaxBytes;
        byte[] full = Packet(7, mtu);
        Check(!a.FromSteam(k, p, full, 0) && !a.FromSteam(k, p, full, -1) &&
            !a.FromSteam(k, p, Packet(1, mtu + 1), mtu + 1) && !a.FromSteam(k, p, full, full.Length + 1) &&
            !a.FromSteam(k, p, IntPtr.Zero, 1), "invalid datagrams consume no slots");
        for (int i = 0; i < n; i++) Check(a.FromSteam(k, p, Packet((byte)i), 1), "fill packet slots");
        Check(!a.FromSteam(k, p, Packet(255), 1) && a.FromSteam(k2, other, Packet(88), 1), "drop newest; other guest independent");
        for (int i = 0; i <= n; i++) w.Replies.Enqueue(Packet((byte)i));
        w2.Replies.Enqueue(Packet(99));
        a.PumpWorld(); a.FlushSteam();
        Check(w.Attempts.Count == EmbeddedRelayAdapter.BatchPerRoute && Bytes(w2.Attempts, 88) &&
            Bytes(other.Attempts, 99), "busy route cannot starve the next route");
        for (int i = 0; i < n; i++) a.PumpWorld();
        Check(w.Attempts.Select(b => b[0]).SequenceEqual(Enumerable.Range(0,n).Select(i => (byte)i)),
            "full ingress retained FIFO, overflow not queued");
        for (int i = 0; i < n; i++) a.FlushSteam();
        p.Attempts.Clear();

        int packetCount = limit / mtu, tail = limit % mtu;
        for (int i = 0; i < packetCount; i++)
        {
            Check(a.FromSteam(k, p, full, mtu), "fill ingress byte budget"); w.Replies.Enqueue(full);
        }
        Check(!a.FromSteam(k, p, Packet(8, tail + 1), tail + 1) && a.FromSteam(k, p, Packet(9, tail), tail) &&
            !a.FromSteam(k, p, Packet(10), 1), "exact byte cap and valid tail");
        w.Replies.Enqueue(Packet(8, tail + 1)); w.Replies.Enqueue(Packet(9, tail)); w.Replies.Enqueue(Packet(10));
        w.Replies.Enqueue(Packet(1, mtu + 10)); // A truncated full-size prefix must never be accepted.
        for (int i = 0; i < n; i++) a.PumpWorld();
        for (int i = 0; i < n; i++) a.FlushSteam();
        Check(p.Attempts.Count == packetCount + 1 && p.Attempts.Sum(b => b.Length) == limit &&
            p.Attempts.Last()[0] == 9 && w.Attempts.Skip(n).Sum(b => b.Length) == limit,
            "byte cap both directions and post-drop capacity");
        w.Replies.Enqueue(Packet(1, mtu + 10)); a.PumpWorld(); a.FlushSteam();
        Check(p.Attempts.Count == packetCount + 1, "oversize UDP rejected even on an empty queue");
        a.Stop();
    }

    private static void LossAndExpiry()
    {
        var h = new Host(); var a = h.Adapter; var p = new Steam(1, 2) { CanSend = false };
        var key = h.Bind(p, 1); var w = h.Ports[0]; w.CanSend = false;
        int n = EmbeddedRelayQueue.MaxPackets;
        for (int i = 0; i < n * 2; i++) w.Replies.Enqueue(Packet((byte)i));
        for (int i = 0; i < n; i++) a.PumpWorld();
        Check(a.FromSteam(key, p, Packet(77), 1), "queue before failed UDP send");
        for (int i = 0; i < n; i++) { a.PumpWorld(); a.FlushSteam(); }
        Check(p.Attempts.Count == n && p.Attempts.Select(x => x[0]).SequenceEqual(Enumerable.Range(0,n).Select(i=>(byte)i)) &&
            Bytes(w.Attempts, 77), "egress drops newest; failed send in either direction is attempted exactly once");
        w.CanSend = p.CanSend = true; w.Replies.Enqueue(Packet(31)); a.PumpWorld();
        Check(a.FromSteam(key, p, Packet(32), 1), "both directions contain a pending packet");
        h.Now += EmbeddedRelayQueue.MaxAgeMs;
        a.PumpWorld(); a.FlushSteam();
        Check(p.Attempts.Count == n && w.Attempts.Count == 1 && a.IsCurrent(key), "stale queue entries expire at the boundary");
        Check(a.FromSteam(key, p, Packet(41), 1), "space recovered");
        w.Replies.Enqueue(Packet(42)); a.PumpWorld(); a.FlushSteam();
        Check(w.Attempts.Last()[0] == 41 && p.Attempts.Last()[0] == 42, "traffic after loss and TTL");
        h.Now += EmbeddedRelayAdapter.IdleMs;
        Check(!a.IsCurrent(key) && !a.FromSteam(key, p, Packet(51), 1) && w.Closes == 1,
            "idle route cannot be revived by a delayed callback");
        a.Stop();
    }

    private static void CapacityAndStop()
    {
        var h = new Host(); var a = h.Adapter;
        var first = new Steam(1, 1); var start = h.Bind(first, 1);
        int limit = EmbeddedRelayAdapter.MaxRoutes;
        for (int i = 2; i <= limit; i++) h.Bind(new Steam((ulong)i,(uint)i), i);
        Check(!a.TryBind(new Steam(400, 400), limit + 1, null, out _) && h.Ports.Count == limit, "route cap before allocating UDP");
        var replacement = new Steam(1, 1); var fresh = h.Bind(replacement, limit + 1, start);
        h.Ports.Last().Replies.Enqueue(Packet(1)); a.PumpWorld();
        Check(a.FromSteam(fresh, replacement, Packet(2), 1) && !a.Retire(start), "late close does not release new route");
        Check(a.Stop() && !a.Stop() && !a.TryStart() && h.Ports.All(w => w.Closes == 1), "terminal close all, exactly once");
        a.PumpWorld(); a.FlushSteam();
        Check(!a.IsCurrent(fresh) && !a.Retire(fresh) && !a.FromSteam(fresh, replacement, Packet(3), 1) &&
            !a.TryBind(new Steam(2, 24), 200, null, out _) && replacement.Attempts.Count == 0 &&
            h.Ports.Last().Attempts.Count == 0 && a.ClassifySource(h.Ports.Last().LocalEndpoint,out _) == EmbeddedRelayOrigin.Unavailable,
            "pending and post-stop callbacks cannot deliver or reopen");
    }
}
