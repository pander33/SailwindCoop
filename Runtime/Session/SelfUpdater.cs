#if !THUNDERSTORE
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    internal enum SelfUpdateState
    {
        Idle = 0,
        Downloading = 1,
        ReadyToRestart = 2,
        Failed = 3,
    }

    internal struct SelfUpdateSnapshot
    {
        public SelfUpdateState State;
        public string ActiveVersion;
        public string StagedVersion;
        public string StatusText;
        public string ErrorText;
        public float Progress;

        public bool IsBusy => State == SelfUpdateState.Downloading;
        public bool IsReadyToRestart => !string.IsNullOrEmpty(StagedVersion);
    }

    /// <summary>
    /// Downloads a specific official SailwindCoop Full-edition release from GitHub Releases
    /// (never from an untrusted game server), validates the archive layout, manifest version and
    /// SHA-256 checksum, and stages an atomic folder replacement through <see cref="ModPendingUpdates"/>.
    /// Compiled only in Full edition (excluded from Thunderstore).
    /// </summary>
    internal static class SelfUpdater
    {
        private const string ReleaseByTagApiFormat = "https://api.github.com/repos/pander33/SailwindCoop/releases/tags/v{0}";
        private const string SelfPluginGuid = "com.sailwind.coop";
        private const int RequestTimeoutMs = 15000;
        private const int MaxRedirects = 5;
        private const string RecentReleasesApi = "https://api.github.com/repos/pander33/SailwindCoop/releases?per_page=30";
        private const int MaxJsonBytes = 256 * 1024;
        private const int MaxListBytes = 2 * 1024 * 1024;
        private const int MaxManifestBytes = 64 * 1024;
        private const long MaxArchiveBytes = 64L * 1024 * 1024;
        private const int MaxExtractedFiles = 256;
        private const long MaxExtractedBytes = 64L * 1024 * 1024;

        private static readonly object SyncLock = new object();
        private static SelfUpdateState _state = SelfUpdateState.Idle;
        private static string _activeVersion = "";
        private static string _stagedVersion = "";
        private static string _statusText = "";
        private static string _errorText = "";
        private static float _progress;

        public static SelfUpdateSnapshot GetSnapshot()
        {
            lock (SyncLock)
            {
                return new SelfUpdateSnapshot
                {
                    State = _state,
                    ActiveVersion = _activeVersion,
                    StagedVersion = _stagedVersion,
                    StatusText = _statusText,
                    ErrorText = _errorText,
                    Progress = _progress,
                };
            }
        }

        public static bool IsBusy { get { lock (SyncLock) return _state == SelfUpdateState.Downloading; } }
        public static bool IsReadyToRestart { get { lock (SyncLock) return !string.IsNullOrEmpty(_stagedVersion); } }
        public static string StagedVersion { get { lock (SyncLock) return _stagedVersion; } }

        public static bool StartUpdate(
            string targetVersion,
            string currentVersion,
            string pluginsRoot,
            string currentPluginDir,
            string pendingRoot,
            IList<LoadedPlugin> loadedPlugins = null,
            Action<string> log = null,
            string overridesRoot = null)
        {
            List<LoadedPlugin> pluginSnapshot;
            lock (SyncLock)
            {
                if (_state == SelfUpdateState.Downloading) return false;
                if (!ModVersions.IsPlainReleaseVersion(targetVersion))
                {
                    SetFailed(targetVersion ?? "", "Invalid target version.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(pluginsRoot) || string.IsNullOrWhiteSpace(currentPluginDir) || string.IsNullOrWhiteSpace(pendingRoot))
                {
                    SetFailed(targetVersion, "Could not resolve SailwindCoop plugin directory.");
                    return false;
                }
                pluginSnapshot = CopyPlugins(loadedPlugins);
                if (pluginSnapshot == null || !pluginSnapshot.Exists(p => string.Equals(p.Guid, SelfPluginGuid, StringComparison.OrdinalIgnoreCase)))
                {
                    SetFailed(targetVersion, "Could not verify the installed plugins. Update manually.");
                    return false;
                }
                _state = SelfUpdateState.Downloading;
                _activeVersion = targetVersion;
                _statusText = "Looking up SailwindCoop v" + targetVersion + " on GitHub...";
                _errorText = "";
                _progress = 0f;
            }

            string userAgent = "SailwindCoop/" + (string.IsNullOrWhiteSpace(currentVersion) ? "0.0.0" : currentVersion.Trim());
            Task.Run(() => RunUpdateWorker(targetVersion, userAgent, pluginsRoot, currentPluginDir, pendingRoot, pluginSnapshot, log, overridesRoot));
            return true;
        }

        private static void RunUpdateWorker(
            string targetVersion,
            string userAgent,
            string pluginsRoot,
            string currentPluginDir,
            string pendingRoot,
            List<LoadedPlugin> loadedPlugins,
            Action<string> log,
            string overridesRoot)
        {
            string tempDir = Path.Combine(pendingRoot, "_selfupdate_tmp");
            string zipPath = Path.Combine(tempDir, "SailwindCoop-" + targetVersion + "-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                if (!TryFindArchive(targetVersion, userAgent, out string archiveUrl,
                    out string checksumUrl, out bool isExactChecksum, out string digest))
                {
                    throw new InvalidDataException(
                        "Could not verify the Full archive metadata for GitHub release v" + targetVersion + ".");
                }

                Directory.CreateDirectory(tempDir);
                SetProgress("Downloading SailwindCoop v" + targetVersion + " from GitHub...", 0.05f);
                DownloadFilePinned(archiveUrl, userAgent, zipPath, MaxArchiveBytes, pct =>
                {
                    float scaled = 0.05f + 0.80f * Math.Max(0f, Math.Min(1f, pct));
                    SetProgress("Downloading SailwindCoop v" + targetVersion + "... " + (int)(pct * 100f) + "%", scaled);
                });

                string shaText = null;
                if (!string.IsNullOrEmpty(checksumUrl))
                {
                    SetProgress("Verifying SHA-256 checksum...", 0.88f);
                    byte[] shaBytes = DownloadBytesPinned(checksumUrl, userAgent, MaxJsonBytes, "*/*", null);
                    shaText = Encoding.UTF8.GetString(shaBytes);
                }
                VerifyArchiveChecksum(zipPath, targetVersion, digest, shaText, isExactChecksum);

                SetProgress("Staging SailwindCoop v" + targetVersion + "...", 0.92f);
                StageFromZip(zipPath, targetVersion, pluginsRoot, currentPluginDir, pendingRoot, loadedPlugins, overridesRoot, log);

                log?.Invoke("[SelfUpdate] Staged SailwindCoop v" + targetVersion + " for apply on exit.");
                lock (SyncLock)
                {
                    _state = SelfUpdateState.ReadyToRestart;
                    _activeVersion = targetVersion;
                    _stagedVersion = targetVersion;
                    _statusText = "SailwindCoop v" + targetVersion + " is ready. Restart the game to apply.";
                    _errorText = "";
                    _progress = 1f;
                }
            }
            catch (WebException we)
            {
                string detail = FormatWebException(we, targetVersion);
                log?.Invoke("[SelfUpdate] Failed for v" + targetVersion + ": " + detail);
                SetFailed(targetVersion, detail);
            }
            catch (Exception e)
            {
                log?.Invoke("[SelfUpdate] Failed for v" + targetVersion + ": " + e.Message);
                SetFailed(targetVersion, e.Message);
            }
            finally
            {
                TryDeleteQuiet(zipPath);
                TryDeleteEmptyDirQuiet(tempDir);
            }
        }

        // A pre-release carries the plain plugin version under a tag such as v0.20.0-beta.1.
        private static bool TryFindArchive(string version, string userAgent, out string archiveUrl,
            out string checksumUrl, out bool isExactChecksum, out string digest)
        {
            try
            {
                string json = Encoding.UTF8.GetString(DownloadBytesPinned(
                    string.Format(ReleaseByTagApiFormat, version), userAgent, MaxJsonBytes, "application/vnd.github+json", null));
                return UpdateVersionCheck.TryParseReleaseArchive(json, version, out archiveUrl,
                    out checksumUrl, out isExactChecksum, out digest);
            }
            catch (WebException e) when ((e.Response as HttpWebResponse)?.StatusCode == HttpStatusCode.NotFound)
            {
                e.Response.Dispose();
                string list = Encoding.UTF8.GetString(DownloadBytesPinned(
                    RecentReleasesApi, userAgent, MaxListBytes, "application/vnd.github+json", null));
                return UpdateVersionCheck.TryParsePreReleaseArchive(list, version, out archiveUrl,
                    out checksumUrl, out isExactChecksum, out digest);
            }
        }

        internal static void VerifyArchiveChecksum(string path, string version, string digest, string sums, bool exact)
        {
            string name = "SailwindCoop-" + version + ".zip";
            bool found = UpdateVersionCheck.TryExtractExpectedSha256(sums, name, out string expected);
            // Older releases may have only a server SHA256SUMS file. A published client
            // checksum must always be valid and agree with any digest from the asset itself.
            if (!found && (exact || (sums != null && sums.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)))
                throw new InvalidDataException("Invalid checksum entry for " + name + ".");
            if (!found && string.IsNullOrEmpty(digest)) return;
            string actual = ComputeFileSha256(path);
            if ((found && !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(digest) && !string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("SHA-256 checksum mismatch for " + name + ".");
        }

        /// <summary>
        /// Validates and extracts a SailwindCoop release zip into <paramref name="pendingRoot"/>
        /// and registers an atomic folder replacement op with <see cref="ModPendingUpdates"/>.
        /// Pure filesystem logic — testable offline without network or Unity.
        /// </summary>
        internal static string StageFromZip(
            string zipPath,
            string targetVersion,
            string pluginsRoot,
            string currentPluginDir,
            string pendingRoot,
            IList<LoadedPlugin> loadedPlugins = null,
            string overridesRoot = null,
            Action<string> log = null)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
                throw new FileNotFoundException("Release archive not found.", zipPath);
            if (!ModVersions.IsPlainReleaseVersion(targetVersion))
                throw new InvalidDataException("Invalid SailwindCoop version: " + targetVersion);

            using var lease = ManagedModOverrides.LockProfile(pendingRoot);

            string pluginsFull = Path.GetFullPath(pluginsRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string targetFull = Path.GetFullPath(currentPluginDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(targetFull + Path.DirectorySeparatorChar, pluginsFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "SailwindCoop must be in its own subfolder inside BepInEx/plugins to auto-update.");
            }
            if (targetFull.Length <= pluginsFull.Length ||
                !targetFull.StartsWith(pluginsFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("SailwindCoop plugin directory is outside BepInEx/plugins.");
            }
            if (ContainsUnsupportedControlOrQuote(targetFull) || ContainsUnsupportedControlOrQuote(pendingRoot))
                throw new InvalidDataException("Plugin or cache path contains unsupported characters.");

            string targetPrefix = targetFull + Path.DirectorySeparatorChar;
            if (loadedPlugins != null)
            {
                for (int i = 0; i < loadedPlugins.Count; i++)
                {
                    LoadedPlugin lp = loadedPlugins[i];
                    if (lp == null || string.IsNullOrEmpty(lp.Location)) continue;
                    if (string.Equals(lp.Guid, SelfPluginGuid, StringComparison.OrdinalIgnoreCase)) continue;
                    string locFull;
                    try { locFull = Path.GetFullPath(lp.Location); }
                    catch { continue; }
                    if (locFull.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string otherName = !string.IsNullOrEmpty(lp.Name) ? lp.Name : (!string.IsNullOrEmpty(lp.Guid) ? lp.Guid : Path.GetFileName(locFull));
                        throw new InvalidDataException(
                            "Cannot auto-update: SailwindCoop folder also contains another mod (" + otherName + "). Update manually.");
                    }
                }
            }
            if (ModSessionFilter.TryFindSuppressedPluginInside(targetFull, out var suppressedSibling))
            {
                throw new InvalidDataException(
                    "Cannot auto-update: SailwindCoop folder also contains a temporarily suppressed mod (" +
                    suppressedSibling.Guid + "). Restore all mods and update again.");
            }

            string stagedRoot = Path.Combine(pendingRoot, "staged");
            string stagedDir = Path.Combine(stagedRoot, "selfupdate-" + targetVersion + "-" + Guid.NewGuid().ToString("N"));

            bool success = false;
            try
            {
                Directory.CreateDirectory(stagedDir);
                using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
                {
                    string prefix = DetectPluginPrefix(archive);
                    if (prefix == null)
                        throw new InvalidDataException("Archive does not contain SailwindCoop.dll and manifest.json.");

                    int fileCount = 0;
                    long totalBytes = 0;
                    var buffer = new byte[65536];

                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string normalized = NormalizeEntryPath(entry.FullName);
                        if (normalized == null)
                            throw new InvalidDataException("Archive contains an unsafe path: " + entry.FullName);
                        if (normalized.Length == 0 || normalized.EndsWith("/", StringComparison.Ordinal))
                            continue;
                        if (prefix.Length > 0 && !normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string rel = prefix.Length > 0 ? normalized.Substring(prefix.Length) : normalized;
                        if (rel.Length == 0) continue;

                        fileCount++;
                        if (fileCount > MaxExtractedFiles)
                            throw new InvalidDataException("Archive contains too many plugin files.");

                        string destPath = ModPathRules.Resolve(stagedDir, rel);

                        string destParent = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(destParent))
                            Directory.CreateDirectory(destParent);

                        using (Stream src = entry.Open())
                        using (var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            int read;
                            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                totalBytes += read;
                                if (totalBytes > MaxExtractedBytes)
                                    throw new InvalidDataException("Extracted plugin payload exceeds size limit.");
                                dst.Write(buffer, 0, read);
                            }
                        }
                    }
                }

                string dllPath = Path.Combine(stagedDir, "SailwindCoop.dll");
                string manifestPath = Path.Combine(stagedDir, "manifest.json");
                if (!File.Exists(dllPath) || !File.Exists(manifestPath))
                    throw new InvalidDataException("Extracted SailwindCoop payload is incomplete.");

                var manifestInfo = new FileInfo(manifestPath);
                if (manifestInfo.Length <= 0 || manifestInfo.Length > MaxManifestBytes)
                    throw new InvalidDataException("Archive manifest.json has invalid size.");

                string manifestText = File.ReadAllText(manifestPath, Encoding.UTF8);
                if (!UpdateVersionCheck.TryParseManifestVersion(manifestText, out string manifestVersion) ||
                    !string.Equals(manifestVersion, targetVersion, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        "Archive manifest version (" + (string.IsNullOrEmpty(manifestVersion) ? "unknown" : manifestVersion) +
                        ") does not match requested v" + targetVersion + ".");
                }

                ValidatePlugin(dllPath, targetVersion);
                // This is a whole-directory replacement. Dependencies cannot be inherited
                // from the running copy. Keep the runtime files in sync with Tools/pack.ps1.
                foreach (string required in new[] { "LiteNetLib.dll", "Facepunch.Steamworks.Win64.dll",
                    "steam_api64.dll", "native/sailwind_opus.dll", "native/sailwind_rnnoise.dll", "sounds/landho.wav" })
                {
                    var file = new FileInfo(Path.Combine(stagedDir, required));
                    if (!file.Exists || file.Length == 0)
                        throw new InvalidDataException("Release archive is missing " + required + ".");
                }
                var kept = ManagedModOverrides.TryPrepare(overridesRoot, pluginsRoot, targetFull, targetFull, stagedDir, log);
                ModPendingUpdates.WritePendingLocked(pendingRoot, new List<ModPendingOp>
                {
                    new ModPendingOp
                    {
                        IsFolder = true,
                        IsSelfUpdate = true,
                        StagedPath = stagedDir,
                        TargetPath = targetFull,
                        ReplacePath = targetFull,
                    }
                });
                ManagedModOverrides.TryPublish(kept, log);
                success = true;
                return stagedDir;
            }
            finally
            {
                if (!success) TryDeleteDirQuiet(stagedDir);
            }
        }

        private static void ValidatePlugin(string path, string version)
        {
            // Read constants from metadata without loading code from the archive into Unity.
            using (var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(path))
            {
                var plugin = assembly.MainModule.GetType("SailwindCoop.Plugin");
                string guid = null, build = null, edition = null;
                if (plugin != null)
                {
                    foreach (var field in plugin.Fields)
                    {
                        if (!field.IsLiteral) continue;
                        if (field.Name == "Guid") guid = field.Constant as string;
                        if (field.Name == "Version") build = field.Constant as string;
                        if (field.Name == "Edition") edition = field.Constant as string;
                    }
                }
                if (guid != SelfPluginGuid || build != version || edition != "Full")
                    throw new InvalidDataException("Expected SailwindCoop Full v" + version + " in the release archive.");
            }
        }

        private static string DetectPluginPrefix(ZipArchive archive)
        {
            const string bundlePrefix = "BepInEx/plugins/SailwindCoop/";
            bool bundleDll = false, bundleManifest = false;
            bool rootDll = false, rootManifest = false;

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string norm = NormalizeEntryPath(entry.FullName);
                if (norm == null)
                    throw new InvalidDataException("Archive contains an unsafe path: " + entry.FullName);
                if (string.Equals(norm, bundlePrefix + "SailwindCoop.dll", StringComparison.OrdinalIgnoreCase)) bundleDll = true;
                else if (string.Equals(norm, bundlePrefix + "manifest.json", StringComparison.OrdinalIgnoreCase)) bundleManifest = true;
                else if (string.Equals(norm, "SailwindCoop.dll", StringComparison.OrdinalIgnoreCase)) rootDll = true;
                else if (string.Equals(norm, "manifest.json", StringComparison.OrdinalIgnoreCase)) rootManifest = true;
            }

            if (bundleDll && bundleManifest) return bundlePrefix;
            if (rootDll && rootManifest) return "";
            return null;
        }

        private static string NormalizeEntryPath(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            if (raw.IndexOf('\0') >= 0) return null;
            string s = raw.Replace('\\', '/');
            if (s.StartsWith("/", StringComparison.Ordinal) || s.IndexOf(':') >= 0) return null;

            string[] parts = s.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "..") return null;
            }
            return s;
        }

        private static HttpWebResponse GetPinnedResponse(string startUrl, string userAgent, string accept)
        {
            string current = startUrl;
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!UpdateVersionCheck.IsAllowedGitHubUrl(current))
                    throw new InvalidDataException("Refused untrusted download host: " + current);

                var req = (HttpWebRequest)WebRequest.Create(current);
                req.Method = "GET";
                req.AllowAutoRedirect = false;
                req.Timeout = RequestTimeoutMs;
                req.ReadWriteTimeout = RequestTimeoutMs;
                req.UserAgent = userAgent;
                req.Accept = accept;

                HttpWebResponse resp;
                try
                {
                    resp = (HttpWebResponse)req.GetResponse();
                }
                catch (WebException we) when (we.Response is HttpWebResponse errResp && IsRedirectStatus((int)errResp.StatusCode))
                {
                    // Mono / .NET 4.6 may throw WebException on 308 Permanent Redirect.
                    resp = errResp;
                }

                int code = (int)resp.StatusCode;
                if (IsRedirectStatus(code))
                {
                    string location = resp.Headers["Location"];
                    resp.Dispose();
                    if (string.IsNullOrWhiteSpace(location))
                        throw new InvalidDataException("Redirect without Location header.");
                    Uri nextUri = new Uri(new Uri(current), location);
                    current = nextUri.AbsoluteUri;
                    continue;
                }
                if (code < 200 || code >= 300)
                {
                    resp.Dispose();
                    throw new InvalidDataException("Unexpected HTTP status " + code + ".");
                }
                return resp;
            }
            throw new InvalidDataException("Too many redirects while contacting GitHub.");
        }

        private static bool IsRedirectStatus(int code)
            => code == 301 || code == 302 || code == 303 || code == 307 || code == 308;

        private static string FormatWebException(WebException we, string targetVersion)
        {
            string detail = we.Message;
            if (we.Response is HttpWebResponse http)
            {
                try
                {
                    if (http.StatusCode == HttpStatusCode.NotFound)
                        detail = "Release v" + targetVersion + " was not found on GitHub.";
                    else if (http.StatusCode == HttpStatusCode.Forbidden &&
                             string.Equals(http.Headers["X-RateLimit-Remaining"], "0", StringComparison.Ordinal))
                        detail = "GitHub API rate limit reached. Try again later or download manually from GitHub.";
                }
                finally
                {
                    http.Dispose();
                }
            }
            return detail;
        }

        private static byte[] DownloadBytesPinned(string url, string userAgent, int maxBytes, string accept, Action<float> onProgress)
        {
            using (HttpWebResponse resp = GetPinnedResponse(url, userAgent, accept))
            using (Stream stream = resp.GetResponseStream())
            {
                if (stream == null) throw new InvalidDataException("Empty response from GitHub.");
                long contentLen = resp.ContentLength;
                var buffer = new byte[16384];
                using (var ms = new MemoryStream())
                {
                    int total = 0;
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > maxBytes) throw new InvalidDataException("GitHub response exceeded size limit.");
                        ms.Write(buffer, 0, read);
                        if (onProgress != null && contentLen > 0)
                            onProgress((float)total / contentLen);
                    }
                    return ms.ToArray();
                }
            }
        }

        private static void DownloadFilePinned(string url, string userAgent, string destPath, long maxBytes, Action<float> onProgress)
        {
            using (HttpWebResponse resp = GetPinnedResponse(url, userAgent, "application/octet-stream"))
            using (Stream stream = resp.GetResponseStream())
            {
                if (stream == null) throw new InvalidDataException("Empty archive stream from GitHub.");
                long contentLen = resp.ContentLength;
                var buffer = new byte[65536];
                long total = 0;
                using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > maxBytes) throw new InvalidDataException("Release archive exceeded size limit.");
                        fs.Write(buffer, 0, read);
                        if (onProgress != null && contentLen > 0)
                            onProgress((float)total / contentLen);
                    }
                }
            }
        }

        private static string ComputeFileSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static List<LoadedPlugin> CopyPlugins(IList<LoadedPlugin> source)
        {
            if (source == null || source.Count == 0) return null;
            var copy = new List<LoadedPlugin>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                LoadedPlugin lp = source[i];
                if (lp == null) continue;
                copy.Add(new LoadedPlugin
                {
                    Guid = lp.Guid ?? "",
                    Name = lp.Name ?? "",
                    Version = lp.Version ?? "",
                    Location = lp.Location ?? "",
                });
            }
            return copy;
        }

        private static bool ContainsUnsupportedControlOrQuote(string path)
            => string.IsNullOrEmpty(path) || path.IndexOf('"') >= 0 || path.IndexOf('\t') >= 0 ||
               path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0;

        private static void SetProgress(string status, float progress)
        {
            lock (SyncLock)
            {
                _statusText = status;
                _progress = progress;
            }
        }

        private static void SetFailed(string version, string error)
        {
            lock (SyncLock)
            {
                _state = SelfUpdateState.Failed;
                _activeVersion = version ?? "";
                _errorText = error ?? "Update failed.";
                _statusText = "";
                _progress = 0f;
            }
        }

        private static void TryDeleteQuiet(string file)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
        }

        private static void TryDeleteDirQuiet(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static void TryDeleteEmptyDirQuiet(string dir)
        {
            try
            {
                if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                    Directory.Delete(dir, false);
            }
            catch { }
        }
    }
}
#endif
