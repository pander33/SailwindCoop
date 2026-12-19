using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // One pointer per live connection. Only the vanilla inventory-out -> pickup
    // -> optional drop sequence is eligible. No generic retry queue, no world writes.
    internal sealed class DeferredBeltWithdrawal
    {
        internal uint Session, Actor, Subscription, Bubble, Epoch, Leader, Transfer, Generation;
        internal Guid Player, Vessel;
        internal ushort Boat;
        internal long Started, LastTick, LastMutation, Joined, ProposalStarted;
        internal WorldClientSession ActorSession;
        internal ItemRecord Item;
        internal uint ItemId, Revision, Lifecycle, LastRequest;
        internal byte Slot;
        internal int Prefab;
        internal byte[] Withdrawal, Pickup, Drop;

        internal const long MaxAgeMs = 3000;

        internal bool IsCurrent(WorldClientSession s, long now) =>
            now >= Started && now - Started < MaxAgeMs && s.Stage == PeerJoinStage.Playing &&
            ReferenceEquals(ActorSession, s) && s.JoinedPlayingAtMs == Joined && s.SubscriptionId != 0 &&
            s.SessionId == Session && s.NetId == Actor && s.PlayerId == Player &&
            s.SubscriptionId == Subscription && !s.ScopedResnapshotSent &&
            s.Routing.BubbleId == Bubble && s.Routing.BubbleEpoch == Epoch &&
            !s.Routing.IsBubbleLeader && s.AboardBoatIndex == Boat && s.PendingTeleportVesselId == Guid.Empty;

        internal bool Matches(PendingHandover transfer, VesselRecord vessel, ItemRecord item) =>
            transfer.HandoverId == Transfer && transfer.NewLeaderNetId == Leader &&
            transfer.NewBubbleId == Bubble && transfer.NewEpoch == Epoch &&
            transfer.BoatIndex == Boat && transfer.VesselId == Vessel && vessel.VesselId == Vessel &&
            transfer.StartedAtMs == ProposalStarted && MatchesVesselItem(vessel, item);

        internal bool MatchesVesselItem(VesselRecord vessel, ItemRecord item) =>
            vessel.BoatIndex == Boat && vessel.VesselId == Vessel &&
            item.ItemId == ItemId && item.LastTickUtcMs == LastMutation && item.IsSold && !item.Nailed &&
            vessel.Generation == Generation && !vessel.IsStored && ReferenceEquals(Item, item) &&
            item.ItemRevision == Revision && item.LifecycleRevision == Lifecycle &&
            item.SlotKey == Slot && item.PrefabIndex == Prefab &&
            item.Placement == ItemPlacementKind.PlayerBelt && item.HolderPlayerId == Player;
    }

    public sealed partial class WorldServerHost
    {
        // A member is not told when a leader is waiting for its deck. Never let a
        // live belt action through the authority fence. Instead pin its exact
        // preconditions and original reliable payload until this proposal commits.
        private void ObserveFrozenBeltRequest(WorldClientSession s, ActiveBubble bubble, ItemRequestMsg m,
            ArraySegment<byte> wire, byte channel, DeliveryMethod method, bool blocked)
        {
            if (m.Action == ItemAction.Pose || m.Action == ItemAction.AltHeld) return;
            var prior = s.BeltWithdrawal;
            s.BeltWithdrawal = null; // every other discrete action supersedes the pending pointer
            if (!blocked || s.Routing.IsBubbleLeader ||
                method != DeliveryMethod.ReliableOrdered || channel != PeerExt.InteractiveChannel ||
                wire.Count > 4096 || !m.IsInteraction || m.RequestId == 0 || !m.Sold || m.Nailed ||
                m.InventorySlot != -1 || m.CrateId != 0 || m.CargoPort >= 0 ||
                m.Frame != CoordFrame.Boat || m.BoatIndex != s.AboardBoatIndex ||
                m.InstanceId <= 0 || IsManagedCarrierItem(m.InstanceId) ||
                !IsFinite(m.Pos) || !IsFinite(m.Rot) || !IsFinite(m.Vel) ||
                !Handovers.TryGetActive(m.BoatIndex, out var transfer) || transfer.NewLeaderNetId != bubble.LeaderNetId ||
                transfer.NewBubbleId != bubble.BubbleId || transfer.NewEpoch != bubble.BubbleEpoch ||
                !Database.TryGetVesselByBoatIndex(m.BoatIndex, out var vessel) ||
                !Database.Items.TryGetValue((uint)m.InstanceId, out var item) || item.ItemRevision == 0 ||
                item.Placement != ItemPlacementKind.PlayerBelt || item.HolderPlayerId != s.PlayerId ||
                item.PrefabIndex != m.PrefabIndex || (m.KnownRevision != 0 && m.KnownRevision != item.ItemRevision) ||
                !OwnsCanonicalBeltSlot(s, item) || !IsItemInBubbleScope(item, bubble)) return;

            var now = ClockMs;
            if (m.Action == ItemAction.Inventory)
            {
                prior = new DeferredBeltWithdrawal
                {
                    Session = s.SessionId, Actor = s.NetId, Player = s.PlayerId, Subscription = s.SubscriptionId,
                    Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch, Leader = bubble.LeaderNetId,
                    Transfer = transfer.HandoverId, Boat = m.BoatIndex, Vessel = vessel.VesselId, Generation = vessel.Generation,
                    ActorSession = s, Joined = s.JoinedPlayingAtMs, ProposalStarted = transfer.StartedAtMs,
                    Started = now, Item = item, ItemId = item.ItemId, Revision = item.ItemRevision,
                    Lifecycle = item.LifecycleRevision, LastMutation = item.LastTickUtcMs,
                    Slot = item.SlotKey, Prefab = item.PrefabIndex,
                };
            }
            else if (prior == null || m.Tick < prior.LastTick || prior.Drop != null ||
                m.RequestId != (prior.LastRequest == uint.MaxValue ? 1u : prior.LastRequest + 1u) ||
                m.Action != (prior.Pickup == null ? ItemAction.Pickup : ItemAction.Drop)) return;

            if (!prior.IsCurrent(s, now) || !prior.Matches(transfer, vessel, item)) return;
            // LiteNetLib owns the incoming buffer and recycles it after this callback.
            var copy = new byte[wire.Count];
            Buffer.BlockCopy(wire.Array, wire.Offset, copy, 0, wire.Count);
            if (m.Action == ItemAction.Inventory) prior.Withdrawal = copy;
            else if (m.Action == ItemAction.Pickup) prior.Pickup = copy;
            else prior.Drop = copy;
            prior.LastTick = m.Tick;
            prior.LastRequest = m.RequestId;
            s.BeltWithdrawal = prior;
        }

        // A server-side LeaseGranted is not proof that the Unity body resumed.
        // The scoped client stamps a pose only after activating that exact lease.
        private readonly struct ScopedBeltPoseWait
        {
            internal readonly ScopedLease Lease;
            internal readonly long Expires;

            internal ScopedBeltPoseWait(ScopedLease lease, long expires)
            {
                Lease = lease;
                Expires = expires;
            }
        }

        private readonly Dictionary<ushort, ScopedBeltPoseWait> _scopedBeltAwaitingPose =
            new Dictionary<ushort, ScopedBeltPoseWait>();

        private void AwaitScopedBeltPose(ScopedLease lease, PendingHandover transfer, ActiveBubble bubble, VesselRecord vessel)
        {
            _scopedBeltAwaitingPose.Remove(lease.Boat);
            long expires = 0;
            foreach (uint netId in bubble.MemberNetIds)
                if (_sessionsByNetId.TryGetValue(netId, out var s) && s.BeltWithdrawal is DeferredBeltWithdrawal q &&
                    q.IsCurrent(s, ClockMs) && Database.Items.TryGetValue(q.ItemId, out var item) &&
                    q.Matches(transfer, vessel, item) && OwnsCanonicalBeltSlot(s, item))
                    expires = Math.Max(expires, q.Started + DeferredBeltWithdrawal.MaxAgeMs);
            if (expires > ClockMs)
                _scopedBeltAwaitingPose[lease.Boat] = new ScopedBeltPoseWait(lease, expires);
        }

        private void FlushScopedBeltAfterPose(ScopedPoseStamp stamp)
        {
            if (!_scopedBeltAwaitingPose.TryGetValue(stamp.Boat, out var wait) || !stamp.Matches(wait.Lease)) return;
            _scopedBeltAwaitingPose.Remove(stamp.Boat);
            var lease = wait.Lease;
            if (wait.Expires <= ClockMs || !_scopedLeases.TryGetValue(stamp.Boat, out var current) ||
                !current.Equals(lease) || !Database.TryGetVesselByBoatIndex(lease.Boat, out var vessel) ||
                !Clusterer.CurrentBubbles.TryGetValue(lease.Bubble, out var bubble) || !ScopedLeaseStillOwns(vessel, bubble))
                return;
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (!_sessionsByNetId.TryGetValue(netId, out var s) || !(s.BeltWithdrawal is DeferredBeltWithdrawal q) ||
                    q.Transfer != lease.Transfer || q.Boat != lease.Boat || q.Generation != lease.Generation ||
                    q.Bubble != lease.Bubble || q.Epoch != lease.Epoch || q.Leader != bubble.LeaderNetId) continue;
                s.BeltWithdrawal = null;
                if (Database.Items.TryGetValue(q.ItemId, out var item) && q.MatchesVesselItem(vessel, item))
                    DeliverDeferredBeltWithdrawal(s, q, item, bubble);
            }
        }

        private void DeliverDeferredBeltWithdrawal(WorldClientSession s, DeferredBeltWithdrawal q, ItemRecord item, ActiveBubble bubble)
        {
            if (!q.IsCurrent(s, ClockMs) || !OwnsCanonicalBeltSlot(s, item) ||
                !IsItemInBubbleScope(item, bubble) || IsManagedCarrierItem((int)item.ItemId)) return;
            void Deliver(byte[] payload) => OnPacketReceived(s.SessionId, PeerExt.InteractiveChannel,
                DeliveryMethod.ReliableOrdered, MsgType.ItemRequest, new ArraySegment<byte>(payload));
            Deliver(q.Withdrawal);
            if (q.Pickup != null) Deliver(q.Pickup);
            if (q.Drop != null) Deliver(q.Drop);
        }

        private bool OwnsCanonicalBeltSlot(WorldClientSession s, ItemRecord item) =>
            Database.Players.TryGetValue(s.PlayerId, out var player) && player.BeltItemIds != null &&
            item.SlotKey < player.BeltItemIds.Length && player.BeltItemIds[item.SlotKey] == item.ItemId;

        // The commit echo must precede the direct replica and stamped requests on
        // the same reliable channel. Re-enter normal dispatch, including custody,
        // restore, direction and authority checks. No uncorrelated late Drop.
        internal void FlushCommittedBeltWithdrawals(ActiveBubble bubble, PendingHandover transfer, VesselRecord vessel)
        {
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (!_sessionsByNetId.TryGetValue(netId, out var s)) continue;
                var q = s.BeltWithdrawal;
                if (q == null || q.Transfer != transfer.HandoverId) continue;
                s.BeltWithdrawal = null;
                if (!Database.Items.TryGetValue(q.ItemId, out var item) || !q.Matches(transfer, vessel, item)) continue;
                DeliverDeferredBeltWithdrawal(s, q, item, bubble);
            }
        }
    }
}
