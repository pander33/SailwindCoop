using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Handler capable of replaying one <see cref="WalOpKind"/> during crash recovery.
    /// </summary>
    public interface IWalRecordHandler
    {
        WalOpKind OpKind { get; }
        void ApplyReplay(WalRecord record);
    }

    /// <summary>
    /// Central coordinator for WAL replay routing, receipt deduplication, and transaction locking.
    /// Services register their <see cref="IWalRecordHandler"/> implementations instead of adding
    /// branches to a single monolithic switch statement.
    /// </summary>
    public sealed class WalTransactionService
    {
        private readonly Dictionary<ushort, IWalRecordHandler> _replayHandlers = new Dictionary<ushort, IWalRecordHandler>();
        private readonly WorldDatabase _db;
        private readonly WalJournal _wal;
        private readonly ReceiptCache _receipts;
        private readonly EconomyEngine _economy;

        public WalTransactionService(WorldDatabase db, WalJournal wal, ReceiptCache receipts, EconomyEngine economy)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = wal ?? throw new ArgumentNullException(nameof(wal));
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            _economy = economy ?? throw new ArgumentNullException(nameof(economy));
        }

        public WorldDatabase Database => _db;
        public WalJournal Wal => _wal;
        public ReceiptCache Receipts => _receipts;
        public object SyncRoot => _economy.TxSyncRoot;

        public void RegisterReplayHandler(IWalRecordHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _replayHandlers[(ushort)handler.OpKind] = handler;
        }

        public bool TryReplayCustom(WalRecord record)
        {
            if (record != null && _replayHandlers.TryGetValue(record.OpKind, out IWalRecordHandler handler))
            {
                handler.ApplyReplay(record);
                return true;
            }
            return false;
        }

        public bool TryGetCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg cached)
            => _economy.TryGetExternalCachedReceipt(playerId, requestGuid, nowUtcMs, out cached);

        public OperationReceiptMsg CommitExternalTransaction(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
            => _economy.CommitExternalWalTransaction(kind, playerId, requestGuid, nowUtcMs, facts, resultPayload, applyAction);
    }
}
