using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // The two reliable channels can cross. A lifecycle event is evidence only for
        // its own ID and direction. Time limits retained evidence, never selects it.
        private sealed class TradeItem
        {
            internal ItemRecord Row;
            internal ItemRecord Observed;
            internal bool RetireRequested;
            internal uint Bubble;
            internal HashSet<Guid> EligiblePlayers;
            internal long Until;
            internal bool Sale;
            internal GuestSale Guest;
            // Captured at the purchase observation, never from a later mutable owner.
            internal Guid PurchaseBuyer;
            // The parent of a nested sale can move or disappear before settlement.
            internal Guid SaleCartOwner;
        }

        private readonly List<TradeItem> _tradeItems = new List<TradeItem>();
        // A rapid purchase/resale has two observations but one mutable item row.
        // Lock that identity, including its reciprocal observation, across plugin callbacks.
        private readonly HashSet<uint> _busyTradeItems = new HashSet<uint>();
        private bool TradeBusy(TradeItem evidence) => _busyTradeItems.Contains(evidence.Row.ItemId);

        // A negotiated guest sale is forwarded in the legacy format even to a
        // new simulator. Preserve the exact canonical rows here until that
        // simulator's ordinary sale despawn establishes the wallet evidence.
        // This is transient routing context, not a transaction/history.
        private sealed class GuestSale
        {
            internal ItemRecord Row;
            internal uint Lifecycle, Bubble, Epoch, Leader;
            internal Guid Batch;
            internal WorldClientSession Seller;
        }
        private readonly Dictionary<uint, GuestSale> _guestSales = new Dictionary<uint, GuestSale>();

        private void SweepGuestSales()
        {
            if (_guestSales.Count == 0) return;
            List<uint> stale = null;
            foreach (var pair in _guestSales)
            {
                var sale = pair.Value;
                // An unanswered order must not reserve a live crate across the
                // seller's disconnect/rejoin. Completed despawns have already
                // moved into _tradeItems and keep their separate recovery rules.
                if (!IsCurrentTradeSession(sale.Seller) ||
                    !Database.Items.TryGetValue(pair.Key, out var item) || !ReferenceEquals(item, sale.Row) ||
                    item.LifecycleRevision != sale.Lifecycle ||
                    !Clusterer.CurrentBubbles.TryGetValue(sale.Bubble, out var bubble) ||
                    bubble.BubbleEpoch != sale.Epoch || bubble.LeaderNetId != sale.Leader)
                    (stale ?? (stale = new List<uint>())).Add(pair.Key);
            }
            if (stale != null) foreach (uint id in stale) _guestSales.Remove(id);
        }

        private void RejectGuestSale(WorldClientSession source, TradePurchaseMsg batch) =>
            _transport.SendToPeer(source.SessionId, PeerExt.ChannelFor(MsgType.TradeSaleReceipt), LiteNetLib.DeliveryMethod.ReliableOrdered,
                new TradeSaleReceiptMsg { World = batch.World, Sale = batch.Trade, CargoStatus = CargoTradeReceipt.Rejected });

        private bool TryArmGuestSale(WorldClientSession source, ActiveBubble bubble, TradePurchaseMsg batch)
        {
            if (!batch.WalletBackedSale || batch.Trade == Guid.Empty || batch.Sales.Length == 0 ||
                batch.Sales.Length > WalletDeltaMsg.MaxTradeItems || source.NetId == bubble.LeaderNetId ||
                !Array.Exists(source.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>(), m =>
                    m != null && m.ModId == VirtualCrewPayrollWire.Mod &&
                    (m.NegotiatedFlags & VirtualCrewPayrollWire.GuestSaleFlag) != 0)) return false;
            SweepGuestSales();
            var staged = new Dictionary<uint, GuestSale>();
            foreach (var line in batch.Sales)
            {
                if (line.Author != Guid.Empty || line.Instance <= 0 || !Database.Items.TryGetValue((uint)line.Instance, out var row) ||
                    row.PrefabIndex != line.Prefab || row.Placement == ItemPlacementKind.Tombstone ||
                    _guestSales.ContainsKey(row.ItemId) || staged.ContainsKey(row.ItemId) ||
                    !IsItemInBubbleScope(row, bubble)) return false;
                staged.Add(row.ItemId, new GuestSale { Row = row, Lifecycle = row.LifecycleRevision,
                    Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch, Leader = bubble.LeaderNetId,
                    Batch = batch.Trade, Seller = source });
            }
            int retained = 0;
            foreach (var t in _tradeItems) if (KeepGuestEvidence(t)) retained++;
            if (_guestSales.Count + retained + staged.Count > 2048) return false;
            foreach (var pair in staged) _guestSales.Add(pair.Key, pair.Value);
            return true;
        }

        private GuestSale PeekGuestSale(ItemRecord row, ActiveBubble bubble)
        {
            if (!_guestSales.TryGetValue(row.ItemId, out var sale)) return null;
            return ReferenceEquals(sale.Row, row) && row.LifecycleRevision == sale.Lifecycle &&
                bubble.BubbleId == sale.Bubble && bubble.BubbleEpoch == sale.Epoch && bubble.LeaderNetId == sale.Leader
                ? sale : null;
        }

        private GuestSale TakeGuestSale(ItemRecord row, ActiveBubble bubble)
        {
            var sale = PeekGuestSale(row, bubble);
            _guestSales.Remove(row.ItemId);
            return sale;
        }

        // Ordinary evidence remains valid for 30 seconds. Only the exact sale
        // already recorded for this live seller and order survives that window.
        // No persistence or new client eligibility is derived from this context.
        private bool KeepGuestEvidence(TradeItem t) =>
            t.Guest != null && IsCurrentTradeSession(t.Guest.Seller) &&
            Database.Items.TryGetValue(t.Row.ItemId, out var row) && ReferenceEquals(row,t.Row) &&
            row.BeforeSale != null && row.Placement == ItemPlacementKind.Tombstone &&
            row.LifecycleRevision == t.Observed.LifecycleRevision;

        private bool NamesGuestSale(TradeItem t, WorldClientSession session, WalletDeltaMsg payment) =>
            t.Guest == null || (ReferenceEquals(t.Guest.Seller, session) && t.Guest.Batch == payment.TradeId);

        private bool SaleEvidenceValid(TradeItem t, WorldClientSession session, WalletDeltaMsg payment, long now) =>
            t.Guest == null ? t.Until >= now : NamesGuestSale(t, session, payment) && KeepGuestEvidence(t);

        internal void RetireRejectedSale(WorldClientSession session, WalletDeltaMsg payment, long now)
        {
            if (session == null || payment?.TradeItems == null || !payment.Sale) return;
            foreach (var t in _tradeItems.ToArray())
            {
                if (!t.Sale || t.Row.BeforeSale == null ||
                    Array.IndexOf(payment.TradeItems, t.Row.ItemId) < 0 ||
                    !SaleEvidenceValid(t, session, payment, now) ||
                    !IsPlayerEligibleForTradeItem(session, t, t.Row)) continue;
                RetireTradeEvidence(t);
            }
        }

        private void RetireGuestSale(ActiveBubble bubble, Guid batch)
        {
            List<uint> done = null;
            foreach (var pair in _guestSales)
                if (pair.Value.Batch == batch && pair.Value.Bubble == bubble.BubbleId &&
                    pair.Value.Epoch == bubble.BubbleEpoch && pair.Value.Leader == bubble.LeaderNetId)
                    (done ?? (done = new List<uint>())).Add(pair.Key);
            if (done != null) foreach (uint id in done) _guestSales.Remove(id);
            foreach (var trade in _tradeItems.ToArray())
                if (trade.Sale && trade.Guest != null && trade.Guest.Batch == batch &&
                    trade.Guest.Bubble == bubble.BubbleId && trade.Guest.Epoch == bubble.BubbleEpoch &&
                    trade.Guest.Leader == bubble.LeaderNetId)
                    RetireTradeEvidence(trade);
        }
        // A rejection has no WAL mutation. Keep recent terminal outcomes across
        // reconnects so another sequence number cannot retry a rejected payment.
        private readonly Queue<KeyValuePair<Guid, Guid>> _rejectedTrades = new Queue<KeyValuePair<Guid, Guid>>();

        internal bool RememberRejectedTrade(Guid player, Guid trade)
        {
            var key = new KeyValuePair<Guid, Guid>(player, trade);
            if (_rejectedTrades.Contains(key)) return false;
            if (_rejectedTrades.Count >= 2048) _rejectedTrades.Dequeue();
            _rejectedTrades.Enqueue(key);
            return true;
        }

        // All retirement paths (expiry, pressure and terminal refusal) settle the
        // live provisional row before forgetting its evidence. Ordinary observations
        // without a pending wallet leg are disposable, but a pending one is not.
        private bool IsUnsettledTrade(TradeItem evidence) =>
            evidence?.Row != null && Database.Items.TryGetValue(evidence.Row.ItemId, out var current) &&
            ReferenceEquals(current, evidence.Row) && (evidence.Sale
                ? current.Placement == ItemPlacementKind.Tombstone && current.BeforeSale != null &&
                    ReferenceEquals(current.BeforeSale, evidence.Observed.BeforeSale)
                : current.UnpaidPurchase);

        private void RetireTradeEvidence(TradeItem evidence)
        {
            if (evidence == null) return;
            if (TradeBusy(evidence))
            {
                // A terminal refusal can arrive reentrantly while the other leg
                // owns the row. Honor it only after that commit/rejection settles.
                evidence.RetireRequested = true;
                return;
            }
            _tradeItems.Remove(evidence);
            if (!IsUnsettledTrade(evidence)) return;
            if (evidence.Sale) RestoreUnpaidSale(evidence);
            else RetireUnpaidPurchaseRow(evidence.Row);
        }

        private void RestoreUnpaidSale(TradeItem evidence)
        {
            // BeforeSale is a server-owned preimage, not the actor's current position.
            // A successful payment clears it. A later replacement cannot name it.
            var removed = evidence.Row;
            var restored = removed.BeforeSale.Clone();
            if (!Database.AllowsPrefab(restored.PrefabIndex)) return;
            restored.BeforeSale = null;
            restored.SaleReturnCart = default;
            // A rapid resale can be refused after its original purchase was paid;
            // the live buy flag, not the old preimage's flag, records that commit.
            restored.UnpaidPurchase = removed.UnpaidPurchase;
            uint revision = Math.Max(removed.ItemRevision, restored.ItemRevision);
            uint lifecycle = Math.Max(removed.LifecycleRevision, restored.LifecycleRevision);
            restored.ItemRevision = revision == uint.MaxValue ? revision : revision + 1;
            restored.LifecycleRevision = lifecycle == uint.MaxValue ? lifecycle : lifecycle + 1;
            restored.LastLoosePose = default;
            restored.TombstoneReason = "";

            // Native hands cannot be reinserted by a server baseline: a player may
            // have picked up something else or left. Use the same safe support
            // recovery as disconnect. Never reattach to a retired parent/vessel.
            bool missingParent = restored.ParentItemId != 0 &&
                (!Database.Items.TryGetValue(restored.ParentItemId, out var parent) || parent == null ||
                    parent.Placement == ItemPlacementKind.Tombstone);
            bool missingVessel = restored.VesselId == Guid.Empty
                ? restored.Placement == ItemPlacementKind.VesselDeck
                : !Database.Vessels.TryGetValue(restored.VesselId, out var vessel) || vessel == null || vessel.IsStored;
            bool recoverSupport = missingParent || missingVessel || !IsReasonablePos(restored.LocalPos) ||
                restored.Placement == ItemPlacementKind.PlayerHand || restored.Placement == ItemPlacementKind.PlayerBelt;
            if (recoverSupport)
            {
                // Do not guess a new position if both the last confirmed support
                // and the holder's live shore support are gone. Keep the preimage
                // for committed snapshot recovery, not an eligible sale receipt.
                if (!TrySelectSaleReturnSupport(restored))
                {
                    removed.TombstoneReason = "TradeReturnPending";
                    EmitLog("Trade return awaiting recovery for item #" + restored.ItemId + "; no confirmed support.");
                    return;
                }
                if (HasNonWorldSceneMetadata(restored.LastConfirmedSceneKey))
                    restored.LastConfirmedSceneKey = "";
                restored.NativeSocket = NativeSocketKind.None;
                restored.NativeWall = default;
                Database.RestoreHandPlacement(restored);
            }
            Database.Items[restored.ItemId] = restored;
            var cart = CargoCarrierOwnership.ResolveCartRoot(Database, restored, out bool validChain);
            if (!validChain || (evidence.SaleCartOwner != Guid.Empty &&
                cart?.CargoCarrierOwnerPlayerId != evidence.SaleCartOwner))
            {
                Database.Items[removed.ItemId] = removed;
                removed.TombstoneReason = "TradeReturnPending";
                EmitLog("Trade return awaiting recovery for item #" + restored.ItemId + "; cart support changed.");
                return;
            }
            if (cart != restored) restored.CargoCarrierOwnerPlayerId = Guid.Empty;
            if (recoverSupport)
                foreach (var player in Database.Players.Values)
                    for (int i = 0; i < player.BeltItemIds.Length; ++i)
                        if (player.BeltItemIds[i] == restored.ItemId) player.BeltItemIds[i] = 0;
            removed.BeforeSale = null;
            // The buyer's original unsettled debit remains valid if a rapid
            // resale was refused. Repoint that observation to the restored row;
            // never preserve a sale observation for the newly live item.
            foreach (var buy in _tradeItems)
                if (!buy.Sale && ReferenceEquals(buy.Row, removed))
                {
                    buy.Row = restored;
                    buy.Observed = restored.Clone();
                }
            _tradeItems.RemoveAll(t => t.Sale && ReferenceEquals(t.Row, removed));

            // A rollback does not imply the bubble saw this private placement.
            // Revoke only confirmed copies, including the leader's neutral replica.
            if (cart != null && cart.CargoCarrierOwnerPlayerId != Guid.Empty)
                EvictPersonalCartCopies(null, cart);

            // Some peers that saw the speculative removal may have since left
            // this scope. The next scoped baseline must explicitly revive them.
            foreach (var peer in _sessionsById.Values)
                if (peer.Stage == PeerJoinStage.Playing && CargoCarrierOwnership.IsVisibleTo(Database, restored, peer.PlayerId) &&
                    (peer.PlayerId == evidence.SaleCartOwner || peer.Routing.BubbleId == evidence.Bubble ||
                     evidence.EligiblePlayers?.Contains(peer.PlayerId) == true ||
                     peer.ScopedJoinItems?.Contains(restored.ItemId) == true))
                    MarkPeerEvictedLiveItem(peer, restored.ItemId);
            Database.Vessels.TryGetValue(cart?.VesselId ?? restored.VesselId, out var support);
            var spawn = BuildDirectItemSpawnMsg(restored, support);
            spawn.Tick = Database.ServerTick;
            PublishScopedPluginItemSpawn(restored, support, spawn);
        }

        private bool TrySelectSaleReturnSupport(ItemRecord item)
        {
            if (IsReasonablePos(item.LastConfirmedPos))
            {
                if (item.LastConfirmedKind == SupportAnchorKind.Shore) return true;
                if (item.LastConfirmedKind == SupportAnchorKind.Vessel &&
                    Database.Vessels.TryGetValue(item.LastConfirmedVesselId, out var ship) && ship != null &&
                    (!ship.IsStored || IsFinite(ship.Rot) && IsReasonablePos(ship.RealPos +
                        WorldPortCatalog.NormalizeOrIdentity(ship.Rot) * item.LastConfirmedPos))) return true;
            }
            if (item.HolderPlayerId == Guid.Empty ||
                !Database.Players.TryGetValue(item.HolderPlayerId, out var holder) || holder == null ||
                holder.SupportKind != SupportAnchorKind.Shore || !IsReasonablePos(holder.SupportPos)) return false;
            item.LastConfirmedKind = SupportAnchorKind.Shore;
            item.LastConfirmedVesselId = Guid.Empty;
            item.LastConfirmedSceneKey = "";
            item.LastConfirmedPos = holder.SupportPos;
            item.LastConfirmedRot = WorldPortCatalog.NormalizeOrIdentity(holder.SupportRot);
            return true;
        }

        private void RetireUnpaidPurchaseRow(ItemRecord row)
        {
            if (row == null || !row.UnpaidPurchase || !Database.Items.TryGetValue(row.ItemId, out var live) ||
                !ReferenceEquals(live, row)) return;
            uint id = row.ItemId;
            row.UnpaidPurchase = false;
            row.BeforeSale = null;
            row.TombstoneReason = "TradeRejected";
            _tradeItems.RemoveAll(t => ReferenceEquals(t.Row, row));
            ModCompat?.RemoveCompatItemDetails(id);
            if (row.Placement != ItemPlacementKind.Tombstone)
            {
                var recipients = new List<WorldClientSession>();
                foreach (var session in _sessionsById.Values)
                    if ((session.Stage == PeerJoinStage.Playing &&
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var b) &&
                        IsItemInBubbleScope(row, b)) ||
                        ((session.Stage == PeerJoinStage.LoadingBootstrap || session.Stage == PeerJoinStage.WaitingCatchUpAck) &&
                         session.ScopedJoinItems?.Contains(id) == true))
                        recipients.Add(session);
                if (row.Placement == ItemPlacementKind.PlayerBelt &&
                    Database.Players.TryGetValue(row.HolderPlayerId, out var holder))
                    for (int s = 0; s < holder.BeltItemIds.Length; s++)
                        if (holder.BeltItemIds[s] == id) holder.BeltItemIds[s] = 0u;
                foreach (var child in Database.Items.Values)
                {
                    if (child == null || child.ParentItemId != id || child.Placement == ItemPlacementKind.Tombstone) continue;
                    child.ParentItemId = 0;
                    child.NativeSocket = NativeSocketKind.None;
                    child.NativeWall = default;
                    if (child.Placement == ItemPlacementKind.Container || child.Placement == ItemPlacementKind.Fixture)
                        Database.RestoreHandPlacement(child);
                }
                ForgetPublicHandSample(row.HolderPlayerId, id);
                row.Placement = ItemPlacementKind.Tombstone;
                if (row.LifecycleRevision != uint.MaxValue) row.LifecycleRevision++;
                var despawn = new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)id) };
                for (int i = 0; i < recipients.Count; i++)
                    SendItemMessageToPeer(recipients[i], despawn, null);
            }
        }

        // Only the eligible buyer's failed debit (or an expired buy evidence sweep)
        // may retire an unpaid purchase. Never let an unrelated peer despawn someone
        // else's in-flight purchase.
        internal void RetireRejectedUnpaidPurchase(WorldClientSession session, WalletDeltaMsg payment, long now)
        {
            if (session == null || payment == null || payment.Sale || payment.TradeItems == null ||
                payment.TradeItems.Length == 0 || !Array.Exists(payment.Delta, n => n < 0)) return;
            foreach (uint id in payment.TradeItems)
            {
                if (!Database.Items.TryGetValue(id, out var row) || row == null || !row.UnpaidPurchase) continue;

                var evidence = _tradeItems.Find(t => t.Row == row && !t.Sale);
                if (evidence == null || !IsPlayerEligibleForTradeItem(session, evidence, row)) continue;
                RetireTradeEvidence(evidence);
            }
        }

        private const int OrdinaryTradeEvidenceLimit = 2048;

        // False means the incoming speculative lifecycle itself was retired and
        // must not be relayed after its corrective server projection.
        private bool ObserveTradeItem(ActiveBubble bubble, uint id, bool sale, long wallNowMs, TradeItem entry = null)
        {
            SweepExpiredTradeEvidence(wallNowMs);
            if (!Database.Items.TryGetValue(id, out var row)) return false;
            if (sale && row.TombstoneReason == "TradeRejected") return true; // its unpaid buy was retired
            _tradeItems.RemoveAll(t => !TradeBusy(t) && t.Row.ItemId == id && t.Sale == sale);
            var eligible = new HashSet<Guid>();
            if (bubble != null)
            {
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                    if (_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out var member) &&
                        member.PlayerId != Guid.Empty)
                        eligible.Add(member.PlayerId);
            }
            entry ??= new TradeItem
            {
                SaleCartOwner = sale ? CargoCarrierOwnership.ResolveCartRoot(Database, row.BeforeSale)?.CargoCarrierOwnerPlayerId
                    ?? Guid.Empty : Guid.Empty
            };
            entry.Row = row;
            entry.Observed = row.Clone();
            entry.Bubble = bubble?.BubbleId ?? 0;
            entry.EligiblePlayers = eligible;
            entry.Sale = sale;
            entry.Until = wallNowMs + 30000;
            entry.PurchaseBuyer = !sale && row.UnpaidPurchase ? row.OwnerPlayerId : Guid.Empty;
            // Keep the separate, exact same-session guest-sale lifetime unchanged.
            if (!KeepGuestEvidence(entry) && _tradeItems.Count >= OrdinaryTradeEvidenceLimit)
            {
                int ordinary = 0;
                TradeItem disposable = null, unsettled = null;
                foreach (var existing in _tradeItems)
                {
                    if (KeepGuestEvidence(existing)) continue;
                    ++ordinary;
                    if (TradeBusy(existing)) continue;
                    if (!IsUnsettledTrade(existing)) disposable ??= existing;
                    else unsettled ??= existing;
                }
                if (ordinary >= OrdinaryTradeEvidenceLimit)
                {
                    var oldest = disposable ?? unsettled;
                    if (oldest == null)
                    {
                        // Only possible on reentrant settlement while every slot
                        // is held. Do not sever their evidence or leak the new row.
                        bool provisional = IsUnsettledTrade(entry);
                        RetireTradeEvidence(entry);
                        return !provisional;
                    }
                    RetireTradeEvidence(oldest);
                    if (row.TombstoneReason == "TradeRejected") return true;
                }
            }
            _tradeItems.Add(entry);
            return true;
        }

        private void SweepExpiredTradeEvidence(long now)
        {
            List<TradeItem> expired = null;
            foreach (var evidence in _tradeItems)
                if (!TradeBusy(evidence) && (evidence.RetireRequested || evidence.Until < now && !KeepGuestEvidence(evidence)))
                    (expired ?? (expired = new List<TradeItem>())).Add(evidence);
            if (expired != null)
                foreach (var evidence in expired)
                    if (_tradeItems.Contains(evidence)) RetireTradeEvidence(evidence);
        }

        private bool IsPlayerEligibleForTradeItem(WorldClientSession session, TradeItem evidence, ItemRecord row)
        {
            // For a marked purchase the canonical personal attribution is the
            // buyer, even in an open-ownership world. A broad bubble match does
            // not authorize spending on that buyer's speculative item.
            if (!evidence.Sale && row.UnpaidPurchase && evidence.PurchaseBuyer != Guid.Empty &&
                evidence.PurchaseBuyer != session.PlayerId) return false;
            // Both the original and the current cart must allow this seller.
            // Open affects economic access only, never private cart custody.
            if (evidence.Sale)
            {
                if (evidence.SaleCartOwner != Guid.Empty && evidence.SaleCartOwner != session.PlayerId) return false;
                if (row.BeforeSale != null)
                {
                    if (!CargoCarrierOwnership.CanWithdraw(Database, row.BeforeSale, session.PlayerId)) return false;
                    if (Economy.OwnershipPolicy != ItemOwnershipPolicy.Open &&
                        (!Database.Players.TryGetValue(session.PlayerId, out var seller) || !Economy.CanUse(seller, row.BeforeSale)))
                        return false;
                }
            }
            if (evidence.Bubble != 0u && evidence.Bubble == session.Routing.BubbleId) return true;
            if (evidence.EligiblePlayers != null && evidence.EligiblePlayers.Contains(session.PlayerId)) return true;
            if (row.OwnerPlayerId == session.PlayerId || row.AccessMode == ItemAccessMode.Public) return true;
            if (row.AccessMode == ItemAccessMode.Crew && row.OwnerCrewId != Guid.Empty &&
                Database.Players.TryGetValue(session.PlayerId, out var actor) && actor.CrewId == row.OwnerCrewId)
                return true;
            return false;
        }

        internal bool TryCompleteTrade(WorldClientSession session, WalletDeltaMsg payment,
            long now, out bool applied, out bool retireUnpaid)
        {
            applied = false;
            retireUnpaid = false;
            if (_rejectedTrades.Contains(new KeyValuePair<Guid, Guid>(session.PlayerId, payment.TradeId))) return true;
            if (Economy.TryGetExternalCachedReceipt(session.PlayerId, payment.TradeId, now, out _, out ushort kind))
            {
                applied = kind == (ushort)WalOpKind.WalletDelta;
                return true;
            }
            if (HasCanonicalCargoCredit && Array.Exists(payment.Delta, n => n > 0)) return true;
            var rows = new ItemRecord[payment.TradeItems.Length];
            var facts = new ItemRecord[rows.Length];
            var selected = new TradeItem[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                uint id = payment.TradeItems[i];
                var evidence = _tradeItems.Find(t => t.Row.ItemId == id && t.Sale == payment.Sale);
                if (evidence == null) return false;
                // A known foreign batch is terminal, not a missing item that
                // might still appear on the other reliable channel.
                if (!NamesGuestSale(evidence, session, payment) || evidence.RetireRequested) return true;
                if (!SaleEvidenceValid(evidence, session, payment, now) || _busyTradeItems.Contains(id)) return false;
                selected[i] = evidence;
                var row = rows[i] = evidence.Row;
                // Different players have independent wallet queues. A resale must
                // leave the spawn evidence available until the buyer's WAL commit.
                if (payment.Sale && row.UnpaidPurchase) return false;
                facts[i] = row;
                if (row.LifecycleRevision != evidence.Observed.LifecycleRevision)
                {
                    // The leader can deliver both lifecycle packets before the buyer's
                    // ordered debit and credit. Journal the spawn for the debit only.
                    if (payment.Sale || row.Placement != ItemPlacementKind.Tombstone ||
                        row.LifecycleRevision != evidence.Observed.LifecycleRevision + 1 ||
                        !_tradeItems.Exists(t => t.Sale && t.Row == row && t.Until >= now &&
                            t.Observed.LifecycleRevision == row.LifecycleRevision)) return true;
                    facts[i] = evidence.Observed;
                }
                if (!IsPlayerEligibleForTradeItem(session, evidence, row))
                    return true;
            }
            foreach (var item in selected) _busyTradeItems.Add(item.Row.ItemId);
            try { applied = Economy.CommitItemTrade(session.PlayerId, payment, rows, facts, now,
                () => IsCurrentTradeSession(session)); }
            finally { foreach (var item in selected) _busyTradeItems.Remove(item.Row.ItemId); }
            if (applied)
            {
                foreach (var row in rows)
                    _tradeItems.RemoveAll(t => t.Row == row && (payment.Sale || !t.Sale));
                if (payment.Sale)
                {
                    foreach (var row in rows) ModCompat?.RemoveCompatItemDetails(row.ItemId);
                    NoteItemsSold(rows, session);
                }
            }
            else if (!payment.Sale)
                retireUnpaid = true;
            return true;
        }

        internal bool IsCurrentTradeSession(WorldClientSession session) =>
            session.Stage == PeerJoinStage.Playing && Sessions.TryGetByNetId(session.NetId, out var current) &&
            ReferenceEquals(current, session);

        private void PumpTradePayments()
        {
            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SweepExpiredTradeEvidence(utc);
            SweepGuestSales();
            List<WorldClientSession> waiting = null;
            foreach (var session in _sessionsById.Values)
                if (session.Stage == PeerJoinStage.Playing && session.PendingWalletDeltas.Count != 0)
                    (waiting ??= new List<WorldClientSession>()).Add(session);
            if (waiting == null) return;
            foreach (var session in waiting)
            {
                if (RequiresStorageRecovery) return;
                EconomyService.DrainWalletDeltas(session, utc);
            }
        }
    }
}
