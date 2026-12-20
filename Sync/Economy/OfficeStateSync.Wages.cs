using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class OfficeStateSync
    {
        internal string RequestPayWages(int house)
        {
            bool serverReceipts = SessionGateway.IsDedicatedPlaying &&
                SessionGateway.HasRemoteModFeature(OfficeWagesReceipt.Feature);
            if (!SessionGateway.IsDedicatedPlaying ||
                (!serverReceipts && (SessionGateway.IsEconomyAuthority() ||
                    !SessionGateway.HasRemoteModFeature(OfficeWagesRequest.Feature))))
                return "Ask the economy host to pay the clerk.";
            if (_baselineRejected || _pending != null || !EconomyOverhaulCompat.TryOfficeDebt(house, out var debt, out int funds))
                return "The office's wages are not available.";
            if (funds < debt.Amount) return serverReceipts ? "The office treasury cannot cover these wages."
                : "Ask the economy host to cover the treasury shortfall.";
            if (serverReceipts)
                return RequestOfficeWageReceipt(debt);
            SessionGateway.Send(debt.Encode(), DeliveryMethod.ReliableOrdered);
            return "Clerk payment requested. Check the office balance for confirmation.";
        }

        internal void ReceivePayWages(WorldAdminEnvelopeMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsEconomyAuthority() || OfficeWagesPending || !GameState.playing || GameState.currentlyLoading ||
                !OfficeWagesRequest.TryRead(msg, out var debt)) return;
            if (!SessionGateway.IsServerPushInDedicated(peer) ||
                !SessionGateway.HasRemoteModFeature(OfficeWagesRequest.Feature) || !ApplyPending()) return;
            if (EconomyOverhaulCompat.PayOfficeWages(debt)) PublishOfficeState();
        }
    }
}
