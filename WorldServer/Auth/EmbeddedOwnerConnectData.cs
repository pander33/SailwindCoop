using System;
using System.Net;
using System.Security.Cryptography;
using LiteNetLib;

namespace SailwindCoop.WorldServer
{
    // Private preparation only: not registered by the public UDP transport.
    // The short-lived connect value correlates one local attempt; it never
    // replaces the ordinary signed identity, mod check, or Playing proof.
    // Call only from the Embedded controller's serialized transport pump.
    internal sealed class EmbeddedOwnerConnectData
    {
        private const string Prefix = "sw_embedded_local_v1:";
        private readonly EmbeddedOwnerAttemptLifetime _lifetime;
        private EmbeddedOwnerRoute _route;
        private string _data;
        private NetPeer _peer;
        private uint _session;

        internal EmbeddedOwnerConnectData(EmbeddedOwnerAttemptLifetime lifetime)
        {
            _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        }

        // Give the value only to the controller-owned client's Connect call,
        // never to an advertised target, to logs, or to persisted settings.
        internal bool TryBegin(out EmbeddedOwnerRoute route, out string data)
        {
            route = null;
            data = null;
            if (_route != null) return false;
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            string candidate = Prefix + Convert.ToBase64String(bytes);
            Array.Clear(bytes, 0, bytes.Length);
            if (!_lifetime.TryBegin(out route)) return false;
            _route = route;
            _data = data = candidate;
            return true;
        }

        // Transport reads its connect data exactly once. An unmatched value is
        // not an owner request; its ordinary accept/reject path is unchanged.
        // On true this request is handled, including an Accept returning null.
        internal bool TryHandle(ConnectionRequest request, string receivedData)
        {
            if (request == null || _data == null || !string.Equals(_data, receivedData, StringComparison.Ordinal))
                return false;
            // The private owner route is never exposed on a remote ingress.
            // Loopback alone still proves nothing: the exact connect value
            // and subsequent normal signed profile proof are both required.
            var source = request.RemoteEndPoint;
            if (source == null || !IPAddress.IsLoopback(source.Address))
            {
                request.Reject();
                return true;
            }
            _data = null; // consume before handing it to LiteNetLib
            if (!_lifetime.CanAwaitTransport(_route))
            {
                request.Reject();
                return true; // pump collects expiry and any pending peer
            }
            try
            {
                _peer = request.Accept();
                if (_peer == null) CancelUnbound();
            }
            catch
            {
                CancelUnbound();
                throw;
            }
            return true;
        }

        internal bool TryClaimAcceptedPeer(NetPeer peer, uint session, out EmbeddedOwnerRoute route)
        {
            route = null;
            if (_peer == null || !ReferenceEquals(_peer, peer) || !_lifetime.TryClaimTransport(_route, session))
                return false;
            _session = session;
            route = _route;
            return true;
        }

        internal bool CanReceiveFromAcceptedPeer(NetPeer peer, uint session)
            => _peer != null && ReferenceEquals(_peer, peer) && _session == session &&
                _lifetime.MaintainsPendingRoute(_route, session);

        internal bool ObserveDisconnect(NetPeer peer, uint session)
        {
            if (_peer == null || !ReferenceEquals(_peer, peer) || _session != session) return false;
            if (session == 0 ? !_lifetime.TryCancel(_route, out _) : !_lifetime.ObserveDisconnect(_route, session))
                return false;
            Clear();
            return true;
        }

        internal bool TryExpire(out NetPeer peer)
        {
            peer = null;
            if (!_lifetime.TryExpire(out var retirement) || !ReferenceEquals(_route, retirement.Route))
                return false;
            peer = Clear();
            return true;
        }

        internal bool TryCancel(EmbeddedOwnerRoute route, out NetPeer peer)
        {
            peer = null;
            if (_route == null || !ReferenceEquals(_route, route) || !_lifetime.TryCancel(route, out _))
                return false;
            peer = Clear();
            return true;
        }

        internal NetPeer CloseGeneration()
        {
            _lifetime.CloseGeneration();
            return Clear();
        }

        private void CancelUnbound()
        {
            _lifetime.TryCancel(_route, out _);
            Clear();
        }

        private NetPeer Clear()
        {
            NetPeer peer = _peer;
            _route = null;
            _data = null;
            _peer = null;
            _session = 0;
            return peer;
        }
    }
}
