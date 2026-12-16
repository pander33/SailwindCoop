using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void RouteOfficeWages(WorldClientSession sender, WorldAdminEnvelopeMsg msg)
        {
            if (sender.Stage != PeerJoinStage.Playing || sender.PlayerId == Guid.Empty ||
                (sender.ModFeatures & OfficeWagesRequest.Feature) == 0 || ModCompat == null ||
                ModCompat.CargoPriceGridActive || !OfficeWagesRequest.TryRead(msg, out var request)) return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs < sender.NextOfficeWagesRequestMs) return;
            sender.NextOfficeWagesRequestMs = nowMs + 500;
            if (!Database.OwnedHouses.TryGetValue(request.House, out var ownerCrew) || ownerCrew == Guid.Empty ||
                !Database.Players.TryGetValue(sender.PlayerId, out PlayerRecord actor)) return;
            bool ownerOrOperator = actor.CrewId == ownerCrew || Identity.IsAdmin(sender.PlayerId, sender.IdentityPubKeyHex, "");
            if (!ownerOrOperator || !_sessionsByNetId.TryGetValue(ModCompat.PrimaryEconomyNetId, out var authority) ||
                authority.Stage != PeerJoinStage.Playing || authority.SessionId == sender.SessionId ||
                (authority.ModFeatures & OfficeWagesRequest.Feature) == 0) return;
            _transport.SendToPeer(authority.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, request.Encode());
        }
    }
}
