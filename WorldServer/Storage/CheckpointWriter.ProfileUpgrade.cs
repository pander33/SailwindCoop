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

        private const string CompleteImageName = "COMPLETE.txt";
        private const string StagingOwnerName = ".sailwind-pro6-stage";
        private const string ExternalConfigName = "external-server.config.json";
        private const string InventoryLabel = "Inventory SHA256 v2: ";
        private const int MaxCutoverCopies = 2;

        // Only a writer under world.lock may prepare an image. Reading the WAL to
        // identify its frames is already safe; do not replay, repair or open it yet.
        internal PreparedProfileBackup PreparePrivateProfileBackup(GenerationManifest baseline, ulong epoch,
            string configuration, bool requiresExact)
        {
            if (_lockStream == null || baseline == null)
                throw new InvalidOperationException("A locked checkpoint is required for PRO6 preparation.");
            if (Path.GetFileName(TemplatePath(_worldDir)) == Pro6TemplateName) return null;
            return StageStoppedProfileBackup(_worldDir, baseline, epoch, configuration, requiresExact);
        }

        internal void PublishPrivateProfileBackup(PreparedProfileBackup backup, ulong replayedThrough, bool requiresExact)
        {
            if (backup == null) return;
            _stoppedProfileBackup = backup.Publish(replayedThrough, requiresExact);
            AfterProfileBackupForTest?.Invoke();
        }

        internal void FencePrivateProfileCheckpoint()
        {
            if (Path.GetFileName(TemplatePath(_worldDir)) == Pro6TemplateName)
            {
                if (!_profileFenceFlushed) { SyncProfileDirectory(_worldDir); _profileFenceFlushed = true; }
                return;
            }
            if (_lockStream == null || _stoppedProfileBackup == null ||
                !File.Exists(Path.Combine(_stoppedProfileBackup, CompleteImageName)))
                throw new InvalidDataException("Writing a PRO6 profile requires a verified stopped-world backup. Reopen this world normally to prepare the migration.");
            // The deployed PRO5 host requires this exact root file even after selecting
            // previous.manifest. Do not rewrite the two pointers or any generation.
            File.Move(Path.Combine(_worldDir, "template.save"), Path.Combine(_worldDir, Pro6TemplateName));
            SyncProfileDirectory(_worldDir);
            _profileFenceFlushed = true;
            AfterProfileFenceForTest?.Invoke();
        }

        private static FileAttributes RegularProfileEntry(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked file or directory cannot be verified in the stopped-world backup: " + path);
            return attributes;
        }

        private static int ProfilePermissions(string path)
        {
#if NET8_0_OR_GREATER
            if (OperatingSystem.IsLinux())
            {
                // Preserve ordinary permissions, not privileged execution bits. No ownership or ACL transfer.
                return (int)(File.GetUnixFileMode(path) & (UnixFileMode)0x3ff);
            }
#endif
            return 0;
        }

        private static void PreserveProfilePermissions(string from, string to)
        {
#if NET8_0_OR_GREATER
            if (OperatingSystem.IsLinux())
            {
                int mode = ProfilePermissions(from);
                File.SetUnixFileMode(to, (UnixFileMode)mode);
                if (File.GetUnixFileMode(to) != (UnixFileMode)mode)
                    throw new IOException("Stopped-world backup permissions could not be preserved: " + from);
            }
#endif
        }

        private static void CreatePrivateProfileDirectory(string path)
        {
#if NET8_0_OR_GREATER
            if (OperatingSystem.IsLinux())
            {
                const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(path, mode);
                File.SetUnixFileMode(path, mode);
                return;
            }
#endif
            Directory.CreateDirectory(path);
        }

        // Hash names, ordinary Unix modes, tree structure and contents. A retry
        // compares durable state too, not just the checkpoint number. The live
        // process may rotate its three diagnostic files on each startup.
        private static string ImageDigest(string baseDir, bool forRetry = false, string externalConfiguration = null)
        {
            void WriteFile(BinaryWriter writer, string entry)
            {
                writer.Write(ProfilePermissions(entry));
                using (var input = File.OpenRead(entry))
                using (var fileHash = SHA256.Create())
                    writer.Write(fileHash.ComputeHash(input));
            }

            void Walk(BinaryWriter writer, string dir, int depth, string rootChild)
            {
                RegularProfileEntry(dir);
                writer.Write(ProfilePermissions(dir));
                var entries = Directory.GetFileSystemEntries(dir);
                Array.Sort(entries, StringComparer.Ordinal);
                foreach (string entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    if (!forRetry && depth == 0 && name == CompleteImageName) continue;
                    if (forRetry && ((depth == 0 && (name == "world.lock" || name == PendingReplacementMarker)) ||
                        (depth == 1 && rootChild == "logs" &&
                         (name == "server.log" || name == "server.prev.log" || name == "server.status.json"))))
                        continue;
                    bool isDir = (RegularProfileEntry(entry) & FileAttributes.Directory) != 0;
                    writer.Write((byte)(isDir ? 1 : 2));
                    writer.Write(name);
                    if (isDir) Walk(writer, entry, depth + 1, depth == 0 ? name : rootChild);
                    else WriteFile(writer, entry);
                }
                writer.Write((byte)0);
            }

            using (var hash = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    Walk(writer, baseDir, 0, "");
                    if (forRetry)
                    {
                        foreach (string suffix in new[] { "", ".bak" })
                        {
                            string path = externalConfiguration == null ? null : externalConfiguration + suffix;
                            bool exists = File.Exists(path);
                            writer.Write(exists);
                            if (exists)
                            {
                                RegularProfileEntry(path);
                                WriteFile(writer, path);
                            }
                        }
                    }
                }
                stream.FlushFinalBlock();
                return BitConverter.ToString(hash.Hash).Replace("-", "");
            }
        }

        private static void RemoveProfileStaging(string staging, string owner)
        {
            if (!Directory.Exists(staging)) return;
            RegularProfileEntry(staging);
            string marker = Path.Combine(staging, StagingOwnerName);
            if (!File.Exists(marker))
            {
                // An interruption before writing the marker can leave an empty
                // directory. Never recurse into an unrecognized staging tree.
                Directory.Delete(staging, recursive: false);
                return;
            }
            RegularProfileEntry(marker);
            if (!string.Equals(File.ReadAllText(marker), owner, StringComparison.Ordinal))
                throw new IOException("The PRO6 staging directory belongs to another world: " + staging);

            void Remove(string dir, bool root)
            {
                RegularProfileEntry(dir);
                CreatePrivateProfileDirectory(dir); // A copied directory may have been read-only.
                foreach (string entry in Directory.GetFileSystemEntries(dir))
                {
                    if (root && Path.GetFileName(entry) == StagingOwnerName) continue;
                    if ((RegularProfileEntry(entry) & FileAttributes.Directory) != 0) Remove(entry, false);
                    else File.Delete(entry);
                }
                if (root) File.Delete(marker); // Keep the ownership proof until every other file is gone.
                Directory.Delete(dir);
            }
            Remove(staging, true);
        }

        internal sealed class PreparedProfileBackup : IDisposable
        {
            internal string Target, Adoption, Staging, Owner;
            internal GenerationManifest Baseline;
            internal ulong Epoch;

            internal string Publish(ulong replayedThrough, bool requiresExact)
            {
                string retained = !requiresExact && Adoption != null ? Adoption : Target;
                if (retained == null)
                    throw new IOException("The PRO6 cutover backup retry limit was reached. Move an earlier verified cutover image to safe storage before retrying.");
                if (Staging == null || retained == Adoption)
                {
                    // A previous attempt could have stopped just after its final rename.
                    SyncProfileDirectory(Path.GetDirectoryName(retained));
                    return retained;
                }

                string info = "Verified stopped-world image. Stop the server; restore world/ as a whole; never mix individual files.\n" +
                    "World " + Baseline.WorldId + ", epoch " + Epoch + ", generation " + Baseline.Generation + ".\n" +
                    (Baseline.VerifiedPro6 ? "The source already contained PRO6: this image is NOT a PRO5 downgrade.\n" :
                    "Only use a binary compatible with this checkpoint, its WAL and its plugins. Changes after this backup are not included.\n") +
                    "UTC: " + DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + "\n" +
                    "Checkpoint OpId: " + Baseline.LastOperationId + "; startup WAL replay validated through OpId: " + replayedThrough + ".\n" +
                    "The original WAL is copied in full, including any repairable torn tail.\n" +
                    InventoryLabel + ImageDigest(Staging) + "\n";
                WriteFileDurable(Path.Combine(Staging, CompleteImageName), Encoding.UTF8.GetBytes(info));
                SyncProfileDirectory(Staging);
                Directory.Move(Staging, retained);
                Staging = null;
                SyncProfileDirectory(Path.GetDirectoryName(retained));
                return retained;
            }

            public void Dispose()
            {
                if (Staging == null) return;
                // If cleanup itself fails, the same owned path is reused (or
                // explicitly refused) on retry; it cannot multiply on disk.
                try { RemoveProfileStaging(Staging, Owner); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException) { }
            }
        }

        private static PreparedProfileBackup StageStoppedProfileBackup(string directory, GenerationManifest expected,
            ulong epoch, string configuration, bool requiresExact)
        {
            string source = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(source);
            if (string.IsNullOrEmpty(parent)) throw new IOException("Cannot create a stopped-world backup beside the world root.");
            string identity = ComputeSha256Hex(Encoding.UTF8.GetBytes(expected.WorldId + ":" + epoch));
            // v1 images were byte-only and did not verify modes. Preserve them as
            // earlier recovery points without trusting them as ready v2 images.
            string primary = Path.Combine(parent, Path.GetFileName(source) + ".before-pro6-" + identity.Substring(0, 16) + "-v2");
            string staging = primary + ".partial";
            string owner = "SailwindCoop PRO6 staging v2\n" + source + "\n" + expected.WorldId + "\n" + epoch;
            RemoveProfileStaging(staging, owner);

            string external = null;
            if (!string.IsNullOrWhiteSpace(configuration))
            {
                string path = Path.GetFullPath(configuration);
                var comparison = Path.DirectorySeparatorChar == (char)92 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!path.StartsWith(source + Path.DirectorySeparatorChar, comparison)) external = path;
            }

            void VerifyCompleted(string candidate)
            {
                string image = Path.Combine(candidate, "world");
                string recordPath = Path.Combine(candidate, CompleteImageName);
                RegularProfileEntry(candidate);
                RegularProfileEntry(recordPath);
                if (!TryLoadLatestValidReadOnly(image, out var saved, out _, out var past) ||
                    saved.WorldEpoch != epoch || saved.WorldId != expected.WorldId ||
                    !File.ReadAllText(recordPath).EndsWith(InventoryLabel + ImageDigest(candidate) + "\n", StringComparison.Ordinal))
                    throw new InvalidDataException("The existing stopped-world PRO6 backup cannot be verified: " + candidate);
                ReadCheckpointTemplate(image, past, out _);
            }

            string sourceRetryDigest = null;
            bool IsExact(string candidate)
            {
                sourceRetryDigest ??= ImageDigest(source, forRetry: true, externalConfiguration: external);
                return string.Equals(sourceRetryDigest, ImageDigest(Path.Combine(candidate, "world"), forRetry: true,
                    externalConfiguration: Path.Combine(candidate, ExternalConfigName)), StringComparison.Ordinal);
            }

            var plan = new PreparedProfileBackup { Target = primary, Owner = owner, Baseline = expected, Epoch = epoch };
            if (Directory.Exists(primary))
            {
                VerifyCompleted(primary);
                plan.Adoption = primary;
                if (!requiresExact || IsExact(primary)) return plan;
                plan.Target = null;
                for (int i = 1; i <= MaxCutoverCopies; i++)
                {
                    string cutover = primary + "-cutover-" + i;
                    if (Directory.Exists(cutover))
                    {
                        VerifyCompleted(cutover);
                        if (!IsExact(cutover)) continue;
                        plan.Target = cutover;
                        return plan;
                    }
                    if (plan.Target == null && !File.Exists(cutover)) plan.Target = cutover;
                }
                // With no new slot, ordinary startup can still continue from the
                // verified adoption image if replay does not require the fence.
                if (plan.Target == null) return plan;
            }
            if (File.Exists(plan.Target))
                throw new IOException("The stopped-world backup destination is already occupied: " + plan.Target);

            string copy = Path.Combine(staging, "world");

            void CopyFile(string from, string to)
            {
                RegularProfileEntry(from);
                using (var original = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.WriteThrough))
                using (var hash = SHA256.Create())
                {
                    original.CopyTo(output);
                    PreserveProfilePermissions(from, to);
                    output.Flush(true);
                    original.Position = output.Position = 0;
                    if (!hash.ComputeHash(original).SequenceEqual(hash.ComputeHash(output)))
                        throw new IOException("Stopped-world backup checksum mismatch: " + from);
                }
            }

            void Tree(string from, string to, bool root)
            {
                RegularProfileEntry(from);
                CreatePrivateProfileDirectory(to);
                foreach (string file in Directory.GetFiles(from))
                {
                    string leaf = Path.GetFileName(file);
                    if (root && leaf == "world.lock") continue;
                    if (root && leaf == PendingReplacementMarker)
                        CopyFile(file, Path.Combine(staging, "embedded-transaction-token.txt"));
                    else CopyFile(file, Path.Combine(to, leaf));
                }
                foreach (string child in Directory.GetDirectories(from))
                    Tree(child, Path.Combine(to, Path.GetFileName(child)), false);
                PreserveProfilePermissions(from, to);
                SyncProfileDirectory(to);
            }

            try
            {
                CreatePrivateProfileDirectory(staging);
                plan.Staging = staging;
                WriteFileDurable(Path.Combine(staging, StagingOwnerName), Encoding.UTF8.GetBytes(owner));
                SyncProfileDirectory(staging);
                Tree(source, copy, true);
                if (external != null)
                    foreach (string suffix in new[] { "", ".bak" })
                        if (File.Exists(external + suffix))
                            CopyFile(external + suffix, Path.Combine(staging, ExternalConfigName + suffix));

                if (!TryLoadLatestValidReadOnly(copy, out var db, out _, out var verified) ||
                    verified.Generation != expected.Generation || verified.WorldId != expected.WorldId ||
                    verified.VerifiedWorldStateVersion != expected.VerifiedWorldStateVersion ||
                    verified.LastOperationId != expected.LastOperationId || db.WorldEpoch != epoch ||
                    !string.Equals(verified.ProfilesSha256, expected.ProfilesSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(verified.WorldStateSha256, expected.WorldStateSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The stopped-world copy did not reopen the same checkpoint.");
                ReadCheckpointTemplate(copy, verified, out _);
                // No COMPLETE marker until the host validates WAL replay.
                return plan;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                plan.Dispose();
                throw new IOException("Stopped-world PRO6 backup did not complete. No profile cutover was performed: " + staging, ex);
            }
        }
    }
}
