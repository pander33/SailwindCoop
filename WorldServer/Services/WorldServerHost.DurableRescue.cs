using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal enum RescueIntentResult : byte { Disabled, Prepared, Committed, Duplicate, Refused, Unknown }

    internal readonly struct DurableRescueIntent
    {
        internal readonly byte Mode;
        internal readonly ushort BoatIndex;
        internal readonly Guid VesselId;
        internal readonly uint Generation;
        internal readonly ushort PortIndex;

        internal DurableRescueIntent(byte mode, ushort boatIndex, Guid vesselId, uint generation, ushort portIndex)
        {
            Mode = mode;
            BoatIndex = boatIndex;
            VesselId = vesselId;
            Generation = generation;
            PortIndex = portIndex;
        }
    }

    public sealed partial class WorldServerHost
    {
        internal const string StagedRescueLayoutRefusal =
            "This world requires experimental durable recovery, which has no qualified live client adapter. Use offline inspection.";

        internal static void RequireUnstagedRecoveryLayout(string worldDir, ServerConfig config)
        {
            if (config.DurableRescueV1 == true ||
                (CheckpointWriter.HasDurableCommandLayoutIn(worldDir) &&
                 (DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(worldDir)) &
                    DurableWorldFeatures.RescueV1) != 0))
                throw new InvalidDataException(StagedRescueLayoutRefusal);
        }

        // A ticket belongs to the authenticated player and this world, not a particular NetId.
        // Confirming a missing/expired ticket never replans or writes another operation.
        private readonly DurableIntentTickets<PreparedRescueTerms> _durableRescueTickets =
            new DurableIntentTickets<PreparedRescueTerms>(128, 15000L);

        private readonly struct PreparedRescueTerms
        {
            internal readonly DurableRescueIntent Intent;
            internal readonly PortCatalogEntry Port;
            internal PreparedRescueTerms(DurableRescueIntent intent, PortCatalogEntry port) { Intent = intent; Port = port; }
        }

        // The provisional movement-only coordinator must not service a native-effects world.
        // No production endpoint negotiates or invokes the latter before native acceptance.
        internal bool DurableRescueAvailable => Wal.CanWriteDurableFeature(DurableWorldFeatures.RescueV1) &&
            !Wal.CanWriteDurableFeature(DurableWorldFeatures.RescueNativeEffectsV1);

        internal RescueIntentResult PrepareDurableRescue(WorldClientSession session, ulong worldEpoch,
            Guid nonce, DurableRescueIntent intent, long logicNowMs, out Guid ticket)
        {
            ticket = Guid.Empty;
            lock (WalTx.SyncRoot)
            {
                if (!DurableRescueAvailable) return RescueIntentResult.Disabled;
                if (!TryResolveDurableRescueActor(session, worldEpoch, out var actor) ||
                    !TryResolveDurableRescueVessel(actor, intent, out _))
                    return RescueIntentResult.Refused;
                if (!(Ports.TryGetPort(intent.PortIndex, out var port) ||
                      Ports.FindNearestPort(session.Routing.RealPos, out port, out _)) ||
                    port.PortIndex < 0 || port.PortIndex > short.MaxValue)
                    return RescueIntentResult.Refused;

                return _durableRescueTickets.TryIssue(actor.PlayerId, worldEpoch, nonce, new PreparedRescueTerms(intent, port), logicNowMs, out ticket)
                    ? RescueIntentResult.Prepared : RescueIntentResult.Refused;
            }
        }

        internal RescueIntentResult ConfirmDurableRescue(WorldClientSession session, ulong worldEpoch, Guid ticket,
            long logicNowMs, long utcMs, bool statusOnly, out OperationReceiptMsg receipt)
        {
            receipt = null;
            lock (WalTx.SyncRoot)
            {
                if (!DurableRescueAvailable) return RescueIntentResult.Disabled;
                if (!TryResolveDurableRescueActor(session, worldEpoch, out var actor))
                    return RescueIntentResult.Refused;
                if (Receipts.TryGet(actor.PlayerId, ticket, utcMs, out var cached))
                {
                    if (cached.OpKind != (ushort)WalOpKind.DurableRescueV1) return RescueIntentResult.Refused;
                    WalTx.TryGetCachedReceipt(actor.PlayerId, ticket, utcMs, out receipt);
                    return RescueIntentResult.Duplicate;
                }
                if (statusOnly || !_durableRescueTickets.TryConsume(actor.PlayerId, worldEpoch, ticket, logicNowMs, out var prepared))
                    return RescueIntentResult.Unknown;
                if (!TryResolveDurableRescueVessel(actor, prepared.Intent, out var vessel) ||
                    !PortStillMatchesPrepared(prepared.Port))
                    return RescueIntentResult.Refused;

                var shore = new RecoveryShorePlacement(prepared.Port);
                DurableRescueOutcome outcome = DurableRescueOutcome.ShoreOnly;
                VesselRecoveryPlan movement = null;
                if (vessel != null)
                {
                    if (!CanRunDurableVesselRecovery(session, vessel, prepared.Port) ||
                        !TryResolveDurableRescueActor(session, worldEpoch, out actor) ||
                        !TryResolveDurableRescueVessel(actor, prepared.Intent, out vessel) ||
                        !PortStillMatchesPrepared(prepared.Port))
                        return RescueIntentResult.Refused;
                    if (FindSessionAboardBoat(vessel.BoatIndex, vessel.VesselId, session.SessionId) != null)
                        outcome = DurableRescueOutcome.ShoreOnlyOccupied;
                    else
                    {
                        VesselSpawnPlan placement = VesselRecoveryPlanner.PlanAnchorage(Database, prepared.Port, vessel, Ports, VesselCatalog);
                        if (!Economy.TryRunVesselSpawnPlanningHook(ref placement, vessel.PrefabIndex, isStarterSpawn: false, out _) ||
                            !TryResolveDurableRescueActor(session, worldEpoch, out actor) ||
                            !TryResolveDurableRescueVessel(actor, prepared.Intent, out vessel) ||
                            !PortStillMatchesPrepared(prepared.Port))
                            return RescueIntentResult.Refused;
                        // Spawn policy is extensible and may have changed occupancy, ownership
                        // or generation while planning. Do not silently accept the new terms.
                        if (FindSessionAboardBoat(vessel.BoatIndex, vessel.VesselId, session.SessionId) != null)
                            return RescueIntentResult.Refused;
                        movement = VesselRecoveryPlanner.PlanMovement(Database, shore, vessel, placement);
                        outcome = DurableRescueOutcome.VesselAndShore;
                    }
                }

                var facts = DurableRescueFacts.Capture(Database, actor, shore, movement, outcome);
                try { receipt = new RescueWal(WalTx).Commit(actor.PlayerId, ticket, utcMs, facts); }
                catch (InvalidDataException) { return RescueIntentResult.Refused; }

                // Recreate only transport/physics state here. The player and vessel records
                // have already been applied atomically by the WAL projector.
                try
                {
                    if (movement != null) InvalidateRecoveredVesselRuntime(vessel, logicNowMs);
                    ApplyPlayerShoreRecovery(session, shore, logicNowMs);
                    if (movement != null) PublishVesselRecovery(vessel, shore.PortIndex);
                    StepClustering(logicNowMs, forceRun: true);
                    BroadcastCrewRosterToAllPlaying();
                }
                catch (Exception e)
                {
                    // The receipt is already durable. A failed projection is not a rejected command.
                    EmitLog("[Rescue] Committed operation " + receipt.OperationId + " needs projection recovery: " + e.Message);
                }
                return RescueIntentResult.Committed;
            }
        }

        private bool PortStillMatchesPrepared(PortCatalogEntry accepted)
            => Ports.TryGetPort(accepted.PortIndex, out var now) && now.Region == accepted.Region && now.X == accepted.X && now.Z == accepted.Z;

        private bool TryResolveDurableRescueActor(WorldClientSession session, ulong worldEpoch, out PlayerRecord actor)
        {
            actor = null;
            return session != null && session.Stage == PeerJoinStage.Playing && worldEpoch == Database.WorldEpoch &&
                _sessionsById.TryGetValue(session.SessionId, out var active) && ReferenceEquals(active, session) &&
                Database.Players.TryGetValue(session.PlayerId, out actor);
        }

        private bool TryResolveDurableRescueVessel(PlayerRecord actor, DurableRescueIntent intent, out VesselRecord vessel)
        {
            vessel = null;
            if (intent.Mode == RecoverVesselRequestMsg.ModePlayerOnly)
                return intent.BoatIndex == 0 && intent.VesselId == Guid.Empty && intent.Generation == 0;
            if (intent.Mode != RecoverVesselRequestMsg.ModePlayerAndVessel || intent.BoatIndex == 0 || intent.VesselId == Guid.Empty ||
                !Database.TryGetVesselByBoatIndex(intent.BoatIndex, out vessel) || vessel == null || vessel.IsStored ||
                vessel.VesselId != intent.VesselId || vessel.Generation != intent.Generation)
                return false;
            return vessel.OwnerCrewId != Guid.Empty
                ? vessel.OwnerCrewId == actor.CrewId && (Config.IsSingleCrewMode || vessel.AllowsControls(actor.PlayerId))
                : Config.IsSingleCrewMode;
        }

        private bool CanRunDurableVesselRecovery(WorldClientSession session, VesselRecord vessel, PortCatalogEntry port)
        {
            if (Database.NativeLampSocketOwnership.HasVessel(vessel.VesselId) || BlocksPendingNativeLampVessel(vessel.VesselId))
                return false;
            if (Events == null || !Events.HasSubscribers<SailwindCoop.Server.Contracts.VesselActionValidatingEvent>()) return true;
            var evt = new SailwindCoop.Server.Contracts.VesselActionValidatingEvent
            {
                Action = "recover", PlayerId = session.PlayerId, ActorNetId = session.NetId,
                BoatIndex = vessel.BoatIndex, VesselId = vessel.VesselId, PortIndex = port.PortIndex, PrefabIndex = vessel.PrefabIndex,
            };
            Events.Publish(evt);
            return !evt.Verdict.IsDenied;
        }

        private void InvalidateRecoveredVesselRuntime(VesselRecord vessel, long logicNowMs)
        {
            vessel.SuppressPoseUpdatesUntilLogicMs = logicNowMs + 3000L;
            ResetVesselPoseHead(vessel.BoatIndex);
            Handovers.CancelBoat(vessel.BoatIndex);
            Clusterer.ResetVesselBubbleAffinity(vessel.BoatIndex);
            foreach (ActiveBubble bubble in Clusterer.CurrentBubbles.Values)
                bubble?.SimulatedBoatIndices.Remove(vessel.BoatIndex);
            InvalidateRefitLeasesForBoat(vessel.BoatIndex);
        }

        private void PublishVesselRecovery(VesselRecord vessel, short portIndex, uint actorOnMarket = 0,
            WorldClientSession requester = null, uint requestId = 0, HashSet<uint> riders = null)
        {
            VesselManifestDto manifest = BuildVesselManifest(vessel);
            byte recoveryFlags = vessel.NeedsInitialDockMooring
                ? VesselLifecycleStateMsg.RecoveryFlagUsedPierBerth
                : VesselLifecycleStateMsg.RecoveryFlagNone;
            // Queuing the delta can disconnect a loading peer on mailbox overflow.
            foreach (WorldClientSession peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                bool loading = peer.Stage == PeerJoinStage.LoadingBootstrap;
                if (!loading && peer.Stage != PeerJoinStage.Playing && peer.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                byte channel = actorOnMarket != 0 && peer.SessionId == actorOnMarket ? PeerExt.MarketChannel : PeerExt.InteractiveChannel;
                SendManifestItemOwnerships(peer, loading, manifest, channel);
                bool rider = riders?.Contains(peer.SessionId) == true;
                var notice = new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport, Succeeded = true,
                    RequestId = peer == requester ? requestId : 0u,
                    PoseEpoch = peer == requester || rider ? peer.PlayerPoseEpoch : 0u,
                    RecoveryFlags = (byte)(recoveryFlags | (rider ? VesselLifecycleStateMsg.RecoveryFlagStayAboard : 0)),
                    DestinationPortIndex = portIndex,
                    BoatIndex = vessel.BoatIndex, VesselId = vessel.VesselId, RealPos = vessel.RealPos,
                    Rot = vessel.Rot, OwnerCrewId = vessel.OwnerCrewId, Manifest = manifest,
                };
                if (loading) EnqueueCatchUp(peer, channel, notice);
                else _transport.SendToPeer(peer.SessionId, channel, DeliveryMethod.ReliableOrdered, notice);
            }
        }
    }
}
