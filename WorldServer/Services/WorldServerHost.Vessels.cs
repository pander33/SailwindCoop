using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void HandleVesselPurchaseOrHouseRequest(WorldClientSession session, VesselPurchaseOrHouseRequestMsg req, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null || session.PlayerId == Guid.Empty)
                return;

            VesselCatalogService vesselCatalog = VesselCatalog ?? VesselCatalogService.Default;
            if (vesselCatalog.IsHouseSceneIndex(req.SceneIndex))
            {
                int price = vesselCatalog.GetHouseGoldPrice(req.SceneIndex);
                if (!Economy.PurchaseExclusiveHouse(session.PlayerId, req.SceneIndex, price, wallNowMs, out string houseErr))
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindHouseOwnershipSync,
                        RequestId = req.ClientRequestId,
                        Succeeded = false,
                        ErrorReason = houseErr,
                        BoatIndex = req.SceneIndex,
                    });
                    return;
                }

                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord buyerPr))
                    BroadcastWalletStateForCrewId(buyerPr.CrewId);
                SendPersonalWalletSnapshot(session);
                BroadcastCrewRosterToAllPlaying();
                BroadcastHouseOwnershipSyncToAll(req.ClientRequestId, session.SessionId, req.SceneIndex);
            EmitLog("[Economy] Player \"" + SanitizeForLog(session.PlayerName) + "\" purchased house #" + req.SceneIndex + " for " + price + " Gold.");
                return;
            }

            // A catalogued ship has the server's price. Only the seller knows the price of a mod's ship.
            bool listed = vesselCatalog.TryGetVessel(req.SceneIndex, out _);
            if (!vesselCatalog.CanBuyShipSceneIndex(req.SceneIndex) || (!listed && req.Region == VesselPurchaseOrHouseRequestMsg.HouseRegion) || !IsReasonablePos(req.SpawnPos) || !IsFinite(req.SpawnRot))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Unsupported vessel scene index.",
                    BoatIndex = req.SceneIndex,
                });
                return;
            }

            int shipPrice = listed ? vesselCatalog.GetShipGoldPrice(req.SceneIndex) : req.ExpectedPrice;
            if (Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.VesselActionValidatingEvent>())
            {
                var actionEvt = new SailwindCoop.Server.Contracts.VesselActionValidatingEvent
                {
                    Action = "purchase",
                    PlayerId = session.PlayerId,
                    ActorNetId = session.NetId,
                    PrefabIndex = req.SceneIndex,
                };
                Events.Publish(actionEvt);
                if (actionEvt.Verdict.IsDenied)
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                        RequestId = req.ClientRequestId,
                        Succeeded = false,
                        ErrorReason = actionEvt.Verdict.Reason,
                        BoatIndex = req.SceneIndex,
                    });
                    return;
                }
            }
            ushort cloneBoatIdx = Database.AllocateClonedBoatIndex();
            if (cloneBoatIdx < WorldDatabase.FirstClonedBoatIndex)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Maximum cloned vessel capacity reached.",
                    BoatIndex = req.SceneIndex,
                });
                return;
            }
            VesselSpawnPlan spawnPlan = VesselSpawnService.PlanPurchaseSpawn(
                Database,
                req.SceneIndex,
                req.Region,
                req.SpawnPos,
                req.SpawnRot,
                Ports,
                VesselCatalog);
            if (!Economy.TryRunVesselSpawnPlanningHook(ref spawnPlan, req.SceneIndex, isStarterSpawn: false, out string planDenyReason))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = planDenyReason,
                    BoatIndex = req.SceneIndex,
                });
                return;
            }
            if (!Economy.PurchaseCloneVessel(
                session.PlayerId,
                req.SceneIndex,
                cloneBoatIdx,
                shipPrice,
                spawnPlan,
                wallNowMs,
                out VesselRecord spawnedVr,
                out string shipErr))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = shipErr,
                    BoatIndex = req.SceneIndex,
                });
                return;
            }

            VesselManifestDto manifest = BuildVesselManifest(spawnedVr);
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                DeliverVesselLifecycle(s, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = s.SessionId == session.SessionId ? req.ClientRequestId : 0u,
                    Succeeded = true,
                    BoatIndex = spawnedVr.BoatIndex,
                    VesselId = spawnedVr.VesselId,
                    OwnerCrewId = spawnedVr.OwnerCrewId,
                    Manifest = manifest,
                });
            }

            StepClustering(logicNowMs, forceRun: true);
            BroadcastWalletStateForCrewId(spawnedVr.OwnerCrewId);
            SendPersonalWalletSnapshot(session);
            BroadcastCrewRosterToAllPlaying();
            PublishVesselLifecycleEvent("spawned", spawnedVr);
            EmitLog("[Economy] Player \"" + SanitizeForLog(session.PlayerName) + "\" purchased " +
                vesselCatalog.DescribeHull(spawnedVr.PrefabIndex) + " clone #" + spawnedVr.BoatIndex + " for " + shipPrice + " Gold.");
        }

        private void ApplyPlayerShoreRecovery(PlayerRecord pr, WorldClientSession session, PortCatalogEntry port, Vector3 shorePos, long logicNowMs)
            => ApplyPlayerShoreRecovery(pr, session, new RecoveryShorePlacement(port, shorePos), logicNowMs);

        private void ApplyPlayerShoreRecovery(PlayerRecord pr, WorldClientSession session, RecoveryShorePlacement shore, long logicNowMs)
        {
            pr.SupportKind = SupportAnchorKind.Shore;
            pr.SupportVesselId = Guid.Empty;
            pr.SupportBoatIndex = 0;
            pr.SupportSceneKey = shore.SceneKey;
            pr.SupportPos = shore.RealPos;
            pr.SupportRot = Quaternion.identity;
            pr.LastVisitedPort = shore.PortIndex;
            // Only the legacy player recovery below sends a lifecycle reply. Native rescue
            // has a separate, stamped operation and the durable adapter has its own receipt.
            session.AdvancePlayerPoseEpoch();
            ApplyPlayerShoreRecovery(session, shore, logicNowMs);
        }

        private void ApplyPlayerShoreRecovery(WorldClientSession session, RecoveryShorePlacement shore, long logicNowMs)
        {
            session.AboardBoatIndex = 0;
            session.Routing.RealPos = shore.RealPos;
            session.HasMirrorPose = false;
            FinishAdminVesselJoin(session, false);
            session.PendingTeleportVesselId = Guid.Empty;
            session.PendingTeleportGeneration = 0;
            session.PendingTeleportGuardUntilMs = logicNowMs + 2500L;
            session.PendingTeleportTargetPos = shore.RealPos;
            session.PendingTeleportTargetBoatIndex = 0;
            if (session.NetId != 0u)
                Clusterer.ResetPlayerBubbleAffinity(session.NetId);
        }

        private void ApplyPlayerAboardVesselTeleport(PlayerRecord pr, WorldClientSession session, VesselRecord vr, RecoveryShorePlacement shore, Vector3 vesselRealPos, long logicNowMs)
        {
            if (pr != null)
            {
                if (pr.SupportKind != SupportAnchorKind.Vessel || pr.SupportVesselId != vr.VesselId)
                {
                    pr.SupportPos = new Vector3(0f, 1.8f, 0f);
                    pr.SupportRot = Quaternion.identity;
                }
                pr.SupportKind = SupportAnchorKind.Vessel;
                pr.SupportVesselId = vr.VesselId;
                pr.SupportBoatIndex = vr.BoatIndex;
                pr.SupportSceneKey = shore.SceneKey;
                pr.LastVisitedPort = shore.PortIndex;
            }
            session.AdvancePlayerPoseEpoch();
            session.AboardBoatIndex = vr.BoatIndex;
            session.Routing.RealPos = vesselRealPos;
            session.HasMirrorPose = false;
            FinishAdminVesselJoin(session, false);
            session.PendingTeleportVesselId = Guid.Empty;
            session.PendingTeleportGeneration = 0;
            session.PendingTeleportGuardUntilMs = logicNowMs + 4000L;
            session.PendingTeleportTargetPos = vesselRealPos;
            session.PendingTeleportTargetBoatIndex = vr.BoatIndex;
            if (session.NetId != 0u)
                Clusterer.ResetPlayerBubbleAffinity(session.NetId);
        }

        internal const string LegacyRescueUnavailable = "Legacy recovery is disabled in this experimental durable rescue world.";
        private bool RequiresDurableRescue => (Database.RequiredDurableFeatures & DurableWorldFeatures.RescueV1) != 0;

        private void HandleRecoverVesselRequest(WorldClientSession session, RecoverVesselRequestMsg req, long logicNowMs, bool adminOverride = false)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null)
                return;
            // Do not let an old client (or the old Debug TP adapter) bypass required WAL facts.
            // Base WST7 and storage-only WST8 still use the unchanged legacy recovery path.
            if (RequiresDurableRescue)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                        RequestId = req.ClientRequestId,
                        BoatIndex = req.BoatIndex,
                        Succeeded = false,
                        ErrorReason = LegacyRescueUnavailable,
                    });
                return;
            }
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                return;

            PortCatalogEntry port;
            bool foundPort = Ports != null
                ? (Ports.TryGetPort(req.DestinationPortIndex, out port) || Ports.FindNearestPort(session.Routing.RealPos, out port, out _))
                : (WorldPortCatalog.TryGetPort(req.DestinationPortIndex, out port) || WorldPortCatalog.FindNearestPort(session.Routing.RealPos, out port, out _));
            if (!foundPort)
            {
                port = WorldPortCatalog.Ports[0];
            }

            var shore = new RecoveryShorePlacement(port);
            short destPortIndex = (port.PortIndex >= 0 && port.PortIndex <= short.MaxValue) ? (short)port.PortIndex : (short)-1;
            bool stayAboardRequested = req.Mode == RecoverVesselRequestMsg.ModePlayerAndVesselAboard;
            bool moveVesselRequested = req.Mode == RecoverVesselRequestMsg.ModePlayerAndVessel || stayAboardRequested;
            if (!moveVesselRequested || req.BoatIndex == 0)
            {
                ApplyPlayerShoreRecovery(pr, session, shore, logicNowMs);
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    PoseEpoch = session.PlayerPoseEpoch,
                    RecoveryFlags = VesselLifecycleStateMsg.RecoveryFlagNone,
                    DestinationPortIndex = destPortIndex,
                    Succeeded = true,
                    BoatIndex = 0,
                    RealPos = shore.RealPos,
                });
                return;
            }

            if (!Database.TryGetVesselByBoatIndex(req.BoatIndex, out VesselRecord vr) || vr == null || vr.IsStored)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Vessel not found for recovery.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            if (Database.NativeLampSocketOwnership.HasVessel(vr.VesselId) || BlocksPendingNativeLampVessel(vr.VesselId))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    new VesselLifecycleStateMsg { Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                        RequestId = req.ClientRequestId, Succeeded = false, BoatIndex = req.BoatIndex,
                        ErrorReason = "Detach committed native fittings before teleporting this hull." });
                return;
            }
            bool crewMatch = vr.OwnerCrewId != Guid.Empty
                ? vr.OwnerCrewId == pr.CrewId && (Config.IsSingleCrewMode || vr.AllowsControls(pr.PlayerId))
                : Config.IsSingleCrewMode;
            if (!adminOverride && !crewMatch)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "You cannot recover another crew's vessel.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            if (!adminOverride && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.VesselActionValidatingEvent>())
            {
                var recEvt = new SailwindCoop.Server.Contracts.VesselActionValidatingEvent
                {
                    Action = "recover",
                    PlayerId = session.PlayerId,
                    ActorNetId = session.NetId,
                    BoatIndex = vr.BoatIndex,
                    VesselId = vr.VesselId,
                    PortIndex = port.PortIndex,
                    PrefabIndex = vr.PrefabIndex,
                };
                Events.Publish(recEvt);
                if (recEvt.Verdict.IsDenied)
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                        RequestId = req.ClientRequestId,
                        Succeeded = false,
                        ErrorReason = recEvt.Verdict.Reason,
                        BoatIndex = req.BoatIndex,
                    });
                    return;
                }
            }

            WorldClientSession blockingOther = adminOverride
                ? null
                : FindSessionAboardBoat(vr.BoatIndex, vr.VesselId, session.SessionId);
            if (blockingOther != null)
            {
                ApplyPlayerShoreRecovery(pr, session, shore, logicNowMs);
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    PoseEpoch = session.PlayerPoseEpoch,
                    RecoveryFlags = VesselLifecycleStateMsg.RecoveryFlagNone,
                    DestinationPortIndex = destPortIndex,
                    RealPos = shore.RealPos,
                    Succeeded = false,
                    ErrorReason = "Recovered player; left boat with \"" + SanitizeForLog(blockingOther.PlayerName, 40) + "\" aboard.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            VesselSpawnPlan placement = VesselRecoveryPlanner.PlanAnchorage(Database, port, vr, Ports, VesselCatalog);
            if (!Economy.TryRunVesselSpawnPlanningHook(ref placement, vr.PrefabIndex, isStarterSpawn: false, out string recoveryError))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = recoveryError ?? "Recovery denied.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            VesselRecoveryPlan plan = VesselRecoveryPlanner.PlanMovement(Database, shore, vr, placement);
            // Protocol 143's ClientRequestId only correlates the current UI request. It is not
            // a durable operation key. Do not write a new required WAL format on this legacy path.
            HashSet<uint> riders = null;
            if (stayAboardRequested)
            {
                ApplyPlayerAboardVesselTeleport(pr, session, vr, plan.Shore, plan.Placement.RealPos, logicNowMs);
                riders = new HashSet<uint> { session.SessionId };
                if (adminOverride)
                {
                    foreach (var other in _sessionsById.Values)
                    {
                        if (other == null || other.SessionId == session.SessionId) continue;
                        if (other.Stage != PeerJoinStage.Playing && other.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                        if (other.AboardBoatIndex != vr.BoatIndex) continue;
                        Database.Players.TryGetValue(other.PlayerId, out PlayerRecord otherPr);
                        ApplyPlayerAboardVesselTeleport(otherPr, other, vr, plan.Shore, plan.Placement.RealPos, logicNowMs);
                        riders.Add(other.SessionId);
                    }
                }
            }
            else
            {
                ApplyPlayerShoreRecovery(pr, session, plan.Shore, logicNowMs);
            }
            InvalidateRefitLeasesForBoat(plan.BoatIndex);
            ResetVesselPoseHead(plan.BoatIndex);

            vr.Moorings.Clear();
            foreach (Guid sourceId in plan.IncomingMooringVessels)
            {
                if (!Database.Vessels.TryGetValue(sourceId, out VesselRecord source) || source?.Moorings == null) continue;
                for (int m = source.Moorings.Count - 1; m >= 0; m--)
                    if (VesselRecoveryPlanner.IsIncomingMooring(source.Moorings[m], plan.BoatIndex))
                        source.Moorings.RemoveAt(m);
            }
            Handovers.CancelBoat(vr.BoatIndex);
            Clusterer.ResetVesselBubbleAffinity(vr.BoatIndex);
            foreach (ActiveBubble bubble in Clusterer.CurrentBubbles.Values)
                bubble?.SimulatedBoatIndices.Remove(vr.BoatIndex);

            if (!adminOverride || vr.WaterLevel >= 0.99f)
                vr.WaterLevel = 0f;
            vr.Generation = plan.NextGeneration;
            vr.SuppressPoseUpdatesUntilLogicMs = logicNowMs + 3000L;

            VesselSpawnService.ApplySpawnPlacement(vr, plan.Placement);

            PublishVesselRecovery(vr, destPortIndex, requester: session, requestId: req.ClientRequestId, riders: riders);
            StepClustering(logicNowMs, forceRun: true);
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[World] Recovered player \"" + SanitizeForLog(session.PlayerName) + "\" and vessel #" + vr.BoatIndex +
                " to " + port.Name + (stayAboardRequested ? " (aboard)." : "."));
        }

        private void BroadcastHouseOwnershipSyncToAll(uint requestId, uint requesterSessionId, ushort focusSceneIdx = 0)
        {
            int count = Database.OwnedHouses.Count;
            var scenes = new ushort[count];
            var owners = new Guid[count];
            int idx = 0;
            foreach (var kv in Database.OwnedHouses)
            {
                scenes[idx] = kv.Key;
                owners[idx] = kv.Value;
                idx++;
            }
            Guid focusOwner = focusSceneIdx != 0 && Database.OwnedHouses.TryGetValue(focusSceneIdx, out Guid fo) ? fo : Guid.Empty;
            VesselLifecycleStateMsg Snapshot(uint id) => new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindHouseOwnershipSync,
                RequestId = id,
                Succeeded = true,
                BoatIndex = focusSceneIdx,
                OwnerCrewId = focusOwner,
                HouseSceneIndices = scenes,
                HouseOwnerCrewIds = owners,
            };
            // The list can exceed 1 MB: serialize it once for everybody except the requester.
            var observers = new WorldFanout(_transport, Snapshot(0u));
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                if (requestId != 0u && s.SessionId == requesterSessionId)
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, Snapshot(requestId));
                else
                    observers.Send(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            }
        }

        private static void UpdateStarterHarbourLeftFlag(VesselRecord vr)
        {
            if (vr == null || !vr.IsStarterVessel || vr.HasLeftStarterHarbour)
                return;
            int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));
            WorldDatabase.GetRegionStarterSpec(region, out _, out Vector3 pierBoatPos, out _, out _, out _, out _, out _, out _, out _, out _);
            if ((vr.RealPos - pierBoatPos).sqrMagnitude > StarterHarbourRadiusMeters * StarterHarbourRadiusMeters)
                vr.HasLeftStarterHarbour = true;
        }

        public int SweepIdleStarterBoats(long wallNowMs, long logicNowMs)
        {
            if (Config.StoreIdleStarterBoatAfterDays <= 0 || Config.IsSingleCrewMode)
                return 0;

            long thresholdMs = (long)Config.StoreIdleStarterBoatAfterDays * 86400000L;
            var candidates = new List<VesselRecord>(Database.Vessels.Values);
            int storedCount = 0;

            for (int i = 0; i < candidates.Count; i++)
            {
                VesselRecord v = candidates[i];
                if (v == null || v.IsStored || !v.IsStarterVessel || v.HasLeftStarterHarbour ||
                    v.OwnerCrewId == Guid.Empty || v.ActiveYardVisitId != Guid.Empty ||
                    Handovers.HasActiveHandover(v.BoatIndex))
                    continue;

                UpdateStarterHarbourLeftFlag(v);
                if (v.HasLeftStarterHarbour)
                    continue;

                if (!Database.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord ownerCrew) ||
                    ownerCrew == null || ownerCrew.IsGlobalSingleCrew)
                    continue;

                bool occupiedOrCrewOnline = false;
                foreach (var s in _sessionsById.Values)
                {
                    if (s == null)
                        continue;
                    if (s.AboardBoatIndex == v.BoatIndex)
                    {
                        occupiedOrCrewOnline = true;
                        break;
                    }
                    if (s.PlayerId != Guid.Empty &&
                        Database.Players.TryGetValue(s.PlayerId, out PlayerRecord opr) &&
                        opr != null)
                    {
                        if (opr.CrewId == v.OwnerCrewId ||
                            (opr.SupportKind == SupportAnchorKind.Vessel && opr.SupportVesselId == v.VesselId))
                        {
                            occupiedOrCrewOnline = true;
                            break;
                        }
                    }
                }
                if (occupiedOrCrewOnline)
                    continue;

                long latestOwnerActivityMs = 0L;
                bool anyCrewMemberOnline = false;
                if (v.OriginalOwnerPlayerId != Guid.Empty &&
                    Database.Players.TryGetValue(v.OriginalOwnerPlayerId, out PlayerRecord origOwner) &&
                    origOwner != null &&
                    origOwner.CrewId == v.OwnerCrewId)
                {
                    if (origOwner.IsOnline)
                        anyCrewMemberOnline = true;
                    latestOwnerActivityMs = Math.Max(latestOwnerActivityMs, origOwner.LastSeenUtcMs);
                }
                for (int m = 0; m < ownerCrew.MemberPlayerIds.Count; m++)
                {
                    if (Database.Players.TryGetValue(ownerCrew.MemberPlayerIds[m], out PlayerRecord mpr) && mpr != null)
                    {
                        if (mpr.IsOnline)
                        {
                            anyCrewMemberOnline = true;
                            break;
                        }
                        if (mpr.LastSeenUtcMs > latestOwnerActivityMs)
                            latestOwnerActivityMs = mpr.LastSeenUtcMs;
                    }
                }
                latestOwnerActivityMs = Math.Max(latestOwnerActivityMs, v.LastManualRestoreUtcMs);
                if (anyCrewMemberOnline || latestOwnerActivityMs <= 0L || wallNowMs - latestOwnerActivityMs < thresholdMs)
                    continue;

                var attachedItemIds = new List<uint>();
                foreach (var item in Database.Items.Values)
                {
                    if (item != null &&
                        item.Placement != ItemPlacementKind.Tombstone &&
                        Database.IsItemAttachedToVessel(item, v.VesselId))
                    {
                        attachedItemIds.Add(item.ItemId);
                    }
                }

                if (!Economy.StoreIdleStarterVessel(v.VesselId, wallNowMs, out VesselRecord storedVr) || storedVr == null)
                    continue;

                InvalidateRefitLeasesForBoat(storedVr.BoatIndex);
                ResetVesselPoseHead(storedVr.BoatIndex);
                Handovers.PurgeMissingVessels(Database);

                var recipients = new List<WorldClientSession>(_sessionsById.Values);
                var storedNotice = new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                    Succeeded = true,
                    BoatIndex = storedVr.BoatIndex,
                    VesselId = storedVr.VesselId,
                    OwnerCrewId = storedVr.OwnerCrewId,
                    ErrorReason = "stored",
                };
                for (int ri = 0; ri < recipients.Count; ri++)
                {
                    WorldClientSession s = recipients[ri];
                    if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                        _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, storedNotice);
                    else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(s, PeerExt.InteractiveChannel, storedNotice);
                }
                for (int idx = 0; idx < attachedItemIds.Count; idx++)
                {
                    var dso = new DespawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item,
                        InstanceId = unchecked((int)attachedItemIds[idx]),
                    };
                    for (int ri = 0; ri < recipients.Count; ri++)
                    {
                        WorldClientSession s = recipients[ri];
                        if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                        {
                            MarkPeerEvictedLiveItem(s, attachedItemIds[idx]);
                            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, dso);
                        }
                        else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                        {
                            MarkPeerEvictedLiveItem(s, attachedItemIds[idx]);
                            EnqueueCatchUp(s, PeerExt.InteractiveChannel, dso);
                        }
                    }
                }

                storedCount++;
                PublishVesselLifecycleEvent("stored", storedVr);
                EmitLog("[StarterStorage] Stored idle untouched starter boat #" + storedVr.BoatIndex +
                    " after " + Config.StoreIdleStarterBoatAfterDays + " day(s) offline (preserved " +
                    attachedItemIds.Count + " item(s)).");
            }

            if (storedCount > 0)
            {
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
            }
            return storedCount;
        }

        private VesselManifestDto BuildVesselManifest(VesselRecord vr) =>
            BuildVesselManifest(vr, out _);

        internal VesselManifestDto BuildVesselManifest(VesselRecord vr, out bool truncatedDeck)
        {
            truncatedDeck = false;
            var deckItems = new List<ItemManifestDto>();
            foreach (var item in Database.Items.Values)
            {
                if (item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == vr.VesselId)
                {
                    if (deckItems.Count < VesselManifestDto.MaxItems)
                    {
                        deckItems.Add(new ItemManifestDto
                        {
                            ItemId = item.ItemId,
                            PrefabIndex = item.PrefabIndex,
                            LocalPos = item.LocalPos,
                            LocalRot = item.LocalRot,
                            Nailed = item.Nailed,
                            ItemRevision = item.ItemRevision,
                            Health = item.Health,
                            Amount = item.Amount,
                        });
                    }
                    else
                    {
                        truncatedDeck = true;
                        break;
                    }
                }
            }

            MooringLinkDto[] moorings = null;
            if (vr.Moorings != null && vr.Moorings.Count > 0)
            {
                moorings = new MooringLinkDto[vr.Moorings.Count];
                for (int i = 0; i < vr.Moorings.Count; i++)
                {
                    MooringLinkDto m = vr.Moorings[i];
                    moorings[i] = new MooringLinkDto
                    {
                        MooringIndex = m.MooringIndex,
                        IsVesselTarget = m.IsVesselTarget,
                        TargetDockId = m.TargetDockId,
                        TargetBoatIndex = m.TargetBoatIndex,
                        TargetCleatIndex = m.TargetCleatIndex,
                        SpringLength = m.SpringLength,
                        IsActive = m.IsActive,
                        TargetRealPos = m.TargetRealPos,
                    };
                }
            }

            return new VesselManifestDto
            {
                VesselId = vr.VesselId,
                BoatIndex = vr.BoatIndex,
                Generation = vr.Generation,
                PrefabIndex = vr.PrefabIndex,
                RealPos = vr.RealPos,
                Rot = vr.Rot,
                PartLayout = (int[])(vr.PartLayout ?? Array.Empty<int>()).Clone(),
                HullColors = (int[])(vr.HullColors ?? Array.Empty<int>()).Clone(),
                DeckItems = deckItems.ToArray(),
                RopeLengths = (float[])(vr.RopeLengths ?? Array.Empty<float>()).Clone(),
                RudderInput = vr.RudderInput,
                WheelLocked = vr.WheelLocked,
                Anchor = new AnchorSnapshotDto
                {
                    Set = vr.AnchorSet,
                    Held = vr.AnchorHeld,
                    CurrentLength = vr.AnchorLength,
                },
                Damage = new BoatDamageDto
                {
                    HullDamage = vr.HullDamage,
                    WaterLevel = vr.WaterLevel,
                    Oakum = vr.Oakum,
                },
                Moorings = moorings ?? Array.Empty<MooringLinkDto>(),
                NeedsInitialDockMooring = vr.NeedsInitialDockMooring,
                OwnerCrewId = vr.OwnerCrewId,
                CustomName = vr.CustomName ?? "",
                PurchasePriceGold = vr.PurchasePriceGold,
                StarterSetPending = vr.StarterSetPending,
                HasCustomRig = vr.HasCustomRig,
                Sails = VesselRecord.CloneSails(vr.Sails),
                ModRig = vr.ModRig ?? "",
            };
        }

        internal const float MaxWorldCoord = 2000000f;
        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static float ClampFiniteNeed(float v, float min, float max, float fallback)
            => !IsFinite(v) ? fallback : Math.Max(min, Math.Min(max, v));
        internal static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);
        internal static bool IsFinite(Quaternion q) => IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w);
        public static bool IsReasonablePos(Vector3 v) => IsFinite(v) && Math.Abs(v.x) <= MaxWorldCoord && Math.Abs(v.y) <= MaxWorldCoord && Math.Abs(v.z) <= MaxWorldCoord;

        private static bool AreFloatsFinite(float[] values)
        {
            if (values == null) return true;
            for (int i = 0; i < values.Length; i++)
                if (!IsFinite(values[i])) return false;
            return true;
        }

        private MooringLinkDto[] FilterUnavailableMoorings(MooringLinkDto[] links)
        {
            if (links == null || links.Length == 0) return Array.Empty<MooringLinkDto>();
            // A linked boat's checkpoint can still be in flight when its target moves.
            // Fence inbound ropes for the same interval as the target's old pose.
            long now = CurrentLogicMs();
            bool Unavailable(MooringLinkDto link) => link.IsVesselTarget &&
                Database.TryGetVesselByBoatIndex(link.TargetBoatIndex, out var target) &&
                (target.IsStored || now < target.SuppressPoseUpdatesUntilLogicMs);
            return Array.Exists(links, Unavailable) ? Array.FindAll(links, link => !Unavailable(link)) : links;
        }

        private static bool AreMooringsFinite(MooringLinkDto[] moorings)
        {
            if (moorings == null) return true;
            for (int i = 0; i < moorings.Length; i++)
            {
                if (!IsFinite(moorings[i].SpringLength) || !IsReasonablePos(moorings[i].TargetRealPos))
                    return false;
            }
            return true;
        }

        private void DeliverVesselLifecycle(WorldClientSession peer, VesselLifecycleStateMsg notice,
            byte channel = PeerExt.InteractiveChannel)
        {
            // An earlier ownership delta can overflow catch-up and invalidate a captured session.
            if (!_sessionsById.TryGetValue(peer.SessionId, out var current) || !ReferenceEquals(current, peer)) return;
            if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                _transport.SendToPeer(peer.SessionId, channel, DeliveryMethod.ReliableOrdered, notice);
            else if (peer.Stage != PeerJoinStage.LoadingBootstrap || !EnqueueCatchUp(peer, channel, notice))
                return;

            if (notice.Manifest?.DeckItems?.Length > 0)
                NoteCartManifestProjection(peer, notice.Manifest);
        }

        // A manifest delivers item identities independently of the optional
        // mission-ownership rows and ordinary live spawn stream.
        private void NoteCartManifestProjection(WorldClientSession sess, VesselManifestDto manifest)
        {
            if (sess == null || manifest?.DeckItems == null) return;
            foreach (var item in manifest.DeckItems)
                if (item != null) NoteCartProjection(sess, item.ItemId);
        }

        private void SendManifestItemOwnerships(WorldClientSession sess, bool enqueueIfLoading, VesselManifestDto manifest,
            byte channel = PeerExt.InteractiveChannel)
        {
            if (sess == null || manifest?.DeckItems == null || manifest.DeckItems.Length == 0) return;
            for (int i = 0; i < manifest.DeckItems.Length; i++)
            {
                ItemManifestDto dm = manifest.DeckItems[i];
                if (dm == null || dm.ItemId == 0u ||
                    !Database.Items.TryGetValue(dm.ItemId, out ItemRecord item) || item == null ||
                    item.Placement == ItemPlacementKind.Tombstone)
                    continue;
                // Deck manifests are deliberately compact and carry no sold
                // flag. Supply the exact baseline when that default is false.
                if (!item.IsSold && item.Placement == ItemPlacementKind.VesselDeck &&
                    item.VesselId == manifest.VesselId &&
                    Database.Vessels.TryGetValue(manifest.VesselId, out var vessel))
                {
                    var snapshot = BuildDirectItemSpawnMsg(item, vessel);
                    snapshot.Tick = Database.ServerTick;
                    sess.ScopedJoinItems?.Add(item.ItemId);
                    ClearPeerEvictedLiveItem(sess, item.ItemId);
                    if (enqueueIfLoading)
                    {
                        if (!EnqueueCatchUp(sess, channel, snapshot)) return;
                    }
                    else
                        _transport.SendToPeer(sess.SessionId, channel, DeliveryMethod.ReliableOrdered, snapshot);
                    NoteCartProjection(sess, item.ItemId);
                }
                if (LegacyMissionCargoFence.ProjectSlot(Database, item) < 0)
                    continue;
                var ownership = BuildOwnershipMessage(item);
                if (enqueueIfLoading)
                    EnqueueCatchUp(sess, channel, ownership);
                else
                    _transport.SendToPeer(sess.SessionId, channel, DeliveryMethod.ReliableOrdered, ownership);
            }
        }

        private static int MeasurePrewarmEnvelopeBytes(BubblePrewarmMsg msg)
        {
            var probe = new NetDataWriter();
            probe.Put((byte)msg.Type);
            msg.Serialize(probe);
            return probe.Length;
        }

        private bool SendPrewarmManifestChunks(
            WorldClientSession sess,
            bool enqueueIfLoading,
            uint targetLeaderNetId,
            int originStepsX,
            int originStepsZ,
            List<VesselManifestDto> manifests,
            WaveCycleDto firstChunkCycle,
            float[] firstChunkPhases,
            long logicNowMs,
            bool includeMissionOwnership = true,
            HashSet<ushort> skippedBoats = null)
        {
            if (sess == null || manifests == null || manifests.Count == 0) return false;
            int offset = 0;
            bool firstChunk = true;
            bool anySkipped = false;
            bool anySent = false;
            const int maxChunkItems = VesselManifestDto.MaxItems;
            int maxBytes = BubbleWire.MaxEnvelopeBytes;
            while (offset < manifests.Count)
            {
                var chunk = new List<VesselManifestDto>();
                int itemTotal = 0;
                BubblePrewarmMsg msg = null;
                while (offset < manifests.Count && chunk.Count < BubblePrewarmMsg.MaxIncomingVessels)
                {
                    VesselManifestDto next = manifests[offset];
                    int itemCount = next != null && next.DeckItems != null ? next.DeckItems.Length : 0;
                    if (chunk.Count > 0 && itemTotal + itemCount > maxChunkItems)
                        break;
                    chunk.Add(next);
                    var candidate = new BubblePrewarmMsg
                    {
                        TargetLeaderNetId = firstChunk ? targetLeaderNetId : 0u,
                        LeaderOriginStepsX = firstChunk ? originStepsX : 0,
                        LeaderOriginStepsZ = firstChunk ? originStepsZ : 0,
                        IncomingVessels = chunk.ToArray(),
                        Cycle = firstChunk && firstChunkCycle != null
                            ? firstChunkCycle
                            : new WaveCycleDto { ServerTick = logicNowMs, CurrentTime = -1f },
                        PhasesWindAndInertia = firstChunk && firstChunkPhases != null
                            ? firstChunkPhases
                            : Array.Empty<float>(),
                    };
                    if (MeasurePrewarmEnvelopeBytes(candidate) > maxBytes)
                    {
                        chunk.RemoveAt(chunk.Count - 1);
                        if (chunk.Count == 0)
                        {
                            anySkipped = true;
                            if (next != null) skippedBoats?.Add(next.BoatIndex);
                            EmitLog("[Prewarm] Skipped oversized vessel manifest #" + (next?.BoatIndex ?? 0) +
                                " exceeding " + maxBytes + " bytes.");
                            offset++;
                        }
                        break;
                    }
                    msg = candidate;
                    itemTotal += itemCount;
                    offset++;
                }

                if (msg == null) continue;
                bool canReviveInScope = !enqueueIfLoading && sess.Stage == PeerJoinStage.Playing;
                for (int c = 0; c < chunk.Count; c++)
                {
                    if (canReviveInScope)
                        ReviveEvictedVesselItemsForPeer(sess, chunk[c].VesselId);
                    if (includeMissionOwnership)
                        SendManifestItemOwnerships(sess, enqueueIfLoading, chunk[c]);
                }

                if (enqueueIfLoading)
                {
                    if (!EnqueueCatchUp(sess, PeerExt.InteractiveChannel, msg)) return false;
                }
                else
                    _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                // Wave refreshes can deliver new IDs even without ownership messages.
                for (int c = 0; c < chunk.Count; c++)
                    NoteCartManifestProjection(sess, chunk[c]);
                anySent = true;
                firstChunk = false;
            }
            return anySent && !anySkipped;
        }

        private void BroadcastStarterVesselSpawn(VesselRecord vessel, uint? bootstrapSessionId = null)
        {
            var notice = new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                Succeeded = true,
                BoatIndex = vessel.BoatIndex,
                VesselId = vessel.VesselId,
                OwnerCrewId = vessel.OwnerCrewId,
                Manifest = BuildVesselManifest(vessel),
                ErrorReason = bootstrapSessionId.HasValue ? VesselLifecycleStateMsg.InitialStarterSpawn : "starter",
            };
            foreach (WorldClientSession peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (peer.SessionId == bootstrapSessionId) continue;
                DeliverVesselLifecycle(peer, notice);
            }
        }

    }
}
