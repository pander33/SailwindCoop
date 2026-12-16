using System;
using System.Globalization;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Pure-C# rules for fast in-place reconnects while the guest already has the host's world loaded.
    /// Token format stays opaque inside HelloMsg.WorldId (protocol 132 compatible).
    /// </summary>
    internal static class FastReconnectPolicy
    {
        public const string TokenPrefix = "resume:v1:";
        public const double MaxOfflineSeconds = 300.0;

        internal static bool IsOfflineWindowOpen(double elapsedSeconds) =>
            elapsedSeconds >= 0.0 && elapsedSeconds <= MaxOfflineSeconds;

        internal static bool DedicatedTemplateMatches(string loadedHash, string serverHash) =>
            !string.IsNullOrEmpty(loadedHash) &&
            string.Equals(loadedHash, serverHash, StringComparison.OrdinalIgnoreCase);

        internal static bool DedicatedEpochMatches(ulong loadedWorldEpoch, ulong serverWorldEpoch)
            => loadedWorldEpoch != 0UL && loadedWorldEpoch == serverWorldEpoch;

        /// <summary>Builds a normalized resume token from a live world GUID and SaveLoadManager.gameVersion.</summary>
        public static string BuildWorldToken(Guid worldGuid, int gameVersion)
        {
            if (worldGuid == Guid.Empty || gameVersion < 0) return "";
            return TokenPrefix + worldGuid.ToString("N") + ":" + gameVersion.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Parses a resume token back into a non-empty world GUID and non-negative gameVersion.</summary>
        public static bool TryParseWorldToken(string token, out Guid worldGuid, out int gameVersion)
        {
            worldGuid = Guid.Empty;
            gameVersion = -1;
            if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
                return false;

            string remainder = token.Substring(TokenPrefix.Length);
            int colon = remainder.IndexOf(':');
            if (colon <= 0 || colon != remainder.LastIndexOf(':') || colon == remainder.Length - 1)
                return false;

            string guidPart = remainder.Substring(0, colon);
            string versionPart = remainder.Substring(colon + 1);
            if (!Guid.TryParseExact(guidPart, "N", out Guid parsedGuid) || parsedGuid == Guid.Empty)
                return false;
            if (!int.TryParse(versionPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedVersion) ||
                parsedVersion < 0 ||
                !string.Equals(parsedVersion.ToString(CultureInfo.InvariantCulture), versionPart, StringComparison.Ordinal))
                return false;

            worldGuid = parsedGuid;
            gameVersion = parsedVersion;
            return true;
        }

        /// <summary>True when both tokens parse cleanly and identify the exact same world GUID and save version.</summary>
        public static bool TokensMatch(string clientToken, string hostToken)
        {
            return TryParseWorldToken(clientToken, out Guid cg, out int cv) &&
                   TryParseWorldToken(hostToken, out Guid hg, out int hv) &&
                   cg == hg && cv == hv;
        }

        /// <summary>True when the guest may attempt an in-place reconnect without leaving/reloading the world.</summary>
        public static bool CanAttemptFastReconnect(
            JoinTarget target,
            JoinTarget loadedHostTarget,
            string loadedWorldToken,
            bool playing,
            bool currentlyLoading,
            bool leavingWorld,
            bool waitingForOwnSave,
            bool inHostWorldCopy,
            bool discardLoadedWorld,
            bool hasSharedPrefabProblem,
            bool restartPending,
            double elapsedOfflineSec,
            bool recovering = false,
            bool inShipyard = false)
        {
            if (target == null || loadedHostTarget == null || !target.SameHost(loadedHostTarget))
                return false;
            if (!TryParseWorldToken(loadedWorldToken, out _, out _))
                return false;
            if (!playing || currentlyLoading || recovering || inShipyard || leavingWorld || waitingForOwnSave ||
                !inHostWorldCopy || discardLoadedWorld || hasSharedPrefabProblem || restartPending)
                return false;
            return IsOfflineWindowOpen(elapsedOfflineSec);
        }
    }
}
