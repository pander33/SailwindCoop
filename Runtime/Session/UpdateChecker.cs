#if !THUNDERSTORE
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace SailwindCoop.Runtime
{
    /// <summary>Performs a single background check for a newer SailwindCoop GitHub release.</summary>
    internal static class UpdateChecker
    {
        private const string LatestReleaseApi = "https://api.github.com/repos/pander33/SailwindCoop/releases/latest";
        private const int RequestTimeoutMs = 5000;
        private const int MaxResponseBytes = 256 * 1024;

        private static volatile bool _started;
        private static volatile bool _hasUpdate;
        private static volatile string _latestVersion = "";
        private static volatile string _releaseUrl = "";

        public static bool HasUpdate => _hasUpdate;
        public static string LatestVersion => _latestVersion;
        public static string ReleaseUrl => _releaseUrl;

        public static void StartIfEnabled(bool enabled, string currentVersion)
        {
            if (IsolatedUnityQa.FixtureBuild || !enabled || _started) return;
            _started = true;
            Task.Run(() => CheckCore(currentVersion));
        }

        private static void CheckCore(string currentVersion)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

                var req = (HttpWebRequest)WebRequest.Create(LatestReleaseApi);
                req.Method = "GET";
                req.Timeout = RequestTimeoutMs;
                req.ReadWriteTimeout = RequestTimeoutMs;
                string agentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "0.0.0" : currentVersion.Trim();
                req.UserAgent = "SailwindCoop/" + agentVersion;
                req.Accept = "application/vnd.github+json";

                string json;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var stream = resp.GetResponseStream())
                {
                    if (stream == null) return;
                    json = ReadUtf8Capped(stream, MaxResponseBytes);
                }

                string ver;
                string url;
                if (UpdateVersionCheck.TryParseGitHubRelease(json, out ver, out url) &&
                    UpdateVersionCheck.IsNewer(currentVersion, ver))
                {
                    _latestVersion = ver;
                    _releaseUrl = url;
                    _hasUpdate = true;
                }
            }
            catch
            {
                // Update checks are strictly best-effort and must never affect startup.
            }
        }

        private static string ReadUtf8Capped(Stream stream, int maxBytes)
        {
            byte[] buffer = new byte[4096];
            using (var ms = new MemoryStream())
            {
                int total = 0;
                while (total < maxBytes)
                {
                    int toRead = Math.Min(buffer.Length, maxBytes - total);
                    int read = stream.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    ms.Write(buffer, 0, read);
                    total += read;
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
#endif
