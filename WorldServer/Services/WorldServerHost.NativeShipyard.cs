using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly DurableIntentTickets<EconomyEngine.NativeShipyardTerms> _shipyardQuotes =
            new DurableIntentTickets<EconomyEngine.NativeShipyardTerms>(256, 15000L);

        private readonly Dictionary<ushort, ScopedLease> _pendingPaidShipyardPose = new Dictionary<ushort, ScopedLease>();

        private bool AwaitsPaidShipyardPose(ScopedLease lease) => RequiresScopedAuthorityV1 &&
            _pendingPaidShipyardPose.TryGetValue(lease.Boat, out var pending) && pending.Equals(lease);

        // Only called after the exact authenticated scoped pose is verified.
        private void ObservePaidShipyardPose(ScopedPoseStamp stamp)
        {
            if (_pendingPaidShipyardPose.TryGetValue(stamp.Boat, out var pending) && stamp.Matches(pending) &&
                _scopedLeases.TryGetValue(stamp.Boat, out var live) && live.Equals(pending))
                _pendingPaidShipyardPose.Remove(stamp.Boat);
        }

        private static bool AllowsNativeShipyardClient(HelloExtMsg hello)
        {
            if (hello.GameBuild != NativeShipyard104.GameVersion ||
                (hello.CoreFeatures & HelloExtClientFeatures.AtomicNativeShipyardV1) == 0) return false;
            foreach (var cap in hello.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                if (cap != null && !string.IsNullOrEmpty(cap.Guid) &&
                    (ModCapabilityMap.ClampClientFlags(cap.Guid, cap.FeatureFlags) &
                        (ModFeatures.ShipyardExpansion | ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul |
                         ModFeatures.BetterPorts | ModFeatures.VirtualCrewTrade)) != 0) return false;
            return true;
        }

        internal void HandleNativeShipyard(WorldClientSession session, WorldAdminEnvelopeMsg message, long utc)
        {
            if (!Config.AtomicNativeShipyard || session?.Stage != PeerJoinStage.Playing ||
                (RequiresScopedAuthorityV1 && !session.ScopedGrantSent) || _offlineMaintenanceMode ||
                !ShipyardOrderWire.TryOrder(message, out var request) || request.Epoch != Database.WorldEpoch ||
                !_onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint bound) || bound != session.SessionId)
                return;

            long logic = CurrentLogicMs();
            lock (WalTx.SyncRoot)
            {
                // Recovery owns its wallet projection until the player acknowledges the shore state.
                // Read-only duplicate receipts also must not emit an absolute snapshot over that cut.
                if (session.NativeRescue?.HoldingWallet == true || session.NativeRescue?.WaitingForShore == true)
                {
                    RefuseShipyard(session, request, "Finish recovery before using the shipyard. No new payment was made.");
                    return;
                }
                if (Receipts.TryGet(session.PlayerId, request.Id, utc, out var saved))
                {
                    if (saved.OpKind == (ushort)WalOpKind.ShipyardRefit &&
                        TryMakeShipyardReceipt(request, saved.OperationId, saved.ResultPayload, out var known))
                    {
                        SendPersonalWalletSnapshot(session);
                        SendShipyardReply(session, known);
                    }
                    else RefuseShipyard(session, request, "This shipyard receipt does not match the order.");
                    return;
                }

                if (IsDraining || IsSharedCheckoutWalletRecovering(session.PlayerId))
                {
                    RefuseShipyard(session, request, "The shipyard cannot accept orders while the server is draining or a crew wallet is recovering. No new payment was made.");
                    return;
                }

                if (request.Step == ShipyardOrderStep.Quote)
                {
                    Guid quote;
                    EconomyEngine.NativeShipyardTerms terms;
                    if (_shipyardQuotes.TryReadPending(session.PlayerId, request.Epoch, request.Id, logic, out quote, out terms))
                    {
                        if (!MatchesShipyardTerms(session, request, terms))
                        {
                            RefuseShipyard(session, request, "The shipyard preview changed. Request a new quote.");
                            return;
                        }
                    }
                    else if (!TryPrepareShipyardTerms(session, request, out terms) ||
                        !_shipyardQuotes.TryIssue(session.PlayerId, request.Epoch, request.Id, terms, logic, out quote))
                    {
                        RefuseShipyard(session, request, "This preview cannot be priced at the current shipyard. Nothing was charged.");
                        return;
                    }
                    SendShipyardReply(session, new ShipyardOrderWire.Reply
                    {
                        Result = ShipyardOrderResult.Quote, Epoch = request.Epoch, Id = request.Id, Ticket = quote,
                        Boat = request.Boat, Generation = request.Generation, Repair = terms.Repair,
                        Colors = terms.Colors, Currency = (byte)terms.Currency, Cost = terms.Cost,
                    });
                    return;
                }

                if (request.Step != ShipyardOrderStep.Confirm ||
                    !_shipyardQuotes.TryReadPending(session.PlayerId, request.Epoch, request.Id, logic, out var expected, out var prepared) ||
                    expected != request.Ticket || !MatchesShipyardTerms(session, request, prepared) ||
                    !TryGetShipyardSite(session, request, out var actor, out var vessel, out var port) ||
                    actor.CrewId != prepared.Crew || vessel.VesselId != prepared.Vessel || port.PortIndex != prepared.Port)
                {
                    RefuseShipyard(session, request, "The quote expired or the boat changed. No new payment was made.");
                    return;
                }
                if (!TryReadShipyardLease(vessel, prepared, out var liveLease))
                {
                    RefuseShipyard(session, request, "Vessel authority is changing. No new payment was made.");
                    return;
                }
                if (AwaitsPaidShipyardPose(liveLease))
                {
                    RefuseShipyard(session, request, "The previous shipyard work is still syncing. No new payment was made.");
                    return;
                }
                if (!_shipyardQuotes.TryConsume(session.PlayerId, request.Epoch, expected, logic, out _))
                {
                    RefuseShipyard(session, request, "The quote expired or the boat changed. No new payment was made.");
                    return;
                }
                bool LeaseStillValid() => !_offlineMaintenanceMode && !IsDraining &&
                    session.Stage == PeerJoinStage.Playing &&
                    _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint stillBound) && stillBound == session.SessionId &&
                    session.NativeRescue?.HoldingWallet != true && session.NativeRescue?.WaitingForShore != true &&
                    !IsSharedCheckoutWalletRecovering(session.PlayerId) &&
                    TryGetShipyardSite(session, request, out _, out var currentVessel, out var currentPort) &&
                    ReferenceEquals(vessel, currentVessel) && currentPort.PortIndex == prepared.Port &&
                    TryReadShipyardLease(vessel, prepared, out var current) && current.Equals(liveLease) &&
                    !AwaitsPaidShipyardPose(current);
                var receipt = Economy.CommitNativeShipyard(prepared, utc, LeaseStillValid, paid =>
                {
                    if (RequiresScopedAuthorityV1)
                    {
                        // Paint and repair preserve the rig, physical body and holder. Rebind
                        // the identical authenticated transfer to the paid generation before
                        // clustering can interpret the old generation as a lost source.
                        var successor = new ScopedLease(liveLease.Holder, liveLease.Vessel, liveLease.Boat,
                            vessel.Generation, liveLease.Bubble, liveLease.Epoch, liveLease.Transfer, liveLease.SampleTick);
                        InstallScopedLease(successor);
                        _pendingPaidShipyardPose[vessel.BoatIndex] = successor;
                        InvalidateRefitLeasesForBoat(vessel.BoatIndex);
                        if (TryMakeShipyardReceipt(request, paid.OperationId, paid.ResultPayload, out var updated))
                        {
                            // A later freeze uses the interactive lane. The holder must install
                            // the paid successor first, even if a Market receipt is delayed or
                            // its own pending confirm UI was closed after sending the order.
                            _transport.SendToPeer(liveLease.Holder.Session, PeerExt.InteractiveChannel,
                                DeliveryMethod.ReliableOrdered, ShipyardOrderWire.Pack(ShipyardProjection(updated)));
                        }
                    }
                });
                if (receipt == null || !TryMakeShipyardReceipt(request, receipt.OperationId, receipt.ResultPayload, out var committed))
                {
                    RefuseShipyard(session, request, "The order was refused. Nothing was charged.");
                    return;
                }

                // The absolute authoritative balance is ordered before the native visual receipt.
                SendPersonalWalletSnapshot(session);
                BroadcastWalletStateToCrew(actor.PlayerId, session.SessionId);
                SendShipyardReply(session, committed);
                Sessions.BroadcastToBubble(prepared.Bubble, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    ShipyardOrderWire.Pack(ShipyardProjection(committed)), excludeSessionId: session.SessionId);
                PublishVesselLifecycleEvent("shipyard", vessel);
            }
        }

        private static ShipyardOrderWire.Reply ShipyardProjection(ShipyardOrderWire.Reply committed) =>
            new ShipyardOrderWire.Reply
            {
                Result = ShipyardOrderResult.Projection, Epoch = committed.Epoch, Op = committed.Op,
                Boat = committed.Boat, Generation = committed.Generation, Repair = committed.Repair,
                Colors = committed.Colors, Currency = committed.Currency, Cost = committed.Cost,
            };

        private bool TryReadShipyardLease(VesselRecord vessel, EconomyEngine.NativeShipyardTerms terms, out ScopedLease lease)
        {
            lease = default;
            if (!RequiresScopedAuthorityV1) return true;
            return vessel != null && vessel.Generation == terms.Generation &&
                !_scopedBeltAwaitingPose.ContainsKey(terms.Boat) &&
                Database.TryGetVesselByBoatIndex(terms.Boat, out var live) && ReferenceEquals(vessel, live) &&
                Clusterer.CurrentBubbles.TryGetValue(terms.Bubble, out var bubble) && bubble.BubbleEpoch == terms.BubbleEpoch &&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var holder) &&
                CanPublishScopedVessel(holder, terms.Boat) && _scopedLeases.TryGetValue(terms.Boat, out lease);
        }

        private bool TryGetShipyardSite(WorldClientSession session, ShipyardOrderWire.Order order,
            out PlayerRecord actor, out VesselRecord vessel, out PortCatalogEntry port)
        {
            actor = null; vessel = null; port = default;
            if (!Database.Players.TryGetValue(session.PlayerId, out actor) ||
                !Database.TryGetVesselByBoatIndex(order.Boat, out vessel) || vessel.IsStored ||
                vessel.Generation != order.Generation || vessel.OwnerCrewId == Guid.Empty ||
                actor.CrewId != vessel.OwnerCrewId || !vessel.AllowsControls(actor.PlayerId) ||
                vessel.AssignedBubbleId != session.Routing.BubbleId || Handovers.HasActiveHandover(order.Boat) ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var bubble) ||
                bubble.BubbleEpoch != session.Routing.BubbleEpoch ||
                !bubble.MemberNetIds.Contains(session.NetId) || !bubble.SimulatedBoatIndices.Contains(order.Boat) ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var holder) || !CanPublishScopedVessel(holder, order.Boat) ||
                !Ports.FindNearestPort(vessel.RealPos, out port, out float distance) || distance > NativeShipyard104.PortRadius ||
                !port.IsShipyardHub || port.Region < 0 || port.Region > 2 || Ports.HasPortOverride(port.PortIndex))
                return false;
            float dx = session.Routing.RealPos.x - port.X, dz = session.Routing.RealPos.z - port.Z;
            return IsFinite(dx) && IsFinite(dz) && dx * dx + dz * dz <= NativeShipyard104.PortRadius * NativeShipyard104.PortRadius;
        }

        private bool TryGetShipyardCurrencyRate(int region, out double rate)
        {
            rate = 0;
            if (region < 0 || region > 2 || ModCompat == null) return false;
            if (ModCompat.TryGetNativeShelfRate(region, out float liveRate))
            {
                rate = liveRate;
                return true;
            }
            var market = ModCompat.ClassifyShipyardMarket();
            if (market == ServerModCompatCoordinator.ShipyardMarket.Blocked) return false;
            bool allowUnmarked = market == ServerModCompatCoordinator.ShipyardMarket.Missing && !Config.UseRealStarterWorld;
            return VanillaExportState.TryGetCurrencyRate(Database, region, allowUnmarked, out rate);
        }

        private bool TryPrepareShipyardTerms(WorldClientSession session, ShipyardOrderWire.Order request,
            out EconomyEngine.NativeShipyardTerms terms)
        {
            terms = null;
            if (!TryGetShipyardSite(session, request, out var actor, out var vessel, out var port) ||
                !TryGetShipyardCurrencyRate(port.Region, out double rate) ||
                !NativeShipyard104.TryPrice(vessel, request, rate, out int price))
                return false;
            Economy.ResolveActiveWallet(actor, out var treasury);
            terms = new EconomyEngine.NativeShipyardTerms
            {
                Session = session.SessionId, Bubble = session.Routing.BubbleId, BubbleEpoch = session.Routing.BubbleEpoch,
                Vessel = vessel.VesselId, Player = session.PlayerId, Crew = actor.CrewId,
                Treasury = treasury?.CrewId ?? Guid.Empty, Request = request.Id, Boat = request.Boat,
                Generation = request.Generation, Port = port.PortIndex, Currency = port.Region, Cost = price,
                Repair = request.Repair, DamageAtQuote = vessel.HullDamage, Colors = (int[])request.Colors.Clone(),
            };
            // Lack of funds is reported on confirm, allowing the client to see the agreed price.
            return true;
        }

        private static bool MatchesShipyardTerms(WorldClientSession session, ShipyardOrderWire.Order order,
            EconomyEngine.NativeShipyardTerms terms) =>
            terms.Request == order.Id && terms.Session == session.SessionId && terms.Player == session.PlayerId &&
            terms.Bubble == session.Routing.BubbleId && terms.BubbleEpoch == session.Routing.BubbleEpoch &&
            terms.Generation == order.Generation && terms.Boat == order.Boat && terms.Repair == order.Repair &&
            ShipyardOrderWire.SameColors(terms.Colors, order.Colors);

        private static bool TryMakeShipyardReceipt(ShipyardOrderWire.Order request, ulong operation, byte[] payload,
            out ShipyardOrderWire.Reply reply)
        {
            reply = null;
            if (operation == 0 || !EconomyEngine.TryReadNativeShipyardProjection(payload, out var result) ||
                result.Generation != request.Generation + 1u || result.Boat != request.Boat ||
                result.Repair != request.Repair || !ShipyardOrderWire.SameColors(result.Colors, request.Colors))
                return false;
            result.Result = ShipyardOrderResult.Committed;
            result.Epoch = request.Epoch;
            result.Op = operation;
            result.Id = request.Id;
            result.Ticket = request.Ticket;
            reply = result;
            return true;
        }

        private void RefuseShipyard(WorldClientSession session, ShipyardOrderWire.Order order, string message) =>
            SendShipyardReply(session, new ShipyardOrderWire.Reply
            {
                Result = ShipyardOrderResult.Refused, Epoch = order.Epoch, Id = order.Id, Ticket = order.Ticket,
                Boat = order.Boat, Generation = order.Generation, Notice = message, Colors = order.Colors,
            });

        private void SendShipyardReply(WorldClientSession session, ShipyardOrderWire.Reply reply) =>
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, ShipyardOrderWire.Pack(reply));
    }

    public sealed partial class ServerModCompatCoordinator
    {
        internal enum ShipyardMarket { Blocked, Missing, VanillaSeed }

        // Only consulted when the ordinary shelf check could not confirm live FX.
        internal ShipyardMarket ClassifyShipyardMarket()
        {
            if (_eoFleetInvalid || _eoFleet != null || _marketContinuation != null || CargoPriceGridActive ||
                RequiresEconomyOverhaulAdapter(_config) || _marketHasFx || _marketHasDemand)
                return ShipyardMarket.Blocked;
            if (!_hasMarket) return ShipyardMarket.Missing;
            return _marketVanillaStock && _marketRevision == 0 && _marketPorts.Count > 0
                ? ShipyardMarket.VanillaSeed : ShipyardMarket.Blocked;
        }
    }
}
