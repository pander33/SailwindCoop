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
        private bool ApplyPlayerCharacterState(
            WorldClientSession session,
            PlayerCharacterStateMsg charState,
            long logicNowMs,
            long wallNowMs,
            bool ignoreThrottle,
            bool skipReputation = false,
            bool stampedNativeRescue = false)
            => ReducePlayerCharacterState(session, charState, logicNowMs, wallNowMs, ignoreThrottle,
                out _, skipReputation, stampedNativeRescue);

        private bool ReducePlayerCharacterState(WorldClientSession session, PlayerCharacterStateMsg charState,
            long logicNowMs, long wallNowMs, bool ignoreThrottle, out EmbeddedOwnerSaveRefusal refusal,
            bool skipReputation, bool stampedNativeRescue)
        {
            refusal = EmbeddedOwnerSaveRefusal.CharacterSession;
            if (session == null || charState == null ||
                session.NativeRescue != null && !stampedNativeRescue ||
                session.Stage != PeerJoinStage.Playing ||
                session.PlayerId == Guid.Empty)
                return false;
            if (!ignoreThrottle && logicNowMs - session.LastCharStateLogicMs < 1000L &&
                !IsMushroomQueueCompletion(session.PlayerId, charState)) return false;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord charPr) || charPr == null)
                return false;

            refusal = EmbeddedOwnerSaveRefusal.CharacterConsumption;
            if (!AcceptConsumeCharacterSample(session, charState)) return false;
            refusal = EmbeddedOwnerSaveRefusal.CharacterMushroom;
            if (!AcceptMushroomProgress(session.PlayerId, charState, wallNowMs)) return false;
            session.LastCharStateLogicMs = logicNowMs;
            charPr.Food = ClampFiniteNeed(charState.Food, 0f, 200f, charPr.Food);
            charPr.FoodDebt = ClampFiniteNeed(charState.FoodDebt, 0f, 200f, charPr.FoodDebt);
            charPr.Water = ClampFiniteNeed(charState.Water, 0f, 200f, charPr.Water);
            charPr.Sleep = ClampFiniteNeed(charState.Sleep, 0f, 200f, charPr.Sleep);
            charPr.SleepDebt = ClampFiniteNeed(charState.SleepDebt, 0f, 200f, charPr.SleepDebt);
            charPr.Vitamins = ClampFiniteNeed(charState.Vitamins, 0.01f, 200f, charPr.Vitamins);
            charPr.Protein = ClampFiniteNeed(charState.Protein, 0.01f, 200f, charPr.Protein);
            charPr.Alcohol = ClampFiniteNeed(charState.Alcohol, 0f, 200f, charPr.Alcohol);
            charPr.Tobacco = ClampFiniteNeed(charState.TobaccoWhite, 0f, 200f, charPr.Tobacco);
            charPr.TobaccoGreen = ClampFiniteNeed(charState.TobaccoGreen, 0f, 200f, charPr.TobaccoGreen);
            charPr.TobaccoBlack = ClampFiniteNeed(charState.TobaccoBlack, 0f, 200f, charPr.TobaccoBlack);
            charPr.TobaccoBrown = ClampFiniteNeed(charState.TobaccoBrown, 0f, 200f, charPr.TobaccoBrown);
            if (session.NativeRescue == null && charState.LastVisitedPort >= -1 && charState.LastVisitedPort <= 63)
                charPr.LastVisitedPort = charState.LastVisitedPort;
            if (!skipReputation && !HasCanonicalCargoCredit && wallNowMs >= session.SkipRepOverwriteUntilWallMs &&
                (ignoreThrottle || logicNowMs - session.LastRepSyncLogicMs >= 2000L))
            {
                if (!session.SupportsPreparedMissionReputationFence || session.RequiredReputationGeneration == 0 ||
                    charState.ReputationGeneration == session.RequiredReputationGeneration)
                {
                    session.LastRepSyncLogicMs = logicNowMs;
                    if (RequiresScopedAuthorityV1 && session.ScopedGrantSent &&
                        _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint bound) && bound == session.SessionId)
                        Economy.SyncAuthenticatedPlayerReputation(session.PlayerId, charState.Reputation, wallNowMs);
                    else
                        Economy.SyncPlayerReputation(session.PlayerId, charState.Reputation, wallNowMs);
                }
                else if (wallNowMs >= session.NextReputationProjectionWallMs)
                {
                    // Neither age nor a newer needs sample permits old reputation
                    // to overwrite a committed payout. Resend using the CURRENT
                    // crew and the same generation (e.g. following a crew change).
                    SendCrewMissionsToSession(session, projectReputation: true, retryReputation: true);
                }
            }
            session.CharStatesApplied++;
            refusal = EmbeddedOwnerSaveRefusal.None;
            return true;
        }

        private void OnPeerDepartingWithCharacter(uint sessionId, PlayerCharacterStateMsg snapshot)
        {
            if (_disposed || !_sessionsById.TryGetValue(sessionId, out var session) ||
                !_onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint boundSession) ||
                boundSession != sessionId)
                return;
            // A terminal health/needs snapshot can bypass the periodic rate limit
            // once, but must not bypass normal reputation reconciliation.
            ApplyFinalCharacterState(session, snapshot, departing: true);
        }

        internal const long ShipyardPreviewLeaseMs = 5000L;

        private bool TryHandleShipyardPreviewEnvelope(WorldClientSession session, byte channel, DeliveryMethod method,
            ArraySegment<byte> payload)
        {
            if (!ShipyardPreviewWire.IsEnvelope(payload)) return false;
            if (channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered ||
                session.Stage != PeerJoinStage.Playing || (RequiresScopedAuthorityV1 && !session.ScopedGrantSent) ||
                payload.Count > ShipyardPreviewWire.MaxEnvelopeWireBytes)
            {
                RejectedByDirectionGateCount++;
                return true;
            }
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) is BubbleControlEnvelopeMsg env) ||
                !reader.EndOfData || !ShipyardPreviewWire.TryRead(env, out var frame))
            {
                RejectedByDirectionGateCount++;
                return true;
            }
            if (frame.BoatIndex == 0)
            {
                if (session.ShipyardPreviewBubbleId != session.Routing.BubbleId ||
                    (frame.BubbleId == session.Routing.BubbleId && frame.BubbleEpoch >= session.ShipyardPreviewBubbleEpoch))
                    session.ClearShipyardPreview();
                return true;
            }
            if (frame.BubbleId != session.Routing.BubbleId || frame.BubbleEpoch != session.Routing.BubbleEpoch ||
                !Clusterer.CurrentBubbles.TryGetValue(frame.BubbleId, out ActiveBubble bubble) ||
                bubble.BubbleEpoch != frame.BubbleEpoch ||
                !bubble.MemberNetIds.Contains(session.NetId) ||
                !bubble.SimulatedBoatIndices.Contains(frame.BoatIndex) ||
                !Database.TryGetVesselByBoatIndex(frame.BoatIndex, out VesselRecord vr) ||
                vr == null || vr.IsStored)
                return true;
            if (!Config.IsSingleCrewMode && vr.OwnerCrewId != Guid.Empty &&
                (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr) || pr == null ||
                 vr.OwnerCrewId != pr.CrewId || !vr.AllowsControls(session.PlayerId)))
                return true;

            session.ShipyardPreviewBoatIndex = frame.BoatIndex;
            session.ShipyardPreviewBubbleId = frame.BubbleId;
            session.ShipyardPreviewBubbleEpoch = frame.BubbleEpoch;
            session.ShipyardPreviewExpiresAtMs = CurrentLogicMs() + ShipyardPreviewLeaseMs;
            return true;
        }

        private bool HasActiveShipyardPreview(WorldClientSession session, ActiveBubble bubble, long nowMs, out ushort boatIndex)
        {
            boatIndex = 0;
            if (session == null || session.ShipyardPreviewBoatIndex == 0)
                return false;
            if (bubble == null || session.Stage != PeerJoinStage.Playing ||
                nowMs > session.ShipyardPreviewExpiresAtMs ||
                session.ShipyardPreviewBubbleId != bubble.BubbleId ||
                !bubble.SimulatedBoatIndices.Contains(session.ShipyardPreviewBoatIndex))
            {
                session.ClearShipyardPreview();
                return false;
            }
            boatIndex = session.ShipyardPreviewBoatIndex;
            return true;
        }

        private void HandleBubbleCheckpoint(WorldClientSession session, BubbleCheckpointMsg cp)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                session.Routing.BubbleId != cp.BubbleId ||
                session.Routing.BubbleEpoch != cp.BubbleEpoch || cp.Tick < 0L)
                return;
            if (!Clusterer.CurrentBubbles.TryGetValue(cp.BubbleId, out ActiveBubble bubble) ||
                bubble.BubbleEpoch != cp.BubbleEpoch || bubble.LeaderNetId != session.NetId)
                return;

            session.BubbleCheckpointsApplied++;

            long logicNowMs = CurrentLogicMs();
            var bubbleVesselIds = new HashSet<Guid>();
            for (int i = 0; i < cp.Vessels.Length; i++)
            {
                VesselCheckpointDto dto = cp.Vessels[i];
                if (!ValidVesselCheckpointValues(dto)) continue;
                if (!Database.TryGetVesselByBoatIndex(dto.BoatIndex, out VesselRecord vr) ||
                    (dto.VesselId != Guid.Empty && dto.VesselId != vr.VesselId))
                    continue;
                if (vr.IsStored || Handovers.HasActiveHandover(vr.BoatIndex) ||
                    !CanPublishScopedVessel(session, vr.BoatIndex))
                    continue;
                if (vr.AssignedBubbleId != cp.BubbleId || !bubble.SimulatedBoatIndices.Contains(vr.BoatIndex))
                    continue;
                if ((Config.AtomicNativeShipyard || dto.Generation != 0u) && vr.Generation != 0u && dto.Generation != vr.Generation)
                    continue;
                if (logicNowMs < vr.SuppressPoseUpdatesUntilLogicMs)
                {
                    // A valid heartbeat can arrive during an administrative pose fence.
                    bubbleVesselIds.Add(vr.VesselId);
                    continue;
                }
                if (ApplyCheckpointVessel(vr, session.NetId, cp.Tick, dto) != VesselPosePart.None)
                    bubbleVesselIds.Add(vr.VesselId);
            }

            if (bubbleVesselIds.Count != 0 && !IsPaused)
                session.LeaderLink.RecordCheckpoint(cp.BubbleId, cp.BubbleEpoch, logicNowMs);

            for (int i = 0; i < cp.SettledItems.Length; i++)
            {
                SettledItemPoseDto si = cp.SettledItems[i];
                if (!IsFinite(si.LocalPos) || !IsFinite(si.LocalRot) || !IsFinite(si.Health) || !IsFinite(si.Amount))
                    continue;
                if (BlocksNativeLampPlacement(si.ItemId) || !Database.Items.TryGetValue(si.ItemId, out ItemRecord ir) ||
                    ir == null ||
                    ir.Placement == ItemPlacementKind.Tombstone || Database.IsItemAnchoredToStoredVessel(ir) ||
                    ir.Placement == ItemPlacementKind.PlayerBelt ||
                    ir.Placement == ItemPlacementKind.PlayerHand ||
                    si.ItemRevision < ir.ItemRevision)
                    continue;

                Guid effectiveVesselId = si.VesselId != Guid.Empty
                    ? si.VesselId
                    : (ir.Placement == ItemPlacementKind.VesselDeck ? ir.VesselId : Guid.Empty);
                if (effectiveVesselId == Guid.Empty)
                    continue;
                if (!Database.Vessels.TryGetValue(effectiveVesselId, out VesselRecord targetVessel) ||
                    IsDeckAuthorityPending(targetVessel.BoatIndex, si.ItemId) ||
                    targetVessel.AssignedBubbleId != cp.BubbleId ||
                    !bubble.SimulatedBoatIndices.Contains(targetVessel.BoatIndex))
                    continue;
                if (!IsItemInBubbleScope(ir, bubble))
                    continue;
                if ((ir.Placement == ItemPlacementKind.Container || ir.Placement == ItemPlacementKind.Fixture) &&
                    ir.ParentItemId != 0u)
                    continue;
                if (TryExtractCargoInventorySlot(ir.SceneKey, out int existingInvSlot) && existingInvSlot >= 100)
                    continue;

                // SettledItems is another producer of loose poses. Its reliable
                // checkpoint may overtake motion or arrive after newer motion.
                bool waterFence = ConflictsNativeWaterFence(si.ItemId, si.ItemRevision, si.Health, null, session.SessionId);
                uint revision = Math.Max(1u, waterFence ? ir.ItemRevision : si.ItemRevision);
                bool sameStream = ir.LastLoosePose.Matches(cp.BubbleId, cp.BubbleEpoch, session.NetId, revision);
                if (sameStream && cp.Tick < ir.LastLoosePose.SampleTick) continue;
                ApplySettledCheckpointPose(session, cp, si, ir, effectiveVesselId, waterFence, revision, sameStream);
            }
        }

        // Shared by ordinary (partial) heartbeats and the preflighted final capture.
        private void ApplySettledCheckpointPose(WorldClientSession session, BubbleCheckpointMsg cp,
            SettledItemPoseDto si, ItemRecord ir, Guid effectiveVesselId, bool waterFence, uint revision, bool sameStream)
        {
            uint previousItemRevision = ir.ItemRevision;
            ApplyDeckPose(ir, effectiveVesselId, si.LocalPos, si.LocalRot, revision);
            if (cp.Tick > 0 && (!sameStream || cp.Tick > ir.LastLoosePose.SampleTick))
                ir.LastLoosePose = new ItemRecord.LoosePoseClock
                {
                    BubbleId = cp.BubbleId, Epoch = cp.BubbleEpoch, Leader = session.NetId,
                    Revision = revision, SampleTick = cp.Tick,
                    Attached = sameStream && ir.LastLoosePose.Attached
                };
            ir.Nailed = si.Nailed;
            if (_openGroundScrolls.Count != 0 && Clusterer.CurrentBubbles.TryGetValue(cp.BubbleId, out var scrollBubble) &&
                scrollBubble.BubbleEpoch == cp.BubbleEpoch)
                ObserveGroundScrollPlacement(ir, previousItemRevision, scrollBubble);
            // A settled pose may confirm placement at the exact commit
            // revision, but it does not author a newer consumption scalar.
            if (!waterFence && (ir.NativeConsumeRevision == 0 || si.ItemRevision > ir.NativeConsumeRevision))
            {
                float amount=si.Amount, health=si.Health;
                Clusterer.CurrentBubbles.TryGetValue(cp.BubbleId,out var scope);
                if(scope?.BubbleEpoch!=cp.BubbleEpoch)scope=null;
                PreserveSwapLureScalars(ir,scope,si.ItemRevision,ref amount,ref health);
                ir.Health = health;
                if (!IsManagedConsumablePrefab(session, ir.PrefabIndex) && !(BlocksLegacySealCrate && ir.PrefabIndex == SealCrateWire.NailsPrefab))
                    ir.Amount = CaulkStackAmountObservation(session, si.ItemId, ir.PrefabIndex, cp.Tick, si.ItemRevision, amount);
            }
        }

        private static void ApplyDeckPose(ItemRecord item, Guid vesselId, Vector3 pos, Quaternion rot, uint revision)
        {
            item.Placement = ItemPlacementKind.VesselDeck;
            item.ParentItemId = 0u;
            item.HolderPlayerId = Guid.Empty;
            item.SlotKey = 0;
            item.LastConfirmedKind = SupportAnchorKind.Vessel;
            item.VesselId = item.LastConfirmedVesselId = vesselId;
            item.SceneKey = item.LastConfirmedSceneKey = "";
            item.LocalPos = item.LastConfirmedPos = pos;
            item.LocalRot = item.LastConfirmedRot = rot;
            item.ItemRevision = Math.Max(item.ItemRevision, revision);
        }

        private bool ApplyHandoverSnapshotToDb(VesselHandoverSnapshotMsg snap, uint producer, bool commit)
        {
            if (snap == null) return false;
            // Validate an old leader's overlay before sending it, but only
            // publish it to the canonical DB after the new leader commits.
            DeckItemPoseDto[] incoming = snap.LiveItems;
            if (!commit) snap.LiveItems = Array.Empty<DeckItemPoseDto>();
            if (!IsReasonablePos(snap.RealPos) ||
                !IsFinite(snap.Rot) ||
                !IsFinite(snap.LinearVel) ||
                !IsFinite(snap.AngularVel) ||
                !IsFinite(snap.RudderInput) ||
                !IsFinite(snap.Anchor.CurrentLength) ||
                (snap.Anchor.HasPose && (!IsFinite(snap.Anchor.Pos) || !IsFinite(snap.Anchor.Rot) ||
                    (snap.Anchor.Frame != CoordFrame.World && snap.Anchor.Frame != CoordFrame.Boat))) ||
                !IsFinite(snap.Damage.HullDamage) ||
                !IsFinite(snap.Damage.WaterLevel) ||
                !IsFinite(snap.Damage.Oakum) ||
                !IsFinite(snap.WaterIntakeChunk) || !IsFinite(snap.SunkTime) || !IsFinite(snap.SinkRotation) ||
                !AreFloatsFinite(snap.RopeLengths) ||
                !AreMooringsFinite(snap.Moorings) ||
                !Database.TryGetVesselByBoatIndex(snap.BoatIndex, out VesselRecord vr))
                return false;
            if (vr.IsStored || BlocksPaidFinal(vr, snap, producer) || ((Config.AtomicNativeShipyard || snap.Generation != 0) && vr.Generation != snap.Generation) ||
                CurrentLogicMs() < vr.SuppressPoseUpdatesUntilLogicMs || !CanUseFinalVesselPose(vr, producer, snap))
                return false;

            snap.Damage.Oakum = CaulkOakumObservation(vr, producer, snap.Tick, snap.Damage.Oakum);
            if (commit)
            {
                ApplyVesselPoseSample(vr, producer, snap.Tick, VesselPoseSource.Final,
                    snap.RealPos, snap.Rot, snap.LinearVel, snap.AngularVel);
                if ((!vr.HasCustomRig && vr.PartLayout.Length == 0) || snap.Generation == vr.Generation)
                    vr.RopeLengths = (float[])(snap.RopeLengths ?? Array.Empty<float>()).Clone();
                vr.RudderInput = snap.RudderInput;
                vr.WheelLocked = snap.WheelLocked;
                vr.AnchorSet = snap.Anchor.Set;
                vr.AnchorHeld = snap.Anchor.Held;
                vr.AnchorLength = snap.Anchor.CurrentLength;
                vr.HullDamage = snap.Damage.HullDamage;
                vr.WaterLevel = snap.Damage.WaterLevel;
                ObserveIncident(vr);
                vr.Oakum = snap.Damage.Oakum;
                vr.Moorings.Clear();
                vr.Moorings.AddRange(FilterUnavailableMoorings(snap.Moorings));
                if (vr.NeedsInitialDockMooring &&
                    (vr.Moorings.Count > 0 ||
                     snap.Anchor.Set ||
                     snap.LinearVel.sqrMagnitude > 1.0f))
                {
                    vr.NeedsInitialDockMooring = false;
                }
            }

            if (incoming == null || incoming.Length == 0 ||
                !Clusterer.CurrentBubbles.TryGetValue(vr.AssignedBubbleId, out ActiveBubble bubble) ||
                !bubble.SimulatedBoatIndices.Contains(vr.BoatIndex))
                return true;

            var accepted = new List<DeckItemPoseDto>(incoming.Length);
            foreach (DeckItemPoseDto live in incoming)
            {
                if (live == null || !IsFinite(live.LocalPos) || !IsFinite(live.LocalRot) ||
                    !IsFinite(live.LinearVel) || !IsFinite(live.AngularVel) ||
                    BlocksNativeLampPlacement(live.ItemId) ||
                    !Database.Items.TryGetValue(live.ItemId, out ItemRecord ir) ||
                    !HandoverCoordinator.IsLooseDeckItem(ir, vr) || ir.PrefabIndex != live.PrefabIndex ||
                    live.ItemRevision < ir.ItemRevision || !IsItemInBubbleScope(ir, bubble))
                    continue;

                if (commit)
                {
                    uint previousItemRevision = ir.ItemRevision;
                    CommitFormerLeaderFinalPose(ir, vr, live, snap, producer);
                    ObserveGroundScrollPlacement(ir, previousItemRevision, bubble);
                }
                else
                {
                    ObserveFormerLeaderFinalOffer(ir, snap, producer);
                    accepted.Add(live);
                }
            }
            if (!commit) snap.LiveItems = accepted.ToArray();
            return true;
        }

        private void AbortVesselJoin(WorldClientSession session)
        {
            Guid cancelled = session.PendingTeleportVesselId;
            FinishAdminVesselJoin(session, false);
            session.PendingTeleportVesselId = Guid.Empty;
            session.PendingTeleportGeneration = 0;
            session.PendingTeleportGuardUntilMs = 0L;
            session.PendingTeleportTargetBoatIndex = 0;
            session.HasMirrorPose = false; // wait for a fresh monotonic observation at the restored position
            session.AboardBoatIndex = 0;
            session.Routing.RealPos = session.PendingTeleportSourcePos;
            if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord source) &&
                source.SupportKind == SupportAnchorKind.Vessel &&
                TryFindPlayerSupportVessel(source, out VesselRecord vessel) &&
                TryResolveAboardPlayerWorldPose(null, source, vessel, out Vector3 restoredPos, out _, out _))
            {
                session.AboardBoatIndex = vessel.BoatIndex;
                session.Routing.RealPos = restoredPos;
            }
            Clusterer.ResetPlayerBubbleAffinity(session.NetId);
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindVesselJoinCancelled,
                    VesselId = cancelled, PoseEpoch = session.AdvancePlayerPoseEpoch(),
                });
        }

        internal enum PoseResult { Rejected, Stale, WrongEpoch, RoutingOnly, Accepted, Projected }

        private PoseResult UpdatePlayerPoseFromState(WorldClientSession session, PlayerStateMsg state)
        {
            if (session.AdminDirectTeleportPending) return PoseResult.Rejected;
            if (session.AdminBodyFlight != null || AdminBodyFlightWire.Projected(state)) return BodyProjection(session,state);
            // The grant is reliable but poses can cross it in either direction.
            // Native rescue already checked its own sequence before dispatch.
            if (state.PoseEpoch != session.PlayerPoseEpoch) return PoseResult.WrongEpoch;
            // A lost arrival ACK can settle only on the exact committed support frame.
            if(session.AdminPlayerMoveLanding)
            {
                if(session.AdminPlayerMoveLandingBoat==0)
                {
                    if(state.Frame!=CoordFrame.World||(state.Pos-session.AdminPlayerMoveLandingPos).sqrMagnitude>4f)return PoseResult.Rejected;
                }
                else if(state.Frame!=CoordFrame.Boat||state.BoatIndex!=session.AdminPlayerMoveLandingBoat||
                    !Database.TryGetVesselByBoatIndex(state.BoatIndex,out var landed)||landed.Generation!=session.AdminPlayerMoveLandingGeneration||
                    (state.Pos-session.AdminPlayerMoveLandingPos).sqrMagnitude>.25f)return PoseResult.Rejected;
                if(!IsFinite(state.Pos))return PoseResult.Rejected;
            }
            if (session.NativeRescue == null && session.HasPlayerPoseSequence &&
                unchecked((int)(state.PoseSequence - session.LastPlayerPoseSequence)) <= 0)
                return PoseResult.Stale;
            if (state.Frame != CoordFrame.World && state.Frame != CoordFrame.Boat)
                return PoseResult.Rejected;

            bool allowBoatAttach = false;
            VesselRecord vr = null;
            if (state.Frame == CoordFrame.Boat && Database.TryGetVesselByBoatIndex(state.BoatIndex, out vr))
            {
                bool sameBubble = Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble b) &&
                                  b.SimulatedBoatIndices.Contains(state.BoatIndex);
                allowBoatAttach = sameBubble || (vr.RealPos - session.Routing.RealPos).sqrMagnitude <= 250f * 250f;
            }

            Vector3 realPos;
            if (allowBoatAttach && vr != null)
            {
                if (!TryResolveVesselHullLocalToWorldPos(vr, state.Pos, out realPos))
                    return PoseResult.Rejected;
            }
            else if (state.Frame == CoordFrame.Boat)
                return PoseResult.Rejected;
            else
                realPos = state.Pos;

            if (!IsReasonablePos(realPos))
                return PoseResult.Rejected;
            // The native ACK already proved the exact anchor. A short fence
            // filters unexpected early staging but never wedges a legitimate
            // new-epoch pose if the first unreliable snapshots were lost.
            if(session.AwaitingAdminDirectLanding&&CurrentLogicMs()<session.AdminDirectLandingUntil&&
                (realPos-session.AdminDirectLandingAnchor).sqrMagnitude>36f)return PoseResult.Rejected;
            // Scene streaming can outlast the ordinary teleport guard.
            if (session.AwaitingPanelLanding)
            {
                // The first shore snapshots are unreliable. After the guard, a validated
                // nearby boat pose also proves arrival if the player already boarded.
                if ((state.Frame != CoordFrame.World && session.PendingTeleportGuardUntilMs > 0 &&
                     CurrentLogicMs() <= session.PendingTeleportGuardUntilMs) ||
                    (realPos - session.PendingTeleportTargetPos).sqrMagnitude > 400f * 400f)
                    return PoseResult.Rejected;
                session.AwaitingPanelLanding = false;
            }
            if (session.PendingTeleportVesselId != Guid.Empty)
            {
                if (CurrentLogicMs() > session.PendingTeleportGuardUntilMs)
                {
                    AbortVesselJoin(session);
                    return PoseResult.Rejected;
                }
                // During a crew join neither stale source frames nor world-space staging
                // positions are valid support. Only the exact target commits the WAL.
                if (!allowBoatAttach || vr == null || vr.BoatIndex != session.PendingTeleportTargetBoatIndex ||
                    vr.VesselId != session.PendingTeleportVesselId)
                    return PoseResult.Rejected;
                if (vr.IsStored || vr.Generation != session.PendingTeleportGeneration || !Database.Players.TryGetValue(session.PlayerId, out var actor) ||
                    (session.PendingAdminVesselJoin != null
                        ? !AdminVesselJoinCurrent(session, vr)
                        : !Config.IsSingleCrewMode && (vr.OwnerCrewId != actor.CrewId || !vr.AllowsControls(actor.PlayerId))) ||
                    !Economy.SetPlayerVesselSupport(session.PlayerId, vr, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                {
                    AbortVesselJoin(session);
                    SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable, "Vessel join cancelled: vessel no longer available.");
                    return PoseResult.Rejected;
                }
                FinishAdminVesselJoin(session, true);
                session.PendingTeleportVesselId = Guid.Empty;
                session.PendingTeleportGeneration = 0;
                session.PendingTeleportGuardUntilMs = 0L;
                session.PendingTeleportTargetBoatIndex = 0;
                // This earlier branch proved the exact server-approved crew transfer.
                if (session.NativeRescue != null)
                {
                    session.NativeRescue.HasPose = false;
                    session.Routing.RealPos = realPos;
                }
            }
            if (session.PendingTeleportGuardUntilMs > 0L)
            {
                if (CurrentLogicMs() <= session.PendingTeleportGuardUntilMs)
                {
                    if (session.PendingTeleportTargetBoatIndex != 0)
                    {
                        if (!allowBoatAttach || vr == null ||
                            vr.BoatIndex != session.PendingTeleportTargetBoatIndex ||
                            (realPos - session.PendingTeleportTargetPos).sqrMagnitude > 400f * 400f)
                            return PoseResult.Rejected;
                        // Client acknowledged the new PlayerPoseEpoch and is reporting valid boat-local
                        // poses on the relocated vessel: clear the guard immediately.
                        session.PendingTeleportGuardUntilMs = 0L;
                        session.PendingTeleportTargetBoatIndex = 0;
                    }
                    else
                    {
                        if (state.Frame != CoordFrame.World ||
                            (realPos - session.PendingTeleportTargetPos).sqrMagnitude > 400f * 400f)
                            return PoseResult.Rejected;
                        // During shore recovery the server-supplied anchor wins over staging frames.
                        session.Routing.RealPos = realPos;
                        session.HasPlayerPoseSequence = true;
                        session.LastPlayerPoseSequence = state.PoseSequence;
                        return PoseResult.RoutingOnly;
                    }
                }
                else
                {
                    session.PendingTeleportGuardUntilMs = 0L;
                    session.PendingTeleportTargetBoatIndex = 0;
                }
            }
            if (session.NativeRescue != null && !TryObserveNativeRescuePose(session, state, realPos, CurrentLogicMs())) return PoseResult.Rejected;
            session.AdminPlayerMoveLanding=false;
            if (allowBoatAttach && vr != null)
            {
                session.AboardBoatIndex = state.BoatIndex;
                ObserveNativeLampActorPose(session, vr, state.Pos, state.Tick);
                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.SupportKind = SupportAnchorKind.Vessel;
                    pr.SupportVesselId = vr.VesselId;
                    pr.SupportBoatIndex = vr.BoatIndex;
                    pr.SupportPos = state.Pos;
                    pr.SupportRot = NormalizePlayerSupportRot(state.Rot);
                }
            }
            else
            {
                session.AboardBoatIndex = 0;
                ObserveNativeLampActorPose(session, null, Vector3.zero, state.Tick);
                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.SupportKind = SupportAnchorKind.Shore;
                    pr.SupportVesselId = Guid.Empty;
                    pr.SupportBoatIndex = 0;
                    pr.SupportPos = realPos;
                    pr.SupportRot = NormalizePlayerSupportRot(state.Rot);
                }
            }
            session.Routing.RealPos = realPos;
            session.HasPlayerPoseSequence = true;
            session.LastPlayerPoseSequence = state.PoseSequence;
            session.HasMirrorPose = true; session.MirrorPoseTick = state.Tick;
            session.MirrorPoseAt = CurrentLogicMs(); session.MirrorPoseBubble = session.Routing.BubbleId;
            session.MirrorPoseEpoch = session.Routing.BubbleEpoch;
            session.MirrorPoseVessel = allowBoatAttach && vr != null ? vr.VesselId : Guid.Empty;
            session.MirrorPoseGeneration = allowBoatAttach && vr != null ? vr.Generation : 0;
            session.MirrorPose = allowBoatAttach && vr != null ? state.Pos : realPos;
            if(session.AwaitingAdminDirectLanding){session.AwaitingAdminDirectLanding=false;session.AdminDirectLandingAnchor=default;session.AdminDirectLandingUntil=0;}
            if(FreeBodySupportHeld(session))
            {
                session.AdminFreeBodyFlight.Remember(session);
                TryCommitFreeBodySupport(session);
            }
            return PoseResult.Accepted;
        }

        public ClusterStepResult StepClustering(long nowMs, bool forceRun = false)
        {
            var previousItemBubbles = new List<ActiveBubble>(Clusterer.CurrentBubbles.Values);
            var prevLeaders = new Dictionary<ushort, uint>();
            var prevScoped = RequiresScopedAuthorityV1 ? new Dictionary<ushort, ScopedLease>() : null;
            var prevBubblesByNetId = new Dictionary<uint, uint>(_sessionsByNetId.Count);
            var prevBubbleLeaders = new Dictionary<uint, uint>(Clusterer.CurrentBubbles.Count);
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                prevBubbleLeaders[bubble.BubbleId] = bubble.LeaderNetId;
                for (int i = 0; i < bubble.SimulatedBoatIndices.Count; i++)
                {
                    ushort boat = bubble.SimulatedBoatIndices[i];
                    prevLeaders[boat] = bubble.LeaderNetId;
                    if (prevScoped != null && _scopedLeases.TryGetValue(boat, out var lease) &&
                        Database.TryGetVesselByBoatIndex(boat, out var priorVessel) &&
                        ScopedLeaseStillOwns(priorVessel, bubble))
                        prevScoped[boat] = lease;
                }
            }
            foreach (var kv in _sessionsByNetId)
                prevBubblesByNetId[kv.Key] = kv.Value.Routing.BubbleId;

            PruneOrphanedRefitLeases();
            var playerInputs = new List<ClusterPlayerInput>();
            foreach (var s in _sessionsByNetId.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                Guid crewId = Database.Players.TryGetValue(s.PlayerId, out PlayerRecord pr) ? pr.CrewId : Guid.Empty;
                if (s.PendingTeleportVesselId != Guid.Empty &&
                    (nowMs > s.PendingTeleportGuardUntilMs ||
                     !Database.Vessels.TryGetValue(s.PendingTeleportVesselId, out var destination) ||
                     destination.IsStored || destination.BoatIndex != s.PendingTeleportTargetBoatIndex ||
                     destination.Generation != s.PendingTeleportGeneration ||
                     (s.PendingAdminVesselJoin != null && !AdminVesselJoinCurrent(s, destination))))
                    AbortVesselJoin(s);
                s.LeaderLink.ReadTransport(nowMs, s.PingMs, out float p95, out s.JitterMs, out s.LossRate);
                ActiveBubble active = null;
                ushort previewBoat = 0;
                bool hasActiveBubble = s.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out active);
                bool inShipyardPreview = HasActiveShipyardPreview(s, hasActiveBubble ? active : null, nowMs, out previewBoat);
                bool expectsCheckpoint = false;
                bool suspendedByShipyard = false;
                if (hasActiveBubble && active.LeaderNetId == s.NetId && active.SimulatedBoatIndices.Count > 0)
                {
                    for (int bi = 0; bi < active.SimulatedBoatIndices.Count; bi++)
                    {
                        ushort boatIdx = active.SimulatedBoatIndices[bi];
                        if (inShipyardPreview && boatIdx == previewBoat)
                        {
                            suspendedByShipyard = true;
                            continue;
                        }
                        if (Handovers.HasActiveHandover(boatIdx)) continue;
                        // Nobody may publish a boat without its lease, so its silence says nothing about the leader.
                        if (RequiresScopedAuthorityV1 && (!Database.TryGetVesselByBoatIndex(boatIdx, out var leased) ||
                            !ScopedLeaseStillOwns(leased, active))) continue;
                        expectsCheckpoint = true;
                        break;
                    }
                    if (!expectsCheckpoint && suspendedByShipyard)
                        s.LeaderLink.NoteCheckpointSuspended(active.BubbleId, active.BubbleEpoch, nowMs);
                }
                s.DegradedHost = s.LeaderLink.IsDegraded(nowMs, IsPaused, expectsCheckpoint || suspendedByShipyard,
                    s.Routing.BubbleId, s.Routing.BubbleEpoch);
                playerInputs.Add(new ClusterPlayerInput
                {
                    NetId = s.NetId,
                    PlayerId = s.PlayerId,
                    CrewId = crewId,
                    RealPos = s.AdminDeckTravelBoatIndex!=0?s.AdminDeckTravelRoutePos:s.Routing.RealPos,
                    RealVel = default(Vector3),
                    AboardBoatIndex = s.AdminDeckTravelBoatIndex!=0?s.AdminDeckTravelBoatIndex:
                        s.PendingTeleportVesselId != Guid.Empty ? s.PendingTeleportTargetBoatIndex : s.AboardBoatIndex,
                    RttP95Ms = p95,
                    JitterMs = s.JitterMs,
                    LossRate = s.LossRate,
                    IsLoadingOrTeleporting = s.Stage != PeerJoinStage.Playing || s.IsRelocating,
                    VolunteerYield = s.AdminBodyYieldUntil > ClockMs,
                    CanReceiveBodyHandover = s.AdminBodyFlightReceiver && s.Stage==PeerJoinStage.Playing && !s.ScopedResnapshotSent,
                    CannotLead = CannotLeadBubble(s, nowMs),
                    CanSimulateShipyardRig = ShipyardRigContinuity.HasAdapter(s),
                    DegradedHost = s.DegradedHost,
                    SettlingAfterJoin = s.Stage == PeerJoinStage.Playing && s.JoinedPlayingAtMs != 0 && (nowMs - s.JoinedPlayingAtMs) < 5000L,
                    InShipyardPreview = inShipyardPreview,
                });
            }

            var vesselInputs = new List<ClusterVesselInput>();
            foreach (var v in Database.Vessels.Values)
            {
                if (v == null || v.IsStored) continue;
                vesselInputs.Add(new ClusterVesselInput
                {
                    VesselId = v.VesselId,
                    BoatIndex = v.BoatIndex,
                    OwnerCrewId = v.OwnerCrewId,
                    HasShipyardRig = ShipyardRigContinuity.HasStoredRig(v),
                    RealPos = v.RealPos,
                    RealVel = v.LinearVel,
                });
            }

            var hardEdges = new List<HardDependencyEdge>(_manualHardEdges);
            Handovers.CollectHardDependencyEdges(hardEdges);
            ModRouter?.CollectActiveHardEdges(nowMs, hardEdges);
            foreach (var v in Database.Vessels.Values)
            {
                if (v == null || v.IsStored) continue;
                for (int m = 0; m < v.Moorings.Count; m++)
                {
                    var mooring = v.Moorings[m];
                    if (mooring.IsActive && mooring.IsVesselTarget && mooring.TargetBoatIndex != 0)
                    {
                        hardEdges.Add(new HardDependencyEdge
                        {
                            Kind = HardDependencyKind.TowOrMooring,
                            BoatIndexA = v.BoatIndex,
                            BoatIndexB = mooring.TargetBoatIndex,
                        });
                    }
                }
            }

            ClusterStepResult step = Clusterer.Step(nowMs, playerInputs, vesselInputs, hardEdges);
            if(step.CancelledVoluntaryYields!=null)foreach(uint n in step.CancelledVoluntaryYields)
                if(_sessionsByNetId.TryGetValue(n,out var retained))retained.AdminBodyYieldUntil=0;
            CaptureFormerLeaderCuts(previousItemBubbles, step, nowMs);
            PruneNpcPoseCaches();

            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double currentGameHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            var wokenVesselInfoByBoat = new Dictionary<ushort, double[]>();

            // Apply updated Parked vs Prewarming vs Simulated vessel states through one
            // transition helper so lease revocation, handover cancel, and parked-time
            // accounting stay identical across every Simulated -> non-Simulated path.
            void TransitionVesselToUnsimulated(ushort boatIndex, VesselSimState targetState)
            {
                if (RequiresScopedAuthorityV1) ForgetScopedLease(boatIndex);
                Handovers.CancelBoat(boatIndex);
                NoteBoatLeader(boatIndex, "", 0u, 0u, targetState.ToString());
                if (!Database.TryGetVesselByBoatIndex(boatIndex, out VesselRecord vr) || vr == null) return;
                if (vr.SimState == VesselSimState.Simulated && targetState == VesselSimState.Parked)
                    ObserveIncident(vr, parked: true);
                vr.AssignedBubbleId = 0;
                if (vr.SimState != targetState)
                {
                    vr.SimState = targetState;
                    if (vr.ParkedAtUtcMs == 0L && (ModApi == null || !ModApi.HasParkedVessel(vr.VesselId)))
                    {
                        vr.ParkedAtUtcMs = wallNowMs;
                        ModApi?.RecordVesselParked(vr.VesselId, currentGameHours);
                    }
                }
            }

            for (int i = 0; i < step.ParkedBoatIndices.Count; i++)
                TransitionVesselToUnsimulated(step.ParkedBoatIndices[i], VesselSimState.Parked);

            var prewarmingBoats = new HashSet<ushort>();
            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                for (int p = 0; p < step.Bubbles[b].PrewarmBoatIndices.Count; p++)
                    prewarmingBoats.Add(step.Bubbles[b].PrewarmBoatIndices[p]);
            }
            foreach (ushort pBoat in prewarmingBoats)
                if (!step.BoatToBubbleId.ContainsKey(pBoat))
                    TransitionVesselToUnsimulated(pBoat, VesselSimState.Prewarming);

            var coldWakeManifestsByBubbleId = new Dictionary<uint, List<VesselManifestDto>>();
            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                ActiveBubble bubble = step.Bubbles[b];
                List<VesselManifestDto> coldList = null;
                for (int v = 0; v < bubble.SimulatedBoatIndices.Count; v++)
                {
                    ushort boatIdx = bubble.SimulatedBoatIndices[v];
                    bool wasSimulated = false;
                    if (Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr))
                    {
                        wasSimulated = vr.SimState == VesselSimState.Simulated;
                        if (!wasSimulated && ModApi != null)
                        {
                            ModApi.ClearVesselParked(vr.VesselId, currentGameHours, wallNowMs, out double elapsedGameHours, out double elapsedRealSec);
                            wokenVesselInfoByBoat[boatIdx] = new[] { elapsedGameHours, elapsedRealSec };
                        }
                        else if (!wasSimulated)
                        {
                            vr.ParkedAtUtcMs = 0L;
                        }
                        if (!wasSimulated && !Handovers.HasActiveHandover(boatIdx))
                        {
                            (coldList ?? (coldList = new List<VesselManifestDto>())).Add(BuildVesselManifest(vr));
                        }
                        vr.SimState = VesselSimState.Simulated;
                        vr.AssignedBubbleId = bubble.BubbleId;
                    }

                    prevLeaders.TryGetValue(boatIdx, out uint oldLeader);
                    Handovers.TryGetActive(boatIdx, out var ongoing);
                    ScopedLease? retained = ongoing?.ScopedContinuingSource;
                    WorldClientSession retainedHolder = null;
                    bool stillRetained = retained.HasValue && TryGetScopedFinalSource(retained.Value, vr, out retainedHolder);
                    bool replacingHandover = ongoing != null &&
                        (ongoing.NewLeaderNetId != bubble.LeaderNetId || ongoing.NewBubbleId != bubble.BubbleId ||
                         ongoing.NewEpoch != bubble.BubbleEpoch || retained.HasValue && !stillRetained);
                    bool missingScopedLease = RequiresScopedAuthorityV1 && ongoing == null &&
                        vr != null && !ScopedLeaseStillOwns(vr, bubble);
                    if (bubble.LeaderNetId != 0u &&
                        (missingScopedLease || replacingHandover || oldLeader != 0u && oldLeader != bubble.LeaderNetId))
                    {
                        if (RequiresScopedAuthorityV1)
                        {
                            if (vr == null) continue;
                            ScopedLease? continuingSource = stillRetained ? retained : null;
                            ScopedLease? outgoingSource = continuingSource;
                            uint sourceNetId = stillRetained ? retainedHolder.NetId : 0u;
                            if (!stillRetained && prevScoped.TryGetValue(boatIdx, out var previous) &&
                                TryGetScopedFinalSource(previous, vr, out var previousHolder))
                            {
                                sourceNetId = previousHolder.NetId;
                                outgoingSource = previous;
                                if (sourceNetId == bubble.LeaderNetId) continuingSource = previous;
                            }
                            // A boat with a live simulator still has to be frozen for its last pose.
                            // Otherwise, drop any stale unleased offer and respect the leader's per-boat cooldown.
                            if (sourceNetId == 0u &&
                                _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leaderSess) &&
                                leaderSess.IsScopedBoatBackedOff(vr, nowMs))
                            {
                                if (ongoing != null)
                                {
                                    Handovers.RetireUnprepared(ongoing);
                                    ForgetScopedLease(boatIdx);
                                }
                                continue;
                            }

                            // A receiver who never committed was not the writer. Ask the same live
                            // holder again (while still in this bubble), on a fresh transfer, instead
                            // of restoring an older DB pose. Only lock out DB fallback when the former
                            // holder actually delivered an uncommitted Final; if it never answered Freeze,
                            // keep the normal 1.5 s fallback so the boat cannot deadlock forever.
                            if (sourceNetId == 0u && Handovers.TryGetUncommittedSource(boatIdx, ongoing, out var former) &&
                                TryGetScopedFinalSource(former.Lease, vr, out var formerHolder) &&
                                bubble.MemberNetIds.Contains(formerHolder.NetId) &&
                                (former.Basis == null || MatchesFinalSourceBasis(former.Basis, former.CheckpointTick, vr, out _)))
                            {
                                sourceNetId = formerHolder.NetId;
                                outgoingSource = former.Lease;
                                if (former.HasFinal && sourceNetId == bubble.LeaderNetId) continuingSource = former.Lease;
                            }
                            ForgetScopedLease(boatIdx);
                            // A refit can change generation without changing
                            // topology. Still publish the pending fence first.
                            AddScopedPendingTransition(step, bubble);
                            bool coldWake = !wasSimulated || (ongoing != null && ongoing.IsColdWakeup && sourceNetId == 0u);
                            BeginScopedVesselHandover(vr, bubble, nowMs, sourceNetId, continuingSource, outgoingSource, isColdWakeup: coldWake);
                            if (!coldWake && _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var newLead))
                                newLead.LastSleepTelemetryMs = 0L;
                            continue;
                        }
                        bool legacyColdWake = !wasSimulated || (ongoing != null && ongoing.IsColdWakeup && oldLeader == 0u);
                        VesselHandoverFreezeMsg freeze = Handovers.BeginHandover(
                            boatIdx,
                            vr != null ? vr.VesselId : Guid.Empty,
                            bubble.BubbleId,
                            bubble.BubbleEpoch,
                            replacingHandover ? 0u : oldLeader,
                            bubble.LeaderNetId,
                            nowMs,
                            isColdWakeup: legacyColdWake);
                        if (!legacyColdWake && _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var newLegacyLead))
                            newLegacyLead.LastSleepTelemetryMs = 0L;

                        if (Handovers.TryGetActive(boatIdx, out var current) &&
                            _sessionsByNetId.TryGetValue(current.OldLeaderNetId, out WorldClientSession oldLeaderSess))
                            _transport.SendToPeer(oldLeaderSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, freeze);
                    }
                }
                if (coldList != null && coldList.Count > 0)
                    coldWakeManifestsByBubbleId[bubble.BubbleId] = coldList;

                for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                {
                    uint netId = bubble.MemberNetIds[m];
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess))
                    {
                        if (sess.ShipyardPreviewBoatIndex != 0 &&
                            (sess.ShipyardPreviewBubbleId != bubble.BubbleId ||
                             !bubble.SimulatedBoatIndices.Contains(sess.ShipyardPreviewBoatIndex)))
                            sess.ClearShipyardPreview();
                        sess.Routing.BubbleId = bubble.BubbleId;
                        sess.Routing.BubbleEpoch = bubble.BubbleEpoch;
                        RefreshScopedAtomicIntentRoute(sess);
                        bool leads = bubble.LeaderNetId == netId;
                        if (sess.Routing.IsBubbleLeader && !leads) sess.LostLeaderAtMs = Math.Max(1L, nowMs);
                        if (!sess.Routing.IsBubbleLeader && leads) sess.LastSleepTelemetryMs = 0L;
                        sess.Routing.IsBubbleLeader = leads;
                        Dice.ReassignOwnerBubble(sess.PlayerId, netId, bubble.BubbleId, step.BoatToBubbleId);
                    }
                }
            }

            // Roles and member routes are now coherent across all bubbles.
            // Retire proposals of departing actors, superseded legacy routes and
            // stored/refitted hulls, even when the old simulator never replies.
            RetireInvalidCaulkAdmissions();

            // Send cold-wakeup vessel manifests (moorings, anchor, ropes, wheel, damage) before BubbleAssign.
            var coldBoatIndicesByBubbleId = new Dictionary<uint, HashSet<ushort>>();
            foreach (var kv in coldWakeManifestsByBubbleId)
            {
                if (!Clusterer.CurrentBubbles.TryGetValue(kv.Key, out ActiveBubble b)) continue;
                var sentSet = new HashSet<ushort>();
                for (int i = 0; i < kv.Value.Count; i++)
                    sentSet.Add(kv.Value[i].BoatIndex);
                HashSet<ushort> coldSkipped = null;
                for (int m = 0; m < b.MemberNetIds.Count; m++)
                {
                    if (!_sessionsByNetId.TryGetValue(b.MemberNetIds[m], out WorldClientSession sess)) continue;
                    coldSkipped ??= new HashSet<ushort>();
                    SendPrewarmManifestChunks(
                        sess,
                        sess.Stage == PeerJoinStage.LoadingBootstrap,
                        0u,
                        0,
                        0,
                        kv.Value,
                        null,
                        null,
                        nowMs,
                        skippedBoats: coldSkipped);
                }
                if (coldSkipped != null)
                    foreach (ushort skippedIdx in coldSkipped) sentSet.Remove(skippedIdx);
                coldBoatIndicesByBubbleId[kv.Key] = sentSet;
            }

            NoteLeaders(step.Transitions);

            // Pass 1: Emit BubbleAssign for every changed bubble before any compat/sidecar/baseline messages.
            var encounterProducerGained = new HashSet<uint>();
            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                ModFeatures producers = ModCompat != null && _sessionsByNetId.TryGetValue(tr.LeaderNetId, out WorldClientSession producer)
                    ? producer.ModFeatures & BubbleAssignMsg.ProducerMask : ModFeatures.None;
                bool sentBubbleColdWake = coldBoatIndicesByBubbleId.TryGetValue(tr.BubbleId, out HashSet<ushort> coldSentSet);
                Clusterer.CurrentBubbles.TryGetValue(tr.BubbleId, out var assignBubble);
                uint[] anchorGrants = Array.ConvertAll(tr.SimulatedBoatIndices ?? Array.Empty<ushort>(),
                    boat => AnchorGrant(assignBubble, boat, RequiresScopedAuthorityV1 && DeckFenceActive(boat)));
                for (int m = 0; m < tr.MemberNetIds.Length; m++)
                {
                    uint netId = tr.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess)) continue;
                    if (NativeLampSocketRuntime && sess.Stage == PeerJoinStage.WaitingCatchUpAck &&
                        sess.ScopedFence is ScopedJoinFence joinFence &&
                        !ScopedFenceRouteUnchanged(sess, joinFence))
                    {
                        // The client may never acknowledge the replaced native cut.
                        // Reopen the subscription rather than waiting for that ACK.
                        RequestScopedResnapshot(sess, "native-lamp-route");
                        continue;
                    }

                    bool joinedBubble = !prevBubblesByNetId.TryGetValue(netId, out uint prevBId) || prevBId != tr.BubbleId;
                    if (joinedBubble && tr.SimulatedBoatIndices != null && tr.SimulatedBoatIndices.Length > 0)
                    {
                        List<VesselManifestDto> missingClones = null;
                        for (int sb = 0; sb < tr.SimulatedBoatIndices.Length; sb++)
                        {
                            ushort boatIdx = tr.SimulatedBoatIndices[sb];
                            if (sentBubbleColdWake && coldSentSet.Contains(boatIdx)) continue;
                            if (Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr) && vr.IsDynamicClone)
                                (missingClones ?? (missingClones = new List<VesselManifestDto>())).Add(BuildVesselManifest(vr));
                        }
                        if (missingClones != null && missingClones.Count > 0)
                        {
                            SendPrewarmManifestChunks(
                                sess,
                                sess.Stage == PeerJoinStage.LoadingBootstrap,
                                0u,
                                0,
                                0,
                                missingClones,
                                null,
                                null,
                                nowMs);
                        }
                    }

                    bool isLeader = tr.LeaderNetId == netId;
                    ushort[] fencedBoats = tr.SimulatedBoatIndices != null && tr.SimulatedBoatIndices.Length > 0
                        ? Array.FindAll(tr.SimulatedBoatIndices, DeckFenceActive)
                        : Array.Empty<ushort>();
                    var assign = new BubbleAssignMsg
                    {
                        BubbleId = tr.BubbleId,
                        BubbleEpoch = tr.BubbleEpoch,
                        LeaderNetId = tr.LeaderNetId,
                        Reason = tr.Reason,
                        AnchorTransfers = anchorGrants,
                        MemberNetIds = tr.MemberNetIds,
                        SimulatedBoatIndices = isLeader ? tr.SimulatedBoatIndices : Array.Empty<ushort>(),
                        SlavedBoatIndices = isLeader ? Array.Empty<ushort>() : tr.SimulatedBoatIndices,
                        ProducerFeatures = sess.SupportsBubbleModProducers ? producers & sess.ModFeatures : (ModFeatures?)null,
                        PendingHandoverBoatIndices = !sess.SupportsDeckHandoverFence ? null :
                            isLeader ? Array.FindAll(tr.SimulatedBoatIndices, Handovers.HasActiveHandover) : Array.Empty<ushort>(),
                        FencedBoatIndices = sess.SupportsDeckHandoverFence ? fencedBoats : null,
                    };

                    bool hasEncounterProducer = (assign.ProducerFeatures.GetValueOrDefault() & ModFeatures.RandomEncounters) != 0;
                    if (hasEncounterProducer && !sess.LastEncounterProducerAvailable)
                        encounterProducerGained.Add(netId);
                    sess.LastEncounterProducerAvailable = hasEncounterProducer;

                    if (sess.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(sess, PeerExt.InteractiveChannel, assign);
                    else
                        _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, assign);

                    if (sess.Stage == PeerJoinStage.Playing && NativeLampSocketRuntime &&
                        NeedsNativeLampBaselineForTransition(sess, tr.BubbleId, tr.BubbleEpoch, CurrentBoatSetRevision(tr.BubbleId)))
                        SendNativeLampBaseline(sess, tr.BubbleId, tr.BubbleEpoch);

                    if (sess.Stage == PeerJoinStage.Playing &&
                        (!prevBubblesByNetId.TryGetValue(netId, out uint prevBubbleId) || prevBubbleId != tr.BubbleId))
                    {
                        ModCompat?.OnPeerMovedBubble(prevBubbleId, tr.BubbleId);
                    }
                }
            }

            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                // Include the members whose bubble ID survived the merge.
                bool changedBubble = Array.Exists(tr.MemberNetIds, netId =>
                    prevBubblesByNetId.TryGetValue(netId, out uint previous) && previous != 0u && previous != tr.BubbleId);
                if (!Clusterer.CurrentBubbles.TryGetValue(tr.BubbleId, out var bubble)) continue;
                // A split can allocate a fresh ID for the secondary group. Its new
                // leader was a follower in the previous bubble, even though no one
                // owned the new ID. Seed playback for its existing peers as well.
                bool ledPreviousGroup = prevBubblesByNetId.TryGetValue(tr.LeaderNetId, out uint fromBubble) &&
                    prevBubbleLeaders.TryGetValue(fromBubble, out uint fromLeader) && fromLeader == tr.LeaderNetId;
                bool newLeader = !ledPreviousGroup ||
                    (prevBubbleLeaders.TryGetValue(tr.BubbleId, out uint priorLeader) && priorLeader != tr.LeaderNetId);
                foreach (uint netId in tr.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess) && sess.Stage == PeerJoinStage.Playing)
                    {
                        if (changedBubble) ReplayBubbleWorldState(sess, nowMs);
                        ReplayGroundScrolls(sess, bubble);
                        // Both role changes start with an empty hand playback buffer. In
                        // particular, a demoted leader can still see the same stationary
                        // holder: the normal cross-bubble replay deliberately skips that pair.
                        bool demoted = netId != tr.LeaderNetId &&
                            prevBubblesByNetId.TryGetValue(netId, out uint oldBubble) &&
                            prevBubbleLeaders.TryGetValue(oldBubble, out uint previousLeader) && previousLeader == netId;
                        if (demoted || newLeader && netId == tr.LeaderNetId)
                            ReplayPublicHands(sess, bubble);
                        else if (changedBubble)
                            ReplayPublicHands(sess, bubble, prevBubblesByNetId);
                    }
                FlushLeaderlessShoreReleases(bubble);
            }

            if (ModCompat != null)
            {
                var leaderByBubbleId = new Dictionary<uint, uint>(Clusterer.CurrentBubbles.Count);
                foreach (var kv in Clusterer.CurrentBubbles)
                    leaderByBubbleId[kv.Key] = kv.Value.LeaderNetId;
                ModCompat.OnActiveBubblesChanged(
                    new HashSet<uint>(Clusterer.CurrentBubbles.Keys),
                    leaderByBubbleId,
                    _transport,
                    BuildActiveModCompatPeers(),
                    prevBubblesByNetId, step.BoatToBubbleId);
            }

            // Pass 2: Emit bubble-scoped compat baselines, avatars, and dice baselines AFTER BubbleAssign and OnActiveBubblesChanged.
            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                for (int m = 0; m < tr.MemberNetIds.Length; m++)
                {
                    uint netId = tr.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess)) continue;
                    bool isLeader = tr.LeaderNetId == netId;

                    if (sess.Stage == PeerJoinStage.Playing &&
                        (!prevBubblesByNetId.TryGetValue(netId, out uint prevBubbleId) || prevBubbleId != tr.BubbleId))
                    {
                        ModCompat?.SendBubbleScopedSidecars(_transport, sess.SessionId, sess.ModFeatures, tr.BubbleId);
                        SendCargoAgeBaseline(sess);
                    }
                    else if (sess.Stage == PeerJoinStage.Playing && encounterProducerGained.Contains(netId))
                    {
                        // Same bubble: the previous assignment had no RE producer and the local
                        // visuals were cleared. Re-seed only this stream, not cargo or other sidecars.
                        ModCompat?.SendEncounterBaseline(_transport, sess.SessionId, tr.BubbleId);
                    }

                    if (ModApi != null && tr.SimulatedBoatIndices != null && tr.SimulatedBoatIndices.Length > 0)
                    {
                        if (sess.Stage == PeerJoinStage.LoadingBootstrap ||
                            (sess.Stage == PeerJoinStage.WaitingCatchUpAck && !sess.InitialModBaselinesSent))
                        {
                            if (isLeader)
                            {
                                double maxH = 0.0;
                                double maxR = 0.0;
                                for (int sbIdx = 0; sbIdx < tr.SimulatedBoatIndices.Length; sbIdx++)
                                {
                                    if (wokenVesselInfoByBoat.TryGetValue(tr.SimulatedBoatIndices[sbIdx], out double[] elapsedPair))
                                    {
                                        if (elapsedPair[0] > maxH) maxH = elapsedPair[0];
                                        if (elapsedPair[1] > maxR) maxR = elapsedPair[1];
                                    }
                                }
                                if (maxH > 0.0 || maxR > 0.0)
                                    _pendingJoinWakeElapsedByNetId[netId] = new[] { maxH, maxR };
                            }
                        }
                        else if (sess.Stage == PeerJoinStage.Playing ||
                                 (sess.Stage == PeerJoinStage.WaitingCatchUpAck && sess.InitialModBaselinesSent))
                        {
                            bool joinedNewBubble = !prevBubblesByNetId.TryGetValue(netId, out uint oldB) || oldB != tr.BubbleId;
                            if (isLeader)
                            {
                                for (int sbIdx = 0; sbIdx < tr.SimulatedBoatIndices.Length; sbIdx++)
                                {
                                    ushort boatIdx = tr.SimulatedBoatIndices[sbIdx];
                                    if (Handovers.HasActiveHandover(boatIdx))
                                        continue;
                                    bool woken = wokenVesselInfoByBoat.TryGetValue(boatIdx, out double[] elapsedPair);
                                    bool directFailover = prevLeaders.TryGetValue(boatIdx, out uint oldLdr) && oldLdr != 0u && oldLdr != netId && !_sessionsByNetId.ContainsKey(oldLdr);
                                    if (woken || directFailover || joinedNewBubble)
                                    {
                                        ModBaselineReason bReason = directFailover ? ModBaselineReason.Failover : ModBaselineReason.VesselHandover;
                                        double eHours = woken ? elapsedPair[0] : 0.0;
                                        double eSec = woken ? elapsedPair[1] : 0.0;
                                        SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(bReason, sess.ModApis, new[] { boatIdx }, eHours, eSec), PeerExt.InteractiveChannel);
                                    }
                                }
                            }
                            else if (joinedNewBubble)
                            {
                                SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(ModBaselineReason.ManualResync, sess.ModApis, tr.SimulatedBoatIndices, 0.0, 0.0), PeerExt.InteractiveChannel);
                            }
                        }
                    }

                    for (int k = 0; k < tr.MemberNetIds.Length; k++)
                    {
                        uint otherNetId = tr.MemberNetIds[k];
                        if (otherNetId == 0u || otherNetId == netId) continue;
                        if (_sessionsByNetId.TryGetValue(otherNetId, out WorldClientSession otherSess) &&
                            Database.Players.TryGetValue(otherSess.PlayerId, out PlayerRecord otherPr) &&
                            !string.IsNullOrEmpty(otherPr.Avatar))
                        {
                            var avMsg = new AvatarChangeMsg { NetId = otherNetId, BundleFile = otherPr.Avatar };
                            if (sess.Stage == PeerJoinStage.LoadingBootstrap)
                                EnqueueCatchUp(sess, PeerExt.InteractiveChannel, avMsg);
                            else
                                _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, avMsg);
                        }
                    }
                    if (sess.Stage == PeerJoinStage.Playing)
                    {
                        SendBubbleDiceBaselineToSession(sess, tr.BubbleId);
                        if (!isLeader)
                            SendCachedWaveBaseToFollower(sess, tr, CurrentLogicMs());
                    }
                }
            }
            RefreshPrimaryEconomyAuthority();
            StepModScopes();
            EmitPrewarmNotifications(step);
            FlushPendingRestoredVesselItems();
            PumpEvictedLiveItems();
            PumpNearbyShoreHydration(nowMs);
            if (step.Transitions.Count > 0 && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.BubbleTopologyChangedEvent>())
            {
                var bubbleSnaps = new SailwindCoop.Server.Contracts.BubbleSnapshot[step.Bubbles.Count];
                for (int i = 0; i < step.Bubbles.Count; i++)
                {
                    ActiveBubble ab = step.Bubbles[i];
                    bubbleSnaps[i] = new SailwindCoop.Server.Contracts.BubbleSnapshot
                    {
                        BubbleId = ab.BubbleId,
                        BubbleEpoch = ab.BubbleEpoch,
                        LeaderNetId = ab.LeaderNetId,
                        CentroidX = ab.Centroid.x,
                        CentroidZ = ab.Centroid.z,
                        MemberNetIds = ab.MemberNetIds.ToArray(),
                        SimulatedBoatIndices = ab.SimulatedBoatIndices.ToArray(),
                    };
                }
                Events.Publish(new SailwindCoop.Server.Contracts.BubbleTopologyChangedEvent
                {
                    ActiveBubbleCount = step.Bubbles.Count,
                    Bubbles = bubbleSnaps,
                });
            }
            return step;
        }

        // Match EnvironmentSync's slowest interval and Crest's five-second
        // phase refresh, allowing one missed update on each independent lane.
        private const long WaveCycleMaxAgeMs = 5000, WavePhasesMaxAgeMs = 11000;

        private void EmitPrewarmNotifications(ClusterStepResult step)
        {
            long logicNowMs = CurrentLogicMs();
            if (_bubbleWaveStateByBubbleId.Count > 0)
            {
                var staleIds = new List<uint>();
                foreach (KeyValuePair<uint, BubbleWaveState> kv in _bubbleWaveStateByBubbleId)
                {
                    // Legacy streams are scoped to one producer. Retain the
                    // fresh sample across membership-only changes (including
                    // an approaching vessel); the view is emitted for the new
                    // epoch, while atomic Crest keeps its exact epoch fence.
                    if (!Clusterer.CurrentBubbles.TryGetValue(kv.Key, out ActiveBubble ab) ||
                        ab == null || kv.Value == null || kv.Value.ProducerNetId != ab.LeaderNetId)
                    {
                        staleIds.Add(kv.Key);
                        continue;
                    }
                    var wave = kv.Value;
                    if (wave.HasCycle && !NpcBoatRouting.IsRecentCaptureTick(wave.Cycle.ServerTick,
                        logicNowMs, WaveCycleMaxAgeMs, CrestCaptureMaxLeadMs))
                        wave.HasCycle = false;
                    // Legacy WavePhases has no clock on the wire. Bound its age
                    // by receipt; new EnvState packets cannot keep phases alive.
                    if ((wave.Phases.Length > 0 || wave.RawWaveBasePayload != null) &&
                        logicNowMs - wave.LastPhasesLogicMs > WavePhasesMaxAgeMs)
                    {
                        wave.Phases = Array.Empty<float>();
                        wave.RawWaveBasePayload = null;
                    }
                }
                for (int i = 0; i < staleIds.Count; i++)
                    _bubbleWaveStateByBubbleId.Remove(staleIds[i]);
            }

            if (_prewarmStateByNetId.Count > 0)
            {
                var stalePeers = new List<uint>();
                foreach (uint netId in _prewarmStateByNetId.Keys)
                {
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession s) ||
                        s.Stage != PeerJoinStage.Playing)
                    {
                        stalePeers.Add(netId);
                    }
                }
                for (int i = 0; i < stalePeers.Count; i++)
                    _prewarmStateByNetId.Remove(stalePeers[i]);
            }

            var transitionedBubbles = new HashSet<uint>();
            for (int t = 0; t < step.Transitions.Count; t++)
                transitionedBubbles.Add(step.Transitions[t].BubbleId);

            PruneCrestVisual(logicNowMs);
            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                ActiveBubble bubble = step.Bubbles[b];
                var activePrewarmSet = new HashSet<ushort>(bubble.PrewarmBoatIndices);

                var groupOrder = new List<uint>();
                var vesselsBySrcBubble = new Dictionary<uint, List<VesselRecord>>();
                var activeWaveSourceOrder = new List<uint>();
                for (int i = 0; i < bubble.PrewarmBoatIndices.Count; i++)
                {
                    ushort boatIdx = bubble.PrewarmBoatIndices[i];
                    if (!Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr))
                        continue;

                    uint srcBubbleId = (vr.AssignedBubbleId != 0u &&
                        vr.AssignedBubbleId != bubble.BubbleId &&
                        Clusterer.CurrentBubbles.TryGetValue(vr.AssignedBubbleId, out ActiveBubble srcB) &&
                        srcB.LeaderNetId != 0u)
                        ? vr.AssignedBubbleId
                        : 0u;

                    if (!vesselsBySrcBubble.TryGetValue(srcBubbleId, out List<VesselRecord> list))
                    {
                        list = new List<VesselRecord>();
                        vesselsBySrcBubble[srcBubbleId] = list;
                        groupOrder.Add(srcBubbleId);
                        if (srcBubbleId != 0u)
                            activeWaveSourceOrder.Add(srcBubbleId);
                    }
                    list.Add(vr);
                }

                bool bubbleHadTransition = transitionedBubbles.Contains(bubble.BubbleId);

                for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                {
                    uint memberNetId = bubble.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(memberNetId, out WorldClientSession sess) ||
                        sess.Stage != PeerJoinStage.Playing)
                        continue;

                    if (!_prewarmStateByNetId.TryGetValue(memberNetId, out PeerPrewarmState state))
                    {
                        state = new PeerPrewarmState();
                        _prewarmStateByNetId[memberNetId] = state;
                    }

                    bool isLeader = bubble.LeaderNetId == memberNetId;
                    bool becameLeader = isLeader && !state.WasLeader;

                    uint currentWaveSrcBubbleId = 0u;
                    uint currentWaveLeaderNetId = 0u, currentWaveEpoch = 0u;
                    if (activeWaveSourceOrder.Count > 0)
                    {
                        currentWaveSrcBubbleId = (state.WaveSourceBubbleId != 0u &&
                            vesselsBySrcBubble.ContainsKey(state.WaveSourceBubbleId))
                            ? state.WaveSourceBubbleId
                            : activeWaveSourceOrder[0];
                        if (Clusterer.CurrentBubbles.TryGetValue(currentWaveSrcBubbleId, out ActiveBubble waveSrcBubble))
                        {
                            currentWaveLeaderNetId = waveSrcBubble.LeaderNetId;
                            currentWaveEpoch = waveSrcBubble.BubbleEpoch;
                        }
                    }

                    bool hadActiveWave = state.WaveTargetLeaderNetId != 0u;
                    if (hadActiveWave && currentWaveLeaderNetId == 0u)
                    {
                        _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new BubblePrewarmMsg
                        {
                            TargetLeaderNetId = 0u,
                            LeaderOriginStepsX = 0,
                            LeaderOriginStepsZ = 0,
                            IncomingVessels = Array.Empty<VesselManifestDto>(),
                            Cycle = new WaveCycleDto { ServerTick = logicNowMs, CurrentTime = -1f },
                            PhasesWindAndInertia = Array.Empty<float>(),
                        });
                        state.WaveSourceBubbleId = state.WaveSourceEpoch = 0u;
                        state.WaveTargetLeaderNetId = 0u;
                        state.WaveHasCycle = false;
                        state.WavePhaseCount = 0;
                    }

                    BubbleWaveState currentSrcWave = null;
                    if (currentWaveSrcBubbleId != 0u)
                        _bubbleWaveStateByBubbleId.TryGetValue(currentWaveSrcBubbleId, out currentSrcWave);
                    bool currentWaveHasCycle = currentSrcWave != null &&
                        currentSrcWave.HasCycle &&
                        IsFinite(currentSrcWave.Cycle.CurrentTime) &&
                        currentSrcWave.Cycle.CurrentTime > 0f;
                    var phaseFrame = PrewarmPhaseFrame(currentWaveSrcBubbleId, currentWaveEpoch,
                        currentWaveLeaderNetId, logicNowMs, out int currentWavePhaseCount);
                    if (phaseFrame == null && currentWaveLeaderNetId != 0u && currentSrcWave != null)
                        currentWavePhaseCount = currentSrcWave.Phases.Length;

                    bool reemitActiveWave = currentWaveSrcBubbleId != 0u &&
                        currentWaveLeaderNetId != 0u &&
                        (currentWaveLeaderNetId != state.WaveTargetLeaderNetId ||
                         currentWaveSrcBubbleId != state.WaveSourceBubbleId ||
                         currentWaveEpoch != state.WaveSourceEpoch ||
                         currentWaveHasCycle != state.WaveHasCycle ||
                         currentWavePhaseCount != state.WavePhaseCount ||
                         (isLeader && (becameLeader || bubbleHadTransition)));

                    HashSet<ushort> skippedPrewarmBoats = null;
                    for (int g = 0; g < groupOrder.Count; g++)
                    {
                        uint srcBubbleId = groupOrder[g];
                        List<VesselRecord> groupVessels = vesselsBySrcBubble[srcBubbleId];
                        bool reemitGroup = srcBubbleId != 0u && srcBubbleId == currentWaveSrcBubbleId && reemitActiveWave;

                        var manifests = new List<VesselManifestDto>(groupVessels.Count);
                        List<ushort> newBoats = null;
                        for (int v = 0; v < groupVessels.Count; v++)
                        {
                            VesselRecord vr = groupVessels[v];
                            if (!state.SentBoats.Contains(vr.BoatIndex) &&
                                (!state.OversizedRetryUntilMs.TryGetValue(vr.BoatIndex, out long retryAt) || logicNowMs >= retryAt))
                            {
                                manifests.Add(BuildVesselManifest(vr));
                                if (ModApi != null)
                                    (newBoats ?? (newBoats = new List<ushort>(groupVessels.Count))).Add(vr.BoatIndex);
                            }
                        }
                        bool waveOnlyReemit = manifests.Count == 0 && reemitGroup;
                        if (waveOnlyReemit)
                        {
                            for (int v = 0; v < groupVessels.Count; v++)
                                if (state.SentBoats.Contains(groupVessels[v].BoatIndex))
                                    manifests.Add(BuildVesselManifest(groupVessels[v]));
                        }
                        if (manifests.Count == 0)
                            continue;

                        uint targetLeaderNetId = 0u;
                        int originStepsX = 0;
                        int originStepsZ = 0;
                        BubbleWaveState srcWaveState = null;
                        float[] phasesDto = Array.Empty<float>();

                        // Every nearby group can preload boats, but only the
                        // selected source can change this receiver's wave target.
                        // A nonempty manifest with no target is not a wave clear.
                        if (srcBubbleId != 0u && srcBubbleId == currentWaveSrcBubbleId &&
                            Clusterer.CurrentBubbles.TryGetValue(srcBubbleId, out ActiveBubble srcBubble))
                        {
                            targetLeaderNetId = srcBubble.LeaderNetId;
                            srcWaveState = currentSrcWave;
                            if (phaseFrame != null)
                            {
                                // Crest folds every origin shift into its phases. Both must come
                                // from the same capture, even during a shift between legacy sends.
                                originStepsX = (int)Math.Round(phaseFrame.OriginX / 512.0);
                                originStepsZ = (int)Math.Round(phaseFrame.OriginZ / 512.0);
                                phasesDto = new float[currentWavePhaseCount];
                                int offset = 0;
                                foreach (var set in phaseFrame.Sets)
                                {
                                    Array.Copy(set.Phases, 0, phasesDto, offset, set.Phases.Length);
                                    offset += set.Phases.Length;
                                }
                            }
                            else
                            {
                                // Legacy WavePhases carries no origin. Estimate it only on this path.
                                if (srcWaveState != null && srcWaveState.Phases.Length > 0)
                                    phasesDto = (float[])srcWaveState.Phases.Clone();
                                if (_sessionsByNetId.TryGetValue(srcBubble.LeaderNetId, out WorldClientSession leaderSess) &&
                                    Database.Players.TryGetValue(leaderSess.PlayerId, out PlayerRecord leaderPr))
                                {
                                    Vector3 leaderPos = (leaderPr.SupportKind == SupportAnchorKind.Vessel &&
                                        Database.Vessels.TryGetValue(leaderPr.SupportVesselId, out VesselRecord lv))
                                        ? lv.RealPos
                                        : leaderPr.SupportPos;
                                    if (IsFinite(leaderPos))
                                    {
                                        originStepsX = -(int)Math.Round(leaderPos.x / 512.0);
                                        originStepsZ = -(int)Math.Round(leaderPos.z / 512.0);
                                    }
                                }
                            }
                        }

                        bool hasValidWaveCycle = srcWaveState != null &&
                            srcWaveState.HasCycle &&
                            IsFinite(srcWaveState.Cycle.CurrentTime) &&
                            srcWaveState.Cycle.CurrentTime > 0f;

                        WaveCycleDto cycleDto = hasValidWaveCycle
                            ? new WaveCycleDto
                            {
                                ServerTick = srcWaveState.Cycle.ServerTick,
                                CurrentTime = srcWaveState.Cycle.CurrentTime,
                                DistanceToLand = srcWaveState.Cycle.DistanceToLand,
                                WindWeight = srcWaveState.Cycle.WindWeight,
                                WindDir = srcWaveState.Cycle.WindDir,
                            }
                            : new WaveCycleDto
                            {
                                ServerTick = logicNowMs,
                                CurrentTime = -1f,
                            };

                        skippedPrewarmBoats ??= new HashSet<ushort>();
                        int skippedBefore = skippedPrewarmBoats.Count;
                        SendPrewarmManifestChunks(
                            sess,
                            enqueueIfLoading: false,
                            targetLeaderNetId,
                            originStepsX,
                            originStepsZ,
                            manifests,
                            cycleDto,
                            phasesDto,
                            logicNowMs,
                            includeMissionOwnership: !waveOnlyReemit,
                            skippedBoats: skippedPrewarmBoats);
                        int skippedInGroup = skippedPrewarmBoats.Count - skippedBefore;
                        bool sentAnyInGroup = skippedInGroup < manifests.Count;

                        if (sentAnyInGroup && srcBubbleId != 0u && srcBubbleId == currentWaveSrcBubbleId && targetLeaderNetId != 0u)
                        {
                            state.WaveSourceBubbleId = srcBubbleId;
                            state.WaveSourceEpoch = currentWaveEpoch;
                            state.WaveTargetLeaderNetId = targetLeaderNetId;
                            state.WaveHasCycle = hasValidWaveCycle;
                            state.WavePhaseCount = phasesDto.Length;
                        }
                        if (ModApi != null && newBoats != null && newBoats.Count > 0)
                        {
                            if (skippedPrewarmBoats != null && skippedPrewarmBoats.Count > 0)
                                newBoats.RemoveAll(b => skippedPrewarmBoats.Contains(b));
                            if (newBoats.Count > 0)
                                SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(ModBaselineReason.BubblePrewarm, sess.ModApis, newBoats.ToArray(), 0.0, 0.0), PeerExt.InteractiveChannel);
                        }
                    }

                    SendCrestVisualIfCompatible(sess, bubble, currentWaveSrcBubbleId, logicNowMs, state,
                        forceReemit: bubbleHadTransition || becameLeader);

                    if (state.OversizedRetryUntilMs.Count > 0)
                    {
                        var staleRetry = new List<ushort>();
                        foreach (var kvp in state.OversizedRetryUntilMs)
                            if (!activePrewarmSet.Contains(kvp.Key) ||
                                (logicNowMs >= kvp.Value && (skippedPrewarmBoats == null || !skippedPrewarmBoats.Contains(kvp.Key))))
                                staleRetry.Add(kvp.Key);
                        for (int i = 0; i < staleRetry.Count; i++) state.OversizedRetryUntilMs.Remove(staleRetry[i]);
                    }
                    if (skippedPrewarmBoats != null)
                        foreach (ushort skippedIdx in skippedPrewarmBoats)
                            state.OversizedRetryUntilMs[skippedIdx] = logicNowMs + 15000L;

                    state.SentBoats.Clear();
                    foreach (ushort boatIdx in activePrewarmSet)
                        if (!state.OversizedRetryUntilMs.ContainsKey(boatIdx))
                            state.SentBoats.Add(boatIdx);
                    state.WasLeader = isLeader;
                }
            }
        }

        private CrestPrewarmVisualMsg PrewarmPhaseFrame(uint bubble, uint epoch, uint leader,
            long nowMs, out int phaseCount)
        {
            phaseCount = 0;
            if (leader == 0u || !_crestVisualSamples.TryGetValue(bubble, out var sample) ||
                sample?.Frame == null || !FreshCrestSample(sample, nowMs)) return null;
            var frame = sample.Frame;
            if (frame.SourceBubble != bubble || frame.SourceEpoch != epoch || frame.SourceLeader != leader ||
                !IsFinite(frame.OriginX) || !IsFinite(frame.OriginZ)) return null;
            // The visual decoder validated all three sets. A partial set must
            // never be truncated into a plausible legacy layout.
            int total = 0;
            foreach (var set in frame.Sets) total += set.Phases.Length;
            if (total > BubblePrewarmMsg.MaxPhases) return null;
            phaseCount = total;
            return frame;
        }

        private BubbleWaveState GetOrCreateLeaderWaveState(ActiveBubble source)
        {
            // A new sample must never mix with fields from a previously
            // cached leader, even before the next prewarm cache sweep.
            if (!_bubbleWaveStateByBubbleId.TryGetValue(source.BubbleId, out BubbleWaveState state) ||
                state == null || state.ProducerNetId != source.LeaderNetId)
            {
                state = new BubbleWaveState { ProducerNetId = source.LeaderNetId };
                _bubbleWaveStateByBubbleId[source.BubbleId] = state;
            }
            return state;
        }

        private void SendCachedWaveBaseToFollower(WorldClientSession sess, BubbleTransition tr, long logicNowMs)
        {
            if (sess == null || tr == null) return;
            SendCachedWaveBaseToFollower(sess, tr.BubbleId, tr.BubbleEpoch, tr.LeaderNetId, logicNowMs);
        }

        private void SendCachedWaveBaseToFollower(WorldClientSession sess, long logicNowMs)
        {
            if (sess == null || sess.Routing.IsBubbleLeader || sess.Routing.BubbleId == 0u ||
                !Clusterer.CurrentBubbles.TryGetValue(sess.Routing.BubbleId, out ActiveBubble bubble))
                return;
            SendCachedWaveBaseToFollower(sess, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId, logicNowMs);
        }

        private void SendCachedWaveBaseToFollower(WorldClientSession sess, uint bubbleId, uint epoch, uint leaderNetId, long logicNowMs)
        {
            if (sess == null || bubbleId == 0u || epoch == 0u || leaderNetId == 0u || leaderNetId == sess.NetId ||
                !_bubbleWaveStateByBubbleId.TryGetValue(bubbleId, out BubbleWaveState wave) ||
                wave == null || wave.RawWaveBasePayload == null ||
                wave.ProducerNetId != leaderNetId || wave.LastBaseEpoch != epoch ||
                logicNowMs - wave.LastPhasesLogicMs > WavePhasesMaxAgeMs ||
                !NpcBoatRouting.IsRecentCaptureTick(wave.LastBaseServerTick, logicNowMs, WavePhasesMaxAgeMs, CrestCaptureMaxLeadMs))
                return;

            var envelope = new RelayStampedEnvelopeMsg
            {
                BubbleId = bubbleId,
                BubbleEpoch = epoch,
                TrueSenderNetId = leaderNetId,
                InnerMsgType = MsgType.WavePhases,
                InnerPayload = wave.RawWaveBasePayload,
            };
            _transport.SendToPeer(sess.SessionId, PeerExt.ChannelFor(MsgType.WavePhases), DeliveryMethod.ReliableOrdered, envelope);
        }

        // Environment snapshots can arrive out of order. Make admission the same
        // decision for the live relay, wind telemetry and a future prewarm view.
        private bool TryCacheLeaderWaveState(ActiveBubble bubble, MsgType type, ArraySegment<byte> payload)
        {
            if (payload.Array == null || payload.Count <= 0) return false;
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage decoded = Protocol.ReadBody(type, reader);
            if (decoded == null || !reader.EndOfData) return false;
            long now = CurrentLogicMs();
            if (decoded is EnvStateMsg env)
            {
                if (!NpcBoatRouting.IsRecentCaptureTick(env.Tick, now, WaveCycleMaxAgeMs, CrestCaptureMaxLeadMs) ||
                    !ValidWind(env.Wind) || !ValidWind(env.BaseWind) || !IsFinite(env.WindRot) ||
                    !IsFinite(env.MoonPhase) || (env.HasWaves &&
                        (!IsFinite(env.WavesRot) || !IsFinite(env.WavesInertia) || !IsFinite(env.WavesMagnitude))))
                    return false;
                if (env.HasCrest && (!env.CrestInputsFinite() ||
                    env.CrestSourceBubble != bubble.BubbleId || env.CrestSourceEpoch != bubble.BubbleEpoch ||
                    env.CrestSourceLeader != bubble.LeaderNetId || env.CrestBaseId == 0u))
                    return false;

                BubbleWaveState state = GetOrCreateLeaderWaveState(bubble);
                if (state.HasWind && env.Tick <= state.LastEnvironmentTick) return false;
                state.HasWind = true;
                state.LiveWind = env.Wind;
                state.LastEnvironmentTick = env.Tick;
                state.LastWindLogicMs = Math.Min(now, env.Tick);
                state.AdminEnvEpoch = bubble.BubbleEpoch;
                state.AdminEnvLink = _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var producer) ? producer.SessionId : 0;
                state.AdminHasWaves = env.HasWaves;
                state.AdminWavesMagnitude = env.HasWaves ? env.WavesMagnitude : 0;
                state.AdminWavesInertia = env.HasWaves ? env.WavesInertia : 0;
                state.AdminHasCrest = env.HasCrest;
                state.AdminCrestMultiplier = env.HasCrest ? env.CrestCurrentMult : 0;

                // HasCrest=false is a current report that the renderer is absent;
                // never combine the previous cycle with a newly captured wind.
                state.HasCycle = env.HasCrest && env.CrestOceanTime > 0f;
                if (state.HasCycle)
                {
                    state.Cycle.ServerTick = env.Tick;
                    state.Cycle.CurrentTime = env.CrestOceanTime;
                    state.Cycle.DistanceToLand = env.CrestDistanceToLand;
                    state.Cycle.WindWeight = env.CrestWindWavesWeight;
                    state.Cycle.WindDir = env.Wind;
                }
                return true;
            }

            if (!(decoded is WavePhasesMsg wp) || !wp.ValidHeader()) return false;
            if (wp.SourceBubble != bubble.BubbleId || wp.SourceEpoch != bubble.BubbleEpoch ||
                wp.SourceLeader != bubble.LeaderNetId ||
                !NpcBoatRouting.IsRecentCaptureTick(wp.ServerTick, now, WavePhasesMaxAgeMs, CrestCaptureMaxLeadMs))
                return false;

            int total = 0;
            for (int s = 0; s < WavePhasesMsg.SetCount; s++)
            {
                if (!wp.ValidSet(s)) return false;
                total += wp.Sets[s].Length;
            }

            BubbleWaveState phases = GetOrCreateLeaderWaveState(bubble);
            if (phases.LastBaseEpoch == bubble.BubbleEpoch && phases.LastBaseId != 0u)
            {
                if (wp.BaseId < phases.LastBaseId) return false;
                if (wp.BaseId == phases.LastBaseId && wp.ServerTick < phases.LastBaseServerTick) return false;
            }

            phases.LastBaseEpoch = bubble.BubbleEpoch;
            phases.LastBaseId = wp.BaseId;
            phases.LastBaseServerTick = wp.ServerTick;
            phases.LastPhasesLogicMs = now;
            var rawCopy = new byte[payload.Count];
            Buffer.BlockCopy(payload.Array, payload.Offset, rawCopy, 0, payload.Count);
            phases.RawWaveBasePayload = rawCopy;

            if (total == 0 || total > BubblePrewarmMsg.MaxPhases)
            {
                phases.Phases = Array.Empty<float>();
                return true;
            }
            float[] flat = new float[total];
            int offset = 0;
            foreach (var set in wp.Sets)
            {
                Array.Copy(set, 0, flat, offset, set.Length);
                offset += set.Length;
            }
            phases.Phases = flat;
            return true;
        }

        private static bool ValidWind(Vector3 wind) => IsFinite(wind) &&
            Math.Abs(wind.x) <= MaxTelemetryWindMps && Math.Abs(wind.y) <= MaxTelemetryWindMps &&
            Math.Abs(wind.z) <= MaxTelemetryWindMps;

        private void SendHandoverSnapshot(WorldClientSession session, VesselHandoverSnapshotMsg snapshot, long nowMs)
        {
            if (snapshot == null) return;
            if (Database.TryGetVesselByBoatIndex(snapshot.BoatIndex, out var required) &&
                !ShipyardRigContinuity.CanSimulate(session, required))
            {
                if (Handovers.TryGetActive(snapshot.BoatIndex, out var blocked) &&
                    ReferenceEquals(snapshot, blocked.OfferedSnapshot))
                    blocked.LastPrepareDispatch = "rig_incompatible";
                return;
            }
            if (RequiresScopedAuthorityV1)
            {
                SendScopedLeasePrepare(session, snapshot, nowMs);
                return;
            }
            // Prewarm canonical membership before pose overlays, including
            // retries to leaders that missed a previous replica baseline. The
            // prewarm is not a grant and still reads the pinned canonical DB.
            if (Database.TryGetVesselByBoatIndex(snapshot.BoatIndex, out VesselRecord vessel) && !vessel.IsStored)
            {
                SendPrewarmManifestChunks(session, enqueueIfLoading: false, 0u, 0, 0,
                    new List<VesselManifestDto> { BuildVesselManifest(vessel) }, null, null, nowMs);
            }
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, snapshot);
        }

        private void DispatchHandoverSnapshots(List<KeyValuePair<uint, VesselHandoverSnapshotMsg>> snapshots)
        {
            for (int i = 0; i < snapshots.Count; i++)
            {
                uint targetNetId = snapshots[i].Key;
                VesselHandoverSnapshotMsg snap = snapshots[i].Value;
                if (_sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession sess))
                {
                    if (ModApi != null && snap != null)
                    {
                        SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(
                            ModBaselineReason.Failover,
                            sess.ModApis,
                            new[] { snap.BoatIndex },
                            0.0,
                            0.0), PeerExt.InteractiveChannel);
                    }
                    SendHandoverSnapshot(sess, snap, CurrentLogicMs());
                }
            }
        }

        private ActiveBubble FindReplacementBubble(ushort boatIndex, uint deadLeaderNetId)
        {
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                if (bubble.LeaderNetId != deadLeaderNetId && _sessionsByNetId.ContainsKey(bubble.LeaderNetId) &&
                    bubble.SimulatedBoatIndices.Contains(boatIndex))
                    return bubble;
            }
            return null;
        }

    }
}
