using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;


namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // This is a public display bit, not an item mutation. Close is the implicit default.
        // No physics, economic fields, content, reader identity or chat text are retained.
        private sealed class OpenGroundScroll
        {
            internal ItemRecord Row;
            internal uint Life, Revision;
            internal Guid OpenerStamp;
            internal bool Matches(ItemRecord current) => ReferenceEquals(Row, current) &&
                Life == current.LifecycleRevision && Revision == current.ItemRevision;
        }
        private readonly Dictionary<uint, OpenGroundScroll> _openGroundScrolls = new Dictionary<uint, OpenGroundScroll>();
        private long _scrollPresentationSerial = 1;

        private static readonly ItemDetails ClosedScrollDetails = new ItemDetails { HasScroll = true };
        private static readonly ItemDetails OpenScrollDetails = new ItemDetails { HasScroll = true, ScrollOpen = true };

        private static bool IsFreeGroundScroll(ItemRecord row) =>
            row != null && row.IsSold && !row.Nailed && row.ParentItemId == 0 && row.HolderPlayerId == Guid.Empty &&
            row.NativeSocket == NativeSocketKind.None && !row.NativeWall.HasValue && !HasNonWorldSceneMetadata(row.SceneKey) &&
            (row.Placement == ItemPlacementKind.WorldShore && row.VesselId == Guid.Empty ||
             row.Placement == ItemPlacementKind.VesselDeck && row.VesselId != Guid.Empty);

        private WorldContentCatalog _scrollPresentationCatalog;
        private WorldContentCatalog.Product _scrollPresentationProduct;

        private bool TryGroundScrollProduct(int prefab, out WorldContentCatalog.Product product)
        {
            // A headless server cannot inspect a Unity ShipItemScroll. Bind to the exact pinned Herald
            // product, not just a reported HasScroll flag or the current local prefab number.
            if (!ReferenceEquals(_scrollPresentationCatalog, _worldContent))
            {
                _scrollPresentationCatalog = _worldContent;
                _scrollPresentationProduct = null;
                if (_worldContent != null)
                    foreach (var p in _worldContent.Prefabs.Values)
                        if (IsPreferredHeraldStarter(p) && p.Kind == WorldContentCatalog.ProductKind.SingleItem &&
                            p.Box == p.Unit && p.Capacity == 1) { _scrollPresentationProduct = p; break; }
            }
            product = _scrollPresentationProduct;
            return product != null && (prefab == 0 || product.Box == prefab);
        }

        private bool IsScrollPeer(WorldClientSession peer, ActiveBubble bubble, uint modId) =>
            peer != null && peer.Stage == PeerJoinStage.Playing && peer.SupportsWorldContentScrollPresentation &&
            peer.Routing.BubbleId == bubble.BubbleId && peer.Routing.BubbleEpoch == bubble.BubbleEpoch &&
            bubble.MemberNetIds.Contains(peer.NetId) && UsesWorldContentCatalog(peer, modId);

        private bool CanProjectScroll(ActiveBubble bubble, uint modId) =>
            bubble != null && bubble.LeaderNetId != 0 && _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) &&
            leader.Routing.IsBubbleLeader && IsScrollPeer(leader, bubble, modId);

        private void HandleGroundScrollIntent(WorldClientSession actor, byte channel, DeliveryMethod method, ItemRequestMsg m)
        {
            if (channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered ||
                !m.IsInteraction || m.RequestId == 0 || m.InstanceId <= 0 || m.PrefabIndex <= 0 || m.KnownRevision == 0 ||
                m.Details == null || !(m.Details.ScrollOpen ? OpenScrollDetails : ClosedScrollDetails).Equals(m.Details) ||
                m.Extras.Length != 0 || !actor.SupportsWorldContentScrollPresentation ||
                !TryGroundScrollProduct(m.PrefabIndex, out var product) ||
                !Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId, out var bubble)) return;

            uint modId = product.Mod.Registration.ModId;
            if (actor.PendingTeleportVesselId != Guid.Empty || !IsScrollPeer(actor, bubble, modId) || !CanProjectScroll(bubble, modId) ||
                !Database.Items.TryGetValue((uint)m.InstanceId, out var row) || !IsFreeGroundScroll(row) ||
                row.PrefabIndex != m.PrefabIndex || !IsItemInBubbleScope(row, bubble) ||
                IsDeckAuthorityPending(itemId: row.ItemId)) return;
            bool open = _openGroundScrolls.TryGetValue(row.ItemId, out var state) && state.Matches(row);
            bool invalidated = !open && state != null && _openGroundScrolls.Remove(row.ItemId);
            if (invalidated) MirrorRetirePhysical(row.ItemId);

            // Never use the request's pose, frame, holder, amount, health or other instrument fields.
            // Rejection alone acknowledges unchanged state. An invalidated open lease, however, has
            // canonically CLOSED and must advance the sequence for all viewers, even on a rejected intent.
            bool fresh = actor.LastScrollPresentationRequest == 0 ||
                unchecked((int)(m.RequestId - actor.LastScrollPresentationRequest)) > 0;
            if (fresh) actor.LastScrollPresentationRequest = m.RequestId;
            // Native pointer and desk reach belong to the trusted client's current Unity frame.
            // Rechecking 3.2 m against delayed/unreliable player poses would reject valid clicks;
            // current authenticated item/route/custody scope is the authority boundary.
            if (!fresh || unchecked((uint)m.CrateId) != bubble.BubbleId || m.CargoIndex != -1 ||
                m.Tick != bubble.BubbleEpoch || m.KnownRevision != row.ItemRevision || open == m.Details.ScrollOpen)
            {
                if (invalidated)
                {
                    ++_scrollPresentationSerial;
                    PublishGroundScroll(bubble, modId, row, false, actor, m.RequestId);
                }
                else SendGroundScroll(actor, bubble, row, open, m.RequestId);
                return;
            }
            if (m.Details.ScrollOpen)
                _openGroundScrolls[row.ItemId] = new OpenGroundScroll { Row=row, Life=row.LifecycleRevision, Revision=row.ItemRevision, OpenerStamp=actor.MirrorSessionStamp };
            else { _openGroundScrolls.Remove(row.ItemId); MirrorRetirePhysical(row.ItemId); }
            ++_scrollPresentationSerial;
            PublishGroundScroll(bubble, modId, row, m.Details.ScrollOpen, actor, m.RequestId);
        }

        private void SendGroundScroll(WorldClientSession peer, ActiveBubble bubble, ItemRecord row, bool open, uint requestId)
        {
            // For this action alone CrateId + CargoIndex are an assignment stamp, never physical fields.
            _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new ItemRequestMsg { Action=ItemAction.ScrollPresentation, InstanceId=(int)row.ItemId, PrefabIndex=row.PrefabIndex,
                    KnownRevision=row.ItemRevision, Tick=_scrollPresentationSerial, RequestId=requestId, Sold=true,
                    CrateId=unchecked((int)bubble.BubbleId), CargoIndex=unchecked((int)bubble.BubbleEpoch),
                    Details=new ItemDetails { HasScroll=true, ScrollOpen=open } });
        }

        private void PublishGroundScroll(ActiveBubble bubble, uint modId, ItemRecord row, bool open,
            WorldClientSession requester = null, uint requestId = 0)
        {
            foreach (uint net in bubble.MemberNetIds)
                if (_sessionsByNetId.TryGetValue(net, out var peer) && IsScrollPeer(peer, bubble, modId))
                    SendGroundScroll(peer, bubble, row, open, ReferenceEquals(peer, requester) ? requestId : 0u);
        }

        // Called only after an authoritative ItemState committed. A hand/belt, private storage,
        // fixture, different row or incarnation ends the old floor display, including at the same item revision.
        private void ObserveGroundScrollPlacement(ItemRecord row, uint beforeRevision, ActiveBubble bubble)
        {
            MirrorObservePlacement(row);
            if (_openGroundScrolls.Count == 0 || !_openGroundScrolls.TryGetValue(row.ItemId, out var state)) return;
            bool keep = ReferenceEquals(state.Row, row) && state.Life == row.LifecycleRevision &&
                state.Revision == beforeRevision && IsFreeGroundScroll(row);
            if (keep && state.Revision == row.ItemRevision) return;
            if (keep) state.Revision = row.ItemRevision;
            else { _openGroundScrolls.Remove(row.ItemId); MirrorRetirePhysical(row.ItemId); }
            ++_scrollPresentationSerial;
            if (TryGroundScrollProduct(row.PrefabIndex, out var product) && CanProjectScroll(bubble, product.Mod.Registration.ModId))
                PublishGroundScroll(bubble, product.Mod.Registration.ModId, row, keep);
        }

        // A distant/lazy native item can materialize after the receiver's finite bootstrap buffer expired.
        // Follow only the authoritative spawn of THIS loose row, without modifying its snapshot or its pose.
        private void ReplayMaterializedGroundScroll(WorldClientSession peer, SpawnObjectMsg snapshot)
        {
            if (!peer.SupportsWorldContentScrollPresentation ||
                !snapshot.IsSnapshot || snapshot.Kind != (byte)NetObjKind.Item || snapshot.InstanceId <= 0 ||
                snapshot.HolderNetId != 0 || snapshot.InventorySlot >= 0 || snapshot.CrateId != 0 ||
                snapshot.CargoPort >= 0 || snapshot.Nailed || !snapshot.Sold ||
                !TryGroundScrollProduct(snapshot.PrefabIndex, out var product) ||
                !Database.Items.TryGetValue((uint)snapshot.InstanceId, out var row) ||
                row.PrefabIndex != snapshot.PrefabIndex || row.ItemRevision != snapshot.Revision ||
                !IsFreeGroundScroll(row) ||
                !Clusterer.CurrentBubbles.TryGetValue(peer.Routing.BubbleId, out var bubble)) return;
            uint modId = product.Mod.Registration.ModId;
            if (!IsScrollPeer(peer, bubble, modId) || !CanProjectScroll(bubble, modId) || !IsItemInBubbleScope(row, bubble)) return;

            // Reacquiring an exact free replica is a new presentation observation even on the same
            // route. Reassert CLOSED as well as OPEN; a retained native entry may have missed a close.
            bool open = _openGroundScrolls.TryGetValue(row.ItemId, out var state) && state.Matches(row);
            ++_scrollPresentationSerial;
            if (!open && state != null && _openGroundScrolls.Remove(row.ItemId))
                PublishGroundScroll(bubble, modId, row, false);
            else SendGroundScroll(peer, bubble, row, open, 0u);
        }

        // Re-seed after every changed assignment, including an epoch change in the same bubble, and on Playing.
        // Never ship the optional action to a legacy peer. With a legacy/missing leader clients keep the
        // new route closed; an open row can be replayed again on a later compatible lease in this world session.
        private void ReplayGroundScrolls(WorldClientSession peer, ActiveBubble bubble)
        {
            if (!peer.SupportsWorldContentScrollPresentation || !TryGroundScrollProduct(0, out var supported)) return;
            uint modId = supported.Mod.Registration.ModId;
            if (!IsScrollPeer(peer, bubble, modId)) return;
            bool enabled = CanProjectScroll(bubble, modId);
            // Zero ID, no HasScroll: enable/disable ONLY this exact assignment. Old observers get nothing;
            // compatible observers of an old simulator keep local desk reading without sending a new intent.
            _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new ItemRequestMsg { Action=ItemAction.ScrollPresentation, Tick=++_scrollPresentationSerial,
                    CrateId=unchecked((int)bubble.BubbleId), CargoIndex=unchecked((int)bubble.BubbleEpoch),
                    Details=new ItemDetails { ScrollOpen=enabled } });
            if (!enabled || _openGroundScrolls.Count == 0) return;
            List<uint> expired = null;
            foreach (var kv in _openGroundScrolls)
            {
                if (!Database.Items.TryGetValue(kv.Key, out var row) || !kv.Value.Matches(row) || !IsFreeGroundScroll(row))
                { (expired ?? (expired = new List<uint>())).Add(kv.Key); continue; }
                if (row.PrefabIndex == supported.Box && IsItemInBubbleScope(row, bubble))
                    SendGroundScroll(peer, bubble, row, true, 0u);
            }
            if (expired != null) foreach (uint id in expired) _openGroundScrolls.Remove(id);
        }
    }
}
