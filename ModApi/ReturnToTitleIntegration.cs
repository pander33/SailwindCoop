namespace SailwindCoop.Api
{
    /// <summary>Optional bridge for the separately installed Return to Main Menu add-on.
    /// The add-on opts in once; SailwindCoop then owns the native row and session teardown.</summary>
    public static class ReturnToTitleIntegration
    {
        internal static bool Enabled { get; private set; }

        /// <summary>Enable the Return to Main Menu row in the co-op pause menu.
        /// Safe to call repeatedly. This does not leave the current game.</summary>
        public static bool Enable()
        {
            Enabled = true;
            return true;
        }
    }
}
