using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SailwindCoop.Sync
{
    /// <summary>Commit a fully written file on the same volume; never delete the old target.</summary>
    internal static class AtomicSaveFile
    {
        private static readonly int[] RetryDelaysMs = { 5, 15, 35, 75 };
        private static readonly int[] DirectoryRetryDelaysMs = { 5, 15, 35, 75, 150, 300, 600 };

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(SafeFileHandle hFile);

        private static void RetryIo(Action op)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    op();
                    return;
                }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < RetryDelaysMs.Length)
                {
                    Thread.Sleep(RetryDelaysMs[attempt]);
                }
            }
        }

        // Publishes a finished directory. A scanner or indexer that has just opened
        // one of its files blocks the rename for a moment on Windows. Never merges
        // into or replaces an existing target: that refusal is final.
        internal static void MoveDirectory(string source, string target)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Move(source, target);
                    return;
                }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) &&
                    attempt < DirectoryRetryDelaysMs.Length && Directory.Exists(source) &&
                    !Directory.Exists(target) && !File.Exists(target))
                {
                    Thread.Sleep(DirectoryRetryDelaysMs[attempt]);
                }
            }
        }

        private static void FlushHardwareBuffers(FileStream stream)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try { FlushFileBuffers(stream.SafeFileHandle); } catch { }
        }

        public static void Write(string path, Action<Stream> serialize, bool preserveBackup = false)
            => WriteStaged(path, serialize, temp => Commit(temp, path, preserveBackup));

        // All Co-op writers of a game slot share this lease across processes. The
        // file stays put; removing it on release would race the next holder.
        internal static FileStream AcquireVanillaSlotWriter(string target)
            => AcquireVanillaSlotLease(target, reading: false);

        private static FileStream AcquireVanillaSlotLease(string target, bool reading)
        {
            string path = Path.GetFullPath(target);
            FileStream lease = null;
            try
            {
                string lockPath = path + ".coop-write.lock";
                RetryIo(() =>
                {
                    if (reading)
                    {
                        // An existing lock needs no write permission for a reader.
                        // Every publisher requires FileShare.None on the same file.
                        try
                        {
                            lease = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                            return;
                        }
                        catch (FileNotFoundException) { } // First cooperating reader creates the lock.
                    }
                    lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                });
                return lease;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new IOException("Could not lock vanilla save slot '" + path + "' for " + (reading ? "reading" : "writing") + ".", e);
            }
        }

        private static byte[] ReadSlotFingerprint(string path, bool keepBytes, out byte[] bytes)
        {
            bytes = null;
            using (var sha = SHA256.Create())
            {
                try
                {
                    if (keepBytes)
                    {
                        bytes = File.ReadAllBytes(path);
                        return sha.ComputeHash(bytes);
                    }
                    using (var input = File.OpenRead(path)) return sha.ComputeHash(input);
                }
                catch (FileNotFoundException) { return null; } // A missing target is its own predecessor.
            }
        }

        internal static string VanillaCargoCheckpointPath(string primary, byte[] primaryFingerprint)
            => primary + ".coopsave-" + BitConverter.ToString(primaryFingerprint).Replace("-", "");

        private static IEnumerable<string> VanillaCargoCheckpoints(string primary)
        {
            string path = Path.GetFullPath(primary);
            string prefix = Path.GetFileName(path) + ".coopsave-";
            var comparison = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string candidate in Directory.EnumerateFiles(Path.GetDirectoryName(path), prefix + "*"))
            {
                string name = Path.GetFileName(candidate);
                if (name.Length == prefix.Length + 64 && name.StartsWith(prefix, comparison) &&
                    name.Skip(prefix.Length).All(Uri.IsHexDigit))
                    yield return candidate;
            }
        }

        internal static string ResolveVanillaSlotReadPath(string primary)
        {
            if (!File.Exists(primary) || !VanillaCargoCheckpoints(primary).Any()) return primary;
            // Another process can publish equal-length bytes with the same timestamp.
            byte[] fingerprint = ReadSlotFingerprint(primary, keepBytes: false, out _);
            string checkpoint = fingerprint == null ? null : VanillaCargoCheckpointPath(primary, fingerprint);
            return File.Exists(checkpoint) ? checkpoint : primary;
        }

        internal static FileStream OpenVanillaSlotRead(string primary, FileMode mode, Action<Exception> reportLookupError)
        {
            string path = Path.GetFullPath(primary);
            using (AcquireVanillaSlotLease(path, reading: true))
            {
                string effective = path;
                try { effective = ResolveVanillaSlotReadPath(path); }
                catch (Exception error) { reportLookupError?.Invoke(error); }
                // Pin this exact version while the slot is leased, then release the
                // lease before reading it. On Windows the publisher may now rename
                // or replace the name without invalidating the old open descriptor.
                return File.Open(effective, mode, FileAccess.Read, FileShare.Read | FileShare.Delete);
            }
        }

        // Call after committing, under the writer lease. The exact overlay of the
        // published bytes must already be inactive; a busy historical file is only debris.
        internal static void PruneVanillaCargoCheckpoints(string primary)
        {
            try { foreach (string checkpoint in VanillaCargoCheckpoints(primary)) DeleteTemporary(checkpoint); }
            catch { } // Cleanup is not another commit condition.
        }

        private static string RetireMatchingCargoCheckpoint(string primary, string checkpoint)
        {
            try
            {
                if ((File.GetAttributes(checkpoint) & FileAttributes.Directory) != 0) return null;
            }
            catch (FileNotFoundException) { return null; }
            string inactive = primary + ".coop-retired-" + Guid.NewGuid().ToString("N");
            File.Move(checkpoint, inactive);
            return inactive;
        }

        private static byte[] ReadCargoFingerprint(string primary, byte[] primaryFingerprint) => primaryFingerprint == null
            ? null : ReadSlotFingerprint(VanillaCargoCheckpointPath(primary, primaryFingerprint), keepBytes: false, out _);

        private static bool SameFingerprint(byte[] before, byte[] after)
            => before == null ? after == null : after != null && before.SequenceEqual(after);

        // A menu exit has two durability boundaries: the hosted checkpoint and the
        // owner's vanilla slot. The latter must not be renamed until the former succeeds.
        internal sealed class PreparedSlot : IDisposable
        {
            private string _temp;
            private readonly bool _preserveBackup;
            private readonly byte[] _predecessor;
            private readonly byte[] _cargoPredecessor;
            private readonly byte[] _projection;
            internal string TargetPath { get; }
            // Publishing gets the new SHA-256 after the last check and before the replacement; a throw
            // keeps the slot. Published follows the replacement and must not throw.
            internal Func<IDisposable> HoldExternalWitness { get; set; }
            // An absence witness has no file handle. Revalidate it at the last possible
            // precommit boundary; this cannot prevent an uncooperative external writer race.
            internal Action VerifyExternalWitness { get; set; }
            internal Action<string> Publishing;
            internal Action Published;
            internal const string StaleSlotMessage = "The vanilla save slot changed while preparing the export; it was not overwritten.";

            internal static PreparedSlot Stage(string target, bool keepPersonalBytes,
                Func<byte[], byte[]> synthesize, bool preserveBackup)
            {
                if (string.IsNullOrWhiteSpace(target))
                    throw new ArgumentException("Output save path must not be empty.", nameof(target));
                string path = Path.GetFullPath(target);
                Directory.CreateDirectory(Path.GetDirectoryName(path));

                // Use the same source bytes for the personal overlay and the comparison.
                // Release the lease before synthesis / hosted checkpoint IO. A concurrent
                // native save may finish during this time, but then this export is stale.
                byte[] predecessor, cargoPredecessor;
                byte[] personalBytes;
                using (AcquireVanillaSlotWriter(path))
                {
                    predecessor = ReadSlotFingerprint(path, keepPersonalBytes, out personalBytes);
                    // This sidecar can be the file the game actually loads for the slot,
                    // even if the primary bytes are unchanged (e.g. a Classic cargo sale).
                    cargoPredecessor = ReadCargoFingerprint(path, predecessor);
                }
                return new PreparedSlot(path, synthesize(personalBytes), preserveBackup, predecessor, cargoPredecessor);
            }

            private PreparedSlot(string target, byte[] bytes, bool preserveBackup, byte[] predecessor, byte[] cargoPredecessor)
            {
                if (bytes == null || bytes.Length == 0)
                    throw new InvalidDataException("Synthesized save bytes must not be empty.");

                TargetPath = target;
                _preserveBackup = preserveBackup;
                _predecessor = predecessor;
                _cargoPredecessor = cargoPredecessor;
                using (var sha = SHA256.Create()) _projection = sha.ComputeHash(bytes);
                _temp = StageFile(target, stream => stream.Write(bytes, 0, bytes.Length));
                try
                {
                    // Verify the exact serialized projection without deserializing user data.
                    using (var staged = File.OpenRead(_temp))
                    {
                        if (staged.Length != bytes.Length) throw new IOException("Incomplete staged vanilla save.");
                        var buffer = new byte[8192];
                        for (int offset = 0; offset < bytes.Length;)
                        {
                            int n = staged.Read(buffer, 0, Math.Min(buffer.Length, bytes.Length - offset));
                            if (n == 0) throw new EndOfStreamException("Incomplete staged vanilla save.");
                            for (int i = 0; i < n; i++)
                                if (buffer[i] != bytes[offset + i]) throw new IOException("Staged vanilla save did not verify.");
                            offset += n;
                        }
                    }
                }
                catch { Dispose(); throw; }
            }

            internal void Publish()
            {
                if (_temp == null) throw new InvalidOperationException("The prepared slot is no longer available.");
                using (AcquireVanillaSlotWriter(TargetPath))
                using (HoldExternalWitness?.Invoke())
                {
                    if (Publishing != null)
                    {
                        bool stale = false;
                        RetryIo(() =>
                        {
                            byte[] current = ReadSlotFingerprint(TargetPath, keepBytes: false, out _);
                            stale = !SameFingerprint(_predecessor, current) ||
                                !SameFingerprint(_cargoPredecessor, ReadCargoFingerprint(TargetPath, current));
                        });
                        if (stale) throw new IOException(StaleSlotMessage);
                        Publishing(BitConverter.ToString(_projection).Replace("-", "").ToLowerInvariant());
                    }
                    string checkpoint = VanillaCargoCheckpointPath(TargetPath, _projection);
                    string retired = null;
                    bool changed = false;
                    bool attemptedPrimaryCommit = false;
                    try
                    {
                        RetryIo(() =>
                        {
                            byte[] current = ReadSlotFingerprint(TargetPath, keepBytes: false, out _);
                            changed = !SameFingerprint(_predecessor, current) ||
                                !SameFingerprint(_cargoPredecessor, ReadCargoFingerprint(TargetPath, current));
                            if (changed) return;
                            VerifyExternalWitness?.Invoke();

                            // Block the exact overlay that would shadow these bytes. A
                            // distinct hash's overlay is inactive before the base commit,
                            // and can be put back if that commit fails.
                            if (retired == null) retired = RetireMatchingCargoCheckpoint(TargetPath, checkpoint);
                            // For identical bytes, retiring the active overlay is the only
                            // state change needed. This is the commit, not a pre-delete
                            // followed by a fallible rewrite or rotation of the same base.
                            if (retired != null && SameFingerprint(current, _projection)) return;

                            // Compare on each retry. A missing predecessor must use Move (never
                            // overwrite a newly created file). An external writer ignoring the
                            // lease can still race comparison and Replace of an existing slot.
                            attemptedPrimaryCommit = true;
                            CommitOnce(_temp, TargetPath, _preserveBackup || PreserveSlotBackup(TargetPath),
                                replaceExisting: current != null);
                        });
                        if (changed) throw new IOException(StaleSlotMessage);
                    }
                    catch (Exception publishError)
                    {
                        if (retired == null || !RestoreCargoOrConfirmPublication(checkpoint, retired,
                            attemptedPrimaryCommit, publishError)) throw;
                    }
                    // Best effort only from here on. No subsequent cleanup failure can
                    // report that the already-committed slot was not replaced.
                    string temp = _temp;
                    _temp = null;
                    DeleteTemporary(temp);
                    if (retired != null) DeleteTemporary(retired);
                    PruneVanillaCargoCheckpoints(TargetPath);
                }
                Published?.Invoke();
            }

            private bool RestoreCargoOrConfirmPublication(string checkpoint, string retired,
                bool attemptedPrimaryCommit, Exception publishError)
            {
                try
                {
                    // If the filesystem reported an ambiguous replace error, never put
                    // the retired overlay over bytes that were actually published.
                    if (attemptedPrimaryCommit && SameFingerprint(_projection,
                        ReadSlotFingerprint(TargetPath, keepBytes: false, out _))) return true;
                    RetryIo(() => File.Move(retired, checkpoint));
                    return false;
                }
                catch (Exception restoreError)
                {
                    throw new IOException(publishError.Message + " The previous overlay was retained at '" + retired +
                        "' but could not be restored to '" + checkpoint + "': " + restoreError.Message,
                        new AggregateException(publishError, restoreError));
                }
            }

            public void Dispose()
            {
                if (_temp == null) return;
                DeleteTemporary(_temp);
                _temp = null;
            }
        }

        // Pending operation journals cannot replace an earlier unresolved request,
        // even when two local processes observe the target before either commits.
        internal static void WriteNew(string path, Action<Stream> serialize, Action beforeMove = null)
            => WriteStaged(path, serialize, temp =>
            {
                beforeMove?.Invoke();
                File.Move(temp, path);
            });

        // Rotation should be more conservative than checking whether a normal save completed.
        // Check the whole NRBF envelope without invoking BinaryFormatter on the previous slot.
        // A matching envelope is not a full graph validation; in particular this cannot detect
        // every interior corruption. Never replace an existing backup with an unchecked GZip.
        internal static bool PreserveSlotBackup(string targetPath)
        {
            if (string.IsNullOrEmpty(targetPath)) return true;
            try
            {
                using (var stream = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length < 64) return true;
                    byte first = reader.ReadByte();
                    if (first == 0x1F && reader.ReadByte() == 0x8B)
                    {
                        if (File.Exists(targetPath + ".bak")) return true;
                        // No previous backup to lose. Require the standard compression method,
                        // zero reserved flags and room for the header/trailer before retaining it.
                        return reader.ReadByte() != 8 || (reader.ReadByte() & 0xE0) != 0;
                    }

                    if (first != 0 || reader.ReadInt32() <= 0 || reader.ReadInt32() != -1 ||
                        reader.ReadInt32() != 1 || reader.ReadInt32() != 0)
                        return true;
                    stream.Position = stream.Length - 1;
                    return reader.ReadByte() != 11; // MessageEnd
                }
            }
            catch { return true; }
        }

        internal static void Commit(string stagedPath, string path, bool preserveBackup)
        {
            bool replace = File.Exists(path);
            RetryIo(() => CommitOnce(stagedPath, path, preserveBackup, replace));
        }

        // A caller that cannot safely retry must first prove the exact old pointer.
        internal static void CommitOnce(string stagedPath, string path, bool preserveBackup, bool replaceExisting)
        {
            if (replaceExisting)
                File.Replace(stagedPath, path, preserveBackup ? null : path + ".bak", ignoreMetadataErrors: true);
            else
                File.Move(stagedPath, path);
        }

        // Retries only a refusal that provably changed nothing: the staged file is still here and the target is
        // still the caller's old one, both after the failure and again after the pause. A scanner or indexer that
        // has just opened the target blocks its replacement for a moment on Windows.
        internal static void CommitUnchanged(string stagedPath, string path, bool preserveBackup, bool replaceExisting,
            Func<bool> targetUnchanged)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // A concurrently open Windows writer can complete after the retry's
                    // comparison but before File.Replace. Deny writes to the actual old
                    // file from the final comparison until the rename. Delete sharing is
                    // required by File.Replace; this is not a guard against a foreign rename.
                    using (var lease = replaceExisting && Environment.OSVersion.Platform == PlatformID.Win32NT
                        ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null)
                    {
                        if (lease != null && !targetUnchanged())
                            throw new IOException("The current pointer changed before replacement.");
                        CommitOnce(stagedPath, path, preserveBackup, replaceExisting);
                    }
                    return;
                }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) &&
                    attempt < DirectoryRetryDelaysMs.Length && File.Exists(stagedPath) && targetUnchanged())
                {
                    Thread.Sleep(DirectoryRetryDelaysMs[attempt]);
                    if (!targetUnchanged()) throw;
                }
            }
        }

        internal static void CommitVanillaSlot(string stagedPath, string path)
        {
            using (AcquireVanillaSlotWriter(path))
                Commit(stagedPath, path, PreserveSlotBackup(path));
        }

        internal static void WriteVanillaSlot(string path, Action<Stream> serialize)
            => WriteStaged(path, serialize, temp => CommitVanillaSlot(temp, path));

        internal static void WriteWorld(string path, Func<int, string> backupPath, Action<Stream> serialize,
            Action afterCommitWhileLocked = null)
            => WriteStaged(path, serialize, temp => {
                using var lease = AcquireVanillaSlotWriter(path);
                const int backups = 5;
                if (File.Exists(path))
                {
                    string prevLast = null;
                    bool committed = false;
                    int lowestMoved = backups;
                    try
                    {
                        string lastBackup = backupPath(backups);
                        if (File.Exists(lastBackup))
                        {
                            prevLast = lastBackup + "." + Guid.NewGuid().ToString("N") + ".prev";
                            RetryIo(() => File.Move(lastBackup, prevLast));
                        }
                        for (int i = backups - 1; i >= 1; i--)
                        {
                            string backup = backupPath(i);
                            if (File.Exists(backup))
                            {
                                string dest = backupPath(i + 1);
                                RetryIo(() => File.Move(backup, dest));
                                lowestMoved = i;
                            }
                        }
                        string firstBackup = backupPath(1);
                        RetryIo(() => File.Replace(temp, path, firstBackup, ignoreMetadataErrors: true));
                        committed = true;
                    }
                    catch
                    {
                        if (!committed)
                        {
                            for (int i = lowestMoved; i <= backups - 1; i++)
                            {
                                string src = backupPath(i + 1);
                                string dst = backupPath(i);
                                try { if (File.Exists(src) && !File.Exists(dst)) RetryIo(() => File.Move(src, dst)); } catch { }
                            }
                            if (prevLast != null)
                            {
                                string lastBackup = backupPath(backups);
                                try
                                {
                                    if (File.Exists(prevLast) && !File.Exists(lastBackup))
                                    {
                                        RetryIo(() => File.Move(prevLast, lastBackup));
                                        prevLast = null;
                                    }
                                }
                                catch { }
                            }
                        }
                        throw;
                    }
                    finally
                    {
                        if (committed && prevLast != null)
                        {
                            try { if (File.Exists(prevLast)) RetryIo(() => File.Delete(prevLast)); } catch { }
                        }
                    }
                }
                else
                {
                    RetryIo(() => File.Move(temp, path));
                }
                afterCommitWhileLocked?.Invoke();
            });

        /// <summary>Fast header + minimum-size sanity check for Sailwind save files (NRBF or GZip) without deserializing full graphs.</summary>
        internal static bool LooksLikeValidSaveFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length < 64) return false;
                    byte[] header = new byte[5];
                    int read = 0;
                    while (read < header.Length)
                    {
                        int n = stream.Read(header, read, header.Length - read);
                        if (n <= 0) return false;
                        read += n;
                    }
                    bool nrbf = header[0] == 0x00 && header[1] == 0x01 && header[2] == 0x00 && header[3] == 0x00 && header[4] == 0x00;
                    bool gzip = header[0] == 0x1F && header[1] == 0x8B;
                    return nrbf || gzip;
                }
            }
            catch { return false; }
        }

        // Trusted publishers can distinguish staging failures from failures once
        // their commit callback has begun; the same flushed temp is used by Write.
        internal static void WriteStaged(string path, Action<Stream> serialize, Action<string> commit)
        {
            string temp = StageFile(path, serialize);
            try { commit(temp); }
            finally { DeleteTemporary(temp); }
        }

        private static string StageFile(string path, Action<Stream> serialize)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool created = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    serialize(stream);
                    stream.Flush(true);
                    FlushHardwareBuffers(stream);
                }
                return temp;
            }
            catch
            {
                if (created) DeleteTemporary(temp);
                throw;
            }
        }

        private static void DeleteTemporary(string temp)
        {
            try { File.Delete(temp); } catch { }
        }

        public static T Read<T>(string path, Func<Stream, T> deserialize, out bool recovered)
        {
            recovered = false;
            try { using (var stream = File.OpenRead(path)) return deserialize(stream); }
            catch (Exception primary)
            {
                try
                {
                    using (var stream = File.OpenRead(path + ".bak"))
                    {
                        T result = deserialize(stream);
                        recovered = true;
                        return result;
                    }
                }
                catch (Exception backup) { throw new AggregateException("Save and backup could not be read", primary, backup); }
            }
        }
    }
}
