using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>When a client runs its physics faster during shared sleep. Pure, without Unity.</summary>
    internal static class SleepPhysicsPolicy
    {
        /// <summary>The server sends its clock every second. A silent one must not leave the ship racing.</summary>
        internal const float ClockTimeout = 5f;

        /// <summary>
        /// Only the bubble leader simulates boats, so only it speeds up. A rate above the sea rate is a
        /// time skip (or a server older than this rule): the clock runs alone and the boats stay at 1x.
        /// </summary>
        internal static float Scale(bool warp, float rate, bool leader, bool ready, float clockAge)
            => warp && leader && ready && clockAge < ClockTimeout &&
               rate > 1f && rate <= WorldClockRates.SeaSleep ? rate : 1f;

        /// <summary>
        /// The game multiplies Time.deltaTime, already scaled by physics, by the Sun rate: for the day,
        /// needs, spoilage, fuel and leaks. Without the division a leader's hours would be accelerated twice.
        /// </summary>
        internal static float SunRate(float serverRate, float physicsScale)
            => serverRate / WorldClockRates.SecondsPerGameHour / physicsScale;
    }
}
