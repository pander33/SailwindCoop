using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed class NativeLampSocketWal : IWalRecordHandler
    {
        private const int FactsLength = sizeof(ulong) + NativeLampSocketChange.EncodedLength;
        private readonly WalTransactionService _tx;
        internal NativeLampSocketWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.NativeLampSocketV1;

        // Only a scope-validated adapter may call this entry point. The
        // earlier native hand/hook states use checkpoint-first durability, so
        // both verified pointers must be able to replay the same predecessor.
        internal bool TryCommit(Guid actor, Guid request, ulong epoch, long utcMs, NativeLampSocketChange change,
            Func<bool> persistExactPredecessor, out OperationReceiptMsg receipt)
        {
            receipt = null;
            lock (_tx.SyncRoot)
            {
                if (!_tx.Database.RequiresNativeLampSockets || _tx.Database.WorldEpoch != epoch ||
                    actor == Guid.Empty || request == Guid.Empty || utcMs <= 0 ||
                    _tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.NativeLampSocketsV1) != true ||
                    !change.IsWellFormed)
                    return false;
                byte[] facts = Encode(epoch, change);
                if (_tx.Receipts.TryGet(actor, request, utcMs, out var prior))
                {
                    if (prior.OpKind != (ushort)OpKind || !BytesEqual(prior.ResultPayload, facts))
                        return false;
                    return _tx.TryGetCachedReceiptLocked(actor, request, utcMs, out receipt);
                }
                if (!NativeLampSocketPlacement.TryPlan(_tx.Database, actor, change, out _) ||
                    persistExactPredecessor?.Invoke() != true ||
                    !NativeLampSocketPlacement.TryPlan(_tx.Database, actor, change, out var next))
                    return false;
                next.LastTickUtcMs = utcMs;
                receipt = _tx.CommitExternalTransaction(OpKind, actor, request, utcMs, facts, facts,
                    _ => _tx.Database.NativeLampSocketOwnership.Apply(_tx.Database, next));
                return true;
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            if (!_tx.Database.RequiresNativeLampSockets || record.PlayerId == Guid.Empty ||
                record.ClientRequestGuid == Guid.Empty || record.UtcMs <= 0 ||
                !TryDecode(record.Facts, out ulong epoch, out var change) ||
                epoch != _tx.Database.WorldEpoch || !BytesEqual(record.Facts, record.Receipt) ||
                !NativeLampSocketPlacement.TryPlan(_tx.Database, record.PlayerId, change, out var next))
                throw new InvalidDataException("Invalid or incompatible required native lamp socket WAL operation.");
            next.LastTickUtcMs = record.UtcMs;
            _tx.Database.NativeLampSocketOwnership.Apply(_tx.Database, next);
        }

        internal static bool TryReadReceipt(byte[] result, ulong epoch, out NativeLampSocketChange change) =>
            TryDecode(result, out ulong world, out change) && epoch == world;

        private static byte[] Encode(ulong epoch, NativeLampSocketChange change)
        {
            byte[] facts = change.Encode();
            using (var stream = new MemoryStream(FactsLength))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(epoch);
                writer.Write(facts);
                return stream.ToArray();
            }
        }

        private static bool TryDecode(byte[] wire, out ulong epoch, out NativeLampSocketChange change)
        {
            epoch = 0;
            change = default;
            if (wire == null || wire.Length != FactsLength) return false;
            using (var stream = new MemoryStream(wire, false))
            using (var reader = new BinaryReader(stream))
            {
                epoch = reader.ReadUInt64();
                return epoch != 0 && NativeLampSocketChange.TryDecode(reader.ReadBytes(NativeLampSocketChange.EncodedLength), out change);
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; ++i)
                if (left[i] != right[i]) return false;
            return true;
        }
    }
}
