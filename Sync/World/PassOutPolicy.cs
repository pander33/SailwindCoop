using System;

namespace SailwindCoop.Sync
{
    internal enum PassOutOutcome : byte
    {
        StandardPortRecovery = 0,
        WakeInPlaceOnBoat = 1,
    }

    /// <summary>
    /// Pure decision &amp; balance rules for passing out from depleted needs vs explicit menu recovery
    /// or world-border recovery. Kept Unity-free so offline smoke tests can exercise every branch.
    /// </summary>
    internal static class PassOutPolicy
    {
        internal const float WakeSurvivalFloorNeed = 25f;
        internal const float WakeSurvivalFloorDebt = 35f;

        /// <summary>
        /// The game draws 0..100 and destroys a sunk good when the draw is not above the chance, so
        /// only a negative chance keeps every good. Solo keeps the game's own loss.
        /// </summary>
        internal static float SunkCargoLossChance(bool multiplayer, float vanillaChance)
            => multiplayer ? -1f : vanillaChance;

        internal static bool IsNeedsPassOut(RecoveryReason reason)
            => reason == RecoveryReason.water
            || reason == RecoveryReason.food
            || reason == RecoveryReason.vitamins
            || reason == RecoveryReason.protein;

        /// <summary>
        /// Explicit Recover Boat (<see cref="RecoveryReason.requested"/>) and
        /// <see cref="RecoveryReason.worldBorder"/> always go to port.
        /// Needs pass-out wakes in place on the boat when <paramref name="passOutRecoverToPort"/> is false
        /// (default) and the player is aboard a non-sunk boat; otherwise it falls back to port recovery.
        /// </summary>
        internal static PassOutOutcome Decide(
            RecoveryReason reason,
            bool passOutRecoverToPort,
            bool aboardBoat,
            bool boatSunk)
        {
            if (!IsNeedsPassOut(reason))
                return PassOutOutcome.StandardPortRecovery;
            if (!passOutRecoverToPort && aboardBoat && !boatSunk)
                return PassOutOutcome.WakeInPlaceOnBoat;
            return PassOutOutcome.StandardPortRecovery;
        }

        /// <summary>
        /// Reduced fee percentage when waking up on deck after passing out:
        /// half of the vanilla distance-based fee (2%..10% instead of 5%..20%).
        /// </summary>
        internal static int ComputeOnBoatPassOutFeePercent(int vanillaPercentageCost)
            => Math.Max(2, vanillaPercentageCost / 2);

        /// <summary>
        /// Raises depleted needs to a survival floor so the player does not immediately pass out
        /// again on the next frame, without granting a free full refill.
        /// </summary>
        internal static void ApplyWakeSurvivalFloor(
            ref float water,
            ref float food,
            ref float foodDebt,
            ref float vitamins,
            ref float protein,
            ref float sleep,
            ref float sleepDebt)
        {
            if (water < WakeSurvivalFloorNeed) water = WakeSurvivalFloorNeed;
            if (food < WakeSurvivalFloorNeed) food = WakeSurvivalFloorNeed;
            if (foodDebt < WakeSurvivalFloorDebt) foodDebt = WakeSurvivalFloorDebt;
            if (vitamins < WakeSurvivalFloorNeed) vitamins = WakeSurvivalFloorNeed;
            if (protein < WakeSurvivalFloorNeed) protein = WakeSurvivalFloorNeed;
            if (sleep < WakeSurvivalFloorNeed) sleep = WakeSurvivalFloorNeed;
            if (sleepDebt < WakeSurvivalFloorDebt) sleepDebt = WakeSurvivalFloorDebt;
        }
    }
}
