using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One original release per canonical hand, not a generic gameplay command queue.
    internal sealed class LeaderlessShoreRelease
    {
        internal ItemRecord Item;
        internal uint Revision, Lifecycle, Subscription, Bubble, Epoch, Request;
        internal long Joined, Received, LastMutation, Tick;
        internal Vector3 Pos;
        internal byte Slot;
        internal byte[] Withdrawal, Pickup, Drop;
        internal const long MaxAgeMs = 10000;
    }

    public sealed partial class WorldServerHost
    {
        private bool CanResumeShoreCustody(WorldClientSession s, ActiveBubble b, ItemRecord item, Vector3 pos) =>
            IsPlayingHandScope(s, b) && b.MemberNetIds.Contains(s.NetId) && !s.ScopedResnapshotSent &&
            s.PendingTeleportVesselId == Guid.Empty && (s.AboardBoatIndex == 0 || s.AboardBoatIndex == ushort.MaxValue) &&
            item != null && item.ItemId != 0 && item.IsSold && !item.Nailed &&
            item.HolderPlayerId == s.PlayerId && (item.Placement == ItemPlacementKind.PlayerHand ||
                item.Placement == ItemPlacementKind.PlayerBelt && OwnsCanonicalBeltSlot(s,item)) &&
            item.VesselId == Guid.Empty && item.ParentItemId == 0 && item.NativeSocket == NativeSocketKind.None &&
            !IsManagedCarrierItem((int)item.ItemId) && !BlocksNativeLampPlacement(item.ItemId) &&
            !IsDeckAuthorityPending(0, item.ItemId) &&
            (pos - s.Routing.RealPos).sqrMagnitude <= PublicHandShoreRadius * PublicHandShoreRadius;

        private static bool NextBeltCompanion(LeaderlessShoreRelease q, ItemRequestMsg m) =>
            q.Withdrawal != null && q.Drop == null && (q.Pickup == null ? ItemAction.Pickup : ItemAction.Drop) == m.Action &&
            m.RequestId == (q.Request == uint.MaxValue ? 1u : q.Request + 1u) && m.Tick >= q.Tick;

        private static void SupersedeLeaderlessShoreRelease(WorldClientSession s, ItemRequestMsg m)
        {
            if (s.LeaderlessShoreDrops == null || m.InstanceId <= 0 ||
                m.Action == ItemAction.Pose || m.Action == ItemAction.AltHeld) return;
            for (int i = s.LeaderlessShoreDrops.Count - 1; i >= 0; --i)
            {
                var old = s.LeaderlessShoreDrops[i];
                if (old.Item.ItemId == (uint)m.InstanceId && old.Request != m.RequestId && !NextBeltCompanion(old,m))
                    s.LeaderlessShoreDrops.RemoveAt(i);
            }
        }

        private bool ShoreSnapshotCurrent(WorldClientSession s, ActiveBubble b, LeaderlessShoreRelease q, long now) =>
            q.Bubble == b.BubbleId && now >= q.Received && now - q.Received < LeaderlessShoreRelease.MaxAgeMs &&
            q.Subscription == s.SubscriptionId && q.Joined == s.JoinedPlayingAtMs &&
            Database.Items.TryGetValue(q.Item.ItemId, out var item) && ReferenceEquals(q.Item,item) &&
            q.Revision == item.ItemRevision && q.Lifecycle == item.LifecycleRevision && q.LastMutation == item.LastTickUtcMs &&
            (q.Withdrawal == null ? item.Placement == ItemPlacementKind.PlayerHand :
                item.Placement == ItemPlacementKind.PlayerBelt && q.Slot == item.SlotKey) &&
            CanResumeShoreCustody(s,b,item,q.Pos);

        private void ObserveLeaderlessShoreRelease(WorldClientSession s, ActiveBubble b, ItemRecord item, ItemRequestMsg m,
            ArraySegment<byte> wire, byte channel, DeliveryMethod method)
        {
            if (b.LeaderNetId != 0 || s.Routing.IsBubbleLeader || method != DeliveryMethod.ReliableOrdered ||
                channel != PeerExt.InteractiveChannel || wire.Count > 4096 ||
                !m.IsInteraction || m.RequestId == 0 || !m.Sold || m.Nailed || m.Attached ||
                m.Frame != CoordFrame.World || (m.BoatIndex != 0 && m.BoatIndex != ushort.MaxValue) ||
                m.CrateId != 0 || m.CargoPort >= 0 || m.InventorySlot != -1 ||
                !IsFinite(m.Pos) || !IsFinite(m.Rot) || !IsFinite(m.Vel) ||
                (m.KnownRevision != 0 && m.KnownRevision != item.ItemRevision) ||
                !CanResumeShoreCustody(s,b,item,m.Pos)) return;

            var drops = s.LeaderlessShoreDrops ??= new List<LeaderlessShoreRelease>(2);
            long now = ClockMs;
            LeaderlessShoreRelease q = null;
            for (int i=drops.Count-1; i>=0; --i)
            {
                var old=drops[i];
                if (old.Item.ItemId == item.ItemId && old.Request == m.RequestId) return; // duplicates never refresh TTL
                if (now-old.Received >= LeaderlessShoreRelease.MaxAgeMs) { drops.RemoveAt(i); continue; }
                if (old.Item.ItemId == item.ItemId) q=old;
            }
            if (q != null)
            {
                if (q.Epoch != b.BubbleEpoch || !ShoreSnapshotCurrent(s,b,q,now) || !NextBeltCompanion(q,m)) return;
            }
            else
            {
                if (drops.Count >= MaxPublicHandSamplesPerSession ||
                    (item.Placement == ItemPlacementKind.PlayerBelt ? ItemAction.Inventory : ItemAction.Drop) != m.Action)
                    return;
                q=new LeaderlessShoreRelease { Item=item, Revision=item.ItemRevision, Lifecycle=item.LifecycleRevision,
                    LastMutation=item.LastTickUtcMs, Slot=item.SlotKey, Subscription=s.SubscriptionId, Joined=s.JoinedPlayingAtMs,
                    Bubble=b.BubbleId, Epoch=b.BubbleEpoch, Received=now };
                drops.Add(q);
            }
            var copy=new byte[wire.Count]; // LiteNetLib recycles its input buffer.
            Buffer.BlockCopy(wire.Array,wire.Offset,copy,0,copy.Length);
            if (m.Action==ItemAction.Inventory) q.Withdrawal=copy;
            else if (m.Action==ItemAction.Pickup) q.Pickup=copy;
            else q.Drop=copy;
            q.Request=m.RequestId; q.Tick=m.Tick; q.Pos=m.Pos;
        }

        // All assignments and the elected simulator's hand seeds precede its release(s) on the same
        // ordered channel. A roster change keeps the epoch and the wait; an elected leader moves it by one.
        internal void FlushLeaderlessShoreReleases(ActiveBubble bubble)
        {
            foreach (var member in bubble.MemberNetIds)
            {
                if (!_sessionsByNetId.TryGetValue(member,out var s) || s.LeaderlessShoreDrops == null) continue;
                var drops=s.LeaderlessShoreDrops;
                for (int i=0; i<drops.Count;)
                {
                    var q=drops[i];
                    bool valid=(q.Epoch==bubble.BubbleEpoch || unchecked(q.Epoch+1u)==bubble.BubbleEpoch) && ShoreSnapshotCurrent(s,bubble,q,ClockMs);
                    if (valid && bubble.LeaderNetId==0) { q.Epoch=bubble.BubbleEpoch; ++i; continue; }
                    drops.RemoveAt(i);
                    if (!valid || q.Drop==null || !_sessionsByNetId.TryGetValue(bubble.LeaderNetId,out var leader) ||
                        !leader.Routing.IsBubbleLeader || !IsPlayingHandScope(leader,bubble)) continue;
                    void Deliver(byte[] bytes)
                    {
                        if (bytes==null) return;
                        var payload=new ArraySegment<byte>(bytes);
                        if (leader!=s) // Re-enter normal custody, direct belt restore, routing and domain hooks.
                            OnPacketReceived(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,MsgType.ItemRequest,payload);
                        else // Only an elected holder with the exact native release witness may consume this self stamp.
                            _transport.SendRawEnvelope(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                                bubble.BubbleId,bubble.BubbleEpoch,s.NetId,MsgType.ItemRequest,payload);
                    }
                    Deliver(q.Withdrawal); Deliver(q.Pickup); Deliver(q.Drop);
                }
            }
        }
    }
}
