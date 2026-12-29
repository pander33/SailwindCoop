using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using static SailwindCoop.Net.NativeWaterProjection;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private struct NativeWaterFlight
        {
            internal NativeWaterCommitWire.Intent Intent;
            internal uint ActorSession, LeaderSession;
            internal long Until;
        }

        private struct NativeWaterFence
        {
            internal Endpoint Endpoint;
            internal bool Target;
            internal uint Producer, Actor, Operation;
            internal bool AwaitingRoute;
            internal float? Heat;
            internal uint PrivateBeltRevision;
            // Only a published withdrawal in this session/lease can authorize a subsequent
            // placement while the independent water after-image is still unobserved.
            internal uint WithdrawalHolderSession, WithdrawalLeaderSession;
            internal uint WithdrawalEchoRequester, WithdrawalEchoRequest;
            internal Scope WithdrawalScope;
        }

        internal struct WaterCustodyIntent
        {
            internal uint ActorSession, LeaderSession, Bubble, Epoch, Request, Item;
            internal int Slot, Prefab;
            internal ItemAction Action;
            internal uint WaterActor, WaterOperation;
            internal long Until;

            internal bool Matches(WorldClientSession holder, WorldClientSession leader, ActiveBubble bubble,
                ItemStateMsg state, ItemAction action, long now) => Action == action && Request != 0 && Until > now &&
                ActorSession == holder.SessionId && LeaderSession == leader.SessionId &&
                Bubble == bubble.BubbleId && Epoch == bubble.BubbleEpoch && holder.Routing.BubbleEpoch == Epoch &&
                state.Requester == holder.NetId && state.RequestId == Request && state.InventorySlot == Slot &&
                unchecked((uint)state.InstanceId) == Item && state.PrefabIndex == Prefab;
        }

        private sealed class NativeWaterEcho
        {
            internal Commit Accepted;
            internal long NextSend, PairExpires;
            internal bool SourceObserved, TargetObserved, DetachedDelivery;
            internal long SourceNoRouteSince, TargetNoRouteSince;
        }

        private const long NativeWaterNoRouteGraceMs = 15000;
        private const long NativeWaterPairLifetimeMs = 30000;
        private readonly HashSet<uint> _parkedNativeWater = new HashSet<uint>();
        private readonly List<uint> _parkedNativeWaterScratch = new List<uint>();
        private long _nextParkedWaterCheck;
        private readonly Dictionary<ulong, NativeWaterEcho> _pendingNativeWaterEchoes = new Dictionary<ulong, NativeWaterEcho>();
        private readonly List<ulong> _retiredNativeWaterEchoes = new List<ulong>();
        private static ulong NativeWaterKey(uint actor, uint operation) => ((ulong)actor << 32) | operation;

        private readonly Dictionary<uint, NativeWaterFlight> _nativeWaterFlights = new Dictionary<uint, NativeWaterFlight>();
        private readonly Dictionary<uint, NativeWaterFence> _nativeWaterFences = new Dictionary<uint, NativeWaterFence>();
        private struct NativeWaterRefusalStamp
        {
            internal long LogicMs;
            internal uint Source, Target;
            internal string Reason;
        }
        private readonly Dictionary<uint, NativeWaterRefusalStamp> _nativeWaterRefusalLogs = new Dictionary<uint, NativeWaterRefusalStamp>();

        private NativeWaterWal _nativeWaterWal;

        private void LogNativeWaterRefusal(WorldClientSession session, string stage, uint sourceId, uint targetId, string reason, long logicMs)
        {
            if (session == null) return;
            long stamp = Math.Max(1L, logicMs);
            if (_nativeWaterRefusalLogs.Count > 256)
                _nativeWaterRefusalLogs.Clear();
            if (_nativeWaterRefusalLogs.TryGetValue(session.SessionId, out var prev))
            {
                bool same = prev.Source == sourceId && prev.Target == targetId &&
                    string.Equals(prev.Reason, reason, StringComparison.Ordinal);
                long minGapMs = same ? 2500L : 500L;
                if (prev.LogicMs > 0 && stamp - prev.LogicMs < minGapMs)
                    return;
            }
            _nativeWaterRefusalLogs[session.SessionId] = new NativeWaterRefusalStamp
            {
                LogicMs = stamp, Source = sourceId, Target = targetId, Reason = reason
            };
            EmitLog($"[Native water] Refused {stage} for \"{SanitizeForLog(session.PlayerName)}\" src=#{sourceId} dst=#{targetId}: {reason}");
        }

        // Being in a bubble does not imply public visibility (notably PlayerBelt).
        private static bool IsPublicNativeWaterPlacement(ItemRecord item) =>
            item != null && (item.Placement == ItemPlacementKind.WorldShore ||
                item.Placement == ItemPlacementKind.VesselDeck || item.Placement == ItemPlacementKind.PlayerHand);

        private bool TryGetNativeWaterMembers(WorldClientSession session, Scope scope, out ActiveBubble bubble, bool allowDrain = false)
        {
            bubble = null;
            return _requireAtomicNativeWater && RequiresScopedAuthorityV1 && (!IsDraining || allowDrain) &&
                session.Stage == PeerJoinStage.Playing && session.ScopedGrantSent &&
                Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out bubble) &&
                bubble.MemberNetIds.Contains(session.NetId) && session.Routing.BubbleEpoch == bubble.BubbleEpoch &&
                _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint bound) && bound == session.SessionId &&
                scope.Matches(new Scope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId));
        }

        private bool TryGetNativeWaterEnds(NativeWaterCommitWire.Intent intent, ActiveBubble bubble, WorldClientSession actor,
            out ItemRecord source, out ItemRecord target, out float capacity, out string refusalReason)
        {
            source = target = null;
            refusalReason = null;
            capacity = NativeWaterWal.Capacity(intent.TargetPrefab);
            if (!Database.Items.TryGetValue(intent.Source, out source) || source == null || source.PrefabIndex != intent.SourcePrefab)
            { refusalReason = "missing-source"; return false; }
            if (!Database.Items.TryGetValue(intent.Target, out target) || target == null || target.PrefabIndex != intent.TargetPrefab)
            { refusalReason = "missing-target"; return false; }
            if (!NativeWaterWal.CanUse(actor.PlayerId, source, target))
            { refusalReason = $"custody(src={source.Placement},dst={target.Placement})"; return false; }
            if (!IsItemInBubbleScope(source, bubble) || !IsItemInBubbleScope(target, bubble))
            { refusalReason = "out-of-bubble-scope"; return false; }
            if (IsDeckAuthorityPending(itemId: intent.Source) || IsDeckAuthorityPending(itemId: intent.Target))
            { refusalReason = "deck-authority-pending"; return false; }
            return true;
        }

        internal void HandleNativeWater(WorldClientSession session, WorldAdminEnvelopeMsg message)
        {
            if (NativeWaterCommitWire.TryDetached(message, out var detached))
            {
                ulong key = NativeWaterKey(detached.Actor, detached.Operation);
                if (!TryGetNativeWaterMembers(session, detached.Authority, out var ackBubble, allowDrain: true) ||
                    ackBubble.LeaderNetId != session.NetId) return;
                if (_parkedNativeWater.Contains(detached.After.Instance) &&
                    _nativeWaterFences.TryGetValue(detached.After.Instance, out var parked) && parked.AwaitingRoute &&
                    parked.Target == detached.Target && parked.Heat == detached.Heat &&
                    Database.Items.TryGetValue(detached.After.Instance, out var currentItem) &&
                    currentItem.PrefabIndex == detached.After.Prefab && currentItem.Health == detached.After.Water &&
                    IsPublicNativeWaterPlacement(currentItem) && IsItemInBubbleScope(currentItem, ackBubble) &&
                    ReleaseNativeWaterFence(detached.After, session.SessionId, detached.Actor, detached.Operation))
                    return;
                if (!_pendingNativeWaterEchoes.TryGetValue(key, out var echo)) return;
                var after = detached.Target ? echo.Accepted.Target : echo.Accepted.Source;
                if (!after.Matches(detached.After) ||
                    (detached.Target ? echo.Accepted.Heat : null) != detached.Heat ||
                    !Database.Items.TryGetValue(after.Instance, out var item) || !IsPublicNativeWaterPlacement(item) || !IsItemInBubbleScope(item, ackBubble) ||
                    !ReleaseNativeWaterFence(after, session.SessionId, detached.Actor, detached.Operation)) return;
                if (detached.Target) echo.TargetObserved = true; else echo.SourceObserved = true;
                if (echo.SourceObserved && echo.TargetObserved) _pendingNativeWaterEchoes.Remove(key);
                return;
            }
            if (NativeWaterCommitWire.TryCommit(message, out var observed))
            {
                var p = observed.Intent;
                if (TryGetNativeWaterMembers(session, p.Authority, out var b, allowDrain: true) && b.LeaderNetId == session.NetId)
                {

                    ulong key = NativeWaterKey(p.Actor, p.Operation);
                    if (_pendingNativeWaterEchoes.TryGetValue(key, out var echo) &&
                        p.Authority.Matches(echo.Accepted.Intent.Authority) &&
                        echo.Accepted.Source.Matches(observed.Source) && echo.Accepted.Target.Matches(observed.Target))
                    {
                        echo.SourceObserved |= ReleaseNativeWaterFence(observed.Source, session.SessionId, p.Actor, p.Operation);
                        echo.TargetObserved |= ReleaseNativeWaterFence(observed.Target, session.SessionId, p.Actor, p.Operation);
                        if (echo.SourceObserved && echo.TargetObserved) _pendingNativeWaterEchoes.Remove(key);
                    }
                }
                return;
            }
            long now = CurrentLogicMs();
            if (_nativeWaterFlights.Count > 128)
            {
                var expired = new List<uint>();
                foreach (var pair in _nativeWaterFlights)
                    if (pair.Value.Until <= now) expired.Add(pair.Key);
                foreach (uint actorId in expired) _nativeWaterFlights.Remove(actorId);
            }
            if (_nativeWaterFlights.Count > 128 && message.SubType == NativeWaterCommitWire.IntentSubtype) return;
            if (NativeWaterCommitWire.TryIntent(message, out var intent))
            {
                if (intent.Actor != session.NetId ||
                    !TryGetNativeWaterMembers(session, intent.Authority, out var bubble) ||
                    !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) || !leader.ScopedGrantSent)
                {
                    LogNativeWaterRefusal(session, "intent", intent.Source, intent.Target, "bubble-scope", now);
                    return;
                }
                if (!TryGetNativeWaterEnds(intent, bubble, session, out _, out _, out _, out string endsRefusal))
                {
                    LogNativeWaterRefusal(session, "intent", intent.Source, intent.Target, endsRefusal, now);
                    return;
                }
                if (!IsNewNativeWaterOperation(session, intent.Operation))
                {
                    LogNativeWaterRefusal(session, "intent", intent.Source, intent.Target, "stale-op", now);
                    return;
                }
                if (_nativeWaterFlights.TryGetValue(session.NetId, out var old) && now < old.Until)
                {
                    LogNativeWaterRefusal(session, "intent", intent.Source, intent.Target, "flight-in-progress", now);
                    return;
                }
                _nativeWaterFlights[session.NetId] = new NativeWaterFlight
                {
                    Intent = intent, ActorSession = session.SessionId, LeaderSession = leader.SessionId, Until = now + 5000,
                };
                // Forward before a guest's next Inventory request on the same lane.
                // The leader already sent its own proposal immediately after the intent.
                if (leader != session)
                    _transport.SendToPeer(leader.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, message);
                return;
            }

            if (!NativeWaterCommitWire.TryProposal(message, out var proposal))
                return;
            if (!TryGetNativeWaterMembers(session, proposal.Authority, out var current) || current.LeaderNetId != session.NetId ||
                !_nativeWaterFlights.TryGetValue(proposal.Actor, out var flight) || flight.LeaderSession != session.SessionId ||
                !flight.Intent.Matches(proposal) || now >= flight.Until ||
                !_sessionsByNetId.TryGetValue(proposal.Actor, out var actor) || actor.SessionId != flight.ActorSession ||
                !TryGetNativeWaterMembers(actor, proposal.Authority, out _) ||
                (proposal.Target.Prefab >= 382) != proposal.Heat.HasValue)
            {
                LogNativeWaterRefusal(session, "proposal", proposal.Source.Instance, proposal.Target.Instance, "flight-or-scope", now);
                return;
            }
            if (!TryGetNativeWaterEnds(flight.Intent, current, actor, out var source, out var target, out float capacity, out string propRefusal))
            {
                LogNativeWaterRefusal(actor, "proposal", proposal.Source.Instance, proposal.Target.Instance, propRefusal, now);
                return;
            }
            _nativeWaterFlights.Remove(proposal.Actor);
            ulong operationKey = NativeWaterKey(proposal.Actor, proposal.Operation);
            if (!IsNewNativeWaterOperation(actor, proposal.Operation) || _pendingNativeWaterEchoes.Count >= 128)
            {
                LogNativeWaterRefusal(actor, "proposal", source.ItemId, target.ItemId, "op-or-echo-cap", now);
                return;
            }
            if (_nativeWaterFences.TryGetValue(source.ItemId, out var oldSourceFence) && (oldSourceFence.Producer != 0 || oldSourceFence.AwaitingRoute) ||
                _nativeWaterFences.TryGetValue(target.ItemId, out var oldTargetFence) && (oldTargetFence.Producer != 0 || oldTargetFence.AwaitingRoute))
            {
                LogNativeWaterRefusal(actor, "proposal", source.ItemId, target.ItemId, "water-fence-active", now);
                return;
            }
            if (!TryCommit(proposal, proposal.Authority,
                    new Endpoint(source.ItemId, source.PrefabIndex, source.ItemRevision, source.Health),
                    new Endpoint(target.ItemId, target.PrefabIndex, target.ItemRevision, target.Health),
                    capacity, false, out var accepted))
            {
                LogNativeWaterRefusal(actor, "proposal", source.ItemId, target.ItemId,
                    $"commit-mismatch(srcRev={proposal.Source.Revision}/{source.ItemRevision},dstRev={proposal.Target.Revision}/{target.ItemRevision},srcH={proposal.Source.Water:0.##}/{source.Health:0.##},dstH={proposal.Target.Water:0.##}/{target.Health:0.##})", now);
                return;
            }

            // The protected layout flushes one pair before either after-image
            // can be echoed. Legacy opt-in worlds keep the original checkpoint semantics.
            if (Database.RequiresNativeWater)
            {
                var store = _nativeWaterWal ?? (_nativeWaterWal = new NativeWaterWal(WalTx));
                ulong committed;
                try
                {
                    if (!store.TryWrite(actor.PlayerId, accepted, source, target, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out committed))
                        return;
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                {
                    EmitLog("[Native water] Durable outcome unknown; the world must recover before any retry: " + ex.Message);
                    return;
                }
                foreach (var viewer in _sessionsById.Values)
                {
                    var visible = viewer.ScopedJoinItems;
                    if (visible == null) continue;
                    // A join may include the shore kettle but never the other player's
                    // hand. Send only the already visible half on the join barrier lane.
                    if (visible.Contains(source.ItemId))
                        SendItemMessageToPeer(viewer, NativeWaterCommitWire.Pack(new NativeWaterCommitWire.Detached(
                            proposal.Authority, proposal.Actor, proposal.Operation, accepted.Source, false, null)), null);
                    if (visible.Contains(target.ItemId))
                        SendItemMessageToPeer(viewer, NativeWaterCommitWire.Pack(new NativeWaterCommitWire.Detached(
                            proposal.Authority, proposal.Actor, proposal.Operation, accepted.Target, true, accepted.Heat)), null);
                }
                Economy.ObserveProjectedJoinWrite(committed, actor.PlayerId);
            }
            else NativeWaterWal.ApplyVolumes(accepted, source, target);
            PatchNativeWaterPublicHand(source, proposal.Source.Revision, target: false, null);
            PatchNativeWaterPublicHand(target, proposal.Target.Revision, target: true, accepted.Heat);
            _nativeWaterFences[source.ItemId] = new NativeWaterFence { Endpoint = accepted.Source, Producer = session.SessionId, Actor = proposal.Actor, Operation = proposal.Operation };
            _nativeWaterFences[target.ItemId] = new NativeWaterFence { Endpoint = accepted.Target, Target = true, Heat = accepted.Heat, Producer = session.SessionId, Actor = proposal.Actor, Operation = proposal.Operation };
            actor.LastNativeWaterOperation = proposal.Operation;
            _pendingNativeWaterEchoes.Add(operationKey, new NativeWaterEcho { Accepted = accepted, NextSend = now + 1000,
                PairExpires = now + NativeWaterPairLifetimeMs });
            Sessions.BroadcastToBubble(current.BubbleId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                NativeWaterCommitWire.Pack(accepted));
        }

        private bool IsNewNativeWaterOperation(WorldClientSession actor, uint operation)
        {
            // The actor's reliable market lane uses one monotonically increasing
            // request sequence for this session. Never overwrite another pair's
            // outstanding receipt or re-accept an already settled operation.
            return operation != 0 && !_pendingNativeWaterEchoes.ContainsKey(NativeWaterKey(actor.NetId, operation)) &&
                (actor.LastNativeWaterOperation == 0 || unchecked((int)(operation - actor.LastNativeWaterOperation)) > 0);
        }

        private void PatchNativeWaterPublicHand(ItemRecord item, uint previous, bool target, float? heat)
        {
            if (item.Placement != ItemPlacementKind.PlayerHand ||
                !_onlineSessionByPlayerId.TryGetValue(item.HolderPlayerId, out uint sid) ||
                !_sessionsById.TryGetValue(sid, out var holder) || holder.PublicHands == null) return;
            foreach (var sample in holder.PublicHands)
            {
                var state = sample.State;
                if (state.InstanceId != item.ItemId || state.PrefabIndex != item.PrefabIndex ||
                    state.Revision != previous || state.HolderNetId != holder.NetId || sample.VesselId != item.VesselId)
                    continue;
                state.Revision = item.ItemRevision;
                state.Health = item.Health;
                if (target)
                {
                    if (state.Details == null) state.Details = new ItemDetails();
                    state.Details.RecipeKind = item.PrefabIndex >= 382 ? (byte)2 : (byte)1;
                    state.Details.Water = item.Health;
                    if (heat.HasValue) { state.Details.HasCookable = true; state.Details.CookHeat = heat.Value; }
                }
            }
        }

        private void ReplayNativeWaterEchoes(long now)
        {
            ReplayParkedNativeWater(now);
            if (_pendingNativeWaterEchoes.Count == 0) return;
            _retiredNativeWaterEchoes.Clear();
            foreach (var queued in _pendingNativeWaterEchoes)
            {
                var echo = queued.Value;
                if (now < echo.NextSend) continue;
                echo.NextSend = now + 1000;
                var accepted = echo.Accepted;
                Database.Items.TryGetValue(accepted.Source.Instance, out var source);
                Database.Items.TryGetValue(accepted.Target.Instance, out var target);
                if (!echo.SourceObserved && (source == null || source.Placement == ItemPlacementKind.Tombstone ||
                    source.Health != accepted.Source.Water))
                {
                    echo.SourceObserved = true;
                    RetireNativeWaterFence(accepted.Source, accepted.Intent.Actor, accepted.Intent.Operation);
                }
                if (!echo.TargetObserved && (target == null || target.Placement == ItemPlacementKind.Tombstone ||
                    target.Health != accepted.Target.Water))
                {
                    echo.TargetObserved = true;
                    RetireNativeWaterFence(accepted.Target, accepted.Intent.Actor, accepted.Intent.Operation);
                }
                // A public echo may have been accepted on the old placement.
                // Keep the accepted record, but stop public retries. Owner-only
                // belt/bootstrap paths already read the canonical saved value.
                if (!echo.SourceObserved && !IsPublicNativeWaterPlacement(source))
                {
                    echo.SourceObserved = true;
                    ParkNativeWaterFence(accepted.Source, accepted.Intent.Actor, accepted.Intent.Operation);
                }
                if (!echo.TargetObserved && !IsPublicNativeWaterPlacement(target))
                {
                    echo.TargetObserved = true;
                    ParkNativeWaterFence(accepted.Target, accepted.Intent.Actor, accepted.Intent.Operation);
                }
                if (echo.SourceObserved && echo.TargetObserved)
                { _retiredNativeWaterEchoes.Add(queued.Key); continue; }
                // A geographic scope can remain eligible while Unity never
                // loads the actual item. Cap paired receipt lifetime anyway.
                // Demote only unacknowledged endpoints to strict item fences;
                // never expire contents or perform another transfer.
                if (now >= echo.PairExpires)
                {
                    if (!echo.SourceObserved) DemoteNativeWaterEcho(accepted, accepted.Source);
                    if (!echo.TargetObserved) DemoteNativeWaterEcho(accepted, accepted.Target);
                    _retiredNativeWaterEchoes.Add(queued.Key);
                    continue;
                }

                bool sentTogether = false;
                if (!echo.DetachedDelivery && !echo.SourceObserved && !echo.TargetObserved &&
                    !IsDeckAuthorityPending(itemId: source.ItemId) && !IsDeckAuthorityPending(itemId: target.ItemId))
                foreach (var bubble in Clusterer.CurrentBubbles.Values)
                {
                    var p = accepted.Intent;
                    var scope = new Scope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId);
                    if (!_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                        !TryGetNativeWaterMembers(leader, scope, out _, allowDrain: true) ||
                        !IsItemInBubbleScope(source, bubble) || !IsItemInBubbleScope(target, bubble)) continue;
                    // Rebind the already-committed after-image, never run another transfer.
                    var rebound = new Proposal(scope, p.Actor, p.Operation, p.Source, p.Target, p.Capacity, p.Heat);
                    echo.Accepted = new Commit(rebound, accepted.Source, accepted.Target, accepted.Heat);
                    RetargetNativeWaterFence(accepted.Source.Instance, leader.SessionId);
                    RetargetNativeWaterFence(accepted.Target.Instance, leader.SessionId);
                    Sessions.BroadcastToBubble(bubble.BubbleId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                        NativeWaterCommitWire.Pack(echo.Accepted));
                    sentTogether = true;
                    break;
                }
                if (sentTogether)
                { echo.SourceNoRouteSince = echo.TargetNoRouteSince = 0; continue; }

                if (!echo.SourceObserved)
                    echo.SourceObserved = ReplayOrParkNativeWater(accepted, source, target: false, now,
                        ref echo.SourceNoRouteSince, ref echo.DetachedDelivery);
                if (!echo.TargetObserved)
                    echo.TargetObserved = ReplayOrParkNativeWater(accepted, target, target: true, now,
                        ref echo.TargetNoRouteSince, ref echo.DetachedDelivery);
                if (echo.SourceObserved && echo.TargetObserved) _retiredNativeWaterEchoes.Add(queued.Key);
            }
            foreach (ulong key in _retiredNativeWaterEchoes) _pendingNativeWaterEchoes.Remove(key);
            _retiredNativeWaterEchoes.Clear();
        }

        private bool TryNativeWaterRoute(ItemRecord item, out Scope route, out uint writer)
        {
            route = default;
            writer = 0;
            if (!IsPublicNativeWaterPlacement(item)) return false;
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                if (!IsItemInBubbleScope(item, bubble) ||
                    !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader)) continue;
                var scope = new Scope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId);
                if (!TryGetNativeWaterMembers(leader, scope, out _, allowDrain: true)) continue;
                route = scope;
                writer = leader.SessionId;
                return true;
            }
            return false;
        }

        private bool ReplayOrParkNativeWater(Commit accepted, ItemRecord item, bool target, long now,
            ref long absentSince, ref bool detachedDelivery)
        {
            var endpoint = target ? accepted.Target : accepted.Source;
            if (TryNativeWaterRoute(item, out var scope, out uint producer))
            {
                // A pending handover with a live route does not count as absent.
                absentSince = 0;
                if (!IsDeckAuthorityPending(itemId: item.ItemId))
                {
                    // Once the exact independent after-image is sent, the old
                    // paired receiver may retire it. Do not retry a combined
                    // receipt if both routes reappear before the ACK.
                    detachedDelivery = true;
                    PublishDetachedNativeWater(scope, producer, endpoint, accepted.Intent.Actor,
                        accepted.Intent.Operation, target, target ? accepted.Heat : null);
                }
                return false;
            }
            if (absentSince == 0) absentSince = now;
            if (now - absentSince < NativeWaterNoRouteGraceMs) return false;
            DemoteNativeWaterEcho(accepted, endpoint);
            return true;
        }

        private void DemoteNativeWaterEcho(Commit accepted, Endpoint endpoint)
        {
            if (_nativeWaterFences.TryGetValue(endpoint.Instance, out var fence) &&
                fence.Actor == accepted.Intent.Actor && fence.Operation == accepted.Intent.Operation &&
                fence.Endpoint.Matches(endpoint))
            {
                // Retire the paired retry slot, not the canonical scalar. The
                // next playing route can replay one accepted absolute endpoint.
                fence.Producer = 0;
                fence.AwaitingRoute = true;
                _nativeWaterFences[endpoint.Instance] = fence;
                _parkedNativeWater.Add(endpoint.Instance);
            }
        }

        private void ReplayParkedNativeWater(long now)
        {
            if (_parkedNativeWater.Count == 0 || now < _nextParkedWaterCheck) return;
            _nextParkedWaterCheck = now + 1000;
            _parkedNativeWaterScratch.Clear();
            _parkedNativeWaterScratch.AddRange(_parkedNativeWater);
            foreach (uint id in _parkedNativeWaterScratch)
            {
                if (!_nativeWaterFences.TryGetValue(id, out var fence) || !fence.AwaitingRoute)
                { _parkedNativeWater.Remove(id); continue; }
                if (!Database.Items.TryGetValue(id, out var item) || item.Placement == ItemPlacementKind.Tombstone ||
                    item.PrefabIndex != fence.Endpoint.Prefab || item.Health != fence.Endpoint.Water)
                { _parkedNativeWater.Remove(id); _nativeWaterFences.Remove(id); continue; }
                if (!IsPublicNativeWaterPlacement(item))
                {
                    fence.Producer = 0;
                    fence.AwaitingRoute = false;
                    _nativeWaterFences[id] = fence;
                    _parkedNativeWater.Remove(id);
                    continue;
                }
                if (IsDeckAuthorityPending(itemId: id) || !TryNativeWaterRoute(item, out var scope, out uint producer))
                    continue;
                PublishDetachedNativeWater(scope, producer, fence.Endpoint, fence.Actor, fence.Operation, fence.Target, fence.Heat);
            }
            _parkedNativeWaterScratch.Clear();
        }

        private void PublishDetachedNativeWater(Scope scope, uint producer, Endpoint after, uint actor, uint operation,
            bool target, float? heat)
        {
            RetargetNativeWaterFence(after.Instance, producer);
            Sessions.BroadcastToBubble(scope.Bubble, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                NativeWaterCommitWire.Pack(new NativeWaterCommitWire.Detached(scope, actor, operation, after, target, heat)));
        }
        private void RetargetNativeWaterFence(uint id, uint session)
        {
            if (!_nativeWaterFences.TryGetValue(id, out var fence)) return;
            fence.Producer = session;
            _nativeWaterFences[id] = fence;
        }

        private void ParkNativeWaterFence(Endpoint accepted, uint actor, uint operation)
        {
            if (_nativeWaterFences.TryGetValue(accepted.Instance, out var fence) &&
                fence.Actor == actor && fence.Operation == operation && fence.Endpoint.Matches(accepted))
            {
                // Older revisions are still stale; equal versions must match
                // accepted content. A subsequent real owner action may advance.
                fence.Producer = 0;
                _nativeWaterFences[accepted.Instance] = fence;
            }
        }

        private void RetireNativeWaterFence(Endpoint accepted, uint actor, uint operation)
        {
            if (_nativeWaterFences.TryGetValue(accepted.Instance, out var fence) &&
                fence.Actor == actor && fence.Operation == operation && fence.Endpoint.Matches(accepted))
                _nativeWaterFences.Remove(accepted.Instance);
        }

        private bool ReleaseNativeWaterFence(Endpoint accepted, uint producer, uint actor, uint operation)
        {
            if (_nativeWaterFences.TryGetValue(accepted.Instance, out var fence) &&
                fence.Producer == producer && fence.Actor == actor && fence.Operation == operation &&
                fence.Endpoint.Matches(accepted))
            {
                fence.Producer = 0;
                fence.AwaitingRoute = false;
                _parkedNativeWater.Remove(accepted.Instance);
                _nativeWaterFences[accepted.Instance] = fence;
                return true;
            }
            return false;
        }

        // Only a positively forwarded ordinary custody request is evidence of guest input.
        // On the return leg the simulator echoes its ID; that field alone is not a witness.
        private void ObserveNativeWaterCustodyIntent(WorldClientSession actor, ActiveBubble bubble, ItemRequestMsg request,
            byte channel, DeliveryMethod delivery)
        {
            if (!_requireAtomicNativeWater || request == null || request.RequestId == 0 ||
                request.InventorySlot < -1 || request.InventorySlot >= 5 ||
                channel != PeerExt.ChannelFor(request.Type) || delivery != DeliveryMethod.ReliableOrdered ||
                actor.Routing.BubbleEpoch != bubble.BubbleEpoch || !bubble.MemberNetIds.Contains(actor.NetId) ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                leader.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                !Database.Items.TryGetValue(unchecked((uint)request.InstanceId), out var item) ||
                item.PrefabIndex != request.PrefabIndex ||
                !NativeWaterWal.Bottle(item.PrefabIndex) && NativeWaterWal.Capacity(item.PrefabIndex) == 0f)
                return;
            long now = CurrentLogicMs();
            uint waterActor = 0, waterOperation = 0;
            if (request.Action == ItemAction.Inventory)
            {
                if (item.HolderPlayerId != actor.PlayerId || item.Placement != ItemPlacementKind.PlayerHand &&
                    (request.InventorySlot >= 0 || item.Placement != ItemPlacementKind.PlayerBelt)) return;
            }
            else
            {
                if ((request.Action != ItemAction.Drop && request.Action != ItemAction.Pickup) ||
                    request.InventorySlot != -1) return;
                // The guest may issue both actions before its earlier Inventory request returns.
                // Bind them to this water operation, not to an arbitrary future move of this item.
                if (_nativeWaterFlights.TryGetValue(actor.NetId, out var flight) && flight.ActorSession == actor.SessionId &&
                    flight.LeaderSession == leader.SessionId && flight.Until > now &&
                    flight.Intent.Authority.Matches(new Scope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch, leader.NetId)) &&
                    (flight.Intent.Source == item.ItemId || flight.Intent.Target == item.ItemId))
                { waterActor = flight.Intent.Actor; waterOperation = flight.Intent.Operation; }
                else if (_nativeWaterFences.TryGetValue(item.ItemId, out var fence) &&
                    (fence.Producer != 0 || fence.AwaitingRoute || fence.PrivateBeltRevision != 0))
                { waterActor = fence.Actor; waterOperation = fence.Operation; }
                else return;
            }
            var intents = request.Action == ItemAction.Inventory
                ? (actor.WaterBeltIntents ?? (actor.WaterBeltIntents = new List<WaterCustodyIntent>(8)))
                : (actor.WaterMoveIntents ?? (actor.WaterMoveIntents = new List<WaterCustodyIntent>(8)));
            // Custody can already be forwarded before the simulator's water proposal reaches us.
            intents.RemoveAll(intent => intent.Until <= now || intent.Bubble != bubble.BubbleId ||
                intent.Epoch != bubble.BubbleEpoch || intent.LeaderSession != leader.SessionId ||
                intent.Item == item.ItemId && intent.Action == request.Action && intent.Slot == request.InventorySlot && intent.Request == request.RequestId);
            if (intents.Count >= 8) intents.RemoveAt(0);
            intents.Add(new WaterCustodyIntent { ActorSession = actor.SessionId, LeaderSession = leader.SessionId,
                Action = request.Action, WaterActor = waterActor, WaterOperation = waterOperation,
                Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch, Request = request.RequestId,
                Item = item.ItemId, Prefab = item.PrefabIndex, Slot = request.InventorySlot, Until = now + 5000 });
        }

        // A reliable, otherwise legal belt transition may precede the
        // independently ordered water receipt. Placement can advance without
        // accepting its older liquid. Normal socket/scope/slot gates still run.
        private bool IsNativeWaterBeltAfterImage(ItemRecord item, WorldClientSession leader, WorldClientSession holder,
            ActiveBubble bubble, ItemStateMsg state, bool orderedItemState, out NativeWaterFence fence)
        {
            fence = default;
            if (!orderedItemState || holder == null || !_requireAtomicNativeWater ||
                !state.Sold || state.CrateId != 0 || state.CargoPort >= 0 || item == null ||
                item.HolderPlayerId != holder.PlayerId || item.PrefabIndex != state.PrefabIndex ||
                item.NativeSocket != NativeSocketKind.None || item.ParentItemId != 0 ||
                !_nativeWaterFences.TryGetValue(item.ItemId, out fence) || fence.Endpoint.Prefab != item.PrefabIndex ||
                item.Health != fence.Endpoint.Water || (fence.Producer != 0 && fence.Producer != leader.SessionId))
                return false;
            bool stow = state.InventorySlot >= 0 && state.InventorySlot < 5 && item.Placement == ItemPlacementKind.PlayerHand &&
                item.ItemRevision == fence.Endpoint.Revision && state.Revision != 0 &&
                state.Revision >= fence.Endpoint.Revision - 1;
            bool withdraw = state.InventorySlot == -1 && item.Placement == ItemPlacementKind.PlayerBelt &&
                fence.PrivateBeltRevision == item.ItemRevision && state.Revision > item.ItemRevision;
            if (!stow && !withdraw) return false;
            if (holder == leader) return true;
            if (holder.WaterBeltIntents == null) return false;
            long now = CurrentLogicMs();
            foreach (var intent in holder.WaterBeltIntents)
                if (intent.Matches(holder, leader, bubble, state, ItemAction.Inventory, now)) return true;
            return false;
        }

        private void FinishNativeWaterBeltMove(ItemRecord item, ItemStateMsg state, WorldClientSession holder,
            WorldClientSession leader, ActiveBubble bubble, NativeWaterFence fence)
        {
            holder.WaterBeltIntents?.RemoveAll(intent => intent.Item == item.ItemId && intent.Action == ItemAction.Inventory &&
                intent.Request == state.RequestId && intent.Slot == state.InventorySlot);
            if (item.Placement == ItemPlacementKind.PlayerBelt)
            {
                // Retire only old retries to the now-private item. Do not send
                // its canonical state or ask for an ACK on the public lane.
                if (_pendingNativeWaterEchoes.TryGetValue(NativeWaterKey(fence.Actor, fence.Operation), out var echo))
                {
                    if (fence.Target) echo.TargetObserved = true; else echo.SourceObserved = true;
                }
                fence.PrivateBeltRevision = item.ItemRevision;
                fence.WithdrawalScope = default;
                fence.WithdrawalEchoRequester = fence.WithdrawalEchoRequest = 0;
                fence.AwaitingRoute = false;
                _parkedNativeWater.Remove(item.ItemId);
            }
            else
            {
                // The bottle is public again. Reuse scoped detached replay,
                // re-stamped at accepted withdrawal so old pair ACKs cannot
                // discharge this new cut. Until observed, a newer numeric
                // revision alone does not permit a stale scalar snapshot.
                fence.Endpoint = new Endpoint(item.ItemId, item.PrefabIndex, item.ItemRevision, item.Health);
                fence.PrivateBeltRevision = 0;
                fence.WithdrawalHolderSession = holder.SessionId;
                fence.WithdrawalLeaderSession = leader.SessionId;
                // A local leader has no move request of its own. The native collector can keep
                // echoing the previous guest request on this item even after its withdrawal.
                bool retainedEcho = holder == leader && state.Requester != 0 && state.RequestId != 0;
                fence.WithdrawalEchoRequester = retainedEcho ? state.Requester : 0;
                fence.WithdrawalEchoRequest = retainedEcho ? state.RequestId : 0;
                fence.WithdrawalScope = new Scope(Database.WorldEpoch, bubble.BubbleId, bubble.BubbleEpoch, leader.NetId);
                fence.AwaitingRoute = true;
                _parkedNativeWater.Add(item.ItemId);
            }
            fence.Producer = 0;
            _nativeWaterFences[item.ItemId] = fence;
        }

        // A reliable drop or pickup can already be in flight when the pour commits.
        // Accept its placement under the normal item checks without losing the action
        // or letting an old liquid sample undo the committed pair.
        private bool TryPendingWaterPlacement(ItemRecord item, WorldClientSession leader, ActiveBubble bubble, ItemStateMsg state,
            out NativeWaterFence fence)
        {
            fence = default;
            if (!IsPublicNativeWaterPlacement(item) || !state.Sold || state.InventorySlot != -1 ||
                state.CrateId != 0 || state.CargoPort >= 0 || state.PrefabIndex != item.PrefabIndex ||
                state.Revision < item.ItemRevision || item.ParentItemId != 0 ||
                !_nativeWaterFences.TryGetValue(item.ItemId, out fence) || item.Health != fence.Endpoint.Water) return false;
            bool wasHeld = item.Placement == ItemPlacementKind.PlayerHand;
            bool nowHeld = state.HolderNetId != 0;
            if (wasHeld == nowHeld) return false;
            if (!fence.AwaitingRoute) return fence.Producer == leader.SessionId;
            // A legal transition while the withdrawal receipt is in flight changes custody, never water.
            // No generic pose, skipped revision, different holder or previous lease can authorize it.
            if (item.ItemRevision != fence.Endpoint.Revision || item.ItemRevision == uint.MaxValue ||
                state.Revision != item.ItemRevision + 1 || fence.WithdrawalLeaderSession != leader.SessionId ||
                !TryGetNativeWaterMembers(leader, fence.WithdrawalScope, out var current) || current != bubble ||
                current.LeaderNetId != leader.NetId || !_sessionsById.TryGetValue(fence.WithdrawalHolderSession, out var owner) ||
                !TryGetNativeWaterMembers(owner, fence.WithdrawalScope, out _) ||
                (wasHeld ? item.HolderPlayerId != owner.PlayerId : state.HolderNetId != owner.NetId)) return false;
            if (owner == leader) return state.Requester == 0 || state.Requester == owner.NetId ||
                (fence.WithdrawalEchoRequester != 0 && fence.WithdrawalEchoRequest != 0 &&
                 state.Requester == fence.WithdrawalEchoRequester && state.RequestId == fence.WithdrawalEchoRequest);
            if (owner.WaterMoveIntents == null) return false;
            var action = wasHeld ? ItemAction.Drop : ItemAction.Pickup;
            long now = CurrentLogicMs();
            foreach (var intent in owner.WaterMoveIntents)
                if (intent.WaterActor == fence.Actor && intent.WaterOperation == fence.Operation &&
                    intent.Matches(owner, leader, bubble, state, action, now)) return true;
            return false;
        }

        private void AdvanceWithdrawnWaterCut(ItemRecord item, ItemStateMsg state, NativeWaterFence fence)
        {
            if (_sessionsById.TryGetValue(fence.WithdrawalHolderSession, out var owner))
            {
                var action = state.HolderNetId == 0 ? ItemAction.Drop : ItemAction.Pickup;
                owner.WaterMoveIntents?.RemoveAll(w => w.Request == state.RequestId && w.Item == item.ItemId &&
                    w.Action == action && w.WaterActor == fence.Actor && w.WaterOperation == fence.Operation);
            }
            // A prior receipt cannot discharge the newer public placement. Retry its exact scalar at
            // the new revision even when this move preceded the *first* detached send.
            fence.Endpoint = new Endpoint(item.ItemId, item.PrefabIndex, item.ItemRevision, item.Health);
            fence.Producer = 0;
            _parkedNativeWater.Add(item.ItemId);
            _nativeWaterFences[item.ItemId] = fence;
        }

        private static void PreserveNativeWaterOnPlacement(ItemStateMsg state, ItemRecord item, NativeWaterFence fence)
        {
            // No new semantics from this snapshot besides validated placement.
            // Rewrite the relayed body as well so other viewers never restore
            // the stale liquid from the accepted movement.
            state.Revision = Math.Max(state.Revision, item.ItemRevision);
            state.Amount = item.Amount;
            state.Health = item.Health;
            state.Nailed = item.Nailed;
            state.Extras = (float[])item.ExtraValues.Clone();
            var d = state.Details ?? (state.Details = new ItemDetails());
            if (fence.Target && NativeSoupSlice.IsPot(item.PrefabIndex))
                NativeSoupSlice.CopyRecipe(d, item.Amount, item.Health, item.ExtraValues);
            else if (fence.Target)
            {
                bool observedCurrentWater = d.RecipeKind == 2 && d.Water == item.Health &&
                    d.HasCookable && IsFinite(d.CookHeat);
                d.RecipeKind = 2; d.Water = item.Health; d.TeaType = (int)item.Amount;
                d.TeaAmount = item.ExtraValues[0]; d.CookedTeaAmount = item.ExtraValues[1];
                // An in-sync kettle may already be cooling normally.
                if (fence.Heat.HasValue && !observedCurrentWater)
                { d.HasCookable = true; d.CookHeat = fence.Heat.Value; }
            }
            else d.RecipeKind = 0;
        }

        private void ObserveOrderedNativeWaterChange(ItemRecord item)
        {
            if (_nativeWaterFences.TryGetValue(item.ItemId, out var fence) &&
                item.ItemRevision > fence.Endpoint.Revision && item.Health != fence.Endpoint.Water)
                _nativeWaterFences.Remove(item.ItemId);
        }

        private bool ConflictsNativeWaterFence(uint id, uint revision, float health, ItemDetails details, uint producer,
            bool orderedItemState = false)
        {
            if (!_nativeWaterFences.TryGetValue(id, out var fence)) return false;
            if (revision < fence.Endpoint.Revision) return true;
            float water = health;
            if (details?.RecipeKind > 0)
            {
                // Use recipe water only when SaveItemDetails will persist that
                // exact layout. Handovers without recipe details compare Health.
                byte expectedRecipe = fence.Endpoint.Prefab >= 382 ? (byte)2 : (byte)1;
                if (!fence.Target || details.RecipeKind != expectedRecipe || !details.HasFiniteRecipeFields())
                    return true;
                water = details.Water;
            }
            if (!IsFinite(water)) return true;
            // An Unreliable pose (including a bulk-upgraded one) can overtake
            // the Interactive ACK. Only the ordered ItemState lane may advance
            // liquid across a pour or withdrawal cut; its accepted higher revision
            // then supersedes earlier poses. Same-liquid poses still flow.
            if (revision > fence.Endpoint.Revision && fence.Producer == 0 && !fence.AwaitingRoute &&
                fence.PrivateBeltRevision == 0 && orderedItemState) return false;
            return water != fence.Endpoint.Water;
        }
    }
}
