using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // The controller pins its local owner/attempt before capture; this side pins
        // the ordinary Playing peer, epoch and current leases again at the actual cut.
        // Never send this capture as a heartbeat, or acknowledge it by counters.
        internal bool ApplyDirectEmbeddedClientFlush(Guid playerId, BubbleCheckpointMsg checkpoint,
            PlayerCharacterStateMsg character, ulong expectedSession)
        {
            if (_disposed || IsDraining || _finalDrainPhase != FinalDrainPhase.NotStarted ||
                playerId == Guid.Empty || expectedSession == 0 || character == null ||
                (EmbeddedOwnerPlayerId != Guid.Empty && !HasEmbeddedOwner(playerId))) return false;

            lock (WalTx.SyncRoot)
            {
                if (!_onlineSessionByPlayerId.TryGetValue(playerId, out uint bound) || bound != expectedSession ||
                    !_sessionsById.TryGetValue(bound, out var peer) || peer.PlayerId != playerId ||
                    peer.SessionId != bound || peer.Stage != PeerJoinStage.Playing ||
                    (RequiresScopedAuthorityV1 && (!peer.ScopedGrantSent || !peer.ScopedJoin.IsValid ||
                        peer.ScopedJoin.Run != _scopedRunId || peer.ScopedJoin.Session != bound ||
                        peer.ScopedJoin.WorldEpoch != Database.WorldEpoch)) ||
                    !Clusterer.CurrentBubbles.TryGetValue(peer.Routing.BubbleId, out var bubble) ||
                    bubble.BubbleEpoch != peer.Routing.BubbleEpoch || !bubble.MemberNetIds.Contains(peer.NetId) ||
                    peer.Routing.IsBubbleLeader != (bubble.LeaderNetId == peer.NetId)) return false;

                bool owesVessels = peer.Routing.IsBubbleLeader && bubble.SimulatedBoatIndices.Count != 0;
                if (owesVessels != (checkpoint != null)) return false;
                if (checkpoint == null) return ApplyFinalCharacterState(peer, character, departing: false);

                // Build the write set before consuming the character sequence or
                // changing any vessel. The game loop and the shared writer own this cut.
                var writes = new List<Action>();
                if (!TryPlanEmbeddedCheckpoint(peer, bubble, checkpoint, writes) ||
                    !ApplyFinalCharacterState(peer, character, departing: false)) return false;
                foreach (var apply in writes) apply();
                return true;
            }
        }

        private bool TryPlanEmbeddedCheckpoint(WorldClientSession peer, ActiveBubble bubble, BubbleCheckpointMsg cp,
            List<Action> writes)
        {
            if (cp.Vessels == null || cp.SettledItems == null || cp.Tick < 0 ||
                cp.BubbleId != bubble.BubbleId || cp.BubbleEpoch != bubble.BubbleEpoch ||
                cp.Vessels.Length != bubble.SimulatedBoatIndices.Count ||
                cp.Vessels.Length > BubbleCheckpointMsg.MaxVessels || cp.SettledItems.Length > BubbleCheckpointMsg.MaxItems ||
                !VerifyScopedCheckpoint(peer, cp, cp.ScopedStamps)) return false;

            long now = CurrentLogicMs();
            var requiredBoats = new HashSet<ushort>(bubble.SimulatedBoatIndices);
            var expectedVessels = new HashSet<Guid>();
            foreach (var dto in cp.Vessels)
            {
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
                if ((head.HasMotion && head.MotionTick > cp.Tick) || (head.HasDetails && head.DetailsTick > cp.Tick) ||
                    (sameMotion && (!MatchesVesselMotion(vessel, dto.RealPos, dto.Rot, dto.LinearVel) ||
                        head.HasAngularAtMotionTick && !vessel.AngularVel.Equals(dto.AngularVel))) ||
                    (sameDetails && !MatchesEmbeddedVesselDetails(vessel, dto, peer.NetId, cp.Tick))) return false;

                // Time need not move while paused. An identical committed cut is
                // evidence for this exact capture, not permission to overwrite it.
                if (!sameMotion || !head.HasAngularAtMotionTick || !sameDetails)
                    writes.Add(() => ApplyCheckpointVessel(vessel, peer.NetId, cp.Tick, dto));
            }
            if (requiredBoats.Count != 0) return false;

            var requiredItems = new HashSet<uint>();
            foreach (var item in Database.Items.Values)
                if (item != null && item.Placement == ItemPlacementKind.VesselDeck && expectedVessels.Contains(item.VesselId) &&
                    !OtherSubsystemOwnsEmbeddedPlacement(item)) requiredItems.Add(item.ItemId);

            var suppliedItems = new HashSet<uint>();
            foreach (var si in cp.SettledItems)
            {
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
                if (sameStream && item.LastLoosePose.SampleTick >= cp.Tick)
                {
                    if (item.LastLoosePose.SampleTick > cp.Tick || !item.LocalPos.Equals(si.LocalPos) ||
                        !SameEmbeddedRotation(item.LocalRot, si.LocalRot) || item.Nailed != si.Nailed ||
                        (!waterFence && (item.NativeConsumeRevision == 0 || si.ItemRevision > item.NativeConsumeRevision) &&
                            (!item.Health.Equals(si.Health) || !IsManagedConsumablePrefab(peer, item.PrefabIndex) &&
                                !item.Amount.Equals(CaulkStackAmountObservation(peer, item.ItemId, item.PrefabIndex,
                                    cp.Tick, si.ItemRevision, si.Amount))))) return false;
                    continue;
                }
                writes.Add(() => ApplySettledCheckpointPose(peer, cp, si, item, si.VesselId, waterFence, revision, sameStream));
            }
            return requiredItems.Count == 0;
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
            SamePaidMoorings(vessel.Moorings.ToArray(), FilterStoredMoorings(dto.Moorings));

        private static bool SameEmbeddedRotation(UnityEngine.Quaternion a, UnityEngine.Quaternion b) =>
            a.Equals(b) || a.Equals(new UnityEngine.Quaternion(-b.x, -b.y, -b.z, -b.w));
    }
}
