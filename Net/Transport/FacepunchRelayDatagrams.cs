using System;
using Steamworks;
using Steamworks.Data;

namespace SailwindCoop.Net
{
    // Dormant Facepunch boundary. Borrow an already-connected handle for one callback lifetime.
    // No listener, publication, role assignment or native close belongs here.
    internal sealed class FacepunchRelayDatagrams
    {
        private readonly EmbeddedRelayGuestRoute _route;
        internal EmbeddedRelayAdapter.Binding Binding => _route.Binding;

        private FacepunchRelayDatagrams(EmbeddedRelayGuestRoute route) { _route = route; }

        // remote must be the transport's verified peer on this exact connection, not a join link or
        // a caller-supplied player ID. The controller supplies an exact current OwnerPermit and a
        // separate per-connection transport policy observation. WorldServer still admits the player.
        internal static bool TryBind(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit,
            Connection connection, NetIdentity remote, FacepunchRelayDatagrams previous, Func<bool> mayAcceptTransport,
            out FacepunchRelayDatagrams bound)
        {
            bound = null;
            if (lifetime == null || connection.Id == 0 || mayAcceptTransport == null ||
                !lifetime.MayAdvertise(permit) || !TryAccount(remote, out ulong account)) return false;
            if (!EmbeddedRelayGuestRoute.TryRegister(lifetime, permit, account, connection.Id, previous?._route,
                mayAcceptTransport, datagram => Send(connection, datagram, datagram.Length), out var route)) return false;
            bound = new FacepunchRelayDatagrams(route);
            return true;
        }

        internal static bool TryBindForHost(Runtime.EmbeddedHostController host,
            Runtime.EmbeddedHostController.OwnerLink link, Connection connection, NetIdentity remote,
            FacepunchRelayDatagrams previous, Func<bool> mayAcceptTransport, out FacepunchRelayDatagrams bound)
        {
            bound = null;
            return host != null && host.TryGetActiveRelayPermit(link, out var lifetime, out var permit) &&
                TryBind(lifetime, permit, connection, remote, previous, mayAcceptTransport, out bound);
        }

        // Capture this object in callbacks. Even the same numeric handle can name a successor.
        internal bool OnMessage(Connection connection, NetIdentity sender, IntPtr data, int length) =>
            connection.Id == _route.Handle && data != IntPtr.Zero && length > 0 &&
            length <= DatagramTunnel.MaxDatagram && _route.IsCurrent &&
            TryAccount(sender, out ulong account) && _route.OnBorrowedDatagram(connection.Id, account, data, length);

        internal bool OnClosed() => _route.OnClosed();

        internal static bool TryAccount(NetIdentity sender, out ulong account)
        {
            account = 0;
            try { if (sender.IsSteamId) account = (ulong)sender.SteamId; }
            catch (Exception e) when (Unavailable(e)) { return false; }
            return account != 0;
        }

        internal static EmbeddedRelaySendResult Send(Connection connection, byte[] bytes, int length, bool reliable = false)
        {
            try
            {
                var result = connection.SendMessage(bytes, 0, length,
                    reliable ? SendType.Reliable | SendType.NoNagle
                        : SendType.Unreliable | SendType.NoNagle | SendType.NoDelay);
                if (result == Result.OK) return EmbeddedRelaySendResult.Sent;
                return result == Result.NoConnection ? EmbeddedRelaySendResult.ConnectionLost : EmbeddedRelaySendResult.Dropped;
            }
            catch (Exception e) when (Unavailable(e)) { return EmbeddedRelaySendResult.ConnectionLost; }
        }

        private static bool Unavailable(Exception e) => e is DllNotFoundException || e is EntryPointNotFoundException ||
            e is BadImageFormatException || e is InvalidOperationException || e is TypeInitializationException;
    }
}
