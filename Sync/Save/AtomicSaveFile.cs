using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SailwindCoop.Sync
{
    /// <summary>Commit a fully written file on the same volume; never delete the old target.</summary>
    internal static class AtomicSaveFile
    {
        private static readonly int[] RetryDelaysMs = { 5, 15, 35, 75 };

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

        private static void FlushHardwareBuffers(FileStream stream)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try { FlushFileBuffers(stream.SafeFileHandle); } catch { }
        }

        public static void Write(string path, Action<Stream> serialize, bool preserveBackup = false)
            => WriteStaged(path, serialize, temp => Commit(temp, path, preserveBackup));

        // Pending operation journals cannot replace an earlier unresolved request,
        // even when two local processes observe the target before either commits.
        internal static void WriteNew(string path, Action<Stream> serialize)
            => WriteStaged(path, serialize, temp => File.Move(temp, path));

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
            if (File.Exists(path))
                RetryIo(() => File.Replace(stagedPath, path, preserveBackup ? null : path + ".bak", ignoreMetadataErrors: true));
            else
                RetryIo(() => File.Move(stagedPath, path));
        }

        internal static void WriteWorld(string path, Func<int, string> backupPath, Action<Stream> serialize)
            => WriteStaged(path, serialize, temp => {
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

        private static void WriteStaged(string path, Action<Stream> serialize, Action<string> commit)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    serialize(stream);
                    stream.Flush(true);
                    FlushHardwareBuffers(stream);
                }
                commit(temp);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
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
