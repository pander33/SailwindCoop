#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Not registered by any startup. The future serialized transport/controller
    // must supply the actual current accepted peer and exact retained prep.
    // These records are private observations, not receipts or authorization.
    internal sealed class EmbeddedUnityOwnerJoinEvidence
    {
        private readonly EmbeddedStartCandidates.Ticket _candidate;
        private readonly EmbeddedUnityQaOwnerPin _preparedPin;
        private readonly EmbeddedUnityQaOwnerPin _observedPin;
        private readonly EmbeddedOwnerAttemptLifetime _owner;
        private readonly EmbeddedOwnerRoute _route;
        private readonly WorldClientSession _peer;
        private readonly string _witnessSha256;
        private EmbeddedUnityOwnerJoinCut _offer;
        private bool _observedOrdinaryCapabilities;
        private bool _unavailable;

        internal EmbeddedUnityOwnerJoinEvidence(EmbeddedStartCandidates.Ticket candidate,
            EmbeddedUnityQaOwnerPin preparedPin, EmbeddedUnityQaOwnerPin observedPin,
            EmbeddedOwnerAttemptLifetime owner, EmbeddedOwnerRoute route, WorldClientSession peer,
            string witnessSha256)
        {
            _candidate = candidate;
            _preparedPin = preparedPin;
            _observedPin = observedPin;
            _owner = owner;
            _route = route;
            _peer = peer;
            _witnessSha256 = witnessSha256;
        }

        internal void ObserveActualOffer(WorldClientSession currentPeer)
        {
            if (_unavailable || _offer != null || !ReferenceEquals(currentPeer, _peer)) return;
            try
            {
                _offer = EmbeddedUnityOwnerJoinCut.CaptureOrdinaryOffer(
                    _candidate, _preparedPin, _observedPin, _owner, _route, currentPeer, _witnessSha256);
            }
            catch (Exception)
            {
                // Optional evidence faults are never admission decisions.
                _offer = null;
                _unavailable = true;
            }
        }

        internal void ObserveActualOrdinaryCapabilities(WorldClientSession currentPeer,
            HelloExtMsg originalHello, Guid playerId, string publicKey, ServerModCatalogSnapshot originalOffer)
        {
            if (_unavailable || _offer == null || !ReferenceEquals(currentPeer, _peer)) return;
            try
            {
                _observedOrdinaryCapabilities |= _offer.IsSameAcceptedOffer(_candidate, _observedPin, _route, currentPeer,
                    originalHello, playerId, publicKey, originalOffer);
            }
            catch (Exception)
            {
                _offer = null;
                _unavailable = true;
            }
        }

        // Do not mistake this historical evidence for a current admission.
        internal bool HasHistoricalOrdinaryCapabilityEvidence => _observedOrdinaryCapabilities;
    }
}

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Intentionally no producer/attachment API: a vanilla or ordinary
        // Dedicated client can never opt into capturing this evidence.
        private SailwindCoop.Runtime.EmbeddedUnityOwnerJoinEvidence UnityQaOwnerEvidence { get; }
    }
}
#endif
