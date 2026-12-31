using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Last observed wire pose, not a save placement; discarded with the holder's connection.
    internal struct PublicHandSample
    {
        internal ItemStateMsg State;
        internal uint Producer, VesselGeneration;
        internal Guid VesselId;
        // Exact ephemeral identity for the private page mirror. Public hand
        // replay's existing generic revision/custody rules remain unchanged.
        internal ItemRecord MirrorRow;
        internal uint MirrorLife;
    }

    public sealed partial class WorldServerHost
    {
        // The native player has at most two pointer hands (VR). Allow a small
        // overlap of accepted transitions without an unbounded item history.
        private const int MaxPublicHandSamplesPerSession = 4;
        private const float PublicHandShoreRadius = 32f;

        private void ForgetPublicHandSample(Guid holder, uint itemId)
        {
            if (holder != Guid.Empty && _onlineSessionByPlayerId.TryGetValue(holder, out uint sid) &&
                _sessionsById.TryGetValue(sid, out var session) && session.PublicHands != null)
                for (int i = session.PublicHands.Count - 1; i >= 0; i--)
                    if (session.PublicHands[i].State.InstanceId == itemId)
                        session.PublicHands.RemoveAt(i);
        }

        private void ObservePublicHand(ActiveBubble bubble, WorldClientSession producer, WorldClientSession holder,
            ItemRecord item, ItemStateMsg state, bool alreadyAnnounced = false)
        {
            if (holder == null || item.Placement != ItemPlacementKind.PlayerHand ||
                item.HolderPlayerId != holder.PlayerId || state.HolderNetId != holder.NetId ||
                !state.Sold || state.InventorySlot >= 0 || state.CrateId != 0 || state.CargoPort >= 0 ||
                state.Attached || !IsFinite(state.Pos) || !IsFinite(state.Rot) || !IsFinite(state.Vel)) return;

            var sample = new PublicHandSample { State = state, Producer = producer.NetId,
                MirrorRow = item, MirrorLife = item.LifecycleRevision };
            if (state.Frame == CoordFrame.Boat)
            {
                if (!Database.TryGetVesselByBoatIndex(state.BoatIndex, out var v) || v.IsStored ||
                    !bubble.SimulatedBoatIndices.Contains(state.BoatIndex) || item.VesselId != v.VesselId) return;
                sample.VesselId = v.VesselId;
                sample.VesselGeneration = v.Generation;
            }
            else if (state.Frame != CoordFrame.World || item.VesselId != Guid.Empty ||
                     (state.BoatIndex != 0 && state.BoatIndex != ushort.MaxValue)) return;

            var hands = holder.PublicHands ?? (holder.PublicHands = new List<PublicHandSample>(2));
            int index = -1;
            for (int i = 0; i < hands.Count; i++)
                if (hands[i].State.InstanceId == state.InstanceId) { index = i; break; }
            if (index >= 0)
            {
                var old = hands[index];
                // A reordered unreliable pose is not a newer hand at the same
                // revision. A different producer can start a new pose stream.
                if (old.Producer == producer.NetId && old.State.Revision == state.Revision &&
                    (old.State.SampleTick > state.SampleTick ||
                     old.State.SampleTick == state.SampleTick && old.State.Tick > state.Tick)) return;
                hands.RemoveAt(index);
            }
            else if (hands.Count >= MaxPublicHandSamplesPerSession)
            {
                // Typed consumes, storage, transfers and admin operations can
                // retire this pose without another sample from the previous holder.
                // Recheck the bounded cache before displacing a still-held item.
                for (int i = hands.Count - 1; i >= 0; i--)
                    if (!TryResolvePublicHandCustody(holder, hands[i], out _))
                        hands.RemoveAt(i);
                if (hands.Count >= MaxPublicHandSamplesPerSession) hands.RemoveAt(0);
            }
            hands.Add(sample);
            MirrorObserveHeld(item,state.Details); // only the canonical accepted sample may close the private view

            // A previously private belt row, for example, was not in other
            // players' bootstrap. Name a new hand identity on the lifecycle
            // channel before forwarding poses. An ordinary spawn already names it.
            if (index >= 0 || alreadyAnnounced || !TryBuildPublicHandSnapshot(bubble, holder, sample, out var spawn, out var ownership))
                return;
            foreach (uint netId in bubble.MemberNetIds)
                if (netId != holder.NetId && netId != producer.NetId &&
                    _sessionsByNetId.TryGetValue(netId, out var viewer) && IsPlayingHandScope(viewer, bubble))
                    SendItemMessageToPeer(viewer, spawn, ownership);
        }

        private static bool IsPlayingHandScope(WorldClientSession session, ActiveBubble bubble) =>
            session != null && session.Stage == PeerJoinStage.Playing && session.Routing.BubbleId == bubble.BubbleId &&
            session.Routing.BubbleEpoch == bubble.BubbleEpoch;

        private bool TryResolvePublicHandCustody(WorldClientSession holder, PublicHandSample sample, out ItemRecord item) =>
            Database.Items.TryGetValue((uint)sample.State.InstanceId, out item) && item != null &&
            item.Placement == ItemPlacementKind.PlayerHand && item.HolderPlayerId == holder.PlayerId &&
            item.PrefabIndex == sample.State.PrefabIndex && item.ItemRevision == Math.Max(1u, sample.State.Revision) &&
            item.NativeSocket == NativeSocketKind.None && item.VesselId == sample.VesselId;

        private bool TryBuildPublicHandSnapshot(ActiveBubble bubble, WorldClientSession holder, PublicHandSample sample,
            out SpawnObjectMsg snapshot, out ItemOwnershipMsg ownership, bool allowStalePos = false,
            bool allowStaleMissionShoreReplay = false)
        {
            snapshot = null;
            ownership = null;
            var state = sample.State;
            if (!IsPlayingHandScope(holder, bubble) || holder.PendingTeleportVesselId != Guid.Empty ||
                !TryResolvePublicHandCustody(holder, sample, out var item) ||
                BlocksNativeLampPlacement(item.ItemId) || IsManagedCarrierItem(state.InstanceId))
                return false;
            CoordFrame handFrame = state.Frame;
            ushort handBoat = state.BoatIndex;
            Vector3 handPos = state.Pos;
            Quaternion handRot = state.Rot;
            Vector3 handVel = state.Vel;
            bool HasUsableHolderPos() => holder.Routing.RealPos != Vector3.zero && IsReasonablePos(holder.Routing.RealPos);
            if (sample.VesselId != Guid.Empty)
            {
                if (!Database.TryGetVesselByBoatIndex(state.BoatIndex, out var vessel) ||
                    vessel.IsStored || vessel.VesselId != sample.VesselId ||
                    vessel.Generation != sample.VesselGeneration ||
                    !bubble.SimulatedBoatIndices.Contains(state.BoatIndex))
                {
                    if (!allowStalePos || !HasUsableHolderPos())
                        return false;
                    handFrame = CoordFrame.World;
                    handBoat = 0;
                    handPos = holder.Routing.RealPos;
                    handRot = Quaternion.identity;
                    handVel = Vector3.zero;
                }
            }
            else if ((holder.Routing.RealPos - state.Pos).sqrMagnitude > PublicHandShoreRadius * PublicHandShoreRadius)
            {
                // On an area/leader transition the new simulator may have no copy at all.
                // A stale ordinary hand still waits for a new pose. For a live mission crate
                // with confirmed shore support, seed its identity at that support before
                // forwarding more poses; the current holder's pose stream then takes over.
                bool shoreReplay = allowStaleMissionShoreReplay && state.Frame == CoordFrame.World &&
                    LegacyMissionCargoFence.ProjectSlot(Database, item) >= 0 &&
                    holder.AboardBoatIndex == 0 && !holder.IsRelocating &&
                    !holder.AdminDirectTeleportPending && !holder.AwaitingAdminDirectLanding &&
                    Database.Players.TryGetValue(holder.PlayerId, out var player) &&
                    player.SupportKind == SupportAnchorKind.Shore && player.SupportPos == holder.Routing.RealPos;
                if ((!allowStalePos && !shoreReplay) || !HasUsableHolderPos())
                    return false; // holder moved away from a cached world-frame hand (e.g. recovery/teleport)
                handFrame = CoordFrame.World;
                handBoat = 0;
                handPos = holder.Routing.RealPos;
                handVel = Vector3.zero;
            }

            snapshot = new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, IsSnapshot = true,
                InstanceId = state.InstanceId, PrefabIndex = item.PrefabIndex,
                HolderNetId = holder.NetId, Tick = state.SampleTick, Revision = item.ItemRevision,
                Frame = handFrame, BoatIndex = handBoat, Pos = handPos, Rot = handRot, Vel = handVel,
                Sold = true, Amount = item.Amount, Health = item.Health, Nailed = item.Nailed,
                MissionIndex = LegacyMissionCargoFence.ProjectSlot(Database, item), LightOn = state.LightOn, Details = state.Details, Extras = state.Extras,
            };
            ownership = BuildOwnershipMessage(item);
            return true;
        }

        private void ReplayPublicHands(WorldClientSession viewer, ActiveBubble bubble,
            IReadOnlyDictionary<uint, uint> previousBubbles = null)
        {
            if (!IsPlayingHandScope(viewer, bubble) || !bubble.MemberNetIds.Contains(viewer.NetId)) return;
            uint viewerPrevious = 0;
            if (previousBubbles != null &&
                (!previousBubbles.TryGetValue(viewer.NetId, out viewerPrevious) || viewerPrevious == 0)) return;
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (netId == viewer.NetId || !_sessionsByNetId.TryGetValue(netId, out var holder) ||
                    holder.PublicHands == null) continue;
                if (previousBubbles != null &&
                    (!previousBubbles.TryGetValue(netId, out uint holderPrevious) ||
                    holderPrevious == 0 || holderPrevious == viewerPrevious)) continue;
                foreach (var sample in holder.PublicHands)
                    if (TryBuildPublicHandSnapshot(bubble, holder, sample, out var spawn, out var ownership,
                        allowStaleMissionShoreReplay: true))
                        SendItemMessageToPeer(viewer, spawn, ownership);
            }
        }

        // Real disconnect returns held hands to LastConfirmedSupport with a bumped revision.
        // Push the authoritative free placement after StepClustering so surviving peers unpark
        // the departed holder's local visual copy instead of relying on speculative client drops.
        private void PublishReleasedHandsAfterDisconnect(List<ItemRecord> releasedHands)
        {
            if (releasedHands == null || releasedHands.Count == 0) return;
            for (int i = 0; i < releasedHands.Count; i++)
            {
                ItemRecord item = releasedHands[i];
                if (item == null ||
                    item.Placement == ItemPlacementKind.Tombstone ||
                    item.Placement == ItemPlacementKind.PlayerHand ||
                    item.Placement == ItemPlacementKind.PlayerBelt)
                    continue;

                VesselRecord vessel = null;
                if (item.Placement == ItemPlacementKind.VesselDeck &&
                    item.VesselId != Guid.Empty &&
                    Database.Vessels.TryGetValue(item.VesselId, out VesselRecord vr) &&
                    vr != null && !vr.IsStored)
                {
                    vessel = vr;
                }

                SpawnObjectMsg spawn = BuildDirectItemSpawnMsg(item, vessel);
                spawn.Tick = Database.ServerTick;
                PublishScopedPluginItemSpawn(item, vessel, spawn);
            }
        }
    }
}
