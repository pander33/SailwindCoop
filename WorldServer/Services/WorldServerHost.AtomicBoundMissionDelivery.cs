using System;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Staging adapter, intentionally not dispatched. The future handler must
        // supply the exact retained server-owned route after native observation;
        // it must not also settle that witness via the current automatic route.
        private AtomicBoundMissionDelivery.Witness ResolveAtomicBoundMissionWitness(WorldClientSession session,
            DeliveryRoute proof, long now, out long leaseMs)
        {
            leaseMs = 1; // exact retries/denials do not issue a ticket
            if (IsDraining || IsPaused || CargoTradeActive || ModCompat.RequiresEconomyOverhaulAdapter(Config) ||
                PluginHost.HasUnqualifiedAtomicTradeValidator ||
                proof == null || !proof.PrepareOnly || !proof.CheckGoldRock || proof.Release?.Witnessed != true ||
                proof.Freight == Guid.Empty || proof.ForeignCrew || proof.Item <= 0 ||
                !TryResolveMissionDeliveryRoute(proof, out var actorSession, out var leader, out var actor, out var crew, out var bubble) ||
                !ReferenceEquals(actorSession, session) || !VanillaMissionPeers(session, leader) ||
                !TryMatchDeliveryMission(crew, proof, out var mission) ||
                mission.DestinationPort != AtomicBoundMissionDelivery.DestinationPort ||
                !PreparedMissionPorts.TryResolve(Ports, mission.OriginPort, proof.SurveyedVanillaPorts, out var origin) ||
                !PreparedMissionPorts.TryResolve(Ports, mission.DestinationPort, proof.SurveyedVanillaPorts, out var destination) ||
                destination.Region != 0 || destination.Name != AtomicBoundMissionDelivery.DestinationName ||
                !Database.Items.TryGetValue((uint)proof.Item, out var item) || !IsItemInBubbleScope(item, bubble) ||
                IsDeckAuthorityPending(itemId: item.ItemId) || IsManagedCarrierItem(proof.Item) ||
                !StillReleasedForSettlement(session, actor, item, proof) || !MeetsPreparedMissionPosition(proof))
                return null;

            long remaining = Math.Min(proof.Expires, proof.Release.Route.Expires) - now;
            if (remaining <= 0) return null;
            leaseMs = remaining; // The accepted native release itself lives at most five seconds.
            return new AtomicBoundMissionDelivery.Witness(crew.CrewId, proof.Freight, item.ItemId,
                item.LifecycleRevision, item.ItemRevision, origin.PortIndex, origin.Region,
                Config.MissionTimerMode == ServerConfig.NoDeadline);
        }

        private static AtomicIntentReply MissionDomainReply(AtomicIntentReply reply) =>
            reply.Kind == 0 || reply.Kind == AtomicBoundMissionDelivery.Kind ? reply :
                new AtomicIntentReply { Status = AtomicIntentStatus.Conflict, Key = reply.Key, Cut = reply.Cut, LastClosed = reply.LastClosed };

        private AtomicIntentReply PrepareAtomicBoundMission(WorldClientSession session, AtomicIntentKey key,
            byte[] request, DeliveryRoute proof, long utcMs)
        {
            lock (Economy.TxSyncRoot)
            {
                if (!TryGetStagedAtomicIntentRoute(session, key, out var route))
                    return new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                long now = CurrentLogicMs(), lease = 1;
                var core = WalTx.AtomicIntents;
                var status = core.GetCommandPreflight(session.PlayerId, key, route, now);
                byte[] terms = null;
                if (status.Status == AtomicIntentStatus.NotOpenAtCut)
                    terms = Economy.QuoteAtomicBoundMission(key, request, ResolveAtomicBoundMissionWitness(session, proof, now, out lease));
                return MissionDomainReply(core.Prepare(session.PlayerId, key, route, now, utcMs, lease,
                    AtomicBoundMissionDelivery.Kind, request, Database.LastOperationId, terms));
            }
        }

        private AtomicIntentReply ConfirmAtomicBoundMission(WorldClientSession session, AtomicIntentKey key,
            Guid ticket, byte[] echoedTerms, DeliveryRoute proof, long utcMs)
        {
            lock (Economy.TxSyncRoot)
            {
                if (!TryGetStagedAtomicIntentRoute(session, key, out var route))
                    return new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                long now = CurrentLogicMs();
                var core = WalTx.AtomicIntents;
                var status = core.GetCommandPreflight(session.PlayerId, key, route, now);
                if (status.Status != AtomicIntentStatus.Pending && status.Status != AtomicIntentStatus.PendingNoLiveTicket)
                    return MissionDomainReply(status);
                if (status.Kind != AtomicBoundMissionDelivery.Kind)
                    return MissionDomainReply(status);
                var plan = status.Status == AtomicIntentStatus.Pending
                    ? Economy.PlanAtomicBoundMission(key, status.Request, status.Terms, ResolveAtomicBoundMissionWitness(session, proof, now, out _))
                    : null;
                return core.Confirm(session.PlayerId, key, route, ticket, echoedTerms, now, utcMs, Database.LastOperationId, plan);
            }
        }
    }
}
