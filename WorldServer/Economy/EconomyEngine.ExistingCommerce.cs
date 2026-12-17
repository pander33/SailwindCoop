using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // Adapts an already-validated existing operation to the one WAL writer.
        // Facts and receipt keep their operation-specific legacy encodings. The
        // caller keeps the transaction lock through preparation and application.
        private readonly struct PreparedExistingCommerce
        {
            internal readonly WalOpKind Kind;
            internal readonly Guid Actor, Request;
            internal readonly byte[] Facts, Receipt;
            internal readonly Action<ulong> ApplyCommitted;

            internal PreparedExistingCommerce(WalOpKind kind, Guid actor, Guid request,
                byte[] facts, byte[] receipt, Action<ulong> applyCommitted)
            {
                Kind = kind; Actor = actor; Request = request;
                Facts = facts; Receipt = receipt; ApplyCommitted = applyCommitted;
            }
        }

        private OperationReceiptMsg CommitExistingCommerce(in PreparedExistingCommerce prepared, long now)
            => CommitAndReceipt(prepared.Kind, prepared.Actor, prepared.Request, now,
                prepared.Facts, prepared.Receipt, prepared.ApplyCommitted);
    }
}
