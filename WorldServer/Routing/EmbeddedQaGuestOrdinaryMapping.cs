#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Net;
using LiteNetLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedQaGuestCarrierWindow
    {
        private sealed class OrdinaryMapping
        {
            internal readonly object AcceptedPeer;
            internal readonly long AcceptanceStamp;
            internal readonly EmbeddedQaGuestMembershipLease Membership;
            internal readonly Func<uint, WorldClientSession> ReadStockMap;
            internal readonly Func<uint, bool> TrackStockMap;
            internal bool Taken;
            internal uint AssignedSession;

            internal OrdinaryMapping(object accepted, long acceptanceStamp, EmbeddedQaGuestMembershipLease membership,
                Func<uint, WorldClientSession> readStockMap, Func<uint, bool> trackStockMap)
            {
                AcceptedPeer = accepted; AcceptanceStamp = acceptanceStamp; Membership = membership;
                ReadStockMap = readStockMap; TrackStockMap = trackStockMap;
            }
        }

        // Armed only by the A coordinator with its exact selection, leased
        // reservation and separately elected ordinary pending carrier handle.
        // On success the window owns the lease through disconnect/expiry.
        internal bool TryArmOrdinaryMapping(Ticket reservation, EmbeddedQaGuestPlanMailbox.Selection selection,
            object acceptedPeer, long acceptanceStamp, EmbeddedQaGuestMembershipLease membership, Func<bool> stillElectedPending,
            Func<uint, WorldClientSession> readStockMap, Func<uint, bool> trackStockMap)
        {
            var entry = _pending;
            if (!Owns(reservation, entry) || _busy || acceptedPeer == null || membership == null ||
                stillElectedPending == null || readStockMap == null || trackStockMap == null ||
                !ReferenceEquals(entry.Selection, selection) || entry.Peer != null || entry.Mapping != null)
                return false;

            _busy = true;
            try
            {
                if (!stillElectedPending() || !CheckExact(entry) || !membership.IsCurrent(selection) ||
                    !stillElectedPending() || !ReferenceEquals(_pending, entry) || _closed ||
                    entry.Peer != null || entry.Mapping != null || !IsWithin(entry)) return false;
                entry.Mapping = new OrdinaryMapping(acceptedPeer, acceptanceStamp, membership, readStockMap, trackStockMap);
                return true;
            }
            catch (Exception) { return false; }
            finally { _busy = false; }
        }

        // Runs after the stock connected callback has populated both maps.
        // Consuming this never accepts a socket, alters policy, or sends a
        // challenge. It can only associate the exact not-yet-authenticating B.
        internal bool TryBindPublishedOrdinaryMapping(object peer, uint id, long acceptanceStamp)
        {
            var entry = _pending;
            var map = entry?.Mapping;
            if (_closed || _busy || map == null || map.Taken || !ReferenceEquals(map.AcceptedPeer, peer))
                return false;

            map.Taken = true; // Never retry the same choice at a duplicate or replacement callback.
            map.AssignedSession = id;
            bool retained = false;
            try
            {
                if (map.AcceptanceStamp != acceptanceStamp || !entry.Selection.Owner.IsDistinctGuestSession(id) ||
                    !CheckExact(entry)) return false;
                var session = map.ReadStockMap(id);
                var challenge = session?.Challenge;
                bool HasFreshMappedSession() => IsFreshMappedSession(session, id, challenge) &&
                    ReferenceEquals(_pending, entry) && !_closed && IsWithin(entry) &&
                    ReferenceEquals(map.ReadStockMap(id), session) &&
                    ReferenceEquals(_pending, entry) && !_closed && IsWithin(entry) &&
                    IsFreshMappedSession(session, id, challenge);

                return retained = HasFreshMappedSession() &&
                    map.Membership.TryBindCarrier(entry.Selection, entry.Ticket, id) && HasFreshMappedSession() &&
                    map.Membership.TryBindOrdinarySession(entry.Selection, entry.Ticket, session) &&
                    HasFreshMappedSession() && map.TrackStockMap(id) &&
                    ReferenceEquals(entry.Peer, peer) && ReferenceEquals(entry.Candidate, session) && entry.Session == id &&
                    map.Membership.MatchesCurrentCarrier(entry.Selection, entry.Ticket, id) && HasFreshMappedSession();
            }
            catch (Exception) { return false; }
            finally
            {
                if (!retained && ReferenceEquals(_pending, entry)) DropPending();
            }
        }

        private static bool IsFreshMappedSession(WorldClientSession session, uint id, byte[] challenge) =>
            session != null && id != 0u && session.SessionId == id && session.Routing.PeerSessionId == id &&
            challenge?.Length == 32 && ReferenceEquals(session.Challenge, challenge) && !session.ChallengeIssued &&
            session.Stage == PeerJoinStage.Connected && session.PlayerId == Guid.Empty && session.NetId == 0u &&
            !session.Routing.IsPlaying && session.PendingAuthPlayerId == Guid.Empty && session.PendingAuthHello == null &&
            string.IsNullOrEmpty(session.PendingAuthPubKeyHex) && session.OfferedModCatalog == null;

        internal void ForgetAcceptedBeforeMapping(object peer)
        {
            var map = _pending?.Mapping;
            if (map != null && !map.Taken && ReferenceEquals(map.AcceptedPeer, peer)) DropPending();
        }
    }

    internal sealed partial class EmbeddedStartCandidates
    {
        // The authorized coordinator does not yet exist. Do not select a raw
        // NetPeer merely from localhost, a connection key or an endpoint.
        internal bool TryArmUnityQaGuestOrdinaryMapping(Ticket candidate,
            EmbeddedQaGuestPlanMailbox.Selection chosen, EmbeddedQaGuestCarrierWindow.Ticket reservation,
            NetPeer electedPendingOrdinaryPeer, EmbeddedQaGuestMembershipLease membership)
        {
            var host = _host;
            var carrier = _transport;
            if (!(chosen?.Owner.Link is EmbeddedHostController.PrivateQaOwnerLink link) ||
                reservation == null || membership == null || electedPendingOrdinaryPeer == null ||
                !ReferenceEquals(link.Preparation?.Candidate, candidate) || !HasOnlyUnityQaOwnerForNewGuest(candidate))
                return false;

            bool HasExactA() => ReferenceEquals(host, _host) && ReferenceEquals(carrier, _transport) &&
                MatchesRetainedUnityQaSelectedGuestOwner(link, chosen);
            WorldClientSession ReadMapped(uint id) =>
                HasExactA() && host.ConnectedPeerCount == 2 &&
                TryReadUnityQaGuestCarrierPeer(candidate, id, out var actualCarrier, out var actualPeer, out var session) &&
                ReferenceEquals(actualCarrier, carrier) && ReferenceEquals(actualPeer, electedPendingOrdinaryPeer)
                    ? session : null;

            return HasExactA() && carrier.TryArmUnityQaGuestStockMapping(chosen, reservation,
                electedPendingOrdinaryPeer, membership, () => HasExactA() && HasOnlyUnityQaOwnerForNewGuest(candidate),
                ReadMapped, id => TryTrackUnityQaGuestCarrier(candidate, reservation, id));
        }
    }

    public sealed partial class LiteNetLibWorldTransport
    {
        internal bool TryArmUnityQaGuestStockMapping(EmbeddedQaGuestPlanMailbox.Selection selection,
            EmbeddedQaGuestCarrierWindow.Ticket reservation, NetPeer elected, EmbeddedQaGuestMembershipLease membership,
            Func<bool> exactOwnerOnly, Func<uint, WorldClientSession> readStockMap, Func<uint, bool> trackStockMap)
        {
            // Not obtainable from a different transport, another pending
            // object with the same endpoint/ID, or A's already published map.
            if (elected == null || !_pendingAcceptTicks.TryGetValue(elected.Id, out long acceptedAt)) return false;
            bool StillElectedPending() => exactOwnerOnly() && IsBoundEmbeddedOwnerLoopback && _peersById.Count == 1 &&
                IPAddress.Loopback.Equals(elected.Address) && IsFreshUnityQaGuestAcceptance(acceptedAt) &&
                _pendingAcceptTicks.TryGetValue(elected.Id, out long currentStamp) && currentStamp == acceptedAt &&
                !_peerIdsByLiteId.ContainsKey(elected.Id) && _net.TryGetPeerById(elected.Id, out var current) &&
                ReferenceEquals(elected, current);

            return _unityQaGuestCarrier?.TryArmOrdinaryMapping(reservation, selection, elected, acceptedAt, membership,
                StillElectedPending, readStockMap, trackStockMap) == true;
        }

        private static bool IsFreshUnityQaGuestAcceptance(long stamp) =>
            unchecked((uint)(Environment.TickCount - stamp)) <= 15000u;

        private void CompleteUnityQaGuestStockMapping(NetPeer peer, uint id, bool hadAcceptance, long acceptanceStamp)
        {
            if (hadAcceptance && IsFreshUnityQaGuestAcceptance(acceptanceStamp))
                _unityQaGuestCarrier?.TryBindPublishedOrdinaryMapping(peer, id, acceptanceStamp);
            else
                ForgetUnityQaGuestUnmappedPeer(peer);
        }

        private void ForgetUnityQaGuestUnmappedPeer(NetPeer peer) =>
            _unityQaGuestCarrier?.ForgetAcceptedBeforeMapping(peer);
    }
}
#endif
