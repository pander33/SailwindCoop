using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void HandleVanillaExchange(WorldClientSession session, WorldAdminEnvelopeMsg msg)
        {
            if (session.Stage != PeerJoinStage.Playing || !session.SupportsVanillaExchange) return;
            var trade = VanillaExchange.Decode(msg.Payload);
            if (trade == null) return;
            var status = ExchangeResult.Unavailable;
            if ((session.ModFeatures & (ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets)) == 0 &&
                !HasCanonicalCargoCredit && !WalTx.IsReadOnly)
            {
                EconomyStateMsg fx = null;
                try
                {
                    status = Economy.Exchange(session.PlayerId, trade, ModCompat, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out fx);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A failed WAL flush is not proof of a failed transaction. Never invite an automatic resubmit.
                    EmitLog("Currency exchange storage failure. Stop and recover the world: " + ex.Message);
                    status = ExchangeResult.Uncertain;
                }
                if (status == ExchangeResult.Stale && ModCompat.ExchangeRefresh() is EconomyStateMsg rates)
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, rates);
                if (status == ExchangeResult.Applied)
                {
                    foreach (var target in _sessionsByNetId.Values.ToArray())
                        if (target.Stage == PeerJoinStage.Playing)
                            _transport.SendToPeer(target.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, fx);
                    BroadcastWalletStateToCrew(session.PlayerId);
                }
            }
            if (status != ExchangeResult.Applied) SendPersonalWalletSnapshot(session);
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, trade.Reply(status));
        }
    }

    public sealed partial class EconomyEngine
    {
        private sealed class ExistingVanillaExchange
        {
            internal readonly PreparedExistingCommerce Commit;
            internal readonly EconomyStateMsg Projection;
            internal readonly int Cost;
            internal readonly byte SellCurrency;

            internal ExistingVanillaExchange(PreparedExistingCommerce commit, EconomyStateMsg projection, int cost, byte sellCurrency)
            {
                Commit = commit; Projection = projection; Cost = cost; SellCurrency = sellCurrency;
            }
        }

        internal ExchangeResult Exchange(Guid id, VanillaExchange trade, ServerModCompatCoordinator markets,
            long now, out EconomyStateMsg fx)
        {
            fx = null;
            lock (_txLock)
            {
                var prepared = PrepareExistingVanillaExchange(id, trade, markets, now, out var rejection);
                if (prepared == null) return rejection;

                var receipt = CommitExistingCommerce(prepared.Commit, now);
                fx = prepared.Projection;
                NotifyCommittedEconomyOp(receipt, WalOpKind.VanillaExchange, id, -1, -prepared.Cost, prepared.SellCurrency, 0, 0, now);
                return ExchangeResult.Applied;
            }
        }

        private static ExchangeResult ClassifyExistingExchangeReceipt(OperationReceiptRecord receipt, byte[] intent) =>
            receipt.OpKind == (ushort)WalOpKind.VanillaExchange && receipt.ResultPayload != null &&
            intent.SequenceEqual(receipt.ResultPayload) ? ExchangeResult.Duplicate : ExchangeResult.Unavailable;

        private ExistingVanillaExchange PrepareExistingVanillaExchange(Guid id, VanillaExchange trade,
            ServerModCompatCoordinator markets, long now, out ExchangeResult rejection)
        {
            rejection = ExchangeResult.Unavailable;
            if (!trade.Valid || !_db.Players.TryGetValue(id, out var player)) return null;
            var intent = trade.Encode().Payload;
            if (_receipts.TryGet(id, trade.Id, now, out var prior))
            {
                rejection = ClassifyExistingExchangeReceipt(prior, intent);
                return null;
            }

            // Both plugin decisions precede final validation because hooks may re-enter.
            if (PluginHooks != null)
            {
                for (int i = 0; i < 2; i++)
                {
                    var verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        PlayerId = id, ActorNetId = player.CurrentNetId, OpKind = WalOpKind.VanillaExchange,
                        CurrencyIndex = i == 0 ? trade.Sell : trade.Buy,
                        TotalCostOrDelta = i == 0 ? -trade.Cost : trade.Amount
                    });
                    if (verdict.IsDenied) return null;
                }
                if (_receipts.TryGet(id, trade.Id, now, out prior))
                {
                    rejection = ClassifyExistingExchangeReceipt(prior, intent);
                    return null;
                }
            }

            var wallet = ResolveActiveWallet(player, out var shared);
            if ((shared?.CrewId ?? Guid.Empty) != trade.Treasury ||
                shared != null && !shared.MemberPlayerIds.Contains(id) || wallet?.Length != 4)
                return null;
            if (wallet[trade.Sell] < trade.Cost)
            {
                rejection = ExchangeResult.Insufficient;
                return null;
            }
            if (wallet[trade.Buy] > int.MaxValue - trade.Amount) return null;
            if (!markets.StageExchange(trade, out var projection, out var snapshot))
            {
                rejection = ExchangeResult.Stale;
                return null;
            }

            var facts = new ExchangeWal.Facts(_db.WorldEpoch, trade, wallet[trade.Sell], wallet[trade.Buy], snapshot);
            var commit = new PreparedExistingCommerce(WalOpKind.VanillaExchange, id, trade.Id, facts.Encode(), intent, op =>
            {
                facts.Apply(_db, wallet);
                markets.PublishExchange(projection);
                AdvanceOp(op);
            });
            return new ExistingVanillaExchange(commit, projection, trade.Cost, trade.Sell);
        }
    }

    internal sealed class ExchangeWal : IWalRecordHandler
    {
        // Older binaries dispatch fallback replay by the leading facts byte, not by
        // OpKind. Keep this distinct from every legacy tag (including WalletTransfer=1).
        internal const byte FactsTag = 252;
        private readonly WorldDatabase _db;
        public WalOpKind OpKind => WalOpKind.VanillaExchange;
        internal ExchangeWal(WorldDatabase db) => _db = db;

        // The persisted layout is unchanged: original balance preimages and the
        // market snapshot in Facts, exact accepted trade terms in the receipt.
        internal sealed class Facts
        {
            private readonly ulong _epoch;
            private readonly byte _sell, _buy;
            private readonly int _sellBefore, _buyBefore, _sellAfter, _buyAfter;
            private readonly byte[] _marketSnapshot;

            internal Facts(ulong epoch, VanillaExchange trade, int sellBefore, int buyBefore, byte[] ownedMarketSnapshot)
            {
                _epoch = epoch;
                _sell = trade.Sell; _buy = trade.Buy;
                _sellBefore = sellBefore; _buyBefore = buyBefore;
                _sellAfter = sellBefore - trade.Cost; _buyAfter = buyBefore + trade.Amount;
                // Both the planner and replay give us a fresh buffer. Transfer it
                // to the world only after the operation is durable.
                _marketSnapshot = ownedMarketSnapshot;
            }

            internal byte[] Encode() => WalFactsCodec.EncodeFacts(w =>
            {
                w.Write(FactsTag); w.Write(_epoch);
                w.Write(_sellBefore); w.Write(_buyBefore);
                w.Write(_marketSnapshot);
            });

            internal void Apply(WorldDatabase db, int[] wallet)
            {
                wallet[_sell] = _sellAfter;
                wallet[_buy] = _buyAfter;
                db.Sidecars[ServerModCompatCoordinator.SidecarMarket] = _marketSnapshot;
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            var trade = VanillaExchange.Decode(record.Receipt);
            if (trade == null || !trade.Valid || trade.Id != record.ClientRequestGuid ||
                !_db.Players.TryGetValue(record.PlayerId, out var player) ||
                record.Facts == null || record.Facts.Length <= 17)
                throw new InvalidDataException("Invalid exchange transaction.");
            // Resolve the committed treasury by ID, never by today's crew mode.
            var wallet = trade.Treasury == Guid.Empty ? player.Currencies :
                _db.Crews.TryGetValue(trade.Treasury, out var crew) ? crew.Treasury : null;
            using var reader = new BinaryReader(new MemoryStream(record.Facts, writable: false));
            byte tag = reader.ReadByte();
            ulong epoch = reader.ReadUInt64();
            int sellBefore = reader.ReadInt32(), buyBefore = reader.ReadInt32();
            if (tag != FactsTag || epoch != _db.WorldEpoch || wallet?.Length != 4 ||
                wallet[trade.Sell] != sellBefore || wallet[trade.Buy] != buyBefore ||
                sellBefore < trade.Cost || buyBefore > int.MaxValue - trade.Amount)
                throw new InvalidDataException("Exchange wallet replay mismatch.");
            var snapshot = reader.ReadBytes(record.Facts.Length - 17);
            if (!ServerModCompatCoordinator.ValidExchangeSnapshot(snapshot, trade.Revision + 1))
                throw new InvalidDataException("Invalid exchange market.");
            new Facts(epoch, trade, sellBefore, buyBefore, snapshot).Apply(_db, wallet);
        }
    }
}
