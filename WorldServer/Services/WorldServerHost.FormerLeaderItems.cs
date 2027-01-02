using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // A leader keeps creating items until it learns that the bubble has a new leader, and it never sends
        // them again. For a short time after the change the server accepts its new items, each id once.
        private const long FormerLeaderGraceMs = 10000;
        // An unanswered handover is retried, so a frozen deck can outlast the grace time.
        private const long FormerLeaderDeckWaitMs = 60000;
        private const int MaxFormerLeaderSpawns = 256;

        private struct FormerLeaderSpawn
        {
            public WorldClientSession Creator;
            public SpawnObjectMsg Item;
            public long DeadlineMs;
        }

        private readonly List<FormerLeaderSpawn> _formerLeaderSpawns = new List<FormerLeaderSpawn>();
        // Separate from the bounded, expiring T16 queue. The original issue's
        // outstanding GoodCount bounds these reservations, even during a frozen deck.
        private readonly List<FormerLeaderSpawn> _pendingFreightSpawns = new List<FormerLeaderSpawn>();

        // Same immutable shape restrictions as the actual item registration.
        // A malformed container spawn cannot reserve a place in a mission forever.
        private bool ValidBoundFreightSpawnShape(WorldClientSession session, SpawnObjectMsg item) =>
            session.SupportsBoundMissionCargo && item.Kind == (byte)NetObjKind.Item && item.InstanceId > 0 &&
            item.PrefabIndex > 0 && !item.IsSnapshot && !item.IsBaselineItem && !item.StarterItem &&
            item.AuthorRequester == 0 && item.CrateId == 0 && item.InventorySlot < 0 && item.CargoPort < 0 &&
            item.MissionIndex >= 0 && item.MissionIndex < session.SpawningFreight.Length &&
            !IsManagedConsumablePrefab(session, item.PrefabIndex);

        private int RemainingFreightIssue(WorldClientSession session, SpawnObjectMsg item)
        {
            if (session == null || !session.SupportsBoundMissionCargo || item.FreightId == System.Guid.Empty ||
                item.MissionIndex < 0 || item.MissionIndex >= session.SpawningFreight.Length ||
                !_sessionsById.TryGetValue(session.SessionId, out var current) || !ReferenceEquals(current, session) ||
                !session.SpawningFreight[item.MissionIndex].OwnsIssue(session, item.FreightId) ||
                !Database.Players.TryGetValue(session.PlayerId, out var actor) ||
                session.SpawningFreight[item.MissionIndex].Crew != actor.CrewId) return 0;
            return Economy.RemainingFreight(actor.CrewId, item.MissionIndex, item.FreightId, item.PrefabIndex);
        }

        private void ReceiveBoundFreightSpawn(WorldClientSession session, SpawnObjectMsg item)
        {
            // A repeated committed identity is not extra cargo. Never despawn it.
            if (Database.Items.ContainsKey((uint)item.InstanceId)) return;
            if (_pendingFreightSpawns.Exists(p => ReferenceEquals(p.Creator, session) &&
                p.Item.InstanceId == item.InstanceId)) return;
            int remaining = ValidBoundFreightSpawnShape(session, item) ? RemainingFreightIssue(session, item) : 0;
            int reserved = 0;
            foreach (var p in _pendingFreightSpawns)
                if (ReferenceEquals(p.Creator, session) && p.Item.MissionIndex == item.MissionIndex &&
                    p.Item.FreightId == item.FreightId) reserved++;
            if (remaining <= reserved)
            {
                TakeBackFormerLeaderItem(session, item);
                return;
            }
            var pending = new FormerLeaderSpawn { Creator = session, Item = item };
            // Do not reorder later crates ahead of a still waiting crate of this issue.
            if (reserved > 0 || !TryApplyFormerLeaderSpawn(pending, boundFreight: true))
                _pendingFreightSpawns.Add(pending);
        }

        // A departure is a server-side cut, not a permission to write whatever
        // happens to be in the merged bubble afterwards. Retain the old scope
        // only for a demoted session and only while late work may remain.
        private sealed class FormerLeaderCut
        {
            public WorldClientSession Former;
            public long LostAtMs;
            public uint BubbleId, Epoch;
            public bool Repeated;
            public readonly HashSet<ushort> ReadyBoats = new HashSet<ushort>();
            public readonly Dictionary<ushort, FormerLeaderBoatCut> Boats = new Dictionary<ushort, FormerLeaderBoatCut>();
            public readonly Dictionary<uint, CartActor> Members = new Dictionary<uint, CartActor>();
            public readonly Dictionary<uint, FormerLeaderItemCut> Items = new Dictionary<uint, FormerLeaderItemCut>();
        }

        private struct FormerLeaderBoatCut
        {
            public System.Guid Vessel;
            public uint Generation;
        }

        private sealed class FormerLeaderItemCut
        {
            public ItemRecord Row;
            public bool MoveSeen, RemovalSeen, Changed;
            public VesselHandoverSnapshotMsg OfferedFinal;
            public long OfferedFinalOrder, CommittedFinalOrder, CommittedFinalTick;
        }

        private struct FormerLeaderMutation
        {
            public FormerLeaderCut Cut;
            public FormerLeaderItemCut Item;
            public uint Id;
            public ItemStateMsg State; // null for removal
            public DespawnObjectMsg Removal;
            public long DeadlineMs, ReceiveOrder;
        }

        private struct FormerLeaderQueueBarrier
        {
            public ScopedLease Lease;
            public long LastDemotion;
        }

        // Readiness is a proof about this reliable ordered transport session,
        // never the player's durable identity. A disconnected session is not
        // kept alive by the table; a reconnect cannot inherit a proof.
        private readonly ConditionalWeakTable<WorldClientSession, Dictionary<ushort, FormerLeaderQueueBarrier>> _formerLeaderQueueBarriers =
            new ConditionalWeakTable<WorldClientSession, Dictionary<ushort, FormerLeaderQueueBarrier>>();

        /// <summary>Called only for a newly committed, exact LeaseReady on Interactive/ReliableOrdered.</summary>
        private void RecordFormerLeaderQueueBarrier(WorldClientSession holder, ScopedLease ready)
        {
            if (holder.LostLeaderAtMs == 0) return; // the first tenure needs no additional barrier
            _formerLeaderQueueBarriers.GetOrCreateValue(holder)[ready.Boat] =
                new FormerLeaderQueueBarrier { Lease = ready, LastDemotion = holder.LostLeaderAtMs };
        }

        private bool HasFormerLeaderQueueBarrier(WorldClientSession former, ActiveBubble old, VesselRecord vessel)
        {
            return RequiresScopedAuthorityV1 &&
                _formerLeaderQueueBarriers.TryGetValue(former, out var byBoat) &&
                byBoat.TryGetValue(vessel.BoatIndex, out var proof) && proof.LastDemotion == former.LostLeaderAtMs &&
                _scopedLeases.TryGetValue(vessel.BoatIndex, out var current) && proof.Lease.Equals(current) &&
                !Handovers.HasActiveHandover(vessel.BoatIndex) && ScopedLeaseStillOwns(vessel, old);
        }

        private bool HasFormerLeaderItemBarrier(FormerLeaderCut cut, ItemRecord row)
        {
            if (!cut.Repeated) return true;
            // A departing leader's own held shop sale is bound to their player identity,
            // never a stale vessel pose from an earlier tenure.
            if (row != null && row.Placement == ItemPlacementKind.PlayerHand && row.HolderPlayerId == cut.Former.PlayerId)
                return true;
            // Raw ItemState and DespawnObject have no producer epoch. On a
            // second/later demotion, a packet may still be from the first
            // tenure. Only a new matched Ready on the same ordered lane drains
            // that ambiguity. Shore and unscoped items have no such proof.
            for (int depth = 0; row != null && depth < 8; depth++)
            {
                if (row.ParentItemId == 0)
                    return row.VesselId != System.Guid.Empty && Database.Vessels.TryGetValue(row.VesselId, out var root) &&
                        cut.ReadyBoats.Contains(root.BoatIndex) && IsCurrentFormerLeaderBoat(cut, root.BoatIndex) &&
                        (row.Placement == ItemPlacementKind.VesselDeck || row.Placement == ItemPlacementKind.Container ||
                         row.Placement == ItemPlacementKind.Fixture);
                Database.Items.TryGetValue(row.ParentItemId, out row);
            }
            return false;
        }

        private readonly Dictionary<WorldClientSession, FormerLeaderCut> _formerLeaderCuts =
            new Dictionary<WorldClientSession, FormerLeaderCut>();
        private readonly List<FormerLeaderMutation> _formerLeaderMutations = new List<FormerLeaderMutation>();
        private long _formerLeaderReceiveOrder;

        private void CaptureFormerLeaderCuts(List<ActiveBubble> previous, ClusterStepResult step, long nowMs)
        {
            foreach (var old in previous)
            {
                if (old.LeaderNetId == 0 || !_sessionsByNetId.TryGetValue(old.LeaderNetId, out var former) ||
                    !former.Routing.IsBubbleLeader) continue;
                if (!step.PlayerToBubbleId.TryGetValue(former.NetId, out uint nextId)) continue;
                var next = step.Bubbles.Find(b => b.BubbleId == nextId);
                if (next == null || next.LeaderNetId == former.NetId) continue;
                var cut = new FormerLeaderCut { Former = former, LostAtMs = System.Math.Max(1L, nowMs),
                    BubbleId = old.BubbleId, Epoch = old.BubbleEpoch, Repeated = former.LostLeaderAtMs != 0 };
                foreach (uint netId in old.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out var member) && member.Routing.BubbleId == old.BubbleId)
                        cut.Members[netId] = new CartActor(member);
                foreach (ushort boat in old.SimulatedBoatIndices)
                    if (Database.TryGetVesselByBoatIndex(boat, out var vessel))
                    {
                        cut.Boats[boat] = new FormerLeaderBoatCut { Vessel = vessel.VesselId, Generation = vessel.Generation };
                        if (cut.Repeated && HasFormerLeaderQueueBarrier(former, old, vessel)) cut.ReadyBoats.Add(boat);
                    }
                foreach (var row in Database.Items.Values)
                    if (row != null &&
                        (IsUnheldFormerLeaderItem(row) ||
                         (row.Placement == ItemPlacementKind.PlayerHand && row.HolderPlayerId == former.PlayerId)) &&
                        IsItemInBubbleScope(row, old) && HasFormerLeaderItemBarrier(cut, row))
                        cut.Items[row.ItemId] = new FormerLeaderItemCut { Row = row.Clone() };
                _formerLeaderCuts[former] = cut;
            }
        }

        private bool IsUnheldFormerLeaderItem(ItemRecord row)
        {
            // A crate in somebody's hand/belt has player custody even when the
            // child row itself still has ordinary container placement.
            uint id = row.ItemId;
            for (int depth = 0; id != 0 && depth < 8; depth++)
            {
                if (!Database.Items.TryGetValue(id, out var current) || current == null ||
                    current.Placement == ItemPlacementKind.Tombstone ||
                    current.Placement == ItemPlacementKind.PlayerHand || current.Placement == ItemPlacementKind.PlayerBelt ||
                    current.HolderPlayerId != System.Guid.Empty) return false;
                id = current.ParentItemId;
            }
            return id == 0;
        }

        private static bool SameFormerLeaderRow(ItemRecord a, ItemRecord b)
        {
            if (a == null || b == null || a.NativeSocket != b.NativeSocket || !a.NativeWall.Equals(b.NativeWall) ||
                a.NativeSocketReleaseRevision != b.NativeSocketReleaseRevision || a.NativeConsumeRevision != b.NativeConsumeRevision ||
                a.CargoStorageStayRevision != b.CargoStorageStayRevision || !a.LastLoosePose.Equals(b.LastLoosePose) ||
                a.AtomicMissionFenceLifecycle != b.AtomicMissionFenceLifecycle || a.AtomicMissionFenceRevision != b.AtomicMissionFenceRevision ||
                a.AtomicMissionRecoveryFence != b.AtomicMissionRecoveryFence ||
                a.OwnerPlayerId != b.OwnerPlayerId || a.OwnerCrewId != b.OwnerCrewId ||
                a.CargoCarrierOwnerPlayerId != b.CargoCarrierOwnerPlayerId ||
                a.ExtraValues.Length != b.ExtraValues.Length) return false;
            for (int i = 0; i < a.ExtraValues.Length; i++)
                if (!a.ExtraValues[i].Equals(b.ExtraValues[i])) return false;
            using var left = new MemoryStream(); using var right = new MemoryStream();
            using (var w = new BinaryWriter(left, System.Text.Encoding.UTF8, true)) WorldDatabase.WriteItem(w, a, 7);
            using (var w = new BinaryWriter(right, System.Text.Encoding.UTF8, true)) WorldDatabase.WriteItem(w, b, 7);
            // The persisted projection includes geometry, lifecycle and accepted
            // scalar changes, including same-revision pose updates.
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left.GetBuffer()[i] != right.GetBuffer()[i]) return false;
            return true;
        }

        private void MarkFormerLeaderItemChanged(uint id, FormerLeaderCut except = null)
        {
            foreach (var cut in _formerLeaderCuts.Values)
                if (cut != except && cut.Items.TryGetValue(id, out var entry)) entry.Changed = true;
        }

        private bool IsCurrentFormerLeaderBoat(FormerLeaderCut cut, ushort boat)
        {
            return cut.Boats.TryGetValue(boat, out var previous) && Database.TryGetVesselByBoatIndex(boat, out var vessel) &&
                !vessel.IsStored && previous.Vessel == vessel.VesselId && previous.Generation == vessel.Generation;
        }

        private static bool IsFormerLeaderHeldSale(FormerLeaderCut cut, ItemRecord row, DespawnObjectMsg removal) =>
            removal != null && removal.WalletTrade &&
            row.Placement == ItemPlacementKind.PlayerHand && row.HolderPlayerId == cut.Former.PlayerId;

        private bool IsCurrentFormerLeaderItem(FormerLeaderCut cut, ItemRecord row)
        {
            for (int depth = 0; row != null && depth < 8; depth++)
            {
                if (!cut.Items.TryGetValue(row.ItemId, out var entry) || entry.Changed ||
                    !SameFormerLeaderRow(entry.Row, row)) return false;
                if (row.Placement != ItemPlacementKind.PlayerHand &&
                    row.VesselId != System.Guid.Empty && (!Database.Vessels.TryGetValue(row.VesselId, out var anchor) ||
                    !IsCurrentFormerLeaderBoat(cut, anchor.BoatIndex))) return false;
                if (row.ParentItemId == 0) return true;
                Database.Items.TryGetValue(row.ParentItemId, out row);
            }
            return false;
        }

        // Final is an observation from the departing simulator itself. When its
        // exact overlay is committed by the replacement, update only that old
        // cut's unchanged preimage: a queued removal still belongs to the old
        // item, while an older pose must not undo the Final. Never rebase a cut
        // after another producer or another item operation changed its row.
        private FormerLeaderItemCut FormerLeaderFinalItem(ItemRecord row, VesselHandoverSnapshotMsg snapshot, uint producer)
        {
            if (!Handovers.TryGetActive(snapshot.BoatIndex, out var pending) ||
                pending.Stage != HandoverStage.SnapshotForwarded || pending.OldLeaderNetId != producer ||
                pending.NewLeaderNetId == producer || pending.HandoverId != snapshot.HandoverId ||
                pending.NewEpoch != snapshot.NewEpoch || pending.VesselId != row.VesselId ||
                !ReferenceEquals(pending.OfferedSnapshot, snapshot)) return null;
            foreach (var cut in _formerLeaderCuts.Values)
                if (cut.Former.NetId == producer && !cut.Former.Routing.IsBubbleLeader &&
                    cut.Former.LostLeaderAtMs == cut.LostAtMs && pending.StartedAtMs >= cut.LostAtMs &&
                    IsCurrentFormerLeaderBoat(cut, snapshot.BoatIndex) && IsCurrentFormerLeaderItem(cut, row))
                    return cut.Items[row.ItemId];
            return null;
        }

        private void ObserveFormerLeaderFinalOffer(ItemRecord row, VesselHandoverSnapshotMsg snapshot, uint producer)
        {
            var entry = FormerLeaderFinalItem(row, snapshot, producer);
            if (entry == null) return;
            entry.OfferedFinal = snapshot;
            entry.OfferedFinalOrder = ++_formerLeaderReceiveOrder;
        }

        private void CommitFormerLeaderFinalPose(ItemRecord row, VesselRecord vessel, DeckItemPoseDto live,
            VesselHandoverSnapshotMsg snapshot, uint producer)
        {
            var entry = FormerLeaderFinalItem(row, snapshot, producer);
            ApplyDeckPose(row, vessel.VesselId, live.LocalPos, live.LocalRot, live.ItemRevision);
            if (entry == null || !ReferenceEquals(entry.OfferedFinal, snapshot)) return;
            entry.Row = row.Clone();
            entry.CommittedFinalTick = snapshot.Tick;
            entry.CommittedFinalOrder = entry.OfferedFinalOrder;
            entry.OfferedFinal = null;
        }

        private bool TryReceiveFormerLeaderMutation(WorldClientSession session, byte channel, DeliveryMethod method,
            MsgType type, System.ArraySegment<byte> payload)
        {
            if (type != MsgType.ItemState && type != MsgType.DespawnObject || session.Stage != PeerJoinStage.Playing ||
                session.Routing.IsBubbleLeader || !_formerLeaderCuts.TryGetValue(session, out var cut)) return false;
            // No late member packet may enter the ordinary state path. Only the
            // exact last demotion can be used, and only within its grace time.
            long nowMs = CurrentLogicMs();
            if (cut.LostAtMs != session.LostLeaderAtMs || nowMs - cut.LostAtMs > FormerLeaderGraceMs) return false;
            if (channel != PeerExt.InteractiveChannel || method != DeliveryMethod.ReliableOrdered) return true;
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage message = Protocol.ReadBody(type, reader);
            var state = message as ItemStateMsg;
            int id = state != null ? state.InstanceId : message is DespawnObjectMsg despawn &&
                despawn.Kind == (byte)NetObjKind.Item ? despawn.InstanceId : 0;
            if (id <= 0 || !reader.EndOfData || !cut.Items.TryGetValue((uint)id, out var entry) || entry.Changed) return true;
            if (state != null)
            {
                // Held items captured for shopkeeper sales may only settle as WalletTrade despawns.
                if (entry.Row.Placement == ItemPlacementKind.PlayerHand) return true;
                uint revision = System.Math.Max(1u, state.Revision);
                var previousPose = entry.Row.LastLoosePose;
                if (entry.MoveSeen || entry.RemovalSeen || state.HolderNetId != 0 || state.InventorySlot >= 0 ||
                    state.PrefabIndex != entry.Row.PrefabIndex || revision < entry.Row.ItemRevision ||
                    !IsFinite(state.Pos) || !IsFinite(state.Rot) || !IsFinite(state.Vel) ||
                    previousPose.Matches(cut.BubbleId, cut.Epoch, session.NetId, revision) && state.SampleTick < previousPose.SampleTick ||
                    !state.Sold || (state.Frame != CoordFrame.World && state.Frame != CoordFrame.Boat) ||
                    ((state.Frame == CoordFrame.Boat || state.BoatIndex != 0 && state.BoatIndex != ushort.MaxValue) &&
                     !IsCurrentFormerLeaderBoat(cut, state.BoatIndex))) return true;
                if (state.CrateId > 0 && (!cut.Items.TryGetValue((uint)state.CrateId, out var parent) || parent.Changed)) return true;
                entry.MoveSeen = true;
            }
            else
            {
                var dso = message as DespawnObjectMsg;
                if (entry.Row.Placement == ItemPlacementKind.PlayerHand && (dso == null || !dso.WalletTrade)) return true;
                if (entry.RemovalSeen) return true;
                entry.RemovalSeen = true;
            }
            var late = new FormerLeaderMutation { Cut = cut, Item = entry, Id = (uint)id, State = state,
                Removal = message as DespawnObjectMsg,
                DeadlineMs = nowMs + FormerLeaderDeckWaitMs, ReceiveOrder = ++_formerLeaderReceiveOrder };
            if ((_formerLeaderMutations.Exists(m => m.Cut == cut) || !TryApplyFormerLeaderMutation(late)) &&
                _formerLeaderMutations.Count < MaxFormerLeaderSpawns)
                _formerLeaderMutations.Add(late);
            return true;
        }

        private bool TryApplyFormerLeaderMutation(FormerLeaderMutation late)
        {
            var cut = late.Cut;
            // A queued operation survives disconnect, but not a subsequent
            // leadership lease or a newer accepted item observation.
            if (late.Item.Changed || cut.Former.Routing.IsBubbleLeader || cut.Former.LostLeaderAtMs != cut.LostAtMs ||
                !_formerLeaderCuts.TryGetValue(cut.Former, out var currentCut) || currentCut != cut ||
                !Database.Items.TryGetValue(late.Id, out var row) ||
                (!IsUnheldFormerLeaderItem(row) && !(late.State == null && IsFormerLeaderHeldSale(cut, row, late.Removal))) ||
                !IsCurrentFormerLeaderItem(cut, row)) return true;
            var st = late.State;
            if (st != null && late.Item.CommittedFinalOrder != 0 && System.Math.Max(1u, st.Revision) <= row.ItemRevision &&
                (st.Tick < late.Item.CommittedFinalTick ||
                 st.Tick == late.Item.CommittedFinalTick && late.ReceiveOrder < late.Item.CommittedFinalOrder)) return true;
            if (st != null && IsHandoverItemState(st) || IsDeckAuthorityPending(itemId: late.Id)) return false;
            ActiveBubble bubble = null;
            // Prefer the current authority for this item, not the former
            // player's possibly new group. A split can leave the deck behind.
            if (Clusterer.CurrentBubbles.TryGetValue(cut.Former.Routing.BubbleId, out var memberBubble) &&
                memberBubble.LeaderNetId != cut.Former.NetId && IsItemInBubbleScope(row, memberBubble)) bubble = memberBubble;
            else foreach (var current in Clusterer.CurrentBubbles.Values)
                if (current.LeaderNetId != cut.Former.NetId && IsItemInBubbleScope(row, current))
                {
                    if (bubble != null) return true; // Ambiguous shore authority.
                    bubble = current;
                }
            if (bubble == null || bubble.LeaderNetId == 0 || !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader)) return true;
            if (st == null)
            {
                // Ordinary removals need their own WAL entry. Sales are durable
                // only together with the seller's matching wallet change.
                var remove = late.Removal;
                if (!HandleBubbleLeaderDespawnObject(bubble, remove, durableFormerLeader: !remove.WalletTrade, remover: cut.Former)) return true;
                MarkFormerLeaderItemChanged(late.Id);
                foreach (uint netId in bubble.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out var peer)) SendItemMessageToPeer(peer, remove, null);
                return true;
            }
            if (st.Frame == CoordFrame.Boat && !IsCurrentFormerLeaderBoat(cut, st.BoatIndex)) return true;
            if (st.CrateId > 0 && (!Database.Items.TryGetValue((uint)st.CrateId, out var parent) ||
                !IsUnheldFormerLeaderItem(parent) || !IsCurrentFormerLeaderItem(cut, parent))) return true;
            if (IsManagedConsumablePrefab(leader, row.PrefabIndex) &&
                (st.PrefabIndex != row.PrefabIndex || row.Amount != st.Amount || st.Details?.RecipeKind > 0)) return true;
            // Preserve only the identity and position for cart validation. An unknown
            // requester is an invalid actor, never an implicit action by the producer.
            CartActor? cartActor = null;
            if (st.Requester != 0)
            {
                cut.Members.TryGetValue(st.Requester, out var actor);
                if (_sessionsByNetId.TryGetValue(st.Requester, out var live) && live.SessionId == actor.SessionId &&
                    live.PlayerId == actor.PlayerId && live.Stage == PeerJoinStage.Playing &&
                    IsReasonablePos(live.Routing.RealPos) && live.Routing.RealPos != default)
                    actor = new CartActor(live);
                cartActor = actor;
            }
            st.Requester = st.RequestId = 0;
            FenceCaulkStackObservation(cut.Former, st);
            if (!HandleBubbleLeaderItemState(bubble, cut.Former, st, DeliveryMethod.ReliableOrdered,
                PeerExt.InteractiveChannel, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _,
                cartActorOverride: cartActor)) return true;
            ObserveHorizonLamp(bubble, leader, st);
            late.Item.Row = row.Clone();
            MarkFormerLeaderItemChanged(late.Id, cut);
            ItemRecord cartRoot = CargoCarrierOwnership.ResolveCartRoot(Database, row);
            bool personalCart = cartRoot != null && cartRoot.CargoCarrierOwnerPlayerId != System.Guid.Empty;
            if (personalCart) EvictPersonalCartCopies(bubble, cartRoot);
            foreach (uint netId in bubble.MemberNetIds)
                if (_sessionsByNetId.TryGetValue(netId, out var peer))
                {
                    if (personalCart && !CargoCarrierOwnership.IsVisibleTo(cartRoot, peer.PlayerId)) continue;
                    if (netId == bubble.LeaderNetId) SendFormerLeaderItem(peer, bubble, row);
                    else SendItemMessageToPeer(peer, st, null);
                }
            return true;
        }

        /// <summary>True when the packet belongs to the change of leader and needs no other handling.</summary>
        private bool TryReceiveFormerLeaderSpawn(WorldClientSession session, System.ArraySegment<byte> payload)
        {
            long nowMs = CurrentLogicMs();
            if (session.Stage != PeerJoinStage.Playing) return false;
            bool formerWithinGrace = session.LostLeaderAtMs != 0 && !session.Routing.IsBubbleLeader &&
                nowMs - session.LostLeaderAtMs <= FormerLeaderGraceMs;
            if (!formerWithinGrace && !session.SupportsBoundMissionCargo) return false;
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.SpawnObject, reader) is SpawnObjectMsg item) || item.IsSnapshot ||
                item.Kind != (byte)NetObjKind.Item || item.InstanceId <= 0) return false;

            if (session.SupportsBoundMissionCargo && item.FreightId != System.Guid.Empty)
            {
                ReceiveBoundFreightSpawn(session, item);
                return true;
            }
            if (!formerWithinGrace) return false;
            var late = new FormerLeaderSpawn { Creator = session, Item = item, DeadlineMs = nowMs + FormerLeaderDeckWaitMs };
            // Keep the order in which the creator sent them.
            if ((_formerLeaderSpawns.Count > 0 || !TryApplyFormerLeaderSpawn(late)) &&
                _formerLeaderSpawns.Count < MaxFormerLeaderSpawns)
                _formerLeaderSpawns.Add(late);
            return true;
        }

        /// <summary>The creator removed an item that still waits here: it must not appear afterwards.</summary>
        private bool ForgetRemovedFormerLeaderSpawn(WorldClientSession session, MsgType type, System.ArraySegment<byte> payload)
        {
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage message = Protocol.ReadBody(type, reader);
            int id = message is ItemRequestMsg request && request.Action == ItemAction.Consume ? request.InstanceId
                : message is DespawnObjectMsg despawn && despawn.Kind == (byte)NetObjKind.Item ? despawn.InstanceId : 0;
            if (id > 0)
            {
                _formerLeaderSpawns.RemoveAll(late => ReferenceEquals(late.Creator, session) && late.Item.InstanceId == id);
                // No authoritative item exists yet. The creator may retire its
                // reservation, but a peer leader cannot relay an unknown-item
                // despawn back to the original coroutine and destroy its cargo.
                if (!Database.Items.ContainsKey((uint)id) && _pendingFreightSpawns.Exists(late => late.Item.InstanceId == id))
                {
                    _pendingFreightSpawns.RemoveAll(late => ReferenceEquals(late.Creator, session) && late.Item.InstanceId == id);
                    return true;
                }
            }
            return false;
        }

        private void FlushFormerLeaderSpawns(long nowMs)
        {
            var blockedIssues = new HashSet<System.Tuple<WorldClientSession, int, System.Guid>>();
            for (int i = 0; i < _pendingFreightSpawns.Count; i++)
            {
                var late = _pendingFreightSpawns[i];
                var key = System.Tuple.Create(late.Creator, late.Item.MissionIndex, late.Item.FreightId);
                if (RemainingFreightIssue(late.Creator, late.Item) <= 0)
                {
                    if (_sessionsById.TryGetValue(late.Creator.SessionId, out var current) &&
                        ReferenceEquals(current, late.Creator) && current.Stage == PeerJoinStage.Playing &&
                        !Database.Items.ContainsKey((uint)late.Item.InstanceId))
                        TakeBackFormerLeaderItem(late.Creator, late.Item);
                }
                else if (blockedIssues.Contains(key) || !TryApplyFormerLeaderSpawn(late, boundFreight: true))
                {
                    blockedIssues.Add(key);
                    continue;
                }
                _pendingFreightSpawns.RemoveAt(i--);
            }
            for (int i = 0; i < _formerLeaderSpawns.Count; i++)
            {
                var late = _formerLeaderSpawns[i];
                if (!TryApplyFormerLeaderSpawn(late) && nowMs < late.DeadlineMs) continue;
                _formerLeaderSpawns.RemoveAt(i--);
            }
            if (_formerLeaderMutations.Count != 0)
            {
                // Keep ordering within each departed lease; an unrelated boat
                // waiting for its own handover must not delay other deletions.
                var blocked = new HashSet<FormerLeaderCut>();
                for (int i = 0; i < _formerLeaderMutations.Count; i++)
                {
                    var late = _formerLeaderMutations[i];
                    if (nowMs < late.DeadlineMs && (blocked.Contains(late.Cut) || !TryApplyFormerLeaderMutation(late)))
                    {
                        blocked.Add(late.Cut);
                        continue;
                    }
                    _formerLeaderMutations.RemoveAt(i--);
                }
            }
            if (_formerLeaderCuts.Count != 0)
            {
                var expired = new List<WorldClientSession>();
                foreach (var pair in _formerLeaderCuts)
                    if (nowMs - pair.Value.LostAtMs > FormerLeaderGraceMs &&
                        !_formerLeaderMutations.Exists(m => m.Cut == pair.Value)) expired.Add(pair.Key);
                foreach (var former in expired) _formerLeaderCuts.Remove(former);
            }
        }

        /// <summary>False while the item has to wait for its crate or for its deck to finish changing hands.</summary>
        private bool TryApplyFormerLeaderSpawn(FormerLeaderSpawn late, bool boundFreight = false)
        {
            var creator = late.Creator;
            var item = late.Item;
            uint id = (uint)item.InstanceId;
            if (Database.Items.ContainsKey(id)) return true;
            if (!Clusterer.CurrentBubbles.TryGetValue(creator.Routing.BubbleId, out ActiveBubble bubble))
                return !boundFreight;

            // The player it was made for leads now and publishes the original: only this copy has to go.
            if (item.AuthorRequester != 0 && item.AuthorRequester != creator.NetId && item.AuthorRequester == bubble.LeaderNetId)
            {
                TakeBackFormerLeaderItem(creator, item);
                return true;
            }
            if (IsDeckAuthorityPending(item.Frame == CoordFrame.Boat ? item.BoatIndex : (ushort)0, id,
                (uint)System.Math.Max(0, item.CrateId)) ||
                item.CrateId > 0 && !Database.Items.ContainsKey((uint)item.CrateId)) return false;
            if (!HandleBubbleLeaderSpawnObject(bubble, creator, item, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ||
                !Database.Items.TryGetValue(id, out ItemRecord row))
            {
                // A crate the mission does not count could never be handed in.
                if (item.FreightId != System.Guid.Empty) TakeBackFormerLeaderItem(creator, item);
                return true;
            }
            if (_formerLeaderCuts.TryGetValue(creator, out var cut) && cut.LostAtMs == creator.LostLeaderAtMs &&
                IsUnheldFormerLeaderItem(row) && HasFormerLeaderItemBarrier(cut, row))
                cut.Items[id] = new FormerLeaderItemCut { Row = row.Clone() };
            item.FreightId = System.Guid.Empty; // the mission tag is private to its creator
            // The former leader created its native copy. An accepted delayed
            // spawn is not echoed to it, but a later cart deposit must know
            // this creator may still have the item after moving away.
            NoteCartProjection(creator, row.ItemId);

            ItemRecord cartRoot = CargoCarrierOwnership.ResolveCartRoot(Database, row);
            bool personalCart = cartRoot != null && cartRoot.CargoCarrierOwnerPlayerId != System.Guid.Empty;
            if (personalCart) EvictPersonalCartCopies(bubble, cartRoot);
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (netId == creator.NetId || netId == bubble.LeaderNetId ||
                    !_sessionsByNetId.TryGetValue(netId, out WorldClientSession peer)) continue;
                if (!personalCart || CargoCarrierOwnership.IsVisibleTo(cartRoot, peer.PlayerId))
                    SendItemMessageToPeer(peer, item, null);
            }
            if (bubble.LeaderNetId != creator.NetId && _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out WorldClientSession leader) &&
                (!personalCart || CargoCarrierOwnership.IsVisibleTo(cartRoot, leader.PlayerId)))
                SendFormerLeaderItem(leader, bubble, row);
            // An F8 debug item made after the demotion looks the same, and its author waits for this answer.
            if ((!personalCart || CargoCarrierOwnership.IsVisibleTo(cartRoot, creator.PlayerId)) &&
                IsOperatorDebugSession(creator))
                SendFormerLeaderItem(creator, bubble, row);
            return true;
        }

        private void TakeBackFormerLeaderItem(WorldClientSession creator, SpawnObjectMsg item) =>
            SendItemMessageToPeer(creator, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = item.InstanceId }, null);

        /// <summary>A leader ignores another player's ordinary spawn, so it gets the server's own forms.</summary>
        private void SendFormerLeaderItem(WorldClientSession peer, ActiveBubble bubble, ItemRecord row)
        {
            if (row.Placement == ItemPlacementKind.PlayerBelt) return;
            if (row.Placement == ItemPlacementKind.PlayerHand)
            {
                foreach (WorldClientSession holder in _sessionsByNetId.Values)
                    if (holder.PlayerId == row.HolderPlayerId && holder != peer && holder.PublicHands != null)
                        foreach (var hand in holder.PublicHands)
                            if ((uint)hand.State.InstanceId == row.ItemId &&
                                TryBuildPublicHandSnapshot(bubble, holder, hand, out var held, out var owner))
                                SendItemMessageToPeer(peer, held, owner);
                return;
            }
            VesselRecord vessel = null;
            if (row.VesselId != System.Guid.Empty) Database.Vessels.TryGetValue(row.VesselId, out vessel);
            SpawnObjectMsg direct = BuildDirectItemSpawnMsg(row, vessel);
            direct.Tick = Database.ServerTick;
            SendItemMessageToPeer(peer, direct, BuildOwnershipMessage(row));
        }
    }
}
