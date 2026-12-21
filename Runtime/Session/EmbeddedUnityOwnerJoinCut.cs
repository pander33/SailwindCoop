#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // An unregistered, read-only restriction on already accepted common facts.
    // It neither returns an authentication result nor advances owner/session
    // phases. No Unity launch, network receiver or admission code calls it yet.
    internal sealed class EmbeddedUnityOwnerJoinCut
    {
        private readonly EmbeddedStartCandidates.Ticket _candidate;
        private readonly EmbeddedUnityQaOwnerPin _pin;
        private readonly EmbeddedOwnerAttemptLifetime _owner;
        private readonly EmbeddedOwnerRoute _route;
        private readonly WorldClientSession _session;
        private readonly uint _sessionId;
        private readonly HelloExtMsg _verifiedHello;
        private readonly ServerModCatalogSnapshot _offered;
        private readonly string _witnessSha256;

        private EmbeddedUnityOwnerJoinCut(EmbeddedStartCandidates.Ticket candidate, EmbeddedUnityQaOwnerPin pin,
            EmbeddedOwnerAttemptLifetime owner, EmbeddedOwnerRoute route, WorldClientSession peer, string witnessSha256)
        {
            _candidate = candidate;
            _pin = pin;
            _owner = owner;
            _route = route;
            _session = peer;
            _sessionId = peer.SessionId;
            _verifiedHello = peer.PendingAuthHello;
            _offered = peer.OfferedModCatalog;
            _witnessSha256 = witnessSha256;
        }

        // Future capture point: within the signed Hello path *after* all
        // ordinary identity/ACL refusals, when the current server session has
        // been switched to CheckingMods and just before its actual offer.
        // The private route and exact session must originate in the owning
        // transport's accepted peer mapping, not in caller/wire fields.
        internal static EmbeddedUnityOwnerJoinCut CaptureOrdinaryOffer(
            EmbeddedStartCandidates.Ticket candidate, EmbeddedUnityQaOwnerPin preparedPin,
            EmbeddedUnityQaOwnerPin currentPin, EmbeddedOwnerAttemptLifetime owner, EmbeddedOwnerRoute route,
            WorldClientSession currentPeer, string witnessSha256)
        {
            if (candidate == null || preparedPin == null || !preparedPin.Matches(currentPin) ||
                owner == null || route == null || currentPeer == null ||
                currentPeer.Stage != PeerJoinStage.CheckingMods || currentPeer.PendingAuthHello == null ||
                (currentPeer.PendingAuthHello.RequestedMode & HelloExtMsg.ModeFlagModCheck) == 0 ||
                currentPeer.PendingAuthPlayerId != preparedPin.PlayerId ||
                !string.Equals(currentPeer.PendingAuthPubKeyHex, preparedPin.PublicKey, StringComparison.Ordinal) ||
                !EmbeddedUnityManifestQa.MatchesApprovedWitness(currentPeer.OfferedModCatalog, witnessSha256) ||
                !owner.IsObservablePendingRoute(route, currentPeer.SessionId))
                return null;
            return new EmbeddedUnityOwnerJoinCut(candidate, preparedPin, owner, route, currentPeer, witnessSha256);
        }

        // Future caller: ordinary Proceed/ACL recheck and read-only admission
        // checks (including capabilities) must all have succeeded first. Use
        // their exact original Hello and detached actual offer snapshot; the
        // normal HandleModSyncResult clears the pending session fields.
        // Actual clean matching of the Unity manifest comparison is a separate
        // required witness, not something inferred from this or from Proceed.
        internal bool IsSameAcceptedOffer(EmbeddedStartCandidates.Ticket currentCandidate,
            EmbeddedUnityQaOwnerPin currentPin, EmbeddedOwnerRoute currentRoute,
            WorldClientSession currentPeer, HelloExtMsg ordinarilyAcceptedHello,
            Guid ordinarilyAcceptedPlayerId, string ordinarilyAcceptedPublicKey,
            ServerModCatalogSnapshot actualOfferedSnapshot)
        {
            return ReferenceEquals(currentCandidate, _candidate) && _pin.Matches(currentPin) &&
                ReferenceEquals(currentRoute, _route) && ReferenceEquals(currentPeer, _session) &&
                currentPeer.SessionId == _sessionId && currentPeer.Stage == PeerJoinStage.CheckingMods &&
                ReferenceEquals(ordinarilyAcceptedHello, _verifiedHello) &&
                ordinarilyAcceptedPlayerId == _pin.PlayerId &&
                string.Equals(ordinarilyAcceptedPublicKey, _pin.PublicKey, StringComparison.Ordinal) &&
                ReferenceEquals(actualOfferedSnapshot, _offered) &&
                EmbeddedUnityManifestQa.MatchesApprovedWitness(actualOfferedSnapshot, _witnessSha256) &&
                _owner.IsObservablePendingRoute(_route, _sessionId);
        }
    }
}
#endif
