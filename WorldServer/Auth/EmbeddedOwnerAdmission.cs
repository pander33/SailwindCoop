using System;

namespace SailwindCoop.WorldServer
{
    // A real transport adapter must mint this in process for an exact local
    // connection attempt, never from an endpoint string, peer payload, or role.
    internal sealed class EmbeddedOwnerRoute
    {
    }

    // Pending-owner admission only. This neither authenticates the peer nor
    // grants the authenticated owner operator permissions. The future caller
    // passes the result of the common identity and admission checks at each cut.
    // Owned by the same serialized server thread as the join state machine.
    internal sealed class EmbeddedOwnerAdmission
    {
        private enum Phase : byte
        {
            AwaitingTransport,
            AwaitingIdentity,
            AwaitingModCheck,
            AwaitingPlaying,
            Playing,
            Cancelled,
        }

        private readonly EmbeddedOwnerRoute _expectedRoute;
        private readonly Guid _expectedPlayerId;
        private readonly string _expectedPublicKey;
        private Phase _phase;
        private uint _sessionId;

        internal EmbeddedOwnerAdmission(EmbeddedOwnerRoute expectedRoute, Guid expectedPlayerId,
            string expectedPublicKey)
        {
            _expectedRoute = expectedRoute ?? throw new ArgumentNullException(nameof(expectedRoute));
            if (expectedPlayerId == Guid.Empty)
                throw new ArgumentException("Expected a selected local identity.", nameof(expectedPlayerId));
            if (expectedPublicKey == null || expectedPublicKey.Length != 64)
                throw new ArgumentException("Expected the selected identity's encoded public key.",
                    nameof(expectedPublicKey));
            _expectedPlayerId = expectedPlayerId;
            _expectedPublicKey = expectedPublicKey;
        }

        internal bool IsOwnerPlaying => _phase == Phase.Playing;

        internal bool TryClaimTransport(EmbeddedOwnerRoute route, uint sessionId)
        {
            if (_phase != Phase.AwaitingTransport || sessionId == 0 || !ReferenceEquals(route, _expectedRoute))
                return false;
            _sessionId = sessionId;
            _phase = Phase.AwaitingIdentity;
            return true;
        }

        internal bool TryAcceptVerifiedIdentity(EmbeddedOwnerRoute route, uint sessionId,
            Guid verifiedPlayerId, string verifiedPublicKey) =>
            TryAdvance(Phase.AwaitingIdentity, Phase.AwaitingModCheck, route, sessionId,
                verifiedPlayerId, verifiedPublicKey);

        internal bool TryAcceptModCheck(EmbeddedOwnerRoute route, uint sessionId,
            Guid verifiedPlayerId, string verifiedPublicKey) =>
            TryAdvance(Phase.AwaitingModCheck, Phase.AwaitingPlaying, route, sessionId,
                verifiedPlayerId, verifiedPublicKey);

        internal bool TryAcceptPlaying(EmbeddedOwnerRoute route, uint sessionId,
            Guid verifiedPlayerId, string verifiedPublicKey) =>
            TryAdvance(Phase.AwaitingPlaying, Phase.Playing, route, sessionId,
                verifiedPlayerId, verifiedPublicKey);

        internal void Cancel()
        {
            _phase = Phase.Cancelled;
            _sessionId = 0;
        }

        private bool TryAdvance(Phase current, Phase next, EmbeddedOwnerRoute route, uint sessionId,
            Guid playerId, string publicKey)
        {
            if (_phase != current || sessionId == 0 || sessionId != _sessionId ||
                !ReferenceEquals(route, _expectedRoute) || playerId != _expectedPlayerId ||
                !string.Equals(publicKey, _expectedPublicKey, StringComparison.Ordinal))
                return false;
            _phase = next;
            return true;
        }
    }
}
