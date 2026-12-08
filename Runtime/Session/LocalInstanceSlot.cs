using System;
using System.IO;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Allocates a persistent 0-based process slot among concurrent SailwindCoop copies
    /// on the same machine via non-shared OS lock files so multiple local test clients
    /// receive distinct cryptographic identities and personal character profiles.
    /// </summary>
    public static class LocalInstanceSlot
    {
        private const int MaxSlots = 64;

        public sealed class Lease : IDisposable
        {
            private FileStream _stream;
            private bool _disposed;

            internal Lease(int slot, FileStream stream, string lockPath)
            {
                Slot = slot;
                _stream = stream;
                LockPath = lockPath;
            }

            public int Slot { get; }
            public string LockPath { get; }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _stream?.Dispose(); }
                catch { }
                _stream = null;
            }
        }

        private static readonly object Gate = new object();
        private static Lease _processLease;

        /// <summary>0-based slot for the current process (0 = primary instance).</summary>
        public static int CurrentSlot
        {
            get
            {
                lock (Gate)
                {
                    if (_processLease == null)
                        _processLease = AcquireInDirectory(DefaultLockDirectory());
                    return _processLease.Slot;
                }
            }
        }

        public static string DefaultLockDirectory()
        {
            string localAppData = null;
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { }
            string baseDir = !string.IsNullOrWhiteSpace(localAppData) ? localAppData : Path.GetTempPath();
            return Path.Combine(baseDir, "SailwindCoop", "instances");
        }

        public static string FormatSlotFileName(string fileName, int slot)
        {
            if (slot <= 0 || string.IsNullOrEmpty(fileName)) return fileName;
            string dir = Path.GetDirectoryName(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string formatted = stem + "." + slot + ext;
            return string.IsNullOrEmpty(dir) ? formatted : Path.Combine(dir, formatted);
        }

        public static Lease AcquireInDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return new Lease(0, null, "");

            try
            {
                Directory.CreateDirectory(directory);
                for (int slot = 0; slot < MaxSlots; slot++)
                {
                    string lockPath = Path.Combine(directory, "slot-" + slot + ".lock");
                    try
                    {
                        var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        return new Lease(slot, fs, lockPath);
                    }
                    catch (IOException)
                    {
                        // Slot held by another running instance.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Locked or inaccessible; probe next slot.
                    }
                }
            }
            catch
            {
                // Fall back to slot 0 if lock directory cannot be created.
            }

            return new Lease(0, null, "");
        }
    }
}
