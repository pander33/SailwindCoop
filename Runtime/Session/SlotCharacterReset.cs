using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Reset archives only files with an exact slot-specific owner, under that slot's exclusive
    // process lease. Keep the old bytes: neither reset nor its rollback may destroy them.
    internal static class SlotCharacterReset
    {
        private const string ArchiveTag = ".coop-reset-";

        internal static string MarkerPath(string lockPath) => lockPath + ".reset.pending";

        internal static bool HasPendingMarker(string lockPath)
        {
            if (string.IsNullOrEmpty(lockPath)) return false;
            try { return Exists(MarkerPath(lockPath), out _); }
            catch { return true; } // Cannot prove this slot is safe to open.
        }

        internal static bool TryArchive(LocalInstanceSlot.Lease lease, string configDirectory, string saveDirectory,
            out int archived, out bool needsRecovery, out string error, Action<string, string> moveFile = null)
        {
            archived = 0;
            needsRecovery = false;
            error = "";
            if (lease?.HasLock != true)
            {
                error = "The client profile is not locked by this window; reset was not started.";
                return false;
            }
            if (HasPendingMarker(lease.LockPath))
            {
                needsRecovery = true;
                error = "An interrupted reset must be recovered before this profile can be used: " + MarkerPath(lease.LockPath);
                return false;
            }

            moveFile ??= File.Move;
            string marker = MarkerPath(lease.LockPath);
            string archiveName = ArchiveTag + Guid.NewGuid().ToString("N");
            string ArchivedPath(string original) => Path.Combine(Path.GetDirectoryName(original), archiveName, Path.GetFileName(original));
            var moved = new List<string>();
            var createdArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool markerCreated = false;
            try
            {
                // Snapshot the exact file list before making any change. An inaccessible directory
                // is not evidence that no character files exist.
                var files = BuildPlan(configDirectory, saveDirectory, lease.Slot);
                if (files.Count == 0) return true;
                moved.Capacity = files.Count;
                using (var pending = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    markerCreated = true;
                    byte[] note = Encoding.UTF8.GetBytes(archiveName + Environment.NewLine);
                    pending.Write(note, 0, note.Length);
                    pending.Flush(true);
                }

                foreach (string file in files)
                {
                    string destination = ArchivedPath(file);
                    string directory = Path.GetFullPath(Path.GetDirectoryName(destination));
                    if (!createdArchives.Contains(directory))
                    {
                        if (Exists(directory, out _))
                            throw new IOException("Unexpected existing reset archive directory: " + directory);
                        var created = Directory.CreateDirectory(directory);
                        if ((created.Attributes & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Unexpected linked reset archive directory: " + directory);
                        createdArchives.Add(directory);
                    }
                    if (!Exists(directory, out FileAttributes flags) ||
                        (flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException("Unsafe reset archive directory: " + directory);
                    moveFile(file, destination);
                    moved.Add(file);
                }
                // Clearing this marker is the only commit point. If it fails, do not install
                // a fresh identity over any subset of the previous profile.
                File.Delete(marker);
                archived = moved.Count;
                return true;
            }
            catch (Exception failure)
            {
                try
                {
                    // Reverse progress in the opposite order, restoring identities before data.
                    // If any rollback move fails, leave the marker so a later copy cannot load it.
                    for (int i = moved.Count - 1; i >= 0; i--)
                        moveFile(ArchivedPath(moved[i]), moved[i]);
                    if (markerCreated) File.Delete(marker);
                    needsRecovery = HasPendingMarker(lease.LockPath);
                    if (!needsRecovery) RemoveEmptyArchives(createdArchives);
                    error = needsRecovery
                        ? "Reset not completed; recovery marker remains: " + marker
                        : "Reset not completed; original files kept. " + failure.Message;
                }
                catch (Exception rollbackFailure)
                {
                    needsRecovery = true;
                    error = "Reset and rollback did not complete. The slot is blocked; archives are in " + archiveName +
                        ". See " + marker + ". Reset: " + failure.Message + " Rollback: " + rollbackFailure.Message;
                }
                return false;
            }
        }

        private static void RemoveEmptyArchives(IEnumerable<string> createdArchives)
        {
            foreach (string directory in createdArchives)
            {
                try
                {
                    if (Exists(directory, out FileAttributes flags) &&
                        (flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                        Directory.Delete(directory, recursive: false);
                }
                catch (Exception)
                {
                    // Cleanup is optional, including directories with unrelated files. The
                    // completed rollback is authoritative; never walk or delete any contents.
                }
            }
        }

        // Reuse the strict, read-only inventory for an explicit New owner's missing-key case.
        // Awake creates a local presentation/legacy GUID even in a fresh slot. That lone
        // canonical primary does not attest a WorldServer actor; all other reset evidence
        // (including backups and unfinished writes of this very file) still blocks New.
        internal static bool IsEmptyForNewOwner(string configDirectory, string saveDirectory, int slot)
        {
            var files = BuildPlan(configDirectory, saveDirectory, slot, requireOrdinaryEntries: true);
            if (files.Count == 0) return true;
            if (files.Count != 1) return false;
            string display = Path.Combine(configDirectory,
                LocalInstanceSlot.FormatSlotFileName("player-identity.txt", slot));
            if (!string.Equals(files[0], display, StringComparison.OrdinalIgnoreCase)) return false;
            return IsOrdinaryDisplayIdentity(display);
        }

        private static bool IsOrdinaryDisplayIdentity(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!WindowsRegularReadHandle.Matches(stream.SafeFileHandle, path)) return false;
            // CoopIdentity writes a nonempty lowercase N-format GUID through a UTF-8 StreamWriter.
            // Accept the exact generated payload with or without the UTF-8 preamble, no trimming.
            const int guidLength = 32;
            long length = stream.Length;
            if (length != guidLength && length != guidLength + 3) return false;
            var bytes = new byte[(int)length];
            int read = 0;
            while (read < bytes.Length)
            {
                int n = stream.Read(bytes, read, bytes.Length - read);
                if (n == 0) return false;
                read += n;
            }
            int offset = bytes.Length - guidLength;
            if (offset != 0 && (bytes[0] != 0xEF || bytes[1] != 0xBB || bytes[2] != 0xBF)) return false;
            for (int i = offset; i < bytes.Length; i++)
                if (!(bytes[i] >= (byte)'0' && bytes[i] <= (byte)'9' ||
                    bytes[i] >= (byte)'a' && bytes[i] <= (byte)'f'))
                    return false;
            return Guid.TryParseExact(Encoding.ASCII.GetString(bytes, offset, guidLength), "N", out var guid) &&
                guid != Guid.Empty;
        }

        private static List<string> BuildPlan(string configDirectory, string saveDirectory, int slot,
            bool requireOrdinaryEntries = false)
        {
            var files = new List<string>();
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // An empty-profile proof cannot omit a malformed named staging entry, even
            // when it is a directory. Reset still archives exactly its original file set.
            IEnumerable<string> Enumerate(string directory, string pattern) => requireOrdinaryEntries
                ? Directory.EnumerateFileSystemEntries(directory, pattern)
                : Directory.EnumerateFiles(directory, pattern);
            void Add(string path)
            {
                if (!Exists(path, out FileAttributes flags)) return;
                if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Unexpected file type at " + path);
                if (known.Add(path)) files.Add(path);
            }

            void AddFamily(string directory, string name)
            {
                string basename = Path.Combine(directory, name);
                Add(basename);
                Add(basename + ".bak");
                Add(basename + ".tmp");
                foreach (string temp in Enumerate(directory, name + ".*.tmp"))
                    if (Path.GetFileName(temp).StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) &&
                        temp.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        Add(temp);
            }

            if (DirectoryPresent(saveDirectory))
            {
                string profile = LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", slot);
                AddFamily(saveDirectory, profile);
                string guest = LocalInstanceSlot.FormatSlotFileName("slot6.save", slot);
                AddFamily(saveDirectory, guest);
                for (int n = 1; n <= 5; n++)
                    AddFamily(saveDirectory, LocalInstanceSlot.FormatSlotFileName("slot6_backup" + n + ".save", slot));
                foreach (string candidate in Enumerate(saveDirectory, guest + ".*"))
                {
                    string name = Path.GetFileName(candidate);
                    if (name.StartsWith(guest + ".coopsave-", StringComparison.OrdinalIgnoreCase) ||
                        (name.StartsWith(guest + ".", StringComparison.OrdinalIgnoreCase) &&
                         name.EndsWith(".join", StringComparison.OrdinalIgnoreCase)))
                        Add(candidate);
                }
                // This pairing key otherwise continues to identify a supposedly fresh Classic client.
                AddFamily(saveDirectory, profile + ".lan-cart.key");
            }
            // No display preferences, regular single-player saves, or server-world journals
            // belong to this transaction. Move identity files only after old start data.
            if (DirectoryPresent(configDirectory))
            {
                AddFamily(configDirectory, LocalInstanceSlot.FormatSlotFileName("coop_identity.key", slot));
                AddFamily(configDirectory, LocalInstanceSlot.FormatSlotFileName("player-identity.txt", slot));
            }
            return files;
        }

        private static bool DirectoryPresent(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new IOException("A character directory is unavailable.");
            if (!Exists(path, out FileAttributes flags)) return false;
            if ((flags & FileAttributes.Directory) == 0) throw new IOException("Not a character directory: " + path);
            return true;
        }

        private static bool Exists(string path, out FileAttributes flags)
        {
            try { flags = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { flags = 0; return false; }
            catch (DirectoryNotFoundException) { flags = 0; return false; }
        }
    }
}
