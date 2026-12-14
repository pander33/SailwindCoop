using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Authoritative single-thread scheduler for tick-aligned timers and safe marshaling
    /// from background tasks (HTTP, DB, webhooks) onto the WorldServer tick thread.
    /// </summary>
    public sealed class ServerScheduler
    {
        public const int MaxQueuedMainThreadActions = 4096;
        public const int MaxActionsPerPump = 256;

        private sealed class QueuedAction
        {
            public Action Callback;
            public string OwnerKey;
            public Action<Exception> FaultHandler;
        }

        private sealed class ScheduledJob : IDisposable
        {
            public Action Callback;
            public Action<double> DeltaCallback;
            public long NextRunMs;
            public long LastRunMs;
            public long IntervalMs;
            public string OwnerKey;
            public Action<Exception> FaultHandler;
            public volatile bool Cancelled;

            public void Dispose()
            {
                Cancelled = true;
            }
        }

        private readonly ConcurrentQueue<QueuedAction> _mainQueue = new ConcurrentQueue<QueuedAction>();
        private readonly List<ScheduledJob> _jobs = new List<ScheduledJob>();
        private readonly HashSet<string> _cancelledOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<long> _clockProvider;
        private readonly Action<string> _log;
        private int _queuedCount;
        private long _lastPumpMs;
        private int _ownerThreadId = -1;

        public ServerScheduler(Action<string> log = null, Func<long> clockProvider = null)
        {
            _log = log;
            _clockProvider = clockProvider;
        }

        private long CurrentClockMs()
        {
            if (_lastPumpMs > 0L) return _lastPumpMs;
            return _clockProvider != null ? _clockProvider() : 0L;
        }

        public int ServerThreadId => Volatile.Read(ref _ownerThreadId);

        public void BindCurrentThreadAsServerThread()
        {
            Volatile.Write(ref _ownerThreadId, Environment.CurrentManagedThreadId);
        }

        public void AssertServerThread(string operationName = null)
        {
            int bound = Volatile.Read(ref _ownerThreadId);
            if (bound >= 0 && Environment.CurrentManagedThreadId != bound)
            {
                throw new InvalidOperationException(
                    (string.IsNullOrEmpty(operationName) ? "Server mutation" : operationName) +
                    " must run on the authoritative server tick thread. Use Scheduler.EnqueueMainThread(...).");
            }
        }

        public bool EnqueueMainThread(Action callback, string ownerKey = null, Action<Exception> faultHandler = null)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            int next = Interlocked.Increment(ref _queuedCount);
            if (next > MaxQueuedMainThreadActions)
            {
                Interlocked.Decrement(ref _queuedCount);
                _log?.Invoke("[Scheduler] Main-thread queue full (" + MaxQueuedMainThreadActions + "); dropped action" +
                    (string.IsNullOrEmpty(ownerKey) ? "" : (" from " + ownerKey)));
                return false;
            }
            _mainQueue.Enqueue(new QueuedAction
            {
                Callback = callback,
                OwnerKey = ownerKey ?? "",
                FaultHandler = faultHandler,
            });
            return true;
        }

        public IDisposable RunAfter(long delayMs, Action callback, string ownerKey = null, Action<Exception> faultHandler = null)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            AssertServerThread(nameof(RunAfter));
            long safeDelay = Math.Max(0L, delayMs);
            long now = CurrentClockMs();
            var job = new ScheduledJob
            {
                Callback = callback,
                NextRunMs = now + safeDelay,
                IntervalMs = 0L,
                OwnerKey = ownerKey ?? "",
                FaultHandler = faultHandler,
            };
            _jobs.Add(job);
            return job;
        }

        public IDisposable RunEvery(long intervalMs, Action callback, string ownerKey = null, Action<Exception> faultHandler = null)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            AssertServerThread(nameof(RunEvery));
            long safeInterval = Math.Max(15L, intervalMs);
            long now = CurrentClockMs();
            var job = new ScheduledJob
            {
                Callback = callback,
                NextRunMs = now + safeInterval,
                LastRunMs = now,
                IntervalMs = safeInterval,
                OwnerKey = ownerKey ?? "",
                FaultHandler = faultHandler,
            };
            _jobs.Add(job);
            return job;
        }

        public IDisposable RunEvery(long intervalMs, Action<double> callbackWithDeltaSeconds, string ownerKey = null, Action<Exception> faultHandler = null)
        {
            if (callbackWithDeltaSeconds == null) throw new ArgumentNullException(nameof(callbackWithDeltaSeconds));
            AssertServerThread(nameof(RunEvery));
            long safeInterval = Math.Max(15L, intervalMs);
            long now = CurrentClockMs();
            var job = new ScheduledJob
            {
                DeltaCallback = callbackWithDeltaSeconds,
                NextRunMs = now + safeInterval,
                LastRunMs = now,
                IntervalMs = safeInterval,
                OwnerKey = ownerKey ?? "",
                FaultHandler = faultHandler,
            };
            _jobs.Add(job);
            return job;
        }

        public void CancelOwner(string ownerKey)
        {
            if (string.IsNullOrEmpty(ownerKey)) return;
            _cancelledOwners.Add(ownerKey);
            for (int i = _jobs.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_jobs[i].OwnerKey, ownerKey, StringComparison.OrdinalIgnoreCase))
                {
                    _jobs[i].Cancelled = true;
                    _jobs.RemoveAt(i);
                }
            }
        }

        public void ClearOwnerCancellation(string ownerKey)
        {
            if (!string.IsNullOrEmpty(ownerKey))
                _cancelledOwners.Remove(ownerKey);
        }

        public void Pump(long nowMs)
        {
            BindCurrentThreadAsServerThread();
            _lastPumpMs = nowMs;

            int processed = 0;
            while (processed < MaxActionsPerPump && _mainQueue.TryDequeue(out QueuedAction item))
            {
                Interlocked.Decrement(ref _queuedCount);
                processed++;
                if (!string.IsNullOrEmpty(item.OwnerKey) && _cancelledOwners.Contains(item.OwnerKey))
                    continue;
                InvokeSafe(item.Callback, item.OwnerKey, item.FaultHandler, "EnqueueMainThread");
            }

            if (_jobs.Count == 0) return;
            ScheduledJob[] snapshot = _jobs.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                ScheduledJob job = snapshot[i];
                if (job.Cancelled) continue;
                if (nowMs < job.NextRunMs) continue;

                double dtSec = job.LastRunMs > 0L
                    ? Math.Max(0.0, Math.Min(1.0, (nowMs - job.LastRunMs) / 1000.0))
                    : (job.IntervalMs > 0L ? Math.Min(1.0, job.IntervalMs / 1000.0) : 0.0);
                job.LastRunMs = nowMs;

                if (job.IntervalMs > 0L)
                    job.NextRunMs = nowMs + job.IntervalMs;
                else
                    job.Cancelled = true;

                if (job.DeltaCallback != null)
                    InvokeSafe(() => job.DeltaCallback(dtSec), job.OwnerKey, job.FaultHandler, "ScheduledJob");
                else
                    InvokeSafe(job.Callback, job.OwnerKey, job.FaultHandler, "ScheduledJob");
            }

            for (int i = _jobs.Count - 1; i >= 0; i--)
            {
                if (_jobs[i].Cancelled)
                    _jobs.RemoveAt(i);
            }
        }

        private void InvokeSafe(Action callback, string ownerKey, Action<Exception> faultHandler, string source)
        {
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                if (faultHandler != null)
                {
                    try { faultHandler(ex); } catch { }
                }
                else
                {
                    _log?.Invoke("[Scheduler] Unhandled exception in " + source +
                        (string.IsNullOrEmpty(ownerKey) ? "" : (" (" + ownerKey + ")")) + ": " + ex.Message);
                }
            }
        }
    }
}
