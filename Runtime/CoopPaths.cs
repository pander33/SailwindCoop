using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using BepInEx;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// New profiles live outside BepInEx and Unity's native saves. Existing independent packs and
    /// hosted worlds retain their original paths (Solo receipts pin both world and owner key).
    /// </summary>
    internal static class CoopPaths
    {
        private const string Folder = "SailwindCoop";
        private const string Bookmarks = "SailwindCoop.hosts.txt";
        private static string _profileRoot, _productName;

        internal static void SetProductName(string name) => _productName = name;

        /// <summary>Replaces <see cref="Paths.ConfigPath"/> for personal files. Fixed for the process.</summary>
        internal static string ProfileRoot => _profileRoot ??
            (_profileRoot = ResolveProcessProfileRoot());

        internal static bool OutsideGameFolder => IsOutside(Paths.GameRootPath, Paths.BepInExRootPath);

        /// <summary>Replaced by tests to simulate a folder that cannot be written.</summary>
        internal static Action<string> ProbeWrite = null;

        private static string ResolveProcessProfileRoot()
        {
#if ISOLATED_UNITY_QA
            return Paths.ConfigPath;
#else
            return Resolve(Paths.GameRootPath, Paths.BepInExRootPath, Paths.ConfigPath, DefaultPersistentRoot());
#endif
        }

        internal static string DefaultPersistentRoot()
        {
            // Only a positively identified retail game may use the player's production profile.
            string product = _productName;
            if (string.IsNullOrWhiteSpace(product) || string.Equals(product, "unknown", StringComparison.OrdinalIgnoreCase))
                return null;
            string localAppData = null;
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { }
            if (string.IsNullOrWhiteSpace(localAppData)) return null;
            if (string.Equals(product, "Sailwind", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(localAppData, Folder, "profile");
            return Path.Combine(localAppData, Folder, "profiles", SanitizeSegment(product));
        }

        private static string SanitizeSegment(string value)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = value.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == '.' && i == chars.Length - 1)
                    chars[i] = '_';
            string result = new string(chars).Trim();
            return string.IsNullOrEmpty(result) ? "default" : result;
        }

        internal static string Resolve(string gameRoot, string bepInExRoot, string packConfig) =>
            Resolve(gameRoot, bepInExRoot, packConfig, null);

        internal static string Resolve(string gameRoot, string bepInExRoot, string packConfig, string persistentRoot)
        {
            string source = packConfig;
            try
            {
                if (string.IsNullOrWhiteSpace(packConfig)) return packConfig;
                bool outside = IsOutside(gameRoot, bepInExRoot);
                if (outside)
                {
                    if (Inspect(packConfig).HasCharacter) return packConfig;
                    source = Path.Combine(Path.GetFullPath(gameRoot), "BepInEx", "config");
                }
                if (string.IsNullOrWhiteSpace(persistentRoot))
                {
                    if (!outside || Inspect(source).HasCharacter) return source;
                    try { ProbeWritable(Path.Combine(source, Folder)); return source; }
                    catch (Exception) { return packConfig; }
                }

                string target = Path.GetFullPath(persistentRoot).TrimEnd('\\', '/');
                if (SamePath(source, target)) return source;
                // A published character is complete and is never moved again. Do not let an
                // unavailable lock send the player back to the old folder with another identity.
                if (Inspect(target).HasCharacter) return Inspect(source).Hosted ? source : target;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using var held = AcquireLock(target + ".lock");
                if (outside && Inspect(packConfig).HasCharacter) return packConfig;
                var legacy = Inspect(source);
                // A crash between parking a preferences-only folder and publishing its replacement
                // leaves the complete original here. Never infer completion from a staging directory.
                string previous = target + ".previous";
                if (!Directory.Exists(target) && Directory.Exists(previous)) Directory.Move(previous, target);
                var current = Inspect(target);
                if (!current.HasIdentity && !current.Hosted && legacy.Personal.Count != 0 &&
                    (legacy.HasIdentity || !current.HasOwnProfile))
                    Publish(source, legacy, target, previous);
                else if (!legacy.Hosted && !current.HasOwnProfile)
                    ProbeWritable(Path.Combine(target, Folder));

                return legacy.Hosted ? source : target;
            }
            catch (Exception)
            {
                // Without persistent storage a pack still needs a folder that it can write to.
                return string.IsNullOrWhiteSpace(persistentRoot) ? source : Resolve(gameRoot, bepInExRoot, packConfig, null);
            }
        }

        private static FileStream AcquireLock(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (attempt < 80) { Thread.Sleep(25); }
            }
        }

        private static void ProbeWritable(string folder)
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".write-" + Guid.NewGuid().ToString("N"));
            ProbeWrite?.Invoke(probe);
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }

        private sealed class Profile
        {
            internal readonly List<string> Personal = new List<string>();
            internal bool HasIdentity, Hosted;
            internal bool HasOwnProfile => Hosted || Personal.Count != 0;
            // Display files exist before the first login and in exported packs, so they never
            // separate a pack from the shared character.
            internal bool HasCharacter => Hosted || HasIdentity;
        }

        private static Profile Inspect(string root)
        {
            var profile = new Profile();
            InspectFolder(root, false);
            InspectFolder(Path.Combine(root, Folder), true);
            return profile;

            void InspectFolder(string path, bool nested)
            {
                // Directory.Exists also returns false on access errors. An unreadable profile
                // must not be mistaken for an empty one.
                try { RequireUnlinked(path); }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
                foreach (string entry in Directory.GetFileSystemEntries(path))
                {
                    string name = Path.GetFileName(entry);
                    if (name.StartsWith(".world-pack-", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(".solo-", StringComparison.OrdinalIgnoreCase))
                    {
                        profile.Hosted = true;
                        continue;
                    }
                    if (Is(name, "embedded-worlds") || Is(name, "worlds") || Is(name, "solo-import-staging") ||
                        Is(name, "host-links"))
                    {
                        RequireUnlinked(entry);
                        profile.Hosted |= Directory.EnumerateFileSystemEntries(entry).Any();
                        continue;
                    }
                    if (!nested)
                    {
                        if (Is(name, Bookmarks) || Is(name, Bookmarks + ".bak")) profile.Personal.Add(name);
                        continue;
                    }

                    // A reset archive deliberately suppresses reimport of the old key. The classic
                    // player-identity GUID is display history and cannot replace a server login key.
                    bool reset = name.StartsWith(".coop-reset-", StringComparison.OrdinalIgnoreCase);
                    bool identity = Family(name, "coop_identity", ".key") || reset;
                    if (identity || Family(name, "server_identity", ".key") || Family(name, "player-identity") || Family(name, "player-name") ||
                        Family(name, "known_servers") || Family(name, "outfits") ||
                        Family(name, "voice_peers") || Family(name, "selected_avatar"))
                    {
                        if (Directory.Exists(entry) != reset) throw new IOException("Unexpected personal file type.");
                        profile.Personal.Add(Path.Combine(Folder, name));
                        profile.HasIdentity |= identity;
                    }
                }
            }
        }

        private static bool Is(string name, string expected) =>
            string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);

        private static bool Family(string name, string stem, string extension = ".txt")
        {
            if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)) return false;
            if (name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) name = Path.GetFileNameWithoutExtension(name);
            if (!Is(Path.GetExtension(name), extension)) return false;
            string key = Path.GetFileNameWithoutExtension(name);
            return Is(key, stem) || key.Length > stem.Length + 1 &&
                key.Skip(stem.Length + 1).All(c => c >= '0' && c <= '9');
        }

        private static void RequireUnlinked(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot migrate a linked profile entry.");
        }

        private static void Publish(string source, Profile legacy, string target, string previous)
        {
            string stage = target + ".stage-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(stage);
            try
            {
                // A previously used destination may have preferences but no key. Keep its files
                // (including unrelated files) and fill only the gaps from the allowlisted source.
                bool existed = Directory.Exists(target);
                var inputs = new MigrationInputs();
                if (existed) StageEntry(target, stage, inputs);
                foreach (string item in legacy.Personal)
                {
                    string to = Path.Combine(stage, item);
                    if (!File.Exists(to)) StageEntry(Path.Combine(source, item), to, inputs);
                }

                var ready = Inspect(stage);
                var latest = Inspect(source);
                if (ready.Hosted || legacy.HasIdentity != ready.HasIdentity ||
                    latest.Hosted != legacy.Hosted || latest.Personal.Count != legacy.Personal.Count ||
                    latest.Personal.Except(legacy.Personal, StringComparer.OrdinalIgnoreCase).Any() ||
                    legacy.Personal.Except(ready.Personal, StringComparer.OrdinalIgnoreCase).Any())
                    throw new IOException("Incomplete profile migration.");

                inputs.RequireUnchanged();
                if (existed)
                {
                    var current = Inspect(target);
                    if (current.Hosted || current.HasIdentity) throw new IOException("Profile changed during migration.");
                    // A previous preferences-only migration can precede recovery of the first key.
                    if (Directory.Exists(previous)) Directory.Move(previous, previous + "-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(target, previous);
                }
                try { Directory.Move(stage, target); }
                catch
                {
                    if (existed && !Directory.Exists(target)) Directory.Move(previous, target);
                    throw;
                }
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
                catch (Exception) { }
            }
        }

        // Migration only runs at startup. Recheck both the selected legacy files and the
        // destination preferences we kept: names and timestamps do not identify their bytes.
        private sealed class MigrationInputs
        {
            internal readonly Dictionary<string, string[]> Directories = new Dictionary<string, string[]>();
            internal readonly Dictionary<string, string> Files = new Dictionary<string, string>();

            internal void RequireUnchanged()
            {
                foreach (var dir in Directories)
                {
                    RequireUnlinked(dir.Key);
                    if (!new HashSet<string>(dir.Value, StringComparer.Ordinal).SetEquals(Directory.GetFileSystemEntries(dir.Key)))
                        throw new IOException("Profile changed during migration.");
                }
                using var sha = SHA256.Create();
                foreach (var file in Files)
                {
                    RequireUnlinked(file.Key);
                    using var current = new FileStream(file.Key, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var staged = new FileStream(file.Value, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (current.Length != staged.Length || !sha.ComputeHash(current).SequenceEqual(sha.ComputeHash(staged)))
                        throw new IOException("Profile changed during migration.");
                }
            }
        }

        private static void StageEntry(string from, string to, MigrationInputs inputs)
        {
            RequireUnlinked(from);
            if (Directory.Exists(from))
            {
                Directory.CreateDirectory(to);
                string[] children = Directory.GetFileSystemEntries(from);
                inputs.Directories.Add(from, children);
                foreach (string child in children)
                    StageEntry(child, Path.Combine(to, Path.GetFileName(child)), inputs);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(to));
            ProbeWrite?.Invoke(to);
            using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush(true);
            if (output.Length != input.Length) throw new IOException("Incomplete profile copy.");
            inputs.Files.Add(from, to);
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            string fa = Path.GetFullPath(a).TrimEnd('\\', '/');
            string fb = Path.GetFullPath(b).TrimEnd('\\', '/');
            return string.Equals(fa, fb, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOutside(string gameRoot, string bepInExRoot)
        {
            if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(bepInExRoot)) return false;
            string game = Path.GetFullPath(gameRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return !Path.GetFullPath(bepInExRoot).StartsWith(game, StringComparison.OrdinalIgnoreCase);
        }
    }
}
