using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One convention for the game's slot key and its Owned Continue browser.
    // These are path checks, not owner authorization or a filesystem lease.
    internal static class EmbeddedLocalProfilePaths
    {
        internal const int SlotCount = 64;
        private const string ProfileFolder = "SailwindCoop";
        private const string WorldsFolder = "embedded-worlds";

        internal static string WorldsUnder(string configurationDirectory) =>
            Path.Combine(configurationDirectory, ProfileFolder, WorldsFolder);

        internal static string FormatSlotFileName(string fileName, int slot)
        {
            if (slot <= 0 || string.IsNullOrEmpty(fileName)) return fileName;
            string dir = Path.GetDirectoryName(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string formatted = stem + "." + slot + ext;
            return string.IsNullOrEmpty(dir) ? formatted : Path.Combine(dir, formatted);
        }

        internal static void RequireSelectedWorldRoot(string selectedRoot, string keyPrimary)
        {
            string profile = Path.GetDirectoryName(keyPrimary);
            string config = string.IsNullOrEmpty(profile) ? null : Path.GetDirectoryName(profile);
            // NTFS can enable case-sensitive siblings. Use the same literal
            // profile prefix and folder spellings as the regular Owned browser,
            // not a case-folded folder that could be a different directory.
            if (string.IsNullOrEmpty(config) ||
                !string.Equals(Path.GetFileName(profile), ProfileFolder, StringComparison.Ordinal) ||
                !string.Equals(WorldsUnder(config), selectedRoot, StringComparison.Ordinal))
                throw new InvalidDataException("Select the existing SailwindCoop/embedded-worlds directory next to this game profile, using the exact same path spelling.");
            string leaf = Path.GetFileName(keyPrimary);
            for (int slot = 0; slot < SlotCount; slot++)
                if (leaf == FormatSlotFileName("coop_identity.key", slot)) return;
            throw new InvalidDataException("Select this game profile's existing primary coop_identity[.slot].key, not a backup or renamed copy.");
        }
    }
}
