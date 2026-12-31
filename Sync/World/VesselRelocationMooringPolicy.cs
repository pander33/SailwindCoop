namespace SailwindCoop.Sync
{
    internal enum RelocationMooringOutcome : byte
    {
        KeepAnchorStowed = 0,
        TryRecoveryPortFallback = 1,
        DropFallbackAnchor = 2,
        ApplyRequestedAnchor = 3,
    }

    /// <summary>
    /// Pure decision policy for <see cref="VesselRelocationRunner.FinishMooring"/>.
    /// Keeps surveyed server pier berths from falling back to RecoveryPort Berth 0
    /// or dropping an anchor while island bollards are still streaming in.
    /// </summary>
    internal static class VesselRelocationMooringPolicy
    {
        internal const float MaxRecoveryPortBollardDistanceMeters = 22f;

        internal static RelocationMooringOutcome Resolve(
            bool usePier,
            bool hasRopes,
            bool connected,
            bool identifiedServerBerth,
            bool mooredAtServerBerth,
            bool hasPendingServerRetry)
        {
            if (!usePier)
                return RelocationMooringOutcome.ApplyRequestedAnchor;
            if (!hasRopes)
                return RelocationMooringOutcome.DropFallbackAnchor;

            if (mooredAtServerBerth || hasPendingServerRetry)
                return RelocationMooringOutcome.KeepAnchorStowed;

            if (connected && identifiedServerBerth)
                return RelocationMooringOutcome.DropFallbackAnchor;

            return RelocationMooringOutcome.TryRecoveryPortFallback;
        }

        internal static bool IsRecoveryPortBollardInRange(float distSq) =>
            distSq <= MaxRecoveryPortBollardDistanceMeters * MaxRecoveryPortBollardDistanceMeters;
    }
}
