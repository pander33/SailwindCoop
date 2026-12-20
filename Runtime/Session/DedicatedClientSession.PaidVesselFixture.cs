using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private readonly Dictionary<ushort, PaidVesselProofWire.Offer> _paidVesselOffers =
            new Dictionary<ushort, PaidVesselProofWire.Offer>();

        private void ReceiveStagedPaidVesselOffer(BubbleControlEnvelopeMsg message)
        {
#if PAID_VESSEL_FIXTURE
            if (!IsolatedUnityQa.AllowsEndpoint(Host) ||
                !_joinCommitted || !_scopedLiveReceived || State != DedicatedClientState.Playing ||
                !SupportsScopedAuthorityV1 || SupportsAtomicNativeShipyard ||
                !PaidVesselProofWire.TryOffer(message, out var offer)) return;
            var lease = offer.Cut.Lease;
            if (!_scopedJoin.Equals(lease.Holder) || !_scopedOffers.TryGetValue(lease.Boat, out var expected) ||
                !expected.Equals(lease) || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader ||
                !_authority.IsScopedLeasePending(lease.Boat) || _authority.ActiveBubbleId != lease.Bubble ||
                _authority.ActiveBubbleEpoch != lease.Epoch) return;
            if (_paidVesselOffers.TryGetValue(lease.Boat, out var seen) && !seen.Same(offer))
                return; // A fresh materialization cut needs its own scoped reacquisition.
            _paidVesselOffers[lease.Boat] = offer;
#endif
        }
    }
}
