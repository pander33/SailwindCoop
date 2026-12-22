using System.Net;
using LiteNetLib;

namespace SailwindCoop.WorldServer
{
    public sealed partial class LiteNetLibWorldTransport
    {
        internal EmbeddedWorldOrigin RequiredLoopbackOwner { get; private set; }
        private bool _isLanOwnerBind;
        private bool HasOwnerLoopback => RequiredLoopbackOwner != null;
        internal bool IsBoundEmbeddedOwnerLoopback =>
            HasOwnerLoopback && !_disposed && _net.IsRunning && _net.LocalPort > 0;
        internal bool IsBoundEmbeddedOwnerLan =>
            _isLanOwnerBind && IsBoundEmbeddedOwnerLoopback;

        internal bool MatchesEmbeddedLoopbackPeer(uint session, int clientPort) =>
            IsBoundEmbeddedOwnerLoopback && session != 0u && clientPort > 0 &&
            _peersById.TryGetValue(session, out var peer) && peer.ConnectionState == ConnectionState.Connected &&
            _peerIdsByLiteId.TryGetValue(peer.Id, out uint reverse) && reverse == session &&
            IPAddress.Loopback.Equals(peer.Address) && peer.Port == clientPort &&
            _net.TryGetPeerById(peer.Id, out var current) && ReferenceEquals(peer, current);

        // Only the staged candidate lifecycle calls this. No alternative
        // connection key, peer-map path, event routing or application policy.
        internal bool TryBindEmbeddedOwnerLoopback(EmbeddedWorldOrigin origin)
        {
            if (origin == null || !IsIdleUnboundCandidate || HasOwnerLoopback || _paidFixtureLoopback) return false;
#if EMBEDDED_OWNER_UNITY_QA
            if (_unityOwnerQuarantineSelected) return false;
#endif
            bool bound = false;
            try
            {
                RequiredLoopbackOwner = origin;
                _isLanOwnerBind = false;
                _maxClients = 1;
                LanHostProvider = null;
                _net.IPv6Enabled = false;
                _net.UnconnectedMessagesEnabled = false;
                _net.BroadcastReceiveEnabled = false;
                if (!RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0)) || !IsBoundEmbeddedOwnerLoopback)
                    return false;
#if EMBEDDED_OWNER_UNITY_QA
                CreateUnityQaGuestObservation();
#endif
                return bound = true;
            }
            finally
            {
                if (!bound) ResetFailedOwnerBind();
            }
        }

        // Canonical LAN/VPN bind for M4 guest hosting. The owner route still strictly
        // requires IPAddress.Loopback + EmbeddedWorldOrigin; guests are gated by
        // EmbeddedGuestAdmission and LanHostProvider stays null until admission installs a gated provider.
        internal bool TryBindEmbeddedOwnerLan(EmbeddedWorldOrigin origin, int listenPort, bool enableLanDiscovery)
        {
            if (origin == null || !IsIdleUnboundCandidate || HasOwnerLoopback || _paidFixtureLoopback ||
                listenPort < 0 || listenPort > ushort.MaxValue) return false;
#if EMBEDDED_OWNER_UNITY_QA
            if (_unityOwnerQuarantineSelected) return false;
#endif
            bool bound = false;
            try
            {
                RequiredLoopbackOwner = origin;
                _isLanOwnerBind = true;
                _maxClients = 1;
                LanHostProvider = null;
                _net.IPv6Enabled = false;
                _net.UnconnectedMessagesEnabled = enableLanDiscovery;
                _net.BroadcastReceiveEnabled = enableLanDiscovery;
                if (!RecordBind(_net.Start(IPAddress.Any, IPAddress.IPv6Any, listenPort)) || !IsBoundEmbeddedOwnerLan)
                    return false;
                return bound = true;
            }
            finally
            {
                if (!bound) ResetFailedOwnerBind();
            }
        }

        internal void AbortFailedOwnerBind() => ResetFailedOwnerBind();

        private void ResetFailedOwnerBind()
        {
            LanHostProvider = null;
            _embeddedAdmission?.Close();
            _embeddedAdmission = null;
            _embeddedAdmissionPending?.Clear();
            RequiredLoopbackOwner = null;
            _isLanOwnerBind = false;
            _net.UnconnectedMessagesEnabled = false;
            _net.BroadcastReceiveEnabled = false;
            try { if (_net.IsRunning) _net.Stop(); } catch { }
        }
    }
}
