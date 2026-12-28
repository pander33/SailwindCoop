using System;
using System.IO;
using BepInEx;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// The folder that holds the player's co-op identity, hosted worlds and other personal files, in a
    /// "SailwindCoop" subfolder. Normally it is BepInEx's config folder. A mod manager gives every mod
    /// pack its own empty config, so a new pack would mean a new character, and deleting a pack would
    /// delete the hosted worlds. There the folder of the game itself is used instead.
    /// </summary>
    internal static class CoopPaths
    {
        private static string _profileRoot;

        /// <summary>Replaces <see cref="Paths.ConfigPath"/> for personal files. Fixed for the process.</summary>
        internal static string ProfileRoot => _profileRoot ??
            (_profileRoot = Resolve(Paths.GameRootPath, Paths.BepInExRootPath, Paths.ConfigPath));

        internal static bool OutsideGameFolder => IsOutside(Paths.GameRootPath, Paths.BepInExRootPath);

        /// <summary>Replaced by tests to simulate a folder that cannot be written.</summary>
        internal static Action<string> ProbeWrite = null;

        internal static string Resolve(string gameRoot, string bepInExRoot, string packConfig)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(packConfig) || !IsOutside(gameRoot, bepInExRoot) ||
                    HasOwnProfile(Path.Combine(packConfig, "SailwindCoop"))) return packConfig;
                string shared = Path.Combine(Path.Combine(Path.GetFullPath(gameRoot), "BepInEx"), "config");
                string folder = Path.Combine(shared, "SailwindCoop");
                // Checked first: one failed write must not start a second character inside the pack.
                if (HasOwnProfile(folder)) return shared;
                Directory.CreateDirectory(folder);
                string probe = Path.Combine(folder, ".write-" + Guid.NewGuid().ToString("N"));
                ProbeWrite?.Invoke(probe);
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return shared;
            }
            // A read-only game folder: keep working inside the pack.
            catch (Exception) { return packConfig; }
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
