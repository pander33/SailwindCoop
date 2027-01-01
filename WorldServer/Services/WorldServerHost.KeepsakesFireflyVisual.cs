using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const int KeepsakeJarPrefab = 23555;
        private const float KeepsakeVisualRange = 30f;
        private const ModFeatures KeepsakeVisualFeatures = ModFeatures.SailorsKeepsakes | ModFeatures.KeepsakesFireflyVisual;

        // The native jar encodes at most eight consecutive, nonzero 3-bit colours in an exact float.
        private static int PackedKeepsakeFireflies(float amount)
        {
            if (amount < 1f || amount > 16777215f || !IsFinite(amount) || (int)amount != amount) return 0;
            int packed = (int)amount;
            for (int slots = packed; slots != 0; slots >>= 3)
                if ((slots & 7) == 0) return 0;
            return packed;
        }

        // Capture the before-image only while the normal canonical ItemState handler has validated
        // current leader, exact item identity and scope. No separate untrusted visual request exists.
        private static int KeepsakeFireflyReleaseAmount(ActiveBubble bubble, WorldClientSession leader,
            WorldClientSession holder, ItemRecord previous, ItemStateMsg state, bool ordered)
        {
            if (!ordered || holder == null || bubble == null || previous == null ||
                previous.PrefabIndex != KeepsakeJarPrefab || state.PrefabIndex != KeepsakeJarPrefab ||
                !previous.IsSold || !state.Sold || previous.Placement != ItemPlacementKind.PlayerHand ||
                previous.HolderPlayerId != holder.PlayerId || state.HolderNetId != holder.NetId ||
                state.Revision <= previous.ItemRevision || state.Amount != 0f || state.InventorySlot >= 0 ||
                state.CargoPort >= 0 || state.CrateId != 0 || state.Attached || state.Nailed ||
                leader == null || bubble.LeaderNetId != leader.NetId || !leader.Routing.IsBubbleLeader ||
                leader.Routing.BubbleId != bubble.BubbleId || leader.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                holder.Routing.BubbleId != bubble.BubbleId || holder.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                (holder.ModFeatures & KeepsakeVisualFeatures) != KeepsakeVisualFeatures ||
                (holder.NetId != leader.NetId && (state.Requester != holder.NetId || state.RequestId == 0))) return 0;
            return PackedKeepsakeFireflies(previous.Amount);
        }

        private bool TryKeepsakeFireflyHull(ActiveBubble bubble, WorldClientSession holder, ItemStateMsg state,
            long now, out VesselRecord vessel, out Vector3 real)
        {
            vessel = null; real = Vector3.zero;
            // A held item frame alone is not proof of the holder's support. Require the exact
            // current player support GUID, accepted pose generation and item frame to agree.
            if (state.Frame != CoordFrame.Boat || holder.AboardBoatIndex == 0 ||
                holder.AboardBoatIndex == ushort.MaxValue || state.BoatIndex != holder.AboardBoatIndex ||
                !holder.HasPlayerPoseSequence || !holder.HasMirrorPose || holder.MirrorPoseVessel == System.Guid.Empty ||
                !Database.Players.TryGetValue(holder.PlayerId, out var player) || player.SupportKind != SupportAnchorKind.Vessel ||
                player.SupportVesselId != holder.MirrorPoseVessel || player.SupportBoatIndex != holder.AboardBoatIndex ||
                !Database.Vessels.TryGetValue(player.SupportVesselId, out var candidate) || candidate == null || candidate.IsStored ||
                candidate.BoatIndex != player.SupportBoatIndex || candidate.Generation == 0 || candidate.Generation != holder.MirrorPoseGeneration ||
                candidate.AssignedBubbleId != bubble.BubbleId || !bubble.SimulatedBoatIndices.Contains(candidate.BoatIndex) ||
                !MirrorFreshPose(holder, now, out real)) return false;
            vessel = candidate;
            return true;
        }

        private void BroadcastKeepsakeFireflyRelease(ActiveBubble bubble, WorldClientSession holder, ItemStateMsg state, int packed)
        {
            // Use the authenticated holder's accepted real-space position. A fresh exact aboard
            // support lets a viewer follow that hull; a missing/stale proof keeps the world anchor.
            Vector3 at = holder.Routing.RealPos;
            long now = CurrentLogicMs();
            ushort boat = KeepsakeFireflyVisualWire.World;
            uint generation = 0;
            if (TryKeepsakeFireflyHull(bubble, holder, state, now, out var vessel, out var deckReal))
            {
                boat = vessel.BoatIndex; generation = vessel.Generation; at = deckReal;
            }
            if (!IsReasonablePos(at)) return;
            var visual = KeepsakeFireflyVisualWire.Create(state.InstanceId, packed, boat, generation, at.x, at.y, at.z);
            foreach (uint viewerId in bubble.MemberNetIds)
            {
                if (viewerId == holder.NetId || !_sessionsByNetId.TryGetValue(viewerId, out var viewer) ||
                    viewer.Stage != PeerJoinStage.Playing || viewer.Routing.BubbleId != bubble.BubbleId ||
                    viewer.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                    (viewer.ModFeatures & KeepsakeVisualFeatures) != KeepsakeVisualFeatures) continue;
                Vector3 viewerPos = MirrorFreshPose(viewer, now, out var current) ? current : viewer.Routing.RealPos;
                if (!IsReasonablePos(viewerPos) || (viewerPos - at).sqrMagnitude > KeepsakeVisualRange * KeepsakeVisualRange) continue;
                // Keep this on the same ReliableOrdered interactive lane as PublishItemUpdate's
                // VesselLifecycleState. A replacement can reuse both the slot and generation;
                // the visual must arrive before that later replacement, and an already-bound
                // client group retains the exact Transform and persistent vessel GUID thereafter.
                _transport.SendToPeer(viewer.SessionId, PeerExt.ChannelFor(visual.Type), DeliveryMethod.ReliableOrdered, visual);
            }
        }
    }
}