using System;

namespace SailwindCoop.WorldServer
{
    // Witnesses are created by exact authenticated commit sites, not inferred
    // from WAL kind. Other players' private reputation and first-time, unfunded
    // solo profiles have no effect on a recipient's bootstrap or crew roster.
    internal sealed class ScopedPrivateJoinJournal
    {
        internal const int Capacity = 512;

        private struct Witness
        {
            internal ulong Operation;
            internal uint Revision;
            internal Guid Owner;
            internal bool Projected;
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

        internal void RecordProjected(ulong operation, uint revision, Guid excludedOwner)
        {
            if (operation == 0 || revision == 0) return;
            _recent[(int)(operation % Capacity)] = new Witness
            {
                Operation = operation, Revision = revision, Owner = excludedOwner, Projected = true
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
                    (!found.Projected && found.Owner == Guid.Empty) || found.Owner == viewer) return false;
            }
            return true;
        }
    }

    public sealed partial class EconomyEngine
    {
        private ScopedPrivateJoinJournal _scopedPrivateJoin;

        internal void ObserveScopedPrivateJoin()
        {
            lock (_txLock)
                if (_scopedPrivateJoin == null) _scopedPrivateJoin = new ScopedPrivateJoinJournal();
        }

        // Called only after queuing the exact public item deltas, or for documents
        // read independently after live grant. Never whitelist an entire WAL kind.
        internal void ObserveProjectedJoinWrite(ulong operation, Guid excludedOwner = default)
        {
            lock (_txLock)
                if (operation != 0 && _db.LastOperationId == operation && _wal?.LastOperationId == operation)
                    _scopedPrivateJoin?.RecordProjected(operation, _db.DomainRevision, excludedOwner);
        }

        internal bool TryAdvanceScopedPrivateJoinCut(Guid viewer, ref ulong coveredOperation, ref uint coveredRevision)
        {
            lock (_txLock)
            {
                ulong headOperation = _db.LastOperationId;
                uint headRevision = _db.DomainRevision;
                if (_wal == null || _wal.RecoveryFailure != WalRecoveryFailure.None ||
                    _wal.LastOperationId != headOperation || _scopedPrivateJoin == null ||
                    !_scopedPrivateJoin.CanAdvance(viewer, coveredOperation, coveredRevision, headOperation, headRevision))
                    return false;
                coveredOperation = headOperation;
                coveredRevision = headRevision;
                return true;
            }
        }
    }
}
