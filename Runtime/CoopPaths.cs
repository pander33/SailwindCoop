using System;
using System.IO;
using BepInEx;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// The folder that holds the player's co-op identity, hosted worlds and other personal files, in a
    /// "SailwindCoop" subfolder. Stored under LocalAppData outside both the game directory and BepInEx
    /// so reinstalling the mod, wiping BepInEx, switching mod manager packs, or reinstalling the game
    /// never alters or erases the player's multiplayer character. Existing profiles found in BepInEx
    /// config or a mod pack are migrated non-destructively on first launch.
    /// </summary>
    internal static class CoopPaths
    {
        private static string _profileRoot;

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
            string localAppData = null;
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { }
            if (string.IsNullOrWhiteSpace(localAppData)) return null;
            string product = TryGetUnityProductName();
            if (string.IsNullOrWhiteSpace(product) || string.Equals(product, "Sailwind", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(localAppData, "SailwindCoop", "profile");
            return Path.Combine(localAppData, "SailwindCoop", "profiles", SanitizeSegment(product));
        }

        private static string TryGetUnityProductName()
        {
            try
            {
                Type appType = Type.GetType("UnityEngine.Application, UnityEngine.CoreModule", throwOnError: false)
                    ?? Type.GetType("UnityEngine.Application, UnityEngine", throwOnError: false);
                return appType?.GetProperty("productName", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                    ?.GetValue(null, null) as string;
            }
            catch { return null; }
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
            string legacyRoot = ResolveLegacy(gameRoot, bepInExRoot, packConfig);
            if (string.IsNullOrWhiteSpace(persistentRoot)) return legacyRoot;
            try
            {
                string persistent = Path.GetFullPath(persistentRoot);
                string persistentFolder = Path.Combine(persistent, "SailwindCoop");
                if (HasOwnProfile(persistentFolder)) return persistent;

                string sourceRoot = FindLegacyProfileRoot(gameRoot, bepInExRoot, packConfig);
                if (sourceRoot != null && !SamePath(sourceRoot, persistent))
                {
                    if (TryMigrateProfile(Path.Combine(sourceRoot, "SailwindCoop"), persistentFolder) &&
                        HasOwnProfile(persistentFolder))
                        return persistent;
                    return sourceRoot;
                }

                ProbeWritable(persistentFolder);
                return persistent;
            }
            catch (Exception) { return legacyRoot; }
        }

        private static string ResolveLegacy(string gameRoot, string bepInExRoot, string packConfig)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(packConfig) || !IsOutside(gameRoot, bepInExRoot) ||
                    HasOwnProfile(Path.Combine(packConfig, "SailwindCoop"))) return packConfig;
                string shared = Path.Combine(Path.Combine(Path.GetFullPath(gameRoot), "BepInEx"), "config");
                string folder = Path.Combine(shared, "SailwindCoop");
                // Checked first: one failed write must not start a second character inside the pack.
                if (HasOwnProfile(folder)) return shared;
                ProbeWritable(folder);
                return shared;
            }
            // A read-only game folder: keep working inside the pack.
            catch (Exception) { return packConfig; }
        }

        private static string FindLegacyProfileRoot(string gameRoot, string bepInExRoot, string packConfig)
        {
            if (!string.IsNullOrWhiteSpace(packConfig) && HasOwnProfile(Path.Combine(packConfig, "SailwindCoop")))
                return packConfig;
            if (!string.IsNullOrWhiteSpace(gameRoot) && IsOutside(gameRoot, bepInExRoot))
            {
                string shared = Path.Combine(Path.Combine(Path.GetFullPath(gameRoot), "BepInEx"), "config");
                if (HasOwnProfile(Path.Combine(shared, "SailwindCoop")))
                    return shared;
            }
            return null;
        }

        private static void ProbeWritable(string folder)
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".write-" + Guid.NewGuid().ToString("N"));
            ProbeWrite?.Invoke(probe);
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }

        // Non-destructive copy: legacy files stay intact as a backup, and identity/reset markers are
        // copied last so a partial copy never looks like a completed migration.
        private static bool TryMigrateProfile(string sourceFolder, string targetFolder)
        {
            try
            {
                if (!Directory.Exists(sourceFolder)) return false;
                ProbeWritable(targetFolder);

                foreach (string dir in Directory.GetDirectories(sourceFolder))
                {
                    string name = Path.GetFileName(dir);
                    if (IsResetDirName(name)) continue;
                    CopyDirectoryRecursive(dir, Path.Combine(targetFolder, name));
                }
                foreach (string file in Directory.GetFiles(sourceFolder))
                {
                    string name = Path.GetFileName(file);
                    if (IsIdentityFileName(name)) continue;
                    CopyFileIfMissing(file, Path.Combine(targetFolder, name));
                }
                foreach (string dir in Directory.GetDirectories(sourceFolder))
                {
                    string name = Path.GetFileName(dir);
                    if (!IsResetDirName(name)) continue;
                    CopyDirectoryRecursive(dir, Path.Combine(targetFolder, name));
                }
                foreach (string file in Directory.GetFiles(sourceFolder))
                {
                    string name = Path.GetFileName(file);
                    if (!IsIdentityFileName(name)) continue;
                    CopyFileIfMissing(file, Path.Combine(targetFolder, name));
                }
                return true;
            }
            catch (Exception)
            {
                CleanupPartialProfileMarkers(targetFolder);
                return false;
            }
        }

        private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir))
                CopyFileIfMissing(file, Path.Combine(targetDir, Path.GetFileName(file)));
            foreach (string sub in Directory.GetDirectories(sourceDir))
                CopyDirectoryRecursive(sub, Path.Combine(targetDir, Path.GetFileName(sub)));
        }

        private static void CopyFileIfMissing(string sourceFile, string targetFile)
        {
            if (File.Exists(targetFile)) return;
            File.Copy(sourceFile, targetFile, overwrite: false);
        }

        private static void CleanupPartialProfileMarkers(string folder)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (string file in Directory.GetFiles(folder, "coop_identity*"))
                    try { File.Delete(file); } catch { }
                foreach (string dir in Directory.GetDirectories(folder, ".coop-reset-*"))
                    try { Directory.Delete(dir, recursive: true); } catch { }
            }
            catch { }
        }

        private static bool IsIdentityFileName(string name) =>
            !string.IsNullOrEmpty(name) && name.StartsWith("coop_identity", StringComparison.OrdinalIgnoreCase);

        private static bool IsResetDirName(string name) =>
            !string.IsNullOrEmpty(name) && name.StartsWith(".coop-reset-", StringComparison.OrdinalIgnoreCase);

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            string fa = Path.GetFullPath(a).TrimEnd('\\', '/');
            string fb = Path.GetFullPath(b).TrimEnd('\\', '/');
            return string.Equals(fa, fb, StringComparison.OrdinalIgnoreCase);
        }

        // The servers already know the character made in this pack. Switching would look like losing it.
        private static bool HasOwnProfile(string folder)
        {
            if (!Directory.Exists(folder)) return false;
            string worlds = Path.Combine(folder, "embedded-worlds");
            // After a character reset (SlotCharacterReset) only its archive is left.
            return Directory.GetFiles(folder, "coop_identity*").Length > 0 ||
                Directory.GetDirectories(folder, ".coop-reset-*").Length > 0 ||
                Directory.Exists(worlds) && Directory.GetFileSystemEntries(worlds).Length > 0;
        }

        private static bool IsOutside(string gameRoot, string bepInExRoot)
        {
            if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(bepInExRoot)) return false;
            string game = Path.GetFullPath(gameRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return !Path.GetFullPath(bepInExRoot).StartsWith(game, StringComparison.OrdinalIgnoreCase);
        }
    }
}
