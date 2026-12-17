using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // One operation owns both account effects plus the immutable receipt. Replay
    // uses stable account IDs, never the wallet that happens to be active today.
    internal sealed class HandTransferWal : IWalRecordHandler
    {
        private readonly WalTransactionService _tx;
        internal HandTransferWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.HandTransferV1;

        internal sealed class Facts
        {
            private const int Bytes = 1 + 8 + 4 * 16 + 4 + 1 + 4 * 3;
            internal ulong Epoch;
            internal Guid Nonce, Recipient, PayerTreasury, RecipientTreasury;
            internal uint RecipientNetId; // echoed only to check a repeated confirm, never used for replay
            internal byte Currency;
            internal int Amount, PayerBefore, RecipientBefore;

            private bool Valid => Epoch != 0 && Nonce != Guid.Empty && Recipient != Guid.Empty && RecipientNetId != 0 &&
                Currency < 4 && Amount > 0 && PayerBefore >= Amount && RecipientBefore <= int.MaxValue - Amount &&
                (PayerTreasury == Guid.Empty || PayerTreasury != RecipientTreasury);

            internal bool Matches(HandTransferWire.Control msg) => msg.Epoch == Epoch && msg.Nonce == Nonce &&
                msg.Other == RecipientNetId && msg.Currency == Currency && msg.Amount == Amount;

            internal byte[] Encode()
            {
                if (!Valid) throw new InvalidDataException("Invalid hand transfer facts.");
                return WalFactsCodec.EncodeFacts(w =>
                {
                    w.Write((byte)1); w.Write(Epoch);
                    w.Write(Nonce.ToByteArray()); w.Write(Recipient.ToByteArray());
                    w.Write(PayerTreasury.ToByteArray()); w.Write(RecipientTreasury.ToByteArray());
                    w.Write(RecipientNetId); w.Write(Currency); w.Write(Amount);
                    w.Write(PayerBefore); w.Write(RecipientBefore);
                });
            }

            internal static Facts Decode(byte[] payload)
            {
                if (payload == null || payload.Length != Bytes || payload[0] != 1) return null;
                using var r = new BinaryReader(new MemoryStream(payload, false));
                r.ReadByte();
                var f = new Facts
                {
                    Epoch = r.ReadUInt64(), Nonce = new Guid(r.ReadBytes(16)), Recipient = new Guid(r.ReadBytes(16)),
                    PayerTreasury = new Guid(r.ReadBytes(16)), RecipientTreasury = new Guid(r.ReadBytes(16)),
                    RecipientNetId = r.ReadUInt32(), Currency = r.ReadByte(), Amount = r.ReadInt32(),
                    PayerBefore = r.ReadInt32(), RecipientBefore = r.ReadInt32(),
                };
                return f.Valid ? f : null;
            }

            internal void Apply(int[] payer, int[] recipient)
            {
                payer[Currency] = PayerBefore - Amount;
                recipient[Currency] = RecipientBefore + Amount;
            }

            internal bool TryPlan(WorldDatabase db, Guid payer, out int[] debit, out int[] credit)
            {
                debit = credit = null;
                if (!Valid || db.WorldEpoch != Epoch || payer == Guid.Empty || payer == Recipient) return false;
                debit = ExplicitAccount(db, payer, PayerTreasury);
                credit = ExplicitAccount(db, Recipient, RecipientTreasury);
                return debit?.Length == 4 && credit?.Length == 4 && !ReferenceEquals(debit, credit) &&
                    debit[Currency] == PayerBefore && credit[Currency] == RecipientBefore;
            }

            private static int[] ExplicitAccount(WorldDatabase db, Guid actor, Guid treasury)
            {
                if (!db.Players.TryGetValue(actor, out var player) || player == null) return null;
                if (treasury == Guid.Empty) return player.Currencies;
                return player.CrewId == treasury && db.Crews.TryGetValue(treasury, out var crew) &&
                    crew.MemberPlayerIds.Contains(actor) ? crew.Treasury : null;
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            var db = _tx.Database;
            var f = Facts.Decode(record.Facts);
            if (!db.RequiresHandTransfers || record.UtcMs <= 0 || record.ClientRequestGuid == Guid.Empty ||
                f == null || record.Receipt == null || !record.Receipt.SequenceEqual(record.Facts) ||
                !f.TryPlan(db, record.PlayerId, out var debit, out var credit))
                throw new InvalidDataException("Invalid or incompatible required hand transfer transaction.");
            f.Apply(debit, credit);
        }
    }

    public sealed partial class EconomyEngine
    {
        internal bool TryHandWallet(Guid actor, out int[] balance, out Guid treasury)
        {
            balance = null;
            treasury = Guid.Empty;
            if (!_db.Players.TryGetValue(actor, out var player) || !player.IsOnline) return false;
            balance = ResolveActiveWallet(player, out var shared);
            treasury = shared?.CrewId ?? Guid.Empty;
            return balance?.Length == 4 && (shared == null ||
                treasury != Guid.Empty && shared.MemberPlayerIds.Contains(actor));
        }

        internal bool TryCommitHandTransfer(Guid payer, Guid request, HandTransferWal.Facts terms, long utcMs,
            Func<bool> sealAndRevalidate, out OperationReceiptMsg receipt)
        {
            receipt = null;
            lock (_txLock)
            {
                if (!_db.RequiresHandTransfers || WalTx.IsReadOnly || request == Guid.Empty || utcMs <= 0 ||
                    WalTx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.HandTransfersV1) != true ||
                    _receipts.TryGet(payer, request, utcMs, out _) || !terms.TryPlan(_db, payer, out var debit, out var credit))
                    return false;
                if (PluginHooks != null && PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                {
                    // Preserve existing plugin policy classification for a transfer.
                    OpKind = WalOpKind.WalletTransfer, PlayerId = payer, ActorNetId = _db.Players[payer].CurrentNetId,
                    TotalCostOrDelta = terms.Amount, CurrencyIndex = terms.Currency,
                }).IsDenied) return false;

                if (!SameApprovedAccounts() || sealAndRevalidate?.Invoke() != true ||
                    _receipts.TryGet(payer, request, utcMs, out _) || !SameApprovedAccounts()) return false;
                byte[] facts = terms.Encode();
                receipt = WalTx.CommitAndReceiptLocked(WalOpKind.HandTransferV1, payer, request, utcMs, facts, facts,
                    _ => terms.Apply(debit, credit));
                NotifyCommittedEconomyOp(receipt, WalOpKind.WalletTransfer, payer, -1, terms.Amount, terms.Currency, 0, 0, utcMs);
                return true;

                bool SameApprovedAccounts() =>
                    TryHandWallet(payer, out var send, out var payerTreasury) &&
                    TryHandWallet(terms.Recipient, out var receive, out var recipientTreasury) &&
                    payerTreasury == terms.PayerTreasury && recipientTreasury == terms.RecipientTreasury &&
                    ReferenceEquals(debit, send) && ReferenceEquals(credit, receive) &&
                    debit[terms.Currency] == terms.PayerBefore && credit[terms.Currency] == terms.RecipientBefore;
            }
        }
    }
}
