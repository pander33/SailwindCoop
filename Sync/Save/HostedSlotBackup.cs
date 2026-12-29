using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SailwindCoop.Sync
{
    internal static class HostedSlotBackup
    {
        internal const int Keep = 5;
        private const string StampFormat = "yyyyMMdd-HHmmss-fff";
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        private static readonly Regex Name = new Regex(
            @"\Aslot([1-6])-([0-9]{8}-[0-9]{6}-[0-9]{3})-[0-9a-fA-F]{8}(?:-([1-9][0-9]*))?\.save\z",
            RegexOptions.CultureInvariant);

        internal static string Create(string configRoot, int slot, string slotPath) =>
            CreateAt(configRoot, slot, slotPath, DateTime.UtcNow);

        // A supplied UTC timestamp also makes same-millisecond publication deterministic in tests.
        internal static string CreateAt(string configRoot, int slot, string slotPath, DateTime utc)
        {
            ValidateSlot(slot);
            using (var source = new FileStream(slotPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string folder = BackupDirectory(configRoot, create: true);
                string temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
                bool ownsTemp = false;
                try
                {
                    byte[] digest;
                    using (var staged = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        ownsTemp = true;
                        using var hash = SHA256.Create();
                        source.CopyTo(staged);
                        staged.Flush(flushToDisk: true);
                        source.Position = 0;
                        staged.Position = 0;
                        digest = hash.ComputeHash(source);
                        if (!hash.ComputeHash(staged).SequenceEqual(digest))
                            throw new IOException("Hosted slot backup does not match the source.");
                    }

                    string stem = Path.Combine(folder, "slot" + slot.ToString(Culture) + "-" +
                        utc.ToString(StampFormat, Culture) + "-" + BitConverter.ToString(digest, 0, 4).Replace("-", "").ToLowerInvariant());
                    for (int suffix = 0; ; suffix = checked(suffix + 1))
                    {
                        string path = stem + (suffix == 0 ? "" : "-" + suffix.ToString(Culture)) + ".save";
                        try
                        {
                            File.Move(temp, path); // same directory, never replace an existing backup
                            ownsTemp = false;
                            return path;
                        }
                        catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
                    }
                }
                finally
                {
                    if (ownsTemp) File.Delete(temp);
                }
            }
        }

        // A caller may prune only AFTER it confirms replacement of the vanilla slot.
        internal static void Prune(string configRoot, int slot, string currentBackupPath)
        {
            ValidateSlot(slot);
            try
            {
                string folder = BackupDirectory(configRoot, create: false);
                if (folder == null) return;
                var files = new List<Entry>();
                foreach (string path in Directory.EnumerateFiles(folder))
                {
                    var match = Name.Match(Path.GetFileName(path));
                    if (!match.Success || match.Groups[1].Value != slot.ToString(Culture) ||
                        !DateTime.TryParseExact(match.Groups[2].Value, StampFormat, Culture, DateTimeStyles.None, out var stamp))
                        continue;
                    int suffix = 0;
                    if (match.Groups[3].Success && !int.TryParse(match.Groups[3].Value, NumberStyles.None, Culture, out suffix))
                        continue;
                    try
                    {
                        if (IsRegularFile(path)) files.Add(new Entry { Path = path, Stamp = stamp, Suffix = suffix });
                    }
                    catch (Exception ex) when (IsFileError(ex)) { LogPruneFailure(path, ex); }
                }

                // The exact pre-replacement backup is newer by publication, not
                // necessarily by its wall-clock filename (clock rollback or correction).
                // The caller supplies the path returned by Create. If that file disappeared,
                // preserve the other recovery points rather than rotating an uncertain set.
                var current = files.Find(e => string.Equals(e.Path, currentBackupPath, StringComparison.Ordinal));
                if (current == null) return;
                foreach (var old in files.Where(e => e != current).OrderByDescending(e => e.Stamp)
                    .ThenByDescending(e => e.Suffix).ThenBy(e => e.Path, StringComparer.Ordinal).Skip(Keep - 1))
                {
                    try { if (IsRegularFile(old.Path)) File.Delete(old.Path); }
                    catch (Exception ex) when (IsFileError(ex)) { LogPruneFailure(old.Path, ex); }
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { LogPruneFailure("slot " + slot, ex); }
        }

        private sealed class Entry
        {
            internal string Path;
            internal DateTime Stamp;
            internal int Suffix;
        }

        private static void ValidateSlot(int slot)
        {
            if (slot < 1 || slot > 6) throw new ArgumentOutOfRangeException(nameof(slot));
        }

        private static string BackupDirectory(string configRoot, bool create)
        {
            if (string.IsNullOrWhiteSpace(configRoot)) throw new ArgumentException("Missing configuration root.", nameof(configRoot));
            var folder = Path.GetFullPath(configRoot);
            foreach (string part in new[] { "SailwindCoop", "slot-backups" })
            {
                folder = Path.Combine(folder, part);
                if (create) Directory.CreateDirectory(folder);
                else if (!Directory.Exists(folder)) return null;
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The backup directory must not be a link: " + folder);
            }
            return folder;
        }

        private static bool IsRegularFile(string path) =>
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        private static bool IsFileError(Exception ex) => ex is IOException || ex is UnauthorizedAccessException;
        private static void LogPruneFailure(string path, Exception ex) =>
            Plugin.Logger?.LogWarning("[HostedSlotBackup] Cannot prune " + path + ": " + ex.Message);
    }
}