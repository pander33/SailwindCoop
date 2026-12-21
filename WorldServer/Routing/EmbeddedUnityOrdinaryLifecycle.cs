#if EMBEDDED_OWNER_UNITY_QA
using System.Net;
using LiteNetLib;

namespace SailwindCoop.WorldServer
{
    public sealed partial class LiteNetLibWorldTransport
    {
        private bool _unityOwnerOrdinarySelected;
        internal bool IsBoundUnityQaOrdinary =>
            _unityOwnerOrdinarySelected && !_disposed && _net.IsRunning && _net.LocalPort > 0;

        internal bool MatchesUnityQaOrdinaryMappedPeer(uint session, int clientPort) =>
            IsBoundUnityQaOrdinary && session != 0u && clientPort > 0 &&
            _peersById.TryGetValue(session, out var peer) && peer.ConnectionState == ConnectionState.Connected &&
            _peerIdsByLiteId.TryGetValue(peer.Id, out uint reverse) && reverse == session &&
            IPAddress.Loopback.Equals(peer.Address) && peer.Port == clientPort;

        // Only the staged candidate lifecycle calls this. No alternative
        // connection key, peer-map path, event routing or application policy.
        internal bool TryBindUnityQaOrdinaryLoopback()
        {
            if (!IsIdleUnboundCandidate || _unityOwnerOrdinarySelected || _unityOwnerQuarantineSelected)
                return false;
            _unityOwnerOrdinarySelected = true;
            _maxClients = 1;
            LanHostProvider = null;
            _net.IPv6Enabled = false;
            _net.UnconnectedMessagesEnabled = false;
            _net.BroadcastReceiveEnabled = false;
            if (!RecordBind(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0)) || !IsBoundUnityQaOrdinary)
                return false;
            CreateUnityQaGuestObservation();
            return true;
        }
    }
}
#endif
