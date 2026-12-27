namespace SailwindCoop.Net
{
    /// <summary>How fast the shared clock runs. The server applies the rates and clients drive their Sun by them.</summary>
    public static class WorldClockRates
    {
        /// <summary>Real seconds in a game hour at 1x: the native Sun rate, 0.008 game hours per second.</summary>
        public const float SecondsPerGameHour = 125f;

        /// <summary>
        /// Shared sleep at sea. The bubble leader runs physics at the same rate, so a ship covers the same
        /// distance per game hour asleep and awake.
        /// </summary>
        public const float SeaSleep = 4f;

        /// <summary>A time skip at a mooring, ashore or in a tavern moves only the clock (the game's 16 x 9).</summary>
        public const float TimeskipSleep = 144f;
    }
}
