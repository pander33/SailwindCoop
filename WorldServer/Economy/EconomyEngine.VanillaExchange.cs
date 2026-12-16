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
        internal ExchangeResult Exchange(Guid id, VanillaExchange trade, ServerModCompatCoordinator markets,
            long now, out EconomyStateMsg fx)
        {
            fx = null;
            lock (_txLock)
            {
                if (!trade.Valid || !_db.Players.TryGetValue(id, out var player)) return ExchangeResult.Unavailable;
                var intent = trade.Encode().Payload;
                if (_receipts.TryGet(id, trade.Id, now, out var prior))
                    return prior.OpKind == (ushort)WalOpKind.VanillaExchange && prior.ResultPayload != null && intent.SequenceEqual(prior.ResultPayload)
                        ? ExchangeResult.Duplicate : ExchangeResult.Unavailable;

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
                        if (verdict.IsDenied) return ExchangeResult.Unavailable;
                    }
                    if (_receipts.TryGet(id, trade.Id, now, out _)) return ExchangeResult.Duplicate;
                }
                var wallet = ResolveActiveWallet(player, out var shared);
                if ((shared?.CrewId ?? Guid.Empty) != trade.Treasury ||
                    shared != null && !shared.MemberPlayerIds.Contains(id) || wallet?.Length != 4)
                    return ExchangeResult.Unavailable;
                if (wallet[trade.Sell] < trade.Cost) return ExchangeResult.Insufficient;
                if (wallet[trade.Buy] > int.MaxValue - trade.Amount) return ExchangeResult.Unavailable;
                if (!markets.StageExchange(trade, out var projection, out var snapshot)) return ExchangeResult.Stale;
                var facts = EncodeFacts(w =>
                {
                    w.Write(ExchangeWal.FactsTag); w.Write(_db.WorldEpoch);
                    w.Write(wallet[trade.Sell]); w.Write(wallet[trade.Buy]);
                    w.Write(snapshot);
                });
                var receipt = CommitAndReceipt(WalOpKind.VanillaExchange, id, trade.Id, now, facts, intent, op =>
                {
                    ExchangeWal.Apply(_db, wallet, trade, snapshot);
                    markets.PublishExchange(projection);
                    AdvanceOp(op);
                });
                fx = projection;
                NotifyCommittedEconomyOp(receipt, WalOpKind.VanillaExchange, id, -1, -trade.Cost, trade.Sell, 0, 0, now);
                return ExchangeResult.Applied;
            }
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

        internal static void Apply(WorldDatabase db, int[] wallet, VanillaExchange trade, byte[] snapshot)
        {
            wallet[trade.Sell] -= trade.Cost;
            wallet[trade.Buy] += trade.Amount;
            db.Sidecars[ServerModCompatCoordinator.SidecarMarket] = snapshot;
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
            if (reader.ReadByte() != FactsTag || reader.ReadUInt64() != _db.WorldEpoch || wallet?.Length != 4 ||
                wallet[trade.Sell] != reader.ReadInt32() || wallet[trade.Buy] != reader.ReadInt32() ||
                wallet[trade.Sell] < trade.Cost || wallet[trade.Buy] > int.MaxValue - trade.Amount)
                throw new InvalidDataException("Exchange wallet replay mismatch.");
            var snapshot = reader.ReadBytes(record.Facts.Length - 17);
            if (!ServerModCompatCoordinator.ValidExchangeSnapshot(snapshot, trade.Revision + 1))
                throw new InvalidDataException("Invalid exchange market.");
            Apply(_db, wallet, trade, snapshot);
        }
    }
}
