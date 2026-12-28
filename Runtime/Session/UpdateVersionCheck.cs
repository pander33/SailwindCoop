#if !THUNDERSTORE
using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    /// <summary>Parses and compares GitHub release metadata without Unity or network I/O.</summary>
    internal static class UpdateVersionCheck
    {
        private const string Releases = "https://github.com/pander33/SailwindCoop/releases/";

        [DataContract]
        private sealed class Release
        {
            [DataMember(Name = "tag_name")] public string Tag { get; set; }
            [DataMember(Name = "html_url")] public string Page { get; set; }
            [DataMember(Name = "draft")] public bool Draft { get; set; }
            [DataMember(Name = "assets")] public Asset[] Assets { get; set; }
        }

        [DataContract]
        private sealed class Asset
        {
            [DataMember(Name = "browser_download_url")] public string Url { get; set; }
            [DataMember(Name = "digest")] public string Digest { get; set; }
        }

        [DataContract]
        private sealed class Manifest
        {
            [DataMember(Name = "version_number")] public string Version { get; set; }
        }

        private static T Parse<T>(string json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json.TrimStart('\uFEFF'))))
                    return new DataContractJsonSerializer(typeof(T)).ReadObject(stream) as T;
            }
            catch (SerializationException) { return null; }
            catch (System.Xml.XmlException) { return null; }
        }

        public static bool IsAllowedGitHubUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
            switch (uri.Host.ToLowerInvariant())
            {
                case "api.github.com":
                case "github.com":
                case "objects.githubusercontent.com":
                case "release-assets.githubusercontent.com":
                case "github-releases.githubusercontent.com":
                    return true;
                default: return false;
            }
        }

        public static bool TryParseGitHubRelease(string json, out string version, out string url)
        {
            version = "";
            url = "";
            Release release = Parse<Release>(json);
            if (string.IsNullOrEmpty(release?.Tag) || release.Page != Releases + "tag/" + release.Tag)
                return false;

            string tag = release.Tag;
            string candidate = tag[0] == 'v' || tag[0] == 'V' ? tag.Substring(1) : tag;
            if (!ModVersions.IsPlainReleaseVersion(candidate)) return false;
            version = candidate;
            url = release.Page;
            return true;
        }

        // Match only the exact asset in the requested tag. A release can contain both editions
        // and several server archives, each with a different GitHub digest.
        public static bool TryParseReleaseArchive(
            string json, string expectedVersion, out string archiveUrl, out string checksumUrl,
            out bool isExactChecksum, out string digest)
        {
            archiveUrl = checksumUrl = digest = "";
            isExactChecksum = false;
            if (!ModVersions.IsPlainReleaseVersion(expectedVersion)) return false;
            Release release = Parse<Release>(json);
            return (release?.Tag == "v" + expectedVersion || release?.Tag == expectedVersion) &&
                TryReadArchive(release, expectedVersion, out archiveUrl, out checksumUrl, out isExactChecksum, out digest);
        }

        /// <summary>Finds the newest published pre-release of a version in a GitHub release list (newest first).</summary>
        public static bool TryParsePreReleaseArchive(
            string json, string expectedVersion, out string archiveUrl, out string checksumUrl,
            out bool isExactChecksum, out string digest)
        {
            archiveUrl = checksumUrl = digest = "";
            isExactChecksum = false;
            if (!ModVersions.IsPlainReleaseVersion(expectedVersion)) return false;
            foreach (Release release in Parse<Release[]>(json) ?? new Release[0])
                if (release?.Tag != null && !release.Draft &&
                    release.Tag.StartsWith("v" + expectedVersion + "-", StringComparison.Ordinal) &&
                    TryReadArchive(release, expectedVersion, out archiveUrl, out checksumUrl, out isExactChecksum, out digest))
                    return true;
            archiveUrl = checksumUrl = digest = "";
            isExactChecksum = false;
            return false;
        }

        private static bool TryReadArchive(
            Release release, string expectedVersion, out string archiveUrl, out string checksumUrl,
            out bool isExactChecksum, out string digest)
        {
            archiveUrl = checksumUrl = digest = "";
            isExactChecksum = false;
            if (release.Assets == null) return false;

            string prefix = Releases + "download/" + release.Tag + "/";
            string zip = prefix + "SailwindCoop-" + expectedVersion + ".zip";
            foreach (Asset asset in release.Assets)
            {
                if (string.IsNullOrEmpty(asset?.Url)) continue;
                if (asset.Url == zip)
                {
                    if (archiveUrl.Length != 0) return false;
                    archiveUrl = asset.Url;
                    if (!string.IsNullOrEmpty(asset.Digest))
                    {
                        const string algo = "sha256:";
                        if (!asset.Digest.StartsWith(algo, StringComparison.OrdinalIgnoreCase)) return false;
                        digest = asset.Digest.Substring(algo.Length);
                        if (!IsSha256Hex(digest)) return false;
                    }
                }
                else if (asset.Url == zip + ".sha256")
                {
                    checksumUrl = asset.Url;
                    isExactChecksum = true;
                }
                else if (checksumUrl.Length == 0 &&
                         (asset.Url == prefix + "SHA256SUMS" || asset.Url == prefix + "SHA256SUMS.txt"))
                {
                    checksumUrl = asset.Url;
                }
            }
            return archiveUrl.Length > 0;
        }

        public static bool TryParseManifestVersion(string manifestJson, out string version)
        {
            version = Parse<Manifest>(manifestJson)?.Version ?? "";
            return ModVersions.IsPlainReleaseVersion(version);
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
