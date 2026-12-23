using System;

namespace SailwindCoop.Runtime
{
    /// <summary>What a player is told when the mod did not start (<see cref="StartupNotice"/>).</summary>
    public static class StartupText
    {
        /// <summary>Minimum Sailwind game version supported by this build.</summary>
        public const string MinSupportedGame = "0.41.1";

        /// <summary>Latest surveyed Sailwind build; a patch number alone does not disqualify another member of this family.</summary>
        public const string SupportedGame = "1.0.6";

        public static string Describe(string gameVersion, string fault)
            => DescribeRange(MinSupportedGame, SupportedGame, gameVersion, fault, allowPatchFamily: true);

        internal static string DescribeFor(string supportedGame, string gameVersion, string fault)
            => DescribeRange(supportedGame, supportedGame, gameVersion, fault);

        internal static string DescribeRange(string minSupportedGame, string maxSupportedGame, string gameVersion, string fault, bool allowPatchFamily = false)
        {
            string sanitized = SailwindCoop.Net.ModVersions.SanitizeWireToken(gameVersion, 64);
            string game = sanitized.Length == 0 ? "unknown" : sanitized;
            string expected = string.Equals(minSupportedGame, maxSupportedGame, StringComparison.Ordinal)
                ? minSupportedGame
                : minSupportedGame + " or " + maxSupportedGame;
            if (!TryParseVersion(minSupportedGame, out Version minSupported) ||
                !TryParseVersion(maxSupportedGame, out Version maxSupported))
            {
                return "Sailwind Co-op did not start on this game (" + game + ").\n" + FirstLine(fault) +
                       "\nDetails are in BepInEx/LogOutput.log.";
            }
            if (!TryParseVersion(game, out Version actual))
            {
                return "Sailwind Co-op did not start: it needs Sailwind " + expected + ", this game is " + game +
                       ".\nCheck that your game and mod versions match.";
            }
            if (actual.CompareTo(minSupported) < 0)
            {
                return "Sailwind Co-op did not start: it needs Sailwind " + expected + ", this game is " +
                       game + ".\nUpdate the game to play co-op.";
            }
            if (actual.CompareTo(maxSupported) > 0 && (!allowPatchFamily ||
                actual.Major != maxSupported.Major || actual.Minor != maxSupported.Minor))
            {
                return "Sailwind Co-op did not start: it was built for Sailwind " + maxSupportedGame +
                       ", this game is " + game + ".\nUpdate Sailwind Co-op to a version that supports Sailwind " +
                       game + ".";
            }

            return "Sailwind Co-op did not start on this game (" + game + ").\n" + FirstLine(fault) +
                   "\nDetails are in BepInEx/LogOutput.log.";
        }

        private static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (!SailwindCoop.Net.ModVersions.TryParseGameFamily(text, out _, out _))
                return false;

            string trimmed = text.Trim();
            if (trimmed.Length >= 2 && (trimmed[0] == 'v' || trimmed[0] == 'V') && trimmed[1] >= '0' && trimmed[1] <= '9')
                trimmed = trimmed.Substring(1);
            int len = 0;
            while (len < trimmed.Length &&
                   ((trimmed[len] >= '0' && trimmed[len] <= '9') ||
                    (trimmed[len] == '.' && len + 1 < trimmed.Length && trimmed[len + 1] >= '0' && trimmed[len + 1] <= '9')))
            {
                len++;
            }

            if (len == 0) return false;
            string prefix = trimmed.Substring(0, len);
            if (!Version.TryParse(prefix, out Version parsed)) return false;
            version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
            return true;
        }

        private static string FirstLine(string fault)
        {
            if (string.IsNullOrEmpty(fault)) return "The co-op component was not created.";
            int end = fault.IndexOf('\n');
            string line = (end < 0 ? fault : fault.Substring(0, end)).Trim();
            return line.Length > 160 ? line.Substring(0, 160) + "..." : line;
        }
    }
}
