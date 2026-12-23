using System.Reflection;

namespace SailwindCoop.Sync
{
    /// <summary>Facts about the player's own save files that session transitions must respect.</summary>
    internal static class LocalSaveState
    {
        // Older builds marked a live host session in the save; readers still strip this key.
        internal const string LiveHostSessionModKey = "SailwindCoop.LiveHostSession";

        /// <summary>True while <c>SaveLoadManager.DoSaveGame</c> is mid-write (its private <c>busy</c> flag).
        /// Used by native transitions that must not interrupt a local save.</summary>
        internal static bool HostSaveBusy()
        {
            try
            {
                var slm = SaveLoadManager.instance;
                if (slm == null) return false;
                var f = typeof(SaveLoadManager).GetField("busy", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) return (bool)f.GetValue(slm);
            }
            catch { }
            return false;
        }
    }
}
