using System;
using System.Collections.Generic;
using LiteNetLib;

namespace SailwindCoop.WorldServer
{
    public sealed partial class LiteNetLibWorldTransport
    {
        private sealed class EmbeddedPendingSeat
        {
            internal readonly NetPeer Peer;
            internal readonly EmbeddedGuestAdmission.Seat Seat;
            internal EmbeddedPendingSeat(NetPeer peer, EmbeddedGuestAdmission.Seat seat) { Peer = peer; Seat = seat; }
        }

        private EmbeddedGuestAdmission _embeddedAdmission;
        // Allocated only for the explicit Embedded mode, not Dedicated/M3.
        private Dictionary<int, EmbeddedPendingSeat> _embeddedAdmissionPending;

        internal bool TryInstallEmbeddedGuestAdmission(EmbeddedWorldOrigin selectedOrigin, EmbeddedGuestAdmission admission)
        {
            if (_embeddedAdmission != null || admission == null || !IsBoundEmbeddedOwnerLoopback ||
                !ReferenceEquals(RequiredLoopbackOwner, selectedOrigin) || _pendingAcceptTicks.Count != 0 ||
                _net.ConnectedPeersCount != 0 || _peersById.Count != 0) return false;
            _embeddedAdmissionPending = new Dictionary<int, EmbeddedPendingSeat>();
            _embeddedAdmission = admission;
            return true;
        }

        private bool TryHoldEmbeddedAcceptedSeat(NetPeer peer, EmbeddedGuestAdmission.Seat seat)
        {
            if (peer == null || seat == null || _embeddedAdmissionPending.ContainsKey(peer.Id) ||
                !seat.MatchesSource(peer.Address, peer.Port)) return false;
            _embeddedAdmissionPending.Add(peer.Id, new EmbeddedPendingSeat(peer, seat));
            return true;
        }

        private bool TryMapEmbeddedAcceptedSeat(NetPeer peer, uint session, bool hadAcceptance, long stamp)
        {
            if (!_embeddedAdmissionPending.TryGetValue(peer.Id, out var pending) ||
                !ReferenceEquals(pending.Peer, peer)) return false;
            _embeddedAdmissionPending.Remove(peer.Id);
            if (hadAcceptance && unchecked((uint)(Environment.TickCount - stamp)) <= 15000u &&
                _net.TryGetPeerById(peer.Id, out var current) && ReferenceEquals(current, peer) &&
                pending.Seat.MatchesSource(peer.Address, peer.Port) &&
                _embeddedAdmission.TryAssignOrdinarySession(pending.Seat, session))
                return true;
            _embeddedAdmission.Release(pending.Seat);
            return false;
        }

        private void ForgetEmbeddedPendingSeat(int peerId)
        {
            if (_embeddedAdmissionPending == null || !_embeddedAdmissionPending.TryGetValue(peerId, out var pending))
                return;
            _embeddedAdmissionPending.Remove(peerId);
            _embeddedAdmission.Release(pending.Seat);
        }

        private bool IsOriginalEmbeddedDisconnect(NetPeer peer)
        {
            if (_embeddedAdmissionPending.TryGetValue(peer.Id, out var pending) && !ReferenceEquals(pending.Peer, peer))
                return false;
            if (!_peerIdsByLiteId.TryGetValue(peer.Id, out uint session)) return true;
            return _peersById.TryGetValue(session, out var current) && ReferenceEquals(current, peer);
        }

        private bool IsOriginalEmbeddedReceive(NetPeer peer, uint session) =>
            _peersById.TryGetValue(session, out var current) && ReferenceEquals(current, peer) &&
            _embeddedAdmission.MatchesOrdinarySource(session, peer.Address, peer.Port);
    }
}
