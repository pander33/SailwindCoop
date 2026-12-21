#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        internal bool TryDescribeUnityQaOrdinaryPort(Ticket ticket, out int port)
        {
            port = 0;
            if (!HasUnityQaOrdinaryLifecycle(ticket) || _host?.CanRetainUnityQaOrdinaryPump != true ||
                _transport?.IsBoundUnityQaOrdinary != true) return false;
            port = _transport.BoundPort;
            return true;
        }

        // Only this candidate's actual ordinary policy can report QA evidence.
        // Do not make a locked/stopping host appear open through another store.
        internal IdentityStore ReadUnityQaGuestOrdinaryIdentity(Ticket ticket, int port, EmbeddedUnityQaOwnerPin pin)
        {
            if (!TryDescribeUnityQaOrdinaryPort(ticket, out int boundPort) || boundPort != port ||
                !_ordinaryQaOwner.Matches(pin)) return null;
            var host = _host;
            return host.PreparingStop || host.IsSessionLocked ? null : host.Identity;
        }

        internal bool TryReadUnityQaOrdinaryOfferWitness(Ticket ticket, int port, out string witness)
        {
            witness = null;
            if (!TryDescribeUnityQaOrdinaryPort(ticket, out int actual) || actual != port ||
                string.IsNullOrEmpty(_ordinaryQaWitness)) return false;
            witness = _ordinaryQaWitness;
            return true;
        }

        internal bool TryConfigureUnityQaOrdinaryOfferRecorder(Ticket ticket, Func<bool> fresh) =>
            TryDescribeUnityQaOrdinaryPort(ticket, out _) &&
            _transport.TryConfigureUnityQaOfferRecorder(ticket, _ordinaryQaOwner, _ordinaryQaWitness, fresh);

        internal EmbeddedUnityOfferRecorder.Offer ReadUnityQaOrdinaryOfferSendReturned(Ticket ticket,
            DedicatedClientSession.PrivateQaAdmissionObservation client)
        {
            if (!TryDescribeUnityQaOrdinaryPort(ticket, out _) ||
                !_host.Sessions.ById.TryGetValue(client.Scope.Session, out var exactSession)) return null;
            return _transport.ReadUnityQaOrdinaryOfferSendReturned(ticket, exactSession, client.Scope.Run, client.World, client.Scope.WorldEpoch);
        }

        internal bool MatchesUnityQaOrdinaryPublishedServerRoute(Ticket ticket, int serverPort, int clientPort,
            DedicatedClientSession.PrivateQaAdmissionObservation client, EmbeddedUnityQaOwnerPin pin)
        {
            if (!TryDescribeUnityQaOrdinaryPort(ticket, out int boundPort) || boundPort != serverPort ||
                !_ordinaryQaOwner.Matches(pin) || !client.Scope.IsValid || client.Player != pin.PlayerId ||
                _host.Identity?.HasExclusiveExistingQaAcl(pin.PublicKey) != true ||
                !_transport.MatchesUnityQaOrdinaryMappedPeer(client.Scope.Session, clientPort) ||
                !_host.Sessions.ById.TryGetValue(client.Scope.Session, out var server) ||
                server.Stage != PeerJoinStage.Playing || !server.Routing.IsPlaying || !server.ScopedGrantSent ||
                server.SessionId != client.Scope.Session || server.SubscriptionId != client.Scope.Subscription ||
                server.NetId != client.NetId || server.PlayerId != pin.PlayerId ||
                !string.Equals(server.IdentityPubKeyHex, pin.PublicKey, StringComparison.Ordinal) ||
                !server.ScopedJoin.Equals(client.Scope) ||
                _host.Database.WorldEpoch != client.Scope.WorldEpoch ||
                !string.Equals(_host.Database.WorldId, client.World, StringComparison.Ordinal)) return false;
            return true;
        }
    }
}
#endif
