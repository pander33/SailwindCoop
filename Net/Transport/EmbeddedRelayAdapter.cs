using System;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace SailwindCoop.Net
{
    internal enum EmbeddedRelayOrigin { Unavailable, Unmapped, Retired, Current }

    // One instance per WorldServer run. Dormant until TryStart. No listener, friend check, owner status,
    // gameplay dispatch or connection establishment. Bind, callbacks and pumps run on one owner thread.
    internal sealed class EmbeddedRelayAdapter
    {
        internal const int MaxRoutes = 249; // every guest of a full world
        internal const int BatchPerRoute = 8;
        internal const int IdleMs = 60000; // Beyond the ordinary Embedded 45 s disconnect timeout.
        // While the main thread saves the world, nobody reads a route's socket. A full buffer would
        // drop the newest packet, and at a stop that is the farewell. LiteNetLib repeats every packet the
        // guest has not confirmed: 40 of them filled 1 MB in 0.7 s. The system takes the memory only as it fills.
        private const int WorldReceiveBuffer = 1 << 23;
        private const int PortAttempts = 8;

        // A transport lifetime, not a credential. The controller must capture this object at bind
        // time and retain it on each callback and ordinary admission attempt. Never retag by account.
        internal sealed class Binding
        {
            internal readonly ulong Account;
            internal readonly uint Handle;
            internal readonly long Generation;
            internal readonly int Port;
            internal readonly int Slot;

            internal Binding(ulong account, uint handle, long generation, int port, int slot)
            {
                Account = account; Handle = handle; Generation = generation; Port = port; Slot = slot;
            }
        }

        private sealed class Route
        {
            internal Binding Key;
            internal IEmbeddedRelayPeer Steam;
            internal IEmbeddedWorldDatagrams World;
            internal long LastIncoming;
            internal readonly EmbeddedRelayQueue ToWorld = new EmbeddedRelayQueue();
            internal readonly EmbeddedRelayQueue ToSteam = new EmbeddedRelayQueue();
        }

        private readonly Func<IEmbeddedWorldDatagrams> _openPort;
        private readonly Func<long> _now;
        private readonly int _owner = Thread.CurrentThread.ManagedThreadId;
        private readonly Route[] _routes = new Route[MaxRoutes];
        // A late kernel UDP reply has no generation tag. Never give an earlier source port to a
        // later guest/generation of this server run; a fixed 8 KiB replaces unbounded tombstones.
        private readonly BitArray _usedPorts = new BitArray(65536);
        private readonly byte[] _scratch = new byte[DatagramTunnel.MaxDatagram + 1];
        private long _lastGeneration, _lastWorldPump;
        private bool _started, _stopped, _opening, _pumping;
        private bool Owner => Thread.CurrentThread.ManagedThreadId == _owner;
        internal bool RunningOnOwner => Owner && _started && !_stopped;

        internal EmbeddedRelayAdapter(Func<IEmbeddedWorldDatagrams> openPort, Func<long> monotonicMs)
        {
            _openPort = openPort ?? throw new ArgumentNullException(nameof(openPort));
            _now = monotonicMs ?? throw new ArgumentNullException(nameof(monotonicMs));
        }

        // Construction allocates no socket and never calls Steam. Only a future M3 transport owner
        // with a running world may explicitly start this adapter. Port zero or a remote host is not a target.
        internal static EmbeddedRelayAdapter ForLoopbackWorld(IPEndPoint boundWorld, int worldMtuOverride)
        {
            if (boundWorld == null || boundWorld.Port == 0 ||
                (!IPAddress.Loopback.Equals(boundWorld.Address) && !IPAddress.Any.Equals(boundWorld.Address)))
                throw new ArgumentException("Expected a bound IPv4 world reachable at 127.0.0.1.", nameof(boundWorld));
            int boundWorldPort = boundWorld.Port; // Do not retain the caller's mutable endpoint.
            // Zero keeps LiteNetLib's 1024-byte initial MTU; if discovery is enabled, oversized probes
            // are lost like any UDP datagram. An explicitly forced, incompatible MTU cannot work.
            if (worldMtuOverride < 0 || worldMtuOverride > DatagramTunnel.MaxDatagram)
                throw new ArgumentOutOfRangeException(nameof(worldMtuOverride));
            var clock = Stopwatch.StartNew();
            return new EmbeddedRelayAdapter(() => new EmbeddedRelayWorldPort(boundWorldPort, WorldReceiveBuffer), () => clock.ElapsedMilliseconds);
        }

        internal bool TryStart()
        {
            if (!Owner || _started || _stopped) return false;
            _started = true;
            return true;
        }

        // The lifetime owner assigns the host-scoped, increasing serial when observing the SDK
        // connection (never from a packet). A refresh is compare-and-swap against the old binding.
        internal bool TryBind(IEmbeddedRelayPeer peer, long generation, Binding expectedOld, out Binding next) =>
            TryBind(peer, generation, expectedOld, null, out next);

        internal bool TryBind(IEmbeddedRelayPeer peer, long generation, Binding expectedOld,
            Func<bool> mayCommit, out Binding next)
        {
            next = null;
            if (!RunningOnOwner || _opening || peer == null || generation <= _lastGeneration) return false;

            _opening = true;
            IEmbeddedWorldDatagrams candidate = null;
            Exception primaryFailure = null;
            void CloseCandidate()
            {
                var uninstalled = candidate;
                candidate = null; // A throwing Dispose is never retried in finally.
                Close(uninstalled);
            }

            try
            {
                ulong account = peer.Account;
                uint handle = peer.Handle;
                if (account == 0 || handle == 0) return false;
                int index = -1;
                for (int i = 0; i < _routes.Length; i++)
                {
                    Route r = _routes[i];
                    if (r == null) { if (index < 0) index = i; continue; }
                    if (r.Key.Account == account)
                    {
                        if (!ReferenceEquals(r.Key, expectedOld) || ReferenceEquals(r.Steam, peer)) return false;
                        index = i;
                    }
                    else if (r.Key.Handle == handle) return false;
                }
                if (index < 0 || !ReferenceEquals(_routes[index]?.Key, expectedOld)) return false;

                for (int i = 0; i < PortAttempts; i++)
                {
                    candidate = _openPort();
                    if (candidate == null) return false;
                    var ep = candidate.LocalEndpoint;
                    if (ep == null || !IPAddress.Loopback.Equals(ep.Address) || ep.Port <= 0) return false;
                    int port = ep.Port;
                    if (!_usedPorts[port])
                    {
                        // Do not touch the previous route if opening its replacement
                        // already lost admission. Invalidate the exact old slot before
                        // invoking its I/O callback, but do not expose the new slot yet.
                        if (mayCommit != null && !mayCommit()) return false;
                        if (!RunningOnOwner || !ReferenceEquals(_routes[index]?.Key, expectedOld)) return false;
                        var key = new Binding(account, handle, generation, port, index);
                        var fresh = new Route { Key = key, Steam = peer, World = candidate };
                        var old = _routes[index];
                        if (old != null)
                        {
                            _routes[index] = null;
                            Release(old); // On failure the tentative port remains private.
                        }
                        if (!RunningOnOwner) return false;
                        fresh.LastIncoming = _now();
                        // Old teardown can revoke either the whole host or just
                        // this owner's admission. Revalidate before publishing.
                        if (!RunningOnOwner || (mayCommit != null && !mayCommit())) return false;
                        if (!RunningOnOwner || _routes[index] != null) return false;

                        // No more callbacks before the caller receives the binding.
                        _usedPorts[port] = true;
                        _lastGeneration = generation;
                        _routes[index] = fresh;
                        candidate = null;
                        next = key;
                        return true;
                    }
                    CloseCandidate();
                    if (!RunningOnOwner) return false;
                }
                return false; // Port exhaustion must never alias an earlier guest or direct connection.
            }
            catch (System.Net.Sockets.SocketException) { return false; }
            catch (Exception e) { primaryFailure = e; throw; }
            finally
            {
                try { CloseCandidate(); }
                catch (Exception cleanupFailure) when (primaryFailure != null)
                {
                    throw new AggregateException("Relay binding failed and the tentative port could not be released.",
                        primaryFailure, cleanupFailure);
                }
                finally { _opening = false; }
            }
        }

        private Route Current(Binding key)
        {
            if (!RunningOnOwner || key == null || (uint)key.Slot >= MaxRoutes) return null;
            var route = _routes[key.Slot];
            return ReferenceEquals(route?.Key, key) ? route : null;
        }

        internal bool IsCurrent(Binding key)
        {
            var route = Current(key);
            return route != null && !Expired(route, _now());
        }

        // Capture at actual peer connection, before handing it to the common pipeline. Retired and
        // unavailable are not Direct. Unmapped is never affirmative evidence of a local owner.
        internal EmbeddedRelayOrigin ClassifySource(IPEndPoint source, out Binding key)
        {
            key = null;
            if (!RunningOnOwner || source == null) return EmbeddedRelayOrigin.Unavailable;
            var address = source.Address;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (!IPAddress.Loopback.Equals(address) || !_usedPorts[source.Port]) return EmbeddedRelayOrigin.Unmapped;
            for (int i = 0; i < _routes.Length; i++)
            {
                var route = _routes[i];
                if (route != null && route.Key.Port == source.Port && !Expired(route, _now()))
                {
                    key = route.Key;
                    return EmbeddedRelayOrigin.Current;
                }
            }
            return EmbeddedRelayOrigin.Retired;
        }

        internal bool FromSteam(Binding key, IEmbeddedRelayPeer sender, byte[] bytes, int length) =>
            Accept(key, sender, bytes, IntPtr.Zero, length);

        // Only the SDK receiver supplies this borrowed pointer; no trust attaches to the payload.
        internal bool FromSteam(Binding key, IEmbeddedRelayPeer sender, IntPtr borrowed, int length) =>
            Accept(key, sender, null, borrowed, length);

        private bool Accept(Binding key, IEmbeddedRelayPeer sender, byte[] bytes, IntPtr borrowed, int length)
        {
            var route = Current(key);
            if (route == null || !ReferenceEquals(sender, route.Steam)) return false;
            long now = _now();
            if (Expired(route, now)) { Retire(key); return false; }
            if (!route.ToWorld.Add(bytes, borrowed, length, now)) return false;
            route.LastIncoming = now;
            return true;
        }

        // Nonblocking, fair and bounded per tick even if a single guest/WorldServer never runs dry.
        // UDP losses (including a failed send) are not retried by this carrier.
        // After a pause of the main thread (a save, a loading scene) the guests skip the old backlog.
        internal void PumpWorld()
        {
            if (!RunningOnOwner || _pumping) return;
            long now = _now();
            bool paused = now - _lastWorldPump >= EmbeddedRelayQueue.PauseMs;
            _lastWorldPump = now;
            Pump(false, paused);
        }
        internal void FlushSteam() => Pump(true);

        // The world has stopped. Its last packets are already in the route sockets: carry them out
        // and nothing in.
        internal void FlushDeparture()
        {
            if (!RunningOnOwner || _pumping) return;
            _pumping = true;
            try
            {
                for (int i = 0; i < _routes.Length && RunningOnOwner; i++)
                {
                    var r = _routes[i];
                    if (r == null) continue;
                    r.ToWorld.Clear();
                    long now = _now();
                    try
                    {
                        r.ToSteam.AddAll(r.World, _scratch, now, EmbeddedRelayQueue.MaxDeparturePackets, EmbeddedRelayQueue.MaxDepartureBytes);
                        byte[] packet;
                        while (Current(r.Key) != null && (packet = r.ToSteam.Take(now)) != null) r.Steam.TrySendUnreliable(packet);
                    }
                    catch (System.Net.Sockets.SocketException) { Retire(r.Key); }
                    catch (ObjectDisposedException) { Retire(r.Key); }
                }
            }
            finally { _pumping = false; }
        }

        private void Pump(bool flushSteam, bool paused = false)
        {
            if (!RunningOnOwner || _pumping) return;
            _pumping = true;
            try
            {
                for (int i = 0; i < _routes.Length && RunningOnOwner; i++)
                {
                    var r = _routes[i];
                    if (r == null) continue;
                    long now = _now();
                    if (Expired(r, now)) { Retire(r.Key); continue; }
                    try
                    {
                        var queue = flushSteam ? r.ToSteam : r.ToWorld;
                        for (int j = 0; j < BatchPerRoute && Current(r.Key) != null; j++)
                        {
                            var packet = queue.Take(now);
                            if (packet == null) break;
                            if (flushSteam) r.Steam.TrySendUnreliable(packet);
                            else r.World.TrySend(packet);
                        }
                        if (flushSteam) continue;
                        if (paused && Current(r.Key) != null)
                        {
                            r.ToSteam.AddAll(r.World, _scratch, now, EmbeddedRelayQueue.MaxPackets, EmbeddedRelayQueue.MaxBytes);
                            continue;
                        }
                        for (int j = 0; j < BatchPerRoute && Current(r.Key) != null; j++)
                        {
                            if (!r.World.TryRead(_scratch, out int length)) break;
                            if (Current(r.Key) != null) r.ToSteam.Add(_scratch, IntPtr.Zero, length, now);
                        }
                    }
                    catch (System.Net.Sockets.SocketException) { Retire(r.Key); }
                    catch (ObjectDisposedException) { Retire(r.Key); }
                }
            }
            finally { _pumping = false; }
        }

        private static bool Expired(Route route, long now) => now - route.LastIncoming >= IdleMs;

        internal bool Retire(Binding key)
        {
            var r = Current(key);
            if (r == null) return false;
            _routes[key.Slot] = null;
            Release(r);
            return true;
        }

        internal bool Stop()
        {
            if (!Owner || _stopped) return false;
            _stopped = true;
            Exception firstFailure = null;
            for (int i = 0; i < _routes.Length; i++)
            {
                var route = _routes[i];
                _routes[i] = null;
                try { Release(route); }
                catch (Exception e) { if (firstFailure == null) firstFailure = e; }
            }
            // All route queues and ports were retired, even if a port failed to
            // dispose. Preserve the first failure without retrying its callback.
            if (firstFailure != null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
            return true;
        }

        private static void Release(Route route)
        {
            if (route == null) return;
            route.ToSteam.Clear();
            route.ToWorld.Clear();
            Close(route.World);
        }

        private static void Close(IEmbeddedWorldDatagrams port)
        {
            try { port?.Dispose(); }
            catch (System.Net.Sockets.SocketException) { }
            catch (ObjectDisposedException) { }
        }
    }
}
