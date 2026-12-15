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

        private static double Ms(long elapsedTicks) => elapsedTicks * (1000.0 / Stopwatch.Frequency);

        internal void RecordPollGap(long elapsedTicks)
        {
            _maxPollGapMs = Math.Max(_maxPollGapMs, Ms(elapsedTicks));
        }

        internal void RecordTick(long elapsedTicks, double budgetMs, double delayMs, bool deadlineReset)
        {
            _tickCount++;
            double elapsed = Ms(elapsedTicks);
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

        internal Dictionary<string, object> ToStatus() => new Dictionary<string, object>(StringComparer.Ordinal)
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
