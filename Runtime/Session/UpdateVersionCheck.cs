#if !THUNDERSTORE
using System;
using System.Text.RegularExpressions;

namespace SailwindCoop.Runtime
{
    /// <summary>Parses and compares GitHub release metadata without Unity or network I/O.</summary>
    internal static class UpdateVersionCheck
    {
        private static readonly Regex TagNameRegex = new Regex(
            "\"tag_name\"\\s*:\\s*\"[vV]?(\\d+\\.\\d+\\.\\d+)\"",
            RegexOptions.CultureInvariant);

        private static readonly Regex HtmlUrlRegex = new Regex(
            "\"html_url\"\\s*:\\s*\"(https://github\\.com/pander33/SailwindCoop/releases/[^\"\\\\]+)\"",
            RegexOptions.CultureInvariant);

        public static bool TryParseGitHubRelease(string json, out string version, out string url)
        {
            version = "";
            url = "";
            if (string.IsNullOrWhiteSpace(json)) return false;

            Match tagMatch = TagNameRegex.Match(json);
            if (!tagMatch.Success) return false;

            Match urlMatch = HtmlUrlRegex.Match(json);
            if (!urlMatch.Success) return false;

            string parsedVersion = tagMatch.Groups[1].Value;
            string parsedUrl = urlMatch.Groups[1].Value;

            if (!parsedUrl.StartsWith("https://github.com/pander33/SailwindCoop/releases/", StringComparison.Ordinal))
                return false;

            Version check;
            if (!Version.TryParse(parsedVersion, out check))
                return false;

            version = parsedVersion;
            url = parsedUrl;
            return true;
        }

        public static bool IsNewer(string currentVersion, string latestVersion)
        {
            Version current;
            Version latest;
            if (!TryParseCleanVersion(currentVersion, out current) ||
                !TryParseCleanVersion(latestVersion, out latest))
            {
                return false;
            }

            return latest > current;
        }

        private static bool TryParseCleanVersion(string raw, out Version parsed)
        {
            parsed = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string text = raw.Trim();
            if (text.Length > 0 && (text[0] == 'v' || text[0] == 'V'))
                text = text.Substring(1).Trim();

            return Version.TryParse(text, out parsed);
        }
    }
}
#endif
