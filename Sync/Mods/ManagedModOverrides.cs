#if !THUNDERSTORE
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Keeps the mod versions taken from a server when a mod manager owns the plugins folder.
    /// Sailwind Mod Synchronizer copies its own packages over changed DLLs on every launch, so an
    /// update from the server would last for one session only. The new files are kept here, and
    /// SailwindCoop.Patcher puts them back before BepInEx loads the plugins.
    /// Compiled into both the plugin and the patcher, so it uses no Unity, game or BepInEx types.
    /// </summary>
    internal static class ManagedModOverrides
    {
        internal const string FolderName = "modsync-overrides";
        private const string IndexName = "index.tsv";
        private const string Header = "SailwindCoop mod overrides 1";
        private const string Absent = "-";
        private const string Marker = ".coop-";

        // A self-update is prepared on a worker thread while the game thread may install mods.
        private static readonly object IndexGate = new object();

        // The preloader, client, self-updater and detached PowerShell applier can belong
        // to different processes using the same profile. Keep the lock outside pruned trees.
        internal static IDisposable LockProfile(string operationRoot)
        {
            if (string.IsNullOrEmpty(operationRoot)) return null;
            string dir = Path.GetDirectoryName(Full(operationRoot));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, ".modsync.lock");
            for (int attempt = 0; ; ++attempt)
            {
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (attempt < 200) { System.Threading.Thread.Sleep(50); }
            }
        }

        private sealed class Row
        {
            public string Path;     // relative to the plugins folder, with '/'
            public string Original; // the manager's file, or Absent
            public string Wanted;   // the server's file, or Absent
        }

        private sealed class Group
        {
            public string Target;
            public string Replace;
            public readonly List<Row> Rows = new List<Row>();
        }

        /// <summary>A prepared override: publish it only once the update itself is installed or queued.</summary>
        internal sealed class Prepared
        {
            internal string Root;
            internal string Target, Replace;
            internal readonly List<string[]> Rows = new List<string[]>();
        }

        internal static string RootUnder(string cachePath) =>
            Path.Combine(Path.Combine(cachePath, "SailwindCoop"), FolderName);

        /// <summary>
        /// True for a profile of Sailwind Mod Synchronizer: <c>packs/&lt;id&gt;/instance/BepInEx</c> with
        /// <c>modpack.json</c> beside <c>instance</c>. Other managers do not restore files at launch, and there a
        /// player who reinstalls a version by hand must get exactly that version.
        /// </summary>
        internal static bool IsRestoringProfile(string bepInExRoot)
        {
            try
            {
                var instance = new DirectoryInfo(Path.GetFullPath(bepInExRoot)).Parent;
                return instance?.Parent != null &&
                    string.Equals(instance.Name, "instance", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(instance.Parent.FullName, "modpack.json"));
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Copies the new files of one mod and notes which files they replace. Call while
        /// <paramref name="replacePath"/> still holds the old version.
        /// </summary>
        internal static Prepared Prepare(string root, string pluginsRoot, string replacePath, string targetPath, string stagedPath)
        {
            string plugins = Full(pluginsRoot);
            var result = new Prepared { Root = root, Target = Relative(plugins, targetPath), Replace = Relative(plugins, replacePath) };
            var known = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
            foreach (Group group in Read(root))
                if (Overlaps(group, result.Target, result.Replace))
                    foreach (Row row in group.Rows) known[row.Path] = row;

            var wanted = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string files = Path.Combine(root, "files");
            Directory.CreateDirectory(files);
            foreach (string file in FilesOf(stagedPath))
            {
                string path = Directory.Exists(stagedPath)
                    ? result.Target + "/" + Relative(Full(stagedPath), file)
                    : result.Target;
                if (Path.GetFileName(file).StartsWith(Marker, StringComparison.OrdinalIgnoreCase)) continue;
                string hash = HashOf(file);
                string stored = Path.Combine(files, hash);
                if (HashOf(stored) != hash) File.Copy(file, stored, overwrite: true);
                wanted[path] = hash;
            }
            // Only a DLL is ever removed: anything else left behind is harmless and may be the player's own file.
            foreach (string file in FilesOf(replacePath))
            {
                string path = Relative(plugins, file);
                if (IsDll(path) && !wanted.ContainsKey(path)) wanted[path] = Absent;
            }
            foreach (Row row in known.Values)
                if (IsDll(row.Path) && !wanted.ContainsKey(row.Path)) wanted[row.Path] = Absent;

            foreach (var pair in wanted)
            {
                string current = HashOf(Resolve(plugins, pair.Key));
                // A second update replaces the server's previous version, while the manager still restores its own.
                string original = known.TryGetValue(pair.Key, out Row row) && row.Wanted == current ? row.Original : current;
                if (original == Absent && pair.Value == Absent) continue;
                // An unchanged DLL stays listed: it shows later that the manager moved to another version.
                if (original == pair.Value && !IsDll(pair.Key)) continue;
                result.Rows.Add(new[] { pair.Key, original, pair.Value });
            }
            return result;
        }

        // The update itself must not fail because it could not be kept for the next launch.
        internal static Prepared TryPrepare(string root, string pluginsRoot, string replacePath, string targetPath,
            string stagedPath, Action<string> log)
        {
            if (string.IsNullOrEmpty(root)) return null;
            try { return Prepare(root, pluginsRoot, replacePath, targetPath, stagedPath); }
            catch (Exception e) { log?.Invoke(NotKept + e.Message); return null; }
        }

        internal static void TryPublish(Prepared prepared, Action<string> log)
        {
            try { Publish(prepared); }
            catch (Exception e) { log?.Invoke(NotKept + e.Message); }
        }

        private const string NotKept = "the update will not survive the next launch from the mod manager: ";

        internal static void Publish(Prepared prepared)
        {
            if (prepared == null) return;
            lock (IndexGate) PublishLocked(prepared);
        }

        private static void PublishLocked(Prepared prepared)
        {
            List<Group> groups = Read(prepared.Root);
            groups.RemoveAll(g => Overlaps(g, prepared.Target, prepared.Replace));
            // The server and the manager agree on the version: there is nothing to keep.
            if (prepared.Rows.Exists(r => r[1] != r[2]))
            {
                var group = new Group { Target = prepared.Target, Replace = prepared.Replace };
                foreach (string[] row in prepared.Rows)
                    group.Rows.Add(new Row { Path = row[0], Original = row[1], Wanted = row[2] });
                groups.Add(group);
            }
            Write(prepared.Root, groups);
        }

        /// <summary>
        /// Restores the server's versions where the manager put its own files back. A mod whose DLL is
        /// neither version was changed on purpose, so its override is dropped. A mod whose DLL is gone is
        /// disabled and stays disabled. Returns the number of mods restored.
        /// </summary>
        internal static int Apply(string root, string pluginsRoot, Action<string> log)
        {
            using var lease = LockProfile(root);
            List<Group> groups;
            try { groups = Read(root); }
            catch (Exception e) when (e is InvalidDataException || e is IOException || e is UnauthorizedAccessException)
            {
                // An index we cannot read is not evidence that the cached files are unused.
                log?.Invoke(e.Message);
                return 0;
            }
            if (groups.Count == 0) { Prune(root, groups); return 0; }
            string plugins = Full(pluginsRoot);
            var kept = new List<Group>();
            int restored = 0;
            foreach (Group group in groups)
            {
                try
                {
                    var current = new string[group.Rows.Count];
                    bool changed = false, disabled = false, reverted = false, packaged = false, present = false;
                    for (int i = 0; i < current.Length; i++)
                    {
                        Row row = group.Rows[i];
                        current[i] = HashOf(Resolve(plugins, row.Path));
                        if (current[i] == row.Original && row.Original != row.Wanted) reverted = true;
                        if (!IsDll(row.Path)) continue;
                        packaged |= row.Original != Absent;
                        present |= current[i] != Absent;
                        if (current[i] == row.Original || current[i] == row.Wanted) continue;
                        if (current[i] == Absent) disabled = true;
                        else changed = true;
                    }
                    if (changed)
                    {
                        log?.Invoke("'" + group.Target + "' was changed in the mod manager; its version is used now.");
                        continue;
                    }
                    kept.Add(group);
                    // The server may ship the DLL under another path, so no single missing file shows this case.
                    if (disabled || packaged && !present || !reverted) continue;

                    foreach (Row row in group.Rows)
                        if (row.Wanted != Absent && HashOf(Path.Combine(Path.Combine(root, "files"), row.Wanted)) != row.Wanted)
                            throw new InvalidDataException("a kept file is missing or damaged");
                    for (int i = 0; i < current.Length; i++)
                    {
                        Row row = group.Rows[i];
                        if (current[i] != row.Original || row.Original == row.Wanted) continue;
                        string path = Resolve(plugins, row.Path);
                        if (row.Wanted == Absent) { File.Delete(path); continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.Copy(Path.Combine(Path.Combine(root, "files"), row.Wanted), temp);
                            // BepInEx caches plugin metadata by write time.
                            File.SetLastWriteTimeUtc(temp, DateTime.UtcNow);
                            if (File.Exists(path)) File.Delete(path);
                            File.Move(temp, path);
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    }
                    restored++;
                    log?.Invoke("restored the server's version of '" + group.Target + "'.");
                }
                catch (Exception e)
                {
                    log?.Invoke("could not restore the server's version of '" + group.Target + "': " + e.Message);
                    if (!kept.Contains(group)) kept.Add(group);
                }
            }
            if (kept.Count != groups.Count) Write(root, kept);
            Prune(root, kept);
            return restored;
        }

        private static bool Overlaps(Group group, string target, string replace) =>
            Same(group.Target, target) || Same(group.Target, replace) || Same(group.Replace, target) || Same(group.Replace, replace);

        private static List<Group> Read(string root)
        {
            var groups = new List<Group>();
            string index = Path.Combine(root, IndexName);
            // File.Exists also returns false for access errors, which must not authorize pruning.
            string[] lines;
            try { lines = File.ReadAllLines(index, Encoding.UTF8); }
            catch (FileNotFoundException) { return groups; }
            catch (DirectoryNotFoundException) { return groups; }
            if (lines.Length == 0 || lines[0] != Header) throw BadIndex();
            for (int i = 1; i < lines.Length; i++)
            {
                string[] parts = lines[i].Split('\t');
                if (parts.Length == 3 && parts[0] == "MOD" && parts[1].Length > 0 && parts[2].Length > 0)
                    groups.Add(new Group { Target = parts[1], Replace = parts[2] });
                // Prepare never emits a row that was and will remain absent. Accepting one
                // could turn a damaged index into apparent evidence of a user's version change.
                else if (parts.Length == 4 && parts[0] == "FILE" && groups.Count > 0 && parts[1].Length > 0 &&
                    IsHash(parts[2]) && IsHash(parts[3]) && (parts[2] != Absent || parts[3] != Absent))
                    groups[groups.Count - 1].Rows.Add(new Row { Path = parts[1], Original = parts[2], Wanted = parts[3] });
                else if (lines[i].Length > 0)
                    throw BadIndex();
            }
            // Publish never emits an empty MOD group. Do not prune a truncated last group.
            if (groups.Exists(group => group.Rows.Count == 0)) throw BadIndex();
            return groups;
        }

        private static InvalidDataException BadIndex() =>
            new InvalidDataException("The mod override index is unrecognized or incomplete; its files were left untouched.");

        private static void Write(string root, List<Group> groups)
        {
            Directory.CreateDirectory(root);
            string index = Path.Combine(root, IndexName);
            var lines = new List<string> { Header };
            foreach (Group group in groups)
            {
                lines.Add("MOD\t" + group.Target + "\t" + group.Replace);
                foreach (Row row in group.Rows)
                    lines.Add("FILE\t" + row.Path + "\t" + row.Original + "\t" + row.Wanted);
            }
            string temp = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, lines.ToArray(), new UTF8Encoding(false));
                if (File.Exists(index)) File.Replace(temp, index, null);
                else File.Move(temp, index);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // Only at game start: later, files of updates that are prepared but not published yet are stored here too.
        private static void Prune(string root, List<Group> groups)
        {
            string files = Path.Combine(root, "files");
            if (!Directory.Exists(files)) return;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Group group in groups)
                foreach (Row row in group.Rows) used.Add(row.Wanted);
            foreach (string file in Directory.GetFiles(files))
                if (!used.Contains(Path.GetFileName(file)))
                    try { File.Delete(file); } catch (Exception) { /* Removed at a later start. */ }
        }

        private static string[] FilesOf(string path)
        {
            if (Directory.Exists(path)) return Directory.GetFiles(path, "*", SearchOption.AllDirectories);
            return File.Exists(path) ? new[] { Path.GetFullPath(path) } : new string[0];
        }

        private static string HashOf(string file)
        {
            if (!File.Exists(file)) return Absent;
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static bool IsHash(string text)
        {
            if (text == Absent) return true;
            if (text.Length != 64) return false;
            foreach (char c in text)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        private static bool IsDll(string path) => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string Full(string directory) =>
            Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private static string Relative(string directory, string path)
        {
            string full = Full(path);
            if (!full.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                full.IndexOf('\t') >= 0)
                throw new InvalidDataException("path outside the plugins folder: " + path);
            return full.Substring(directory.Length + 1).Replace(Path.DirectorySeparatorChar, '/');
        }

        private static string Resolve(string plugins, string relative)
        {
            string full = Path.GetFullPath(Path.Combine(plugins, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(plugins + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("path outside the plugins folder: " + relative);
            return full;
        }
    }
}
#endif
