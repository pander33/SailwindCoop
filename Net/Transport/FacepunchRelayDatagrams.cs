using System;
using Steamworks;
using Steamworks.Data;

namespace SailwindCoop.Net
{
    // Dormant Facepunch boundary derived from a75d338e. This object borrows an already-connected
    // handle, and captures exactly one callback lifetime. It never accepts a connection, starts
    // Steam, publishes a lobby, grants a role, or closes an independently owned/reused native ID.
    internal sealed class FacepunchRelayDatagrams : IEmbeddedRelayPeer
    {
        private readonly EmbeddedRelayAdapter _host;
        private readonly Connection _connection;
        internal EmbeddedRelayAdapter.Binding Binding { get; private set; }
        public ulong Account { get; }
        public uint Handle => _connection.Id;

        private FacepunchRelayDatagrams(EmbeddedRelayAdapter host, Connection connection, ulong account)
        {
            _host = host;
            _connection = connection;
            Account = account;
        }

        // remote must be the transport's verified peer on this exact connection, not a join-link or
        // a self-reported player ID. The controller registers the returned object for this generation.
        internal static bool TryBind(EmbeddedRelayAdapter host, Connection connection, NetIdentity remote,
            long generation, EmbeddedRelayAdapter.Binding expectedOld, out FacepunchRelayDatagrams bound)
        {
            bound = null;
            if (host == null || !host.RunningOnOwner || connection.Id == 0 || !TryAccount(remote, out ulong account)) return false;
            var peer = new FacepunchRelayDatagrams(host, connection, account);
            if (!host.TryBind(peer, generation, expectedOld, out var key)) return false;
            peer.Binding = key;
            bound = peer;
            return true;
        }

        // Use the object captured at registration (including on delayed callbacks), never resolve a
        // new object from a raw handle. Accept owns/copies the bytes before the SDK releases memory.
        internal bool OnMessage(Connection connection, NetIdentity sender, IntPtr data, int length) =>
            _host.IsCurrent(Binding) && connection.Id == Handle && data != IntPtr.Zero && length > 0 &&
            length <= DatagramTunnel.MaxDatagram && TryAccount(sender, out ulong account) && account == Account &&
            _host.FromSteam(Binding, this, data, length);

        internal bool OnClosed() => _host.Retire(Binding);

        private static bool TryAccount(NetIdentity sender, out ulong account)
        {
            account = 0;
            try { if (sender.IsSteamId) account = (ulong)sender.SteamId; }
            catch (Exception e) when (Unavailable(e)) { return false; }
            return account != 0;
        }

        bool IEmbeddedRelayPeer.TrySendUnreliable(byte[] bytes)
        {
            if (!_host.IsCurrent(Binding)) return false;
            try { return _connection.SendMessage(bytes, 0, bytes.Length,
                SendType.Unreliable | SendType.NoNagle | SendType.NoDelay) == Result.OK; }
            catch (Exception e) when (Unavailable(e)) { _host.Retire(Binding); return false; }
        }

        private static bool Unavailable(Exception e) => e is DllNotFoundException || e is EntryPointNotFoundException ||
            e is BadImageFormatException || e is InvalidOperationException || e is TypeInitializationException;
    }
}
