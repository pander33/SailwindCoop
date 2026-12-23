using System;
using System.Collections.Generic;
using System.Diagnostics;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Single-writer counters read on the world thread. No per-tick allocation or I/O.
    internal sealed class ServerPerformance
    {
        private long _tickCount, _overBudget, _deadlineResets, _checkpointCount;
        private double _maxTickMs, _maxDelayMs, _maxPollGapMs, _maxCheckpointMs, _lastCheckpointBlockedMs, _maxCheckpointBlockedMs;
        private double _snapshotMs, _writeMs, _verifyMs, _pruneMs, _lastCheckpointMs;
        private readonly long[] _joinRejects = new long[byte.MaxValue + 1];
        private long _joinDeadlineCount, _scopedResnapshotCount;
        private readonly Dictionary<string, long> _scopedResnapshotsByCause = new Dictionary<string, long>(StringComparer.Ordinal);

        internal void RecordJoinReject(RejectReason reason, bool deadline)
        {
            if (reason == RejectReason.None) return;
            _joinRejects[(byte)reason]++;
            if (deadline) _joinDeadlineCount++;
        }

        // All callers pass fixed, low-cardinality site identifiers, never peer/error text.
        internal void RecordScopedResnapshot(string cause)
        {
            _scopedResnapshotCount++;
            _scopedResnapshotsByCause.TryGetValue(cause, out long count);
            _scopedResnapshotsByCause[cause] = count + 1;
        }
        private bool _adminBaseline;
        private const int TickWindow = 1024;
        private readonly double[] _recentMs = new double[TickWindow];
        private readonly double[] _sortedMs = new double[TickWindow];

        private const int ConnectToPlayingWindow = 256;
        private long _connectToPlayingCount;
        private double _maxConnectToPlayingMs;
        private readonly double[] _recentConnectToPlayingMs = new double[ConnectToPlayingWindow];
        private readonly double[] _sortedConnectToPlayingMs = new double[ConnectToPlayingWindow];

#if HEADLESS_SERVER
        internal Func<long> ConnectionTimestampForTest { get; set; }
#endif

        internal long ConnectionTimestamp()
        {
#if HEADLESS_SERVER
            if (ConnectionTimestampForTest != null) return ConnectionTimestampForTest();
#endif
            return Stopwatch.GetTimestamp();
        }

        private static double Ms(long elapsedTicks) => elapsedTicks * (1000.0 / Stopwatch.Frequency);

        internal void RecordConnectToPlaying(long connectedTimestamp, long playingTimestamp)
        {
            long ticks = unchecked(playingTimestamp - connectedTimestamp);
            if (playingTimestamp < connectedTimestamp || ticks < 0) return;
            double elapsed = Ms(ticks);
            _recentConnectToPlayingMs[(int)(_connectToPlayingCount % ConnectToPlayingWindow)] = elapsed;
            _connectToPlayingCount++;
            _maxConnectToPlayingMs = Math.Max(_maxConnectToPlayingMs, elapsed);
        }

        internal void RecordPollGap(long elapsedTicks)
        {
            _maxPollGapMs = Math.Max(_maxPollGapMs, Ms(elapsedTicks));
        }

        internal void RecordTick(long elapsedTicks, double budgetMs, double delayMs, bool deadlineReset)
        {
            double elapsed = Ms(elapsedTicks);
            _recentMs[(int)(_tickCount % TickWindow)] = elapsed;
            _tickCount++;
            if (elapsed > budgetMs) _overBudget++;
            if (deadlineReset) _deadlineResets++;
            _maxTickMs = Math.Max(_maxTickMs, elapsed);
            _maxDelayMs = Math.Max(_maxDelayMs, delayMs);
        }

        internal void RecordCheckpoint(long start, long snapshotDone, long written, long done,
            long verifyTicks, bool adminBaseline)
        {
            _checkpointCount++;
            _snapshotMs = Ms(snapshotDone - start);
            _verifyMs = Ms(verifyTicks);
            _writeMs = Ms(Math.Max(0, written - snapshotDone - verifyTicks));
            _pruneMs = Ms(done - written);
            _lastCheckpointMs = Ms(done - start);
            _maxCheckpointMs = Math.Max(_maxCheckpointMs, _lastCheckpointMs);
            _adminBaseline = adminBaseline;
        }

        // How long the world itself stood still. A periodic save is written while the world runs.
        internal void RecordCheckpointBlocked(long ticks)
        {
            _lastCheckpointBlockedMs = Ms(ticks);
            _maxCheckpointBlockedMs = Math.Max(_maxCheckpointBlockedMs, _lastCheckpointBlockedMs);
        }

        internal Dictionary<string, object> ToStatus()
        {
            // Nearest rank over the last 1024 completed ticks. No sorting,
            // allocation or percentile estimation on the simulation hot path.
            int count = (int)Math.Min(_tickCount, TickWindow);
            Array.Copy(_recentMs, _sortedMs, count);
            Array.Sort(_sortedMs, 0, count);
            var status = LifetimeStatus();
            var rejects = new Dictionary<string, long>(StringComparer.Ordinal);
            for (int i = 1; i < _joinRejects.Length; i++)
                if (_joinRejects[i] != 0)
                    rejects[((RejectReason)i).ToString()] = _joinRejects[i];
            status["joinRejectsByReason"] = rejects;
            status["joinLoadDeadlineCount"] = _joinDeadlineCount;
            status["scopedResnapshotCount"] = _scopedResnapshotCount;
            status["scopedResnapshotsByCause"] = new Dictionary<string, long>(_scopedResnapshotsByCause, StringComparer.Ordinal);
            status["tickWindowCapacity"] = TickWindow;
            status["tickWindowCount"] = count;
            status["tickP50Ms"] = Percentile(_sortedMs, count, 50);
            status["tickP95Ms"] = Percentile(_sortedMs, count, 95);
            status["tickP99Ms"] = Percentile(_sortedMs, count, 99);

            // Only completed transport admissions. No sessions, peer names,
            // endpoints or partial handshakes are retained in this window.
            int joins = (int)Math.Min(_connectToPlayingCount, ConnectToPlayingWindow);
            Array.Copy(_recentConnectToPlayingMs, _sortedConnectToPlayingMs, joins);
            Array.Sort(_sortedConnectToPlayingMs, 0, joins);
            status["connectToPlayingCount"] = _connectToPlayingCount;
            status["connectToPlayingWindowCapacity"] = ConnectToPlayingWindow;
            status["connectToPlayingWindowCount"] = joins;
            status["connectToPlayingP50Ms"] = Percentile(_sortedConnectToPlayingMs, joins, 50);
            status["connectToPlayingP95Ms"] = Percentile(_sortedConnectToPlayingMs, joins, 95);
            status["connectToPlayingP99Ms"] = Percentile(_sortedConnectToPlayingMs, joins, 99);
            status["maxConnectToPlayingMs"] = _maxConnectToPlayingMs;
            return status;
        }

        private static double Percentile(double[] sorted, int count, int p) =>
            count == 0 ? 0d : sorted[(count * p + 99) / 100 - 1];

        private Dictionary<string, object> LifetimeStatus() => new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "tickCount", _tickCount },
            { "ticksOverBudget", _overBudget },
            { "tickDeadlineResets", _deadlineResets },
            { "maxTickMs", _maxTickMs },
            { "maxStartDelayMs", _maxDelayMs },
            { "maxNetworkPollGapMs", _maxPollGapMs },
            { "checkpointCount", _checkpointCount },
            { "maxCheckpointMs", _maxCheckpointMs },
            { "lastCheckpointMs", _lastCheckpointMs },
            { "lastCheckpointBlockedMs", _lastCheckpointBlockedMs },
            { "maxCheckpointBlockedMs", _maxCheckpointBlockedMs },
            { "lastCheckpointAdminBaseline", _adminBaseline },
            { "lastSnapshotMs", _snapshotMs },
            // Excludes checking the old generation, includes serialization and publication.
            { "lastWriteMs", _writeMs },
            { "lastVerifyPreviousMs", _verifyMs },
            { "lastPruneMs", _pruneMs },
        };
    }
}
