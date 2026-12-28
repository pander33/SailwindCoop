using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const long HandOfferTtlMs = 15_000;
        private const float HandRange = 6f; // Native aim/hold range plus interpolation margin.
        private const long HandSealCooldownMs = 2_000; // Bound checkpoint work, including refused/failed attempts.
        private long _nextHandSealMs;
        private readonly Dictionary<Guid, OpenHandOffer> _handOffers = new Dictionary<Guid, OpenHandOffer>();

        private sealed class OpenHandOffer
        {
            internal readonly WorldClientSession Payer, Payee;
            internal readonly MoneyOfferTerms Terms;
            internal readonly Guid Ticket = Guid.NewGuid(), PayerTreasury, PayeeTreasury;
            internal readonly long ExpiresAt;
            internal bool Seen, Taken, Used, Withdrawn, Committing;
            internal OpenHandOffer(WorldClientSession payer, WorldClientSession payee, MoneyOfferTerms terms,
                Guid payerTreasury, Guid payeeTreasury, long expires)
            {
                Payer = payer; Payee = payee; Terms = terms; PayerTreasury = payerTreasury;
                PayeeTreasury = payeeTreasury; ExpiresAt = expires;
            }

            internal MoneyOfferMsg OfferMessage(MoneyOfferKind kind, bool toPayer) => new MoneyOfferMsg
            {
                FromNetId = toPayer ? Payee.NetId : Payer.NetId, ToNetId = toPayer ? Payer.NetId : Payee.NetId,
                Kind = kind, Currency = Terms.Currency, Amount = kind == MoneyOfferKind.WithdrawExact ? 0 : Terms.Amount,
                Generation = Terms.Generation,
            };
        }

        private bool CanHandTransfer(WorldClientSession s) =>
            s != null && !s.AdminDeckTravelFence && s.SupportsHandTransfers && s.Stage == PeerJoinStage.Playing &&
            s.NativeRescue?.HoldingWallet != true && (!RequiresScopedAuthorityV1 || s.ScopedGrantSent) &&
            _sessionsByNetId.TryGetValue(s.NetId, out var current) && ReferenceEquals(s, current);

        private bool IsHandPair(WorldClientSession a, WorldClientSession b) =>
            !IsPaused && !IsDraining && a.PlayerId != b.PlayerId && CanHandTransfer(a) && CanHandTransfer(b) &&
            a.Routing.BubbleId != 0 && a.Routing.BubbleId == b.Routing.BubbleId &&
            a.Routing.BubbleEpoch == b.Routing.BubbleEpoch &&
            (a.Routing.RealPos - b.Routing.RealPos).sqrMagnitude <= HandRange * HandRange &&
            Clusterer.CurrentBubbles.TryGetValue(a.Routing.BubbleId, out var bubble) &&
            bubble.BubbleEpoch == a.Routing.BubbleEpoch &&
            bubble.MemberNetIds.Contains(a.NetId) && bubble.MemberNetIds.Contains(b.NetId);

        private bool TryGetHandAccounts(WorldClientSession payer, WorldClientSession payee,
            out int[] debit, out int[] credit, out Guid payerTreasury, out Guid payeeTreasury)
        {
            debit = credit = null;
            payerTreasury = payeeTreasury = Guid.Empty;
            return IsHandPair(payer, payee) && Economy.TryHandWallet(payer.PlayerId, out debit, out payerTreasury) &&
                Economy.TryHandWallet(payee.PlayerId, out credit, out payeeTreasury) && !ReferenceEquals(debit, credit);
        }

        private bool HandOfferCurrent(OpenHandOffer offer, long now) =>
            !offer.Withdrawn && now < offer.ExpiresAt &&
            _handOffers.TryGetValue(offer.Payer.PlayerId, out var latest) && ReferenceEquals(latest, offer) &&
            TryGetHandAccounts(offer.Payer, offer.Payee, out _, out _, out var payerTreasury, out var payeeTreasury) &&
            payerTreasury == offer.PayerTreasury && payeeTreasury == offer.PayeeTreasury;

        internal void HandleDurableHandOffer(WorldClientSession actor, MoneyOfferMsg msg, byte channel, DeliveryMethod method)
        {
            if (actor.Stage != PeerJoinStage.Playing || msg.IsRelayRefusal || msg.ToNetId == 0 || msg.ToNetId == actor.NetId ||
                method != DeliveryMethod.ReliableOrdered) return;

            msg.FromNetId = actor.NetId;
            bool begins = msg.Kind == MoneyOfferKind.OfferExact;
            if (!actor.SupportsHandTransfers)
            {
                // Older clients may join and play, but cannot bypass a world's durable payment route.
                if (begins && actor.SupportsExactMoneyOffers && channel == PeerExt.ChannelFor(MsgType.MoneyOffer) &&
                    msg.Terms.IsDisplayable)
                    SendHand(actor, msg.Refusal(MoneyOfferKind.UpgradeRequiredExact));
                return;
            }
            if (channel != PeerExt.MarketChannel || !CanHandTransfer(actor) || !msg.IsExact) return;
            if (msg.Kind == MoneyOfferKind.WithdrawExact)
            {
                if (msg.Amount == 0 && _handOffers.TryGetValue(actor.PlayerId, out var withdrawing) &&
                    ReferenceEquals(withdrawing.Payer, actor) && withdrawing.Payee.NetId == msg.ToNetId &&
                    msg.Terms.Generation == withdrawing.Terms.Generation && msg.Currency == withdrawing.Terms.Currency)
                    WithdrawHandOffer(withdrawing);
                return;
            }
            if (!msg.Terms.IsDisplayable) return;

            long now = CurrentLogicMs();
            if (begins)
            {
                _handOffers.TryGetValue(actor.PlayerId, out var existing);
                if (!_sessionsByNetId.TryGetValue(msg.ToNetId, out var payee) || payee.Stage != PeerJoinStage.Playing)
                {
                    if (existing != null && existing.Terms.Generation != msg.Generation) WithdrawHandOffer(existing);
                    SendHand(actor, msg.Refusal(MoneyOfferKind.UnavailableExact));
                    return;
                }
                if (!payee.SupportsHandTransfers)
                {
                    if (existing != null && existing.Terms.Generation != msg.Generation) WithdrawHandOffer(existing);
                    SendHand(actor, msg.Refusal(MoneyOfferKind.UpgradeRequiredExact));
                    return;
                }
                if (existing != null && existing.Terms.Generation == msg.Generation)
                {
                    // Same nonce never binds new terms/accounts/peer or extends the original TTL.
                    if (!existing.Used && !existing.Taken && existing.Terms.Same(msg.Terms) && ReferenceEquals(existing.Payer, actor) &&
                        ReferenceEquals(existing.Payee, payee) && HandOfferCurrent(existing, now))
                        SendHand(payee, existing.OfferMessage(MoneyOfferKind.OfferExact, false));
                    else SendHand(actor, msg.Refusal(MoneyOfferKind.UnavailableExact));
                    return;
                }
                if (existing != null) WithdrawHandOffer(existing);
                if (!TryGetHandAccounts(actor, payee, out _, out _, out var debit, out var credit))
                {
                    SendHand(actor, msg.Refusal(MoneyOfferKind.UnavailableExact));
                    return;
                }
                if (_handOffers.Count >= Math.Max(32, Config.EmbeddedCapacity * 2))
                {
                    foreach (var old in _handOffers.Values.Where(o => now >= o.ExpiresAt ||
                        !CanHandTransfer(o.Payer) || !CanHandTransfer(o.Payee)).ToArray())
                        _handOffers.Remove(old.Payer.PlayerId);
                    if (_handOffers.Count >= Math.Max(32, Config.EmbeddedCapacity * 2))
                    {
                        SendHand(actor, msg.Refusal(MoneyOfferKind.UnavailableExact));
                        return;
                    }
                }
                var offered = new OpenHandOffer(actor, payee, msg.Terms, debit, credit, now + HandOfferTtlMs);
                _handOffers[actor.PlayerId] = offered;
                SendHand(payee, offered.OfferMessage(MoneyOfferKind.OfferExact, false));
                return;
            }

            if (!_sessionsByNetId.TryGetValue(msg.ToNetId, out var payer) ||
                !_handOffers.TryGetValue(payer.PlayerId, out var incoming) ||
                !ReferenceEquals(incoming.Payer, payer) || !ReferenceEquals(incoming.Payee, actor) ||
                incoming.Used || !incoming.Terms.Same(msg.Terms) || !HandOfferCurrent(incoming, now)) return;
            if (msg.Kind == MoneyOfferKind.ReceivedExact)
            {
                incoming.Seen = true;
                SendHand(payer, incoming.OfferMessage(MoneyOfferKind.ReceivedExact, true));
            }
            else if (msg.Kind == MoneyOfferKind.TakeExact && incoming.Seen)
            {
                incoming.Taken = true;
                SendHand(payer, new HandTransferWire.Control(HandTransferWire.Kind.Authorize, Database.WorldEpoch,
                    incoming.Ticket, incoming.Terms.Generation, actor.NetId, incoming.Terms.Currency,
                    incoming.Terms.Amount).Encode());
            }
        }

        private void WithdrawHandOffer(OpenHandOffer offer)
        {
            if (offer.Withdrawn) return;
            offer.Withdrawn = true;
            if (CanHandTransfer(offer.Payee))
                SendHand(offer.Payee, offer.OfferMessage(MoneyOfferKind.WithdrawExact, false));
        }

        private void SendHand(WorldClientSession peer, INetMessage msg) =>
            _transport.SendToPeer(peer.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, msg);

        private bool TryHandleHandTransferEnvelope(WorldClientSession payer, byte channel, DeliveryMethod delivery,
            ArraySegment<byte> wire)
        {
            if (!HandTransferWire.IsEnvelope(wire)) return false;
            if (channel != PeerExt.MarketChannel || delivery != DeliveryMethod.ReliableOrdered || !CanHandTransfer(payer) ||
                wire.Count > 64 || !Database.RequiresHandTransfers) return true;
            var reader = new NetDataReader(wire.Array, wire.Offset, wire.Offset + wire.Count);
            if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, reader) is BubbleControlEnvelopeMsg env) ||
                reader.AvailableBytes != 0 || !HandTransferWire.TryRead(env, false, out var msg) ||
                msg.Epoch != Database.WorldEpoch) return true;

            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), logic = CurrentLogicMs();
            void Reply(HandTransferWire.Outcome outcome, ulong operation = 0)
            {
                if (CanHandTransfer(payer))
                    SendHand(payer, new HandTransferWire.Control(HandTransferWire.Kind.Result, Database.WorldEpoch,
                        msg.Ticket, status: outcome, operation: operation).Encode());
            }

            if (Receipts.TryGet(payer.PlayerId, msg.Ticket, utc, out var existing))
            {
                var old = existing.OpKind == (ushort)WalOpKind.HandTransferV1 &&
                    existing.Status == (byte)OperationReceiptStatus.Applied
                    ? HandTransferWal.Facts.Decode(existing.ResultPayload) : null;
                if (old == null || old.Epoch != Database.WorldEpoch)
                    Reply(HandTransferWire.Outcome.Unknown);
                else if (msg.Action == HandTransferWire.Kind.Confirm && !old.Matches(msg))
                    Reply(HandTransferWire.Outcome.Conflict);
                else
                {
                    SendPersonalWalletSnapshot(payer); // current balance, never a historical delta
                    Reply(HandTransferWire.Outcome.Committed, existing.OperationId);
                }
                return true;
            }

            bool pending = _handOffers.TryGetValue(payer.PlayerId, out var offer) && offer.Ticket == msg.Ticket &&
                ReferenceEquals(payer, offer.Payer);
            if (msg.Action == HandTransferWire.Kind.Status)
            {
                // A missing/evicted receipt is not evidence that an earlier payment failed.
                SendPersonalWalletSnapshot(payer);
                Reply(pending && offer.Committing ? HandTransferWire.Outcome.Pending : HandTransferWire.Outcome.Unknown);
                return true;
            }

            if (!pending || offer.Used || offer.Committing || !offer.Taken ||
                msg.Other != offer.Payee.NetId || !offer.Terms.Same(msg.Terms))
            {
                Reply(HandTransferWire.Outcome.Unknown);
                return true;
            }

            if (!HandOfferCurrent(offer, logic))
            {
                offer.Used = true;
                WithdrawHandOffer(offer);
                Reply(HandTransferWire.Outcome.Refused);
                return true;
            }

            // Consume permission before entering any external policy callback. Neither a lost
            // result nor a changed balance/request reuses it; status is strictly read-only.
            offer.Used = offer.Committing = true;
            WithdrawHandOfferAfterTake();
            try
            {
                if (logic < _nextHandSealMs ||
                    !TryGetHandAccounts(payer, offer.Payee, out var debit, out var credit, out var source, out var target))
                {
                    Reply(HandTransferWire.Outcome.Refused);
                    return true;
                }
                var facts = new HandTransferWal.Facts
                {
                    Epoch = msg.Epoch, Nonce = msg.Nonce, Recipient = offer.Payee.PlayerId, RecipientNetId = msg.Other,
                    PayerTreasury = source, RecipientTreasury = target, Currency = msg.Currency, Amount = msg.Amount,
                    PayerBefore = debit[msg.Currency], RecipientBefore = credit[msg.Currency],
                };
                if (!Economy.TryCommitHandTransfer(payer.PlayerId, msg.Ticket, facts, utc, () =>
                {
                    long now = CurrentLogicMs();
                    if (!HandOfferCurrent(offer, now)) return false;
                    _nextHandSealMs = now + HandSealCooldownMs;
                    // Player/crew initialization can predate an operation's first WAL record.
                    // Seal both preimages before the durable append, including in Single Crew.
                    return WriteAndPruneCheckpoint(adminBaseline: true) != null &&
                        HandOfferCurrent(offer, CurrentLogicMs());
                }, out var receipt))
                {
                    Reply(HandTransferWire.Outcome.Refused);
                    return true;
                }
                NotifyWalletChangedExternal(payer.PlayerId);
                NotifyWalletChangedExternal(offer.Payee.PlayerId);
                if (CanHandTransfer(offer.Payee))
                    SendHand(offer.Payee, new MoneyTransferMsg
                    {
                        FromNetId = payer.NetId, ToNetId = offer.Payee.NetId, Currency = msg.Currency, Amount = msg.Amount,
                    }); // presentation only; Dedicated wallets apply snapshots
                Reply(HandTransferWire.Outcome.Committed, receipt.OperationId);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                EmitLog("Hand transfer result unknown. Stop and recover the world: " + ex.Message);
                Reply(HandTransferWire.Outcome.Uncertain);
            }
            finally { offer.Committing = false; }
            return true;

            void WithdrawHandOfferAfterTake()
            {
                // Stop a freshly re-announced display without cancelling the in-progress ticket.
                if (CanHandTransfer(offer.Payee)) SendHand(offer.Payee, offer.OfferMessage(MoneyOfferKind.WithdrawExact, false));
            }
        }
    }
}
