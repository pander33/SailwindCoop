using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Handler capable of replaying one <see cref="WalOpKind"/> during crash recovery
    /// or offline read-only inspection.
    /// </summary>
    public interface IWalRecordHandler
    {
        WalOpKind OpKind { get; }
        void ApplyReplay(WalRecord record);
    }

    /// <summary>
    /// Authoritative owner of the WorldServer transaction lock, WAL append + receipt cache,
    /// ambient plugin attribution, and unified live/offline WAL replay routing.
    /// </summary>
    public sealed class WalTransactionService
    {
        private readonly object _txLock;
        private readonly Dictionary<ushort, IWalRecordHandler> _replayHandlers = new Dictionary<ushort, IWalRecordHandler>();
        private readonly Dictionary<ushort, List<Action<WorldDatabase, WalRecord>>> _postReplayHooks = new Dictionary<ushort, List<Action<WorldDatabase, WalRecord>>>();
        private readonly WorldDatabase _db;
        private readonly WalJournal _wal;
        private readonly ReceiptCache _receipts;
        private readonly bool _readOnlyMode;
        private Action<WalRecord> _fallbackReplayHandler;

        public WalTransactionService(WorldDatabase db, WalJournal wal, ReceiptCache receipts, bool readOnlyMode = false)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            if (!readOnlyMode && wal == null)
                throw new ArgumentNullException(nameof(wal));
            _wal = wal;
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            _txLock = wal?.WriterSyncRoot ?? new object();
            _readOnlyMode = readOnlyMode;
        }

        /// <summary>
        /// Compatibility constructor that binds an existing <see cref="EconomyEngine"/> onto this
        /// transaction coordinator and reuses its lock root.
        /// </summary>
        public WalTransactionService(WorldDatabase db, WalJournal wal, ReceiptCache receipts, EconomyEngine economy)
            : this(db, wal, receipts, readOnlyMode: wal == null)
        {
            if (economy != null)
            {
                _txLock = wal?.WriterSyncRoot ?? economy.TxSyncRoot;
                economy.BindTransactionService(this);
                _fallbackReplayHandler = economy.ApplyWalReplayCore;
            }
        }

        /// <summary>
        /// Unified factory shared by live startup recovery and read-only offline world inspection.
        /// Binds <see cref="EconomyEngine"/> and <see cref="ModStateStore"/> onto one transaction lock
        /// and replay router so live and offline replay always produce identical state.
        /// </summary>
        public static WalTransactionService CreateStandardReplayRouter(
            WorldDatabase db,
            WalJournal wal,
            ReceiptCache receipts,
            EconomyEngine economy,
            ModStateStore modApi,
            bool readOnlyMode = false) => CreateReplayRouter(db, wal, receipts, economy, modApi, readOnlyMode, null);

        // The extra reducer exists only for isolated deterministic engine fixtures. Production calls
        // CreateStandardReplayRouter, which freezes its compiled-in allowlist before reading any state.
        internal static WalTransactionService CreateReplayRouter(WorldDatabase db, WalJournal wal, ReceiptCache receipts,
            EconomyEngine economy, ModStateStore modApi, bool readOnlyMode, IAtomicDomainReducer fixtureDomain)
        {
            var walTx = new WalTransactionService(db, wal, receipts, readOnlyMode);
            if (economy != null && modApi != null) walTx.RegisterReplayHandler(new ModWorldOperationReplay(economy, modApi));
            if (economy != null) walTx.RegisterReplayHandler(new DiceMatchReplay(economy));
            walTx.RegisterReplayHandler(new SealCrateWal(walTx));
            walTx.RegisterReplayHandler(new OfficeWagesWal(walTx));
            walTx.RegisterReplayHandler(new VirtualCrewPayrollWal(walTx));
            walTx.RegisterReplayHandler(new RentalWal(walTx));
            walTx.RegisterReplayHandler(new PairedMarketWal(walTx));
            walTx.RegisterReplayHandler(new ExchangeWal(db));
            walTx.RegisterReplayHandler(new RescueWal(walTx));
            walTx.RegisterReplayHandler(new NativeLampSocketWal(walTx));
            walTx.RegisterReplayHandler(new NativeWallWal(walTx));
            walTx.RegisterReplayHandler(new HandTransferWal(walTx));
            walTx.RegisterReplayHandler(new NativeConsumptionWal(walTx));
            walTx.RegisterReplayHandler(new NativeWaterWal(walTx));
            walTx.RegisterReplayHandler(new DeckChartWal(walTx));
            walTx.RegisterReplayHandler(new NativeShelfCheckoutWal(walTx));
            walTx.RegisterReplayHandler(new SwapLureWal(walTx));
            walTx.AtomicIntents = new AtomicIntentWal(walTx, fixtureDomain);
            walTx.RegisterReplayHandler(walTx.AtomicIntents);
            if (economy != null)
                economy.BindTransactionService(walTx);
            if (modApi != null)
                modApi.BindTransactionService(walTx);
            return walTx;
        }

        public bool IsReadOnly => _readOnlyMode || _wal?.IsStartupReadOnly == true;
        internal bool StrictTransferReplay { get; set; }
        internal AtomicIntentWal AtomicIntents { get; private set; }
        public WorldDatabase Database => _db;
        public WalJournal Wal => _wal;
        public ReceiptCache Receipts => _receipts;
        public object SyncRoot => _txLock;

        /// <summary>
        /// Ambient plugin GUID attributed to economy/domain WAL transactions executed while set.
        /// </summary>
        public string AmbientPluginGuid { get; internal set; }

        public void RegisterReplayHandler(IWalRecordHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _replayHandlers[(ushort)handler.OpKind] = handler;
        }

        public void RegisterFallbackReplayHandler(Action<WalRecord> handler)
        {
            _fallbackReplayHandler = handler;
        }

        public void RegisterPostReplayHook(WalOpKind opKind, Action<WorldDatabase, WalRecord> hook)
        {
            if (hook == null) throw new ArgumentNullException(nameof(hook));
            ushort key = (ushort)opKind;
            if (!_postReplayHooks.TryGetValue(key, out List<Action<WorldDatabase, WalRecord>> list))
            {
                list = new List<Action<WorldDatabase, WalRecord>>();
                _postReplayHooks[key] = list;
            }
            list.Add(hook);
        }

        public bool TryReplayCustom(WalRecord record)
        {
            if (record == null) return false;
            lock (_txLock)
            {
                if (record.OperationId <= _db.LastOperationId) return false;
            }
            if (_replayHandlers.TryGetValue(record.OpKind, out IWalRecordHandler handler))
            {
                handler.ApplyReplay(record);
                lock (_txLock)
                {
                    if (record.OperationId > _db.LastOperationId)
                        AdvanceOpLocked(record.OperationId);
                }
                InvokePostReplayHooks(record);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Unified WAL replay entrypoint shared by live startup recovery and read-only offline inspection.
        /// </summary>
        public int ReplayAll(IReadOnlyList<WalRecord> records)
        {
            if (records == null || records.Count == 0) return 0;
            int count = 0;
            for (int i = 0; i < records.Count; i++)
            {
                WalRecord rec = records[i];
                if (rec == null) continue;
                if (ReplayOne(rec))
                    count++;
            }
            return count;
        }

        public bool ReplayOne(WalRecord rec)
        {
            if (rec == null) return false;
            lock (_txLock)
            {
                if (rec.OperationId <= _db.LastOperationId) return false;
                if (!Enum.IsDefined(typeof(WalOpKind), (WalOpKind)rec.OpKind) &&
                    (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)
                    throw new InvalidDataException("Unknown WAL kind in a required atomic intent world.");
                bool applied = true;
                if (_replayHandlers.TryGetValue(rec.OpKind, out IWalRecordHandler handler))
                    handler.ApplyReplay(rec);
                else if (!StrictTransferReplay && !Enum.IsDefined(typeof(WalOpKind), (WalOpKind)rec.OpKind))
                {
                    // Older plugin extensions were optional at host startup and had no required
                    // marker in the frame. Do not invent a successful receipt for an unknown effect.
                    applied = false;
                }
                else if (_fallbackReplayHandler != null)
                    _fallbackReplayHandler(rec);
                else
                    throw new InvalidDataException("No WAL replay handler for operation kind " + rec.OpKind + ".");
                if (rec.OperationId > _db.LastOperationId)
                    AdvanceOpLocked(rec.OperationId);
                if (rec.OperationId != _db.LastOperationId)
                    throw new InvalidDataException("WAL replay advanced beyond its operation id.");
                InvokePostReplayHooks(rec);
                if (applied) RestoreReceiptIfMissing(rec, _db.DomainRevision);
                return true;
            }
        }

        internal void RestoreCoveredLegacyReceipts(IReadOnlyList<WalRecord> validFrames, ulong coveredThrough)
        {
            lock (_txLock)
                foreach (var frame in validFrames)
                {
                    if (frame.OperationId > coveredThrough) break;
                    if (Enum.IsDefined(typeof(WalOpKind), (WalOpKind)frame.OpKind))
                        RestoreReceiptIfMissing(frame, 0); // Some legacy snapshots omit receipts; their exact revision is unknown.
                }
        }

        private void RestoreReceiptIfMissing(WalRecord rec, uint domainRevision)
        {
            // These control/terminal frames have typed actor-stream outcomes, never legacy Applied receipts.
            if (rec.OpKind == (ushort)WalOpKind.AtomicIntentV1 || rec.OpKind == (ushort)WalOpKind.ModWorldOperationV1 || rec.OpKind == (ushort)WalOpKind.SwapLureV1 || rec.OpKind == (ushort)WalOpKind.SealCrateV1 ||
                rec.ClientRequestGuid == Guid.Empty || NativeConsumptionWal.IsInternalProgressRecord(rec) ||
                _receipts.HasReceiptAtLeast(rec.PlayerId, rec.ClientRequestGuid, rec.OperationId)) return;
            _receipts.Add(new OperationReceiptRecord
            {
                OperationId = rec.OperationId,
                PlayerId = rec.PlayerId,
                ClientRequestGuid = rec.ClientRequestGuid,
                OpKind = rec.OpKind,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = domainRevision,
                UtcMs = rec.UtcMs,
                ResultPayload = rec.Receipt,
            });
        }

        // The caller must own SyncRoot. Replay hydrates a private database before admission;
        // public live captures must never read a frame in progress or after a storage fault.
        internal void EnsureCommittedCutLocked()
        {
            _wal?.EnsureCommittedView();
            if (_wal != null && !_wal.IsStartupReadOnly && _wal.LastOperationId != _db.LastOperationId)
                throw new InvalidOperationException("No committed view is available before the database and WAL cuts agree.");
        }

        /// <summary>Run caller code against a detached snapshot. Even returning the database or one
        /// of its records cannot expose the live writer's mutable state.</summary>
        public T RunRead<T>(Func<WorldDatabase, T> reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            return reader(CaptureCommitted(db => db.CloneSnapshot()));
        }

        // Trusted adapters select a scalar or build a detached DTO without cloning an entire
        // world per plugin query. A nested durable mutation from a projection callback is refused.
        internal T CaptureCommitted<T>(Func<WorldDatabase, T> capture)
        {
            lock (_txLock)
            {
                EnsureCommittedCutLocked();
                _wal?.EnterCommittedRead();
                try { return capture(_db); }
                finally { _wal?.ExitCommittedRead(); }
            }
        }

        public void RunLocked(Action<WorldDatabase> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            lock (_txLock)
            {
                EnsureCommittedCutLocked();
                _wal?.EnsureNonMutatingReadIsClosed();
                action(_db);
            }
        }

        public bool TryGetCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg cached)
        {
            lock (_txLock)
                return TryGetCachedReceiptLocked(playerId, requestGuid, nowUtcMs, out cached);
        }

        internal bool TryGetCachedReceiptLocked(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg msg)
            => TryGetCachedReceiptLocked(playerId, requestGuid, nowUtcMs, out msg, out _);

        internal bool TryGetCachedReceiptLocked(Guid playerId, Guid requestGuid, long nowUtcMs,
            out OperationReceiptMsg msg, out ushort opKind)
        {
            EnsureCommittedCutLocked();
            msg = null;
            opKind = 0;
            if (!_receipts.TryGet(playerId, requestGuid, nowUtcMs, out OperationReceiptRecord rec))
                return false;
            opKind = rec.OpKind;
            msg = new OperationReceiptMsg
            {
                OperationId = rec.OperationId,
                ClientRequestGuid = rec.ClientRequestGuid,
                Status = (byte)OperationReceiptStatus.DuplicateCached,
                DomainRevision = rec.DomainRevision,
                ResultPayload = CopyPayload(rec.ResultPayload),
            };
            return true;
        }

        private static byte[] CopyPayload(byte[] value) => value == null || value.Length == 0
            ? Array.Empty<byte>() : (byte[])value.Clone();

        public OperationReceiptMsg CommitExternalTransaction(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
        {
            lock (_txLock)
                return CommitAndReceiptLocked(kind, playerId, requestGuid, nowUtcMs, facts, resultPayload, applyAction);
        }

        internal OperationReceiptMsg CommitAndReceiptLocked(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
        {
            if (IsReadOnly || _wal == null)
                throw new InvalidOperationException("Cannot commit WAL transaction in read-only mode.");
            EnsureCommittedCutLocked();
            ulong nextOpId = checked(Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1);
            uint nextRev = checked(_db.DomainRevision + 1);

            var walRec = new WalRecord
            {
                OperationId = nextOpId,
                OpKind = (ushort)kind,
                PlayerId = playerId,
                ClientRequestGuid = requestGuid,
                UtcMs = nowUtcMs,
                Facts = facts,
                Receipt = resultPayload ?? Array.Empty<byte>(),
            };
            var receiptRec = new OperationReceiptRecord
            {
                OperationId = nextOpId,
                PlayerId = playerId,
                ClientRequestGuid = requestGuid,
                OpKind = (ushort)kind,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = nextRev,
                UtcMs = nowUtcMs,
                ResultPayload = CopyPayload(resultPayload),
            };
            _wal.AppendAndApply(walRec, operation =>
            {
                applyAction?.Invoke(operation);
                if (_db.LastOperationId < operation)
                    AdvanceOpLocked(operation); // Legacy external handlers can leave the watermark to the coordinator.
                else if (_db.LastOperationId != operation)
                    throw new InvalidDataException("WAL apply advanced beyond its operation id.");
                receiptRec.DomainRevision = _db.DomainRevision;
                // Mod operations use the durable (actor, mod, request) history, not the shared (actor, request) cache.
                if (kind != WalOpKind.ModWorldOperationV1 && kind != WalOpKind.SwapLureV1 && kind != WalOpKind.SealCrateV1) _receipts.Add(receiptRec);
            });

            return new OperationReceiptMsg
            {
                OperationId = receiptRec.OperationId,
                ClientRequestGuid = receiptRec.ClientRequestGuid,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = receiptRec.DomainRevision,
                ResultPayload = CopyPayload(receiptRec.ResultPayload),
            };
        }

        internal void AdvanceOpLocked(ulong opId)
        {
            _db.LastOperationId = opId;
            _db.DomainRevision++;
        }

        private void InvokePostReplayHooks(WalRecord rec)
        {
            if (!_postReplayHooks.TryGetValue(rec.OpKind, out List<Action<WorldDatabase, WalRecord>> hooks))
                return;
            for (int i = 0; i < hooks.Count; i++)
                hooks[i](_db, rec);
        }
    }
}
