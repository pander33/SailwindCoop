using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly DurableIntentTickets<EconomyEngine.NativeShipyardTerms> _shipyardQuotes =
            new DurableIntentTickets<EconomyEngine.NativeShipyardTerms>(256, 15000L);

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
                    actor.CrewId != prepared.Crew || vessel.VesselId != prepared.Vessel || port.PortIndex != prepared.Port ||
                    !_shipyardQuotes.TryConsume(session.PlayerId, request.Epoch, expected, logic, out _))
                {
                    RefuseShipyard(session, request, "The quote expired or the boat changed. No new payment was made.");
                    return;
                }
                var receipt = Economy.CommitNativeShipyard(prepared, utc);
                if (receipt == null || !TryMakeShipyardReceipt(request, receipt.OperationId, receipt.ResultPayload, out var committed))
                {
                    RefuseShipyard(session, request, "The order was refused. Nothing was charged.");
                    return;
                }

                // The absolute authoritative balance is ordered before the native visual receipt.
                SendPersonalWalletSnapshot(session);
                BroadcastWalletStateToCrew(actor.PlayerId, session.SessionId);
                SendShipyardReply(session, committed);
                var projection = new ShipyardOrderWire.Reply
                {
                    Result = ShipyardOrderResult.Projection, Epoch = committed.Epoch, Op = committed.Op,
                    Boat = committed.Boat, Generation = committed.Generation, Repair = committed.Repair,
                    Colors = committed.Colors, Currency = committed.Currency, Cost = committed.Cost,
                };
                Sessions.BroadcastToBubble(prepared.Bubble, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    ShipyardOrderWire.Pack(projection), excludeSessionId: session.SessionId);
                PublishVesselLifecycleEvent("shipyard", vessel);
            }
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

        private bool TryPrepareShipyardTerms(WorldClientSession session, ShipyardOrderWire.Order request,
            out EconomyEngine.NativeShipyardTerms terms)
        {
            terms = null;
            if (!TryGetShipyardSite(session, request, out var actor, out var vessel, out var port) ||
                Database.CurrencyRates?.Rates == null || port.Region >= Database.CurrencyRates.Rates.Length ||
                !NativeShipyard104.TryPrice(vessel, request, Database.CurrencyRates.Rates[port.Region], out int price))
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
}
