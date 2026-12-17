using System;

namespace SailwindCoop.WorldServer
{
    // One explicit allowlist, not a reconstruction of arbitrary WAL effects.
    // JBOT contains the recipient's profile; no crew, market, or world snapshot
    // consumes another player's reputation. Only the authenticated character
    // path records a witness, and only after its single private WAL op applies.
    internal sealed class ScopedPrivateReputationJournal
    {
        internal const int Capacity = 512;

        private struct Witness
        {
            internal ulong Operation;
            internal uint Revision;
            internal Guid Owner;
        }

        // Per run, independent of join count or world lifetime. Unknown writes
        // intentionally have no entry: an exact sequence gap fails closed.
        private readonly Witness[] _recent = new Witness[Capacity];

        internal void Record(ulong operation, uint revision, Guid owner)
        {
            if (operation == 0 || revision == 0 || owner == Guid.Empty) return;
            _recent[(int)(operation % Capacity)] = new Witness
            {
                Operation = operation, Revision = revision, Owner = owner
            };
        }

        internal bool CanAdvance(Guid viewer, ulong coveredOperation, uint coveredRevision,
            ulong headOperation, uint headRevision)
        {
            if (viewer == Guid.Empty || headOperation < coveredOperation) return false;
            ulong count = headOperation - coveredOperation;
            if (count > Capacity || coveredRevision + count > uint.MaxValue ||
                headRevision != coveredRevision + count) return false;

            for (ulong i = 1; i <= count; i++)
            {
                ulong operation = coveredOperation + i;
                Witness found = _recent[(int)(operation % Capacity)];
                if (found.Operation != operation || found.Revision != coveredRevision + i ||
                    found.Owner == Guid.Empty || found.Owner == viewer) return false;
            }
            return true;
        }
    }

    public sealed partial class EconomyEngine
    {
        private ScopedPrivateReputationJournal _scopedPrivateReputation;

        internal void ObserveScopedPrivateReputation()
        {
            lock (_txLock)
                if (_scopedPrivateReputation == null) _scopedPrivateReputation = new ScopedPrivateReputationJournal();
        }

        internal bool TryAdvanceScopedReputationCut(Guid viewer, ref ulong coveredOperation, ref uint coveredRevision)
        {
            lock (_txLock)
            {
                ulong headOperation = _db.LastOperationId;
                uint headRevision = _db.DomainRevision;
                if (_wal == null || _wal.RecoveryFailure != WalRecoveryFailure.None ||
                    _wal.LastOperationId != headOperation || _scopedPrivateReputation == null ||
                    !_scopedPrivateReputation.CanAdvance(viewer, coveredOperation, coveredRevision, headOperation, headRevision))
                    return false;
                coveredOperation = headOperation;
                coveredRevision = headRevision;
                return true;
            }
        }
    }
}
