using System;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace SailwindCoop.Net
{
    // A selected Steam route, not a UDP host, join string, or WorldServer identity.
    internal readonly struct EmbeddedSteamRelayTarget
    {
        internal readonly ulong Account;
        internal readonly int VirtualPort;
        internal bool IsValid => Account != 0;

        private EmbeddedSteamRelayTarget(ulong account, int virtualPort)
        { Account = account; VirtualPort = virtualPort; }

        internal static bool TryCreate(ulong account, int virtualPort, out EmbeddedSteamRelayTarget target)
        {
            target = default;
            if (account == 0 || (uint)virtualPort > ushort.MaxValue) return false;
            target = new EmbeddedSteamRelayTarget(account, virtualPort);
            return true;
        }
    }

    internal enum EmbeddedRelayClientEnd { Stop, Replaced, ConnectionLost, LocalEndpointLost, LinkFailed }

    // One retained client lifetime across reconnects. The shell selects a Steam target and its
    // own already-bound LiteNetLib UDP endpoint; it still owns native dial/receive and the ordinary
    // admission flow. All calls are serialized on the owner thread. Nothing starts or polls Steam.
    internal sealed class EmbeddedRelayClient
    {
        internal sealed class Attempt
        {
            internal readonly EmbeddedSteamRelayTarget Target;
            internal readonly long Generation;
            internal readonly int ClientPort;

            internal Attempt(EmbeddedSteamRelayTarget target, long generation, int clientPort)
            { Target = target; Generation = generation; ClientPort = clientPort; }
        }

        internal sealed class Binding
        {
            internal readonly Attempt Attempt;
            internal readonly uint Handle;
            internal Binding(Attempt attempt, uint handle)
            { Attempt = attempt; Handle = handle; }
        }

        private sealed class State
        {
            internal Attempt Attempt;
            internal Func<bool> LocalStillBound;
            internal Action<Attempt, EmbeddedRelayClientEnd> Release;
            internal Binding Binding;
            internal object NativeLifetime;
            internal Func<bool> NativeStillConnected;
            internal Func<byte[], int, EmbeddedRelaySendResult> Send;
            internal IEmbeddedWorldDatagrams Port;
            internal int BoundPort;
            internal readonly EmbeddedRelayQueue ToLocal = new EmbeddedRelayQueue();
        }

        private const int PortAttempts = 8;
        private readonly int _owner = Thread.CurrentThread.ManagedThreadId;
        private readonly Func<int, IEmbeddedWorldDatagrams> _openLoopback;
        private readonly Func<long> _now;
        private readonly BitArray _usedPorts = new BitArray(65536);
        private readonly ConditionalWeakTable<object, Attempt> _usedConnections = new ConditionalWeakTable<object, Attempt>();
        private readonly byte[] _scratch = new byte[DatagramTunnel.MaxDatagram + 1];
        private State _current;
        // A single spent attempt can remember its target after transport loss, never its I/O.
        private Attempt _lastLoss;
        private long _generation;
        private bool _changing, _pumping, _observing;
        private bool OnOwner => Thread.CurrentThread.ManagedThreadId == _owner;

        internal EmbeddedRelayClient(Func<int, IEmbeddedWorldDatagrams> openLoopback, Func<long> monotonicMs)
        {
            _openLoopback = openLoopback ?? throw new ArgumentNullException(nameof(openLoopback));
            _now = monotonicMs ?? throw new ArgumentNullException(nameof(monotonicMs));
        }

        internal static EmbeddedRelayClient ForBoundLocalClient()
        {
            var clock = Stopwatch.StartNew();
            return new EmbeddedRelayClient(port => new EmbeddedRelayWorldPort(port), () => clock.ElapsedMilliseconds);
        }

        // Capture the exact local endpoint lease and native ownership cleanup for this attempt,
        // including while its dial is pending. Reconnect retires old before new and never falls
        // back. Release must never look up a connection by raw ID; it belongs to this attempt.
        internal bool TryBegin(EmbeddedSteamRelayTarget target, IPEndPoint boundLocalClient, Attempt previous,
            Func<bool> localStillBound, Action<Attempt, EmbeddedRelayClientEnd> release, out Attempt attempt) =>
            TryBegin(target, boundLocalClient, previous, localStillBound, release, allowLastLoss: false, out attempt);

        private bool TryBegin(EmbeddedSteamRelayTarget target, IPEndPoint boundLocalClient, Attempt previous,
            Func<bool> localStillBound, Action<Attempt, EmbeddedRelayClientEnd> release, bool allowLastLoss, out Attempt attempt)
        {
            attempt = null;
            if (!OnOwner || _changing || _pumping || _observing || !target.IsValid ||
                localStillBound == null || release == null ||
                boundLocalClient == null || !IPAddress.Loopback.Equals(boundLocalClient.Address) ||
                boundLocalClient.Port == 0 || _generation == long.MaxValue) return false;

            var old = _current;
            bool recovering = allowLastLoss && old == null && previous != null && ReferenceEquals(_lastLoss, previous);
            if (!recovering && !ReferenceEquals(old?.Attempt, previous)) return false;

            int clientPort = boundLocalClient.Port;
            _changing = true;
            try
            {
                if (!Observes(localStillBound) || !ReferenceEquals(_current, old) ||
                    (recovering && !ReferenceEquals(_lastLoss, previous))) return false;
                if (old != null)
                {
                    Retire(old, EmbeddedRelayClientEnd.Replaced);
                    if (!Observes(localStillBound)) return false;
                }
                _lastLoss = null;
                attempt = new Attempt(target, ++_generation, clientPort);
                _current = new State { Attempt = attempt, LocalStillBound = localStillBound, Release = release };
                return true;
            }
            finally { _changing = false; }
        }

        internal bool TryReconnect(Attempt previous, IPEndPoint boundLocalClient,
            Func<bool> localStillBound, Action<Attempt, EmbeddedRelayClientEnd> release, out Attempt attempt)
        {
            attempt = null;
            return previous != null && TryBegin(previous.Target, boundLocalClient, previous,
                localStillBound, release, allowLastLoss: true, out attempt);
        }

        internal bool IsPending(Attempt attempt) => !_changing && !_pumping && !_observing && OwnsPending(attempt);

        private bool OwnsPending(Attempt attempt) => OnOwner && attempt != null &&
            ReferenceEquals(_current?.Attempt, attempt) && _current.Binding == null;

        // Only a verified connected peer on the exact native lifetime may publish the private UDP
        // endpoint. A numeric connection ID is never sufficient and a spent manager is not reusable.
        internal bool TryBind(Attempt attempt, object nativeLifetime, uint handle, ulong remoteAccount,
            Func<bool> stillConnected, Func<byte[], int, EmbeddedRelaySendResult> send, out Binding binding)
        {
            binding = null;
            if (!IsPending(attempt) || nativeLifetime == null || handle == 0 || stillConnected == null || send == null ||
                remoteAccount != attempt.Target.Account || _usedConnections.TryGetValue(nativeLifetime, out _))
                return false;

            var state = _current;
            IEmbeddedWorldDatagrams candidate = null;
            Exception primary = null;
            _changing = true;
            try
            {
                // A verified candidate manager is spent once, even if its native or UDP
                // proof is lost before publication. Reconnect must present a fresh manager.
                _usedConnections.Add(nativeLifetime, attempt);
                if (!CheckNative(state, stillConnected)) return false;
                for (int i = 0; i < PortAttempts; i++)
                {
                    candidate = _openLoopback(attempt.ClientPort);
                    if (candidate == null || !ReferenceEquals(_current, state)) return false;
                    var endpoint = candidate.LocalEndpoint;
                    if (endpoint == null || !IPAddress.Loopback.Equals(endpoint.Address) ||
                        endpoint.Port == 0 || endpoint.Port == attempt.ClientPort) return false;
                    int port = endpoint.Port;
                    if (!_usedPorts[port])
                    {
                        if (!CheckNative(state, stillConnected)) return false;
                        // No socket receive can identify a delayed UDP datagram's old generation.
                        // Never reassign a previously published port during this client lifetime.
                        var next = new Binding(attempt, handle);
                        _usedPorts[port] = true;
                        state.NativeLifetime = nativeLifetime;
                        state.NativeStillConnected = stillConnected;
                        state.Send = send;
                        state.Port = candidate;
                        state.BoundPort = port;
                        state.Binding = next;
                        candidate = null;
                        binding = next;
                        return true;
                    }
                    var unusable = candidate;
                    candidate = null;
                    ClosePort(unusable);
                    if (!ReferenceEquals(_current, state)) return false;
                }
                return false;
            }
            catch (SocketException) { return false; }
            catch (Exception e) { primary = e; throw; }
            finally
            {
                try { ReleaseResources(candidate, () => { if (state.Binding == null) Retire(state, EmbeddedRelayClientEnd.LinkFailed); }); }
                catch (Exception e)
                {
                    if (ReferenceEquals(_lastLoss, attempt)) _lastLoss = null;
                    if (primary != null) throw new AggregateException("Relay client binding and cleanup both failed.", primary, e);
                    throw;
                }
                finally { _changing = false; }
            }
        }

        // Read immediately before the ordinary loopback dial on the owner thread. A detached
        // Binding is only an identity token and cannot return or resurrect its old UDP endpoint.
        internal bool TryGetLoopbackEndpoint(Binding binding, out IPEndPoint endpoint)
        {
            endpoint = null;
            var state = Current(binding);
            if (!CheckBound(state)) return false;
            endpoint = new IPEndPoint(IPAddress.Loopback, state.BoundPort);
            return true;
        }

        internal bool FromSteam(Binding binding, object nativeLifetime, uint handle, IntPtr borrowed, int length)
        {
            var state = Current(binding);
            if (state == null || !ReferenceEquals(state.NativeLifetime, nativeLifetime) || binding.Handle != handle ||
                borrowed == IntPtr.Zero || length <= 0 || length > DatagramTunnel.MaxDatagram) return false;
            long now = _now();
            return CheckBound(state) && state.ToLocal.Add(null, borrowed, length, now);
        }

        // One bounded private UDP pump. The outer SDK owner delivers copied callbacks separately;
        // never call Facepunch's recursively draining ConnectionManager.Receive from here.
        internal void Pump(Binding binding)
        {
            var state = Current(binding);
            if (state == null || _changing || _pumping) return;
            _pumping = true;
            try
            {
                long now = _now();
                for (int i = 0; i < EmbeddedRelayAdapter.BatchPerRoute && CheckBound(state); i++)
                {
                    byte[] data = state.ToLocal.Take(now);
                    if (data == null) break;
                    state.Port.TrySend(data);
                }
                for (int i = 0; i < EmbeddedRelayAdapter.BatchPerRoute && CheckBound(state); i++)
                {
                    if (!state.Port.TryRead(_scratch, out int length)) break;
                    if (!CheckBound(state)) return;
                    if (length <= 0 || length > DatagramTunnel.MaxDatagram) continue;
                    if (state.Send(_scratch, length) == EmbeddedRelaySendResult.ConnectionLost)
                    { Retire(state, EmbeddedRelayClientEnd.ConnectionLost); return; }
                }
            }
            catch (SocketException) { Retire(state, EmbeddedRelayClientEnd.LinkFailed); }
            catch (ObjectDisposedException) { Retire(state, EmbeddedRelayClientEnd.LinkFailed); }
            finally { _pumping = false; }
        }

        // The local client has said goodbye and closed its socket. Its last datagrams are already in
        // this port. Deliver them before the caller stops the attempt.
        internal void FlushDeparture(Binding binding)
        {
            var state = Current(binding);
            if (state == null || _changing || _pumping) return;
            _pumping = true;
            try
            {
                long now = _now();
                var last = new EmbeddedRelayQueue();
                last.AddAll(state.Port, _scratch, now, EmbeddedRelayQueue.MaxDeparturePackets, EmbeddedRelayQueue.MaxDepartureBytes);
                byte[] packet;
                while (ReferenceEquals(_current, state) && Observes(state.NativeStillConnected) &&
                    (packet = last.Take(now)) != null)
                    if (state.Send(packet, packet.Length) == EmbeddedRelaySendResult.ConnectionLost) return;
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally { _pumping = false; }
        }

        internal bool Stop(Attempt attempt)
        {
            if (!OnOwner || attempt == null) return false;
            if (ReferenceEquals(_current?.Attempt, attempt)) return Retire(_current, EmbeddedRelayClientEnd.Stop);
            if (_current != null || !ReferenceEquals(_lastLoss, attempt)) return false;
            _lastLoss = null; // Explicit stop can also cancel the exact detached retry.
            return true;
        }

        // A pending dial can fail before it ever produces a Binding.
        internal bool OnDialLost(Attempt attempt) => OwnsPending(attempt) &&
            Retire(_current, EmbeddedRelayClientEnd.ConnectionLost);

        internal bool OnClosed(Binding binding, object nativeLifetime)
        {
            var state = Current(binding);
            return state != null && ReferenceEquals(state.NativeLifetime, nativeLifetime) &&
                Retire(state, EmbeddedRelayClientEnd.ConnectionLost);
        }

        internal bool IsActiveBinding(Binding binding) => Current(binding) != null;

        private State Current(Binding binding) => OnOwner && binding != null &&
            ReferenceEquals(_current?.Binding, binding) ? _current : null;

        private bool Observes(Func<bool> lease)
        {
            if (_observing) return false;
            _observing = true;
            try { return lease(); }
            catch (Exception) { return false; } // An unavailable optional carrier proof cannot authorize delivery.
            finally { _observing = false; }
        }

        private bool CheckLocal(State state)
        {
            if (_observing || state == null || !ReferenceEquals(_current, state)) return false;
            bool held = Observes(state.LocalStillBound);
            if (!ReferenceEquals(_current, state)) return false;
            if (held) return true;
            Retire(state, EmbeddedRelayClientEnd.LocalEndpointLost);
            return false;
        }

        private bool CheckBound(State state) => state?.Binding != null && CheckNative(state, state.NativeStillConnected);

        private bool CheckNative(State state, Func<bool> stillConnected)
        {
            if (!CheckLocal(state)) return false;
            bool held = Observes(stillConnected);
            if (!ReferenceEquals(_current, state)) return false;
            if (held) return CheckLocal(state);
            Retire(state, EmbeddedRelayClientEnd.ConnectionLost);
            return false;
        }

        private bool Retire(State state, EmbeddedRelayClientEnd reason)
        {
            if (state == null || !ReferenceEquals(_current, state)) return false;
            _current = null;
            _lastLoss = reason == EmbeddedRelayClientEnd.ConnectionLost || reason == EmbeddedRelayClientEnd.LocalEndpointLost
                ? state.Attempt : null;
            bool changing = _changing;
            _changing = true;
            state.ToLocal.Clear();
            try { ReleaseResources(state.Port, () => state.Release(state.Attempt, reason)); }
            catch
            {
                // A failed native owner release cannot authorize a recovery dial.
                if (ReferenceEquals(_lastLoss, state.Attempt)) _lastLoss = null;
                throw;
            }
            finally { _changing = changing; }
            return true;
        }

        private static void ClosePort(IEmbeddedWorldDatagrams port)
        {
            try { port?.Dispose(); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        private static void ReleaseResources(IEmbeddedWorldDatagrams port, Action release)
        {
            Exception failure = null;
            try { ClosePort(port); }
            catch (Exception e) { failure = e; }
            try { release(); }
            catch (Exception e) when (failure != null)
            { throw new AggregateException("Relay client port and native owner cleanup both failed.", failure, e); }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
