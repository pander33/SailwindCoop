using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Wire-aligned operation receipt outcome for self-contained telemetry (matches
    /// <c>SailwindCoop.Net.OperationReceiptStatus</c> values 0..5).
    /// </summary>
    internal enum ClientOperationOutcome : byte
    {
        Applied = 0,
        DuplicateCached = 1,
        Rejected = 2,
        Conflict = 3,
        UnknownOrArchived = 4,
        Pending = 5,
    }

    internal readonly struct PublishedJoinSample
    {
        public readonly long JoinTicket;
        public readonly double TotalMs;
        public readonly double WorldOpenMs;
        public readonly double HandshakeMs;
        public readonly double BootstrapMs;
        public readonly double SpawnWaitMs;
        public readonly double SceneLoadMs;
        public readonly double CatchUpMs;
        public readonly bool IsEmbedded;
        public readonly bool IsReconnect;

        public PublishedJoinSample(long joinTicket, double totalMs, double worldOpenMs, double handshakeMs,
            double bootstrapMs, double sceneLoadMs, double catchUpMs, bool isEmbedded, bool isReconnect,
            double spawnWaitMs = 0.0)
        {
            JoinTicket = joinTicket;
            TotalMs = totalMs;
            WorldOpenMs = worldOpenMs;
            HandshakeMs = handshakeMs;
            BootstrapMs = bootstrapMs;
            SpawnWaitMs = spawnWaitMs;
            SceneLoadMs = sceneLoadMs;
            CatchUpMs = catchUpMs;
            IsEmbedded = isEmbedded;
            IsReconnect = isReconnect;
        }
    }

    internal readonly struct AbandonedJoinSample
    {
        public readonly long JoinTicket;
        public readonly string LastStage;
        public readonly double TotalMs;
        public readonly double HandshakeMs;
        public readonly double BootstrapMs;
        public readonly double SpawnWaitMs;
        public readonly double SceneLoadMs;
        public readonly double CatchUpMs;

        public AbandonedJoinSample(long joinTicket, string lastStage, double totalMs, double handshakeMs,
            double bootstrapMs, double spawnWaitMs, double sceneLoadMs, double catchUpMs)
        {
            JoinTicket = joinTicket;
            LastStage = lastStage ?? "connect";
            TotalMs = totalMs;
            HandshakeMs = handshakeMs;
            BootstrapMs = bootstrapMs;
            SpawnWaitMs = spawnWaitMs;
            SceneLoadMs = sceneLoadMs;
            CatchUpMs = catchUpMs;
        }
    }

    internal readonly struct ClientJoinTelemetrySnapshot
    {
        public readonly int PublishedCount;
        public readonly int AbandonedCount;
        public readonly double LastTotalMs;
        public readonly double TotalP50Ms;
        public readonly double TotalP95Ms;
        public readonly double TotalP99Ms;
        public readonly double TotalMaxMs;
        public readonly double WorldOpenP95Ms;
        public readonly double HandshakeP95Ms;
        public readonly double BootstrapP95Ms;
        public readonly double SpawnWaitP95Ms;
        public readonly double SceneLoadP95Ms;
        public readonly double CatchUpP95Ms;
        public readonly PublishedJoinSample[] Samples;
        public readonly AbandonedJoinSample? LastAbandoned;

        public ClientJoinTelemetrySnapshot(int publishedCount, int abandonedCount, double lastTotalMs,
            double totalP50Ms, double totalP95Ms, double totalP99Ms, double totalMaxMs,
            double worldOpenP95Ms, double handshakeP95Ms, double bootstrapP95Ms, double sceneLoadP95Ms,
            double catchUpP95Ms, PublishedJoinSample[] samples,
            double spawnWaitP95Ms = 0.0, AbandonedJoinSample? lastAbandoned = null)
        {
            PublishedCount = publishedCount;
            AbandonedCount = abandonedCount;
            LastTotalMs = lastTotalMs;
            TotalP50Ms = totalP50Ms;
            TotalP95Ms = totalP95Ms;
            TotalP99Ms = totalP99Ms;
            TotalMaxMs = totalMaxMs;
            WorldOpenP95Ms = worldOpenP95Ms;
            HandshakeP95Ms = handshakeP95Ms;
            BootstrapP95Ms = bootstrapP95Ms;
            SpawnWaitP95Ms = spawnWaitP95Ms;
            SceneLoadP95Ms = sceneLoadP95Ms;
            CatchUpP95Ms = catchUpP95Ms;
            Samples = samples ?? Array.Empty<PublishedJoinSample>();
            LastAbandoned = lastAbandoned;
        }

        public string FormatSummary()
        {
            string summary = string.Format(CultureInfo.InvariantCulture,
                "published={0} abandoned={1} totalMs(p50={2:0.##},p95={3:0.##},p99={4:0.##},max={5:0.##}) stagesP95Ms(open={6:0.##},hs={7:0.##},boot={8:0.##},spawnWait={9:0.##},scene={10:0.##},catchup={11:0.##})",
                PublishedCount, AbandonedCount, TotalP50Ms, TotalP95Ms, TotalP99Ms, TotalMaxMs,
                WorldOpenP95Ms, HandshakeP95Ms, BootstrapP95Ms, SpawnWaitP95Ms, SceneLoadP95Ms, CatchUpP95Ms);
            if (LastAbandoned.HasValue)
            {
                var a = LastAbandoned.Value;
                summary += string.Format(CultureInfo.InvariantCulture,
                    " lastAbandoned(stage={0},total={1:0.##},hs={2:0.##},boot={3:0.##},spawnWait={4:0.##},scene={5:0.##},catchup={6:0.##})",
                    a.LastStage, a.TotalMs, a.HandshakeMs, a.BootstrapMs, a.SpawnWaitMs, a.SceneLoadMs, a.CatchUpMs);
            }
            return summary;
        }
    }

    internal readonly struct ClientOperationTelemetrySnapshot
    {
        public readonly int SampleCount;
        public readonly int AppliedCount;
        public readonly int RecoveredCount;
        public readonly int ConflictCount;
        public readonly int RejectedCount;
        public readonly int LostOrUncertainCount;
        public readonly double P50Ms;
        public readonly double P95Ms;
        public readonly double P99Ms;
        public readonly double MaxMs;
        public readonly double RecoveredP95Ms;

        public ClientOperationTelemetrySnapshot(int sampleCount, int appliedCount, int recoveredCount,
            int conflictCount, int rejectedCount, int lostOrUncertainCount,
            double p50Ms, double p95Ms, double p99Ms, double maxMs, double recoveredP95Ms)
        {
            SampleCount = sampleCount;
            AppliedCount = appliedCount;
            RecoveredCount = recoveredCount;
            ConflictCount = conflictCount;
            RejectedCount = rejectedCount;
            LostOrUncertainCount = lostOrUncertainCount;
            P50Ms = p50Ms;
            P95Ms = p95Ms;
            P99Ms = p99Ms;
            MaxMs = maxMs;
            RecoveredP95Ms = recoveredP95Ms;
        }

        public string FormatSummary()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "samples={0} applied={1} recovered={2} conflict={3} rejected={4} uncertain={5} rttMs(p50={6:0.##},p95={7:0.##},p99={8:0.##},max={9:0.##},recP95={10:0.##})",
                SampleCount, AppliedCount, RecoveredCount, ConflictCount, RejectedCount, LostOrUncertainCount,
                P50Ms, P95Ms, P99Ms, MaxMs, RecoveredP95Ms);
        }
    }

    internal readonly struct EmbeddedTickCadenceSnapshot
    {
        public readonly long TickBatches;
        public readonly long CoreTicksTotal;
        public readonly long CatchUpBatches;
        public readonly long SkippedTicks;
        public readonly long LoadPauseCount;
        public readonly double CoreDurationP50Ms;
        public readonly double CoreDurationP95Ms;
        public readonly double CoreDurationP99Ms;
        public readonly double CoreDurationMaxMs;
        public readonly double IntervalP50Ms;
        public readonly double IntervalP95Ms;
        public readonly double IntervalP99Ms;
        public readonly double IntervalMaxMs;
        public readonly double UnityFrameP50Ms;
        public readonly double UnityFrameP95Ms;
        public readonly double UnityFrameP99Ms;
        public readonly double UnityFrameMaxMs;

        public EmbeddedTickCadenceSnapshot(long tickBatches, long coreTicksTotal, long catchUpBatches,
            long skippedTicks, long loadPauseCount,
            double coreDurationP50Ms, double coreDurationP95Ms, double coreDurationP99Ms, double coreDurationMaxMs,
            double intervalP50Ms, double intervalP95Ms, double intervalP99Ms, double intervalMaxMs,
            double unityFrameP50Ms, double unityFrameP95Ms, double unityFrameP99Ms, double unityFrameMaxMs)
        {
            TickBatches = tickBatches;
            CoreTicksTotal = coreTicksTotal;
            CatchUpBatches = catchUpBatches;
            SkippedTicks = skippedTicks;
            LoadPauseCount = loadPauseCount;
            CoreDurationP50Ms = coreDurationP50Ms;
            CoreDurationP95Ms = coreDurationP95Ms;
            CoreDurationP99Ms = coreDurationP99Ms;
            CoreDurationMaxMs = coreDurationMaxMs;
            IntervalP50Ms = intervalP50Ms;
            IntervalP95Ms = intervalP95Ms;
            IntervalP99Ms = intervalP99Ms;
            IntervalMaxMs = intervalMaxMs;
            UnityFrameP50Ms = unityFrameP50Ms;
            UnityFrameP95Ms = unityFrameP95Ms;
            UnityFrameP99Ms = unityFrameP99Ms;
            UnityFrameMaxMs = unityFrameMaxMs;
        }

        public string FormatSummary()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "batches={0} ticks={1} catchUp={2} skipped={3} loadPauses={4} coreMs(p50={5:0.###},p95={6:0.###},p99={7:0.###},max={8:0.###}) intervalMs(p50={9:0.##},p95={10:0.##},p99={11:0.##},max={12:0.##}) frameMs(p50={13:0.##},p95={14:0.##},p99={15:0.##},max={16:0.##})",
                TickBatches, CoreTicksTotal, CatchUpBatches, SkippedTicks, LoadPauseCount,
                CoreDurationP50Ms, CoreDurationP95Ms, CoreDurationP99Ms, CoreDurationMaxMs,
                IntervalP50Ms, IntervalP95Ms, IntervalP99Ms, IntervalMaxMs,
                UnityFrameP50Ms, UnityFrameP95Ms, UnityFrameP99Ms, UnityFrameMaxMs);
        }
    }

    internal static class TelemetryPercentiles
    {
        internal static double NearestRank(double[] sorted, int count, int percentile)
        {
            if (sorted == null || count <= 0 || sorted.Length == 0) return 0.0;
            if (count > sorted.Length) count = sorted.Length;
            long idx = (((long)count * percentile) + 99L) / 100L - 1L;
            if (idx < 0L) idx = 0L;
            if (idx >= count) idx = count - 1;
            return sorted[(int)idx];
        }

        internal static void Summarize(Queue<double> samples, out double p50, out double p95, out double p99, out double max)
        {
            int count = samples != null ? samples.Count : 0;
            if (count <= 0)
            {
                p50 = p95 = p99 = max = 0.0;
                return;
            }
            double[] sorted = samples.ToArray();
            Array.Sort(sorted);
            p50 = NearestRank(sorted, count, 50);
            p95 = NearestRank(sorted, count, 95);
            p99 = NearestRank(sorted, count, 99);
            max = sorted[count - 1];
        }

        internal static void EnqueueBounded<T>(Queue<T> queue, T item, int maxCount)
        {
            if (maxCount <= 0) return;
            while (queue.Count >= maxCount)
                queue.Dequeue();
            queue.Enqueue(item);
        }

        internal static double TicksToMs(long deltaTicks, long frequency)
        {
            if (deltaTicks <= 0L || frequency <= 0L) return 0.0;
            return deltaTicks * 1000.0 / frequency;
        }
    }

    /// <summary>
    /// Monotonic client-side M9 (§4.3) telemetry collector for join-stage durations and
    /// operation/purchase round-trip latencies (including lost-reply recovery).
    /// Pure .NET (zero Unity or wire-message dependencies), thread-safe, bounded memory, detached snapshots.
    /// </summary>
    internal sealed class ClientAcceptanceTelemetry
    {
        internal const int MaxJoinSamples = 64;
        internal const int MaxOperationSamples = 256;
        internal const int MaxTrackedOperations = 256;

        private sealed class ActiveJoin
        {
            public long Ticket;
            public bool IsEmbedded;
            public bool IsReconnect;
            public double WorldOpenMs;
            public long ConnectTicks;
            public bool HasHandshakeAck;
            public long HandshakeAckTicks;
            public bool InSpawnChoice;
            public long SpawnChoiceStartTicks;
            public long AccumulatedSpawnChoiceTicks;
            public bool HasBootstrapReady;
            public long BootstrapReadyTicks;
            public bool HasSceneLoadStart;
            public long SceneLoadStartTicks;
            public bool HasSceneLoaded;
            public long SceneLoadedTicks;
            public bool HasCatchUpComplete;
            public long CatchUpCompleteTicks;
            public bool Published;
        }

        private readonly object _sync = new object();
        private readonly Func<long> _clockTicks;
        private readonly long _frequency;

        private long _pendingWorldOpenTicket;
        private double _pendingWorldOpenMs;
        private ActiveJoin _activeJoin;
        private long _highestTicket;
        private readonly Queue<PublishedJoinSample> _joinSamples = new Queue<PublishedJoinSample>(MaxJoinSamples);
        private int _publishedJoinCount;
        private int _abandonedJoinCount;
        private AbandonedJoinSample? _lastAbandonedJoin;

        private readonly Dictionary<Guid, long> _activeOps = new Dictionary<Guid, long>();
        private readonly LinkedList<Guid> _activeOpOrder = new LinkedList<Guid>();
        private readonly Dictionary<Guid, LinkedListNode<Guid>> _activeOpNodes = new Dictionary<Guid, LinkedListNode<Guid>>();

        private readonly Dictionary<Guid, long> _uncertainOps = new Dictionary<Guid, long>();
        private readonly LinkedList<Guid> _uncertainOpOrder = new LinkedList<Guid>();
        private readonly Dictionary<Guid, LinkedListNode<Guid>> _uncertainOpNodes = new Dictionary<Guid, LinkedListNode<Guid>>();

        private readonly Queue<double> _opLatenciesMs = new Queue<double>(MaxOperationSamples);
        private readonly Queue<double> _recoveredOpLatenciesMs = new Queue<double>(MaxOperationSamples);
        private int _appliedOps;
        private int _recoveredOps;
        private int _conflictOps;
        private int _rejectedOps;
        private int _lostOrUncertainOps;

        public ClientAcceptanceTelemetry()
            : this(Stopwatch.GetTimestamp, Stopwatch.Frequency)
        {
        }

        internal ClientAcceptanceTelemetry(Func<long> clockTicks, long frequency)
        {
            _clockTicks = clockTicks ?? Stopwatch.GetTimestamp;
            _frequency = frequency > 0L ? frequency : Stopwatch.Frequency;
        }

        internal void RecordPendingWorldOpenMs(long joinTicket, double worldOpenMs)
        {
            if (joinTicket <= 0L || double.IsNaN(worldOpenMs) || double.IsInfinity(worldOpenMs) || worldOpenMs < 0.0)
                return;
            lock (_sync)
            {
                if (joinTicket < _highestTicket || joinTicket < _pendingWorldOpenTicket)
                    return;
                if (joinTicket == _highestTicket)
                {
                    if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published)
                        return;
                    _activeJoin.WorldOpenMs = worldOpenMs;
                    _activeJoin.IsEmbedded = true;
                    return;
                }
                _pendingWorldOpenTicket = joinTicket;
                _pendingWorldOpenMs = worldOpenMs;
            }
        }

        internal void BeginJoinAttempt(long joinTicket, bool isEmbedded, bool isReconnect)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (joinTicket <= _highestTicket) return;
                long now = _clockTicks();
                if (_activeJoin != null && !_activeJoin.Published)
                    RecordAbandonedJoinLocked(_activeJoin, now);
                _highestTicket = joinTicket;
                bool matchedPendingOpen = _pendingWorldOpenTicket == joinTicket;
                double openMs = matchedPendingOpen ? _pendingWorldOpenMs : 0.0;
                if (_pendingWorldOpenTicket <= joinTicket)
                {
                    _pendingWorldOpenTicket = 0L;
                    _pendingWorldOpenMs = 0.0;
                }
                _activeJoin = new ActiveJoin
                {
                    Ticket = joinTicket,
                    IsEmbedded = isEmbedded || matchedPendingOpen,
                    IsReconnect = isReconnect,
                    WorldOpenMs = openMs,
                    ConnectTicks = now,
                };
            }
        }

        internal void MarkJoinReconnect(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                _activeJoin.IsReconnect = true;
            }
        }

        internal void MarkHandshakeAck(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (!_activeJoin.HasHandshakeAck)
                {
                    _activeJoin.HasHandshakeAck = true;
                    _activeJoin.HandshakeAckTicks = _clockTicks();
                }
            }
        }

        internal void MarkSpawnChoiceStarted(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (!_activeJoin.InSpawnChoice)
                {
                    _activeJoin.InSpawnChoice = true;
                    _activeJoin.SpawnChoiceStartTicks = _clockTicks();
                }
            }
        }

        internal void MarkSpawnChoiceSelected(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (_activeJoin.InSpawnChoice)
                {
                    long delta = _clockTicks() - _activeJoin.SpawnChoiceStartTicks;
                    if (delta > 0L) _activeJoin.AccumulatedSpawnChoiceTicks += delta;
                    _activeJoin.InSpawnChoice = false;
                }
            }
        }

        internal void MarkBootstrapReady(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (!_activeJoin.HasBootstrapReady)
                {
                    long now = _clockTicks();
                    if (_activeJoin.InSpawnChoice)
                    {
                        long delta = now - _activeJoin.SpawnChoiceStartTicks;
                        if (delta > 0L) _activeJoin.AccumulatedSpawnChoiceTicks += delta;
                        _activeJoin.InSpawnChoice = false;
                    }
                    _activeJoin.HasBootstrapReady = true;
                    _activeJoin.BootstrapReadyTicks = now;
                }
            }
        }

        internal void MarkSceneLoadStarted(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (!_activeJoin.HasSceneLoadStart)
                {
                    _activeJoin.HasSceneLoadStart = true;
                    _activeJoin.SceneLoadStartTicks = _clockTicks();
                }
            }
        }

        internal void MarkSceneLoaded(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (!_activeJoin.HasSceneLoaded)
                {
                    _activeJoin.HasSceneLoaded = true;
                    _activeJoin.SceneLoadedTicks = _clockTicks();
                }
            }
        }

        internal void MarkCatchUpComplete(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                if (!_activeJoin.HasCatchUpComplete)
                {
                    _activeJoin.HasCatchUpComplete = true;
                    _activeJoin.CatchUpCompleteTicks = _clockTicks();
                }
            }
        }

        private static long ClampMonotonic(long value, long min, long max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static void ComputeJoinStageTicks(
            ActiveJoin join,
            long now,
            bool abandoned,
            out long totalTicks,
            out long handshakeTicks,
            out long spawnWaitTicks,
            out long bootstrapTicks,
            out long sceneLoadTicks,
            out long catchUpTicks,
            out string stage)
        {
            long connect = join.ConnectTicks;
            long end = now >= connect ? now : connect;
            totalTicks = end - connect;

            stage = join.HasCatchUpComplete ? "publish"
                : join.HasSceneLoaded ? "catchup"
                : join.HasSceneLoadStart ? "scene_loading"
                : join.HasBootstrapReady ? "spawn_grant"
                : join.InSpawnChoice ? "spawn_choice"
                : join.HasHandshakeAck ? "bootstrap"
                : "handshake";

            bool abandonedInHandshake = abandoned &&
                !join.HasHandshakeAck &&
                !join.HasBootstrapReady &&
                !join.InSpawnChoice &&
                join.AccumulatedSpawnChoiceTicks <= 0L &&
                !join.HasSceneLoadStart &&
                !join.HasSceneLoaded &&
                !join.HasCatchUpComplete;

            if (abandonedInHandshake)
            {
                handshakeTicks = totalTicks;
                spawnWaitTicks = 0L;
                bootstrapTicks = 0L;
                sceneLoadTicks = 0L;
                catchUpTicks = 0L;
                return;
            }

            // Normalize existing marks monotonically in stage order within [connect, end].
            long cursor = connect;
            long hs = connect;
            if (join.HasHandshakeAck)
            {
                hs = ClampMonotonic(join.HandshakeAckTicks, cursor, end);
                cursor = hs;
            }
            handshakeTicks = hs - connect;

            long? normBoot = null;
            if (join.HasBootstrapReady)
            {
                long v = ClampMonotonic(join.BootstrapReadyTicks, cursor, end);
                normBoot = v;
                cursor = v;
            }

            long? normSceneStart = null;
            if (join.HasSceneLoadStart)
            {
                long v = ClampMonotonic(join.SceneLoadStartTicks, cursor, end);
                normSceneStart = v;
                cursor = v;
            }

            long? normSceneEnd = null;
            if (join.HasSceneLoaded)
            {
                long v = ClampMonotonic(join.SceneLoadedTicks, cursor, end);
                normSceneEnd = v;
                cursor = v;
            }

            long? normCatchUpEnd = null;
            if (join.HasCatchUpComplete)
            {
                long v = ClampMonotonic(join.CatchUpCompleteTicks, cursor, end);
                normCatchUpEnd = v;
            }

            // When BootstrapReady is missing, bound spawn wait and abandoned bootstrap at the first
            // real later mark (sceneStart -> sceneEnd -> catchUpEnd -> end) so intervals never overlap.
            long preBootEnd = normBoot ?? normSceneStart ?? normSceneEnd ?? normCatchUpEnd ?? end;
            long preBootLimit = Math.Max(0L, preBootEnd - hs);
            long openSpawn = 0L;
            if (join.InSpawnChoice)
            {
                long spawnStart = ClampMonotonic(join.SpawnChoiceStartTicks, hs, preBootEnd);
                openSpawn = Math.Max(0L, preBootEnd - spawnStart);
            }
            long rawSpawn = Math.Max(0L, join.AccumulatedSpawnChoiceTicks) + openSpawn;
            spawnWaitTicks = Math.Min(preBootLimit, rawSpawn);
            bootstrapTicks = join.HasBootstrapReady || (abandoned && join.HasHandshakeAck)
                ? Math.Max(0L, preBootLimit - spawnWaitTicks)
                : 0L;

            long occupied = hs + spawnWaitTicks + bootstrapTicks;

            if (normSceneStart.HasValue)
            {
                long sceneStart = Math.Max(normSceneStart.Value, occupied);
                if (normSceneEnd.HasValue)
                {
                    long sceneEnd = Math.Max(normSceneEnd.Value, sceneStart);
                    sceneLoadTicks = sceneEnd - sceneStart;
                    occupied = sceneEnd;
                }
                else if (abandoned)
                {
                    long sceneEnd = normCatchUpEnd.HasValue ? Math.Max(normCatchUpEnd.Value, sceneStart) : end;
                    sceneLoadTicks = sceneEnd - sceneStart;
                    occupied = sceneEnd;
                }
                else
                {
                    sceneLoadTicks = 0L;
                    occupied = sceneStart;
                }
            }
            else
            {
                sceneLoadTicks = 0L;
                if (normSceneEnd.HasValue && normSceneEnd.Value > occupied)
                    occupied = normSceneEnd.Value;
            }

            if (normSceneEnd.HasValue)
            {
                long catchUpStart = Math.Max(normSceneEnd.Value, occupied);
                long catchUpEnd = normCatchUpEnd.HasValue ? Math.Max(normCatchUpEnd.Value, catchUpStart) : end;
                catchUpTicks = Math.Max(0L, catchUpEnd - catchUpStart);
            }
            else if (normCatchUpEnd.HasValue)
            {
                // Missing sceneEnd shifts the late catch-up start no earlier than the previously occupied boundary.
                long catchUpStart = occupied;
                long catchUpEnd = Math.Max(normCatchUpEnd.Value, catchUpStart);
                catchUpTicks = catchUpEnd - catchUpStart;
            }
            else
            {
                catchUpTicks = 0L;
            }
        }

        internal void MarkPublishedPlaying(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_activeJoin == null || _activeJoin.Ticket != joinTicket || _activeJoin.Published) return;
                long now = _clockTicks();
                _activeJoin.Published = true;

                ComputeJoinStageTicks(_activeJoin, now, abandoned: false,
                    out long totalTicks, out long handshakeTicks, out long spawnWaitTicks,
                    out long bootstrapTicks, out long sceneLoadTicks, out long catchUpTicks, out _);

                double totalMs = TelemetryPercentiles.TicksToMs(totalTicks, _frequency);
                double handshakeMs = TelemetryPercentiles.TicksToMs(handshakeTicks, _frequency);
                double spawnWaitMs = TelemetryPercentiles.TicksToMs(spawnWaitTicks, _frequency);
                double bootstrapMs = TelemetryPercentiles.TicksToMs(bootstrapTicks, _frequency);
                double sceneLoadMs = TelemetryPercentiles.TicksToMs(sceneLoadTicks, _frequency);
                double catchUpMs = TelemetryPercentiles.TicksToMs(catchUpTicks, _frequency);

                var sample = new PublishedJoinSample(
                    joinTicket, totalMs, _activeJoin.WorldOpenMs, handshakeMs, bootstrapMs, sceneLoadMs, catchUpMs,
                    _activeJoin.IsEmbedded, _activeJoin.IsReconnect, spawnWaitMs);
                TelemetryPercentiles.EnqueueBounded(_joinSamples, sample, MaxJoinSamples);
                _publishedJoinCount++;
            }
        }

        private void RecordAbandonedJoinLocked(ActiveJoin join, long now)
        {
            _abandonedJoinCount++;
            ComputeJoinStageTicks(join, now, abandoned: true,
                out long totalTicks, out long handshakeTicks, out long spawnWaitTicks,
                out long bootstrapTicks, out long sceneLoadTicks, out long catchUpTicks, out string stage);

            _lastAbandonedJoin = new AbandonedJoinSample(
                join.Ticket,
                stage,
                TelemetryPercentiles.TicksToMs(totalTicks, _frequency),
                TelemetryPercentiles.TicksToMs(handshakeTicks, _frequency),
                TelemetryPercentiles.TicksToMs(bootstrapTicks, _frequency),
                TelemetryPercentiles.TicksToMs(spawnWaitTicks, _frequency),
                TelemetryPercentiles.TicksToMs(sceneLoadTicks, _frequency),
                TelemetryPercentiles.TicksToMs(catchUpTicks, _frequency));
        }

        internal void AbandonJoinAttempt(long joinTicket)
        {
            if (joinTicket <= 0L) return;
            lock (_sync)
            {
                if (_pendingWorldOpenTicket == joinTicket)
                {
                    _pendingWorldOpenTicket = 0L;
                    _pendingWorldOpenMs = 0.0;
                }
                if (_activeJoin != null && _activeJoin.Ticket == joinTicket && !_activeJoin.Published)
                {
                    RecordAbandonedJoinLocked(_activeJoin, _clockTicks());
                    _activeJoin = null;
                }
            }
        }

        internal ClientJoinTelemetrySnapshot ReadJoinSnapshot()
        {
            lock (_sync)
            {
                int count = _joinSamples.Count;
                if (count == 0)
                    return new ClientJoinTelemetrySnapshot(_publishedJoinCount, _abandonedJoinCount, 0.0,
                        0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, Array.Empty<PublishedJoinSample>(),
                        0.0, _lastAbandonedJoin);

                PublishedJoinSample[] copy = _joinSamples.ToArray();
                var totals = new double[count];
                var opens = new double[count];
                var handshakes = new double[count];
                var boots = new double[count];
                var spawnWaits = new double[count];
                var scenes = new double[count];
                var catchUps = new double[count];
                for (int i = 0; i < count; i++)
                {
                    totals[i] = copy[i].TotalMs;
                    opens[i] = copy[i].WorldOpenMs;
                    handshakes[i] = copy[i].HandshakeMs;
                    boots[i] = copy[i].BootstrapMs;
                    spawnWaits[i] = copy[i].SpawnWaitMs;
                    scenes[i] = copy[i].SceneLoadMs;
                    catchUps[i] = copy[i].CatchUpMs;
                }
                Array.Sort(totals);
                Array.Sort(opens);
                Array.Sort(handshakes);
                Array.Sort(boots);
                Array.Sort(spawnWaits);
                Array.Sort(scenes);
                Array.Sort(catchUps);

                return new ClientJoinTelemetrySnapshot(
                    _publishedJoinCount,
                    _abandonedJoinCount,
                    copy[count - 1].TotalMs,
                    TelemetryPercentiles.NearestRank(totals, count, 50),
                    TelemetryPercentiles.NearestRank(totals, count, 95),
                    TelemetryPercentiles.NearestRank(totals, count, 99),
                    totals[count - 1],
                    TelemetryPercentiles.NearestRank(opens, count, 95),
                    TelemetryPercentiles.NearestRank(handshakes, count, 95),
                    TelemetryPercentiles.NearestRank(boots, count, 95),
                    TelemetryPercentiles.NearestRank(scenes, count, 95),
                    TelemetryPercentiles.NearestRank(catchUps, count, 95),
                    copy,
                    TelemetryPercentiles.NearestRank(spawnWaits, count, 95),
                    _lastAbandonedJoin);
            }
        }

        internal void BeginOperation(Guid requestGuid)
        {
            if (requestGuid == Guid.Empty) return;
            lock (_sync)
            {
                // Preserve first-request timestamp across retries and recovery checks.
                if (_activeOps.ContainsKey(requestGuid) || _uncertainOps.ContainsKey(requestGuid))
                    return;
                TrackBounded(_activeOps, _activeOpOrder, _activeOpNodes, requestGuid, _clockTicks(), MaxTrackedOperations);
            }
        }

        internal void MarkOperationUncertain(Guid requestGuid)
        {
            if (requestGuid == Guid.Empty) return;
            lock (_sync)
            {
                if (!RemoveTracked(_activeOps, _activeOpOrder, _activeOpNodes, requestGuid, out long startedAt))
                    return;
                _lostOrUncertainOps++;
                if (!_uncertainOps.ContainsKey(requestGuid))
                    TrackBounded(_uncertainOps, _uncertainOpOrder, _uncertainOpNodes, requestGuid, startedAt, MaxTrackedOperations);
            }
        }

        internal void MarkAllActiveOperationsUncertain()
        {
            lock (_sync)
            {
                if (_activeOps.Count == 0) return;
                for (LinkedListNode<Guid> node = _activeOpOrder.First; node != null; node = node.Next)
                {
                    Guid id = node.Value;
                    if (_activeOps.TryGetValue(id, out long startedAt))
                    {
                        _lostOrUncertainOps++;
                        if (!_uncertainOps.ContainsKey(id))
                            TrackBounded(_uncertainOps, _uncertainOpOrder, _uncertainOpNodes, id, startedAt, MaxTrackedOperations);
                    }
                }
                _activeOps.Clear();
                _activeOpOrder.Clear();
                _activeOpNodes.Clear();
            }
        }

        internal void CompleteOperation(Guid requestGuid, byte rawStatus)
        {
            ClientOperationOutcome outcome = Enum.IsDefined(typeof(ClientOperationOutcome), rawStatus)
                ? (ClientOperationOutcome)rawStatus
                : ClientOperationOutcome.UnknownOrArchived;
            CompleteOperation(requestGuid, outcome);
        }

        internal void CompleteOperation(Guid requestGuid, ClientOperationOutcome status)
        {
            if (requestGuid == Guid.Empty || status == ClientOperationOutcome.Pending) return;
            if (!Enum.IsDefined(typeof(ClientOperationOutcome), status))
                status = ClientOperationOutcome.UnknownOrArchived;

            lock (_sync)
            {
                if (status == ClientOperationOutcome.UnknownOrArchived)
                {
                    if (RemoveTracked(_activeOps, _activeOpOrder, _activeOpNodes, requestGuid, out long lostStart))
                    {
                        _lostOrUncertainOps++;
                        if (!_uncertainOps.ContainsKey(requestGuid))
                            TrackBounded(_uncertainOps, _uncertainOpOrder, _uncertainOpNodes, requestGuid, lostStart, MaxTrackedOperations);
                    }
                    return;
                }

                bool wasUncertain = false;
                if (!RemoveTracked(_activeOps, _activeOpOrder, _activeOpNodes, requestGuid, out long startedAt))
                {
                    if (!RemoveTracked(_uncertainOps, _uncertainOpOrder, _uncertainOpNodes, requestGuid, out startedAt))
                        return;
                    wasUncertain = true;
                }
                else
                {
                    RemoveTracked(_uncertainOps, _uncertainOpOrder, _uncertainOpNodes, requestGuid, out _);
                }

                double elapsedMs = TelemetryPercentiles.TicksToMs(_clockTicks() - startedAt, _frequency);
                TelemetryPercentiles.EnqueueBounded(_opLatenciesMs, elapsedMs, MaxOperationSamples);
                switch (status)
                {
                    case ClientOperationOutcome.Applied:
                        if (wasUncertain)
                        {
                            _recoveredOps++;
                            TelemetryPercentiles.EnqueueBounded(_recoveredOpLatenciesMs, elapsedMs, MaxOperationSamples);
                        }
                        else
                        {
                            _appliedOps++;
                        }
                        break;
                    case ClientOperationOutcome.DuplicateCached:
                        _recoveredOps++;
                        TelemetryPercentiles.EnqueueBounded(_recoveredOpLatenciesMs, elapsedMs, MaxOperationSamples);
                        break;
                    case ClientOperationOutcome.Conflict:
                        _conflictOps++;
                        break;
                    case ClientOperationOutcome.Rejected:
                        _rejectedOps++;
                        break;
                }
            }
        }

        internal ClientOperationTelemetrySnapshot ReadOperationSnapshot()
        {
            lock (_sync)
            {
                TelemetryPercentiles.Summarize(_opLatenciesMs, out double p50, out double p95, out double p99, out double max);
                TelemetryPercentiles.Summarize(_recoveredOpLatenciesMs, out _, out double recP95, out _, out _);
                return new ClientOperationTelemetrySnapshot(
                    _opLatenciesMs.Count,
                    _appliedOps,
                    _recoveredOps,
                    _conflictOps,
                    _rejectedOps,
                    _lostOrUncertainOps,
                    p50, p95, p99, max, recP95);
            }
        }

        private static void TrackBounded(Dictionary<Guid, long> map, LinkedList<Guid> order,
            Dictionary<Guid, LinkedListNode<Guid>> nodes, Guid id, long value, int maxCount)
        {
            if (nodes.TryGetValue(id, out LinkedListNode<Guid> existing))
            {
                order.Remove(existing);
                order.AddLast(existing);
                map[id] = value;
                return;
            }
            LinkedListNode<Guid> node = order.AddLast(id);
            nodes[id] = node;
            map[id] = value;
            while (map.Count > maxCount && order.First != null)
            {
                LinkedListNode<Guid> oldest = order.First;
                order.RemoveFirst();
                nodes.Remove(oldest.Value);
                map.Remove(oldest.Value);
            }
        }

        private static bool RemoveTracked(Dictionary<Guid, long> map, LinkedList<Guid> order,
            Dictionary<Guid, LinkedListNode<Guid>> nodes, Guid id, out long value)
        {
            if (!map.TryGetValue(id, out value))
                return false;
            map.Remove(id);
            if (nodes.TryGetValue(id, out LinkedListNode<Guid> node))
            {
                order.Remove(node);
                nodes.Remove(id);
            }
            return true;
        }
    }

    /// <summary>
    /// Monotonic Embedded Host tick duration, inter-tick interval, catch-up/skip, and
    /// Unity frame / load-pause telemetry (§4.3).
    /// </summary>
    internal sealed class EmbeddedTickCadenceTracker
    {
        internal const int MaxSamples = 512;
        internal const double LoadPauseThresholdMs = 250.0;

        private readonly object _sync = new object();
        private readonly Func<long> _clockTicks;
        private readonly long _frequency;

        private bool _hasLastTickBatch;
        private long _lastTickBatchTimestamp;
        private long _tickBatches;
        private long _coreTicksTotal;
        private long _catchUpBatches;
        private long _skippedTicks;
        private long _loadPauseCount;

        private readonly Queue<double> _coreDurationsMs = new Queue<double>(MaxSamples);
        private readonly Queue<double> _intervalsMs = new Queue<double>(MaxSamples);
        private readonly Queue<double> _unityFramesMs = new Queue<double>(MaxSamples);

        public EmbeddedTickCadenceTracker()
            : this(Stopwatch.GetTimestamp, Stopwatch.Frequency)
        {
        }

        internal EmbeddedTickCadenceTracker(Func<long> clockTicks, long frequency)
        {
            _clockTicks = clockTicks ?? Stopwatch.GetTimestamp;
            _frequency = frequency > 0L ? frequency : Stopwatch.Frequency;
        }

        internal void Reset()
        {
            lock (_sync)
            {
                _hasLastTickBatch = false;
                _lastTickBatchTimestamp = 0L;
                _tickBatches = 0L;
                _coreTicksTotal = 0L;
                _catchUpBatches = 0L;
                _skippedTicks = 0L;
                _loadPauseCount = 0L;
                _coreDurationsMs.Clear();
                _intervalsMs.Clear();
                _unityFramesMs.Clear();
            }
        }

        internal void RecordRealtimeCall(long startTimestamp, long endTimestamp, int stepsExecuted,
            int droppedSteps, double unityFrameMs, bool isLoading)
        {
            double coreMs = TelemetryPercentiles.TicksToMs(endTimestamp - startTimestamp, _frequency);
            bool validFrame = !double.IsNaN(unityFrameMs) && !double.IsInfinity(unityFrameMs) && unityFrameMs >= 0.0;
            lock (_sync)
            {
                if (validFrame)
                {
                    TelemetryPercentiles.EnqueueBounded(_unityFramesMs, unityFrameMs, MaxSamples);
                    if (isLoading && unityFrameMs >= LoadPauseThresholdMs)
                        _loadPauseCount++;
                }

                if (droppedSteps > 0)
                    _skippedTicks += droppedSteps;

                if (stepsExecuted <= 0)
                    return;

                if (_hasLastTickBatch && startTimestamp > _lastTickBatchTimestamp)
                {
                    double intervalMs = TelemetryPercentiles.TicksToMs(startTimestamp - _lastTickBatchTimestamp, _frequency);
                    TelemetryPercentiles.EnqueueBounded(_intervalsMs, intervalMs, MaxSamples);
                }
                _hasLastTickBatch = true;
                _lastTickBatchTimestamp = startTimestamp;

                _tickBatches++;
                _coreTicksTotal += stepsExecuted;
                if (stepsExecuted > 1)
                    _catchUpBatches++;
                TelemetryPercentiles.EnqueueBounded(_coreDurationsMs, coreMs, MaxSamples);
            }
        }

        internal EmbeddedTickCadenceSnapshot ReadSnapshot()
        {
            lock (_sync)
            {
                TelemetryPercentiles.Summarize(_coreDurationsMs, out double c50, out double c95, out double c99, out double cMax);
                TelemetryPercentiles.Summarize(_intervalsMs, out double i50, out double i95, out double i99, out double iMax);
                TelemetryPercentiles.Summarize(_unityFramesMs, out double f50, out double f95, out double f99, out double fMax);
                return new EmbeddedTickCadenceSnapshot(
                    _tickBatches, _coreTicksTotal, _catchUpBatches, _skippedTicks, _loadPauseCount,
                    c50, c95, c99, cMax,
                    i50, i95, i99, iMax,
                    f50, f95, f99, fMax);
            }
        }
    }
}
