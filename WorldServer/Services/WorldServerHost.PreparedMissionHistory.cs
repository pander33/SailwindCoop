using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool SendPreparedMissionHistory(WorldClientSession session)
        {
            if (session == null || !session.SupportsPreparedMissionHistory || session.Stage != PeerJoinStage.Playing ||
                !_onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint bound) || bound != session.SessionId)
                return false;
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                PreparedMissionBook.Project(Database.WorldEpoch, session.PlayerId, session.SubscriptionId,
                    Economy.PreparedHistoryFor(session.PlayerId)));
            return true;
        }

        private void SendNativeMissionMoneyNotice(WorldClientSession session, int currency, int amount)
        {
            if (amount <= 0) return;
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                new MissionRewardMsg { Region = currency, Amount = amount, LocalDelivery = true });
        }
    }
}
