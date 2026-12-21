#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Net;
using LiteNetLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    // One instance per owned disposable candidate/transport. Not auth, ACL,
    // a routing token outside this listener, or an application session.
    internal sealed class EmbeddedUnityOwnerQuarantine
    {
        private readonly EmbeddedStartCandidates.Ticket _candidate;
        private readonly EmbeddedUnityQaOwnerPin _pin;
        private readonly EmbeddedOwnerAttemptLifetime _lifetime;
        private readonly EmbeddedOwnerConnectData _connectData;
        private NetPeer _peer;
        private uint _session;
        private EmbeddedOwnerRoute _route;
        private bool _began, _closed;

        internal EmbeddedUnityOwnerQuarantine(EmbeddedStartCandidates.Ticket candidate, EmbeddedUnityQaOwnerPin pin)
        {
            _candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
            _pin = pin ?? throw new ArgumentNullException(nameof(pin));
            _lifetime = new EmbeddedOwnerAttemptLifetime(pin.PlayerId, pin.PublicKey);
            _connectData = new EmbeddedOwnerConnectData(_lifetime);
        }

        internal bool TryIssue(out string token)
        {
            token = null;
            if (_closed || _began) return false;
            _began = true;
            return _connectData.TryBegin(out _, out token);
        }

        internal void HandleConnectionRequest(ConnectionRequest request)
        {
            string token = null;
            if (!_closed)
            {
                try { token = request.Data?.GetString(64); }
                catch { }
            }
            if (_closed || !_connectData.TryHandle(request, token)) request.Reject();
        }

        internal void ObserveConnected(NetPeer peer, uint session)
        {
            if (_closed || peer == null || _peer != null || !_connectData.TryClaimAcceptedPeer(peer, session, out var route))
            {
                peer?.Disconnect();
                return;
            }
            _peer = peer;
            _session = session;
            _route = route;
        }

        internal bool IsSameQuarantinedPeer(EmbeddedStartCandidates.Ticket currentCandidate,
            EmbeddedUnityQaOwnerPin currentPin, NetPeer currentPeer, uint currentSession, EmbeddedOwnerRoute currentRoute)
        {
            return !_closed && ReferenceEquals(currentCandidate, _candidate) && _pin.Matches(currentPin) &&
                currentPeer != null && ReferenceEquals(currentPeer, _peer) &&
                currentPeer.ConnectionState == ConnectionState.Connected &&
                currentSession == _session && ReferenceEquals(currentRoute, _route) &&
                _lifetime.IsObservablePendingRoute(currentRoute, currentSession);
        }

        internal void ObserveDisconnected(NetPeer peer)
        {
            uint session = ReferenceEquals(_peer, peer) ? _session : 0;
            if (_connectData.ObserveDisconnect(peer, session)) Close();
        }

        internal void PollExpiry()
        {
            if (!_connectData.TryExpire(out var expired)) return;
            Close();
            expired?.Disconnect();
        }

        internal void Close()
        {
            if (_closed) return;
            _closed = true;
            _peer = null;
            _session = 0;
            _route = null;
            _connectData.CloseGeneration()?.Disconnect();
        }
    }

    public sealed partial class LiteNetLibWorldTransport
    {
        private EmbeddedUnityOwnerQuarantine _unityOwnerQuarantine;
        private bool _unityOwnerQuarantineSelected;

        // No callers in a game or server entry point. This staged listener's
        // callbacks terminate in quarantine: no normal maps/event/dispatch.
        internal bool TryBindUnityOwnerQuarantine(EmbeddedStartCandidates.Ticket candidate,
            EmbeddedUnityQaOwnerPin pin, out string token, out int port)
        {
            token = null;
            port = 0;
            if (!IsIdleUnboundCandidate || _unityOwnerQuarantineSelected || _unityOwnerOrdinarySelected ||
                candidate == null || pin == null)
                return false;
            _unityOwnerQuarantineSelected = true;
            EmbeddedUnityOwnerQuarantine quarantine = null;
            try
            {
                quarantine = new EmbeddedUnityOwnerQuarantine(candidate, pin);
                _unityOwnerQuarantine = quarantine;
                if (!quarantine.TryIssue(out var oneUseCorrelation)) return false;
                _net.IPv6Enabled = false;
                _net.UnconnectedMessagesEnabled = false;
                _net.BroadcastReceiveEnabled = false;
                if (!RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0))) return false;
                port = _net.LocalPort;
                token = oneUseCorrelation;
                return true;
            }
            finally
            {
                // Keep the quarantine sentinel after failed bind/close. This
                // transport has no path back to a normal public bind.
                if (token == null) quarantine?.Close();
            }
        }
    }
}
#endif
