#if EMBEDDED_OWNER_UNITY_QA
using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal readonly struct PrivateQaAdmissionObservation
        {
            internal readonly long Ticket;
            internal readonly NetPeer Peer;
            internal readonly string World;
            internal readonly Guid Player;
            internal readonly uint NetId;
            internal readonly ScopedJoinKey Scope;

            internal PrivateQaAdmissionObservation(long ticket, NetPeer peer, string world, Guid player,
                uint netId, ScopedJoinKey scope)
            {
                Ticket = ticket;
                Peer = peer;
                World = world;
                Player = player;
                NetId = netId;
                Scope = scope;
            }
        }

        internal NetPeer PrivateQaIncomingManifestPeer { get; private set; }
        private bool _privateQaProceedSendReturned;
        private long _privateQaCompareTicket;
        private NetPeer _privateQaComparePeer;
        private PrivateQaAdmissionObservation _privateQaPublishedJoin;
        private EmbeddedUnityClientOfferCapture _privateQaComparedOffer;

        internal void ObservePrivateQaCleanManifest(long ticket, NetPeer incomingPeer,
            EmbeddedUnityClientOfferCapture captured)
        {
            // The normal local response call returned from PeerExt.Send for this exact
            // incoming peer. This is not proof of receipt or approved catalog;
            // the consumer must correlate the actual server offer separately.
            if (ticket <= 0L || ticket != JoinTicket || State != DedicatedClientState.CheckingMods ||
                !_privateQaProceedSendReturned || !ReferenceEquals(PrivateQaIncomingManifestPeer, incomingPeer) ||
                !IsConnected || !IsServerPeer(incomingPeer) || !IsolatedUnityQa.IsNumericFixtureEndpoint(Host)) return;
            _privateQaCompareTicket = ticket;
            _privateQaComparePeer = incomingPeer;
            if (captured?.Link is EmbeddedHostController.PrivateQaOwnerLink link &&
                captured.Matches(link, incomingPeer, ticket) &&
                CoopBehaviour.Instance?.EmbeddedHost?.IsPrivateUnityQaOfferLinkObservable(link) == true)
                _privateQaComparedOffer = captured;
        }

        internal bool TryReadPrivateQaComparedOffer(EmbeddedHostController.PrivateQaOwnerLink link,
            PrivateQaAdmissionObservation published, out EmbeddedUnityOfferDescriptor description)
        {
            description = null;
            var captured = _privateQaComparedOffer;
            if (captured == null || !captured.Matches(link, published.Peer, published.Ticket) ||
                !TryReadPrivateQaAdmission(out var current) || current.Ticket != published.Ticket ||
                !ReferenceEquals(current.Peer, published.Peer) || !current.Scope.Equals(published.Scope))
                return false;
            description = captured.Description;
            return true;
        }

        internal void ClearPrivateQaComparedOffer(EmbeddedHostController.PrivateQaOwnerLink link)
        {
            if (link != null && ReferenceEquals(_privateQaComparedOffer?.Link, link))
                _privateQaComparedOffer = null;
        }

        private void ObservePrivateQaPublishedJoin(long ticket)
        {
            if (ticket <= 0L || ticket != JoinTicket || ticket != _privateQaCompareTicket ||
                !IsConnected || !ReferenceEquals(_serverPeer, _privateQaComparePeer) ||
                !HasPublishedWorldSession || !SupportsScopedAuthorityV1 || !MatchesScopedSession(_scopedJoin) ||
                string.IsNullOrEmpty(WorldId) || PlayerId == Guid.Empty || AssignedNetId == 0u) return;
            _privateQaPublishedJoin = new PrivateQaAdmissionObservation(
                ticket, _serverPeer, WorldId, PlayerId, AssignedNetId, _scopedJoin);
        }

        // Historical clean compare or a provisional scoped projection is not a
        // signal. Revalidate every read against the exact currently published join.
        internal bool TryReadPrivateQaAdmission(out PrivateQaAdmissionObservation observation)
        {
            var captured = _privateQaPublishedJoin;
            if (captured.Ticket > 0L && captured.Ticket == JoinTicket && IsConnected &&
                ReferenceEquals(captured.Peer, _serverPeer) && HasPublishedWorldSession &&
                SupportsScopedAuthorityV1 && captured.Scope.Equals(_scopedJoin) && MatchesScopedSession(_scopedJoin) &&
                captured.World == WorldId && captured.Player == PlayerId && captured.NetId == AssignedNetId)
            {
                observation = captured;
                return true;
            }
            observation = default;
            return false;
        }

        private void ResetPrivateQaAdmissionObservation()
        {
            PrivateQaIncomingManifestPeer = null;
            _privateQaProceedSendReturned = false;
            _privateQaCompareTicket = 0L;
            _privateQaComparePeer = null;
            _privateQaPublishedJoin = default;
            _privateQaComparedOffer = null;
        }
    }
}
#endif
