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
        }

        private readonly List<TradeItem> _tradeItems = new List<TradeItem>();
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

        private void ObserveTradeItem(ActiveBubble bubble, uint id, bool sale, long wallNowMs)
        {
            SweepExpiredUnpaidPurchases(wallNowMs);
            _tradeItems.RemoveAll(t => t.Until < wallNowMs || (t.Row.ItemId == id && t.Sale == sale));
            if (_tradeItems.Count >= 2048) _tradeItems.RemoveAt(0);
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
                Sale = sale, Until = wallNowMs + 30000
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
                var evidence = _tradeItems.Find(t => t.Row.ItemId == id && t.Sale == payment.Sale && t.Until >= now);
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
                foreach (var row in rows)
                    _tradeItems.RemoveAll(t => t.Row == row && (payment.Sale || !t.Sale));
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
