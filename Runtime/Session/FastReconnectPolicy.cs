using System;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Pure-C# rules for fast in-place reconnects while the guest already has the host's world loaded.
    /// </summary>
    internal static class FastReconnectPolicy
    {
        public const double MaxOfflineSeconds = 300.0;

        internal static bool IsOfflineWindowOpen(double elapsedSeconds) =>
            elapsedSeconds >= 0.0 && elapsedSeconds <= MaxOfflineSeconds;

        internal static bool DedicatedTemplateMatches(string loadedHash, string serverHash) =>
            !string.IsNullOrEmpty(loadedHash) &&
            string.Equals(loadedHash, serverHash, StringComparison.OrdinalIgnoreCase);

        internal static bool DedicatedEpochMatches(ulong loadedWorldEpoch, ulong serverWorldEpoch)
            => loadedWorldEpoch != 0UL && loadedWorldEpoch == serverWorldEpoch;
    }
}
