using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Fixed local-only diagnostics for an explicit Save & Stop. No account,
    // instance, pose or inventory data is carried into the host log.
    internal enum EmbeddedOwnerSaveRefusal : byte
    {
        None, Candidate, Origin, OwnerSession, WorldState, PlayingPeer, Bubble,
        CheckpointPresence, CheckpointShape, VesselLease, VesselEligibility, VesselOrder,
        DeckState, DeckOrder, WallRetention, DeckCoverage,
        CharacterRecovery, CharacterSession, CharacterConsumption, CharacterMushroom
    }

    // Private in-process witness from a current Embedded owner. It is not a
    // checkpoint message: UDP/Steam cannot supply it and it never writes a pose.
    internal readonly struct EmbeddedWallDeckRetention
    {
        internal readonly uint ItemId, Revision;
        internal readonly int PrefabIndex;
        internal readonly Guid VesselId;
        internal readonly Vector3 LocalPos;
        internal readonly Quaternion LocalRot;
        internal readonly float Health, Amount;

        internal EmbeddedWallDeckRetention(uint item, int prefab, Guid vessel, uint revision,
            Vector3 position, Quaternion rotation, float health, float amount)
        {
            ItemId = item; PrefabIndex = prefab; VesselId = vessel; Revision = revision;
            LocalPos = position; LocalRot = rotation; Health = health; Amount = amount;
        }
    }

    // Exact current native player pose from the in-process published owner.
    // Not a wire operation, not a save format change, not a synthetic position.
    internal sealed class EmbeddedFreeFlightPose
    {
        internal readonly PlayerStateMsg Pose;
        internal readonly uint NativeSequence;
        internal readonly ulong NativeOperation;
        internal EmbeddedFreeFlightPose(PlayerStateMsg pose,uint nativeSequence,ulong nativeOperation)
        {Pose=pose;NativeSequence=nativeSequence;NativeOperation=nativeOperation;}
    }

    public sealed partial class WorldServerHost
    {
        private bool ApplyEmbeddedFlightPose(WorldClientSession peer,EmbeddedFreeFlightPose sample)
        {
            if(sample==null)return !peer.AdminFreeBodyUsed;
            var pose=sample.Pose;
            if(pose==null||pose.NetId!=peer.NetId||AdminBodyFlightWire.Projected(pose)||pose.PoseEpoch!=peer.PlayerPoseEpoch||
                !IsFinite(pose.Pos)||!IsFinite(pose.Rot)||!IsFinite(pose.Vel)||
                peer.HasPlayerPoseSequence&&unchecked((int)(pose.PoseSequence-peer.LastPlayerPoseSequence))<=0&&peer.NativeRescue==null)return false;
            var rescue=peer.NativeRescue;
            if(rescue==null)
            {
                if(sample.NativeSequence!=0||sample.NativeOperation!=0)return false;
                return UpdatePlayerPoseFromState(peer,pose)==PoseResult.Accepted;
            }
            if(!TryGetNativeRescueActor(peer,Database.WorldEpoch,out _)||rescue.WaitingForShore||rescue.HoldingWallet||
                sample.NativeOperation!=rescue.AppliedOperation||!IsNewRescueSample(sample.NativeSequence,rescue.PoseSequence))return false;
            pose.PoseSequence=sample.NativeSequence;
            rescue.PendingPoseSequence=sample.NativeSequence;
            try{return UpdatePlayerPoseFromState(peer,pose)==PoseResult.Accepted;}
            finally{rescue.PendingPoseSequence=0;}
        }
        // The controller pins its local owner/attempt before capture; this side pins
        // the ordinary Playing peer, epoch and current leases again at the actual cut.
        // Never send this capture as a heartbeat, or acknowledge it by counters.
        internal bool ApplyDirectEmbeddedClientFlush(Guid playerId, BubbleCheckpointMsg checkpoint,
            PlayerCharacterStateMsg character, ulong expectedSession, EmbeddedWallDeckRetention[] retainedWalls = null,EmbeddedFreeFlightPose flightPose=null)
            => TryApplyEmbeddedClientFlush(playerId, checkpoint, character, expectedSession, retainedWalls, out _,flightPose:flightPose);

        internal bool TryApplyEmbeddedClientFlush(Guid playerId, BubbleCheckpointMsg checkpoint,
            PlayerCharacterStateMsg character, ulong expectedSession, EmbeddedWallDeckRetention[] retainedWalls,
            out EmbeddedOwnerSaveRefusal refusal, EmbeddedWorldOrigin ownerOrigin = null, ScopedJoinKey ownerScope = default,EmbeddedFreeFlightPose flightPose=null)
        {
            bool retainingWalls = retainedWalls?.Length > 0;
            refusal = EmbeddedOwnerSaveRefusal.WorldState;
            if (_disposed || IsDraining || _finalDrainPhase != FinalDrainPhase.NotStarted ||
                playerId == Guid.Empty || expectedSession == 0 || character == null ||
                (EmbeddedOwnerPlayerId != Guid.Empty && !HasEmbeddedOwner(playerId)) ||
                (retainingWalls && (checkpoint == null || !RequiresScopedAuthorityV1)))
                return false;

            lock (WalTx.SyncRoot)
            {
                refusal = EmbeddedOwnerSaveRefusal.PlayingPeer;
                if (!_onlineSessionByPlayerId.TryGetValue(playerId, out uint bound) || bound != expectedSession ||
                    !_sessionsById.TryGetValue(bound, out var peer) || peer.PlayerId != playerId ||
                    peer.SessionId != bound || peer.Stage != PeerJoinStage.Playing || peer.AdminDirectTeleportPending ||
                    (RequiresScopedAuthorityV1 && (!peer.ScopedGrantSent || !peer.ScopedJoin.IsValid ||
                        peer.ScopedJoin.Run != _scopedRunId || peer.ScopedJoin.Session != bound ||
                        peer.ScopedJoin.WorldEpoch != Database.WorldEpoch))) return false;

                if (retainingWalls && !CanRetainEmbeddedOwnerWallEvidence(peer, ownerOrigin, ownerScope))
                {
                    refusal = EmbeddedOwnerSaveRefusal.OwnerSession;
                    return false;
                }
                refusal = EmbeddedOwnerSaveRefusal.Bubble;
                if (!Clusterer.CurrentBubbles.TryGetValue(peer.Routing.BubbleId, out var bubble) ||
                    bubble.BubbleEpoch != peer.Routing.BubbleEpoch || !bubble.MemberNetIds.Contains(peer.NetId) ||
                    peer.Routing.IsBubbleLeader != (bubble.LeaderNetId == peer.NetId)) return false;

                refusal=EmbeddedOwnerSaveRefusal.CharacterSession;
                if(!ApplyEmbeddedFlightPose(peer,flightPose))return false;
                bool owesVessels = peer.Routing.IsBubbleLeader && bubble.SimulatedBoatIndices.Count != 0;
                refusal = EmbeddedOwnerSaveRefusal.CheckpointPresence;
                if (owesVessels != (checkpoint != null)) return false;
                if (checkpoint == null) return TryApplyFinalCharacterState(peer, character, departing: false, out refusal);

                // Build the write set before consuming the character sequence or
                // changing any vessel. The game loop and the shared writer own this cut.
                var writes = new List<Action>();
                if (!TryPlanEmbeddedCheckpoint(peer, bubble, checkpoint, retainedWalls, writes, out refusal) ||
                    !TryApplyFinalCharacterState(peer, character, departing: false, out refusal)) return false;
                foreach (var apply in writes) apply();
                return true;
            }
        }

        private bool CanRetainEmbeddedOwnerWallEvidence(WorldClientSession peer, EmbeddedWorldOrigin origin, ScopedJoinKey scope)
        {
            // The older save/export entry has a shell-assigned owner ID. A
            // canonical candidate instead proves ownership from its actual
            // listener, durable origin and the exact authenticated Playing cut.
            if (origin == null) return HasEmbeddedOwner(peer.PlayerId);
            if (!PreparingStop || !(_transport is LiteNetLibWorldTransport transport) ||
                !transport.IsBoundEmbeddedOwnerLoopback || !ReferenceEquals(transport.RequiredLoopbackOwner, origin) ||
                !origin.Matches(Database.WorldId, Database.WorldEpoch, peer.PlayerId, peer.IdentityPubKeyHex) ||
                scope.Session != peer.SessionId || !MatchesEmbeddedOwnerSession(peer.PlayerId, peer.IdentityPubKeyHex,
                    Database.WorldId, peer.NetId, scope) ||
                !Database.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out var bytes) ||
                !EmbeddedWorldOrigin.TryDecode(bytes, out var savedOrigin)) return false;
            return savedOrigin.Matches(Database.WorldId, Database.WorldEpoch, peer.PlayerId, peer.IdentityPubKeyHex);
        }

        private bool TryPlanEmbeddedCheckpoint(WorldClientSession peer, ActiveBubble bubble, BubbleCheckpointMsg cp,
            EmbeddedWallDeckRetention[] retainedWalls, List<Action> writes, out EmbeddedOwnerSaveRefusal refusal)
        {
            refusal = EmbeddedOwnerSaveRefusal.CheckpointShape;
            if (cp.Vessels == null || cp.SettledItems == null || cp.Tick < 0 ||
                cp.BubbleId != bubble.BubbleId || cp.BubbleEpoch != bubble.BubbleEpoch ||
                cp.Vessels.Length != bubble.SimulatedBoatIndices.Count ||
                cp.Vessels.Length > BubbleCheckpointMsg.MaxVessels || cp.SettledItems.Length > BubbleCheckpointMsg.MaxItems ||
                (retainedWalls?.Length ?? 0) > BubbleCheckpointMsg.MaxItems - cp.SettledItems.Length) return false;
            refusal = EmbeddedOwnerSaveRefusal.VesselLease;
            if (!VerifyScopedCheckpoint(peer, cp, cp.ScopedStamps)) return false;

            long now = CurrentLogicMs();
            var requiredBoats = new HashSet<ushort>(bubble.SimulatedBoatIndices);
            var expectedVessels = new HashSet<Guid>();
            foreach (var dto in cp.Vessels)
            {
                refusal = EmbeddedOwnerSaveRefusal.VesselEligibility;
                if (!ValidVesselCheckpointValues(dto) || !requiredBoats.Remove(dto.BoatIndex) ||
                    !expectedVessels.Add(dto.VesselId) || dto.VesselId == Guid.Empty ||
                    !Database.TryGetVesselByBoatIndex(dto.BoatIndex, out var vessel) ||
                    vessel.VesselId != dto.VesselId || vessel.Generation != dto.Generation ||
                    vessel.IsStored || vessel.AssignedBubbleId != bubble.BubbleId ||
                    Handovers.HasActiveHandover(vessel.BoatIndex) || !CanPublishScopedVessel(peer, vessel.BoatIndex) ||
                    now < vessel.SuppressPoseUpdatesUntilLogicMs) return false;

                var head = GetVesselPoseHead(vessel, peer.NetId);
                bool sameMotion = head.HasMotion && head.MotionTick == cp.Tick;
                bool sameDetails = head.HasDetails && head.DetailsTick == cp.Tick;
                refusal = EmbeddedOwnerSaveRefusal.VesselOrder;
                if ((head.HasMotion && head.MotionTick > cp.Tick) || (head.HasDetails && head.DetailsTick > cp.Tick) ||
                    (sameMotion && (!MatchesVesselMotion(vessel, dto.RealPos, dto.Rot, dto.LinearVel) ||
                        head.HasAngularAtMotionTick && !vessel.AngularVel.Equals(dto.AngularVel))) ||
                    (sameDetails && !MatchesEmbeddedVesselDetails(vessel, dto, peer.NetId, cp.Tick))) return false;

                // Time need not move while paused. An identical committed cut is
                // evidence for this exact capture, not permission to overwrite it.
                if (!sameMotion || !head.HasAngularAtMotionTick || !sameDetails)
                    writes.Add(() => ApplyCheckpointVessel(vessel, peer.NetId, cp.Tick, dto));
            }
            refusal = EmbeddedOwnerSaveRefusal.CheckpointShape;
            if (requiredBoats.Count != 0) return false;

            var requiredItems = new HashSet<uint>();
            foreach (var item in Database.Items.Values)
                if (item != null && item.Placement == ItemPlacementKind.VesselDeck && expectedVessels.Contains(item.VesselId) &&
                    !OtherSubsystemOwnsEmbeddedPlacement(item)) requiredItems.Add(item.ItemId);

            var suppliedItems = new HashSet<uint>();
            foreach (var si in cp.SettledItems)
            {
                refusal = EmbeddedOwnerSaveRefusal.DeckState;
                if (si == null || si.ItemId == 0 || !suppliedItems.Add(si.ItemId) ||
                    !expectedVessels.Contains(si.VesselId) || !Database.Items.TryGetValue(si.ItemId, out var item) || item == null)
                    return false;
                // A visual can still be parented to the boat after a committed belt,
                // container or socket transfer. Its authoritative owner wins.
                if (OtherSubsystemOwnsEmbeddedPlacement(item)) continue;
                if (!requiredItems.Remove(si.ItemId) || si.VesselId != item.VesselId ||
                    si.ItemRevision < item.ItemRevision || !IsFinite(si.LocalPos) || !IsFinite(si.LocalRot) ||
                    !IsFinite(si.Health) || !IsFinite(si.Amount)) return false;

                bool waterFence = ConflictsNativeWaterFence(si.ItemId, si.ItemRevision, si.Health, null, peer.SessionId);
                uint revision = Math.Max(1u, waterFence ? item.ItemRevision : si.ItemRevision);
                bool sameStream = item.LastLoosePose.Matches(cp.BubbleId, cp.BubbleEpoch, peer.NetId, revision);
                float effectiveAmount=si.Amount,effectiveHealth=si.Health;
                PreserveSwapLureScalars(item,bubble,si.ItemRevision,ref effectiveAmount,ref effectiveHealth);
                if (sameStream && item.LastLoosePose.SampleTick >= cp.Tick)
                {
                    refusal = EmbeddedOwnerSaveRefusal.DeckOrder;
                    if (item.LastLoosePose.SampleTick > cp.Tick || !item.LocalPos.Equals(si.LocalPos) ||
                        !SameEmbeddedRotation(item.LocalRot, si.LocalRot) || item.Nailed != si.Nailed ||
                        (!waterFence && (item.NativeConsumeRevision == 0 || si.ItemRevision > item.NativeConsumeRevision) &&
                            (!item.Health.Equals(effectiveHealth) || !IsManagedConsumablePrefab(peer, item.PrefabIndex) && !(BlocksLegacySealCrate && item.PrefabIndex == SealCrateWire.NailsPrefab) &&
                                !item.Amount.Equals(CaulkStackAmountObservation(peer, item.ItemId, item.PrefabIndex,
                                    cp.Tick, si.ItemRevision, effectiveAmount))))) return false;
                    continue;
                }
                writes.Add(() => ApplySettledCheckpointPose(peer, cp, si, item, si.VesselId, waterFence, revision, sameStream));
            }
            // A passive native wall proxy can lack ray/exact alignment proof despite
            // the visible item still matching its committed deck row. The visible
            // item proves coverage, not authority to replace any field on that row.
            if (retainedWalls != null)
            {
                foreach (var wall in retainedWalls)
                {
                    refusal = EmbeddedOwnerSaveRefusal.WallRetention;
                    if (!suppliedItems.Add(wall.ItemId) || !requiredItems.Remove(wall.ItemId) ||
                        !Database.Items.TryGetValue(wall.ItemId, out var item) || !MatchesRetainedEmbeddedWall(item, wall) ||
                        (item.LastLoosePose.Matches(cp.BubbleId, cp.BubbleEpoch, peer.NetId, wall.Revision) &&
                            item.LastLoosePose.SampleTick > cp.Tick)) return false;
                }
            }
            if (requiredItems.Count != 0)
            {
                refusal = EmbeddedOwnerSaveRefusal.DeckCoverage;
                return false;
            }
            refusal = EmbeddedOwnerSaveRefusal.None;
            return true;
        }

        private static bool MatchesRetainedEmbeddedWall(ItemRecord item, EmbeddedWallDeckRetention wall)
        {
            if (item == null || item.ItemId != wall.ItemId || item.VesselId != wall.VesselId ||
                wall.ItemId == 0 || wall.VesselId == Guid.Empty || wall.PrefabIndex <= 0 || item.PrefabIndex != wall.PrefabIndex ||
                item.ItemRevision != wall.Revision || wall.Revision == 0 || item.Nailed ||
                !IsFinite(item.LocalPos) || !IsFinite(wall.LocalPos) || !IsFinite(item.LocalRot) || !IsFinite(wall.LocalRot) ||
                !IsFinite(wall.Health) || !IsFinite(wall.Amount) ||
                !item.Health.Equals(wall.Health) || !item.Amount.Equals(wall.Amount))
                return false;

            // Permit only representation differences from the body transform,
            // not observed movement. The writer deliberately retains the original
            // bytes, including quaternion sign and the original pose watermark.
            const float millimetre = 0.001f, normTolerance = 0.00001f;
            float dot = Math.Abs(Quaternion.Dot(wall.LocalRot, item.LocalRot));
            return (wall.LocalPos - item.LocalPos).sqrMagnitude <= millimetre * millimetre &&
                Math.Abs(Quaternion.Dot(wall.LocalRot, wall.LocalRot) - 1f) <= normTolerance &&
                Math.Abs(Quaternion.Dot(item.LocalRot, item.LocalRot) - 1f) <= normTolerance &&
                dot >= 0.999999f;
        }

        private bool OtherSubsystemOwnsEmbeddedPlacement(ItemRecord item) =>
            item.Placement == ItemPlacementKind.PlayerBelt || item.Placement == ItemPlacementKind.PlayerHand ||
            item.Placement == ItemPlacementKind.Container || item.Placement == ItemPlacementKind.Fixture ||
            item.Placement == ItemPlacementKind.Tombstone || item.NativeWall.HasValue ||
            item.NativeSocket != NativeSocketKind.None || item.ParentItemId != 0 || item.HolderPlayerId != Guid.Empty ||
            BlocksNativeLampPlacement(item.ItemId) || HasNonWorldSceneMetadata(item.SceneKey);

        private bool MatchesEmbeddedVesselDetails(VesselRecord vessel, VesselCheckpointDto dto, uint producer, long tick) =>
            (vessel.RopeLengths ?? Array.Empty<float>()).SequenceEqual(dto.RopeLengths ?? Array.Empty<float>()) &&
            vessel.RudderInput.Equals(dto.RudderInput) && vessel.WheelLocked == dto.WheelLocked &&
            vessel.AnchorSet == dto.Anchor.Set && vessel.AnchorHeld == dto.Anchor.Held &&
            vessel.AnchorLength.Equals(dto.Anchor.CurrentLength) && vessel.HullDamage.Equals(dto.Damage.HullDamage) &&
            vessel.WaterLevel.Equals(dto.Damage.WaterLevel) &&
            vessel.Oakum.Equals(CaulkOakumObservation(vessel, producer, tick, dto.Damage.Oakum)) &&
            SamePaidMoorings(vessel.Moorings.ToArray(), FilterUnavailableMoorings(dto.Moorings));

        private static bool SameEmbeddedRotation(UnityEngine.Quaternion a, UnityEngine.Quaternion b) =>
            a.Equals(b) || a.Equals(new UnityEngine.Quaternion(-b.x, -b.y, -b.z, -b.w));
    }
}
