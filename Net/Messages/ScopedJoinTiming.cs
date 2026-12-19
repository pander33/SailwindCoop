namespace SailwindCoop.Net
{
    internal static class ScopedJoinTiming
    {
        // With the ordinary 30s active-load budget, a ready client can wait
        // behind two valid final joins. This is a fixed FIFO wait, not a
        // renewal of anybody's active load, fence, or vessel authority.
        internal const long ReadyQueueWaitMs = 75_000L;
        internal const double ClientSpawnGrantWaitSeconds = ReadyQueueWaitMs / 1000.0 + 5.0;
    }
}
