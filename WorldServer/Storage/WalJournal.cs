using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Threading;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed class WalRecord
    {
        public ulong OperationId;
        public ushort OpKind;
        public Guid PlayerId;
        public Guid ClientRequestGuid;
        public long UtcMs;
        public byte[] Facts = Array.Empty<byte>();
        public byte[] Receipt = Array.Empty<byte>();
    }

    public sealed class ReceiptCache
    {
        private struct Key : IEquatable<Key>
        {
            public Guid PlayerId;
            public Guid RequestGuid;

            public bool Equals(Key other) => PlayerId == other.PlayerId && RequestGuid == other.RequestGuid;
            public override bool Equals(object obj) => obj is Key other && Equals(other);
            public override int GetHashCode() => PlayerId.GetHashCode() ^ (RequestGuid.GetHashCode() << 2);
        }

        private readonly int _capacity;
        private readonly long _retentionMs;
        private readonly Dictionary<Key, OperationReceiptRecord> _map = new Dictionary<Key, OperationReceiptRecord>();
        private readonly LinkedList<Key> _fifo = new LinkedList<Key>();

        public ReceiptCache(int capacity = 16384, int retentionHours = 24)
        {
            _capacity = Math.Max(64, capacity);
            _retentionMs = (long)Math.Max(1, retentionHours) * 3600L * 1000L;
        }

        public int Count => _map.Count;

        public bool TryGet(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptRecord receipt)
        {
            receipt = null;
            if (requestGuid == Guid.Empty) return false;
            var key = new Key { PlayerId = playerId, RequestGuid = requestGuid };
            if (!_map.TryGetValue(key, out OperationReceiptRecord existing))
                return false;
            if (_retentionMs > 0 && existing.UtcMs > 0 && nowUtcMs - existing.UtcMs > _retentionMs)
                return false;
            receipt = existing;
            return true;
        }

        internal bool HasReceiptAtLeast(Guid actor, Guid request, ulong operationId)
            => request != Guid.Empty && _map.TryGetValue(new Key { PlayerId = actor, RequestGuid = request }, out var existing) &&
                existing.OperationId >= operationId;

        public void Add(OperationReceiptRecord receipt)
        {
            if (receipt == null || receipt.ClientRequestGuid == Guid.Empty) return;
            var key = new Key { PlayerId = receipt.PlayerId, RequestGuid = receipt.ClientRequestGuid };
            if (_map.ContainsKey(key))
            {
                _map[key] = receipt;
                return;
            }
            while (_map.Count >= _capacity && _fifo.First != null)
            {
                Key oldest = _fifo.First.Value;
                _fifo.RemoveFirst();
                _map.Remove(oldest);
            }
            _map[key] = receipt;
            _fifo.AddLast(key);
        }

        public List<OperationReceiptRecord> Snapshot()
        {
            var list = new List<OperationReceiptRecord>(_map.Count);
            foreach (var rec in _map.Values) list.Add(rec.Clone());
            list.Sort((a, b) => a.OperationId.CompareTo(b.OperationId));
            return list;
        }
    }

    /// <summary>
    /// Durable binary Write-Ahead Log using Magic 0x53574F50 ("SWOP"), CRC-32 checksums,
    /// FileOptions.WriteThrough + Flush(true), segment rotation, and startup tail truncation.
    /// </summary>
    internal enum WalRecoveryFailure { None, AppendUncertain, ApplyFailed, CheckpointPublicationUncertain }

    internal sealed class WalRecoveryRequiredException : IOException
    {
        internal WalRecoveryRequiredException(WalRecoveryFailure failure, ulong operationId, Exception cause = null)
            : base(failure == WalRecoveryFailure.CheckpointPublicationUncertain
                ? "World storage requires recovery: " + (cause?.Message ?? "A checkpoint pointer publication is uncertain.")
                : "World storage requires recovery after WAL operation " + operationId + ": " +
                    (failure == WalRecoveryFailure.AppendUncertain ? "append result is uncertain" : "durable apply failed") +
                    ". The last verified checkpoint and journal are needed for restart.", cause)
        { }
    }

    public sealed class WalJournal : IDisposable
    {
        public const uint Magic = 0x53574F50u;
        public const int HeaderBytes = 12;
        public const int MinBodyBytes = 58;
        public const int MaxRecordBytes = 4 * 1024 * 1024;

        private readonly string _operationsDir;
        private readonly int _rotateBytes;
        private readonly Dictionary<int, ulong> _segmentMaxOpId = new Dictionary<int, ulong>();
        private int _currentSegmentIndex = 1;
        private FileStream _stream;
        private StartupRead _pendingStartup;
        private bool _disposed;
        internal bool IsStartupReadOnly => _pendingStartup != null;
        // A live journal has exactly one serialization gate, including callers using its raw
        // low-level API and transaction coordinators sharing this journal during host startup.
        internal object WriterSyncRoot { get; } = new object();

        public ulong LastOperationId { get; private set; }
        public long TruncatedTailBytes { get; private set; }

        public WalJournal(string worldDir, int rotateBytes = 16 * 1024 * 1024)
        {
            if (string.IsNullOrWhiteSpace(worldDir))
                throw new ArgumentException("World directory must not be empty.", nameof(worldDir));
            _operationsDir = Path.Combine(worldDir, "operations");
            _rotateBytes = Math.Max(4096, rotateBytes);
            // A restored checkpoint may have no WAL at all. Constructing or
            // scanning the journal must not create one during read-only startup.
        }

        internal sealed class StartupRead
        {
            internal readonly List<WalRecord> AllRecords = new List<WalRecord>();
            internal readonly List<WalRecord> Replay = new List<WalRecord>();
            internal int LastSegment = 1;
            internal string LastPath;
            internal long FileLength, ValidLength;
            internal bool RequireRegularPaths;
            internal bool RequireSingleLinkHandle;
        }

        public List<WalRecord> OpenAndScan(ulong checkpointLastOpId, out List<WalRecord> replayRecords)
        {
            var scanned = ScanForStartup(checkpointLastOpId);
            OpenAfterStartupScan(scanned);
            replayRecords = scanned.Replay;
            return scanned.AllRecords;
        }

        // Separate inspection from repair/open for the stopped-world migration. A
        // caller can copy the original bytes and validate replay before we touch it.
        internal StartupRead ScanForStartup(ulong checkpointLastOpId, bool requireRegularPaths = false,
            bool requireSingleLinkHandle = false)
        {
            ThrowIfRecoveryRequired(); // Never attempt recovery inside the poisoned live journal instance.
            if (_disposed || _stream != null || IsStartupReadOnly)
                throw new InvalidOperationException("Startup scan requires a closed WAL with no pending scan.");
            var scanned = new StartupRead
            {
                RequireRegularPaths = requireRegularPaths,
                RequireSingleLinkHandle = requireSingleLinkHandle,
            };

            ulong previous = 0, through = checkpointLastOpId;
            void Validate(WalRecord record)
            {
                if (record.OperationId == 0 || record.OperationId <= previous)
                    throw new InvalidDataException("Operation journal records are duplicated or unordered.");
                previous = record.OperationId;
                if (previous <= checkpointLastOpId) return;
                if (through == ulong.MaxValue || previous != through + 1)
                    throw new InvalidDataException("An operation is missing after the current checkpoint.");
                // The replay router, not the frame scanner, knows supported operation kinds
                // and whether the corresponding facts are required.
                through = previous;
            }

            var segments = DiscoverSegments(_operationsDir, requireRegularPaths);
            _segmentMaxOpId.Clear();
            for (int s = 0; s < segments.Count; s++)
            {
                int segIdx = segments[s].Key;
                string path = segments[s].Value;
                bool isLast = s == segments.Count - 1;
                int beforeCount = scanned.AllRecords.Count;
                // Older pruning could remove an empty segment between retained files.
                // Validate replay continuity by operation ID, not consecutive file names.
                if (s > 0 && segIdx == segments[s - 1].Key)
                    throw new InvalidDataException("Operation journal segment index is duplicated.");
                bool complete = ScanSegmentCore(path, scanned.AllRecords, out long validLength, out long fileLength, Validate);
                if (!complete && !isLast)
                    throw new InvalidDataException("Incomplete operation before the last journal segment.");
                _segmentMaxOpId[segIdx] = scanned.AllRecords.Count == beforeCount ? 0UL :
                    scanned.AllRecords[scanned.AllRecords.Count - 1].OperationId;
                if (isLast)
                {
                    scanned.LastSegment = segIdx;
                    scanned.LastPath = path;
                    scanned.FileLength = fileLength;
                    scanned.ValidLength = validLength;
                }
            }

            foreach (var record in scanned.AllRecords)
                if (record.OperationId > checkpointLastOpId) scanned.Replay.Add(record);
            RequirePromotionMarker(Path.GetDirectoryName(_operationsDir), scanned.AllRecords);
            LastOperationId = through;
            TruncatedTailBytes = 0;
            _pendingStartup = scanned;
            return scanned;
        }

        internal void OpenAfterStartupScan(StartupRead scanned)
        {
            ThrowIfRecoveryRequired();
            if (scanned == null || !ReferenceEquals(scanned, _pendingStartup) || _disposed || _stream != null)
                throw new InvalidOperationException("A fresh scan is required to open the WAL.");
            if (scanned.RequireRegularPaths)
            {
                // Only the owner-bound startup opts in. Keep ordinary torn-tail
                // recovery, but never repair or open an operation through a link.
                RequireOperationsDirectory(_operationsDir);
                RequireSegmentFile(OperationSegmentPath(scanned.LastSegment), optional: true);
                if (scanned.ValidLength >= _rotateBytes)
                    RequireSegmentFile(OperationSegmentPath(scanned.LastSegment + 1), optional: true);
                if (scanned.LastPath != null) RequireSegmentFile(scanned.LastPath, optional: false);
            }
            if (scanned.LastPath != null)
            {
                // A normal world.lock owner has excluded every cooperating writer
                // since the scan. Verify the length before any recovery truncation.
                using var last = new FileStream(scanned.LastPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                if (scanned.RequireSingleLinkHandle && !WindowsRegularReadHandle.Matches(last.SafeFileHandle, scanned.LastPath))
                    throw new InvalidDataException("An operation journal segment must be a single-link regular file.");
                if (last.Length != scanned.FileLength)
                    throw new InvalidDataException("Operation journal length changed during startup.");
                if (scanned.ValidLength != scanned.FileLength)
                {
                    last.SetLength(scanned.ValidLength);
                    last.Flush(true);
                    TruncatedTailBytes = scanned.FileLength - scanned.ValidLength;
                }
            }

            _currentSegmentIndex = scanned.LastSegment;
            OpenSegment(_currentSegmentIndex, scanned.RequireRegularPaths, scanned.RequireSingleLinkHandle);
            if (_stream.Length >= _rotateBytes)
            {
                _stream.Dispose();
                _currentSegmentIndex++;
                OpenSegment(_currentSegmentIndex, scanned.RequireRegularPaths, scanned.RequireSingleLinkHandle);
            }
            _pendingStartup = null;
        }

        private void RequireStartupOpen()
        {
            if (IsStartupReadOnly)
                throw new InvalidOperationException("Cannot write during read-only WAL startup recovery.");
        }

        private volatile WalRecoveryFailure _recoveryFailure;
        private ulong _failedOperationId;
        private Exception _firstFailure;
        private bool _appendingOperation;
        private int _capturingReadDepth;
        private bool _applyingOperation;
        private Func<bool> _durableCommandsEnabled;
        private Func<DurableWorldFeatures> _requiredDurableFeatures;
        internal bool CanWriteDurableCommands => !IsStartupReadOnly && _durableCommandsEnabled?.Invoke() == true;
        internal bool CanWriteDurableFeature(DurableWorldFeatures feature)
            => CanWriteDurableCommands && ((_requiredDurableFeatures?.Invoke() ?? DurableWorldFeatures.None) & feature) == feature;
        private Func<bool> _durableSettlementEnabled;
        // Paying or refunding what the world already holds. Unlike a new command, this must also work while
        // the host drains and during its final cleanup, or the stop could not write its last checkpoint.
        internal bool CanSettleDurableCommands => !IsStartupReadOnly && _durableSettlementEnabled?.Invoke() == true;
        internal bool CanSettleDurableFeature(DurableWorldFeatures feature) => CanSettleDurableCommands &&
            ((_requiredDurableFeatures?.Invoke() ?? DurableWorldFeatures.None) & feature) == feature;
        internal void BindDurableCommandGate(Func<bool> gate, Func<DurableWorldFeatures> features, Func<bool> settlementGate = null)
        {
            _durableCommandsEnabled = gate;
            _requiredDurableFeatures = features;
            _durableSettlementEnabled = settlementGate ?? gate;
        }
        internal static DurableWorldFeatures RequiredFeatureFor(WalOpKind kind)
        {
            switch (kind)
            {
                case WalOpKind.DurableRescueV1: return DurableWorldFeatures.RescueV1;
                case WalOpKind.NativeLampSocketV1: return DurableWorldFeatures.NativeLampSocketsV1;
                case WalOpKind.NativeConsumptionV1: return DurableWorldFeatures.NativeConsumptionV1;
                case WalOpKind.DeckChart: return DurableWorldFeatures.DeckCharts;
                case WalOpKind.NativeWaterV1: return DurableWorldFeatures.NativeWaterV1;
                case WalOpKind.NativeShelfCheckoutV1: return DurableWorldFeatures.NativeShelfCheckoutV1;
                case WalOpKind.VirtualCrewPayrollV1: return DurableWorldFeatures.VirtualCrewPayrollV1;
                case WalOpKind.ModWorldOperationV1: return DurableWorldFeatures.ModWorldOperationsV1;
                case WalOpKind.DiceMatchV1: return DurableWorldFeatures.DiceMatchesV1;
                case WalOpKind.SwapLureV1: return DurableWorldFeatures.SwapLureV1;
                case WalOpKind.SealCrateV1: return DurableWorldFeatures.SealCrateV1;
                case WalOpKind.AtomicIntentV1: return DurableWorldFeatures.AtomicIntentV1;
                case WalOpKind.HandTransferV1: return DurableWorldFeatures.HandTransfersV1;
                case WalOpKind.NativeWallV1: return DurableWorldFeatures.NativeLampSocketsV1 | DurableWorldFeatures.NativeWallsV1;
                default: return DurableWorldFeatures.None;
            }
        }

        // CrewMutation is a legacy outer kind. These appended admin-only fact subtypes
        // must still elect a physical downgrade fence before any durable frame is written.
        internal static DurableWorldFeatures RequiredFeatureFor(WalRecord record)
        {
            if (record?.OpKind == (ushort)WalOpKind.ModStateTransaction && record.Facts?.Length >= 7 && record.Facts[0] == 1 && BitConverter.ToUInt32(record.Facts, 1) == SailwindCoop.Net.GalleyScopedItem.ModId)
                return DurableWorldFeatures.VittlesScopedItemsV1;
            if (record?.OpKind == (ushort)WalOpKind.NativeConsumptionV1 && record.Facts?.Length > 0 && record.Facts[0] == 8)
                return DurableWorldFeatures.NativeConsumptionV1 | DurableWorldFeatures.GalleyPotV1;
            if (record?.OpKind == (ushort)WalOpKind.CargoCheckout && record.Facts != null && record.Facts.Length >= 2 &&
                record.Facts[0] == EconomyEngine.CargoCheckoutWalTag && record.Facts[1] == EconomyEngine.CreditBatchFactsVersion)
                return DurableWorldFeatures.CargoBatchCreditV1;
            if (record?.OpKind == (ushort)WalOpKind.EconomyRental && RentalWal.HasReturnBasis(record.Facts))
                return RentalWal.Feature | RentalWal.BasisFeature;
            if (record?.OpKind == (ushort)WalOpKind.EconomyRental && RentalWal.NeedsModernFence(record.Facts))
                return RentalWal.Feature;
            if (record != null && record.OpKind == (ushort)WalOpKind.CrewMutation && record.Facts != null && record.Facts.Length >= 2 && record.Facts[0] == 11 &&
                ((record.Facts[1] >= 60 && record.Facts[1] <= 62) || record.Facts[1] == 65 || record.Facts[1] == 66))
            {
                // Older workbench builds have no reducer for these new facts: fence them before writing.
                if (record.Facts[1] == 62) return AdminQuarantineVault.Features;
                if (record.Facts[1] == 65) return AdminPlayerVesselMoveFacts.Features;
                if (record.Facts[1] == 66) return DurableWorldFeatures.AdminWalletV1;
                return DurableWorldFeatures.AdminWorkbenchV1;
            }
            // The generic reducer is older than Player Home's single-owner semantics. Refusals (v2)
            // carry no buyer or house effects and do not require a stronger downgrade fence.
            if (record?.OpKind == (ushort)WalOpKind.ModWorldOperationV1 && record.Facts != null && record.Facts.Length >= 5 && record.Facts[0] == 1)
            {
                var f = record.Facts;
                uint mod = (uint)(f[1] | f[2] << 8 | f[3] << 16 | f[4] << 24);
                if (mod == PlayerHomeDeed.Mod) return PlayerHomeDeeds.Features;
                if (mod == RadKnifeWood.Mod) return RadKnifeWoodCut.Features;
            }
            return RequiredFeatureFor((WalOpKind)(record?.OpKind ?? 0));
        }

        internal WalRecoveryFailure RecoveryFailure => _recoveryFailure;
        internal Action AfterFrameFlushForTest { get; set; }

        internal void ThrowIfRecoveryRequired()
        {
            if (_recoveryFailure != WalRecoveryFailure.None)
                throw new WalRecoveryRequiredException(_recoveryFailure, _failedOperationId, _firstFailure);
        }

        // The transaction lock is reentrant. A callback on its owning thread must not
        // publish a partial view while storage or the reducer is still in progress.
        internal bool HasOpenFrame => _appendingOperation || _applyingOperation;
        internal void EnsureCommittedView()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WalJournal));
            ThrowIfRecoveryRequired();
            if (HasOpenFrame)
                throw new InvalidOperationException("No committed view is available during a WAL transaction.");
        }

        internal void EnterCommittedRead()
        {
            EnsureCommittedView();
            _capturingReadDepth++;
        }
        internal void ExitCommittedRead() => _capturingReadDepth--;
        internal void EnsureNonMutatingReadIsClosed()
        {
            if (_capturingReadDepth != 0)
                throw new InvalidOperationException("Cannot change the world while publishing a committed view.");
        }

        internal void EnsureCheckpointable()
        {
            RequireStartupOpen();
            EnsureCommittedView();
            EnsureNonMutatingReadIsClosed();
        }

        internal WalRecoveryRequiredException RequireRecoveryForCheckpointPublication(CheckpointPublicationUncertainException cause)
        {
            lock (WriterSyncRoot) return Latch(WalRecoveryFailure.CheckpointPublicationUncertain, cause.LastOperationId, cause);
        }

        private WalRecoveryRequiredException Latch(WalRecoveryFailure failure, ulong operationId, Exception cause)
        {
            if (_recoveryFailure == WalRecoveryFailure.None)
            {
                _firstFailure = cause;
                _failedOperationId = operationId;
                _recoveryFailure = failure; // Publish the cause and operation together, once.
            }
            return new WalRecoveryRequiredException(_recoveryFailure, _failedOperationId, _firstFailure);
        }

        public ulong Append(WalRecord record)
        {
            lock (WriterSyncRoot) return AppendLocked(record);
        }

        private long _completedAppendCount, _lastAppendTicks, _totalAppendTicks;

        // Record only completed frame writes, including segment rotation and fsync.
        // Writers already share WriterSyncRoot; metrics readers never acquire it.
        internal void AppendPerformanceStatus(Dictionary<string, object> status)
        {
            double scale = 1000.0 / Stopwatch.Frequency;
            status["walAppendCount"] = Interlocked.Read(ref _completedAppendCount);
            status["walLastAppendMs"] = Interlocked.Read(ref _lastAppendTicks) * scale;
            status["walTotalAppendMs"] = Interlocked.Read(ref _totalAppendTicks) * scale;
        }

        private ulong AppendLocked(WalRecord record)
        {
            EnsureCheckpointable();
            if (record == null) throw new ArgumentNullException(nameof(record));
            var required = RequiredFeatureFor(record);
            // The dice engine refuses new stakes by the command gate; the journal cannot tell them from a settlement.
            if (required != DurableWorldFeatures.None && !(record.OpKind == (ushort)WalOpKind.DiceMatchV1
                ? CanSettleDurableFeature(required) : CanWriteDurableFeature(required)))
                throw new InvalidOperationException("The required WAL operation is not enabled by this verified WST8 layout.");
            if (record.OpKind == (ushort)WalOpKind.DurableRescueV1)
            {
                byte expected = CanWriteDurableFeature(DurableWorldFeatures.RescueNativeEffectsV1)
                    ? RescueWal.NativeEffectsVersion : RescueWal.MovementFactsVersion;
                if (record.Facts == null || record.Facts.Length == 0 || record.Facts[0] != expected)
                    throw new InvalidOperationException("Rescue WAL facts do not match the required effects version.");
            }
            // Preflight and frame allocation happen before touching a segment. A size or
            // sequence refusal is not an ambiguous write and must not poison the live world.
            if ((long)MinBodyBytes + (record.Facts?.Length ?? 0) + (record.Receipt?.Length ?? 0) > MaxRecordBytes)
                throw new InvalidDataException("WAL record exceeds maximum frame size.");
            ulong next = checked(LastOperationId + 1);
            if (record.OperationId != 0 && record.OperationId != next)
                throw new InvalidDataException("A WAL operation must follow the completed operation cut.");
            record.OperationId = next;
            byte[] frame = PrepareFrame(record);
            ulong operationId = record.OperationId;
            _appendingOperation = true;
            try
            {
                long start = Stopwatch.GetTimestamp();
                ulong written = WritePreparedFrame(operationId, frame);
                long elapsed = Stopwatch.GetTimestamp() - start;
                Interlocked.Exchange(ref _lastAppendTicks, elapsed);
                Interlocked.Add(ref _totalAppendTicks, elapsed);
                Interlocked.Increment(ref _completedAppendCount);
                return written;
            }
            catch (Exception ex)
            {
                // Opening/rotating a segment, flushing, or publishing its cursor may have
                // touched disk; even a complete frame can remain after an exception.
                throw Latch(WalRecoveryFailure.AppendUncertain, operationId, ex);
            }
            finally { _appendingOperation = false; }
        }

        internal void AppendAndApply(WalRecord record, Action<ulong> apply)
        {
            lock (WriterSyncRoot) AppendAndApplyLocked(record, apply);
        }

        private void AppendAndApplyLocked(WalRecord record, Action<ulong> apply)
        {
            if (apply == null) throw new ArgumentNullException(nameof(apply));
            ulong operationId = AppendLocked(record);
            _applyingOperation = true;
            try { apply(operationId); }
            catch (Exception ex)
            {
                // The record is durable, but live state may be partially applied. Never checkpoint
                // it or let a subsequent operation consume the possibly inconsistent state.
                throw Latch(WalRecoveryFailure.ApplyFailed, operationId, ex);
            }
            finally { _applyingOperation = false; }
        }

        private static byte[] PrepareFrame(WalRecord record)
        {
            byte[] body = EncodeBody(record);

            byte[] frame = new byte[HeaderBytes + body.Length];
            WriteUInt32LE(frame, 0, Magic);
            WriteUInt32LE(frame, 4, (uint)body.Length);
            WriteUInt32LE(frame, 8, Crc32.Compute(body));
            Buffer.BlockCopy(body, 0, frame, HeaderBytes, body.Length);
            return frame;
        }

        private ulong WritePreparedFrame(ulong operationId, byte[] frame)
        {
            if (_stream == null) OpenSegment(_currentSegmentIndex);
            if (_stream.Length > 0 && _stream.Length + frame.Length > _rotateBytes)
            {
                _stream.Flush(true);
                _stream.Dispose();
                _currentSegmentIndex++;
                OpenSegment(_currentSegmentIndex);
            }

            _stream.Write(frame, 0, frame.Length);
            _stream.Flush(true);
            AfterFrameFlushForTest?.Invoke();
            if (!_segmentMaxOpId.TryGetValue(_currentSegmentIndex, out ulong segMaxOp) || operationId > segMaxOp)
                _segmentMaxOpId[_currentSegmentIndex] = operationId;
            LastOperationId = Math.Max(LastOperationId, operationId);
            return operationId;
        }

        public int PruneCoveredSegments(ulong minRetainedOpId)
        {
            lock (WriterSyncRoot) return PruneCoveredSegmentsLocked(minRetainedOpId);
        }

        private int PruneCoveredSegmentsLocked(ulong minRetainedOpId)
        {
            EnsureCheckpointable();
            if (_disposed || minRetainedOpId == 0UL || !Directory.Exists(_operationsDir))
                return 0;

            List<KeyValuePair<int, string>> segments = DiscoverSegments();
            int deleted = 0;
            for (int i = 0; i < segments.Count; i++)
            {
                int segIdx = segments[i].Key;
                if (segIdx >= _currentSegmentIndex)
                    continue;
                bool hasMax = _segmentMaxOpId.TryGetValue(segIdx, out ulong maxOp);
                bool isEmptySegment = (!hasMax || maxOp == 0UL) && new FileInfo(segments[i].Value).Length == 0L;
                if (!isEmptySegment && (!hasMax || maxOp == 0UL || maxOp > minRetainedOpId))
                    continue;
                try
                {
                    File.Delete(segments[i].Value);
                    _segmentMaxOpId.Remove(segIdx);
                    deleted++;
                }
                catch { break; } // Never leave a gap if the oldest retained file is still in use.
            }
            return deleted;
        }

        private static string FormatSegmentIndex(int index) => index.ToString("D6", CultureInfo.InvariantCulture);

        public static string SegmentPath(string worldDir, int segmentIndex)
        {
            return Path.Combine(worldDir, "operations", FormatSegmentIndex(segmentIndex) + ".journal");
        }

        public static List<WalRecord> ScanReadOnly(string worldDir, ulong checkpointLastOpId, out List<WalRecord> replayRecords)
        {
            var allValid = new List<WalRecord>();
            replayRecords = new List<WalRecord>();
            if (string.IsNullOrWhiteSpace(worldDir))
                return allValid;

            string opsDir = Path.Combine(worldDir, "operations");
            if (!Directory.Exists(opsDir))
                return allValid;

            List<KeyValuePair<int, string>> segments = DiscoverSegments(opsDir);
            for (int s = 0; s < segments.Count; s++)
            {
                ScanSegmentCore(segments[s].Value, allValid, out _, out _);
            }

            RequirePromotionMarker(worldDir, allValid);
            for (int i = 0; i < allValid.Count; i++)
            {
                WalRecord rec = allValid[i];
                if (rec.OperationId > checkpointLastOpId)
                    replayRecords.Add(rec);
            }

            return allValid;
        }

        internal static List<WalRecord> ScanReadOnlyForTransfer(string worldDir, ulong checkpointLastOpId,
            bool requireRegularPaths = false)
        {
            var replay = new List<WalRecord>();
            string operationsDir = Path.Combine(worldDir, "operations");
            if (!Directory.Exists(operationsDir))
                throw new InvalidDataException("A verified operation directory is required. Keep the complete world backup.");
            if ((File.GetAttributes(operationsDir) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Operation journal directory must not be a link.");
            const long maximumScanBytes = 512L * 1024 * 1024;
            long remainingBytes = maximumScanBytes;
            ulong previous = 0, through = checkpointLastOpId;
            int previousSegment = 0;
            foreach (var segment in DiscoverSegments(operationsDir, requireRegularPaths))
            {
                if (segment.Key <= previousSegment)
                    throw new InvalidDataException("Operation journal segments are duplicated, missing or unordered.");
                previousSegment = segment.Key;
                var segmentInfo = new FileInfo(segment.Value);
                if ((segmentInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("An operation journal segment must not be a link.");
                remainingBytes -= segmentInfo.Length;
                if (remainingBytes < 0)
                    throw new InvalidDataException("Operation journal exceeds the transfer limit. Checkpoint and stop the server normally first.");
                // Fail closed on any damaged tail; only regular server recovery may classify/repair it.
                var records = new List<WalRecord>();
                if (!ScanSegmentCore(segment.Value, records, out _, out _))
                    throw new InvalidDataException("Operation journal is incomplete or damaged. No source files were repaired.");
                foreach (var record in records)
                {
                    if (record.OperationId == 0 || (previous != 0 && record.OperationId <= previous))
                        throw new InvalidDataException("Operation journal records are duplicated or unordered.");
                    previous = record.OperationId;
                    if (previous <= checkpointLastOpId) continue;
                    if (through == ulong.MaxValue || record.OperationId != through + 1)
                        throw new InvalidDataException("An operation is missing after the current checkpoint.");
                    if (record.OpKind == 0 || !Enum.IsDefined(typeof(WalOpKind), record.OpKind) ||
                        record.Facts == null || record.Facts.Length == 0)
                        throw new InvalidDataException("Operation journal contains an unsupported record after the current checkpoint.");
                    through = record.OperationId;
                    replay.Add(record);
                }
            }
            RequirePromotionMarker(worldDir, replay);
            return replay;
        }

        // A crash between publishing the fence and checkpointing may leave a newer journal. That is
        // safe only if the physical downgrade fence is present, for live and offline readers alike.
        private static void RequirePromotionMarker(string worldDir, List<WalRecord> records)
        {
            var needed = DurableWorldFeatures.None;
            foreach (var record in records)
                needed |= RequiredFeatureFor(record) & DurableWorldLayout.Promotable;
            if (needed == DurableWorldFeatures.None) return;
            var features = DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(worldDir));
            if ((features & needed) != needed)
                throw new InvalidDataException("An operation journal of " + (needed & ~features) + " exists without its required world marker.");
        }

        // Return only the files recognized by the strict replay scanner. Copy
        // the complete retained journal, including covered segments previously
        // checked by ScanReadOnlyForTransfer, never notes or runtime scratch.
        internal static string[] ListClosedTransferSegments(string worldDir)
        {
            string operations = Path.Combine(worldDir, "operations");
            if (!Directory.Exists(operations)) throw new InvalidDataException("A verified operation directory is required.");
            var segments = DiscoverSegments(operations, requireRegularPaths: true);
            var names = new string[segments.Count];
            for (int i = 0; i < segments.Count; ++i)
            {
                string name = Path.GetFileName(segments[i].Value);
                if (name != Path.GetFileName(SegmentPath(worldDir, segments[i].Key)))
                    throw new InvalidDataException("World Pack requires exact canonical journal filenames on both platforms.");
                names[i] = name;
            }
            return names;
        }

        private List<KeyValuePair<int, string>> DiscoverSegments() => DiscoverSegments(_operationsDir);

        private static List<KeyValuePair<int, string>> DiscoverSegments(string operationsDir, bool requireRegularPaths = false)
        {
            if (requireRegularPaths) RequireOperationsDirectory(operationsDir);
            string[] files;
            try
            {
                // Include a directory masquerading as a journal file, so an
                // empty or newly rotated segment cannot resolve into it later.
                files = requireRegularPaths ? Directory.GetFileSystemEntries(operationsDir, "*.journal") :
                    Directory.GetFiles(operationsDir, "*.journal");
            }
            catch (DirectoryNotFoundException) when (!File.Exists(operationsDir))
            {
                return new List<KeyValuePair<int, string>>();
            }
            var list = new List<KeyValuePair<int, string>>(files.Length);
            for (int i = 0; i < files.Length; i++)
            {
                string stem = Path.GetFileNameWithoutExtension(files[i]);
                if (int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out int idx) && idx > 0)
                {
                    if (requireRegularPaths)
                    {
                        // This name will be used again by the writer after
                        // replay. Don't let an alias open a second segment.
                        if (!string.Equals(stem, FormatSegmentIndex(idx), StringComparison.Ordinal))
                            throw new InvalidDataException("A journal segment has a noncanonical number. Restore its original name explicitly before hosting.");
                        RequireSegmentFile(files[i], optional: false);
                    }
                    list.Add(new KeyValuePair<int, string>(idx, files[i]));
                }
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }

        private static bool ScanSegmentCore(string path, List<WalRecord> output,
            out long validLength, out long fileLength, Action<WalRecord> validate = null)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long validEnd = 0;
                long fileLen = fs.Length;
                byte[] header = new byte[HeaderBytes];

                while (validEnd < fileLen)
                {
                    fs.Position = validEnd;
                    int headerLength = (int)Math.Min(HeaderBytes, fileLen - validEnd);
                    if (!ReadExact(fs, header, headerLength)) throw new EndOfStreamException();
                    for (int i = 0; i < Math.Min(4, headerLength); i++)
                        if (header[i] != (byte)((Magic >> (8 * i)) & 0xff))
                            throw new InvalidDataException("Invalid operation journal magic at " + validEnd);
                    if (headerLength < 8) break;
                    uint payloadLen = ReadUInt32LE(header, 4);
                    if (payloadLen < MinBodyBytes || payloadLen > MaxRecordBytes)
                        throw new InvalidDataException("Invalid operation journal length at " + validEnd);
                    if (headerLength < HeaderBytes) break;
                    uint expectedCrc = ReadUInt32LE(header, 8);
                    int available = (int)Math.Min(payloadLen, fileLen - fs.Position);
                    byte[] body = new byte[available];
                    if (!ReadExact(fs, body, available)) throw new EndOfStreamException();
                    if (available < payloadLen)
                    {
                        // A flipped outer length must not swallow a complete frame and subsequent commits.
                        // Once the inner lengths are available they must agree even in a torn final write.
                        const int factsOffset = MinBodyBytes - 4;
                        if (available >= factsOffset)
                        {
                            uint factsLength = ReadUInt32LE(body, factsOffset - 4);
                            if (factsLength > payloadLen - MinBodyBytes ||
                                (available >= MinBodyBytes + factsLength &&
                                 ReadUInt32LE(body, factsOffset + (int)factsLength) != payloadLen - MinBodyBytes - factsLength))
                                throw new InvalidDataException("Inconsistent operation journal length at " + validEnd);
                        }
                        break;
                    }
                    if (Crc32.Compute(body) != expectedCrc || !TryDecodeBody(body, out WalRecord record))
                        throw new InvalidDataException("Corrupt operation journal frame at " + validEnd);
                    validate?.Invoke(record);
                    output.Add(record);
                    validEnd += HeaderBytes + payloadLen;
                }

                validLength = validEnd;
                fileLength = fileLen;
                return validEnd == fileLen;
            }
        }

        private static void RequireOperationsDirectory(string path)
        {
            FileAttributes? attributes = ReadOperationAttributes(path, optional: true);
            if (attributes.HasValue && (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("The operation journal directory must be a regular directory, not a link.");
        }

        private static void RequireSegmentFile(string path, bool optional)
        {
            FileAttributes? attributes = ReadOperationAttributes(path, optional);
            if (attributes.HasValue && (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("An operation journal segment must be a regular file, not a link.");
        }

        private static FileAttributes? ReadOperationAttributes(string path, bool optional)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) when (optional) { return null; }
            catch (DirectoryNotFoundException) when (optional) { return null; }
        }

        private string OperationSegmentPath(int index) =>
            Path.Combine(_operationsDir, FormatSegmentIndex(index) + ".journal");

        private void OpenSegment(int index, bool requireRegularPath = false, bool requireSingleLinkHandle = false)
        {
            string path = OperationSegmentPath(index);
            FileStream opened = null;
            try
            {
                if (requireRegularPath) RequireOperationsDirectory(_operationsDir);
                Directory.CreateDirectory(_operationsDir);
                if (requireRegularPath) RequireSegmentFile(path, optional: true);
                opened = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
                if (requireSingleLinkHandle && !WindowsRegularReadHandle.Matches(opened.SafeFileHandle, path))
                    throw new InvalidDataException("An operation journal segment must be a single-link regular file.");
                opened.Seek(0, SeekOrigin.End);
                _stream = opened;
            }
            catch
            {
                opened?.Dispose();
                _stream = null;
                throw;
            }
        }

        private static byte[] EncodeBody(WalRecord rec)
        {
            byte[] facts = rec.Facts ?? Array.Empty<byte>();
            byte[] receipt = rec.Receipt ?? Array.Empty<byte>();
            byte[] buf = new byte[MinBodyBytes + facts.Length + receipt.Length];
            int o = 0;
            WriteUInt64LE(buf, o, rec.OperationId); o += 8;
            WriteUInt16LE(buf, o, rec.OpKind); o += 2;
            Buffer.BlockCopy(rec.PlayerId.ToByteArray(), 0, buf, o, 16); o += 16;
            Buffer.BlockCopy(rec.ClientRequestGuid.ToByteArray(), 0, buf, o, 16); o += 16;
            WriteUInt64LE(buf, o, (ulong)rec.UtcMs); o += 8;
            WriteUInt32LE(buf, o, (uint)facts.Length); o += 4;
            if (facts.Length > 0)
            {
                Buffer.BlockCopy(facts, 0, buf, o, facts.Length);
                o += facts.Length;
            }
            WriteUInt32LE(buf, o, (uint)receipt.Length); o += 4;
            if (receipt.Length > 0)
            {
                Buffer.BlockCopy(receipt, 0, buf, o, receipt.Length);
            }
            return buf;
        }

        private static bool TryDecodeBody(byte[] body, out WalRecord rec)
        {
            rec = null;
            if (body == null || body.Length < MinBodyBytes) return false;
            int o = 0;
            ulong opId = ReadUInt64LE(body, o); o += 8;
            ushort opKind = ReadUInt16LE(body, o); o += 2;
            byte[] pBytes = new byte[16];
            Buffer.BlockCopy(body, o, pBytes, 0, 16); o += 16;
            byte[] rBytes = new byte[16];
            Buffer.BlockCopy(body, o, rBytes, 0, 16); o += 16;
            long utcMs = (long)ReadUInt64LE(body, o); o += 8;
            uint factsLen = ReadUInt32LE(body, o); o += 4;
            if (factsLen > body.Length - o - 4) return false;
            byte[] facts = factsLen == 0 ? Array.Empty<byte>() : new byte[factsLen];
            if (factsLen > 0)
            {
                Buffer.BlockCopy(body, o, facts, 0, (int)factsLen);
                o += (int)factsLen;
            }
            uint receiptLen = ReadUInt32LE(body, o); o += 4;
            if (receiptLen != body.Length - o) return false;
            byte[] receipt = receiptLen == 0 ? Array.Empty<byte>() : new byte[receiptLen];
            if (receiptLen > 0)
                Buffer.BlockCopy(body, o, receipt, 0, (int)receiptLen);

            rec = new WalRecord
            {
                OperationId = opId,
                OpKind = opKind,
                PlayerId = new Guid(pBytes),
                ClientRequestGuid = new Guid(rBytes),
                UtcMs = utcMs,
                Facts = facts,
                Receipt = receipt,
            };
            return true;
        }

        private static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = s.Read(buf, total, count - total);
                if (read <= 0) return false;
                total += read;
            }
            return true;
        }

        private static void WriteUInt16LE(byte[] b, int o, ushort v)
        {
            b[o] = (byte)v;
            b[o + 1] = (byte)(v >> 8);
        }

        private static void WriteUInt32LE(byte[] b, int o, uint v)
        {
            b[o] = (byte)v;
            b[o + 1] = (byte)(v >> 8);
            b[o + 2] = (byte)(v >> 16);
            b[o + 3] = (byte)(v >> 24);
        }

        private static void WriteUInt64LE(byte[] b, int o, ulong v)
        {
            WriteUInt32LE(b, o, (uint)v);
            WriteUInt32LE(b, o + 4, (uint)(v >> 32));
        }

        private static ushort ReadUInt16LE(byte[] b, int o)
            => (ushort)(b[o] | (b[o + 1] << 8));

        private static uint ReadUInt32LE(byte[] b, int o)
            => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

        private static ulong ReadUInt64LE(byte[] b, int o)
            => ReadUInt32LE(b, o) | ((ulong)ReadUInt32LE(b, o + 4) << 32);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_stream != null)
            {
                try { _stream.Flush(true); } catch { }
                _stream.Dispose();
                _stream = null;
            }
        }
    }
}
