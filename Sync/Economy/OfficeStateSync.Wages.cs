using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class OfficeStateSync
    {
        internal string RequestPayWages(int house)
        {
            bool serverReceipts = SessionGateway.IsDedicatedPlaying &&
                SessionGateway.HasRemoteModFeature(_net, OfficeWagesReceipt.Feature);
            if (!SessionGateway.IsP2PClientOrDedicated(_net) ||
                (!serverReceipts && (SessionGateway.IsEconomyAuthority(_net) ||
                    !SessionGateway.HasRemoteModFeature(_net, OfficeWagesRequest.Feature))))
                return "Ask the economy host to pay the clerk.";
            if (_baselineRejected || _pending != null || !EconomyOverhaulCompat.TryOfficeDebt(house, out var debt, out int funds))
                return "The office's wages are not available.";
            if (funds < debt.Amount) return serverReceipts ? "The office treasury cannot cover these wages."
                : "Ask the economy host to cover the treasury shortfall.";
            if (serverReceipts)
                return RequestOfficeWageReceipt(debt);
            SessionGateway.Send(_net, debt.Encode(), DeliveryMethod.ReliableOrdered);
            return "Clerk payment requested. Check the office balance for confirmation.";
        }

        internal void ReceivePayWages(WorldAdminEnvelopeMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsEconomyAuthority(_net) || OfficeWagesPending || !GameState.playing || GameState.currentlyLoading ||
                !OfficeWagesRequest.TryRead(msg, out var debt)) return;
            if (SessionGateway.IsDedicatedPlaying)
            {
                if (!SessionGateway.IsServerPushInDedicated(_net, peer) ||
                    !SessionGateway.HasRemoteModFeature(_net, OfficeWagesRequest.Feature)) return;
            }
            else
            {
                if (!SessionGateway.IsP2PHost(_net) || !SessionGateway.HasPeerModFeature(_net, peer, OfficeWagesRequest.Feature)) return;
                uint actor = _net.PlayerNetIdForPeer(peer);
                var players = Runtime.CoopBehaviour.Instance?.Players;
                if (actor == 0 || players == null || !players.IsRemoteAvatarPlaced(actor) ||
                    !players.TryGetModPlayerInfo(actor, out var avatar, out _, out _) ||
                    !EconomyOverhaulCompat.NearOffice(debt.House, avatar)) return;
            }
            if (!ApplyPending()) return;
            if (EconomyOverhaulCompat.PayOfficeWages(debt)) PublishOfficeState();
        }
    }
}
