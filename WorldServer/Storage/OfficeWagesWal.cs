using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed class OfficeWagesWal : IWalRecordHandler
    {
        // Reserve a facts marker outside the legacy generic mutation tags.
        private const byte FactsVersionTag = 254;
        private readonly WalTransactionService _transactions;
        internal OfficeWagesWal(WalTransactionService transactions) => _transactions = transactions;
        public WalOpKind OpKind => WalOpKind.EconomyOfficeWages;

        internal void Commit(Guid player, Guid request, OfficeWagesRequest debt, byte[] snapshot, long nowMs)
        {
            var facts = new byte[snapshot.Length + 1];
            facts[0] = FactsVersionTag;
            Buffer.BlockCopy(snapshot, 0, facts, 1, snapshot.Length);
            _transactions.CommitExternalTransaction(OpKind, player, request, nowMs, facts, debt.Encode().Payload,
                operation =>
                {
                    Apply(snapshot);
                    _transactions.AdvanceOpLocked(operation);
                });
        }

        public void ApplyReplay(WalRecord record)
        {
            if (record.PlayerId == Guid.Empty || record.ClientRequestGuid == Guid.Empty || record.Facts == null ||
                record.Facts.Length <= 1 || record.Facts.Length > OfficeStateMsg.MaxBytes + 1 ||
                record.Facts[0] != FactsVersionTag ||
                !OfficeWagesRequest.TryRead(new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.EconomyOfficePayWages, Payload = record.Receipt
                }, out _))
                throw new System.IO.InvalidDataException("Invalid Economy Overhaul office wage WAL operation.");
            var snapshot = new byte[record.Facts.Length - 1];
            Buffer.BlockCopy(record.Facts, 1, snapshot, 0, snapshot.Length);
            Apply(snapshot);
            _transactions.Receipts.Add(new OperationReceiptRecord
            {
                OperationId = record.OperationId, PlayerId = record.PlayerId, ClientRequestGuid = record.ClientRequestGuid,
                OpKind = record.OpKind, Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = _transactions.Database.DomainRevision + 1, UtcMs = record.UtcMs, ResultPayload = record.Receipt,
            });
        }

        private void Apply(byte[] snapshot) =>
            _transactions.Database.Sidecars[ServerModCompatCoordinator.SidecarOfficeState] =
                ServerModCompatCoordinator.EncodeOfficeSidecar(snapshot);
    }
}