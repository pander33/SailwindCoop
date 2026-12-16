using System;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class WageOrder
        {
            internal Guid ClientRequest, Ticket;
            internal WorldClientSession Actor, Authority;
            internal OfficeWagesRequest Debt;
            internal byte[] Basis;
            internal long ExpiresAt;
        }

        // At most one speculative office mutation per server; different offices can
        // share a single treasury row and the native records use the same history.
        private WageOrder _officeWagesOrder;

        private static bool HasOfficeFeature(WorldClientSession session, ModFeatures feature) =>
            session != null && session.Stage == PeerJoinStage.Playing && session.PlayerId != Guid.Empty &&
            (session.ModFeatures & feature) == feature;

        private bool CanOrderWages(WorldClientSession sender, OfficeWagesRequest request)
        {
            if (!Database.OwnedHouses.TryGetValue(request.House, out var ownerCrew) || ownerCrew == Guid.Empty ||
                !Database.Players.TryGetValue(sender.PlayerId, out PlayerRecord actor)) return false;
            return actor.CrewId == ownerCrew || Identity.IsAdmin(sender.PlayerId, sender.IdentityPubKeyHex, "");
        }

        private bool TryGetOfficeAuthority(WorldClientSession sender, ModFeatures feature, out WorldClientSession authority,
            bool allowAuthorityActor = false)
        {
            authority = null;
            return ModCompat != null && !ModCompat.CargoPriceGridActive &&
                _sessionsByNetId.TryGetValue(ModCompat.PrimaryEconomyNetId, out authority) &&
                HasOfficeFeature(authority, feature) && (allowAuthorityActor || authority.SessionId != sender.SessionId);
        }

        private void RouteOfficeWages(WorldClientSession sender, WorldAdminEnvelopeMsg msg)
        {
            if (!HasOfficeFeature(sender, OfficeWagesRequest.Feature) || !OfficeWagesRequest.TryRead(msg, out var request)) return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs < sender.NextOfficeWagesRequestMs) return;
            sender.NextOfficeWagesRequestMs = nowMs + 500;
            if (_officeWagesOrder != null && nowMs >= _officeWagesOrder.ExpiresAt) CancelOfficeWagesOrder();
            if (_officeWagesOrder != null || !CanOrderWages(sender, request) ||
                !TryGetOfficeAuthority(sender, OfficeWagesRequest.Feature, out var authority)) return;
            _transport.SendToPeer(authority.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, request.Encode());
        }

        private void RouteOfficeWagesOrder(WorldClientSession sender, WorldAdminEnvelopeMsg msg)
        {
            const ModFeatures feature = OfficeWagesReceipt.Feature;
            if (!HasOfficeFeature(sender, feature) || !OfficeWagesReceipt.TryOrder(msg, out Guid request, out var debt)) return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs < sender.NextOfficeWagesRequestMs) { SendWageResult(sender, request, OfficeWagesReceipt.Busy); return; }
            sender.NextOfficeWagesRequestMs = nowMs + 500;
            if (Receipts.TryGet(sender.PlayerId, request, nowMs, out var existing))
            {
                bool same = existing.OpKind == (ushort)WalOpKind.EconomyOfficeWages &&
                    existing.ResultPayload != null && existing.ResultPayload.SequenceEqual(debt.Encode().Payload);
                SendWageResult(sender, request, same ? OfficeWagesReceipt.Settled : OfficeWagesReceipt.Refused);
                return;
            }
            if (_officeWagesOrder != null && nowMs >= _officeWagesOrder.ExpiresAt) CancelOfficeWagesOrder();
            if (_officeWagesOrder != null)
            {
                if (_officeWagesOrder.Actor != sender || _officeWagesOrder.ClientRequest != request)
                    SendWageResult(sender, request, OfficeWagesReceipt.Busy);
                return;
            }
            if (debt.Day != Database.GameDay || !CanOrderWages(sender, debt) ||
                !TryGetOfficeAuthority(sender, feature, out var authority, allowAuthorityActor: true))
            {
                SendWageResult(sender, request, OfficeWagesReceipt.Refused);
                return;
            }
            var basis = ModCompat.CaptureOfficeWagesBasis();
            if (basis == null)
            {
                SendWageResult(sender, request, OfficeWagesReceipt.Refused);
                return;
            }
            var order = new WageOrder
            {
                Actor = sender, Authority = authority, ClientRequest = request, Ticket = Guid.NewGuid(),
                Debt = debt, Basis = basis, ExpiresAt = nowMs + 8000,
            };
            _officeWagesOrder = order;
            _transport.SendToPeer(authority.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                OfficeWagesReceipt.Request(order.Ticket, debt));
        }

        private void FinishOfficeWagesOrder(WorldClientSession sender, WorldAdminEnvelopeMsg msg)
        {
            var order = _officeWagesOrder;
            if (order == null || order.Authority != sender || !HasOfficeFeature(sender, OfficeWagesReceipt.Feature) ||
                !OfficeWagesReceipt.TryProposal(msg, out Guid ticket, out var basis, out var result) ||
                order.Ticket != ticket) return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (nowMs >= order.ExpiresAt || ModCompat.PrimaryEconomyNetId != sender.NetId ||
                order.Debt.Day != Database.GameDay ||
                !_sessionsByNetId.TryGetValue(order.Actor.NetId, out var actor) || actor != order.Actor ||
                !CanOrderWages(actor, order.Debt) || Receipts.TryGet(actor.PlayerId, order.ClientRequest, nowMs, out _) ||
                basis == null || !order.Basis.SequenceEqual(basis) ||
                !ModCompat.CanCommitOfficeWages(basis, result, order.Debt))
            {
                CancelOfficeWagesOrder();
                return;
            }

            // Do not set or relay the canonical office state until fsync returns.
            // One WAL fact contains both the result and the replay identity.
            try { new OfficeWagesWal(WalTx).Commit(order.Actor.PlayerId, order.ClientRequest, order.Debt, result, nowMs); }
            catch (Exception e)
            {
                EmitLog("[Economy Overhaul] Office wage WAL commit failed: " + e.GetType().Name);
                CancelOfficeWagesOrder();
                return;
            }
            _officeWagesOrder = null;
            ModCompat.CommitOfficeWages(result, _transport, BuildActiveModCompatPeers(), sender.NetId);
            SendWageResult(sender, ticket, OfficeWagesReceipt.Settled, result);
            SendWageResult(order.Actor, order.ClientRequest, OfficeWagesReceipt.Settled);
        }

        private void CancelOfficeWagesOrder()
        {
            var order = _officeWagesOrder;
            if (order == null) return;
            _officeWagesOrder = null;
            SendWageResult(order.Authority, order.Ticket, OfficeWagesReceipt.Refused);
            SendWageResult(order.Actor, order.ClientRequest, OfficeWagesReceipt.Refused);
        }

        private void SendWageResult(WorldClientSession receiver, Guid id, byte status, byte[] result = null)
        {
            if (!HasOfficeFeature(receiver, OfficeWagesReceipt.Feature) ||
                !_sessionsByNetId.TryGetValue(receiver.NetId, out var current) || current != receiver) return;
            _transport.SendToPeer(receiver.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                OfficeWagesReceipt.Result(id, status, result));
        }
    }
}