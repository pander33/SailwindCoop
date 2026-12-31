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
            internal bool Busy;
            internal uint Bubble;
            internal HashSet<Guid> EligiblePlayers;
            internal long Until;
            internal bool Sale;
            internal GuestSale Guest;
        }

        private readonly List<TradeItem> _tradeItems = new List<TradeItem>();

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

        private GuestSale TakeGuestSale(ItemRecord row, ActiveBubble bubble)
        {
            if (!_guestSales.TryGetValue(row.ItemId, out var sale)) return null;
            _guestSales.Remove(row.ItemId);
            return ReferenceEquals(sale.Row, row) && row.LifecycleRevision == sale.Lifecycle &&
                bubble.BubbleId == sale.Bubble && bubble.BubbleEpoch == sale.Epoch && bubble.LeaderNetId == sale.Leader
                ? sale : null;
        }

        // Ordinary evidence remains valid for 30 seconds. Only the exact sale
        // already recorded for this live seller and order survives that window.
        // No persistence or new client eligibility is derived from this context.
        private bool KeepGuestEvidence(TradeItem t) =>
            t.Guest != null && IsCurrentTradeSession(t.Guest.Seller) &&
            Database.Items.TryGetValue(t.Row.ItemId, out var row) && ReferenceEquals(row,t.Row) &&
            row.BeforeSale != null && row.Placement == ItemPlacementKind.Tombstone &&
            row.LifecycleRevision == t.Observed.LifecycleRevision;

        private bool SaleEvidenceValid(TradeItem t, WorldClientSession session, WalletDeltaMsg payment, long now) =>
            t.Until >= now || (KeepGuestEvidence(t) && ReferenceEquals(t.Guest.Seller,session) &&
                t.Guest.Batch == payment.TradeId);

        internal void RetireGuestSaleEvidence(WorldClientSession session, Guid trade)
        {
            _tradeItems.RemoveAll(t=>t.Guest!=null && ReferenceEquals(t.Guest.Seller,session) && t.Guest.Batch==trade);
        }

        private void RetireGuestSale(ActiveBubble bubble, Guid batch)
        {
            List<uint> done = null;
            foreach (var pair in _guestSales)
                if (pair.Value.Batch == batch && pair.Value.Bubble == bubble.BubbleId &&
                    pair.Value.Epoch == bubble.BubbleEpoch && pair.Value.Leader == bubble.LeaderNetId)
                    (done ?? (done = new List<uint>())).Add(pair.Key);
            if (done != null) foreach (uint id in done) _guestSales.Remove(id);
        }
        // A rejection has no WAL mutation. Keep recent terminal outcomes across
        // reconnects so another sequence number cannot retry a rejected payment.
        private readonly Queue<KeyValuePair<Guid, Guid>> _rejectedTrades = new Queue<KeyValuePair<Guid, Guid>>();

        internal void RememberRejectedTrade(Guid player, Guid trade)
        {
            var key = new KeyValuePair<Guid, Guid>(player, trade);
            if (_rejectedTrades.Contains(key)) return;
            if (_rejectedTrades.Count >= 2048) _rejectedTrades.Dequeue();
            _rejectedTrades.Enqueue(key);
        }

        private void RetireUnpaidPurchaseRow(ItemRecord row)
        {
            if (row == null || !row.UnpaidPurchase) return;
            uint id = row.ItemId;
            row.UnpaidPurchase = false;
            row.BeforeSale = null;
            if (row.Placement != ItemPlacementKind.Tombstone)
            {
                var recipients = new List<WorldClientSession>();
                foreach (var session in _sessionsById.Values)
                    if (session.Stage == PeerJoinStage.Playing &&
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var b) &&
                        IsItemInBubbleScope(row, b))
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
                row.TombstoneReason = "TradeRejected";
                row.LifecycleRevision++;
                var despawn = new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)id) };
                for (int i = 0; i < recipients.Count; i++)
                    SendItemMessageToPeer(recipients[i], despawn, null);
            }
            _tradeItems.RemoveAll(t => t.Row == row);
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
                if (row.OwnerPlayerId != Guid.Empty && row.OwnerPlayerId != session.PlayerId) continue;
                var evidence = _tradeItems.Find(t => t.Row == row && !t.Sale);
                if (evidence == null || evidence.Busy || !IsPlayerEligibleForTradeItem(session, evidence, row)) continue;
                RetireUnpaidPurchaseRow(row);
            }
        }

        private void ObserveTradeItem(ActiveBubble bubble, uint id, bool sale, long wallNowMs, GuestSale guest = null)
        {
            SweepExpiredUnpaidPurchases(wallNowMs);
            _tradeItems.RemoveAll(t => (t.Until < wallNowMs && !KeepGuestEvidence(t)) || (t.Row.ItemId == id && t.Sale == sale));
            // Keep the ordinary evidence budget independent of the bounded
            // pending guest sale context (at most another 2048 rows).
            if (_tradeItems.Count >= 2048)
            {
                int ordinary = 0, oldest = -1;
                for (int i = 0; i < _tradeItems.Count; i++)
                    if (!KeepGuestEvidence(_tradeItems[i]))
                    {
                        if (oldest < 0) oldest = i;
                        ordinary++;
                    }
                if (ordinary >= 2048 && oldest >= 0) _tradeItems.RemoveAt(oldest);
            }
            var eligible = new HashSet<Guid>();
            if (bubble != null)
            {
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                    if (_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out var member) &&
                        member.PlayerId != Guid.Empty)
                        eligible.Add(member.PlayerId);
            }
            _tradeItems.Add(new TradeItem
            {
                Row = Database.Items[id], Observed = Database.Items[id].Clone(),
                Bubble = bubble != null ? bubble.BubbleId : 0u, EligiblePlayers = eligible,
                Sale = sale, Until = wallNowMs + 30000, Guest = guest
            });
        }

        private void SweepExpiredUnpaidPurchases(long now)
        {
            List<ItemRecord> expired = null;
            for (int i = 0; i < _tradeItems.Count; i++)
            {
                var t = _tradeItems[i];
                if (!t.Sale && !t.Busy && t.Until < now && t.Row != null && t.Row.UnpaidPurchase)
                    (expired ?? (expired = new List<ItemRecord>())).Add(t.Row);
            }
            if (expired != null)
                for (int i = 0; i < expired.Count; i++) RetireUnpaidPurchaseRow(expired[i]);
        }

        private bool IsPlayerEligibleForTradeItem(WorldClientSession session, TradeItem evidence, ItemRecord row)
        {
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
                var evidence = _tradeItems.Find(t => t.Row.ItemId == id && t.Sale == payment.Sale && SaleEvidenceValid(t, session, payment, now));
                if (evidence == null) return false;
                if (_tradeItems.Exists(t => t.Row.ItemId == id && t.Busy)) return false;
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
            foreach (var item in selected) item.Busy = true;
            try { applied = Economy.CommitItemTrade(session.PlayerId, payment, rows, facts, now,
                () => IsCurrentTradeSession(session)); }
            finally { foreach (var item in selected) item.Busy = false; }
            if (applied)
            {
                foreach (var row in rows)
                    _tradeItems.RemoveAll(t => t.Row == row && (payment.Sale || !t.Sale));
                if (payment.Sale) NoteItemsSold(rows, session);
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
            SweepExpiredUnpaidPurchases(utc);
            SweepGuestSales();
            // The original marker lives only as long as its exact seller session
            // and tombstone. Other existing evidence keeps its old expiry rules.
            _tradeItems.RemoveAll(t=>t.Guest!=null && !KeepGuestEvidence(t) && t.Until < utc);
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
