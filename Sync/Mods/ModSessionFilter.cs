#if !THUNDERSTORE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// One-shot, in-memory plugin suppression for matching a server's allowed mod set without
    /// modifying or deleting files in a mod manager's plugins folder.
    /// Compiled into SailwindCoop (Full), SailwindCoop.Patcher and RuntimeSmoke, so it uses no
    /// Unity, game or Net types.
    /// </summary>
    internal static class ModSessionFilter
    {
        internal const int CurrentCapabilityVersion = 1;
        internal const string FolderName = "session-filters";
        internal const string EnvSessionToken = "SAILWINDCOOP_MOD_SESSION";

        internal const string ModeToken = "token";
        internal const string ModeManual = "manual";

        internal const long TokenTtlSeconds = 10 * 60;
        internal const long ManualTtlSeconds = 15 * 60;
        internal const long FutureSkewSeconds = 60;

        internal const string CoopGuid = "com.sailwind.coop";
        internal const string DevConsoleGuid = "com.sailwind.coop.devconsole";

        // AppDomain contract keys between SailwindCoop.Patcher and SailwindCoop.dll.
        internal const string CapabilityVersionKey = "SailwindCoop.Patcher.SessionFilterCapabilityVersion";
        internal const string AppliedKey = "SailwindCoop.Patcher.SessionFilterApplied";
        internal const string ErrorKey = "SailwindCoop.Patcher.SessionFilterError";
        internal const string SuppressedServerKey = "SailwindCoop.Patcher.SuppressedServer";
        internal const string SuppressedGuidsKey = "SailwindCoop.Patcher.SuppressedGuids";
        internal const string SuppressedPluginPathsKey = "SailwindCoop.Patcher.SuppressedPluginPaths";

        private const string Header = "SailwindCoop session filter 1";
        private const string FilePrefix = "session-filter.";
        private const string FileSuffix = ".tsv";
        private const string ManualFileName = "session-filter.manual.tsv";
        private const string ClaimedMarker = ".claimed-";

        internal sealed class Payload
        {
            public string Mode = "";
            public string Token = "";
            public long CreatedUtcSeconds;
            public string ServerLabel = "";
            public readonly List<string> SuppressGuids = new List<string>();
            public readonly List<string> KeepGuids = new List<string>();
        }

        internal sealed class SuppressedPluginLocation
        {
            public string Guid = "";
            public string FullPath = "";
        }

        internal sealed class DiscoveredPluginMeta
        {
            public string Guid = "";
            public string Name = "";
            public string Version = "";
            public string AssemblyPath = "";
            public readonly List<string> HardDependencies = new List<string>();
            public readonly List<string> Incompatibilities = new List<string>();
        }

        internal sealed class FilterPlan
        {
            public bool CanSuppress;
            public string Problem = "";
            public readonly List<string> SuppressGuids = new List<string>();
            public readonly List<string> CascadedGuids = new List<string>();
            public readonly List<string> KeepGuids = new List<string>();
            public readonly List<string> Warnings = new List<string>();
        }

        internal static string SessionFiltersRoot(string cachePath) =>
            Path.Combine(Path.Combine(cachePath, "SailwindCoop"), FolderName);

        internal static string TokenFilePath(string filtersRoot, string token) =>
            Path.Combine(filtersRoot, FilePrefix + token + FileSuffix);

        internal static string ManualFilePath(string filtersRoot) =>
            Path.Combine(filtersRoot, ManualFileName);

        internal static long UtcNowUnixSeconds() =>
            (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        internal static string NewToken() => Guid.NewGuid().ToString("N");

        internal static bool IsValidToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length != 32) return false;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            }
            return true;
        }

        internal static bool IsCoreProtectedGuid(string guid) =>
            string.Equals(guid, CoopGuid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guid, DevConsoleGuid, StringComparison.OrdinalIgnoreCase);

        // AppDomain publication & query helpers

        internal static void PublishCapability(int version, string verifyError)
        {
            AppDomain.CurrentDomain.SetData(CapabilityVersionKey, version);
            if (!string.IsNullOrEmpty(verifyError))
                AppDomain.CurrentDomain.SetData(ErrorKey, verifyError);
        }

        internal static void PublishActivation(bool applied, string serverLabel, string[] suppressedGuids,
            SuppressedPluginLocation[] suppressedPaths, string error)
        {
            AppDomain.CurrentDomain.SetData(AppliedKey, applied);
            AppDomain.CurrentDomain.SetData(ErrorKey, error ?? "");
            AppDomain.CurrentDomain.SetData(SuppressedServerKey, serverLabel ?? "");
            AppDomain.CurrentDomain.SetData(SuppressedGuidsKey, suppressedGuids ?? new string[0]);
            string[] encoded = suppressedPaths == null
                ? new string[0]
                : suppressedPaths
                    .Where(p => p != null && !string.IsNullOrEmpty(p.Guid) && !string.IsNullOrEmpty(p.FullPath))
                    .Select(p => p.Guid + "\t" + p.FullPath)
                    .ToArray();
            AppDomain.CurrentDomain.SetData(SuppressedPluginPathsKey, encoded);
        }

        internal static int CapabilityVersion =>
            AppDomain.CurrentDomain.GetData(CapabilityVersionKey) is int v ? v : 0;

        internal static bool IsCapabilityReady => CapabilityVersion >= CurrentCapabilityVersion;

        internal static bool IsApplied =>
            AppDomain.CurrentDomain.GetData(AppliedKey) is bool b && b;

        internal static string LastError =>
            AppDomain.CurrentDomain.GetData(ErrorKey) as string ?? "";

        internal static string ActiveServer =>
            AppDomain.CurrentDomain.GetData(SuppressedServerKey) as string ?? "";

        internal static string[] ActiveSuppressedGuids =>
            AppDomain.CurrentDomain.GetData(SuppressedGuidsKey) as string[] ?? new string[0];

        internal static bool IsActive => IsApplied && ActiveSuppressedGuids.Length > 0;

        internal static string RestartSummary(string version, string mods, int disabled, string note)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(version)) parts.Add("Co-op v" + version);
            if (!string.IsNullOrEmpty(mods)) parts.Add("host mods");
            if (disabled > 0) parts.Add("skip " + disabled + " extras");
            string text = parts.Count == 0 ? "Mod changes" : string.Join(" + ", parts.ToArray());
            if (!string.IsNullOrWhiteSpace(note)) text += "\nCheck mod warnings in F8.";
            return text;
        }

        internal static List<SuppressedPluginLocation> ActiveSuppressedPluginPaths()
        {
            var list = new List<SuppressedPluginLocation>();
            string[] raw = AppDomain.CurrentDomain.GetData(SuppressedPluginPathsKey) as string[];
            if (raw == null) return list;
            foreach (string row in raw)
            {
                if (string.IsNullOrEmpty(row)) continue;
                int tab = row.IndexOf('\t');
                if (tab <= 0 || tab >= row.Length - 1) continue;
                list.Add(new SuppressedPluginLocation
                {
                    Guid = row.Substring(0, tab),
                    FullPath = row.Substring(tab + 1),
                });
            }
            return list;
        }

        internal static bool TryFindSuppressedPluginInside(string directoryFullPath, out SuppressedPluginLocation match) =>
            TryFindSuppressedPluginInside(directoryFullPath, ActiveSuppressedPluginPaths(), out match);

        internal static bool TryFindSuppressedPluginInside(string directoryFullPath,
            IEnumerable<SuppressedPluginLocation> suppressed, out SuppressedPluginLocation match)
        {
            match = null;
            if (string.IsNullOrWhiteSpace(directoryFullPath) || suppressed == null) return false;
            string dir = Path.GetFullPath(directoryFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string dirPrefix = dir + Path.DirectorySeparatorChar;
            foreach (SuppressedPluginLocation item in suppressed)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.FullPath)) continue;
                string full;
                try { full = Path.GetFullPath(item.FullPath); }
                catch { continue; }
                if (string.Equals(full, dir, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    match = item;
                    return true;
                }
            }
            return false;
        }

        // File serialization & atomic one-shot claim

        internal static string WriteTokenFilter(string filtersRoot, string token, string serverLabel,
            IEnumerable<string> suppressGuids, IEnumerable<string> keepGuids, long nowUtcSeconds)
        {
            if (!IsValidToken(token)) throw new ArgumentException("Invalid session token.", nameof(token));
            string path = TokenFilePath(filtersRoot, token);
            WriteFile(path, ModeToken, token, serverLabel, suppressGuids, keepGuids, nowUtcSeconds);
            return path;
        }

        internal static string WriteManualFilter(string filtersRoot, string serverLabel,
            IEnumerable<string> suppressGuids, IEnumerable<string> keepGuids, long nowUtcSeconds)
        {
            string token = NewToken();
            string path = ManualFilePath(filtersRoot);
            WriteFile(path, ModeManual, token, serverLabel, suppressGuids, keepGuids, nowUtcSeconds);
            return path;
        }

        internal static void WriteStagedFilter(string stagedFilePath, string token, string serverLabel,
            IEnumerable<string> suppressGuids, IEnumerable<string> keepGuids, long nowUtcSeconds, bool manual)
        {
            if (!IsValidToken(token)) throw new ArgumentException("Invalid session token.", nameof(token));
            WriteFile(stagedFilePath, manual ? ModeManual : ModeToken, token, serverLabel, suppressGuids, keepGuids, nowUtcSeconds);
        }

        private static void WriteFile(string path, string mode, string token, string serverLabel,
            IEnumerable<string> suppressGuids, IEnumerable<string> keepGuids, long nowUtcSeconds)
        {
            var suppress = NormalizeGuids(suppressGuids, rejectCore: true);
            if (suppress.Count == 0)
                throw new InvalidDataException("Session filter requires at least one non-protected plugin GUID.");
            var keep = NormalizeGuids(keepGuids, rejectCore: false);

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var lines = new List<string>(2 + suppress.Count + keep.Count)
            {
                Header,
                "META\t" + mode + "\t" + token + "\t" +
                nowUtcSeconds.ToString(CultureInfo.InvariantCulture) + "\t" +
                SanitizeField(serverLabel)
            };
            foreach (string guid in suppress) lines.Add("SUPPRESS\t" + guid);
            foreach (string guid in keep) lines.Add("KEEP\t" + guid);

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, lines.ToArray(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        internal static void InvalidateAllPending(string filtersRoot)
        {
            if (string.IsNullOrWhiteSpace(filtersRoot) || !Directory.Exists(filtersRoot)) return;
            try
            {
                foreach (string file in Directory.GetFiles(filtersRoot, FilePrefix + "*" + FileSuffix))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        internal static void SweepStale(string filtersRoot, long nowUtcSeconds)
        {
            if (string.IsNullOrWhiteSpace(filtersRoot) || !Directory.Exists(filtersRoot)) return;
            long maxAge = Math.Max(TokenTtlSeconds, ManualTtlSeconds) + 60;
            try
            {
                foreach (string file in Directory.GetFiles(filtersRoot))
                {
                    string name = Path.GetFileName(file);
                    bool isFilter = name.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase) &&
                                    name.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase);
                    bool isClaimed = name.IndexOf(ClaimedMarker, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isTemp = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                    if (!isFilter && !isClaimed && !isTemp) continue;
                    try
                    {
                        if (isFilter)
                        {
                            long created = TryReadCreatedUtcSeconds(file);
                            if (created != 0 && (created < 0 || nowUtcSeconds - created > maxAge || created > nowUtcSeconds + FutureSkewSeconds))
                                File.Delete(file);
                        }
                        else
                        {
                            long realNow = UtcNowUnixSeconds();
                            long written = (long)(File.GetLastWriteTimeUtc(file) -
                                new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                            if (realNow - written > maxAge || written > realNow + FutureSkewSeconds)
                                File.Delete(file);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static long TryReadCreatedUtcSeconds(string file)
        {
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string h = reader.ReadLine();
                    if (h != Header) return -1;
                    string meta = reader.ReadLine();
                    if (string.IsNullOrEmpty(meta)) return -1;
                    string[] parts = meta.Split('\t');
                    if (parts.Length == 5 && parts[0] == "META" &&
                        long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long created) &&
                        created > 0)
                        return created;
                }
            }
            catch { return 0; } // A concurrent claim or publish is not evidence that the file is stale.
            return -1;
        }

        /// <summary>
        /// Atomically claims and consumes a one-shot session filter for this launch.
        /// When <paramref name="envToken"/> is present, ONLY the matching token file is accepted;
        /// a missing or mismatched token is rejected unconditionally without falling back to manual mode.
        /// </summary>
        internal static Payload ClaimForLaunch(string filtersRoot, string envToken, int pid,
            long nowUtcSeconds, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(filtersRoot) || !Directory.Exists(filtersRoot))
            {
                if (!string.IsNullOrEmpty(envToken))
                    log?.Invoke("Session filter token was supplied, but no session-filter directory exists.");
                return null;
            }

            // Serialize scavenging with promotion and claims. On Windows a reader of a
            // different token can otherwise hold the candidate open across its rename.
            using var lease = ManagedModOverrides.LockProfile(filtersRoot);
            bool hasToken = envToken != null;
            string candidate;
            string expectedMode;
            long ttl;
            if (hasToken)
            {
                if (!IsValidToken(envToken))
                {
                    log?.Invoke("Rejected malformed session filter token in environment.");
                    SweepStale(filtersRoot, nowUtcSeconds);
                    return null;
                }
                candidate = TokenFilePath(filtersRoot, envToken);
                expectedMode = ModeToken;
                ttl = TokenTtlSeconds;
            }
            else
            {
                candidate = ManualFilePath(filtersRoot);
                expectedMode = ModeManual;
                ttl = ManualTtlSeconds;
            }

            Payload result = null;
            string claimed = candidate + ClaimedMarker + pid.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            bool moved = false;
            try
            {
                if (File.Exists(candidate))
                {
                    try
                    {
                        File.Move(candidate, claimed);
                        moved = true;
                    }
                    catch (FileNotFoundException) { }
                    catch (IOException) { }
                }

                if (moved)
                {
                    Payload parsed = Parse(File.ReadAllLines(claimed, Encoding.UTF8));
                    if (!string.Equals(parsed.Mode, expectedMode, StringComparison.Ordinal))
                    {
                        log?.Invoke("Ignored session filter with unexpected mode '" + parsed.Mode + "'.");
                    }
                    else if (hasToken && !string.Equals(parsed.Token, envToken, StringComparison.Ordinal))
                    {
                        log?.Invoke("Ignored session filter with mismatched token.");
                    }
                    else if (parsed.CreatedUtcSeconds > nowUtcSeconds + FutureSkewSeconds)
                    {
                        log?.Invoke("Ignored session filter with future timestamp.");
                    }
                    else if (nowUtcSeconds - parsed.CreatedUtcSeconds > ttl)
                    {
                        log?.Invoke("Ignored expired session filter.");
                    }
                    else
                    {
                        result = parsed;
                    }
                }
                else if (hasToken)
                {
                    log?.Invoke("Session filter token had no matching filter file; loading all mods.");
                }
            }
            catch (Exception e)
            {
                log?.Invoke("Ignored invalid session filter: " + e.Message);
            }
            finally
            {
                if (moved)
                {
                    try { if (File.Exists(claimed)) File.Delete(claimed); } catch { }
                }
                SweepStale(filtersRoot, nowUtcSeconds);
            }
            return result;
        }

        internal static Payload Parse(string[] lines)
        {
            if (lines == null || lines.Length < 3 || lines[0] != Header)
                throw new InvalidDataException("unrecognized header");
            var payload = new Payload();
            bool sawMeta = false;
            var seenSuppress = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                string[] parts = line.Split('\t');
                if (parts[0] == "META" && parts.Length == 5 && !sawMeta)
                {
                    if (parts[1] != ModeToken && parts[1] != ModeManual)
                        throw new InvalidDataException("unknown mode");
                    if (!IsValidToken(parts[2]))
                        throw new InvalidDataException("invalid token");
                    if (!long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long created) || created <= 0)
                        throw new InvalidDataException("invalid timestamp");
                    payload.Mode = parts[1];
                    payload.Token = parts[2];
                    payload.CreatedUtcSeconds = created;
                    payload.ServerLabel = parts[4];
                    sawMeta = true;
                }
                else if (parts[0] == "SUPPRESS" && parts.Length == 2 && sawMeta)
                {
                    string guid = parts[1].Trim();
                    if (guid.Length == 0 || IsCoreProtectedGuid(guid))
                        throw new InvalidDataException("invalid suppress GUID");
                    if (seenSuppress.Add(guid)) payload.SuppressGuids.Add(guid);
                }
                else if (parts[0] == "KEEP" && parts.Length == 2 && sawMeta)
                {
                    string guid = parts[1].Trim();
                    if (guid.Length == 0) throw new InvalidDataException("empty keep GUID");
                    if (seenKeep.Add(guid)) payload.KeepGuids.Add(guid);
                }
                else
                {
                    throw new InvalidDataException("malformed row at line " + (i + 1));
                }
            }
            if (!sawMeta || payload.SuppressGuids.Count == 0 || seenKeep.Overlaps(seenSuppress))
                throw new InvalidDataException("incomplete session filter");
            return payload;
        }

        // Cecil verification of Chainloader.Start() (no Unity types loaded)

        internal static bool VerifyChainloaderAssembly(string bepInExDllPath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(bepInExDllPath) || !File.Exists(bepInExDllPath))
            {
                error = "BepInEx.dll was not found.";
                return false;
            }
            try
            {
                using (var assembly = AssemblyDefinition.ReadAssembly(bepInExDllPath))
                {
                    TypeDefinition chainloader = assembly.MainModule.GetType("BepInEx.Bootstrap.Chainloader");
                    if (chainloader == null)
                    {
                        error = "BepInEx.Bootstrap.Chainloader was not found.";
                        return false;
                    }
                    MethodDefinition start = chainloader.Methods.FirstOrDefault(
                        m => m.Name == "Start" && m.IsStatic && m.Parameters.Count == 0);
                    if (start == null || !start.HasBody)
                    {
                        error = "Chainloader.Start() was not found.";
                        return false;
                    }
                    int matches = 0;
                    foreach (Instruction ins in start.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Call) continue;
                        if (!(ins.Operand is MethodReference mr)) continue;
                        if (mr is GenericInstanceMethod instance && instance.GenericArguments.Count == 1 &&
                            instance.GenericArguments[0].FullName == "BepInEx.PluginInfo" &&
                            mr.ReturnType is GenericInstanceType map &&
                            map.ElementType.FullName == "System.Collections.Generic.Dictionary`2" &&
                            map.GenericArguments[0].FullName == "System.String" &&
                            map.GenericArguments[1] is GenericInstanceType list &&
                            list.ElementType.FullName == "System.Collections.Generic.List`1" &&
                            list.GenericArguments[0] is GenericParameter item && item.Position == 0 &&
                            mr.Name == "FindPluginTypes" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "BepInEx.Bootstrap.TypeLoader")
                        {
                            matches++;
                        }
                    }
                    if (matches != 1)
                    {
                        error = "Expected exactly 1 TypeLoader.FindPluginTypes call in Chainloader.Start(), found " + matches + ".";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception e)
            {
                error = "Could not inspect BepInEx.dll: " + e.Message;
                return false;
            }
        }

        // Post-discovery in-memory filtering inside Chainloader.Start()

        /// <summary>
        /// Filters the dictionary returned by <c>TypeLoader.FindPluginTypes&lt;PluginInfo&gt;</c>.
        /// Records suppressed plugin paths using the dictionary keys (<c>pair.Key</c>) because
        /// <c>PluginInfo.Location</c> is not populated until after <c>FindPluginTypes</c> returns.
        /// Never mutates or returns partial results on error.
        /// </summary>
        internal static Dictionary<string, List<PluginInfo>> FilterDiscovered(
            Dictionary<string, List<PluginInfo>> discovered,
            Payload active,
            out SuppressedPluginLocation[] suppressedPaths,
            out string error)
        {
            suppressedPaths = new SuppressedPluginLocation[0];
            error = null;
            if (discovered == null || active == null || active.SuppressGuids.Count == 0)
                return discovered;

            try
            {
                var suppressSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string guid in active.SuppressGuids)
                    if (!string.IsNullOrWhiteSpace(guid) && !IsCoreProtectedGuid(guid.Trim()))
                        suppressSet.Add(guid.Trim());
                if (suppressSet.Count == 0) return discovered;

                var keepSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CoopGuid, DevConsoleGuid };
                foreach (string guid in active.KeepGuids)
                    if (!string.IsNullOrWhiteSpace(guid))
                        keepSet.Add(guid.Trim());
                if (keepSet.Overlaps(suppressSet))
                    throw new InvalidDataException("A required plugin is also marked for suppression.");

                // Re-validate hard-dependency invariants before committing any removal.
                var requiredBy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, List<PluginInfo>> pair in discovered)
                {
                    if (pair.Value == null) continue;
                    foreach (PluginInfo info in pair.Value)
                    {
                        string guid = info?.Metadata?.GUID?.Trim();
                        if (string.IsNullOrEmpty(guid)) continue;
                        if (suppressSet.Contains(guid)) continue;
                        if (info.Dependencies == null) continue;
                        foreach (BepInDependency dep in info.Dependencies)
                        {
                            if (dep == null) continue;
                            if ((dep.Flags & BepInDependency.DependencyFlags.HardDependency) == 0) continue;
                            string depGuid = dep.DependencyGUID?.Trim();
                            if (string.IsNullOrEmpty(depGuid)) continue;
                            if (!requiredBy.TryGetValue(depGuid, out var users))
                                requiredBy.Add(depGuid, users = new List<string>());
                            users.Add(guid);
                        }
                    }
                }

                var affected = new HashSet<string>(suppressSet, StringComparer.OrdinalIgnoreCase);
                var queue = new Queue<string>(affected);
                while (queue.Count > 0)
                {
                    string dep = queue.Dequeue();
                    if (!requiredBy.TryGetValue(dep, out var users)) continue;
                    foreach (string guid in users)
                    {
                        if (keepSet.Contains(guid))
                            throw new InvalidDataException("Retained plugin '" + guid + "' requires disabled dependency '" + dep + "'.");
                        if (affected.Add(guid)) queue.Enqueue(guid);
                    }
                }

                var filtered = new Dictionary<string, List<PluginInfo>>(discovered.Count, discovered.Comparer);
                var suppressed = new List<SuppressedPluginLocation>();
                foreach (KeyValuePair<string, List<PluginInfo>> pair in discovered)
                {
                    if (pair.Value == null) continue;
                    var kept = new List<PluginInfo>(pair.Value.Count);
                    foreach (PluginInfo info in pair.Value)
                    {
                        string guid = info?.Metadata?.GUID?.Trim();
                        if (!string.IsNullOrEmpty(guid) && suppressSet.Contains(guid))
                        {
                            suppressed.Add(new SuppressedPluginLocation
                            {
                                Guid = guid,
                                FullPath = Path.GetFullPath(pair.Key),
                            });
                        }
                        else
                        {
                            kept.Add(info);
                        }
                    }
                    if (kept.Count > 0)
                        filtered[pair.Key] = kept;
                }

                if (suppressed.Count == 0) throw new InvalidDataException("None of the selected plugins were discovered.");
                suppressedPaths = suppressed.ToArray();
                return filtered;
            }
            catch (Exception e)
            {
                error = "Session filter failed: " + e.Message;
                suppressedPaths = new SuppressedPluginLocation[0];
                return discovered;
            }
        }

        // Cecil metadata inspection for prospective staged DLLs

        internal static List<DiscoveredPluginMeta> InspectAssemblyPlugins(string dllPath)
        {
            var list = new List<DiscoveredPluginMeta>();
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath)) return list;
            try
            {
                string full = Path.GetFullPath(dllPath);
                using (var resolver = new DefaultAssemblyResolver())
                {
                    resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(BepInDependency).Assembly.Location));
                    using var assembly = AssemblyDefinition.ReadAssembly(full, new ReaderParameters { AssemblyResolver = resolver });
                    foreach (TypeDefinition type in assembly.MainModule.Types)
                    {
                        if (type == null || !type.HasCustomAttributes) continue;
                        CustomAttribute pluginAttr = type.CustomAttributes.FirstOrDefault(
                            a => a.AttributeType != null && a.AttributeType.FullName == "BepInEx.BepInPlugin");
                        if (pluginAttr == null || pluginAttr.ConstructorArguments.Count < 3) continue;

                        string guid = (pluginAttr.ConstructorArguments[0].Value as string ?? "").Trim();
                        string name = (pluginAttr.ConstructorArguments[1].Value as string ?? "").Trim();
                        string version = (pluginAttr.ConstructorArguments[2].Value as string ?? "").Trim();
                        if (guid.Length == 0) continue;

                        var meta = new DiscoveredPluginMeta
                        {
                            Guid = guid,
                            Name = name,
                            Version = version,
                            AssemblyPath = full,
                        };
                        foreach (CustomAttribute attr in type.CustomAttributes)
                        {
                            if (attr.AttributeType == null) continue;
                            if (attr.AttributeType.FullName == "BepInEx.BepInDependency" && attr.ConstructorArguments.Count >= 1)
                            {
                                string depGuid = (attr.ConstructorArguments[0].Value as string ?? "").Trim();
                                if (depGuid.Length == 0) continue;
                                bool isHard = true;
                                if (attr.ConstructorArguments.Count >= 2 && attr.ConstructorArguments[1].Value is int flags)
                                    isHard = (flags & (int)BepInDependency.DependencyFlags.HardDependency) != 0;
                                if (isHard && !meta.HardDependencies.Contains(depGuid, StringComparer.OrdinalIgnoreCase))
                                    meta.HardDependencies.Add(depGuid);
                            }
                            else if (attr.AttributeType.FullName == "BepInEx.BepInIncompatibility" && attr.ConstructorArguments.Count >= 1)
                            {
                                string incGuid = (attr.ConstructorArguments[0].Value as string ?? "").Trim();
                                if (incGuid.Length > 0 && !meta.Incompatibilities.Contains(incGuid, StringComparer.OrdinalIgnoreCase))
                                    meta.Incompatibilities.Add(incGuid);
                            }
                        }
                        list.Add(meta);
                    }
                }
            }
            catch (BadImageFormatException) { } // Native library
            return list;
        }

        // Prospective hard-dependency planner

        internal static FilterPlan BuildPlan(
            IEnumerable<DiscoveredPluginMeta> loadedPlugins,
            IEnumerable<string> prohibitedGuids,
            bool prohibitedAuthoritativeComplete,
            int prohibitedTotal,
            IEnumerable<string> serverCatalogGuids,
            IEnumerable<string> protectedExcludeGuids,
            IEnumerable<DiscoveredPluginMeta> stagedIncomingPlugins = null)
        {
            var plan = new FilterPlan();

            var prohibited = new List<string>();
            var prohibitedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (prohibitedGuids != null)
            {
                foreach (string raw in prohibitedGuids)
                {
                    string g = (raw ?? "").Trim();
                    if (g.Length > 0 && prohibitedSet.Add(g)) prohibited.Add(g);
                }
            }

            if (!prohibitedAuthoritativeComplete)
            {
                plan.Problem = prohibitedTotal > 0
                    ? "The server's disallowed mod list was incomplete or truncated; disable the extra mods manually."
                    : "The server did not provide a complete list of disallowed mods; match mods manually.";
                return plan;
            }
            if (prohibitedTotal <= 0 || prohibited.Count != prohibitedTotal)
            {
                plan.Problem = "The server's disallowed mod list count did not match; disable the extra mods manually.";
                return plan;
            }

            var loadedByGuid = new Dictionary<string, DiscoveredPluginMeta>(StringComparer.OrdinalIgnoreCase);
            if (loadedPlugins != null)
            {
                foreach (DiscoveredPluginMeta meta in loadedPlugins)
                {
                    if (meta == null || string.IsNullOrWhiteSpace(meta.Guid)) continue;
                    string g = meta.Guid.Trim();
                    if (!loadedByGuid.ContainsKey(g)) loadedByGuid[g] = meta;
                }
            }

            var serverSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (serverCatalogGuids != null)
                foreach (string raw in serverCatalogGuids)
                    if (!string.IsNullOrWhiteSpace(raw)) serverSet.Add(raw.Trim());

            var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (protectedExcludeGuids != null)
                foreach (string raw in protectedExcludeGuids)
                    if (!string.IsNullOrWhiteSpace(raw)) excludedSet.Add(raw.Trim());

            // Intersect server-prohibited GUIDs with locally loaded plugins.
            var suppressSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string guid in prohibited)
            {
                if (!loadedByGuid.ContainsKey(guid)) continue;
                if (IsCoreProtectedGuid(guid))
                {
                    plan.Problem = "Cannot disable core plugin '" + guid + "'.";
                    return plan;
                }
                if (serverSet.Contains(guid))
                {
                    plan.Problem = "Server both lists and prohibits '" + guid + "'; match mods manually.";
                    return plan;
                }
                if (excludedSet.Contains(guid))
                {
                    plan.Problem = "Server prohibits locally excluded mod '" + guid + "'. Disable it manually or remove it from ModSyncExclude.";
                    return plan;
                }
                suppressSet.Add(guid);
            }

            if (suppressSet.Count == 0)
            {
                plan.Problem = "None of the server's prohibited mods are currently loaded.";
                return plan;
            }

            // Build prospective plugin map (loaded + newly staged incoming plugins for combo mode).
            var prospectiveByGuid = new Dictionary<string, DiscoveredPluginMeta>(loadedByGuid, StringComparer.OrdinalIgnoreCase);
            var keepSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CoopGuid, DevConsoleGuid };
            keepSet.UnionWith(serverSet);
            keepSet.UnionWith(excludedSet);
            if (stagedIncomingPlugins != null)
            {
                foreach (DiscoveredPluginMeta incoming in stagedIncomingPlugins)
                {
                    if (incoming == null || string.IsNullOrWhiteSpace(incoming.Guid)) continue;
                    string g = incoming.Guid.Trim();
                    if (prohibitedSet.Contains(g))
                    {
                        plan.Problem = "An incoming DLL includes prohibited plugin '" + g + "'.";
                        return plan;
                    }
                    prospectiveByGuid[g] = incoming;
                    keepSet.Add(g);
                }
            }

            // Transitive hard-dependency cascade: any non-kept, non-excluded loaded plugin whose hard dependency
            // is being suppressed must also be suppressed to avoid broken startup dependencies.
            var cascadedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (DiscoveredPluginMeta meta in prospectiveByGuid.Values)
                {
                    string g = meta.Guid.Trim();
                    if (suppressSet.Contains(g)) continue;
                    foreach (string dep in meta.HardDependencies)
                    {
                        if (!suppressSet.Contains(dep)) continue;
                        if (keepSet.Contains(g) && !excludedSet.Contains(g))
                        {
                            plan.Problem = "Required mod '" + g + "' depends on prohibited mod '" + dep + "'.";
                            return plan;
                        }
                        if (excludedSet.Contains(g))
                        {
                            plan.Problem = "Excluded mod '" + g + "' depends on prohibited mod '" + dep + "'. Disable them manually.";
                            return plan;
                        }
                        suppressSet.Add(g);
                        cascadedSet.Add(g);
                        changed = true;
                        break;
                    }
                }
            }

            // Check that no retained plugin (including staged incoming DLLs) has a hard dependency on any suppressed GUID.
            foreach (string keptGuid in keepSet)
            {
                if (!prospectiveByGuid.TryGetValue(keptGuid, out DiscoveredPluginMeta meta)) continue;
                foreach (string dep in meta.HardDependencies)
                {
                    if (suppressSet.Contains(dep))
                    {
                        plan.Problem = "Server mod '" + keptGuid + "' requires '" + dep + "', which would be disabled.";
                        return plan;
                    }
                }
            }

            // An incompatibility can hide a plugin from Chainloader.PluginInfos. Its
            // absence from the running game is not a guarantee it will stay disabled.
            plan.Warnings.Add("Plugins previously blocked by conflicts may load on the next launch.");

            // Warn if any suppressed plugin shares a DLL with a retained plugin.
            var retainedByPath = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (DiscoveredPluginMeta meta in loadedByGuid.Values)
            {
                if (suppressSet.Contains(meta.Guid.Trim()) || string.IsNullOrWhiteSpace(meta.AssemblyPath)) continue;
                string path = Path.GetFullPath(meta.AssemblyPath);
                if (!retainedByPath.TryGetValue(path, out var list)) retainedByPath[path] = list = new List<string>();
                list.Add(meta.Guid.Trim());
            }
            foreach (string guid in suppressSet)
            {
                if (!loadedByGuid.TryGetValue(guid, out DiscoveredPluginMeta meta) || string.IsNullOrWhiteSpace(meta.AssemblyPath))
                    continue;
                string path = Path.GetFullPath(meta.AssemblyPath);
                if (retainedByPath.TryGetValue(path, out var siblings))
                {
                    plan.Warnings.Add("'" + guid + "' shares " + Path.GetFileName(path) + " with " +
                        string.Join(", ", siblings.ToArray()) + "; the assembly remains loaded for the other plugin.");
                }
            }

            plan.SuppressGuids.AddRange(suppressSet.OrderBy(g => g, StringComparer.OrdinalIgnoreCase));
            plan.CascadedGuids.AddRange(cascadedSet.OrderBy(g => g, StringComparer.OrdinalIgnoreCase));
            plan.KeepGuids.AddRange(keepSet.OrderBy(g => g, StringComparer.OrdinalIgnoreCase));
            plan.CanSuppress = plan.SuppressGuids.Count > 0;
            return plan;
        }

        private static List<string> NormalizeGuids(IEnumerable<string> guids, bool rejectCore)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (guids == null) return list;
            foreach (string raw in guids)
            {
                string g = (raw ?? "").Trim();
                if (g.Length == 0 || g.IndexOf('\t') >= 0 || g.IndexOf('\r') >= 0 || g.IndexOf('\n') >= 0) continue;
                if (rejectCore && IsCoreProtectedGuid(g)) continue;
                if (seen.Add(g)) list.Add(g);
            }
            return list;
        }

        private static string SanitizeField(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }
}
#endif
