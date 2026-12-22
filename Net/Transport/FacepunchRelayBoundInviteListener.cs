#if EMBEDDED_HOST_PREVIEW
using System;
using Steamworks;

namespace SailwindCoop.Net
{
    // Borrow one already-open Relay listen socket. This never creates, polls, or closes it.
    // Only the native bind owner supplies its successful Relay bind, original account and virtual port;
    // the pinned wrapper does not report listen transport or virtual port from a socket handle.
    internal sealed class FacepunchRelayBoundInviteListener
    {
        private readonly EmbeddedRelayLifetime _lifetime;
        private readonly EmbeddedRelayLifetime.Attempt _attempt;
        private readonly SocketManager _bound;
        private readonly uint _handle;
        private readonly Func<bool> _ownsBind;
        private readonly EmbeddedRelayInviteOffers.Listener _token;
        private bool _retired;

        private FacepunchRelayBoundInviteListener(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.Attempt attempt,
            SocketManager bound, uint handle, EmbeddedSteamRelayTarget target, Func<bool> ownsBind)
        {
            _lifetime = lifetime; _attempt = attempt; _bound = bound; _handle = handle; _ownsBind = ownsBind;
            _token = new EmbeddedRelayInviteOffers.Listener(target);
        }

        // The bind owner calls this on its Steam callback thread (the project's main thread).
        // ownsBind must permanently lose this exact bind before closing/replacing the manager;
        // do not pass an access checkbox, a current-by-port lookup, or the WorldServer's UDP bind.
        internal static bool TryRetainSuccessfulRelayBind(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.Attempt attempt,
            SocketManager boundRelay, ulong boundAccount, int actualVirtualPort, Func<bool> ownsBind,
            out FacepunchRelayBoundInviteListener retained)
        {
            retained = null;
            if (lifetime == null || attempt == null || boundRelay == null || ownsBind == null || !SteamLink.IsInviteAvailable ||
                SteamLink.MyId != boundAccount || !EmbeddedSteamRelayTarget.TryCreate(boundAccount, actualVirtualPort, out var target))
                return false;
            uint handle = boundRelay.Socket;
            if (handle == 0) return false;
            var candidate = new FacepunchRelayBoundInviteListener(lifetime, attempt, boundRelay, handle, target, ownsBind);
            if (candidate.ReadBoundToken() == null) return false;
            retained = candidate;
            return true;
        }

        internal bool BelongsTo(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit) =>
            ReferenceEquals(_lifetime, lifetime) && ReferenceEquals(_attempt, permit?.Attempt);

        internal EmbeddedRelayInviteOffers.Listener ReadBoundToken()
        {
            if (_retired) return null;
            try
            {
                if (_ownsBind() && !_retired && SteamLink.IsInviteAvailable && SteamLink.MyId == _token.Target.Account)
                {
                    var socket = _bound.Socket;
                    if ((uint)socket == _handle && ReferenceEquals(socket.Manager, _bound)) return _token;
                }
            }
            catch (Exception) { } // Carrier/Steam unavailable: do not advertise an observationally uncertain listener.
            _retired = true;
            return null;
        }

        // Call before native close. A final stale event on this object cannot touch a successor.
        internal void Retire() => _retired = true;
    }
}
#endif
