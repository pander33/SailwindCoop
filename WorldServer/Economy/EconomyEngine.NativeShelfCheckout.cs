using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private bool TryGetNativeShelfReceipt(Guid actor, NativeShelfCheckoutWire.Intent intent, long now,
            out OperationReceiptMsg result)
        {
            result = null;
            if (!_receipts.TryGet(actor, intent.Id, now, out var cached)) return false;
            if (cached.OpKind != (ushort)WalOpKind.NativeShelfCheckoutV1 ||
                cached.Status != (byte)OperationReceiptStatus.Applied || cached.OperationId == 0 ||
                !NativeShelfCheckoutWire.TryProjection(cached.ResultPayload, out var projection) ||
                projection.Site != intent.Site || projection.ItemId == 0 ||
                (intent.ExpectedRevision != NativeShelfCheckoutWire.StatusRevision &&
                 intent.ExpectedRevision + 1 != projection.Revision))
            {
                result = RejectedReceipt(intent.Id, OperationReceiptStatus.Conflict, "Request ID already belongs to another operation.");
                return true;
            }
            result = new OperationReceiptMsg
            {
                OperationId = cached.OperationId, ClientRequestGuid = intent.Id,
                Status = (byte)OperationReceiptStatus.DuplicateCached, DomainRevision = cached.DomainRevision,
                ResultPayload = (byte[])cached.ResultPayload.Clone(),
            };
            return true;
        }

        internal OperationReceiptMsg NativeShelfCheckout(Guid actor, NativeShelfCheckoutWire.Intent intent,
            NativeShelfOffer offer, long now, Func<bool> scopeAllows, out ItemRecord committed,
            bool originalQuoteKnown = false, bool quoteStillActive = true)
        {
            committed = null;
            lock (_txLock)
            {
                var disabled = "Native shelf checkout unavailable.";
                bool status = intent.ExpectedRevision == NativeShelfCheckoutWire.StatusRevision;
                bool quote = intent.ExpectedRevision == NativeShelfCheckoutWire.QuoteRevision;
                if (!NativeShelfCheckoutWal.IsEnabled(_db) || intent.Id == Guid.Empty || actor == Guid.Empty ||
                    !_db.Players.TryGetValue(actor, out var payer))
                    return RejectedReceipt(intent.Id, status ? OperationReceiptStatus.Conflict : OperationReceiptStatus.Rejected, disabled);

                if (!quote && TryGetNativeShelfReceipt(actor, intent, now, out var previous)) return previous;
                var wal = WalTx.Wal;
                bool healthy = !WalTx.IsReadOnly && wal?.CanWriteDurableFeature(DurableWorldFeatures.NativeShelfCheckoutV1) == true &&
                    wal.RecoveryFailure == WalRecoveryFailure.None && wal.LastOperationId == _db.LastOperationId;
                if (status)
                {
                    // Requests are handled in reliable Market order. An old peer
                    // for this identity is evicted at authentication; a commit can
                    // only use the current session's matching unexpired quote.
                    // Without that quote and with no WAL recovery outstanding, the
                    // attempt cannot subsequently commit here. Cache absence alone
                    // does not establish whether it already paid.
                    if (healthy && !quoteStillActive && VanillaShelfSites.IsNativeCheckoutSite(intent.Site))
                        return NativeShelfCheckoutWire.ArchivedStatus(intent);
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Conflict, "Purchase status is still unavailable.");
                }
                if (!healthy)
                    return RejectedReceipt(intent.Id, quote ? OperationReceiptStatus.Rejected : OperationReceiptStatus.Conflict, disabled);
                // Without the original quote or an existing receipt this may
                // be a retry from an earlier connection after receipt expiry.
                // Only a known original uncommitted quote permits a terminal denial.
                if (!quote && !originalQuoteKnown)
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Conflict, "Original quote or receipt unavailable. Purchase status unknown.");
                if (offer == null || offer.Site != intent.Site || !offer.IsValid || scopeAllows?.Invoke() != true ||
                    WalTx.IsReadOnly || WalTx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.NativeShelfCheckoutV1) != true)
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, disabled);

                var stock = NativeShelfCheckoutWal.ReadStock(_db, intent.Site);
                if (quote)
                {
                    var quoteWallet = ResolveActiveWallet(payer, out var quoteTreasury);
                    if (quoteWallet?.Length != 4 || quoteWallet[offer.Currency] < 0 ||
                        (quoteTreasury != null && !quoteTreasury.MemberPlayerIds.Contains(actor)))
                        return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, disabled);
                    return new OperationReceiptMsg
                    {
                        ClientRequestGuid = intent.Id, Status = (byte)OperationReceiptStatus.Applied,
                        DomainRevision = _db.DomainRevision,
                        ResultPayload = NativeShelfCheckoutWire.EncodeProjection(new NativeShelfCheckoutWire.Projection(intent.Site,
                            0, offer.Prefab, offer.Currency, offer.Debit, quoteWallet[offer.Currency], stock.Revision, stock.ReadyUtcMs)),
                    };
                }

                bool Available(NativeShelfCheckoutWal.ShelfCut state) =>
                    state.Revision == intent.ExpectedRevision && state.Revision < NativeShelfCheckoutWal.MaximumRevision &&
                    now > 0 && now <= long.MaxValue - NativeShelfCheckoutWal.CooldownMs && state.ReadyUtcMs <= now;
                if (!Available(stock))
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, "Shelf stock changed or is still replenishing.");

                if (PluginHooks != null)
                {
                    var verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.NativeShelfCheckoutV1,
                        PlayerId = actor, ActorNetId = payer.CurrentNetId,
                        PortId = offer.Port, TotalCostOrDelta = -offer.Debit,
                        CurrencyIndex = offer.Currency, TargetItemId = PeekNextItemId(),
                    });
                    if (TryGetNativeShelfReceipt(actor, intent, now, out previous)) return previous;
                    if (verdict.IsDenied)
                        return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, disabled);
                    stock = NativeShelfCheckoutWal.ReadStock(_db, intent.Site);
                    if (!Available(stock) || scopeAllows?.Invoke() != true || WalTx.IsReadOnly ||
                        !_db.Players.TryGetValue(actor, out payer))
                        return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, "Shelf or buyer state changed.");
                }

                var wallet = ResolveActiveWallet(payer, out var treasury);
                if (wallet?.Length != 4 || (treasury != null && !treasury.MemberPlayerIds.Contains(actor)))
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, disabled);
                if (wallet[offer.Currency] < offer.Debit)
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, "Insufficient funds.");

                var item = new ItemRecord
                {
                    ItemId = PeekNextItemId(), PrefabIndex = offer.Prefab, IsSold = true,
                    // Native Sell reparents the loose item to the world root.
                    // Catalog scene provenance qualifies the offer, not custody.
                    Placement = ItemPlacementKind.WorldShore, LocalPos = offer.Anchor,
                    LocalRot = offer.Rotation, LastConfirmedKind = SupportAnchorKind.Shore,
                    LastConfirmedPos = offer.Anchor, LastConfirmedRot = offer.Rotation,
                    Health = offer.Health, Amount = offer.Amount, LastTickUtcMs = now,
                };
                if (item.ItemId == 0 || item.ItemId > int.MaxValue)
                    return RejectedReceipt(intent.Id, OperationReceiptStatus.Rejected, disabled);
                AssignPurchase(item, actor, false);
                var facts = new NativeShelfCheckoutWal.Facts(_db.WorldEpoch, intent.Site, treasury?.CrewId ?? Guid.Empty,
                    offer.Currency, offer.Debit, wallet[offer.Currency], stock, now + NativeShelfCheckoutWal.CooldownMs, item);
                var exactWallet = NativeShelfCheckoutWal.Validate(_db, actor, now, facts);
                byte[] stockUpdate = facts.EncodeStock();
                var receipt = CommitAndReceipt(WalOpKind.NativeShelfCheckoutV1, actor, intent.Id, now,
                    facts.EncodeFacts(), NativeShelfCheckoutWire.EncodeProjection(facts.Projection), op =>
                    {
                        NativeShelfCheckoutWal.Apply(_db, facts, exactWallet, stockUpdate);
                        AdvanceOp(op);
                    });
                // The caller distinguishes the newly committed transition from
                // a cached receipt and only publishes a spawn for the former.
                committed = item;
                NotifyCommittedEconomyOp(receipt, WalOpKind.NativeShelfCheckoutV1, actor, offer.Port, -offer.Debit,
                    offer.Currency, 1, 0, now);
                return receipt;
            }
        }
    }
}
