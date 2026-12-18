using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        internal const string Pro6TemplateName = "template.pro6.save";
        private string _stoppedProfileBackup;
        internal string StoppedProfileBackup => _stoppedProfileBackup;
        private bool _profileFenceFlushed;

#if NET8_0_OR_GREATER
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int OpenDirectoryFd(string path, int flags);
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        private static extern int SyncDirectoryFd(int fd);
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "close")]
        private static extern int CloseDirectoryFd(int fd);
#endif

        private static void SyncProfileDirectory(string directory)
        {
#if NET8_0_OR_GREATER
            if (OperatingSystem.IsLinux())
            {
                // Posix fsync(file) does not make its directory entry durable. All calls
                // use known existing directories; O_RDONLY=0 works with x64 and arm64.
                int fd = OpenDirectoryFd(directory, 0);
                if (fd < 0) throw new IOException("Cannot open a migration directory for sync: " + directory);
                try
                {
                    if (SyncDirectoryFd(fd) != 0) throw new IOException("Cannot sync a migration directory: " + directory);
                }
                finally { CloseDirectoryFd(fd); }
            }
#endif
        }
        internal Action AfterProfileBackupForTest { get; set; }
        internal Action AfterProfileFenceForTest { get; set; }

        internal static string TemplatePath(string worldDir)
        {
            string legacy = Path.Combine(worldDir, "template.save");
            string guarded = Path.Combine(worldDir, Pro6TemplateName);
            if (Directory.Exists(legacy) || Directory.Exists(guarded))
                throw new InvalidDataException("A world template cannot be a directory.");
            if (!File.Exists(guarded)) return legacy;
            if (File.Exists(legacy))
                throw new InvalidDataException("Both template.save and template.pro6.save exist. Restore the matching stopped-world backup; do not combine formats.");
            return guarded;
        }

        // Called only during host construction, under the exclusive world lock and before
        // network callbacks or external plugins can run. For existing worlds this precedes
        // even WAL tail repair. A brand new world's first closed checkpoint is the baseline.
        internal void PreparePrivateProfileUpgrade(GenerationManifest baseline, ulong epoch,
            string configuration, bool activate)
        {
            if (_lockStream == null || baseline == null) throw new InvalidOperationException("A locked checkpoint is required for PRO6 preparation.");
            if (Path.GetFileName(TemplatePath(_worldDir)) == Pro6TemplateName) return;
            _stoppedProfileBackup = CreateStoppedProfileBackup(_worldDir, baseline, epoch, configuration, activate);
            AfterProfileBackupForTest?.Invoke();
            if (activate) FencePrivateProfileCheckpoint();
        }

        private void FencePrivateProfileCheckpoint()
        {
            if (Path.GetFileName(TemplatePath(_worldDir)) == Pro6TemplateName)
            {
                if (!_profileFenceFlushed) { SyncProfileDirectory(_worldDir); _profileFenceFlushed = true; }
                return;
            }
            if (_lockStream == null || _stoppedProfileBackup == null ||
                !File.Exists(Path.Combine(_stoppedProfileBackup, "COMPLETE.txt")))
                throw new InvalidDataException("Writing a PRO6 profile requires a verified stopped-world backup. Reopen this world normally to prepare the migration.");
            // The deployed PRO5 host requires this exact root file *even after selecting
            // previous.manifest*. Never modify the generations, their hashes or their two
            // recovery pointers. This same-directory rename is the format cutover. It is
            // sticky even after the last private profile is purged.
            File.Move(Path.Combine(_worldDir, "template.save"), Path.Combine(_worldDir, Pro6TemplateName));
            SyncProfileDirectory(_worldDir);
            _profileFenceFlushed = true;
            AfterProfileFenceForTest?.Invoke();
        }

        // A digest over the published backup's own logical tree (not live paths).
        // Length-prefixed, sorted names distinguish empty directories, unusual file names
        // and added/removed files. The completion record is the only excluded root file.
        private static string ImageDigest(string baseDir)
        {
            void Walk(BinaryWriter writer, string dir, bool root)
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("A linked directory is not a stopped-world image.");
                var entries = Directory.GetFileSystemEntries(dir);
                Array.Sort(entries, StringComparer.Ordinal);
                foreach (string entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    if (root && name == "COMPLETE.txt") continue;
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("A linked file is not a stopped-world image.");
                    bool isDir = (attrs & FileAttributes.Directory) != 0;
                    writer.Write((byte)(isDir ? 1 : 2));
                    writer.Write(name);
                    if (isDir) Walk(writer, entry, false);
                    else
                    {
                        using (var input = File.OpenRead(entry))
                        using (var fileHash = SHA256.Create())
                            writer.Write(fileHash.ComputeHash(input));
                    }
                }
                writer.Write((byte)0);
            }
            using (var hash = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) Walk(writer, baseDir, true);
                stream.FlushFinalBlock();
                return BitConverter.ToString(hash.Hash).Replace("-", "");
            }
        }

        private static string CreateStoppedProfileBackup(string directory, GenerationManifest expected,
            ulong epoch, string configuration, bool activate)
        {
            string source = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(source);
            if (string.IsNullOrEmpty(parent)) throw new IOException("Cannot create a stopped-world backup beside the world root.");
            // One immutable adoption point per legacy world/epoch, not one full copy per
            // empty restart. If a cold boot now finds private state, take a fresh point even
            // when the initial adoption copy predates it. Never overwrite either backup.
            string identity = ComputeSha256Hex(Encoding.UTF8.GetBytes(expected.WorldId + ":" + epoch));
            string primary = Path.Combine(parent, Path.GetFileName(source) + ".before-pro6-" + identity.Substring(0, 16));
            if (!activate && Directory.Exists(primary))
            {
                string image = Path.Combine(primary, "world");
                if (!File.Exists(Path.Combine(primary, "COMPLETE.txt")) ||
                    !TryLoadLatestValidReadOnly(image, out var saved, out _, out var past) ||
                    saved.WorldEpoch != epoch || saved.WorldId != expected.WorldId)
                    throw new InvalidDataException("The existing stopped-world PRO6 adoption backup cannot be verified: " + primary);
                ReadCheckpointTemplate(image, past, out _);
                string record = File.ReadAllText(Path.Combine(primary, "COMPLETE.txt"));
                if (!record.EndsWith("Inventory SHA256: " + ImageDigest(primary) + "\n", StringComparison.Ordinal))
                    throw new InvalidDataException("The contents of the stopped-world backup changed: " + primary);
                return primary;
            }
            string target = Directory.Exists(primary) ? primary + "-" + Guid.NewGuid().ToString("N") : primary;
            string staging = target + ".partial-" + Guid.NewGuid().ToString("N");
            string copy = Path.Combine(staging, "world");

            void Regular(string path)
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("A linked file or directory cannot be verified in the stopped-world backup: " + path);
            }

            void CopyFile(string from, string to)
            {
                Regular(from);
                using (var original = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.WriteThrough))
                using (var hash = SHA256.Create())
                {
                    original.CopyTo(output);
                    output.Flush(true);
                    original.Position = output.Position = 0;
                    if (!hash.ComputeHash(original).SequenceEqual(hash.ComputeHash(output)))
                        throw new IOException("Stopped-world backup checksum mismatch: " + from);
                }
            }

            void Tree(string from, string to, bool root)
            {
                Regular(from);
                Directory.CreateDirectory(to);
                foreach (string file in Directory.GetFiles(from))
                {
                    string leaf = Path.GetFileName(file);
                    // Both belong to the running lock owner, not to the restore image.
                    // Preserve an active Embedded transaction token as evidence *outside*
                    // the image; a half-installed world never reaches this method.
                    if (root && leaf == "world.lock") continue;
                    if (root && leaf == PendingReplacementMarker)
                        CopyFile(file, Path.Combine(staging, "embedded-transaction-token.txt"));
                    else CopyFile(file, Path.Combine(to, leaf));
                }
                foreach (string child in Directory.GetDirectories(from))
                    Tree(child, Path.Combine(to, Path.GetFileName(child)), false);
                SyncProfileDirectory(to);
            }

            try
            {
                Directory.CreateDirectory(staging);
#if NET8_0_OR_GREATER
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#endif
                Tree(source, copy, true); // Includes all plugin_data, WAL, catalogs, operator files and both recovery pointers.
                if (!string.IsNullOrWhiteSpace(configuration))
                {
                    string path = Path.GetFullPath(configuration);
                    // External VPS configurations are common. Keep them out of the restore image so
                    // a duplicate basename cannot overwrite a different world-local configuration.
                    var comparison = Path.DirectorySeparatorChar == (char)92 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (!path.StartsWith(source + Path.DirectorySeparatorChar, comparison))
                    {
                        foreach (string suffix in new[] { "", ".bak" })
                            if (File.Exists(path + suffix))
                                CopyFile(path + suffix, Path.Combine(staging, "external-server.config.json" + suffix));
                    }
                }
                if (!TryLoadLatestValidReadOnly(copy, out var db, out _, out var verified) ||
                    verified.Generation != expected.Generation || verified.WorldId != expected.WorldId ||
                    verified.VerifiedWorldStateVersion != expected.VerifiedWorldStateVersion ||
                    verified.LastOperationId != expected.LastOperationId || db.WorldEpoch != epoch ||
                    !string.Equals(verified.ProfilesSha256, expected.ProfilesSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(verified.WorldStateSha256, expected.WorldStateSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The stopped-world copy did not reopen the same checkpoint.");
                ReadCheckpointTemplate(copy, verified, out _);
                string info = "Verified stopped-world image. Stop the server; restore world/ as a whole; never mix individual files.\n" +
                    "World " + expected.WorldId + ", epoch " + epoch + ", generation " + verified.Generation + ".\n" +
                    (verified.VerifiedPro6 ? "The source already contained PRO6: this image is NOT a PRO5 downgrade.\n" :
                    "Only use a binary compatible with this checkpoint, its WAL and its plugins. Changes after this backup are not included.\n");
                info += "UTC: " + DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + "\n" +
                    "Checkpoint OpId: " + expected.LastOperationId + ". The original WAL is copied in full.\n" +
                    "Inventory SHA256: " + ImageDigest(staging) + "\n";
                WriteFileDurable(Path.Combine(staging, "COMPLETE.txt"), Encoding.UTF8.GetBytes(info));
                SyncProfileDirectory(staging);
                Directory.Move(staging, target);
                SyncProfileDirectory(parent);
                return target;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                throw new IOException("Stopped-world PRO6 backup did not complete. No profile cutover was performed. Partial copy: " + staging, ex);
            }
        }
    }
}
