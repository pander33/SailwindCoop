using System;

namespace SailwindCoop.Net
{
    internal enum EmbeddedRelaySendResult { Dropped, Sent, ConnectionLost }

    // One callback object for one observed connection of one published Embedded attempt.
    // It owns neither the native SDK handle nor WorldServer admission. Only the exact
    // lifetime may create/retire its UDP mapping; callback identities are not credentials.
    internal sealed class EmbeddedRelayGuestRoute : IEmbeddedRelayPeer
    {
        private readonly EmbeddedRelayLifetime _lifetime;
        private readonly EmbeddedRelayLifetime.Attempt _attempt;
        private readonly Func<byte[], EmbeddedRelaySendResult> _send;
        internal EmbeddedRelayAdapter.Binding Binding { get; private set; }
        public ulong Account { get; }
        public uint Handle { get; }

        private EmbeddedRelayGuestRoute(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.Attempt attempt,
            ulong account, uint handle, Func<byte[], EmbeddedRelaySendResult> send)
        {
            _lifetime = lifetime;
            _attempt = attempt;
            Account = account;
            Handle = handle;
            _send = send;
        }

        // Reconnecting is an explicit compare-and-swap on the exact callback object.
        // Pass null only for a new route (or after the previous route was retired).
        internal static bool TryRegister(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit,
            ulong account, uint handle, EmbeddedRelayGuestRoute previous, Func<bool> mayAcceptTransport,
            Func<byte[], EmbeddedRelaySendResult> send, out EmbeddedRelayGuestRoute route)
        {
            route = null;
            if (lifetime == null || permit == null || account == 0 || handle == 0 ||
                mayAcceptTransport == null || send == null ||
                (previous != null && (!ReferenceEquals(previous._lifetime, lifetime) ||
                    !ReferenceEquals(previous._attempt, permit.Attempt) || previous.Account != account ||
                    previous.Binding == null))) return false;

            var candidate = new EmbeddedRelayGuestRoute(lifetime, permit.Attempt, account, handle, send);
            if (!lifetime.TryRegisterGuest(permit, candidate, previous?.Binding, mayAcceptTransport, out var binding))
                return false;
            candidate.Binding = binding;
            route = candidate;
            return true;
        }

        internal bool IsCurrent => _lifetime.IsGuestCurrent(_attempt, Binding);

        internal bool OnBorrowedDatagram(uint handle, ulong account, IntPtr data, int length) =>
            handle == Handle && account == Account && data != IntPtr.Zero &&
            length > 0 && length <= DatagramTunnel.MaxDatagram &&
            _lifetime.FromGuest(_attempt, Binding, this, data, length);

        // Callbacks must use their exact captured route, never look it up by a reused native ID.
        internal bool OnClosed() => _lifetime.RetireGuest(_attempt, Binding);

        bool IEmbeddedRelayPeer.TrySendUnreliable(byte[] datagram)
        {
            if (!IsCurrent) return false;
            var result = _send(datagram);
            if (result == EmbeddedRelaySendResult.ConnectionLost) OnClosed();
            return result == EmbeddedRelaySendResult.Sent;
        }
    }
}
