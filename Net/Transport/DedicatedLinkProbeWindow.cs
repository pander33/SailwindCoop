namespace SailwindCoop.Net
{
    internal readonly struct DedicatedProbeStatus
    {
        internal readonly int Checked;
        internal readonly int Unanswered;
        internal readonly bool Degraded;

        internal DedicatedProbeStatus(int checkedCount, int unanswered, bool degraded)
        {
            Checked = checkedCount;
            Unanswered = unanswered;
            Degraded = degraded;
        }
    }

    /// <summary>
    /// Measures timely round-trip replies, not dropped UDP datagrams. The client
    /// feeds only its existing periodic TimeSync traffic after joining. All times
    /// are monotonic local milliseconds; nothing in this window affects NetClock.
    /// </summary>
    internal sealed class DedicatedLinkProbeWindow
    {
        private const long WarmupMs = 3000;
        private const long ReplyDeadlineMs = 2500;
        private const long MaxPollGapMs = 1000;
        private const long ResultLifetimeMs = 20000;
        private const int PendingCapacity = 8;
        private const int ResultCapacity = 12;
        private const int WarnUnanswered = 3;
        private const int ClearUnanswered = 1;

        private struct Probe
        {
            internal long Stamp;
            internal bool Answered;
        }

        private struct Result
        {
            internal long CompletedAt;
            internal bool Unanswered;
        }

        private readonly Probe[] _pending = new Probe[PendingCapacity];
        private readonly Result[] _results = new Result[ResultCapacity];
        private int _pendingFirst, _pendingCount, _resultFirst, _resultCount, _unanswered;
        private long _joinTicket, _startedAt, _lastPollAt, _lastQueuedStamp;
        private ulong _sessionId;
        private bool _degraded;

        internal DedicatedProbeStatus Status => new DedicatedProbeStatus(_resultCount, _unanswered, _degraded);

        internal void BeginPoll(long now, long joinTicket, ulong sessionId, bool eligible)
        {
            if (!eligible || joinTicket <= 0 || sessionId == 0)
            {
                if (_sessionId != 0) Reset();
                return;
            }

            // Before polling replies, discard windows spanning a local frame stall.
            // Queued events on the resumed frame do not prove the network was down.
            if (_joinTicket != joinTicket || _sessionId != sessionId || !WithinPoll(now))
            {
                Reset();
                _joinTicket = joinTicket;
                _sessionId = sessionId;
                _startedAt = now;
            }
            _lastPollAt = now;

            while (_resultCount > 0 && now - _results[_resultFirst].CompletedAt >= ResultLifetimeMs)
                RemoveOldestResult();
            while (_pendingCount > 0 && now - _pending[_pendingFirst].Stamp >= ReplyDeadlineMs)
            {
                Probe probe = _pending[_pendingFirst];
                _pendingFirst = (_pendingFirst + 1) % PendingCapacity;
                _pendingCount--;
                AddResult(probe.Stamp + ReplyDeadlineMs, !probe.Answered);
            }

            if (_resultCount < ResultCapacity || _unanswered <= ClearUnanswered)
                _degraded = false;
            else if (_unanswered >= WarnUnanswered)
                _degraded = true;
        }

        // Register once after handing the check to the current peer's send path.
        // Echo stamps are the same monotonic times used by NetClock.
        internal bool RecordQueued(long joinTicket, ulong sessionId, long stamp)
        {
            if (!IsCurrent(joinTicket, sessionId, stamp) || stamp - _startedAt < WarmupMs ||
                stamp <= _lastQueuedStamp || _pendingCount >= PendingCapacity)
                return false;
            _pending[(_pendingFirst + _pendingCount) % PendingCapacity] = new Probe { Stamp = stamp };
            _pendingCount++;
            _lastQueuedStamp = stamp;
            return true;
        }

        internal bool RecordReply(long joinTicket, ulong sessionId, long echo, long now)
        {
            if (!IsCurrent(joinTicket, sessionId, now) || echo <= 0 || now < echo ||
                now - echo >= ReplyDeadlineMs)
                return false;
            for (int i = 0; i < _pendingCount; i++)
            {
                int index = (_pendingFirst + i) % PendingCapacity;
                if (_pending[index].Stamp != echo || _pending[index].Answered) continue;
                _pending[index].Answered = true;
                return true;
            }
            return false;
        }

        internal void Reset()
        {
            _joinTicket = _startedAt = _lastPollAt = 0;
            _sessionId = 0;
            _pendingFirst = _pendingCount = _resultFirst = _resultCount = _unanswered = 0;
            _degraded = false;
            // Keep the process-monotonic stamp watermark across pauses/rejoins.
        }

        private bool WithinPoll(long now) => now >= _lastPollAt && now - _lastPollAt <= MaxPollGapMs;
        private bool IsCurrent(long joinTicket, ulong sessionId, long now) =>
            _sessionId != 0 && _joinTicket == joinTicket && _sessionId == sessionId && WithinPoll(now);

        private void AddResult(long completedAt, bool unanswered)
        {
            if (_resultCount == ResultCapacity) RemoveOldestResult();
            _results[(_resultFirst + _resultCount) % ResultCapacity] =
                new Result { CompletedAt = completedAt, Unanswered = unanswered };
            _resultCount++;
            if (unanswered) _unanswered++;
        }

        private void RemoveOldestResult()
        {
            if (_results[_resultFirst].Unanswered) _unanswered--;
            _resultFirst = (_resultFirst + 1) % ResultCapacity;
            _resultCount--;
        }
    }
}
