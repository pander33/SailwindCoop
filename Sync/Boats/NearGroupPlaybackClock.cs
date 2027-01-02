using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Computes one shared monotonic presentation tick R for all active near slaved vessels
    /// and the follower's Crest ocean surface so hulls and waves render at the same simulation instant.
    /// Pure C# (zero Unity scene dependencies) for direct RuntimeSmoke verification.
    /// </summary>
    internal sealed class NearGroupPlaybackClock
    {
        internal const double StreamFreshnessLimitMs = 1000.0;
        internal const double MaxAutomaticDelayMs = 900.0;
        internal const double MaxNonLocalExcessDelayMs = 100.0;
        internal const double MaxSlewDriftMs = 1500.0;

        internal struct StreamSample
        {
            internal bool IsLocal;
            internal bool IsFresh;
            internal bool IsIdle;
            internal double DelayMs;
        }

        private readonly PlayerPlaybackClock _clock = new PlayerPlaybackClock();

        internal bool HasRenderTick { get; private set; }
        internal double RenderTick { get; private set; }
        internal double TargetDelayMs { get; private set; }
        internal int ActiveStreamCount { get; private set; }
        internal int ExcludedStreamCount { get; private set; }

        internal double ComputeTargetDelayMs(float minDelayMs, IList<StreamSample> streams,
            out int activeCount, out int excludedCount)
        {
            double floor = minDelayMs > 0f && !float.IsNaN(minDelayMs) && !float.IsInfinity(minDelayMs)
                ? Math.Min(MaxAutomaticDelayMs, minDelayMs)
                : 0.0;
            activeCount = 0;
            excludedCount = 0;
            if (streams == null || streams.Count == 0) return floor;

            bool hasFreshActiveLocal = false;
            double localActiveDelay = floor;
            bool hasFreshIdleLocal = false;
            double localIdleDelay = floor;
            int freshActiveCount = 0;

            for (int i = 0; i < streams.Count; i++)
            {
                StreamSample s = streams[i];
                if (!s.IsFresh)
                {
                    excludedCount++;
                    continue;
                }
                double d = ClampDelay(s.DelayMs, floor);
                if (!s.IsIdle)
                {
                    freshActiveCount++;
                    if (s.IsLocal)
                    {
                        hasFreshActiveLocal = true;
                        if (d > localActiveDelay) localActiveDelay = d;
                    }
                }
                else if (s.IsLocal)
                {
                    hasFreshIdleLocal = true;
                    if (d > localIdleDelay) localIdleDelay = d;
                }
            }

            if (freshActiveCount > 0)
            {
                activeCount = freshActiveCount;
                double delay = hasFreshActiveLocal ? localActiveDelay : floor;
                double nonLocalCap = hasFreshActiveLocal
                    ? Math.Min(MaxAutomaticDelayMs, localActiveDelay + MaxNonLocalExcessDelayMs)
                    : MaxAutomaticDelayMs;
                for (int i = 0; i < streams.Count; i++)
                {
                    StreamSample s = streams[i];
                    if (!s.IsFresh || s.IsIdle) continue;
                    double d = ClampDelay(s.DelayMs, floor);
                    if (!s.IsLocal && d > nonLocalCap)
                    {
                        excludedCount++;
                        d = nonLocalCap;
                    }
                    if (d > delay) delay = d;
                }
                return delay;
            }

            if (hasFreshIdleLocal) return localIdleDelay;
            return floor;
        }

        internal double Advance(double serverNow, double localNow, float minDelayMs, IList<StreamSample> streams)
        {
            double delay = ComputeTargetDelayMs(minDelayMs, streams, out int active, out int excluded);
            ActiveStreamCount = active;
            ExcludedStreamCount = excluded;
            TargetDelayMs = delay;
            double target = serverNow - delay;
            if (HasRenderTick && Math.Abs(target - RenderTick) > MaxSlewDriftMs)
                _clock.Reset(preservePosition: false);
            RenderTick = _clock.AdvanceTowardsExact(target, localNow);
            HasRenderTick = true;
            return RenderTick;
        }

        internal void OnPauseResume(double localNow)
        {
            // World pause freezes R while ServerTick keeps advancing. Re-anchor cleanly
            // on resume so boats and Crest waves share the fresh post-pause tick immediately.
            _clock.Reset(preservePosition: false);
            HasRenderTick = false;
        }

        internal bool TryPeekTick(double localNow, out double renderTick) =>
            _clock.TryPeekTick(localNow, out renderTick);

        internal void Reset(bool preservePosition = false)
        {
            _clock.Reset(preservePosition);
            if (!preservePosition)
            {
                HasRenderTick = false;
                RenderTick = 0.0;
            }
            TargetDelayMs = 0.0;
            ActiveStreamCount = 0;
            ExcludedStreamCount = 0;
        }

        private static double ClampDelay(double delay, double floor)
        {
            if (double.IsNaN(delay) || double.IsInfinity(delay) || delay < floor) return floor;
            return delay > MaxAutomaticDelayMs ? MaxAutomaticDelayMs : delay;
        }
    }
}
