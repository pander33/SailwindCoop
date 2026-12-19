namespace SailwindCoop.Sync
{
    // One bounded retry budget for the head of the local edit queue.
    internal struct DeckChartEditRetry
    {
        internal enum Step : byte { Wait, Send, Expired }
        internal const int MaxAttempts = 5;
        private const float RetryIntervalSeconds = 1f;
        private int _attempts;
        private float _nextAt;

        internal Step Next(float now)
        {
            if (_attempts != 0 && now < _nextAt) return Step.Wait;
            if (_attempts == MaxAttempts) return Step.Expired;
            ++_attempts;
            _nextAt = now + RetryIntervalSeconds;
            return Step.Send;
        }
    }
}
