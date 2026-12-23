namespace SailwindCoop.Net
{
    // One source for both sides: the server must outwait every phase the client allows itself after
    // SpawnGrant, otherwise a slow disk is disconnected in the middle of a valid load.
    internal static class ScopedJoinTiming
    {
        internal const double SceneStartSeconds = 15;
        internal const double SceneLoadSeconds = 60;
        internal const double CatchUpSeconds = 45;
        private const long DeliveryMarginMs = 5_000L;

        // From SpawnGrant to JoinApplied.
        internal const long SceneApplyMs = (long)((SceneStartSeconds + SceneLoadSeconds + CatchUpSeconds) * 1000) + DeliveryMarginMs;

        // A ready client can wait behind two valid final joins. This is a fixed FIFO wait, not a
        // renewal of anybody's active load, fence, or vessel authority.
        internal const long ReadyQueueWaitMs = 2 * SceneApplyMs + 15_000L;
        internal const double ClientSpawnGrantWaitSeconds = (ReadyQueueWaitMs + DeliveryMarginMs) / 1000.0;
    }
}
