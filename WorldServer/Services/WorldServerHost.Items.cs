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
        // A leader assignment is not deck authority until the handover commits.
        // Match both the current anchor and the requested one, including nested
        // crates. A hand/belt row is player custody, not deck membership.
        private bool IsDeckAuthorityPending(ushort boatIndex = 0, uint itemId = 0, uint parentId = 0)
        {
            if (Handovers.ActiveCount == 0 && !RequiresScopedAuthorityV1) return false;
            if (ScopedDeckAssignmentPending(boatIndex)) return true;
            return HasPendingDeckAnchor(itemId) || HasPendingDeckAnchor(parentId);
        }

        private bool HasPendingDeckAnchor(uint itemId)
        {
            for (int depth = 0; itemId != 0 && depth < 8; depth++)
            {
                if (!Database.Items.TryGetValue(itemId, out var item) || item == null ||
                    item.Placement == ItemPlacementKind.PlayerHand || item.Placement == ItemPlacementKind.PlayerBelt)
                    return false;
                if (item.ParentItemId != 0)
                {
                    itemId = item.ParentItemId;
                    continue;
                }
                return (item.Placement == ItemPlacementKind.VesselDeck || item.Placement == ItemPlacementKind.Container ||
                        item.Placement == ItemPlacementKind.Fixture) &&
                    Database.Vessels.TryGetValue(item.VesselId, out var vessel) &&
                    ScopedDeckAssignmentPending(vessel.BoatIndex);
            }
            return false;
        }

        private bool IsHandoverItemState(ItemStateMsg state) =>
            IsDeckAuthorityPending(state.Frame == CoordFrame.Boat ? state.BoatIndex : (ushort)0,
                (uint)Math.Max(0, state.InstanceId), (uint)Math.Max(0, state.CrateId));

        private bool IsItemInBubbleScope(ItemRecord rec, ActiveBubble bubble)
        {
            if (rec == null || bubble == null)
                return rec == null;
            if (rec.Placement == ItemPlacementKind.Tombstone || Database.IsItemAnchoredToStoredVessel(rec))
                return false;
            ItemRecord cur = rec;
            var visited = new HashSet<uint>();
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (!Database.AllowsPrefab(cur.PrefabIndex) || PrefabAuthority.Hidden.Contains(cur.ItemId)) return false;
                if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt)
                {
                    if (cur.HolderPlayerId == Guid.Empty)
                        return false;
                    if (!_onlineSessionByPlayerId.TryGetValue(cur.HolderPlayerId, out uint hsId) ||
                        !_sessionsById.TryGetValue(hsId, out WorldClientSession hs) ||
                        hs.Stage != PeerJoinStage.Playing ||
                        hs.Routing.BubbleId != bubble.BubbleId ||
                        !bubble.MemberNetIds.Contains(hs.NetId))
                        return false;
                    return true;
                }
                if (cur.ParentItemId != 0u &&
                    visited.Add(cur.ItemId) &&
                    Database.Items.TryGetValue(cur.ParentItemId, out ItemRecord parent) &&
                    parent != null)
                {
                    cur = parent;
                    continue;
                }
                if (cur.VesselId != Guid.Empty &&
                    (cur.Placement == ItemPlacementKind.VesselDeck ||
                     cur.Placement == ItemPlacementKind.Container ||
                     cur.Placement == ItemPlacementKind.Fixture))
                {
                    return Database.Vessels.TryGetValue(cur.VesselId, out VesselRecord cv) &&
                           cv != null &&
                           cv.AssignedBubbleId == bubble.BubbleId &&
                           bubble.SimulatedBoatIndices.Contains(cv.BoatIndex);
                }
                if (HasNonWorldSceneMetadata(cur.SceneKey))
                {
                    if (TryExtractCargoInventorySlot(cur.SceneKey, out int invSlot) && invSlot >= 100)
                    {
                        // CargoCarrier.portIndex addresses the native cart array, not the market catalog.
                        // Both live storage and vanilla imports retain the cart item's shore pose.
                        // Never give an unlocated cart to the leader of an unrelated market.
                        return TryGetCargoCarrierShoreAnchor(cur, out Vector3 cartPos) &&
                               IsWorldPosNearBubble(cartPos, bubble, 4500f);
                    }
                    return true;
                }
                Vector3 shorePos = cur.LocalPos != Vector3.zero ? cur.LocalPos : cur.LastConfirmedPos;
                return IsWorldPosNearBubble(shorePos, bubble, 4500f);
            }
            return false;
        }

        internal static bool TryGetCargoCarrierShoreAnchor(ItemRecord item, out Vector3 cartPos)
        {
            cartPos = Vector3.zero;
            if (item == null || item.Placement != ItemPlacementKind.WorldShore)
                return false;

            static bool IsParentRelative(string key) =>
                !string.IsNullOrEmpty(key) && key.IndexOf("parent:", StringComparison.Ordinal) >= 0;
            static bool IsKnown(Vector3 pos) => pos != Vector3.zero && IsReasonablePos(pos);

            if (!IsParentRelative(item.SceneKey) && IsKnown(item.LocalPos))
            {
                cartPos = item.LocalPos;
                return true;
            }
            if (item.LastConfirmedKind == SupportAnchorKind.Shore &&
                !IsParentRelative(item.LastConfirmedSceneKey) && IsKnown(item.LastConfirmedPos))
            {
                cartPos = item.LastConfirmedPos;
                return true;
            }
            return false;
        }

        private bool IsWorldPosNearBubble(Vector3 realPos, ActiveBubble bubble, float maxDistMeters)
        {
            if (bubble == null || !IsFinite(realPos))
                return false;
            float maxDistSq = maxDistMeters * maxDistMeters;
            if ((realPos - bubble.Centroid).sqrMagnitude <= maxDistSq)
                return true;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession ms) &&
                    ms != null &&
                    (realPos - ms.Routing.RealPos).sqrMagnitude <= maxDistSq)
                    return true;
            }
            for (int i = 0; i < bubble.SimulatedBoatIndices.Count; i++)
            {
                if (Database.TryGetVesselByBoatIndex(bubble.SimulatedBoatIndices[i], out VesselRecord bv) &&
                    bv != null &&
                    (realPos - bv.RealPos).sqrMagnitude <= maxDistSq)
                    return true;
            }
            return false;
        }

        private WorldClientSession FindSessionAboardBoat(ushort boatIndex, Guid vesselId, uint excludeSessionId = 0u)
        {
            foreach (var ps in _sessionsById.Values)
            {
                if (ps == null || ps.SessionId == excludeSessionId) continue;
                if (ps.Stage != PeerJoinStage.Playing && ps.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                if (ps.AboardBoatIndex == boatIndex)
                    return ps;
                if (vesselId != Guid.Empty &&
                    ps.PlayerId != Guid.Empty &&
                    Database.Players.TryGetValue(ps.PlayerId, out PlayerRecord spr) &&
                    spr != null &&
                    spr.SupportKind == SupportAnchorKind.Vessel &&
                    spr.SupportVesselId == vesselId)
                    return ps;
            }
            return null;
        }

        private void PublishItemUpdate(INetMessage message)
        {
            // Catch-up overflow can disconnect a peer during enumeration.
            foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (message is VesselLifecycleStateMsg notice)
                {
                    DeliverVesselLifecycle(peer, notice);
                    continue;
                }
                TrackEvictedLiveItem(peer, message);
                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                    _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, message);
                else if (peer.Stage == PeerJoinStage.LoadingBootstrap)
                    EnqueueCatchUp(peer, PeerExt.InteractiveChannel, message);
            }
        }

        private void PublishOwnership(ItemRecord item)
        {
            PublishItemUpdate(BuildOwnershipMessage(item));
        }

        private ItemOwnershipMsg BuildOwnershipMessage(ItemRecord item) => new ItemOwnershipMsg
        {
            ItemId = item.ItemId,
            Mode = (byte)item.AccessMode,
            Owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId,
            MissionIndex = LegacyMissionCargoFence.ProjectSlot(Database, item),
        };

        internal void PublishScopedPluginItemSpawn(ItemRecord item, VesselRecord vessel, SpawnObjectMsg spawn)
        {
            if (item == null || spawn == null) return;
            var ownership = BuildOwnershipMessage(item);
            void SendVisible(WorldClientSession peer)
            {
                if (CargoCarrierOwnership.IsVisibleTo(Database, item, peer.PlayerId))
                    SendItemMessageToPeer(peer, spawn, ownership);
            }

            if (vessel != null)
            {
                Replication.SendToVesselBubbleOrQueue(
                    vessel,
                    SendVisible,
                    parkedId => _pendingRestoredVesselItems.Add(parkedId),
                    includeJoiningPeers: true);
                return;
            }

            // A nested pose is local to the container. Route by the shore support
            // while keeping the original pose and parent in the spawn.
            var root = item;
            for (int depth = 1; root.ParentItemId != 0; depth++)
                if (depth >= 8 || !Database.Items.TryGetValue(root.ParentItemId, out root) ||
                    root == null || root.Placement == ItemPlacementKind.Tombstone) return;
            Vector3 origin = TryGetCargoCarrierShoreAnchor(root, out var anchor) ? anchor : root.LocalPos;
            Replication.SendWithinHorizontalRadius(
                origin,
                ScopedReplicationService.DefaultShoreItemRadiusMeters,
                SendVisible,
                includeJoiningPeers: true);
        }

        private static void MarkPeerEvictedLiveItem(WorldClientSession peer, uint itemId)
        {
            if (peer == null || itemId == 0u) return;
            (peer.EvictedLiveItems ?? (peer.EvictedLiveItems = new HashSet<uint>())).Add(itemId);
        }

        private void NoteCartProjection(WorldClientSession peer, uint id)
        {
            if (peer == null || id == 0u || !Database.Items.TryGetValue(id, out var item) ||
                item == null || item.Placement == ItemPlacementKind.Tombstone) return;
            var known = peer.CartProjectionItems ?? (peer.CartProjectionItems = new HashSet<uint>());
            if (known.Contains(id)) return;
            if (known.Count >= WorldDatabase.MaxStoredItemRecords)
                known.RemoveWhere(k => !Database.Items.TryGetValue(k, out var row) ||
                    row == null || row.Placement == ItemPlacementKind.Tombstone);
            if (known.Count < WorldDatabase.MaxStoredItemRecords) known.Add(id);
        }

        // Match RelayRouter's successful, normal item delivery audience. The
        // sender has the native copy already; all other recipients were sent
        // that identity. Missing earlier copies do not expand the live route.
        private void NoteCartProjectionInBubble(ActiveBubble bubble, WorldClientSession sender, uint id, bool stamped)
        {
            NoteCartProjection(sender, id);
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (netId == sender.NetId || !_sessionsByNetId.TryGetValue(netId, out var peer) ||
                    !peer.Routing.IsPlaying || peer.Routing.BubbleId != bubble.BubbleId ||
                    (stamped && peer.Routing.SupportsScopedItemStreams && peer.Routing.BubbleEpoch != bubble.BubbleEpoch)) continue;
                NoteCartProjection(peer, id);
            }
        }

        // The client keeps a tombstone for every removal. If the row is still live, only an explicit
        // server restore can bring the item back to this peer.
        private void TrackEvictedLiveItem(WorldClientSession peer, INetMessage message)
        {
            if (!(message is DespawnObjectMsg removal) || removal.Kind != (byte)NetObjKind.Item || removal.InstanceId <= 0 ||
                (peer.Stage != PeerJoinStage.Playing && peer.Stage != PeerJoinStage.WaitingCatchUpAck &&
                 peer.Stage != PeerJoinStage.LoadingBootstrap)) return;
            uint id = (uint)removal.InstanceId;
            peer.CartProjectionItems?.Remove(id);
            peer.RestoredCartReplicas?.Remove(id);
            if (Database.Items.TryGetValue(id, out var item) && item != null && item.Placement != ItemPlacementKind.Tombstone)
                MarkPeerEvictedLiveItem(peer, id);
            else
                ClearPeerEvictedLiveItem(peer, id);
        }

        private static void ClearPeerEvictedLiveItem(WorldClientSession peer, uint itemId)
        {
            if (peer?.EvictedLiveItems != null && itemId != 0u)
                peer.EvictedLiveItems.Remove(itemId);
        }

        private void ClearAllPeersEvictedLiveItem(uint itemId)
        {
            if (itemId == 0u) return;
            foreach (var peer in _sessionsById.Values)
            {
                peer.EvictedLiveItems?.Remove(itemId);
                peer.RestoredCartReplicas?.Remove(itemId);
                if (!Database.Items.TryGetValue(itemId, out var item) || item == null || item.Placement == ItemPlacementKind.Tombstone)
                    peer.CartProjectionItems?.Remove(itemId);
            }
        }

        private static bool IsRevivableNonCustodyPlacement(ItemRecord item) =>
            item != null &&
            (item.Placement == ItemPlacementKind.WorldShore ||
             item.Placement == ItemPlacementKind.VesselDeck ||
             item.Placement == ItemPlacementKind.Container ||
             item.Placement == ItemPlacementKind.Fixture);

        private bool TryReviveEvictedItemForPeer(WorldClientSession peer, ItemRecord item, VesselRecord vessel)
        {
            if (peer?.EvictedLiveItems == null || !IsRevivableNonCustodyPlacement(item) ||
                PrefabAuthority.Hidden.Contains(item.ItemId) || !Database.AllowsPrefab(item.PrefabIndex) ||
                peer.Stage != PeerJoinStage.Playing || !peer.EvictedLiveItems.Contains(item.ItemId))
                return false;
            if (vessel != null && (vessel.IsStored || !Database.IsItemAttachedToVessel(item, vessel.VesselId)))
                return false;
            if (vessel == null && item.Placement == ItemPlacementKind.VesselDeck)
                return false;
            peer.EvictedLiveItems.Remove(item.ItemId);
            var spawn = BuildDirectItemSpawnMsg(item, vessel);
            spawn.Tick = Database.ServerTick;
            SendItemMessageToPeer(peer, spawn, BuildOwnershipMessage(item));
            return true;
        }

        private void ReviveEvictedVesselItemsForPeer(WorldClientSession peer, Guid vesselId)
        {
            if (peer?.EvictedLiveItems == null || peer.EvictedLiveItems.Count == 0 ||
                peer.Stage != PeerJoinStage.Playing || vesselId == Guid.Empty ||
                !Database.Vessels.TryGetValue(vesselId, out VesselRecord vessel) ||
                vessel == null || vessel.IsStored)
                return;
            // Parent-first traversal restores evicted containers before their children
            // and covers nested items as well as deck items past VesselManifestDto.MaxItems.
            var ordered = CollectRestoredVesselItemsParentFirst(Database, vesselId);
            for (int i = 0; i < ordered.Count; i++)
            {
                uint id = ordered[i];
                if (!peer.EvictedLiveItems.Contains(id)) continue;
                if (Database.Items.TryGetValue(id, out ItemRecord item))
                    TryReviveEvictedItemForPeer(peer, item, vessel);
                if (peer.EvictedLiveItems.Count == 0) break;
            }
        }

        private struct EvictedRevival
        {
            internal ItemRecord Item;
            internal VesselRecord Vessel;
            internal int Depth;
        }

        // A boat already named by an earlier prewarm, or already in this bubble, gets no new manifest.
        // Restore everything the peer can see on each step instead of relying on an entry event.
        private void PumpEvictedLiveItems()
        {
            foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                var evicted = peer.EvictedLiveItems;
                if (evicted == null || evicted.Count == 0 || peer.Stage != PeerJoinStage.Playing ||
                    !Clusterer.CurrentBubbles.TryGetValue(peer.Routing.BubbleId, out var bubble) ||
                    !bubble.MemberNetIds.Contains(peer.NetId)) continue;
                List<uint> retired = null;
                List<EvictedRevival> ready = null;
                foreach (uint id in evicted)
                {
                    if (!Database.Items.TryGetValue(id, out var item) || item == null ||
                        item.Placement == ItemPlacementKind.Tombstone)
                        (retired ?? (retired = new List<uint>())).Add(id);
                    else if (TryResolveEvictedRevival(peer, bubble, item, out var revival))
                        (ready ?? (ready = new List<EvictedRevival>())).Add(revival);
                }
                if (retired != null) foreach (uint id in retired) evicted.Remove(id);
                if (ready == null) continue;
                ready.Sort((a, b) => a.Depth != b.Depth ? a.Depth.CompareTo(b.Depth) : a.Item.ItemId.CompareTo(b.Item.ItemId));
                foreach (var revival in ready) TryReviveEvictedItemForPeer(peer, revival.Item, revival.Vessel);
            }
        }

        private bool TryResolveEvictedRevival(WorldClientSession peer, ActiveBubble bubble, ItemRecord item, out EvictedRevival revival)
        {
            revival = new EvictedRevival { Item = item };
            var root = item;
            while (root.ParentItemId != 0u)
                if (++revival.Depth > 8 || !Database.Items.TryGetValue(root.ParentItemId, out root) || root == null) return false;
            if (!IsRevivableNonCustodyPlacement(root)) return false;
            if (root.Placement != ItemPlacementKind.WorldShore)
                return Database.Vessels.TryGetValue(root.VesselId, out revival.Vessel) && revival.Vessel != null && !revival.Vessel.IsStored &&
                    (bubble.SimulatedBoatIndices.Contains(revival.Vessel.BoatIndex) ||
                     bubble.PrewarmBoatIndices.Contains(revival.Vessel.BoatIndex) &&
                     _prewarmStateByNetId.TryGetValue(peer.NetId, out var pw) && pw.SentBoats.Contains(revival.Vessel.BoatIndex));
            if (HasSceneStorageParent(root.SceneKey) || !TryGetCargoCarrierShoreAnchor(root, out Vector3 pos)) return false;
            if (!CargoCarrierOwnership.IsVisibleTo(root, peer.PlayerId)) return false;
            float dx = peer.Routing.RealPos.x - pos.x, dz = peer.Routing.RealPos.z - pos.z;
            const float radius = ScopedReplicationService.DefaultShoreItemRadiusMeters;
            return dx * dx + dz * dz <= radius * radius;
        }

        // The leader must know the cargo and its owner before it receives the hand-in or drop on the same ordered
        // channel. A held item goes out as the holder's public hand (even for a newly joined leader without
        // eviction history), never as a loose world copy.
        private void SendMissionCargoIdentity(WorldClientSession leader, ActiveBubble bubble, ItemRecord item)
        {
            if (item.Placement == ItemPlacementKind.PlayerHand)
            {
                if (_onlineSessionByPlayerId.TryGetValue(item.HolderPlayerId, out uint sid) && sid != leader.SessionId &&
                    _sessionsById.TryGetValue(sid, out var holder) && holder.PublicHands != null)
                    foreach (var sample in holder.PublicHands)
                        if ((uint)sample.State.InstanceId == item.ItemId &&
                            TryBuildPublicHandSnapshot(bubble, holder, sample, out var hand, out var owner, allowStalePos: true))
                        {
                            SendItemMessageToPeer(leader, hand, owner);
                            return;
                        }
            }
            else if (leader.EvictedLiveItems?.Contains(item.ItemId) == true)
            {
                if (item.Placement == ItemPlacementKind.WorldShore)
                {
                    if (TryReviveEvictedItemForPeer(leader, item, null)) return;
                }
                else if (item.Placement == ItemPlacementKind.VesselDeck &&
                    Database.Vessels.TryGetValue(item.VesselId, out var vessel) && vessel != null &&
                    TryReviveEvictedItemForPeer(leader, item, vessel)) return;
            }
            if (item.AccessMode != ItemAccessMode.Public || LegacyMissionCargoFence.ProjectSlot(Database, item) >= 0)
                SendItemMessageToPeer(leader, BuildOwnershipMessage(item), null);
        }

        private void SendItemMessageToPeer(WorldClientSession peer, INetMessage first, INetMessage second)
        {
            if (first is SpawnObjectMsg added && added.Kind == (byte)NetObjKind.Item && added.InstanceId > 0)
            {
                if (!Database.AllowsPrefab(added.PrefabIndex) || PrefabAuthority.Hidden.Contains((uint)added.InstanceId)) return;
                if (peer.ScopedJoinItems != null) peer.ScopedJoinItems.Add((uint)added.InstanceId);
                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck ||
                    peer.Stage == PeerJoinStage.LoadingBootstrap)
                    NoteCartProjection(peer, (uint)added.InstanceId);
                if (added.IsBaselineItem && added.IsSnapshot || PublicHandSnapshot.IsSnapshot(added))
                    ClearPeerEvictedLiveItem(peer, (uint)added.InstanceId);
            }
            if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck ||
                peer.Stage == PeerJoinStage.LoadingBootstrap)
            {
                if (first is ItemStateMsg state && state.InstanceId > 0) NoteCartProjection(peer, (uint)state.InstanceId);
                if (first is CarrierPlacementMsg carrier && carrier.Item != null && carrier.Item.InstanceId > 0)
                    NoteCartProjection(peer, (uint)carrier.Item.InstanceId);
            }
            TrackEvictedLiveItem(peer, first);
            if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
            {
                _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, first);
                if (second != null)
                    _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, second);
                if (peer.Stage == PeerJoinStage.Playing && first is SpawnObjectMsg snapshot)
                    ReplayMaterializedGroundScroll(peer, snapshot);
            }
            else if (peer.Stage == PeerJoinStage.LoadingBootstrap)
            {
                EnqueueCatchUp(peer, PeerExt.InteractiveChannel, first);
                if (second != null)
                    EnqueueCatchUp(peer, PeerExt.InteractiveChannel, second);
            }
            if (peer.SupportsCargoStorageAge && first is SpawnObjectMsg spawn && spawn.CargoPort >= 0 &&
                Database.Items.TryGetValue((uint)spawn.InstanceId, out var item))
            {
                int carrier = CargoCarrierIndex(item);
                if (carrier >= 0) SendCargoAge(peer, new CargoStorageAgeMsg { Rows = new[] { CargoAgeRow(item, carrier) } });
            }
        }

        private void FlushPendingCargoChanges()
        {
            if (Economy.CancelledCargo.Count > 0)
            {
                for (int i = 0; i < Economy.CancelledCargo.Count; i++)
                {
                    uint id = Economy.CancelledCargo[i];
                    _liveMissionCargoItemIds.Remove(id);
                    ClearAllPeersEvictedLiveItem(id);
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)id });
                }
                Economy.CancelledCargo.Clear();
            }
            if (Economy.ReassignedCargo.Count > 0)
            {
                for (int i = 0; i < Economy.ReassignedCargo.Count; i++)
                    PublishOwnership(Economy.ReassignedCargo[i]);
                Economy.ReassignedCargo.Clear();
            }
        }

        // A replayed operation can predate an output's retirement. A late joiner
        // has no tombstone for it: Created would materialize it and Changed would
        // wait indefinitely. Keep the other outputs and all consumed inputs.
        private ArraySegment<byte> PrepareItemOperationRelay(ActiveBubble bubble, WorldClientSession leader,
            ItemOperationResultMsg result, ArraySegment<byte> original)
        {
            bool Retired(ItemStateMsg state) =>
                state.InstanceId > 0 && Database.Items.TryGetValue((uint)state.InstanceId, out var item) &&
                item.Placement == ItemPlacementKind.Tombstone;

            int created = 0, changed = 0;
            foreach (var row in result.Created)
                if (!Retired(row.State)) result.Created[created++] = row;
            foreach (var state in result.Changed)
                if (!Retired(state)) result.Changed[changed++] = state;

            bool filtered = created != result.Created.Length || changed != result.Changed.Length;
            if (filtered)
            {
                Array.Resize(ref result.Created, created);
                Array.Resize(ref result.Changed, changed);
            }

            // Evaluate surviving rows with the leader's original result status.
            InheritOperationOwnership(bubble, leader, result);
            if (!filtered) return original;

            // PartialFault lets an existing client discard unmatched local
            // predictions while applying every surviving result normally.
            if (result.Status == ItemOperationBody.Applied) result.Status = ItemOperationBody.PartialFault;
            var writer = new NetDataWriter();
            result.Serialize(writer);
            return new ArraySegment<byte>(writer.Data, 0, writer.Length);
        }

        private void InheritOperationOwnership(ActiveBubble bubble, WorldClientSession leader, ItemOperationResultMsg result)
        {
            if (result.Status != ItemOperationBody.Applied) return;
            ItemRecord source = null;
            foreach (int id in result.Consumed)
                if (Database.Items.TryGetValue((uint)id, out var input) && input.AccessMode != ItemAccessMode.Public &&
                    IsItemInBubbleScope(input, bubble)) { source = input; break; }
            if (source == null)
                foreach (var state in result.Changed)
                    if (Database.Items.TryGetValue((uint)state.InstanceId, out var input) &&
                        input.AccessMode != ItemAccessMode.Public && state.Amount < input.Amount &&
                        IsItemInBubbleScope(input, bubble)) { source = input; break; }
            if (source == null) return;

            void Inherit(ItemRecord output)
            {
                if (output.AccessMode != ItemAccessMode.Public || output.Placement == ItemPlacementKind.Tombstone ||
                    output.MissionIndex >= 0 || !IsItemInBubbleScope(output, bubble)) return;
                output.AccessMode = source.AccessMode;
                output.OwnerPlayerId = source.OwnerPlayerId;
                output.OwnerCrewId = source.OwnerCrewId;
                PublishOwnership(output);
            }

            foreach (var state in result.Changed)
                if (Database.Items.TryGetValue((uint)state.InstanceId, out var output) && state.Amount > output.Amount)
                    Inherit(output);
            foreach (var created in result.Created)
            {
                var state = created.State;
                if (state.InstanceId <= 0 || state.PrefabIndex <= 0) continue;
                if (!Database.Items.TryGetValue((uint)state.InstanceId, out var output))
                {
                    var spawn = new SpawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item, InstanceId = state.InstanceId, PrefabIndex = state.PrefabIndex,
                        Frame = state.Frame, BoatIndex = state.BoatIndex, Pos = state.Pos, Rot = state.Rot,
                        HolderNetId = state.HolderNetId, InventorySlot = state.InventorySlot, CrateId = state.CrateId,
                        CargoPort = state.CargoPort, Health = state.Health, Amount = state.Amount, Nailed = state.Nailed,
                        Revision = state.Revision, Extras = state.Extras, Details = state.Details,
                    };
                    if (!HandleBubbleLeaderSpawnObject(bubble, leader, spawn, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ||
                        !Database.Items.TryGetValue((uint)state.InstanceId, out output)) continue;
                }
                if (output.PrefabIndex == state.PrefabIndex) Inherit(output);
            }
        }

        // Live messages carry ItemDetails. Persist the layout used by SaveablePrefab.PrepareSaveData.
        private static bool KeepSoupRecipeOnPose(ItemRecord r, int prefab, ItemDetails d, ref float amount, ref float health)
        {
            if (r.PrefabIndex != prefab || !NativeSoupSlice.IsPot(prefab) || d == null ||
                !NativeSoupSlice.ValidRecipe(r.Health, r.Amount, r.ExtraValues)) return false;
            amount = r.Amount; health = r.Health;
            NativeSoupSlice.CopyRecipe(d, amount, health, r.ExtraValues);
            return true;
        }

        private static void SaveItemDetails(ItemRecord item, ItemDetails details)
        {
            if (details == null) return;
            var extra = item.ExtraValues;
            if (details.RecipeKind == 1)
            {
                if (!details.HasFiniteRecipeFields()) return;
                item.Health = details.Water;
                item.Amount = details.Energy;
                extra[0] = details.UncookedEnergy;
                extra[1] = details.SoupSpoiled;
                extra[2] = details.SoupSalted;
                extra[3] = details.Vitamins;
                extra[4] = details.Protein;
            }
            else if (details.RecipeKind == 2)
            {
                if (!details.HasFiniteRecipeFields()) return;
                item.Health = details.Water;
                item.Amount = details.TeaType;
                extra[0] = details.TeaAmount;
                extra[1] = details.CookedTeaAmount;
            }
            else if (details.HasFood && IsFinite(details.Dried) && IsFinite(details.Smoked) &&
                IsFinite(details.Salted) && IsFinite(details.Spoiled))
            {
                extra[0] = details.Dried;
                extra[1] = details.Smoked;
                extra[2] = details.Salted;
                extra[3] = details.Spoiled;
            }
        }

        private readonly struct CartActor
        {
            internal readonly Guid PlayerId;
            internal readonly uint SessionId;
            internal readonly Vector3 RealPos;

            internal CartActor(WorldClientSession session)
            {
                PlayerId = session.PlayerId;
                SessionId = session.SessionId;
                RealPos = session.Routing.RealPos;
            }
        }

        private struct CartTransition
        {
            internal Guid PreviousOwner, DirectOwner;
            internal Vector3 ActorPos;
            internal bool LeavesPrivacy;
        }

        private bool CanPlaceInCrate(ActiveBubble bubble, int instanceId, int crateId,
            out ItemRecord targetCart, out int parentDepth)
        {
            targetCart = null;
            parentDepth = 0;
            if (crateId <= 0) return true;
            if (BlocksNativeLampPlacement((uint)crateId) ||
                !Database.Items.TryGetValue((uint)crateId, out var parent) || !IsItemInBubbleScope(parent, bubble))
                return false;
            // Keep the entire chain within the eight records understood by bootstrap.
            var current = parent;
            for (parentDepth = 1; parentDepth < 8 && current != null; parentDepth++)
            {
                if (current.ItemId == (uint)instanceId || current.Placement == ItemPlacementKind.Tombstone) return false;
                if (current.ParentItemId == 0)
                {
                    targetCart = CargoCarrierOwnership.ResolveCartRoot(Database, parent);
                    return true;
                }
                if (!Database.Items.TryGetValue(current.ParentItemId, out current)) return false;
            }
            return false;
        }

        private bool TryPrepareCartTransition(ActiveBubble bubble, WorldClientSession producer, uint requester,
            WorldClientSession holder, ItemRecord item, int port, int slot, ItemRecord targetCart, int parentDepth,
            CartActor? actorOverride, out CartTransition transition)
        {
            transition = default;
            bool direct = port >= 0;
            if ((direct && parentDepth > 0) || ((direct || parentDepth > 0) && (holder != null || slot >= 0)))
                return false;
            var source = CargoCarrierOwnership.ResolveCartRoot(Database, item, out bool valid);
            if (!valid) return false;
            if (source == null && !direct && targetCart == null)
                return parentDepth == 0 || CargoCarrierOwnership.FitsInCrate(Database, item, parentDepth);

            CartActor actor;
            if (actorOverride.HasValue) actor = actorOverride.Value;
            else if (holder != null) actor = new CartActor(holder);
            else if (requester == 0) actor = new CartActor(producer);
            else if (bubble.MemberNetIds.Contains(requester) && _sessionsByNetId.TryGetValue(requester, out var member) &&
                member.Stage == PeerJoinStage.Playing && member.Routing.BubbleId == bubble.BubbleId)
                actor = new CartActor(member);
            else return false;

            if (actor.PlayerId == Guid.Empty ||
                (source != null && !CargoCarrierOwnership.CanWithdraw(source, actor.PlayerId)) ||
                (targetCart != null && !CargoCarrierOwnership.CanWithdraw(targetCart, actor.PlayerId))) return false;

            uint oldRoot = source?.ItemId ?? 0;
            int oldPort = CargoCarrierIndex(source);
            uint newRoot = direct ? item.ItemId : targetCart?.ItemId ?? 0;
            bool sameStay = oldRoot == newRoot && (!direct || port == oldPort);
            if (newRoot != 0 && !sameStay)
            {
                if (!Database.Players.TryGetValue(actor.PlayerId, out var player) ||
                    !CargoCarrierOwnership.CanStore(Database, Economy.OwnershipPolicy, player, item, parentDepth))
                    return false;
            }
            else if (parentDepth > 0 && !CargoCarrierOwnership.FitsInCrate(Database, item, parentDepth)) return false;

            transition.ActorPos = actor.RealPos;
            transition.PreviousOwner = source?.CargoCarrierOwnerPlayerId ?? Guid.Empty;
            if (direct) transition.DirectOwner = sameStay ? transition.PreviousOwner : actor.PlayerId;
            transition.LeavesPrivacy = transition.PreviousOwner != Guid.Empty &&
                (direct ? transition.DirectOwner : targetCart?.CargoCarrierOwnerPlayerId ?? Guid.Empty) == Guid.Empty;
            return true;
        }

        private void ApplyCartTransition(WorldClientSession producer, ItemRecord item, CartTransition transition)
        {
            item.CargoCarrierOwnerPlayerId = transition.DirectOwner;
            if (transition.LeavesPrivacy)
                MarkWithdrawnCartSubtreeForPeers(producer, transition.PreviousOwner, item.ItemId);
        }

        private bool IsOperatorDebugSession(WorldClientSession session)
        {
            if (session == null) return false;
            if (!string.IsNullOrEmpty(session.Endpoint) &&
                session.Endpoint.StartsWith("inproc:", StringComparison.OrdinalIgnoreCase)) return true;
            if (HasEmbeddedOwner(session.PlayerId)) return true;
            return session.PlayerId != Guid.Empty && Identity != null &&
                   Identity.IsAdmin(session.PlayerId, session.IdentityPubKeyHex, "");
        }

        internal static bool AcceptCondition(ModFeatures features, int prefab, float[] values, ItemRecord existing, uint revision)
        {
            if (!EoCargoCondition.Tagged(values)) return true;
            const ModFeatures required = ModFeatures.EconomyOverhaul | ModFeatures.EconomyCargoCondition124;
            if ((features & required) != required || prefab <= 0 || prefab > ushort.MaxValue ||
                !EoCargoCondition.TryRead(values, out var next)) return false;
            if (existing == null) return true;
            if (existing.PrefabIndex != prefab || existing.Placement == ItemPlacementKind.Tombstone ||
                revision < existing.ItemRevision) return false;
            if (!EoCargoCondition.TryRead(existing.ExtraValues, out var previous)) return true;
            next = next.KeepPurchase(previous);
            // Pose repeats must not rewrite a revision. Drying can heal water
            // damage, but it never unopens cargo or repairs a hull impact.
            return revision == existing.ItemRevision ? next.Matches(existing.ExtraValues) :
                (!previous.Opened || next.Opened) && next.Impact >= previous.Impact;
        }

        private static EoCargoCondition KeepCargoPurchase(EoCargoCondition next, float[] stored) =>
            EoCargoCondition.TryRead(stored, out var previous) ? next.KeepPurchase(previous) : next;

        private bool HandleBubbleLeaderSpawnObject(ActiveBubble stateBubble, WorldClientSession leaderSess, SpawnObjectMsg sp, long wallNowMs, bool operatorDebugOnly = false)
        {
            if (sp == null)
                return false;
            // Raw relay packets use the same transport peer as server pushes.
            // Reject the server-only recovery discriminator before any peer
            // snapshot may mutate the ledger or be forwarded to another player.
            if (NearbyShoreHydrationSnapshot.IsSnapshot(sp)) return false;
            if (sp.Kind != (byte)NetObjKind.Item) return true;
            if (sp.InstanceId <= 0 || PrefabAuthority.Hidden.Contains((uint)sp.InstanceId)) return false;
            if (!Database.AllowsPrefab(sp.PrefabIndex))
            {
                if (leaderSess != null && wallNowMs >= leaderSess.NextPrefabWarningMs)
                {
                    leaderSess.NextPrefabWarningMs = wallNowMs + 5000;
                    EmitLog("[Prefabs] Blocked unauthorized prefab #" + sp.PrefabIndex + " from " + leaderSess.PlayerId);
                    if (leaderSess.NetId != 0)
                        SendGameplayNoticeExternal(leaderSess.NetId, 0, GameplayNoticeKind.ActionUnavailable,
                            "Item #" + sp.PrefabIndex + " is unavailable on this server and was not saved.");
                }
                return false;
            }
            if (BlocksNativeLampPlacement((uint)sp.InstanceId) ||
                ConflictsNativeWaterFence((uint)sp.InstanceId, sp.Revision, sp.Health, sp.Details, leaderSess.SessionId)) return false;
            if (IsDeckAuthorityPending(sp.Frame == CoordFrame.Boat ? sp.BoatIndex : (ushort)0,
                (uint)sp.InstanceId, (uint)Math.Max(0, sp.CrateId)) ||
                !CanPlaceInCrate(stateBubble, sp.InstanceId, sp.CrateId, out var targetCart, out int parentDepth)) return false;
            // The caller forwards accepted peer messages to other clients. In
            // particular a late joiner has no tombstone in its bootstrap, and a
            // snapshot's flags are not proof of an authorized server restore.
            Database.Items.TryGetValue((uint)sp.InstanceId, out var existing);
            // Once the world owns sealing, stock nails have no native amount-changing operation except SealCrateV1.
            // A newer pose/hold revision from a slow simulator must not undo the committed debit.
            if (BlocksLegacySealCrate && existing?.PrefabIndex == SealCrateWire.NailsPrefab && sp.Amount != existing.Amount) return false;
            if (existing != null &&
                (existing.Placement == ItemPlacementKind.Tombstone ||
                 existing.TombstoneReason == "MissionAbandon" ||
                 Math.Max(1u, sp.Revision) < existing.ItemRevision ||
                 existing.Placement == ItemPlacementKind.PlayerBelt || Database.IsItemAnchoredToStoredVessel(existing)))
                return false;
            if (sp.Details?.Hammock != null && !HammockSaveLedger.HasRoom(Database)) { EmitLog(HammockSaveLedger.CapacityError); return false; }
            PreserveSwapLureScalars(existing, stateBubble, sp.Revision, ref sp.Amount, ref sp.Health);
            if (existing?.NativeConsumeRevision > 0 && sp.Revision <= existing.NativeConsumeRevision &&
                !KeepSoupRecipeOnPose(existing, sp.PrefabIndex, sp.Details, ref sp.Amount, ref sp.Health) &&
                (sp.Amount != existing.Amount || sp.Health != existing.Health || sp.Details?.RecipeKind > 0)) return false;
            if (existing?.NativeSocketReleaseRevision > 0 && sp.Revision <= existing.NativeSocketReleaseRevision &&
                (sp.CrateId != 0 || sp.CargoPort >= 0 || sp.InventorySlot >= 0 || sp.Attached ||
                 sp.HolderNetId == 0 || !_sessionsByNetId.TryGetValue(sp.HolderNetId, out var releasedHolder) ||
                 releasedHolder.PlayerId != existing.HolderPlayerId)) return false;
            bool freight = sp.FreightId != Guid.Empty;
            if (freight && (operatorDebugOnly || existing != null || !ValidBoundFreightSpawnShape(leaderSess, sp) ||
                RemainingFreightIssue(leaderSess, sp) <= 0)) return false;
            if (BlocksLegacyManagedCarrier(existing, sp.CargoPort)) return false;
            if (EoCargoCondition.Tagged(sp.Extras) && (operatorDebugOnly ||
                !AcceptCondition(leaderSess.ModFeatures, sp.PrefabIndex, sp.Extras, existing, sp.Revision))) return false;
            if (operatorDebugOnly)
            {
                // A non-leader operator may only mint a new F8 debug item; item state and
                // movement stay with the bubble leader.
                if (existing != null || sp.IsSnapshot || sp.Purchased || !sp.Sold || sp.MissionIndex >= 0 ||
                    !IsOperatorDebugSession(leaderSess) ||
                    !IsValidDebugSpawnAmount(sp.PrefabIndex, sp.Amount))
                    return false;
            }
            if (IsManagedConsumablePrefab(leaderSess, sp.PrefabIndex) ||
                existing != null && IsManagedConsumablePrefab(leaderSess, existing.PrefabIndex))
            {
                // In a physical-items world only the journal can mint an item or
                // change its amount. A leader may still forward its existing baseline,
                // and the F8 debug panel (operator/embedded owner only) may create one
                // new item so debug-spawned boxes and flares are real server items.
                bool debugManaged = ModConsumable.IsPrefab(sp.PrefabIndex) || IsWorldContentPrefab(sp.PrefabIndex);
                bool operatorDebugSpawn = existing == null && !sp.IsSnapshot && sp.Sold && sp.MissionIndex < 0 &&
                    debugManaged && IsValidDebugSpawnAmount(sp.PrefabIndex, sp.Amount) && IsOperatorDebugSession(leaderSess);
                if (!operatorDebugSpawn)
                    return existing != null && existing.Placement != ItemPlacementKind.Tombstone &&
                        existing.PrefabIndex == sp.PrefabIndex && sp.Amount == existing.Amount &&
                        IsItemInBubbleScope(existing, stateBubble);
            }
            if (sp.IsSnapshot)
            {
                // A crate crossing into a different bubble was not necessarily
                // present in that client's bootstrap. Relay its persisted
                // attribution before the physical snapshot, not the leader's guess.
                if (existing != null && existing.MissionIndex >= 0 && IsItemInBubbleScope(existing, stateBubble))
                {
                    var ownership = BuildOwnershipMessage(existing);
                    foreach (uint member in stateBubble.MemberNetIds)
                        if (member != leaderSess.NetId && _sessionsByNetId.TryGetValue(member, out var peer))
                            SendItemMessageToPeer(peer, ownership, null);
                }
                return true;
            }
            if (!IsFinite(sp.Pos) || !IsFinite(sp.Rot))
                return false;
            bool hasBoatIndex = sp.BoatIndex != 0 && sp.BoatIndex != ushort.MaxValue;
            if (sp.Frame == CoordFrame.Boat && !hasBoatIndex)
                return false;
            if (hasBoatIndex && !stateBubble.SimulatedBoatIndices.Contains(sp.BoatIndex))
                return false;
            WorldClientSession holderSess = null;
            if (sp.HolderNetId != 0u &&
                (!stateBubble.MemberNetIds.Contains(sp.HolderNetId) ||
                 !_sessionsByNetId.TryGetValue(sp.HolderNetId, out holderSess) ||
                 holderSess.Stage != PeerJoinStage.Playing ||
                 holderSess.Routing.BubbleId != stateBubble.BubbleId ||
                 holderSess.PlayerId == Guid.Empty))
                return false;

            uint iid = unchecked((uint)sp.InstanceId);
            if (existing != null)
            {
                if (!IsItemInBubbleScope(existing, stateBubble))
                    return false;
                // The spawn wire can identify carts, crates and boats, not a
                // preexisting non-boat scene parent. Only a separate validated
                // hand transition may withdraw a scene-stored item.
                if (HasSceneStorageParent(existing.SceneKey)) return false;
            }

            ItemPlacementKind placement = ItemPlacementKind.WorldShore;
            Guid vesselId = Guid.Empty;
            uint parentItemId = 0u;
            Guid holderId = Guid.Empty;
            byte slotKey = 0;

            VesselRecord boundVessel = null;
            if (sp.InventorySlot >= 0 && sp.InventorySlot < 5 && holderSess != null)
            {
                placement = ItemPlacementKind.PlayerBelt;
                holderId = holderSess.PlayerId;
                slotKey = (byte)sp.InventorySlot;
            }
            else if (holderSess != null && sp.CrateId == 0 && sp.CargoPort < 0)
            {
                // A first spawn or a re-authored belt withdrawal can arrive before
                // its ItemState. A hand pose is never a confirmed loose placement.
                placement = ItemPlacementKind.PlayerHand;
                holderId = holderSess.PlayerId;
                if (sp.Frame == CoordFrame.Boat && Database.TryGetVesselByBoatIndex(sp.BoatIndex, out boundVessel))
                    vesselId = boundVessel.VesselId;
            }
            else if (sp.CrateId > 0)
            {
                placement = ItemPlacementKind.Container;
                parentItemId = unchecked((uint)sp.CrateId);
                if (sp.Frame == CoordFrame.Boat && hasBoatIndex && Database.TryGetVesselByBoatIndex(sp.BoatIndex, out VesselRecord cVr))
                {
                    vesselId = cVr.VesselId;
                    boundVessel = cVr;
                }
            }
            else if (sp.Frame == CoordFrame.Boat && hasBoatIndex && Database.TryGetVesselByBoatIndex(sp.BoatIndex, out VesselRecord vr))
            {
                placement = ItemPlacementKind.VesselDeck;
                vesselId = vr.VesselId;
                boundVessel = vr;
            }

            // ItemSync wire poses for CoordFrame.Boat are hull-local (currentActualBoat), whereas
            // ItemRecord.LocalPos/LocalRot store canonical SaveableObject body-local coordinates.
            Vector3 storedPos = sp.Pos;
            Quaternion storedRot = WorldPortCatalog.NormalizeOrIdentity(sp.Rot);
            if (boundVessel != null && sp.Frame == CoordFrame.Boat && placement != ItemPlacementKind.PlayerBelt)
            {
                WorldPortCatalog.ConvertHullLocalToBodyLocal(
                    boundVessel.PrefabIndex, sp.Pos, sp.Rot, out storedPos, out storedRot);
            }

            ItemRecord rec = existing;
            bool isNew = rec == null;
            if (isNew)
                rec = new ItemRecord { ItemId = iid, MissionIndex = sp.MissionIndex, Placement = ItemPlacementKind.WorldShore };
            Guid previousHand = rec.Placement == ItemPlacementKind.PlayerHand ? rec.HolderPlayerId : Guid.Empty;
            uint previousItemRevision = rec.ItemRevision;
            int previousCarrier = CargoCarrierIndex(rec);
            Vector3 previousCarrierPos = previousCarrier >= 0 ? rec.LocalPos : Vector3.zero;

            string liveSceneKey = (placement != ItemPlacementKind.PlayerBelt &&
                                   placement != ItemPlacementKind.PlayerHand &&
                                   sp.CargoPort >= 0)
                ? VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + sp.CargoPort)
                : "";
            bool publishAccess = false;
            if (isNew)
            {
                if (sp.StarterItem && boundVessel != null && HostCrewRecord.UsesCrewItemAccess(Database, boundVessel.OwnerCrewId))
                    ItemAccessPolicyEngine.SetAccess(rec, ItemAccessMode.Crew, boundVessel.OwnerCrewId);
                else if (sp.StarterItem && boundVessel != null && boundVessel.OriginalOwnerPlayerId != Guid.Empty)
                    ItemAccessPolicyEngine.SetAccess(rec, ItemAccessMode.Personal, boundVessel.OriginalOwnerPlayerId);
                else if (freight || sp.Purchased || sp.MissionIndex >= 0)
                {
                    Guid buyer = leaderSess.PlayerId;
                    if (sp.AuthorRequester != 0 && stateBubble.MemberNetIds.Contains(sp.AuthorRequester) &&
                        _sessionsByNetId.TryGetValue(sp.AuthorRequester, out WorldClientSession author))
                        buyer = author.PlayerId;
                    Economy.AssignPurchase(rec, buyer, sp.MissionIndex >= 0);
                }
                publishAccess = rec.AccessMode != ItemAccessMode.Public || sp.Purchased || sp.MissionIndex >= 0;
            }
            if (!TryPrepareCartTransition(stateBubble, leaderSess, sp.AuthorRequester, holderSess, rec, sp.CargoPort,
                sp.InventorySlot, targetCart, parentDepth, null, out var cart)) return false;
            if (!string.IsNullOrEmpty(liveSceneKey))
            {
                placement = ItemPlacementKind.WorldShore;
                vesselId = Guid.Empty;
                parentItemId = 0u;
                holderId = Guid.Empty;
                slotKey = 0;
                if (sp.Frame != CoordFrame.World || storedPos == Vector3.zero || !IsReasonablePos(storedPos))
                {
                    storedPos = cart.ActorPos;
                    storedRot = Quaternion.identity;
                }
            }

            if (placement == ItemPlacementKind.PlayerBelt)
            {
                if (!TrySetBeltPlacement(Database, rec, holderId, slotKey, allowLooseLeader: true))
                    return false;
            }
            else if (!isNew && rec.Placement == ItemPlacementKind.PlayerBelt)
            {
                if (!CanWithdrawBelt(rec, holderSess?.PlayerId ?? Guid.Empty, Math.Max(1u, sp.Revision)))
                    return false;
                ClearBeltSlot(Database, rec);
            }

            if (placement == ItemPlacementKind.PlayerHand &&
                (isNew || previousCarrier >= 0 || rec.Placement == ItemPlacementKind.PlayerBelt ||
                 rec.Placement == ItemPlacementKind.Container))
                RememberWithdrawalSupport(rec, holderSess, !isNew && previousCarrier < 0);

            // Freight advances the allocator only in the WAL commit that registers it.
            if (!freight && iid < 0x80000000u && iid >= Database.NextItemId)
                Database.NextItemId = iid + 1u;
            if (!freight && isNew) Database.Items[iid] = rec;

            rec.PrefabIndex = sp.PrefabIndex;
            if (placement != ItemPlacementKind.PlayerBelt)
            {
                rec.Placement = placement;
                rec.VesselId = vesselId;
                rec.ParentItemId = parentItemId;
                rec.HolderPlayerId = holderId;
                rec.SlotKey = slotKey;
                rec.SceneKey = liveSceneKey;
            }
            ApplyCartTransition(leaderSess, rec, cart);
            if (publishAccess && !freight)
            {
                var ownership = BuildOwnershipMessage(rec);
                foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
                    if (CargoCarrierOwnership.IsVisibleTo(Database, rec, peer.PlayerId))
                        SendItemMessageToPeer(peer, ownership, null);
            }
            rec.LocalPos = storedPos;
            rec.LocalRot = storedRot;
            rec.Nailed = sp.Nailed;
            if (sp.Sold) rec.IsSold = true; // an imported unsold item was bought; nothing makes it unsold again
            rec.Health = !IsFinite(sp.Health) ? 100f : sp.Health;
            rec.Amount = !IsFinite(sp.Amount) ? 1f : sp.Amount;
            rec.ItemRevision = Math.Max(1u, sp.Revision);
            rec.LastTickUtcMs = wallNowMs;
            if (placement == ItemPlacementKind.VesselDeck)
            {
                rec.LastConfirmedKind = SupportAnchorKind.Vessel;
                rec.LastConfirmedVesselId = vesselId;
                rec.LastConfirmedSceneKey = liveSceneKey;
                rec.LastConfirmedPos = storedPos;
                rec.LastConfirmedRot = storedRot;
            }
            else if (placement == ItemPlacementKind.WorldShore)
            {
                rec.LastConfirmedKind = SupportAnchorKind.Shore;
                rec.LastConfirmedVesselId = Guid.Empty;
                rec.LastConfirmedSceneKey = liveSceneKey;
                rec.LastConfirmedPos = storedPos;
                rec.LastConfirmedRot = storedRot;
            }
            else if (existing == null && placement != ItemPlacementKind.PlayerHand)
            {
                // A belt or crate pose is not a world anchor. Use a known real position
                // until withdrawal can resolve the actual holder's support.
                Vector3 support = (holderSess ?? leaderSess).Routing.RealPos;
                rec.LastConfirmedPos = IsReasonablePos(support) ? support : Database.DefaultSpawnPos;
            }
            if (EoCargoCondition.TryRead(sp.Extras, out var spawnCondition))
                rec.ExtraValues = KeepCargoPurchase(spawnCondition, rec.ExtraValues).Append(rec.ExtraValues);
            else if (sp.Extras != null && sp.Extras.Length > 0 && AreFloatsFinite(sp.Extras))
            {
                for (int i = 0; i < 5 && i < sp.Extras.Length; i++)
                    rec.ExtraValues[i] = sp.Extras[i];
            }
            if (freight)
            {
                if (!Database.Players.TryGetValue(leaderSess.PlayerId, out var author) ||
                    !leaderSess.SpawningFreight[sp.MissionIndex].OwnsIssue(leaderSess, sp.FreightId) ||
                    !Economy.RegisterFreight(author, rec, sp.FreightId, wallNowMs, out bool complete)) return false;
                if (complete) leaderSess.SpawningFreight[sp.MissionIndex] = default;
                rec = Database.Items[iid];
                PublishOwnership(rec);
                RefreshExactFreightProjection(author.CrewId);
            }
            ObserveGroundScrollPlacement(rec, previousItemRevision, stateBubble);
            SaveItemDetails(rec, sp.Details);
            ModCompat?.RecordCompatItemDetails(rec.ItemId, sp.Details);
            CommitCargoStorageAge(rec, previousCarrier, previousCarrierPos);
            // Mission cargo and what comes out of a crate are not bought.
            if (isNew && sp.Sold && !sp.IsBaselineItem && !sp.StarterItem && rec.MissionIndex < 0 &&
                rec.Placement != ItemPlacementKind.Container)
            {
                rec.UnpaidPurchase = sp.WalletTrade;
                if (!ObserveTradeItem(stateBubble, iid, sale: false, wallNowMs)) return false;
            }
            if (rec.Placement != ItemPlacementKind.PlayerHand || rec.HolderPlayerId != previousHand)
                ForgetPublicHandSample(previousHand, iid);
            if (rec.Placement == ItemPlacementKind.PlayerHand && sp.Sold)
                ObservePublicHand(stateBubble, leaderSess, holderSess, rec, new ItemStateMsg
                {
                    InstanceId = sp.InstanceId, PrefabIndex = sp.PrefabIndex, Revision = sp.Revision, Tick = sp.Tick,
                    HolderNetId = sp.HolderNetId, Frame = sp.Frame, BoatIndex = sp.BoatIndex, Pos = sp.Pos, Rot = sp.Rot,
                    Vel = sp.Vel, Sold = sp.Sold, Amount = sp.Amount, Health = sp.Health, Nailed = sp.Nailed,
                    CrateId = sp.CrateId, InventorySlot = sp.InventorySlot, CargoPort = sp.CargoPort, Attached = sp.Attached,
                    LightOn = sp.LightOn, Details = sp.Details, Extras = sp.Extras,
                }, alreadyAnnounced: true);

            if (rec.MissionIndex >= 0)
                _liveMissionCargoItemIds.Add(iid);
            else
                _liveMissionCargoItemIds.Remove(iid);
            Events?.Publish(new SailwindCoop.Server.Contracts.ItemSpawnedEvent
            {
                ItemId = rec.ItemId,
                PrefabIndex = rec.PrefabIndex,
                Placement = (SailwindCoop.Server.Contracts.ContractItemPlacementKind)(byte)rec.Placement,
                VesselId = rec.VesselId,
                OwnerPlayerId = rec.OwnerPlayerId,
                OwnerCrewId = rec.OwnerCrewId,
                SourcePluginGuid = "",
            });
            return true;
        }

        private bool IsValidDebugSpawnAmount(int prefab, float amount)
        {
            if (ModConsumable.IsPrefab(prefab))
                return prefab >= ModConsumable.FirstBox && prefab < ModConsumable.FirstUnit
                    ? amount >= 1f && amount <= ModConsumable.Capacity && amount == (int)amount
                    : amount == 1f;
            if (_worldContent != null && _worldContent.Prefabs.TryGetValue(prefab, out WorldContentCatalog.Product product))
                return prefab == product.Unit
                    ? amount == 1f
                    : prefab == product.Box && amount >= 1f && amount <= product.Capacity && amount == (int)amount;
            return true;
        }

        private void BroadcastOperatorDebugSpawn(ActiveBubble bubble, SpawnObjectMsg request)
        {
            if (bubble == null || request == null) return;
            if (!Database.Items.TryGetValue(unchecked((uint)request.InstanceId), out ItemRecord rec) || rec == null ||
                rec.Placement == ItemPlacementKind.Tombstone) return;
            VesselRecord vessel = null;
            if (rec.VesselId != Guid.Empty &&
                (rec.Placement == ItemPlacementKind.VesselDeck || rec.Placement == ItemPlacementKind.Container ||
                 rec.Placement == ItemPlacementKind.Fixture))
                Database.Vessels.TryGetValue(rec.VesselId, out vessel);
            SpawnObjectMsg spawn = BuildDirectItemSpawnMsg(rec, vessel);
            spawn.Tick = Database.ServerTick;
            ItemOwnershipMsg ownership = BuildOwnershipMessage(rec);
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (!_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession peer) || peer == null)
                    continue;
                SendItemMessageToPeer(peer, spawn, ownership);
            }
        }

        private bool HandleBubbleLeaderDespawnObject(ActiveBubble stateBubble, DespawnObjectMsg dso, bool durableFormerLeader = false,
            WorldClientSession remover = null, string cause = null)
        {
            if (dso == null)
                return false;
            if (dso.Kind != (byte)NetObjKind.Item || dso.InstanceId <= 0)
                return true;
            uint iid = unchecked((uint)dso.InstanceId);
            if (BlocksNativeLampPlacement(iid) || IsDeckAuthorityPending(itemId: iid)) return false;
            if (_cargoTradeCatalog?.Credit != null && Economy.IsCargoCreditCollateral(iid)) return false;
            if (IsManagedCarrierItem(dso.InstanceId) || AdminQuarantineVault.Contains(Database,iid)) return false;
            if (Database.Items.TryGetValue(iid, out ItemRecord rec) && rec != null)
            {
                if (!IsItemInBubbleScope(rec, stateBubble) || Economy.IsBoundFreightItem(rec) ||
                    (rec.MissionIndex < 0 && TentAndPlankItems.UsesUp(rec.PrefabIndex) &&
                        MissionCargo.TryOpenMission(Database, rec, out _, out _)) ||
                    rec.TombstoneReason == "MissionAbandon")
                    return false;
                if (rec.Placement == ItemPlacementKind.PlayerBelt || rec.NativeSocketReleaseRevision != 0)
                    return false; // Private custody and typed-departure IDs cannot be retired by an unstamped scene event.
                long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                ItemRecord cartRoot = CargoCarrierOwnership.ResolveCartRoot(Database, rec);
                bool markedSale = !durableFormerLeader && (dso.WalletTrade || PeekGuestSale(rec, stateBubble) != null);
                bool sellable = !durableFormerLeader && rec.MissionIndex < 0 && rec.Placement != ItemPlacementKind.Tombstone &&
                    (rec.Placement != ItemPlacementKind.Container || (markedSale && cartRoot != null));
                ItemRecord salePreimage = null;
                if (sellable && markedSale)
                {
                    salePreimage = rec.Clone();
                    if (!CargoCarrierOwnership.CapturePrivateSaleReturn(Database, cartRoot, salePreimage)) return false;
                }
                if (cartRoot != null && cartRoot.CargoCarrierOwnerPlayerId != Guid.Empty &&
                    !dso.WalletTrade && !durableFormerLeader &&
                    !ConsumeAuthorizedMemberCartSaleDespawn(iid, stateBubble.LeaderNetId, wallNowMs))
                {
                    Guid actingPlayer = remover != null
                        ? remover.PlayerId
                        : (_sessionsByNetId.TryGetValue(stateBubble.LeaderNetId, out var bubbleLeader) ? bubbleLeader.PlayerId : Guid.Empty);
                    if (actingPlayer != cartRoot.CargoCarrierOwnerPlayerId)
                        return false;
                }
                // A stale local destruction must not retire an unspent product or
                // overwrite the authoritative consume tombstone. Empty boxes may go.
                if ((rec.Amount > 0 || rec.Placement == ItemPlacementKind.Tombstone) &&
                    _sessionsByNetId.TryGetValue(stateBubble.LeaderNetId, out var leader) && IsManagedConsumablePrefab(leader, rec.PrefabIndex))
                    return false;
                ForgetPublicHandSample(rec.HolderPlayerId, iid);
                NoteLeaderRemoval(stateBubble, rec, remover, cause);
                if (durableFormerLeader) Economy.CommitFormerLeaderDespawn(rec, wallNowMs);
                else
                {
                    var guestSale = TakeGuestSale(rec, stateBubble);
                    var sale = sellable ? new TradeItem { Guest = guestSale,
                        SaleCartOwner = cartRoot?.CargoCarrierOwnerPlayerId ?? Guid.Empty } : null;
                    if (salePreimage != null) rec.BeforeSale = salePreimage;
                    Database.ReleaseContents(rec);
                    rec.Placement = ItemPlacementKind.Tombstone;
                    rec.CargoCarrierOwnerPlayerId = Guid.Empty;
                    rec.TombstoneReason = "BubbleDespawn";
                    rec.LifecycleRevision++;
                    if (sellable && !ObserveTradeItem(stateBubble, iid, sale: true, wallNowMs, sale)) return false;
                }
                if (rec.BeforeSale == null) ModCompat?.RemoveCompatItemDetails(iid);
                Events?.Publish(new SailwindCoop.Server.Contracts.ItemDespawnedEvent
                {
                    ItemId = iid,
                    PrefabIndex = rec.PrefabIndex,
                    Reason = "BubbleDespawn",
                    SourcePluginGuid = "",
                });
            }
            _liveMissionCargoItemIds.Remove(iid);
            ClearAllPeersEvictedLiveItem(iid);
            return true;
        }

        private bool HandleBubbleLeaderItemState(ActiveBubble stateBubble, WorldClientSession leaderSess, ItemStateMsg st,
            DeliveryMethod delivery, byte channel, long wallNowMs, out bool correctedWaterPlacement,
            AtomicLeaderMissionProofWire.Stamp ownProof = default, CartActor? cartActorOverride = null)
        {
            correctedWaterPlacement = false;
            if (st == null || st.InstanceId <= 0 || !Database.AllowsPrefab(st.PrefabIndex) ||
                PrefabAuthority.Hidden.Contains((uint)st.InstanceId) || IsHandoverItemState(st))
                return false;
            if (!IsFinite(st.Pos) || !IsFinite(st.Rot) || !IsFinite(st.Vel))
                return false;
            bool hasBoatIndex = st.BoatIndex != 0 && st.BoatIndex != ushort.MaxValue;
            if (st.Frame == CoordFrame.Boat && !hasBoatIndex)
                return false;
            if (hasBoatIndex && !stateBubble.SimulatedBoatIndices.Contains(st.BoatIndex))
                return false;
            WorldClientSession holderSess = null;
            if (st.HolderNetId != 0u &&
                (!stateBubble.MemberNetIds.Contains(st.HolderNetId) ||
                 !_sessionsByNetId.TryGetValue(st.HolderNetId, out holderSess) ||
                 holderSess.Stage != PeerJoinStage.Playing ||
                 holderSess.Routing.BubbleId != stateBubble.BubbleId ||
                 holderSess.PlayerId == Guid.Empty))
                return false;

            uint iid = unchecked((uint)st.InstanceId);
            if (BlocksNativeLampPlacement(iid) ||
                !CanPlaceInCrate(stateBubble, st.InstanceId, st.CrateId, out var targetCart, out int parentDepth)) return false;
            Database.Items.TryGetValue(iid, out ItemRecord rec);
            if (st.Details?.Hammock != null && !HammockSaveLedger.HasRoom(Database)) { EmitLog(HammockSaveLedger.CapacityError); return false; }
            bool orderedItemState = delivery == DeliveryMethod.ReliableOrdered && channel == PeerExt.InteractiveChannel;
            bool preserveWaterOnBelt = IsNativeWaterBeltAfterImage(rec, leaderSess, holderSess, stateBubble, st, orderedItemState, out var waterBelt);
            bool preserveWater = preserveWaterOnBelt ||
                (orderedItemState && TryPendingWaterPlacement(rec, leaderSess, stateBubble, st, out waterBelt));
            if (!preserveWater && ConflictsNativeWaterFence(iid, st.Revision, st.Health, st.Details,
                leaderSess.SessionId, orderedItemState))
                return false;
            if (BlocksLegacyManagedCarrier(rec, st.CargoPort)) return false;
            if (EoCargoCondition.Tagged(st.Extras) &&
                !AcceptCondition(leaderSess.ModFeatures, st.PrefabIndex, st.Extras, rec, st.Revision)) return false;
            if ((IsManagedConsumablePrefab(leaderSess, st.PrefabIndex) ||
                    rec != null && IsManagedConsumablePrefab(leaderSess, rec.PrefabIndex)) &&
                (rec == null || rec.PrefabIndex != st.PrefabIndex || !st.Sold || rec.Amount != st.Amount ||
                    st.Details?.RecipeKind > 0)) return false;
            if (rec == null)
                return true;
            if (BlocksLegacySealCrate && rec.PrefabIndex == SealCrateWire.NailsPrefab && st.Amount != rec.Amount) return false;
            if (rec.Placement == ItemPlacementKind.Tombstone || !preserveWaterOnBelt && Math.Max(1u, st.Revision) < rec.ItemRevision)
                return false;
            if (!IsItemInBubbleScope(rec, stateBubble))
                return false;
            if (preserveWater) PreserveNativeWaterOnPlacement(st, rec, waterBelt);
            PreserveSwapLureScalars(rec, stateBubble, st.Revision, ref st.Amount, ref st.Health);
            if (rec.NativeConsumeRevision != 0 && st.Revision <= rec.NativeConsumeRevision &&
                !KeepSoupRecipeOnPose(rec, st.PrefabIndex, st.Details, ref st.Amount, ref st.Health) &&
                (st.Amount != rec.Amount || st.Health != rec.Health || st.Details?.RecipeKind > 0)) return false;
            if (rec.NativeSocketReleaseRevision != 0 && st.Revision <= rec.NativeSocketReleaseRevision &&
                (st.CrateId != 0 || st.CargoPort >= 0 || st.InventorySlot >= 0 || st.Attached ||
                 holderSess == null || holderSess.PlayerId != rec.HolderPlayerId))
                return false;
            if (!st.Sold)
                return true;
            if (rec.PrefabIndex != st.PrefabIndex)
                return false;
            bool sceneStored = HasSceneStorageParent(rec.SceneKey);
            if (sceneStored && (holderSess == null || st.InventorySlot >= 0 || st.CrateId > 0 || st.CargoPort >= 0))
                return false;

            // Loose motion can be unreliable while a newer resting pose is
            // reliable. Frames/boat anchors do not bump item semantic revision.
            // Keep the last accepted sample for this leader lease and revision.
            // A relayed holder timestamp belongs to the held interpolation stream.
            uint revision = Math.Max(1u, st.Revision);
            long sample = st.SampleTick;
            bool loosePose = holderSess == null && st.InventorySlot < 0 && st.CrateId == 0 && st.CargoPort < 0 &&
                sample > 0 && (st.Frame == CoordFrame.World || st.Frame == CoordFrame.Boat);
            bool sameLooseStream = loosePose && rec.LastLoosePose.Matches(
                stateBubble.BubbleId, stateBubble.BubbleEpoch, leaderSess.NetId, revision);
            if (sameLooseStream && sample < rec.LastLoosePose.SampleTick)
            {
                // A reordered canonical same-revision confirmation can certify
                // the observed release without reinstalling its older pose.
                if (orderedItemState && rec.MissionIndex >= 0)
                    ConfirmStagedOwnLeaderDrop(leaderSess, stateBubble, rec, st, ownProof);
                // ReliableOrdered is ordered only against its own channel. A delayed
                // settle must not undo newer motion, even on a different support.
                // Keep a correlated reply private to the requester and use the
                // accepted pose: pending input may have hidden the newer motion.
                if (delivery == DeliveryMethod.ReliableOrdered && st.RequestId != 0 && st.Requester != 0 &&
                    st.Requester != leaderSess.NetId && stateBubble.MemberNetIds.Contains(st.Requester) &&
                    _sessionsByNetId.TryGetValue(st.Requester, out var requester) &&
                    requester.Stage == PeerJoinStage.Playing && requester.Routing.BubbleId == stateBubble.BubbleId &&
                    (rec.Placement == ItemPlacementKind.WorldShore || rec.Placement == ItemPlacementKind.VesselDeck) &&
                    !HasNonWorldSceneMetadata(rec.SceneKey))
                {
                    st.Frame = CoordFrame.World;
                    st.BoatIndex = ushort.MaxValue;
                    st.Pos = rec.LocalPos;
                    st.Rot = rec.LocalRot;
                    if (rec.Placement == ItemPlacementKind.VesselDeck)
                    {
                        if (!Database.Vessels.TryGetValue(rec.VesselId, out var deck) || deck.IsStored ||
                            !stateBubble.SimulatedBoatIndices.Contains(deck.BoatIndex)) return false;
                        st.Frame = CoordFrame.Boat;
                        st.BoatIndex = deck.BoatIndex;
                        WorldPortCatalog.ConvertBodyLocalToHullLocal(deck.PrefabIndex, rec.LocalPos, rec.LocalRot,
                            out st.Pos, out st.Rot);
                    }
                    st.Tick = rec.LastLoosePose.SampleTick;
                    st.PoseTick = long.MinValue;
                    st.Vel = rec.LastLoosePose.Vel;
                    st.Amount = rec.Amount;
                    st.Health = rec.Health;
                    st.Nailed = rec.Nailed;
                    st.Attached = rec.LastLoosePose.Attached;
                    _transport.SendToPeer(requester.SessionId, PeerExt.ChannelFor(st.Type), delivery, st);
                }
                return false;
            }

            int previousCarrier = CargoCarrierIndex(rec);
            Vector3 previousCarrierPos = previousCarrier >= 0 ? rec.LocalPos : Vector3.zero;
            Guid previousHand = rec.Placement == ItemPlacementKind.PlayerHand ? rec.HolderPlayerId : Guid.Empty;
            uint previousItemRevision = rec.ItemRevision;
            if (!TryPrepareCartTransition(stateBubble, leaderSess, st.Requester, holderSess, rec, st.CargoPort,
                st.InventorySlot, targetCart, parentDepth, cartActorOverride, out var cart)) return false;
            int releasedFireflies = KeepsakeFireflyReleaseAmount(stateBubble, leaderSess, holderSess, rec, st, orderedItemState && !preserveWater);
            if (st.InventorySlot >= 0)
            {
                Guid beltHolderId = holderSess?.PlayerId ?? rec.HolderPlayerId;
                if (beltHolderId == Guid.Empty && stateBubble.MemberNetIds.Count == 1)
                    beltHolderId = leaderSess.PlayerId;
                if (st.CrateId != 0 || st.CargoPort >= 0 ||
                    !TrySetBeltPlacement(Database, rec, beltHolderId, st.InventorySlot,
                        allowLooseLeader: beltHolderId == leaderSess.PlayerId ||
                            (st.RequestId != 0 && st.Requester != 0 && holderSess?.NetId == st.Requester)))
                    return false;
            }
            else if (rec.Placement == ItemPlacementKind.PlayerBelt &&
                !CanWithdrawBelt(rec, holderSess?.PlayerId ?? Guid.Empty, st.Revision))
            {
                // In-flight pre-belt loose-state samples must not undo the committed stash.
                return false;
            }

            VesselRecord vr = null;
            if (st.Frame == CoordFrame.Boat && hasBoatIndex)
                Database.TryGetVesselByBoatIndex(st.BoatIndex, out vr);

            rec.PrefabIndex = st.PrefabIndex;
            rec.Nailed = st.Nailed;
            rec.IsSold = true; // unsold states returned above; snapshots now carry this flag to joining clients
            rec.ItemRevision = Math.Max(rec.ItemRevision, Math.Max(1u, st.Revision));
            rec.LastTickUtcMs = wallNowMs;
            if (preserveWater)
                correctedWaterPlacement = true;
            else
            {
                if (IsFinite(st.Health)) rec.Health = st.Health;
                if (IsFinite(st.Amount)) rec.Amount = st.Amount;
                if (EoCargoCondition.TryRead(st.Extras, out var stateCondition))
                {
                    stateCondition = KeepCargoPurchase(stateCondition, rec.ExtraValues);
                    if (!stateCondition.Matches(rec.ExtraValues))
                        rec.ExtraValues = stateCondition.Append(rec.ExtraValues);
                }
                else if (st.Extras != null && st.Extras.Length > 0 && AreFloatsFinite(st.Extras))
                {
                    for (int i = 0; i < 5 && i < st.Extras.Length; i++)
                        rec.ExtraValues[i] = st.Extras[i];
                }
                SaveItemDetails(rec, st.Details);
                ModCompat?.RecordCompatItemDetails(rec.ItemId, st.Details);
            }

            // Convert hull-local wire poses (CoordFrame.Boat) to canonical body-local coordinates
            // before persisting into ItemRecord.
            Vector3 boatBodyPos = st.Pos;
            Quaternion boatBodyRot = WorldPortCatalog.NormalizeOrIdentity(st.Rot);
            if (vr != null && st.Frame == CoordFrame.Boat)
            {
                WorldPortCatalog.ConvertHullLocalToBodyLocal(
                    vr.PrefabIndex, st.Pos, st.Rot, out boatBodyPos, out boatBodyRot);
            }

            string cargoSceneKey = st.CargoPort >= 0 ? VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + st.CargoPort) : "";

            if (st.InventorySlot >= 0)
            {
                // Belt placement (with the economic owner unchanged) was validated above.
                rec.LocalPos = st.Pos;
                rec.LocalRot = st.Rot;
            }
            else if (holderSess != null)
            {

                if (rec.Placement == ItemPlacementKind.PlayerBelt)
                    ClearBeltSlot(Database, rec);
                if (sceneStored || previousCarrier >= 0 || rec.Placement == ItemPlacementKind.PlayerBelt ||
                    rec.Placement == ItemPlacementKind.Container)
                    RememberWithdrawalSupport(rec, holderSess, !sceneStored && previousCarrier < 0);
                rec.Placement = ItemPlacementKind.PlayerHand;
                rec.HolderPlayerId = holderSess.PlayerId;
                rec.VesselId = vr != null ? vr.VesselId : Guid.Empty;
                rec.ParentItemId = 0u;
                rec.SlotKey = 0;
                rec.SceneKey = "";
            }

            else if (st.CrateId > 0)
            {
                rec.Placement = ItemPlacementKind.Container;
                rec.ParentItemId = unchecked((uint)st.CrateId);
                rec.HolderPlayerId = Guid.Empty;
                rec.SlotKey = 0;
                rec.VesselId = vr != null ? vr.VesselId : Guid.Empty;
                rec.SceneKey = "";
                rec.LocalPos = vr != null ? boatBodyPos : st.Pos;
                rec.LocalRot = vr != null ? boatBodyRot : WorldPortCatalog.NormalizeOrIdentity(st.Rot);
            }
            else if (vr != null && st.CargoPort < 0)
            {
                rec.Placement = ItemPlacementKind.VesselDeck;
                rec.VesselId = vr.VesselId;
                rec.ParentItemId = 0u;
                rec.HolderPlayerId = Guid.Empty;
                rec.SlotKey = 0;
                rec.SceneKey = cargoSceneKey;
                rec.LocalPos = boatBodyPos;
                rec.LocalRot = boatBodyRot;
                rec.LastConfirmedKind = SupportAnchorKind.Vessel;
                rec.LastConfirmedVesselId = vr.VesselId;
                rec.LastConfirmedSceneKey = cargoSceneKey;
                rec.LastConfirmedPos = boatBodyPos;
                rec.LastConfirmedRot = boatBodyRot;
            }
            else
            {
                Vector3 shorePos = st.CargoPort >= 0 && (st.Frame != CoordFrame.World || st.Pos == Vector3.zero || !IsReasonablePos(st.Pos))
                    ? cart.ActorPos
                    : st.Pos;
                Quaternion shoreRot = st.CargoPort >= 0 && st.Frame != CoordFrame.World
                    ? Quaternion.identity
                    : WorldPortCatalog.NormalizeOrIdentity(st.Rot);
                rec.Placement = ItemPlacementKind.WorldShore;
                rec.VesselId = Guid.Empty;
                rec.ParentItemId = 0u;
                rec.HolderPlayerId = Guid.Empty;
                rec.SlotKey = 0;
                rec.SceneKey = cargoSceneKey;
                rec.LocalPos = shorePos;
                rec.LocalRot = shoreRot;
                rec.LastConfirmedKind = SupportAnchorKind.Shore;
                rec.LastConfirmedVesselId = Guid.Empty;
                rec.LastConfirmedSceneKey = cargoSceneKey;
                rec.LastConfirmedPos = shorePos;
                rec.LastConfirmedRot = shoreRot;
            }
            ApplyCartTransition(leaderSess, rec, cart);
            if (preserveWaterOnBelt) FinishNativeWaterBeltMove(rec, st, holderSess, leaderSess, stateBubble, waterBelt);
            else if (preserveWater && waterBelt.AwaitingRoute) AdvanceWithdrawnWaterCut(rec, st, waterBelt);
            else if (orderedItemState) ObserveOrderedNativeWaterChange(rec);
            CommitCargoStorageAge(rec, previousCarrier, previousCarrierPos);
            if (rec.Placement != ItemPlacementKind.PlayerHand || rec.HolderPlayerId != previousHand)
            {
                ForgetPublicHandSample(previousHand, iid);
                if (rec.Placement == ItemPlacementKind.PlayerHand)
                    ForgetPublicHandSample(rec.HolderPlayerId, iid);
            }
            ObservePublicHand(stateBubble, leaderSess, holderSess, rec, st);
            ObserveGroundScrollPlacement(rec, previousItemRevision, stateBubble);
            if (releasedFireflies != 0 && rec.Amount == 0f && rec.Placement == ItemPlacementKind.PlayerHand &&
                rec.HolderPlayerId == holderSess.PlayerId)
                BroadcastKeepsakeFireflyRelease(stateBubble, holderSess, st, releasedFireflies);
            if (rec.MissionIndex >= 0 && _missionReleases.Count != 0)
                ConfirmMissionRelease(stateBubble, leaderSess, rec, st, previousHand);
            if (AtomicMissionStageConfigured)
                ObserveStagedOwnLeaderDrop(leaderSess, stateBubble, rec, st, previousHand, previousItemRevision, orderedItemState, ownProof);
            if (loosePose && (!sameLooseStream || sample > rec.LastLoosePose.SampleTick))
                rec.LastLoosePose = new ItemRecord.LoosePoseClock { BubbleId = stateBubble.BubbleId,
                    Epoch = stateBubble.BubbleEpoch, Leader = leaderSess.NetId, Revision = revision, SampleTick = sample,
                    Vel = st.Vel, Attached = st.Attached };
            return true;
        }

        // Preserve a nearby loose anchor on the same support. A belt can cross an
        // ocean, so an arbitrary historical anchor (or a crate/cart-relative pose)
        // is not a safe fallback. The headless server has no collision world:
        // use the holder's last accepted support at withdrawal, never their hand.
        private void RememberWithdrawalSupport(ItemRecord item, WorldClientSession holder, bool allowPrior)
        {
            Guid vesselId = Guid.Empty;
            Vector3 support = holder.Routing.RealPos;
            if (Database.Players.TryGetValue(holder.PlayerId, out var player) &&
                player.SupportKind == SupportAnchorKind.Vessel &&
                Database.Vessels.TryGetValue(player.SupportVesselId, out var vessel) && !vessel.IsStored &&
                player.SupportBoatIndex == vessel.BoatIndex && IsReasonablePos(player.SupportPos))
            {
                vesselId = vessel.VesselId;
                WorldPortCatalog.ConvertHullLocalToBodyLocal(vessel.PrefabIndex, player.SupportPos, Quaternion.identity,
                    out support, out _);
            }
            if (!IsReasonablePos(support))
            {
                vesselId = Guid.Empty;
                support = Database.DefaultSpawnPos;
            }
            var kind = vesselId == Guid.Empty ? SupportAnchorKind.Shore : SupportAnchorKind.Vessel;
            if (allowPrior && item.LastConfirmedKind == kind && item.LastConfirmedVesselId == vesselId &&
                string.IsNullOrEmpty(item.LastConfirmedSceneKey) && IsReasonablePos(item.LastConfirmedPos) &&
                (item.LastConfirmedPos - support).sqrMagnitude <= 3f * 3f) return;
            item.LastConfirmedKind = kind;
            item.LastConfirmedVesselId = vesselId;
            item.LastConfirmedSceneKey = "";
            item.LastConfirmedPos = support;
            item.LastConfirmedRot = Quaternion.identity;
        }

        internal static bool TrySetBeltPlacement(WorldDatabase db, ItemRecord item, Guid holder, int slot,
            bool allowLooseLeader)
        {
            if (db == null || item == null || item.ItemId == 0 || slot < 0 || slot >= 5 ||
                holder == Guid.Empty || !db.Players.TryGetValue(holder, out var player) ||
                player?.BeltItemIds == null || slot >= player.BeltItemIds.Length ||
                item.Placement == ItemPlacementKind.Tombstone ||
                (item.Placement == ItemPlacementKind.PlayerHand || item.Placement == ItemPlacementKind.PlayerBelt
                    ? item.HolderPlayerId != holder
                    : !allowLooseLeader || item.HolderPlayerId != Guid.Empty ||
                      (item.Placement != ItemPlacementKind.WorldShore && item.Placement != ItemPlacementKind.VesselDeck)))
                return false;
            uint occupied = player.BeltItemIds[slot];
            if (item.Placement == ItemPlacementKind.PlayerBelt && item.SlotKey == slot && occupied == item.ItemId)
                return true; // Ordinary repeated state is already reflected in both records.
            if (occupied != 0u && occupied != item.ItemId &&
                db.Items.TryGetValue(occupied, out var incumbent) && incumbent != null && incumbent.Placement == ItemPlacementKind.PlayerBelt)
                return false;
            foreach (var other in db.Items.Values)
                if (other != null && other.ItemId != item.ItemId && other.Placement == ItemPlacementKind.PlayerBelt &&
                    other.HolderPlayerId == holder && other.SlotKey == slot)
                    return false;

            ClearBeltSlot(db, item);
            player.BeltItemIds[slot] = item.ItemId;
            item.Placement = ItemPlacementKind.PlayerBelt;
            item.HolderPlayerId = holder;
            item.SlotKey = (byte)slot;
            item.ParentItemId = 0u;
            item.VesselId = Guid.Empty;
            item.SceneKey = "";
            return true;
        }

        internal static bool CanWithdrawBelt(ItemRecord item, Guid holder, uint revision)
            => item != null && item.Placement == ItemPlacementKind.PlayerBelt &&
               holder != Guid.Empty && item.HolderPlayerId == holder && revision > item.ItemRevision;

        private void RestoreBeltReplicaForWithdrawal(ActiveBubble bubble, WorldClientSession holder, ItemRecord item)
        {
            if (!_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) || leader.Stage != PeerJoinStage.Playing)
                return;
            // A re-elected leader may never have seen the held belt item's previous world copy.
            var spawn = BuildDirectItemSpawnMsg(item, null);
            spawn.Pos = holder.Routing.RealPos;
            spawn.Rot = Quaternion.identity;
            SendItemMessageToPeer(leader, spawn, BuildOwnershipMessage(item));
        }

        private bool BlocksPersonalCartOperation(ItemOperationBody operation, Guid actorPlayerId)
        {
            if (operation == null) return false;
            bool ForbiddenItem(int id) =>
                id > 0 && Database.Items.TryGetValue((uint)id, out var existing) &&
                !CargoCarrierOwnership.CanWithdraw(Database, existing, actorPlayerId);

            foreach (int id in operation.Consumed)
                if (ForbiddenItem(id)) return true;
            foreach (var state in operation.Changed)
                if (state.CargoPort >= 0 || ForbiddenItem(state.InstanceId) || ForbiddenItem(state.CrateId))
                    return true;
            foreach (var created in operation.Created)
                if (created.State.CargoPort >= 0 || ForbiddenItem(created.State.InstanceId) || ForbiddenItem(created.State.CrateId))
                    return true;
            if (operation is ItemOperationRequestMsg request)
            {
                foreach (var change in request.Changes)
                {
                    if ((change.Has(ItemOperationFields.Cargo) && change.Values.CargoPort >= 0) ||
                        ForbiddenItem(change.Values.InstanceId) ||
                        ForbiddenItem(change.Values.CrateId) ||
                        ForbiddenItem(change.IngredientId) ||
                        ForbiddenItem(change.OilSourceId) ||
                        ForbiddenItem(change.SaltTargetId))
                        return true;
                }
            }
            return false;
        }

        private void MarkWithdrawnCartSubtreeForPeers(WorldClientSession leaderSess, Guid previousCartOwner, uint rootItemId)
        {
            if (previousCartOwner == Guid.Empty || rootItemId == 0u) return;
            var subtree = CargoCarrierOwnership.CollectSubtreeParentFirst(Database, rootItemId);
            if (subtree.Count == 0) return;
            foreach (var peer in _sessionsById.Values)
            {
                if (peer == null || peer.PlayerId == previousCartOwner ||
                    (leaderSess != null && peer.SessionId == leaderSess.SessionId))
                    continue;
                if (peer.Stage != PeerJoinStage.Playing && peer.Stage != PeerJoinStage.WaitingCatchUpAck &&
                    peer.Stage != PeerJoinStage.LoadingBootstrap)
                    continue;
                for (int i = 0; i < subtree.Count; i++)
                    MarkPeerEvictedLiveItem(peer, subtree[i].ItemId);
            }
        }

        private struct AuthorizedMemberCartSale
        {
            internal uint LeaderNetId;
            internal long ExpiresAtMs;
        }
        private readonly Dictionary<uint, AuthorizedMemberCartSale> _authorizedMemberCartSaleDespawns =
            new Dictionary<uint, AuthorizedMemberCartSale>();

        private void AuthorizeMemberCartSaleDespawn(uint itemId, uint leaderNetId, long wallNowMs)
        {
            if (itemId == 0u || leaderNetId == 0u) return;
            if (_authorizedMemberCartSaleDespawns.Count >= 256)
            {
                var expired = new List<uint>();
                foreach (var kv in _authorizedMemberCartSaleDespawns)
                    if (wallNowMs >= kv.Value.ExpiresAtMs) expired.Add(kv.Key);
                for (int i = 0; i < expired.Count; i++) _authorizedMemberCartSaleDespawns.Remove(expired[i]);
            }
            _authorizedMemberCartSaleDespawns[itemId] = new AuthorizedMemberCartSale
            {
                LeaderNetId = leaderNetId,
                ExpiresAtMs = wallNowMs + 15000,
            };
        }

        private bool ConsumeAuthorizedMemberCartSaleDespawn(uint itemId, uint leaderNetId, long wallNowMs)
        {
            if (!_authorizedMemberCartSaleDespawns.TryGetValue(itemId, out var grant)) return false;
            _authorizedMemberCartSaleDespawns.Remove(itemId);
            return grant.LeaderNetId == leaderNetId && wallNowMs < grant.ExpiresAtMs;
        }

        private void RestoreCartReplicaForWithdrawal(ActiveBubble bubble, WorldClientSession holder, ItemRecord item)
        {
            if (item == null || !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                leader.Stage != PeerJoinStage.Playing || leader.SessionId == holder.SessionId)
                return;
            ItemRecord root = CargoCarrierOwnership.ResolveCartRoot(Database, item) ?? item;
            if (leader.RestoredCartReplicas != null &&
                leader.RestoredCartReplicas.TryGetValue(root.ItemId, out uint restoredRev) &&
                restoredRev == root.ItemRevision &&
                leader.EvictedLiveItems?.Contains(root.ItemId) != true)
                return;
            // Personal cart items are not replicated to other players (including the bubble leader).
            // Materialize a neutral replica (root + any nested contents) on the leader before the
            // withdrawal/sale request arrives on the same ordered channel.
            var subtree = CargoCarrierOwnership.CollectSubtreeParentFirst(Database, root.ItemId);
            for (int i = 0; i < subtree.Count; i++)
            {
                ItemRecord node = subtree[i];
                var spawn = BuildDirectItemSpawnMsg(node, null);
                spawn.CargoPort = -1;
                if (i == 0)
                {
                    spawn.HolderNetId = 0;
                    spawn.Pos = holder.Routing.RealPos;
                    spawn.Rot = Quaternion.identity;
                }
                SendItemMessageToPeer(leader, spawn, BuildOwnershipMessage(node));
            }
            (leader.RestoredCartReplicas ?? (leader.RestoredCartReplicas = new Dictionary<uint, uint>()))[root.ItemId] =
                root.ItemRevision;
        }

        private void SendPersonalCartRejection(ActiveBubble bubble, WorldClientSession requester, ItemRecord item,
            ItemRequestMsg request, string detail)
        {
            _transport.SendToPeer(requester.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new GameplayNoticeMsg
                {
                    Kind = GameplayNoticeKind.ActionUnavailable,
                    ActorNetId = requester.NetId,
                    Detail = detail,
                });
            if (item == null) return;
            if (!CargoCarrierOwnership.IsVisibleTo(Database, item, requester.PlayerId))
            {
                SendItemMessageToPeer(requester, new DespawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item,
                    InstanceId = unchecked((int)item.ItemId),
                }, null);
                return;
            }
            if (request.RequestId == 0) return;
            CoordFrame frame = CoordFrame.World;
            ushort boatIndex = ushort.MaxValue;
            Vector3 pos = item.LocalPos;
            Quaternion rot = item.LocalRot;
            if (item.VesselId != Guid.Empty && Database.Vessels.TryGetValue(item.VesselId, out var vessel) &&
                vessel != null && !vessel.IsStored && bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex))
            {
                frame = CoordFrame.Boat;
                boatIndex = vessel.BoatIndex;
                WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex, item.LocalPos, item.LocalRot, out pos, out rot);
            }
            uint holderNetId = 0;
            if ((item.Placement == ItemPlacementKind.PlayerHand || item.Placement == ItemPlacementKind.PlayerBelt) &&
                item.HolderPlayerId != Guid.Empty &&
                _onlineSessionByPlayerId.TryGetValue(item.HolderPlayerId, out uint hSid) &&
                _sessionsById.TryGetValue(hSid, out var hSess))
                holderNetId = hSess.NetId;
            var reply = new ItemStateMsg
            {
                InstanceId = unchecked((int)item.ItemId),
                PrefabIndex = item.PrefabIndex,
                Revision = Math.Max(1u, item.ItemRevision),
                Tick = Database.ServerTick,
                Requester = requester.NetId,
                RequestId = request.RequestId,
                HolderNetId = holderNetId,
                Frame = frame,
                BoatIndex = boatIndex,
                Pos = pos,
                Rot = rot,
                Vel = Vector3.zero,
                Sold = item.IsSold,
                Amount = item.Amount,
                Health = item.Health,
                Nailed = item.Nailed,
                CrateId = unchecked((int)item.ParentItemId),
                CargoPort = CargoCarrierIndex(item),
                InventorySlot = item.Placement == ItemPlacementKind.PlayerBelt ? item.SlotKey : -1,
                Attached = item.Placement == ItemPlacementKind.Fixture,
                Extras = item.ExtraValues ?? Array.Empty<float>(),
            };
            if (requester.Routing.SupportsScopedItemStreams && requester.Routing.BubbleEpoch == bubble.BubbleEpoch)
            {
                var w = new NetDataWriter();
                reply.Serialize(w);
                _transport.SendRawEnvelope(requester.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId, MsgType.ItemState,
                    new ArraySegment<byte>(w.Data, 0, w.Length));
            }
            else
            {
                _transport.SendToPeer(requester.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, reply);
            }
        }

        // A loose shore item can have been projected in a neighboring bubble or
        // in a bootstrap cut before the cart deposit. Those copies are obsolete
        // too. Only the owner receives cargo data; possible observers receive an
        // id-only removal, children before parents. Keep unrelated islands out
        // of this fanout unless the peer was actually sent the item before.
        private void EvictPersonalCartCopies(ActiveBubble bubble, ItemRecord cartRoot)
        {
            if (cartRoot == null || cartRoot.CargoCarrierOwnerPlayerId == Guid.Empty) return;
            var subtree = CargoCarrierOwnership.CollectSubtreeParentFirst(Database, cartRoot.ItemId);
            // A catch-up queue overflow can disconnect the recipient.
            foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (peer == null || CargoCarrierOwnership.IsVisibleTo(cartRoot, peer.PlayerId) ||
                    (peer.Stage != PeerJoinStage.Playing && peer.Stage != PeerJoinStage.WaitingCatchUpAck &&
                     peer.Stage != PeerJoinStage.LoadingBootstrap)) continue;
                bool member = bubble != null && peer.Stage == PeerJoinStage.Playing && bubble.MemberNetIds.Contains(peer.NetId);
                var known = peer.CartProjectionItems;
                if (!member && (known == null || known.Count == 0)) continue;
                for (int s = subtree.Count - 1; s >= 0; s--)
                {
                    uint id = subtree[s].ItemId;
                    // Outside the existing live bubble route, each removed
                    // identity needs its own delivery witness. Seeing a root
                    // isn't proof of a later-arriving child. The immutable
                    // join cut likewise isn't a live witness after removal.
                    if (!member && known?.Contains(id) != true) continue;
                    SendItemMessageToPeer(peer, new DespawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item,
                        InstanceId = unchecked((int)id),
                    }, null);
                    if (!_sessionsById.ContainsKey(peer.SessionId)) break;
                }
            }
        }

        private void RelayPersonalCartBubbleUpdate(ActiveBubble bubble, WorldClientSession sender, ItemRecord cartRoot,
            MsgType msgType, ArraySegment<byte> payload, DeliveryMethod method)
        {
            byte channel = PeerExt.ChannelFor(msgType);
            EvictPersonalCartCopies(bubble, cartRoot);
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (!_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out var peer) ||
                    peer == null || peer.Stage != PeerJoinStage.Playing)
                    continue;
                if (CargoCarrierOwnership.IsVisibleTo(cartRoot, peer.PlayerId))
                {
                    if (peer.SessionId == sender.SessionId) continue;
                    if (ScopedItemStreams.IsState(msgType) && peer.Routing.SupportsScopedItemStreams)
                    {
                        if (peer.Routing.BubbleEpoch != bubble.BubbleEpoch) continue;
                        _transport.SendRawEnvelope(peer.SessionId, channel, method, bubble.BubbleId,
                            bubble.BubbleEpoch, sender.NetId, msgType, payload);
                    }
                    else
                    {
                        var fanout = new WorldFanout(_transport, msgType, payload);
                        fanout.Send(peer.SessionId, channel, method);
                    }
                }
            }
        }

        private static void ClearBeltSlot(WorldDatabase db, ItemRecord item)
        {
            if (item.Placement != ItemPlacementKind.PlayerBelt ||
                !db.Players.TryGetValue(item.HolderPlayerId, out var p) || p?.BeltItemIds == null)
                return;
            for (int i = 0; i < p.BeltItemIds.Length; i++)
                if (p.BeltItemIds[i] == item.ItemId) p.BeltItemIds[i] = 0u;
        }

        internal static bool HasNonWorldSceneMetadata(string sceneKey)
        {
            if (string.IsNullOrEmpty(sceneKey))
                return false;
            return HasSceneStorageParent(sceneKey) || sceneKey.IndexOf("inv:", StringComparison.Ordinal) >= 0;
        }

        private static bool HasSceneStorageParent(string sceneKey) =>
            !string.IsNullOrEmpty(sceneKey) && sceneKey.IndexOf("parent:", StringComparison.Ordinal) >= 0;

        internal static bool TryExtractCargoInventorySlot(string sceneKey, out int invSlot)
        {
            invSlot = -1;
            if (string.IsNullOrEmpty(sceneKey))
                return false;
            int idx = sceneKey.IndexOf("inv:", StringComparison.Ordinal);
            if (idx < 0)
                return false;
            int start = idx + 4;
            int end = start;
            while (end < sceneKey.Length && sceneKey[end] >= '0' && sceneKey[end] <= '9')
                end++;
            return end > start && int.TryParse(sceneKey.Substring(start, end - start), out invSlot);
        }

        private bool HandleBubbleLeaderItemExtra(ActiveBubble stateBubble, ItemExtraStateMsg extra)
        {
            if (extra == null || extra.InstanceId <= 0 || !AreFloatsFinite(extra.Values))
                return false;
            uint iid = unchecked((uint)extra.InstanceId);
            if (IsDeckAuthorityPending(itemId: iid)) return false;
            if (!Database.Items.TryGetValue(iid, out ItemRecord rec) || rec == null)
                return true;
            if (rec.Placement == ItemPlacementKind.Tombstone)
                return false;
            if (!IsItemInBubbleScope(rec, stateBubble))
                return false;
            if (extra.Values != null && extra.Values.Length > 0)
            {
                if (rec.ExtraValues == null || rec.ExtraValues.Length < 5)
                    rec.ExtraValues = new float[5];
                for (int i = 0; i < 5 && i < extra.Values.Length; i++)
                    rec.ExtraValues[i] = extra.Values[i];
            }
            return true;
        }

        private bool HasMissionCargoOnVessel(Guid vesselId)
        {
            if (vesselId == Guid.Empty) return false;
            foreach (var cr in Database.Contracts.Values)
            {
                if (cr?.CargoItemIds == null) continue;
                for (int i = 0; i < cr.CargoItemIds.Count; i++)
                {
                    if (Database.Items.TryGetValue(cr.CargoItemIds[i], out ItemRecord item) &&
                        Database.IsItemAttachedToVessel(item, vesselId))
                    {
                        return true;
                    }
                }
            }
            foreach (uint mid in _liveMissionCargoItemIds)
            {
                if (Database.Items.TryGetValue(mid, out ItemRecord item) &&
                    Database.IsItemAttachedToVessel(item, vesselId))
                {
                    return true;
                }
            }
            return false;
        }

        private int RecordRecentShopTaken(ShopTakenMsg msg, long logicNowMs, bool preserveDeadline)
        {
            PruneRecentShopTaken(logicNowMs);
            for (int i = 0; i < _recentShopTaken.Count; i++)
            {
                RecentShopTakenEntry existing = _recentShopTaken[i];
                if (existing.PrefabIndex == msg.PrefabIndex && (Config.VanillaShelfReservations
                    ? NativeShelfGeometry.Same(existing.Pos, msg.Pos) : (existing.Pos - msg.Pos).sqrMagnitude < 0.01f))
                {
                    if (!preserveDeadline)
                    {
                        existing.ExpiresAtLogicMs = logicNowMs + ShopTakenMsg.RespawnMs;
                        _recentShopTaken[i] = existing;
                    }
                    return (int)(existing.ExpiresAtLogicMs - logicNowMs);
                }
            }
            if (_recentShopTaken.Count >= 256)
                _recentShopTaken.RemoveAt(0);
            _recentShopTaken.Add(new RecentShopTakenEntry
            {
                ExpiresAtLogicMs = logicNowMs + ShopTakenMsg.RespawnMs,
                PrefabIndex = msg.PrefabIndex,
                Pos = msg.Pos,
            });
            return ShopTakenMsg.RespawnMs;
        }

        private void PruneRecentShopTaken(long logicNowMs)
        {
            for (int i = _recentShopTaken.Count - 1; i >= 0; i--)
            {
                if (logicNowMs >= _recentShopTaken[i].ExpiresAtLogicMs)
                    _recentShopTaken.RemoveAt(i);
            }
        }

        private void ReplayRecentShopTakenToSession(WorldClientSession session, long logicNowMs)
        {
            if (session == null || _recentShopTaken.Count == 0) return;
            PruneRecentShopTaken(logicNowMs);
            Vector3 playerPos = session.Routing.RealPos;
            for (int i = 0; i < _recentShopTaken.Count; i++)
            {
                RecentShopTakenEntry entry = _recentShopTaken[i];
                if ((entry.Pos - playerPos).sqrMagnitude > 3000f * 3000f) continue;
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ShopTakenMsg
                {
                    PrefabIndex = entry.PrefabIndex,
                    Pos = entry.Pos,
                    RemainingMs = (int)(entry.ExpiresAtLogicMs - logicNowMs),
                });
            }
        }

        internal const float NearbyShoreHydrationRadius = 120f;
        private const int ShoreHydrationSendBudget = 24, ShoreHydrationScanBudget = 512;
        private sealed class ShoreHydrationCursor
        {
            public uint Bubble;
            public Vector3 Viewer;
            public long ScanAgainAt;
            public int Next, GridOffset;
            public readonly List<uint> Rows = new List<uint>();
        }
        private readonly Dictionary<WorldClientSession, ShoreHydrationCursor> _shoreHydration =
            new Dictionary<WorldClientSession, ShoreHydrationCursor>();
        private long _nextShoreHydrationAt;

        private static bool IsLooseShoreHydrationRoot(ItemRecord item)
            => item != null && item.ItemId != 0 && item.ItemId <= int.MaxValue && item.PrefabIndex > 0 &&
               item.ItemRevision != 0 && item.Placement == ItemPlacementKind.WorldShore && item.IsSold && !item.Nailed &&
               item.ParentItemId == 0 && item.VesselId == Guid.Empty && item.HolderPlayerId == Guid.Empty &&
               !HasNonWorldSceneMetadata(item.SceneKey) && item.NativeSocket == NativeSocketKind.None && !item.NativeWall.HasValue &&
               IsReasonablePos(item.LocalPos) && IsFinite(item.LocalRot);

        internal static bool IsNearbyShoreHydrationItem(ItemRecord item, Vector3 viewer)
            => IsLooseShoreHydrationRoot(item) && IsReasonablePos(viewer) &&
                (item.LocalPos - viewer).sqrMagnitude <= NearbyShoreHydrationRadius * NearbyShoreHydrationRadius;

        private static int HydrationCell(float v) => (int)Math.Floor(v / NearbyShoreHydrationRadius);
        private static long HydrationCellKey(int x, int z) => ((long)x << 32) | (uint)z;
        private Dictionary<long, List<ItemRecord>> BuildShoreHydrationGrid()
        {
            var grid = new Dictionary<long, List<ItemRecord>>();
            BeginCargoAgeRouteGrid();
            foreach (var item in Database.Items.Values)
            {
                IndexCargoAgeRouteItem(item);
                if (!IsLooseShoreHydrationRoot(item) || PrefabAuthority.Hidden.Contains(item.ItemId) ||
                    !Database.AllowsPrefab(item.PrefabIndex)) continue;
                long key = HydrationCellKey(HydrationCell(item.LocalPos.x), HydrationCell(item.LocalPos.z));
                if (!grid.TryGetValue(key, out var rows)) grid[key] = rows = new List<ItemRecord>();
                rows.Add(item);
            }
            return grid;
        }

        // At most nine cells, 512 candidates, 512 retained IDs per viewer. A
        // rotating offset lets every row in an unusually crowded port be seen.
        private static void FillNearbyShoreHydrationRows(ShoreHydrationCursor cursor,
            Dictionary<long, List<ItemRecord>> grid, Vector3 viewer, long nowMs)
        {
            var cells = new List<List<ItemRecord>>(9);
            int x = HydrationCell(viewer.x), z = HydrationCell(viewer.z), total = 0;
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                    if (grid.TryGetValue(HydrationCellKey(x + dx, z + dz), out var rows))
                    { cells.Add(rows); total += rows.Count; }
            cursor.Rows.Clear();
            cursor.Next = 0;
            if (total == 0) { cursor.GridOffset = 0; cursor.ScanAgainAt = nowMs + 15000; return; }
            int start = cursor.GridOffset % total, examined = 0;
            int budget = Math.Min(ShoreHydrationScanBudget, total);
            // The interval can wrap once. Skipping entire buckets is O(9).
            for (int pass = 0; pass < 2 && examined < budget; pass++)
            {
                int skip = pass == 0 ? start : 0;
                foreach (var rows in cells)
                {
                    if (skip >= rows.Count) { skip -= rows.Count; continue; }
                    for (int i = skip; i < rows.Count && examined < budget; i++, examined++)
                        if (IsNearbyShoreHydrationItem(rows[i], viewer)) cursor.Rows.Add(rows[i].ItemId);
                    skip = 0;
                    if (examined >= budget) break;
                }
            }
            cursor.GridOffset = (start + examined) % total;
            cursor.ScanAgainAt = nowMs + (total > budget ? 1000 : 15000);
        }

        // The authority may have loaded a native cargo item long before a distant
        // joiner's scene did, and a stationary row emits no new pose. Replay the
        // durable current root identity after entering range or changing bubble,
        // never the entire global save manifest. Retry occasionally after scene load.
        private void PumpNearbyShoreHydration(long nowMs)
        {
            if (nowMs < _nextShoreHydrationAt) return;
            _nextShoreHydrationAt = nowMs + 1000;
            foreach (var obsolete in new List<WorldClientSession>(_shoreHydration.Keys))
                if (obsolete.Stage != PeerJoinStage.Playing ||
                    !_sessionsByNetId.TryGetValue(obsolete.NetId, out var active) || !ReferenceEquals(active, obsolete))
                    _shoreHydration.Remove(obsolete);
            Dictionary<long, List<ItemRecord>> grid = null; // one global scan at most per pump
            foreach (var session in _sessionsByNetId.Values)
            {
                if (session.Stage != PeerJoinStage.Playing || session.Routing.BubbleId == 0 ||
                    !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var bubble) ||
                    !bubble.MemberNetIds.Contains(session.NetId)) continue;
                if (bubble.LeaderNetId == 0) { _shoreHydration.Remove(session); continue; }
                if (!_shoreHydration.TryGetValue(session, out var cursor))
                    _shoreHydration[session] = cursor = new ShoreHydrationCursor();
                Vector3 viewer = session.Routing.RealPos;
                if (!IsReasonablePos(viewer)) continue;
                bool moved = cursor.Bubble != bubble.BubbleId || (cursor.Viewer - viewer).sqrMagnitude > 40f * 40f;
                if (moved || (cursor.Next >= cursor.Rows.Count && nowMs >= cursor.ScanAgainAt))
                {
                    if (moved) cursor.GridOffset = 0;
                    cursor.Bubble = bubble.BubbleId;
                    cursor.Viewer = viewer;
                    FillNearbyShoreHydrationRows(cursor, grid ??= BuildShoreHydrationGrid(), viewer, nowMs);
                }
                int sent = 0, examined = 0;
                while (cursor.Next < cursor.Rows.Count && sent < ShoreHydrationSendBudget && examined++ < 64)
                {
                    uint id = cursor.Rows[cursor.Next++];
                    if (!Database.Items.TryGetValue(id, out var item) || !IsNearbyShoreHydrationItem(item, viewer)) continue;
                    var snapshot = BuildDirectItemSpawnMsg(item, null);
                    // Ordinary authoritative snapshot; unlike explicit baseline restore
                    // this cannot revive a retired client incarnation or reset a live pose.
                    snapshot.IsBaselineItem = false;
                    snapshot.Tick = Database.ServerTick;
                    SendItemMessageToPeer(session, snapshot, BuildOwnershipMessage(item));
                    sent++;
                }
            }
            PumpCargoAgeRouting();
        }

        // Cabins move with vessels. Global live updates keep this baseline current across bubble changes.
        private void ReplayCabinDoors(WorldClientSession session)
        {
            foreach (var vessel in Database.Vessels.Values)
            {
                if (vessel.IsStored || vessel.CabinDoors == null) continue;
                foreach (var door in vessel.CabinDoors)
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        new HouseDoorMsg { BoatIndex = vessel.BoatIndex, VesselId = vessel.VesselId,
                            Generation = vessel.Generation, Door = door, Open = true });
            }
        }

        private void ReplayBubbleWorldState(WorldClientSession session, long logicNowMs)
        {
            ReplayRecentShopTakenToSession(session, logicNowMs);
            ReplayConsumableShelves(session);
            foreach (var door in _houseDoorStates)
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    new HouseDoorMsg { Door = door.Key, Open = door.Value });

            double nowHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            foreach (var spot in _forageRespawnHours)
            {
                if (spot.Value <= nowHours) continue;
                float remaining = double.IsPositiveInfinity(spot.Value) ? -999f : (float)(spot.Value - nowHours);
                if (!double.IsPositiveInfinity(spot.Value) && remaining <= 0f) continue;
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    new ForageTakenMsg { Spawner = spot.Key, Cooldown = remaining });
            }
        }

    }
}
