using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool HasSameMissionLeaderCrew(WorldClientSession source) =>
            Clusterer.CurrentBubbles.TryGetValue(source.Routing.BubbleId, out var bubble) &&
            _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) && leader.Stage == PeerJoinStage.Playing &&
            Database.Players.TryGetValue(source.PlayerId, out var actor) &&
            Database.Players.TryGetValue(leader.PlayerId, out var producer) &&
            actor.CrewId != Guid.Empty && actor.CrewId == producer.CrewId;

        private void RefuseLegacyForeignMissionAccept(WorldClientSession session)
        {
            SendCrewMissionsToSession(session);
            SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable,
                "This route needs a compatible server mission request or a leader in your own crew.");
        }

        internal void HandleCanonicalMissionAccept(WorldClientSession session, WorldAdminEnvelopeMsg envelope, long now)
        {
            if (session.Stage != PeerJoinStage.Playing || !session.SupportsCanonicalMissionAcceptV1 ||
                !CanonicalMissionAcceptRequest.TryRead(envelope, out var request)) return;

            var offer = request.Offer;
            bool available = !HasCanonicalCargoCredit && EconomyEngine.ValidCanonicalOffer(offer) &&
                PreparedMissionPorts.TryResolve(Ports, offer.OriginPort, session.SurveyedVanillaMissionScene, out var origin) &&
                PreparedMissionPorts.TryResolve(Ports, offer.DestinationPort, session.SurveyedVanillaMissionScene, out _) &&
                ItemCatalogService.Default.TryGetItem(offer.GoodPrefabIndex, out _) &&
                IsReasonablePos(request.DockPosition) && IsFinite(request.DockRotation) &&
                MatchesCanonicalMissionDock(request, origin);
            OperationReceiptMsg receipt;
            uint[] ids;
            EconomyStateMsg committedOffice = null;
            lock (Economy.TxSyncRoot)
            {
                ulong? officeRevision = request.AtomicOffice ? ModCompat?.CanonicalMissionOfficeRevision : null;
                receipt = Economy.AcceptCanonicalMission(session.PlayerId, request, now, out ids, available, ModCompat);
                if (officeRevision.HasValue && ids.Length != 0 && officeRevision.Value != ModCompat.CanonicalMissionOfficeRevision)
                    committedOffice = ModCompat.CanonicalMissionOfficeUpdate(offer.OriginPort);
            }
            if (committedOffice != null) BroadcastWarehouseStock(committedOffice);

            // Project the server journal before the authoritative items. No Unity coroutine publishes any
            // part of the list and bubble authority does not participate in the transaction.
            SendCrewMissionsToSession(session);
            if (ids.Length != 0)
            {
                BroadcastCrewMissions(request.CrewId, session.SessionId, false, 0, 0, 0, 0, false);
                foreach (uint id in ids)
                {
                    var item = Database.Items[id];
                    _liveMissionCargoItemIds.Add(id);
                    var spawn = BuildDirectItemSpawnMsg(item, null);
                    spawn.Tick = Database.ServerTick;
                    PublishScopedPluginItemSpawn(item, null, spawn);
                }
            }

            var reply = CanonicalMissionAcceptRequest.PackReceipt(receipt);
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, reply);
        }

        // The requesting client supplies the real transform of its surveyed native Port.
        // The catalog center is only a sanity check; never substitute it for the dock.
        private static bool MatchesCanonicalMissionDock(CanonicalMissionAcceptRequest request, PortCatalogEntry port)
        {
            const float allowed = 250f;
            float dx = request.DockPosition.x - port.X, dz = request.DockPosition.z - port.Z;
            var q = request.DockRotation;
            float norm = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            return dx * dx + dz * dz <= allowed * allowed && norm > 0.99f && norm < 1.01f;
        }
    }
}
