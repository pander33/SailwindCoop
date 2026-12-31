using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // RequestId was originally a postal UI id (ordinary deliveries: zero).
        // Substitute a one-shot routing token only for the leader round trip.
        private sealed class DeliveryRoute
        {
            public uint Session, Subscription, LeaderSubscription, Bubble, Epoch, ClientRequest;
            public Guid Crew, Freight;
            public bool LegacyJournalChanged;
            public int Item;
            public long Expires;
            public MissionEntry? BoundJournal;
            public bool ForeignCrew;
            public bool PrepareOnly, CheckGoldRock, SurveyedAtRequest, AwaitingServerPose, SurveyedVanillaPorts;
            public uint Lifecycle;
            public MissionRelease Release;
            public ReleasedMissionObserverReceipt ObserverReceipt;

            // The physical Drop has its own lifetime. Its observation may own a
            // shorter deferred reply, but cannot extend, replace or erase the Drop.
            public DeliveryRoute ForRelease(MissionRelease proof, ReleasedMissionObserverReceipt observer)
            {
                var route = (DeliveryRoute)MemberwiseClone();
                route.Release = proof;
                route.ObserverReceipt = observer;
                return route;
            }
        }

        private readonly Dictionary<uint, DeliveryRoute> _deliveries = new Dictionary<uint, DeliveryRoute>();
        private uint _deliveryToken;

        private static bool VanillaMissionPeers(WorldClientSession source, WorldClientSession leader) =>
            ((source.ModFeatures | leader.ModFeatures) & (ModFeatures.EconomyOverhaul | ModFeatures.MissionRework)) == 0;

        // Mission Rework moves the hand-in to the receiving area and keeps the vanilla reward,
        // so a staged crate is settled here too. Economy Overhaul has prices of its own.
        private static bool VanillaMissionReward(WorldClientSession source, WorldClientSession leader, bool staged) =>
            staged ? ((source.ModFeatures | leader.ModFeatures) & ModFeatures.EconomyOverhaul) == 0
                : VanillaMissionPeers(source, leader);

        private static ModFeatures MissionMods(MissionEntry mission) =>
            (mission.PostalKind != 0 ? ModFeatures.PostalExpansion : ModFeatures.None) |
            (mission.ModFlags != 0 ? ModFeatures.EconomyOverhaul : ModFeatures.None);

        private void ForwardMissionDelivery(WorldClientSession source, PlayerRecord actor, ActiveBubble bubble,
            MissionDeliverMsg request, DeliveryRoute released = null)
        {
            if (!_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                !Database.Players.TryGetValue(leader.PlayerId, out var hostPlayer) ||
                !Database.Crews.TryGetValue(actor.CrewId, out var crew)) return;

            bool witnessedRelease = released != null;
            void Reply(uint requestId, bool delivered, string message) =>
                SendObservedMissionResult(source, requestId, released?.ObserverReceipt, delivered, message);

            if (!witnessedRelease && request.InstanceId > 0 && BlocksLegacyAtomicBoundMission((uint)request.InstanceId))
            {
                if (request.RequestId != 0)
                    Reply(request.RequestId, false, "This drop belongs to the cargo owner's pending hand-in.");
                return;
            }

            // For a policy-aware sender the existing PrepareOnly bit is also a
            // no-downgrade intent. The server still decides whether it fits.
            bool requiresPreparation = source.SupportsMissionPortPolicy && request.PrepareOnly;
            bool foreignCrew = hostPlayer.CrewId != actor.CrewId && !Config.IsSingleCrewMode;
            if (source.SupportsMissionPortPolicy && foreignCrew && !witnessedRelease &&
                !request.PostalDropOff && request.RequestId == 0)
            {
                Reply(0, false, "Your crew route changed. Move the cargo out and try again.");
                return;
            }
            if (foreignCrew && request.PostalDropOff)
            {
                Reply(request.RequestId, false,
                    "A member of your own crew needs to lead this area for postal deliveries.");
                return;
            }

            MissionEntry? journal = null;
            ItemRecord cargo = null;
            if (!request.PostalDropOff && (!request.StagedCargo || foreignCrew || requiresPreparation) &&
                Database.Items.TryGetValue((uint)request.InstanceId, out cargo) && cargo.MissionIndex >= 0 &&
                Economy.CanDeliverCargo(actor, cargo, request.PrefabIndex, request.PortIndex))
            {
                foreach (var mission in crew.SavedMissions)
                    if (mission.MissionIndex == cargo.MissionIndex) journal = mission;
            }
            if (foreignCrew && !journal.HasValue)
            {
                if (requiresPreparation)
                    Reply(request.RequestId, false, "Cargo does not match your current mission.");
                return;
            }
            if (foreignCrew && cargo.AccessMode == ItemAccessMode.Public)
            {
                Reply(request.RequestId, false, "This cargo has no matching delivery record.");
                return;
            }
            Guid freight = journal.HasValue ? Economy.FreightId(crew.CrewId, journal.Value.MissionIndex) : Guid.Empty;

            // Both the requester and the leader must understand non-destructive
            // preparation in this crew relationship; the cross-crew-only builds
            // must never see a PrepareOnly packet for a member of their own crew.
            bool peersReady = foreignCrew
                ? source.SupportsPreparedMissionDelivery && leader.SupportsPreparedMissionDelivery
                : source.SupportsCrewPreparedMissionDelivery && leader.SupportsCrewPreparedMissionDelivery;
            bool surveyedVanillaPorts = source.SurveyedVanillaMissionScene && leader.SurveyedVanillaMissionScene;
            request.PrepareOnly = surveyedVanillaPorts && journal.HasValue && journal.Value.PostalKind == 0 &&
                (!request.StagedCargo || requiresPreparation) && peersReady && (!witnessedRelease || source.SupportsReleasedMissionDelivery && leader.SupportsReleasedMissionDelivery) &&
                (request.RequestId != 0 || witnessedRelease) && !HasCanonicalCargoCredit &&
                journal.Value.ModFlags == 0 && (foreignCrew || cargo.AccessMode != ItemAccessMode.Public) &&
                VanillaMissionReward(source, leader, request.StagedCargo) &&
                PreparedMissionPorts.TryResolve(Ports, journal.Value.OriginPort, surveyedVanillaPorts, out _) &&
                PreparedMissionPorts.TryResolve(Ports, journal.Value.DestinationPort, surveyedVanillaPorts, out _);
            // A release witness already came from the physical authority. It is
            // never a destructive legacy relay or an instruction to run vanilla.
            if (witnessedRelease && !request.PrepareOnly)
            {
                Reply(0, false, "Server-checked delivery is unavailable for this route or crew leader.");
                return;
            }
            if (requiresPreparation && !request.PrepareOnly)
            {
                Reply(request.RequestId, false,
                    "Server-checked delivery is unavailable for this route or crew leader. No cargo was handed in.");
                return;
            }
            if (!request.PrepareOnly &&
                (freight != Guid.Empty ||
                 Database.Items.TryGetValue((uint)request.InstanceId, out var persisted) && Economy.IsBoundFreightItem(persisted)))
            {
                Reply(request.RequestId, false, "Update the crew clients before delivering this cargo.");
                return;
            }
            if (source.SupportsMissionPortPolicy && !request.PrepareOnly && !request.PostalDropOff && !request.StagedCargo)
            {
                if (!journal.HasValue)
                {
                    Reply(request.RequestId, false, "The server could not verify an ordinary unbound delivery.");
                    return;
                }
                // A mod prices this mission. A leader of the same crew has it in its own journal and settles it there.
                if (foreignCrew && MissionMods(journal.Value) != ModFeatures.None)
                {
                    Reply(request.RequestId, false, "A member of your own crew needs to lead this area for this delivery.");
                    return;
                }
            }
            if (!request.PrepareOnly && !request.PostalDropOff && !foreignCrew)
            {
                MissionEntry? own = journal;
                if (!own.HasValue && Database.Items.TryGetValue((uint)request.InstanceId, out var staged))
                    foreach (var mission in crew.SavedMissions)
                        if (mission.MissionIndex == staged.MissionIndex) own = mission;
                ModFeatures needed = own.HasValue ? MissionMods(own.Value) : ModFeatures.None;
                // Without the mod the leader has no such mission, or would pay it by the game's own rules.
                if ((leader.ModFeatures & needed) != needed)
                {
                    Reply(request.RequestId, false, "The player leading this area does not have the mod this mission needs.");
                    return;
                }
            }
            bool self = source.SessionId == leader.SessionId;
            if (self && !request.PrepareOnly)
            {
                if (source.SupportsCrewPreparedMissionDelivery && request.RequestId != 0)
                    Reply(request.RequestId, false, "Cargo delivery is not available here.");
                return; // A legacy leader runs the vanilla trigger locally, never a self relay.
            }
            // The surveyed point is the office trigger; the receiving area is elsewhere in the port.
            bool surveyed = request.PrepareOnly && !request.StagedCargo && request.PortIndex == 0 &&
                surveyedVanillaPorts && !Ports.HasPortOverride(0);
            long now = CurrentLogicMs();
            int queued = 0;
            bool blocked = false;
            string blockedText = null;
            List<uint> retired = null;
            foreach (var pair in _deliveries)
            {
                var old = pair.Value;
                bool stillRoutable = TryResolveMissionDeliveryRoute(old, out var oldSource, out _, out _, out var oldCrew, out _) &&
                    (!old.BoundJournal.HasValue || TryMatchDeliveryMission(oldCrew, old, out _));
                if (stillRoutable && old.Release != null &&
                    (!Database.Items.TryGetValue((uint)old.Item, out var priorItem) || !IsCurrentMissionRelease(old, priorItem)))
                {
                    // A newer accepted Drop may hit PortDude before the old grace period expires.
                    // Give its old request a terminal result, but never block the fresh observation.
                    stillRoutable = false;
                    SendObservedMissionResult(oldSource, old.ClientRequest, old.ObserverReceipt, false,
                        "Cargo changed before delivery. The earlier drop was not handed in.");
                }
                else if (!stillRoutable)
                    SendReleasedMissionObserverResult(old.ObserverReceipt, false, ReleaseInterrupted);
                if (!stillRoutable || old.Expires <= now)
                {
                    // A still-current scheduled position check owns its final timeout notice.
                    // An invalidated authority route can never commit or keep a slot reserved.
                    if (!stillRoutable || !old.AwaitingServerPose)
                    {
                        if (retired == null) retired = new List<uint>();
                        retired.Add(pair.Key);
                    }
                    continue;
                }
                if (!blocked && old.Item == request.InstanceId && old.Bubble == bubble.BubbleId && old.Epoch == bubble.BubbleEpoch)
                {
                    blocked = true;
                    if (old.PrepareOnly || request.PrepareOnly)
                        blockedText = "Cargo delivery is already being checked.";
                }
                if (!blocked && journal.HasValue && old.Crew == actor.CrewId && old.BoundJournal.HasValue &&
                    old.BoundJournal.Value.MissionIndex == journal.Value.MissionIndex &&
                    (old.PrepareOnly || request.PrepareOnly) &&
                    !(old.PrepareOnly && request.PrepareOnly && freight != Guid.Empty && old.Freight == freight))
                {
                    // Only stable freight generations allow parallel hand-ins.
                    // Legacy entries reserve the entire slot and must never be
                    // inferred from a similar replacement journal.
                    blocked = true;
                    blockedText = "A delivery for this mission is pending. Please try again.";
                }
                if (old.Session == source.SessionId && old.Subscription == source.SubscriptionId) queued++;
            }
            if (retired != null) foreach (var key in retired) _deliveries.Remove(key);
            if (blocked)
            {
                if (blockedText != null)
                    Reply(request.RequestId, false, blockedText);
                return;
            }
            if (queued >= 32 || _deliveries.Count >= 4096)
            {
                if (witnessedRelease) Reply(0, false, "Cargo delivery is busy. Move the cargo out and try again.");
                return;
            }
            var route = released ?? new DeliveryRoute
            {
                Session = source.SessionId, Subscription = source.SubscriptionId, Crew = actor.CrewId, Freight = freight,
                LeaderSubscription = leader.SubscriptionId, Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch,
                ForeignCrew = foreignCrew, Lifecycle = request.PrepareOnly ? cargo.LifecycleRevision : 0,
                ClientRequest = request.RequestId, Item = request.InstanceId, Expires = now + 30000L, BoundJournal = journal,
            };
            route.PrepareOnly = request.PrepareOnly;
            route.SurveyedVanillaPorts = surveyedVanillaPorts;
            route.CheckGoldRock = surveyed;
            route.SurveyedAtRequest = surveyed && TryMissionCargoWorldPos(cargo, out var requestPos) &&
                (requestPos - GoldRockHandInCenter).sqrMagnitude <= 6.5f * 6.5f;
            if (witnessedRelease || self)
            {
                SettlePreparedMissionAfterObservation(source, actor, crew, bubble, route);
                return;
            }
            // Ensure the bubble leader has a fresh crew roster (so IsPeerInLeaderCrew
            // agrees with server foreignCrew) and the cargo with its owner strictly
            // ahead of MissionDeliver on the same reliable InteractiveChannel.
            if (_rosterDue)
                SendCrewRosterToSession(leader);
            if (cargo == null && request.InstanceId > 0)
                Database.Items.TryGetValue((uint)request.InstanceId, out cargo);
            if (cargo != null && cargo.Placement != ItemPlacementKind.Tombstone)
                SendMissionCargoIdentity(leader, bubble, cargo);
            uint token = QueueDeliveryRoute(route);
            request.RequestId = token;
            var writer = new NetDataWriter();
            request.Serialize(writer);
            if (!Router.ForwardToBubbleLeader(source.Routing, bubble, _routingByNetId, request.Type,
                    new ArraySegment<byte>(writer.CopyData()), DeliveryMethod.ReliableOrdered))
                _deliveries.Remove(token);
        }

        private uint QueueDeliveryRoute(DeliveryRoute route)
        {
            uint token;
            do { token = unchecked(++_deliveryToken); } while (token == 0 || _deliveries.ContainsKey(token));
            _deliveries.Add(token, route);
            return token;
        }

        private void SettlePreparedMissionAfterObservation(WorldClientSession source, PlayerRecord actor,
            CrewRecord crew, ActiveBubble bubble, DeliveryRoute route)
        {
            // A native trigger and the holder/world pose travel on different
            // streams. Both the local leader and a relayed hand-in get a short
            // opportunity to receive the arriving pose. A known departure
            // after a near request is rejected without waiting for a return.
            bool confirmed = MeetsPreparedMissionPosition(route);
            if (!confirmed && !route.SurveyedAtRequest && Scheduler != null)
            {
                route.AwaitingServerPose = true;
                route.Expires = Math.Min(route.Expires, CurrentLogicMs() + 2000L);
                uint waiting = QueueDeliveryRoute(route);
                Scheduler.RunAfter(650L, () => CheckDeferredMissionHandIn(waiting));
                return;
            }
            FinishOwnMissionDelivery(source, actor, crew, bubble, route, confirmed);
        }

        private void FinishOwnMissionDelivery(WorldClientSession source, PlayerRecord actor, CrewRecord crew,
            ActiveBubble bubble, DeliveryRoute route, bool positionConfirmed)
        {
            if (TryStageAtomicBoundMission(source, route, positionConfirmed)) return;
            // A negotiated leader Drop has already chosen the staged path.
            // Lost authority, position, wallet or policy cannot switch payout paths.
            if (route.Release?.OwnLeaderElectedAtomic == true)
            {
                SendObservedMissionResult(source, route.ClientRequest, route.ObserverReceipt, false,
                    "The cargo hand-in expired or changed. Pick up the cargo and try again.");
                return;
            }
            MissionEntry settled = default;
            bool delivered = positionConfirmed && TryCommitPreparedDelivery(source, actor, crew, bubble, route, out settled);
            SendObservedMissionResult(source, route.ClientRequest, route.ObserverReceipt, delivered,
                delivered ? PreparedMissionSuccess(settled) : "Delivery not confirmed. Move the cargo out and try again.");
        }

        // Reuse the reply fence when deciding which pending routes may still
        // reserve a crate or journal slot, including delayed self hand-ins.
        private bool TryResolveMissionDeliveryRoute(DeliveryRoute route, out WorldClientSession target,
            out WorldClientSession leader, out PlayerRecord actor, out CrewRecord crew, out ActiveBubble bubble)
        {
            leader = null;
            actor = null;
            crew = null;
            bubble = null;
            return _sessionsById.TryGetValue(route.Session, out target) && target.Stage == PeerJoinStage.Playing &&
                target.SubscriptionId == route.Subscription && target.Routing.BubbleId == route.Bubble &&
                Clusterer.CurrentBubbles.TryGetValue(route.Bubble, out bubble) && bubble.BubbleEpoch == route.Epoch &&
                bubble.MemberNetIds.Contains(target.NetId) &&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out leader) && leader.Stage == PeerJoinStage.Playing &&
                leader.SubscriptionId == route.LeaderSubscription && leader.Routing.BubbleId == route.Bubble &&
                Database.Players.TryGetValue(target.PlayerId, out actor) && actor.CrewId == route.Crew &&
                Database.Players.TryGetValue(leader.PlayerId, out var hostPlayer) &&
                route.ForeignCrew == (hostPlayer.CrewId != actor.CrewId && !Config.IsSingleCrewMode) &&
                Database.Crews.TryGetValue(route.Crew, out crew);
        }

        private void CheckDeferredMissionHandIn(uint token)
        {
            if (!_deliveries.TryGetValue(token, out var route) || !route.AwaitingServerPose) return;
            _deliveries.Remove(token);
            if (!TryResolveMissionDeliveryRoute(route, out var source, out _, out var actor, out var crew, out var bubble))
            {
                SendReleasedMissionObserverResult(route.ObserverReceipt, false, ReleaseInterrupted);
                return;
            }
            bool positionConfirmed = CurrentLogicMs() < route.Expires && MeetsPreparedMissionPosition(route);
            FinishOwnMissionDelivery(source, actor, crew, bubble, route, positionConfirmed);
        }

        private void ReturnMissionDelivery(WorldClientSession leader, ActiveBubble bubble, MissionDeliverResultMsg result)
        {
            if (!_deliveries.TryGetValue(result.RequestId, out var pending) || pending.AwaitingServerPose) return;
            if (CurrentLogicMs() >= pending.Expires ||
                !TryResolveMissionDeliveryRoute(pending, out var target, out var currentLeader, out var actor, out var crew, out var currentBubble))
            {
                _deliveries.Remove(result.RequestId);
                return;
            }
            if (!ReferenceEquals(currentLeader, leader) || !ReferenceEquals(currentBubble, bubble)) return;
            _deliveries.Remove(result.RequestId);

            if (pending.PrepareOnly && result.Delivered)
            {
                var journal = pending.BoundJournal.Value;
                string prefix = pending.ForeignCrew ? "SOLO_DELIVER:" : "PREPARED_DELIVER:";
                string expected = prefix + journal.MissionIndex + ":" + journal.DestinationPort;
                if (result.Text == expected)
                    SettlePreparedMissionAfterObservation(target, actor, crew, bubble, pending);
                else
                    SendMissionDeliveryResult(target, pending.ClientRequest, false,
                        "Delivery not confirmed. Move the cargo out and try again.");
                return;
            }
            if (result.Delivered && pending.ForeignCrew && pending.BoundJournal.HasValue)
            {
                var journal = pending.BoundJournal.Value;
                string expected = "SOLO_DELIVER:" + journal.MissionIndex + ":" + journal.DestinationPort;
                if (result.Text != expected || !TryMatchDeliveryMission(crew, pending, out _)) return;
            }
            else if (result.Text?.StartsWith("SOLO_DELIVER:", StringComparison.Ordinal) == true ||
                result.Text?.StartsWith("PREPARED_DELIVER:", StringComparison.Ordinal) == true) return;

            result.RequestId = pending.ClientRequest;
            _transport.SendToPeer(target.SessionId, PeerExt.ChannelFor(result.Type), DeliveryMethod.ReliableOrdered, result);
        }

        private static string PreparedMissionSuccess(MissionEntry journal)
        {
            int delivered = journal.DeliveredGoods + 1;
            return "Cargo delivered (" + delivered + " / " + journal.GoodCount + ")." +
                (delivered == journal.GoodCount ? " Mission complete." : "");
        }

        private void SendObservedMissionResult(WorldClientSession source, uint requestId,
            ReleasedMissionObserverReceipt observer, bool delivered, string text)
        {
            if (source != null) SendMissionDeliveryResult(source, requestId, delivered, text);
            // The simulator may have armed its own PortDude UI. Acknowledge it
            // separately without making it the WAL/reward submitter.
            SendReleasedMissionObserverResult(observer, delivered, text);
        }

        private void SendMissionDeliveryResult(WorldClientSession session, uint requestId, bool delivered, string text)
        {
            _transport.SendToPeer(session.SessionId, PeerExt.ChannelFor(MsgType.MissionDeliverResult),
                DeliveryMethod.ReliableOrdered, new MissionDeliverResultMsg { RequestId = requestId, Delivered = delivered, Text = text });
        }

        // Both surveyed level24 scenes match this recorded Gold Rock PortDude
        // center at millimetre precision. Keep one stable server gate for both.
        // This is the mission trigger, not a berth or a consumable merchant.
        internal static readonly Vector3 GoldRockHandInCenter = new Vector3(-43632.662f, 2.515f, -44079.317f);

        private static bool NearGoldRockHandIn(Vector3 position) =>
            (position - GoldRockHandInCenter).sqrMagnitude <= 9.5f * 9.5f;

        private bool MeetsPreparedMissionPosition(DeliveryRoute route) =>
            !route.CheckGoldRock || Database.Items.TryGetValue((uint)route.Item, out var cargo) &&
            TryMissionCargoWorldPos(cargo, out var pos) && NearGoldRockHandIn(pos);

        private bool TryMissionCargoWorldPos(ItemRecord cargo, out Vector3 realPos)
        {
            realPos = Vector3.zero;
            if (cargo.Placement == ItemPlacementKind.PlayerHand &&
                _onlineSessionByPlayerId.TryGetValue(cargo.HolderPlayerId, out var sid) &&
                _sessionsById.TryGetValue(sid, out var holder) && holder.Stage == PeerJoinStage.Playing &&
                holder.PendingTeleportVesselId == Guid.Empty)
                realPos = holder.Routing.RealPos; // current holder, not the crate's last world anchor
            else if (cargo.Placement == ItemPlacementKind.WorldShore && string.IsNullOrEmpty(cargo.SceneKey))
                realPos = cargo.LocalPos;
            else if (cargo.Placement == ItemPlacementKind.VesselDeck && string.IsNullOrEmpty(cargo.SceneKey) &&
                Database.Vessels.TryGetValue(cargo.VesselId, out var vessel) && !vessel.IsStored)
                realPos = vessel.RealPos + WorldPortCatalog.NormalizeOrIdentity(vessel.Rot) * cargo.LocalPos;
            else return false;
            return realPos != Vector3.zero && IsReasonablePos(realPos);
        }

        private void BroadcastPreparedMissionCommit(CrewRecord crew, MissionEntry[] journal,
            long now, byte destination, int amount, int origin, int rep, bool complete)
        {
            CrewMissionStateMsg NewState(int wallet, byte region, int gain, bool finished)
                => new CrewMissionStateMsg
                {
                    CrewId = crew.CrewId, Revision = (uint)Database.DomainRevision, Missions = journal,
                    HasRewardNotice = true, RewardAmount = wallet, CurrencyRegion = destination,
                    RepRegion = region, RepAmount = gain, MissionCompleted = finished,
                };
            var legacyOrigin = rep > 0 && origin >= 0 ? NewState(0, (byte)origin, rep, false) : null;
            var legacyDestination = NewState(amount, destination, rep, complete);
            foreach (Guid id in crew.MemberPlayerIds)
            {
                if (!_onlineSessionByPlayerId.TryGetValue(id, out var sid) || !_sessionsById.TryGetValue(sid, out var member) ||
                    member.Stage != PeerJoinStage.Playing) continue;
                if (member.SupportsPreparedMissionReputationFence)
                {
                    if (rep == 0 || !Database.Players.TryGetValue(id, out var pr))
                    {
                        var own = NewState(amount, destination, rep, complete);
                        StampFreightProjection(own, member, crew);
                        _transport.SendToPeer(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, own);
                        continue;
                    }
                    var absolute = NewState(amount, destination, rep, complete);
                    StampFreightProjection(absolute, member, crew);
                    StampPreparedReputation(member, pr, absolute, now);
                    _transport.SendToPeer(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, absolute);
                    continue;
                }
                // Compatibility: old observers still understand the original two
                // relative notices, not an absolute per-player generation.
                member.SkipRepOverwriteUntilWallMs = now + 5000L;
                // A policy-aware observer may lack the native reputation
                // projector (e.g. unknown scene), but still needs bound IDs.
                bool hasFreight = member.UnderstandsBoundMissionCargo || member.UnderstandsExactMissionCargo;
                if (legacyOrigin != null)
                {
                    var originNotice = hasFreight ? NewState(0, (byte)origin, rep, false) : legacyOrigin;
                    if (hasFreight) StampFreightProjection(originNotice, member, crew);
                    _transport.SendToPeer(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, originNotice);
                }
                var destinationNotice = hasFreight ? NewState(amount, destination, rep, complete) : legacyDestination;
                if (hasFreight) StampFreightProjection(destinationNotice, member, crew);
                _transport.SendToPeer(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, destinationNotice);
            }
        }

        private bool TryMatchDeliveryMission(CrewRecord crew, DeliveryRoute route, out MissionEntry prior)
        {
            prior = default;
            if (route.LegacyJournalChanged || !route.BoundJournal.HasValue) return false;
            var expected = route.BoundJournal.Value;
            if (Economy.FreightId(crew.CrewId, expected.MissionIndex) != route.Freight) return false;
            foreach (var current in crew.SavedMissions)
            {
                if (current.MissionIndex != expected.MissionIndex) continue;
                if (current.DeliveredGoods < expected.DeliveredGoods || current.DeliveredGoods >= current.GoodCount)
                    return false;
                // Two confirmed physical crates may settle on the same bound
                // freight. Advance from the current count, not the queued one.
                if (route.Freight != Guid.Empty) expected.DeliveredGoods = current.DeliveredGoods;
                if (!expected.Equals(current)) return false;
                prior = current;
                return true;
            }
            return false;
        }

        private bool TryCommitPreparedDelivery(WorldClientSession session, PlayerRecord actor, CrewRecord crew,
            ActiveBubble bubble, DeliveryRoute route, out MissionEntry settled)
        {
            settled = default;
            if (!TryMatchDeliveryMission(crew, route, out var prior) ||
                HasCanonicalCargoCredit || !Database.Items.TryGetValue((uint)route.Item, out var cargo) ||
                !IsItemInBubbleScope(cargo, bubble) || IsDeckAuthorityPending(itemId: cargo.ItemId) ||
                cargo.Placement == ItemPlacementKind.PlayerBelt || IsManagedCarrierItem(route.Item) ||
                !PreparedMissionPorts.TryResolve(Ports, prior.OriginPort, route.SurveyedVanillaPorts, out var start) ||
                !PreparedMissionPorts.TryResolve(Ports, prior.DestinationPort, route.SurveyedVanillaPorts, out var end) ||
                !EconomyEngine.TryPreparedFreightRewardInputs(prior, out int price, out float baseRep) ||
                prior.DeliveredGoods < 0 || prior.DeliveredGoods >= prior.GoodCount) return false;

            // Staging permits ordinary settlement here only for a currently
            // witnessed Drop. A loose pose replayed from a checkpoint cannot
            // replace consent when a Ready or a closed attempt kept no live route.
            // This rule is fixture-only: the ordinary Dedicated path is unchanged.
            if (AtomicMissionStageConfigured && route.Freight != Guid.Empty &&
                prior.DestinationPort == AtomicBoundMissionDelivery.DestinationPort &&
                (route.Release?.Witnessed != true || route.Release.Revision == 0))
                return false;

            if (route.Release?.IsOwnLeaderDrop == true &&
                (Economy.ResolveActiveWallet(actor, out var currentShared) == null ||
                 (currentShared?.CrewId == crew.CrewId) != route.Release.OwnLeaderSharedAtDrop))
                return false;

            if (route.Release != null && (!StillReleasedForSettlement(session, actor, cargo, route) ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) || !VanillaMissionPeers(session, leader)))
                return false;

            // Crew ownership is not physical custody. While the leader replies
            // another player may have picked up or stored the submitted crate.
            if (!LooseMissionCargo(cargo) &&
                !(cargo.Placement == ItemPlacementKind.PlayerHand && cargo.HolderPlayerId == actor.PlayerId))
                return false;

            // Complement the native trigger near Gold Rock with a broad server
            // check (1.5m trigger + 8m pivot, crate and sampling tolerance).
            // A missing/far authoritative pose is never treated as overlapping.
            if (!MeetsPreparedMissionPosition(route)) return false;

            // Vanilla Mission.DeliverGood: integer division before the fee, single-
            // precision arithmetic and Mathf.RoundToInt (ties to even). No Unity
            // preview: EndMission charges nothing when the final crate is delivered.
            int daysLate = Config.MissionTimerMode == ServerConfig.NoDeadline ? 0 :
                (int)Math.Max(0L, Math.Min(10L, (long)Database.GameDay - prior.DueDay));
            EconomyEngine.CalculatePreparedFreightRewardV1(price, baseRep, daysLate, out int amount, out int rep);
            var next = prior;
            next.DeliveredGoods++;
            var merged = new List<MissionEntry>(crew.SavedMissions);
            int index = merged.IndexOf(prior);
            if (index < 0) return false;
            bool complete = next.DeliveredGoods == next.GoodCount;
            if (complete) merged.RemoveAt(index);
            else merged[index] = next;
            int origin = start.Region != end.Region ? start.Region : -1;
            var delivery = new EconomyEngine.PreparedDelivery
            {
                Item = cargo.ItemId, Lifecycle = route.Lifecycle, Crew = crew.CrewId, Before = prior,
                Journal = merged.ToArray(), Origin = origin, Destination = end.Region, Reputation = rep,
                HistoryDay = Database.GameDay, HistoryDestination = end.Name,
            };
            var reward = new MissionRewardMsg
            {
                Region = end.Region, Amount = amount, RepAmount = rep, DestinationName = end.Name,
                OriginRegion = start.Region, DestinationRegion = end.Region, GoodPrefabIndex = prior.GoodPrefabIndex,
                ExpectedReward = price,
            };
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!CreditAndNotifyMissionReward(session, actor, crew, reward, now, delivery)) return false;
            settled = prior;
            // An observed release is already one-shot. Keep its witnessed marker
            // for the original short lifetime to answer a late distinct PortDude entry.
            // A tombstoned item can never satisfy the current-release settlement check.
            if (route.Release == null) _missionReleases.Remove(cargo.ItemId);
            _liveMissionCargoItemIds.Remove(cargo.ItemId);
            ClearAllPeersEvictedLiveItem(cargo.ItemId);
            PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = route.Item });
            BroadcastPreparedMissionCommit(crew, delivery.Journal, now, (byte)end.Region, amount, origin, rep, complete);
            return true;
        }
    }
}
