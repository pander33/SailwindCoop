using System;

namespace SailwindCoop.Runtime
{
    /// <summary>What a player is told when the mod did not start (<see cref="StartupNotice"/>).</summary>
    public static class StartupText
    {
        /// <summary>The game version this patch targets. Used only when startup fails, not for matchmaking.</summary>
        public const string SupportedGame = "1.0.3";

        public static string Describe(string gameVersion, string fault)
            => DescribeFor(SupportedGame, gameVersion, fault);

        internal static string DescribeFor(string supportedGame, string gameVersion, string fault)
        {
            string game = string.IsNullOrWhiteSpace(gameVersion) ? "unknown" : gameVersion.Trim();
            if (TryParseVersion(game, out Version actual) && TryParseVersion(supportedGame, out Version supported))
            {
                int cmp = actual.CompareTo(supported);
                if (cmp > 0)
                    return "Sailwind Co-op did not start: it was built for Sailwind " + supportedGame +
                           ", this game is " + game + ".\nUpdate Sailwind Co-op to a version that supports Sailwind " +
                           game + ".";
                if (cmp < 0)
                    return "Sailwind Co-op did not start: it needs Sailwind " + supportedGame + ", this game is " +
                           game + ".\nUpdate the game to play co-op.";
            }
            else if (!game.StartsWith(supportedGame, StringComparison.Ordinal))
            {
                return "Sailwind Co-op did not start: it needs Sailwind " + supportedGame + ", this game is " + game +
                       ".\nCheck that your game and mod versions match.";
            }

            return "Sailwind Co-op did not start on this game (" + game + ").\n" + FirstLine(fault) +
                   "\nDetails are in BepInEx/LogOutput.log.";
        }

        private static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim();
            if (trimmed.Length >= 2 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1]))
                trimmed = trimmed.Substring(1);
            int len = 0;
            while (len < trimmed.Length && (char.IsDigit(trimmed[len]) || trimmed[len] == '.'))
                len++;

            string prefix = trimmed.Substring(0, len).Trim('.');
            if (prefix.Length == 0) return false;
            if (prefix.IndexOf('.') < 0) prefix += ".0";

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
