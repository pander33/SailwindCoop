using System;
using Steamworks;
using Steamworks.Data;

namespace SailwindCoop.Net
{
    // Bind after the exact manager has finished its connected callback and published its SDK state.
    // The returned callback object is carried with that manager, never looked up by raw Id.
    // Dial, bounded SDK receive and actual native teardown remain with that owner.
    internal sealed class FacepunchRelayClientDatagrams
    {
        private readonly EmbeddedRelayClient _client;
        private readonly ConnectionManager _manager;
        private readonly Connection _connection;
        internal EmbeddedRelayClient.Binding Binding { get; }

        private FacepunchRelayClientDatagrams(EmbeddedRelayClient client, ConnectionManager manager,
            Connection connection, EmbeddedRelayClient.Binding binding)
        { _client = client; _manager = manager; _connection = connection; Binding = binding; }

        internal static bool TryBind(EmbeddedRelayClient client, EmbeddedRelayClient.Attempt attempt,
            ConnectionManager connected, out FacepunchRelayClientDatagrams bound)
        {
            bound = null;
            if (client == null || !client.IsPending(attempt) || connected == null || !connected.Connected) return false;
            Connection connection = connected.Connection;
            ConnectionInfo info = connected.ConnectionInfo;
            if (connection.Id == 0 || info.State != ConnectionState.Connected ||
                !FacepunchRelayDatagrams.TryAccount(info.Identity, out ulong remote) || remote != attempt.Target.Account)
                return false;

            EmbeddedRelaySendResult Send(byte[] data, int length) =>
                connected.Connected && connected.Connection.Id == connection.Id
                    ? FacepunchRelayDatagrams.Send(connection, data, length)
                    : EmbeddedRelaySendResult.ConnectionLost;

            bool StillConnected()
            {
                var current = connected.ConnectionInfo;
                return connected.Connected && connected.Connection.Id == connection.Id &&
                    current.State == ConnectionState.Connected &&
                    FacepunchRelayDatagrams.TryAccount(current.Identity, out ulong observed) && observed == remote;
            }

            if (!client.TryBind(attempt, connected, connection.Id, remote, StillConnected, Send, out var binding))
                return false;
            bound = new FacepunchRelayClientDatagrams(client, connected, connection, binding);
            return true;
        }

        internal static bool TryBindForSession(Runtime.DedicatedClientSession session,
            EmbeddedRelayClient.Attempt attempt, ConnectionManager connected, out FacepunchRelayClientDatagrams bound)
        {
            bound = null;
            if (session == null || attempt == null || connected == null) return false;
            FacepunchRelayClientDatagrams created = null;
            if (!session.TryCompleteEmbeddedRelayBindVia(attempt, (client, att) =>
                TryBind(client, att, connected, out created) ? created.Binding : null, out _))
                return false;
            bound = created;
            return bound != null;
        }

        // Let the exact retained probe retire this binding on a native state/identity change,
        // rather than merely dropping a callback while leaving stale queued bytes pumpable.
        internal bool OnMessage(ConnectionManager sender, IntPtr borrowed, int length) =>
            ReferenceEquals(sender, _manager) && _client.FromSteam(Binding, sender, _connection.Id, borrowed, length);

        internal bool OnClosed(ConnectionManager sender) =>
            ReferenceEquals(sender, _manager) && _client.OnClosed(Binding, sender);
    }
}
