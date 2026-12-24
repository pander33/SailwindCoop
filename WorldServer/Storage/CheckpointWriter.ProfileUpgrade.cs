using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using SailwindCoop.Sync;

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

        internal static void SyncStorageDirectory(string directory)
        {
#if NET8_0_OR_GREATER
            if (OperatingSystem.IsLinux())
            {
                // Posix fsync(file) does not make its directory entry durable. All calls
                // use known existing directories; O_RDONLY=0 works with x64 and arm64.
                int fd = OpenDirectoryFd(directory, 0);
                if (fd < 0) throw new IOException("Cannot open a storage directory for sync: " + directory);
                try
                {
                    if (SyncDirectoryFd(fd) != 0) throw new IOException("Cannot sync a storage directory: " + directory);
                }
                finally { CloseDirectoryFd(fd); }
            }
#endif
        }
        internal static Func<string, bool> IsMountPoint = IsSystemMountPoint;

        internal static bool IsSystemMountPoint(string directory)
        {
#if NET8_0_OR_GREATER
            if (OperatingSystem.IsLinux())
            {
                try { return Array.Exists(DriveInfo.GetDrives(), d => d.Name.TrimEnd('/') == directory); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
#endif
            return false;
        }

        // Backups made before an upgrade lie beside the world. If the world folder is a volume of its own, as in
        // Docker, that place is another disk and may vanish: then they go into its backups folder, which no copy includes.
        internal static string UpgradeBackupParent(string source)
        {
            string parent = Path.GetDirectoryName(source);
            if (!IsMountPoint(source)) return parent;
            string inside = Path.Combine(source, "backups");
            if (!Directory.Exists(inside))
            {
                Directory.CreateDirectory(inside);
                SyncStorageDirectory(source);
            }
            return inside;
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

        // Only a writer under world.lock may prepare an image. Startup already
        // verified replay in memory and has not opened or repaired the disk WAL.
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
            lock (_filesGate) FencePrivateProfileCheckpointLocked();
        }

        private void FencePrivateProfileCheckpointLocked()
        {
            if (Path.GetFileName(TemplatePath(_worldDir)) == Pro6TemplateName)
            {
                if (!_profileFenceFlushed) { SyncStorageDirectory(_worldDir); _profileFenceFlushed = true; }
                return;
            }
            if (_lockStream == null || _stoppedProfileBackup == null ||
                !File.Exists(Path.Combine(_stoppedProfileBackup, CompleteImageName)))
                throw new InvalidDataException("Writing a PRO6 profile requires a verified stopped-world backup. Reopen this world normally to prepare the migration.");
            // The deployed PRO5 host requires this exact root file even after selecting
            // previous.manifest. Do not rewrite the two pointers or any generation.
            File.Move(Path.Combine(_worldDir, "template.save"), Path.Combine(_worldDir, Pro6TemplateName));
            SyncStorageDirectory(_worldDir);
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
                // A linked world folder has its own useless 0777 mode; copy the mode of the real folder.
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    path = Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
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

        private static StringComparer ProfilePathComparer => Path.DirectorySeparatorChar == (char)92
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static bool ProfileArtifactName(string name, string expected) =>
            ProfilePathComparer.Equals(name, expected);

        private static string ProfileChildPath(string parent, string leaf) =>
            parent.Length == 0 ? leaf : parent + "/" + leaf;

        private sealed class ProfileRuntimePaths
        {
            private static readonly string[] RpcSuffixes = { ".req.json", ".res.json", ".tmp" };
            private readonly string _configuredLogs, _panelRpc;
            internal readonly string Configuration, RelativeConfiguration;

            internal ProfileRuntimePaths(string source, string configuration)
            {
                if (string.IsNullOrWhiteSpace(configuration)) return;
                Configuration = Path.GetFullPath(configuration);
                string prefix = source + Path.DirectorySeparatorChar;
                var comparison = Path.DirectorySeparatorChar == (char)92 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!Configuration.StartsWith(prefix, comparison)) return;
                RelativeConfiguration = Configuration.Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/');
                int slash = RelativeConfiguration.LastIndexOf('/');
                // Same config-relative mailbox as PanelFileRpcHost. No other
                // directory (including plugin_data with matching names) is a mailbox.
                _configuredLogs = ProfileChildPath(slash < 0 ? "" : RelativeConfiguration.Substring(0, slash), "logs");
                _panelRpc = ProfileChildPath(_configuredLogs, "panel-rpc");
            }

            // Identify candidates without opening their contents, even if a panel writer has them locked.
            internal bool Exclude(string relativeDirectory, string name, string fullPath)
            {
                if (relativeDirectory.Length == 0 && ProfileArtifactName(name, "backups")) return true;
                if ((ProfileArtifactName(relativeDirectory, "logs") || ProfileArtifactName(relativeDirectory, _configuredLogs)) &&
                    (ProfileArtifactName(name, "server.log") || ProfileArtifactName(name, "server.prev.log") ||
                     ProfileArtifactName(name, "server.status.json")))
                    return true;
                if (!ProfileArtifactName(relativeDirectory, _panelRpc)) return false;
                foreach (string suffix in RpcSuffixes)
                {
                    if (name.Length != 32 + suffix.Length || !ProfileArtifactName(name.Substring(32), suffix) ||
                        !Guid.TryParseExact(name.Substring(0, 32), "N", out _)) continue;
                    // The panel only writes files. A directory can have the
                    // same name but contains durable operator state.
                    try { return (File.GetAttributes(fullPath) & FileAttributes.Directory) == 0; }
                    catch (FileNotFoundException) { return true; } // A transient may rotate mid-enumeration.
                    catch (DirectoryNotFoundException) { return true; }
                }
                return false;
            }

            internal bool IsRuntimeDirectory(string relative) => ProfileArtifactName(relative, "logs") ||
                ProfileArtifactName(relative, _configuredLogs) || ProfileArtifactName(relative, _panelRpc);
        }

        private static string SeparateProfileConfiguration(string source, ProfileRuntimePaths runtime)
        {
            if (runtime.RelativeConfiguration == null) return runtime.Configuration;
            string[] parts = runtime.RelativeConfiguration.Split('/');
            string relative = "";
            bool excluded = false;
            string candidate = source;
            foreach (string part in parts)
            {
                candidate = Path.Combine(candidate, part);
                if (runtime.Exclude(relative, part, candidate)) { excluded = true; break; }
                relative = ProfileChildPath(relative, part);
            }
            if (!excluded) return null; // Included in the world tree.

            // An explicitly configured file under a skipped path is still durable.
            // Collect only that file and its backup, never traverse a linked
            // archive directory even if the configured file name is below it.
            string ancestor = source;
            for (int i = 0; i + 1 < parts.Length; i++)
            {
                ancestor = Path.Combine(ancestor, parts[i]);
                if ((RegularProfileEntry(ancestor) & FileAttributes.Directory) == 0)
                    throw new InvalidDataException("A configured server file has a non-directory parent: " + ancestor);
            }
            return runtime.Configuration;
        }

        private static bool ExcludeProfileLock(string relativeDirectory, string name) =>
            relativeDirectory.Length == 0 && ProfileArtifactName(name, "world.lock");

        private sealed class ProfileRetryCut
        {
            internal string Digest;
            internal readonly Dictionary<string, int> RuntimeModes = new Dictionary<string, int>(ProfilePathComparer);

            internal bool Matches(ProfileRetryCut other)
            {
                if (!string.Equals(Digest, other.Digest, StringComparison.Ordinal)) return false;
                // Empty runtime shells may be absent on one side. If present
                // on both, distinguish deliberate chmod from log-only rotation.
                foreach (var mode in RuntimeModes)
                    if (other.RuntimeModes.TryGetValue(mode.Key, out int compared) && mode.Value != compared)
                        return false;
                return true;
            }
        }

        private static ProfileRetryCut ReadProfileRetryCut(string world, ProfileRuntimePaths runtime,
            string configuration, bool liveSource)
        {
            var cut = new ProfileRetryCut();
            cut.Digest = ImageDigest(world, runtime, cut, configuration, liveSource);
            return cut;
        }

        // Hash names, ordinary Unix modes, tree structure and contents. Retry
        // ignores runtime paths on both sides; a COMPLETE inventory still hashes
        // everything actually stored, even in an older v2 backup.
        private static string ImageDigest(string baseDir, ProfileRuntimePaths runtime = null, ProfileRetryCut retry = null,
            string externalConfiguration = null, bool readLiveSource = false)
        {
            bool forRetry = retry != null;
            void WriteFile(BinaryWriter writer, string entry)
            {
                writer.Write(ProfilePermissions(entry));
                var share = readLiveSource ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
                using (var input = new FileStream(entry, FileMode.Open, FileAccess.Read, share))
                using (var fileHash = SHA256.Create())
                    writer.Write(fileHash.ComputeHash(input));
            }

            bool EmptyRuntimeDirectory(string dir, string relative)
            {
                retry.RuntimeModes[relative] = ProfilePermissions(dir);
                foreach (string entry in Directory.GetFileSystemEntries(dir))
                {
                    string leaf = Path.GetFileName(entry);
                    if (runtime.Exclude(relative, leaf, entry)) continue;
                    string child = ProfileChildPath(relative, leaf);
                    if (runtime.IsRuntimeDirectory(child) &&
                        (RegularProfileEntry(entry) & FileAttributes.Directory) != 0 &&
                        EmptyRuntimeDirectory(entry, child)) continue;
                    return false; // Even an empty operator-created subdirectory counts.
                }
                return true;
            }

            void Walk(BinaryWriter writer, string dir, string relative)
            {
                // The live world folder itself may be a link; nothing inside it, and no backup, may.
                if (!readLiveSource || relative.Length != 0) RegularProfileEntry(dir);
                writer.Write(ProfilePermissions(dir));
                var entries = Directory.GetFileSystemEntries(dir);
                Array.Sort(entries, StringComparer.Ordinal);
                foreach (string entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    if (!forRetry && relative.Length == 0 && name == CompleteImageName) continue;
                    if (forRetry && (runtime.Exclude(relative, name, entry) || ExcludeProfileLock(relative, name) ||
                        (relative.Length == 0 && ProfileArtifactName(name, PendingReplacementMarker))))
                        continue;
                    bool isDir = (RegularProfileEntry(entry) & FileAttributes.Directory) != 0;
                    string child = ProfileChildPath(relative, name);
                    if (forRetry && isDir && runtime.IsRuntimeDirectory(child) && EmptyRuntimeDirectory(entry, child))
                        continue;
                    writer.Write((byte)(isDir ? 1 : 2));
                    writer.Write(name);
                    if (isDir) Walk(writer, entry, child);
                    else WriteFile(writer, entry);
                }
                writer.Write((byte)0);
            }

            using (var hash = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    Walk(writer, baseDir, "");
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
                    SyncStorageDirectory(Path.GetDirectoryName(retained));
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
                SyncStorageDirectory(Staging);
                AtomicSaveFile.MoveDirectory(Staging, retained);
                Staging = null;
                SyncStorageDirectory(Path.GetDirectoryName(retained));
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
            string imageName = Path.GetFileName(source) + ".before-pro6-" + identity.Substring(0, 16) + "-v2";
            string primary = Path.Combine(parent, imageName);
            if (!Directory.Exists(primary)) primary = Path.Combine(UpgradeBackupParent(source), imageName);
            string staging = primary + ".partial";
            string owner = "SailwindCoop PRO6 staging v2\n" + source + "\n" + expected.WorldId + "\n" + epoch;
            RemoveProfileStaging(staging, owner);

            var runtime = new ProfileRuntimePaths(source, configuration);
            string external = SeparateProfileConfiguration(source, runtime);

            void VerifyCompleted(string candidate)
            {
                string image = Path.Combine(candidate, "world");
                string recordPath = Path.Combine(candidate, CompleteImageName);
                RegularProfileEntry(candidate);
                RegularProfileEntry(recordPath);
                if (!File.ReadAllText(recordPath).EndsWith(InventoryLabel + ImageDigest(candidate) + "\n", StringComparison.Ordinal) ||
                    !TryLoadLatestValidReadOnly(image, out var saved, out _, out var past) ||
                    saved.WorldEpoch != epoch || saved.WorldId != expected.WorldId)
                    throw new InvalidDataException("The existing stopped-world PRO6 backup cannot be verified: " + candidate);
                ReadCheckpointTemplate(image, past, out _);
            }

            ProfileRetryCut sourceRetry = null;
            bool IsExact(string candidate)
            {
                sourceRetry ??= ReadProfileRetryCut(source, runtime, external, liveSource: true);
                return sourceRetry.Matches(ReadProfileRetryCut(Path.Combine(candidate, "world"), runtime,
                    Path.Combine(candidate, ExternalConfigName), liveSource: false));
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
                // Report the retry cap without building another full stage.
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

            void Tree(string from, string to, string relative)
            {
                if (relative.Length != 0) RegularProfileEntry(from); // The world folder itself may be a link.
                CreatePrivateProfileDirectory(to);
                foreach (string entry in Directory.GetFileSystemEntries(from))
                {
                    string leaf = Path.GetFileName(entry);
                    if (runtime.Exclude(relative, leaf, entry) || ExcludeProfileLock(relative, leaf)) continue;
                    if (relative.Length == 0 && ProfileArtifactName(leaf, PendingReplacementMarker))
                        CopyFile(entry, Path.Combine(staging, "embedded-transaction-token.txt"));
                    else if ((RegularProfileEntry(entry) & FileAttributes.Directory) != 0)
                        Tree(entry, Path.Combine(to, leaf), ProfileChildPath(relative, leaf));
                    else CopyFile(entry, Path.Combine(to, leaf));
                }
                PreserveProfilePermissions(from, to);
                SyncStorageDirectory(to);
            }

            try
            {
                CreatePrivateProfileDirectory(staging);
                plan.Staging = staging;
                WriteFileDurable(Path.Combine(staging, StagingOwnerName), Encoding.UTF8.GetBytes(owner));
                SyncStorageDirectory(staging);
                Tree(source, copy, "");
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
                // The caller already proved replay; publication remains explicit.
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
