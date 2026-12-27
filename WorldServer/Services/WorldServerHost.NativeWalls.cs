using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class WallTicket
        {
            internal Guid Player, Request;
            internal uint Actor;
            internal ScopedJoinKey Join;
            internal ScopedLease Holder;
            internal NativeWallChange Change;
            internal long Expiry;
        }

        private readonly Dictionary<Guid, WallTicket> _nativeWallTickets = new Dictionary<Guid, WallTicket>();

        private bool BlocksPendingWallItem(uint item)
        {
            foreach (var t in _nativeWallTickets.Values)
                if (t.Change.Basis.Item == item) return true;
            return false;
        }

        private bool HasPendingWall(Guid player, Guid request)
        {
            if (_nativeWallTickets.ContainsKey(request)) return true;
            foreach (var t in _nativeWallTickets.Values) if (t.Player == player) return true;
            return false;
        }

        private bool HandleNativeWallCommand(WorldClientSession sender, BubbleControlEnvelopeMsg env, long nowMs)
        {
            if (NativeWallWire.TryHand(env, false, out var join, out var query))
            {
                if (TryGetFittingAuthority(sender, join, query.Bubble, query.Epoch, query.Boat, query.Vessel,
                    query.Generation, out _, out _, out _) &&
                    Database.Items.TryGetValue((uint)query.Item, out var held) && held != null &&
                    held.ItemId == (uint)query.Item && held.PrefabIndex == query.Prefab &&
                    held.ItemRevision == query.Revision && held.LifecycleRevision > 0 && held.VesselId == query.Vessel &&
                    held.Placement == ItemPlacementKind.PlayerHand && held.HolderPlayerId == sender.PlayerId &&
                    !held.NativeWall.HasValue && !held.Nailed && held.ParentItemId == 0)
                    SendNativeLampPacket(sender, NativeWallWire.Hand(true, join, query.WithLifecycle(held.LifecycleRevision)));
                return true;
            }
            if (NativeWallWire.TryIntent(env, out var actor, out var request, out var change))
            {
                if (!TryPrepareWall(sender, actor, request, change, nowMs))
                    SendLampOutcome(sender, request, false);
                return true;
            }
            if (!NativeWallWire.TryEvidence(env, false, out var lease, out uint net, out request, out change)) return false;
            if (!_nativeWallTickets.TryGetValue(request, out var t) || !lease.Equals(t.Holder) ||
                !sender.ScopedJoin.Equals(lease.Holder) || net != t.Actor ||
                !NativeWallFacts.Equal(NativeWallFacts.Encode(t.Change), NativeWallFacts.Encode(change)))
                return true;
            if (!WallTicketCurrent(t, sender, nowMs, out var requester))
            {
                FinishWallTicket(t, false);
                return true;
            }
            var b = t.Change.Basis;
            bool applied = new NativeWallWal(WalTx).TryCommit(t.Player, request,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), b, change,
                () => WriteAndPruneCheckpoint(adminBaseline: true) != null &&
                    WallTicketCurrent(t, sender, CurrentLogicMs(), out _), out var receipt);
            if (applied)
            {
                var item = Database.Items[(uint)b.Item];
                bool placed = item.NativeWall.HasValue;
                var row = NativeFittingSeed.From(item, Database.Vessels[b.Vessel],
                    placed ? NativeFittingKind.Wall : NativeFittingKind.Hand, placed ? 0u : requester.NetId);
                if (Clusterer.CurrentBubbles.TryGetValue(lease.Bubble, out var bubble) && bubble.BubbleEpoch == lease.Epoch)
                    foreach (uint member in bubble.MemberNetIds)
                        if (_sessionsByNetId.TryGetValue(member, out var peer) && IsNativeLampPeerInPlay(peer) &&
                            peer.Routing.BubbleId == lease.Bubble && peer.Routing.BubbleEpoch == lease.Epoch)
                            SendNativeLampPacket(peer, NativeFixtureWire.Deliver(false, peer.ScopedJoin, lease.Bubble,
                                lease.Epoch, receipt.OperationId, 0, 1, new[] { row }));
            }
            FinishWallTicket(t, applied);
            return true;
        }

        private bool TryPrepareWall(WorldClientSession player, ScopedJoinKey actor, Guid request, NativeWallChange change,
            long nowMs)
        {
            var b = change.Basis;
            if (!TryGetFittingAuthority(player, actor, b.Bubble, b.Epoch, b.Boat, b.Vessel, b.Generation,
                out var holder, out var lease, out var vessel)) return false;
            if (Receipts.TryGet(player.PlayerId, request, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var prior))
            {
                if (prior.OpKind != (ushort)WalOpKind.NativeWallV1 ||
                    !NativeWallFacts.Equal(prior.ResultPayload, NativeWallFacts.Encode(change))) return false;
                // Confirm the current graph, never play an earlier physical pickup.
                if (!SendNativeLampBaseline(player, b.Bubble, b.Epoch)) return false;
                SendLampOutcome(player, request, true);
                return true;
            }
            if (_nativeWallTickets.TryGetValue(request, out var existing))
                return existing.Player == player.PlayerId && existing.Join.Equals(actor) && existing.Holder.Equals(lease) &&
                    NativeWallFacts.Equal(NativeWallFacts.Encode(existing.Change), NativeWallFacts.Encode(change));
            if (_nativeWallTickets.Count >= MaxLampTickets || HasPendingWall(player.PlayerId, request) ||
                HasPendingFittingRefit(vessel, nowMs) ||
                _nativeSocketTickets.ContainsKey(request) || BlocksPendingNativeLampEndpoint((uint)b.Item) ||
                !FittingInReach(player, vessel, change.Pose.Position, nowMs) ||
                !Database.Items.TryGetValue((uint)b.Item, out var item) || item == null || item.UnpaidPurchase ||
                !NativeWallPlacementPlanner.TryPlan(Database, player.PlayerId, b, change, item.NativeWall, out var plan) ||
                !NativeFittingSeed.From(plan.Next, vessel, plan.NextMark.HasValue ? NativeFittingKind.Wall : NativeFittingKind.Hand,
                    plan.NextMark.HasValue ? 0u : player.NetId).IsValid)
                return false;
            foreach (var ticket in _nativeSocketTickets.Values)
                if (ticket.Player == player.PlayerId) return false;
            _nativeWallTickets.Add(request, new WallTicket
            {
                Player = player.PlayerId, Actor = player.NetId, Request = request, Join = actor,
                Holder = lease, Change = change, Expiry = nowMs + LampIntentTimeoutMs,
            });
            SendNativeLampPacket(holder, NativeWallWire.Evidence(true, lease, player.NetId, request, change));
            return true;
        }

        private bool WallTicketCurrent(WallTicket t, WorldClientSession sender, long nowMs, out WorldClientSession actor)
        {
            var b = t.Change.Basis;
            actor = null;
            return nowMs < t.Expiry && _sessionsById.TryGetValue(t.Join.Session, out actor) &&
                actor.PlayerId == t.Player && actor.NetId == t.Actor &&
                TryGetFittingAuthority(actor, t.Join, b.Bubble, b.Epoch, b.Boat, b.Vessel, b.Generation,
                    out var holder, out var lease, out var vessel) && ReferenceEquals(sender, holder) &&
                t.Holder.Equals(lease) && FittingInReach(actor, vessel, t.Change.Pose.Position, nowMs);
        }

        private void FinishWallTicket(WallTicket ticket, bool applied)
        {
            _nativeWallTickets.Remove(ticket.Request);
            if (_sessionsById.TryGetValue(ticket.Join.Session, out var actor) && actor.ScopedJoin.Equals(ticket.Join))
                SendLampOutcome(actor, ticket.Request, applied);
        }

        private void ExpireNativeWallTickets(long nowMs)
        {
            if (_nativeWallTickets.Count == 0) return;
            var expired = new List<WallTicket>();
            foreach (var t in _nativeWallTickets.Values)
                if (t.Expiry <= nowMs) expired.Add(t);
            foreach (var t in expired) FinishWallTicket(t, false);
        }

        private bool TryBuildFittingSeeds(ScopedJoinKey key, ActiveBubble bubble, uint bubbleId, uint epoch,
            ulong cut, out List<BubbleControlEnvelopeMsg> frames)
        {
            frames = new List<BubbleControlEnvelopeMsg>();
            var rows = new List<NativeFittingSeed>();
            foreach (var item in Database.Items.Values)
            {
                if (item == null || !Database.IsNativeLampSocketEndpoint(item.ItemId)) continue;
                if (!Database.Vessels.TryGetValue(item.VesselId, out var vessel)) return false;
                if (!bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex)) continue;
                if (vessel.IsStored) return false;
                var kind = item.NativeWall.HasValue ? NativeFittingKind.Wall :
                    item.NativeSocket == NativeSocketKind.VanillaLamp ? NativeFittingKind.Occupant : NativeFittingKind.DeckHook;
                if (kind == NativeFittingKind.Wall &&
                    !NativeWallPlacementPlanner.TryResolveMount(Database, item.ItemId, item.NativeWall, out _)) return false;
                var seed = NativeFittingSeed.From(item, vessel, kind);
                if (!seed.IsValid || rows.Count >= NativeFixtureWire.MaxRows * NativeFixtureWire.MaxParts) return false;
                rows.Add(seed);
            }
            rows.Sort((x, y) => x.Item.CompareTo(y.Item));
            int parts = Math.Max(1, (rows.Count + NativeFixtureWire.MaxRows - 1) / NativeFixtureWire.MaxRows);
            for (int i = 0; i < parts; ++i)
            {
                int offset = i * NativeFixtureWire.MaxRows;
                var batch = rows.GetRange(offset, Math.Min(rows.Count - offset, NativeFixtureWire.MaxRows)).ToArray();
                frames.Add(NativeFixtureWire.Deliver(true, key, bubbleId, epoch, cut, (ushort)i, (ushort)parts, batch));
            }
            return true;
        }
    }
}
