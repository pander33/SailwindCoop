using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SailwindCoop.WorldServer
{
    // Single-writer counters read on the world thread. No per-tick allocation or I/O.
    internal sealed class ServerPerformance
    {
        private long _tickCount, _overBudget, _deadlineResets, _checkpointCount;
        private double _maxTickMs, _maxDelayMs, _maxPollGapMs, _maxCheckpointMs;
        private double _snapshotMs, _writeMs, _verifyMs, _pruneMs;
        private bool _adminBaseline;
        private const int TickWindow = 1024;
        private readonly double[] _recentMs = new double[TickWindow];
        private readonly double[] _sortedMs = new double[TickWindow];

        private static double Ms(long elapsedTicks) => elapsedTicks * (1000.0 / Stopwatch.Frequency);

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
            _writeMs = Ms(written - snapshotDone - verifyTicks);
            _pruneMs = Ms(done - written);
            _maxCheckpointMs = Math.Max(_maxCheckpointMs, Ms(done - start));
            _adminBaseline = adminBaseline;
        }

        internal Dictionary<string, object> ToStatus()
        {
            // Nearest rank over the last 1024 completed ticks. No sorting,
            // allocation or percentile estimation on the simulation hot path.
            int count = (int)Math.Min(_tickCount, TickWindow);
            Array.Copy(_recentMs, _sortedMs, count);
            Array.Sort(_sortedMs, 0, count);
            double Percentile(int p) => count == 0 ? 0d : _sortedMs[(count * p + 99) / 100 - 1];
            var status = LifetimeStatus();
            status["tickWindowCapacity"] = TickWindow;
            status["tickWindowCount"] = count;
            status["tickP50Ms"] = Percentile(50);
            status["tickP95Ms"] = Percentile(95);
            status["tickP99Ms"] = Percentile(99);
            return status;
        }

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
            { "lastCheckpointAdminBaseline", _adminBaseline },
            { "lastSnapshotMs", _snapshotMs },
            // Excludes checking the old generation, includes serialization and publication.
            { "lastWriteMs", _writeMs },
            { "lastVerifyPreviousMs", _verifyMs },
            { "lastPruneMs", _pruneMs },
        };
    }
}
