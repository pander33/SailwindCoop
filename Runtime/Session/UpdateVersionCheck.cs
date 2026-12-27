#if !THUNDERSTORE
using System;
using System.Text.RegularExpressions;
using SailwindCoop.Net;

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

        private static readonly Regex DownloadUrlRegex = new Regex(
            "\"browser_download_url\"\\s*:\\s*\"(https://github\\.com/pander33/SailwindCoop/releases/download/[^\"\\\\]+)\"",
            RegexOptions.CultureInvariant);

        private static readonly Regex ManifestVersionRegex = new Regex(
            "\"version_number\"\\s*:\\s*\"([^\"]+)\"",
            RegexOptions.CultureInvariant);

        private static readonly string[] AllowedHosts =
        {
            "api.github.com",
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github-releases.githubusercontent.com",
        };

        public static bool IsAllowedGitHubUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

            string host = uri.Host ?? "";
            for (int i = 0; i < AllowedHosts.Length; i++)
            {
                if (string.Equals(host, AllowedHosts[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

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

        /// <summary>Finds the official Full-edition archive (<c>SailwindCoop-{version}.zip</c>) and optional
        /// SHA-256 checksum asset in a GitHub release JSON payload.</summary>
        public static bool TryParseReleaseArchive(
            string json,
            string expectedVersion,
            out string archiveUrl,
            out string checksumUrl,
            out bool isExactChecksum)
        {
            archiveUrl = "";
            checksumUrl = "";
            isExactChecksum = false;
            if (string.IsNullOrWhiteSpace(json) || !ModVersions.IsPlainReleaseVersion(expectedVersion))
                return false;

            Match tagMatch = TagNameRegex.Match(json);
            if (tagMatch.Success &&
                !string.Equals(tagMatch.Groups[1].Value, expectedVersion, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string tagPrefixV = "/releases/download/v" + expectedVersion + "/";
            string tagPrefixPlain = "/releases/download/" + expectedVersion + "/";
            string expectedZipName = "SailwindCoop-" + expectedVersion + ".zip";
            string expectedShaName = expectedZipName + ".sha256";
            string fallbackChecksumUrl = "";

            MatchCollection matches = DownloadUrlRegex.Matches(json);
            for (int i = 0; i < matches.Count; i++)
            {
                string candidate = matches[i].Groups[1].Value;
                if (!IsAllowedGitHubUrl(candidate)) continue;

                string fileName = ExtractReleaseDownloadFileName(candidate, tagPrefixV, tagPrefixPlain);
                if (fileName == null) continue;

                if (archiveUrl.Length == 0 &&
                    string.Equals(fileName, expectedZipName, StringComparison.OrdinalIgnoreCase))
                {
                    archiveUrl = candidate;
                    continue;
                }

                if (!isExactChecksum &&
                    string.Equals(fileName, expectedShaName, StringComparison.OrdinalIgnoreCase))
                {
                    checksumUrl = candidate;
                    isExactChecksum = true;
                    continue;
                }

                if (fallbackChecksumUrl.Length == 0 &&
                    (string.Equals(fileName, "SHA256SUMS", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(fileName, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)))
                {
                    fallbackChecksumUrl = candidate;
                }
            }

            if (checksumUrl.Length == 0 && fallbackChecksumUrl.Length > 0)
                checksumUrl = fallbackChecksumUrl;

            return archiveUrl.Length > 0;
        }

        private static string ExtractReleaseDownloadFileName(string url, string tagPrefixV, string tagPrefixPlain)
        {
            int idx = url.IndexOf(tagPrefixV, StringComparison.OrdinalIgnoreCase);
            int prefixLen = tagPrefixV.Length;
            if (idx < 0)
            {
                idx = url.IndexOf(tagPrefixPlain, StringComparison.OrdinalIgnoreCase);
                prefixLen = tagPrefixPlain.Length;
            }
            if (idx < 0) return null;

            string remainder = url.Substring(idx + prefixLen);
            if (remainder.Length == 0 || remainder.IndexOf('/') >= 0 || remainder.IndexOf('?') >= 0 || remainder.IndexOf('#') >= 0)
                return null;
            return remainder;
        }

        /// <summary>Extracts the validated 3-part <c>version_number</c> from a plugin <c>manifest.json</c>.</summary>
        public static bool TryParseManifestVersion(string manifestJson, out string version)
        {
            version = "";
            if (string.IsNullOrWhiteSpace(manifestJson)) return false;
            Match m = ManifestVersionRegex.Match(manifestJson);
            if (!m.Success) return false;
            string candidate = m.Groups[1].Value.Trim();
            if (!ModVersions.IsPlainReleaseVersion(candidate)) return false;
            version = candidate;
            return true;
        }

        /// <summary>Extracts a 64-character lowercase SHA-256 hex digest for <paramref name="fileName"/>
        /// from a <c>SHA256SUMS</c> or single-digest <c>.sha256</c> file.</summary>
        public static bool TryExtractExpectedSha256(string checksumText, string fileName, out string sha256Hex)
        {
            sha256Hex = "";
            if (string.IsNullOrWhiteSpace(checksumText) || string.IsNullOrWhiteSpace(fileName))
                return false;

            string[] lines = checksumText.TrimStart('\uFEFF').Replace('\r', '\n').Split('\n');
            string singleHex = "";
            int nonEmptyLines = 0;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                nonEmptyLines++;

                int spaceIdx = line.IndexOfAny(new[] { ' ', '\t' });
                string hashPart = spaceIdx > 0 ? line.Substring(0, spaceIdx).Trim() : line;
                if (!IsSha256Hex(hashPart)) continue;

                if (spaceIdx > 0)
                {
                    string rest = line.Substring(spaceIdx + 1).Trim().TrimStart('*');
                    if (string.Equals(rest, fileName, StringComparison.OrdinalIgnoreCase) ||
                        rest.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase) ||
                        rest.EndsWith("\\" + fileName, StringComparison.OrdinalIgnoreCase))
                    {
                        sha256Hex = hashPart.ToLowerInvariant();
                        return true;
                    }
                }
                else
                {
                    singleHex = hashPart.ToLowerInvariant();
                }
            }

            if (nonEmptyLines == 1 && singleHex.Length == 64)
            {
                sha256Hex = singleHex;
                return true;
            }
            return false;
        }

        private static bool IsSha256Hex(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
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
