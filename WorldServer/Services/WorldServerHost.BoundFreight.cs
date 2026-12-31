using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        internal void AdvanceMissionTimers(int previousDay)
        {
            if (Config.MissionTimerMode != ServerConfig.CrewOnlineTime || Database.GameDay <= previousDay) return;
            var online = new HashSet<Guid>();
            foreach (var session in _sessionsById.Values)
                if (session.Stage == PeerJoinStage.Playing && Database.Players.TryGetValue(session.PlayerId, out var player))
                    online.Add(player.CrewId);
            var offline = new List<Guid>();
            foreach (var crew in Database.Crews.Values)
                if (!online.Contains(crew.CrewId) && crew.SavedMissions.Exists(m => m.PostalKind == 0 && m.GoodCount > 0))
                    offline.Add(crew.CrewId);
            if (offline.Count != 0) Economy.ExtendOfflineMissions(previousDay, offline);
        }

        private Guid[] FreightProjection(WorldClientSession session, CrewRecord crew)
        {
            if (!session.UnderstandsBoundMissionCargo) return null;
            var ids = new Guid[CrewMissionStateMsg.MaxMissions];
            foreach (var m in crew.SavedMissions)
                if (m.MissionIndex < ids.Length) ids[m.MissionIndex] = Economy.FreightId(crew.CrewId, m.MissionIndex);
            return ids;
        }

        private void StampFreightProjection(CrewMissionStateMsg message, WorldClientSession session, CrewRecord crew)
        {
            message.FreightCargoItemIds = null;
            if (!session.UnderstandsExactMissionCargo)
            {
                message.FreightIds = FreightProjection(session, crew);
                return;
            }

            var freightIds = new Guid[CrewMissionStateMsg.MaxMissions];
            var itemIds = new uint[freightIds.Length][];
            foreach (var mission in crew.SavedMissions)
            {
                byte slot = mission.MissionIndex;
                if (slot < freightIds.Length)
                    freightIds[slot] = Economy.ProjectFreight(crew.CrewId, mission, out itemIds[slot]);
            }
            message.FreightIds = freightIds;
            message.FreightCargoItemIds = itemIds;
        }

        // Compatibility with a server/leader path that still registers goods one
        // at a time: an exact-capable observer must get each new item identity.
        private void RefreshExactFreightProjection(Guid crewId)
        {
            if (!Database.Crews.TryGetValue(crewId, out var crew)) return;
            foreach (var member in crew.MemberPlayerIds)
                if (_onlineSessionByPlayerId.TryGetValue(member, out uint sessionId) &&
                    _sessionsById.TryGetValue(sessionId, out var session) &&
                    session.Stage == PeerJoinStage.Playing && session.UnderstandsExactMissionCargo)
                    SendCrewMissionsToSession(session);
        }

        private void HandleFreightJournal(WorldClientSession session, PlayerRecord actor, CrewRecord crew,
            CrewMissionRequestMsg req, MissionEntry[] merged, long now)
        {
            bool accept = req.Op == CrewMissionOp.AcceptOrUpdateSlot;
            bool cancel = req.Op == CrewMissionOp.AbandonSlot;
            var target = accept ? merged.FirstOrDefault(x => x.MissionIndex == req.Slot) :
                crew.SavedMissions.FirstOrDefault(x => x.MissionIndex == req.Slot);
            bool updated = false;
            ItemRecord[] retired = null;
            if (session.SupportsBoundMissionCargo && !HasCanonicalCargoCredit && target.MissionIndex == req.Slot &&
                target.GoodCount > 0 && target.PostalKind == 0 && target.ModFlags == 0 &&
                PreparedMissionPorts.TryResolve(Ports, target.OriginPort, session.SurveyedVanillaMissionScene, out var start) &&
                PreparedMissionPorts.TryResolve(Ports, target.DestinationPort, session.SurveyedVanillaMissionScene, out _) &&
                crew.SavedMissions.Where(m => m.MissionIndex != req.Slot).SequenceEqual(merged.Where(m => m.MissionIndex != req.Slot)))
            {
                if (accept && session.Routing.IsBubbleLeader && !req.BaseMissions.Any(m => m.MissionIndex == req.Slot))
                    updated = Economy.AcceptFreight(actor, crew, target, req.FreightId, now);
                else if (cancel && !merged.Any(m => m.MissionIndex == req.Slot) && req.BaseMissions.Contains(target) &&
                    !_sessionsById.Values.Any(s => s.SpawningFreight[req.Slot].Matches(s, req.FreightId) &&
                        Database.ServerTick < s.SpawningFreight[req.Slot].WaitUntilTick))
                    updated = Economy.CancelFreight(actor, crew, target, req.FreightId, start.Region, now,
                        row => IsManagedCarrierItem((int)row.ItemId) || IsDeckAuthorityPending(itemId: row.ItemId) ||
                            Database.IsItemAnchoredToStoredVessel(row), out retired);
            }
            if (!updated)
            {
                SendCrewMissionsToSession(session);
                SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable,
                    "Mission changed or cargo is unavailable. Put the cargo down and retry after the journal refreshes.");
                return;
            }

            if (accept)
            {
                // Port.DoSpawnGoods normally yields 0.2 s between crates. Allow
                // twice that and 30 s slack, measured in unpaused server ticks.
                // An interrupted coroutine cannot hold this slot indefinitely.
                int tps = Math.Max(1, Math.Min(60, Config.TicksPerSecond));
                session.SpawningFreight[req.Slot] = new WorldClientSession.FreightSpawnLease
                {
                    Id = req.FreightId, Crew = crew.CrewId, Subscription = session.SubscriptionId, Bubble = session.Routing.BubbleId,
                    Epoch = session.Routing.BubbleEpoch,
                    WaitUntilTick = Database.ServerTick + tps * (30L + (target.GoodCount * 2 + 4) / 5),
                };
            }
            if (cancel)
            {
                foreach (var s in _sessionsById.Values)
                    if (s.SpawningFreight[req.Slot].Id == req.FreightId)
                        s.SpawningFreight[req.Slot] = default;
                foreach (var row in retired)
                {
                    _liveMissionCargoItemIds.Remove(row.ItemId);
                    ClearAllPeersEvictedLiveItem(row.ItemId);
                    if (row.TombstoneReason != "MissionAbandon") continue;
                    RetireMissionRelease(row.ItemId, "Mission abandoned.");
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)row.ItemId });
                }
                foreach (var route in _deliveries.Where(x => x.Value.Crew == crew.CrewId &&
                    x.Value.BoundJournal?.MissionIndex == req.Slot).ToArray())
                {
                    _deliveries.Remove(route.Key);
                    bool routed = TryResolveMissionDeliveryRoute(route.Value, out var source, out _, out _, out _, out _);
                    SendObservedMissionResult(routed ? source : null, route.Value.ClientRequest,
                        route.Value.ObserverReceipt, false, "Mission abandoned.");
                }
            }
            SendCrewMissionsToSession(session, projectReputation: cancel);
            BroadcastCrewMissions(crew.CrewId, session.SessionId, false, 0, 0, 0, 0, false);
        }
    }
}
