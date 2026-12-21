#nullable enable
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SailwindCoop.Tools.EmbeddedOwnerQa;

internal static partial class Program
{
    // Private disposable fixture: retain the objects we actually created.
    // A normalized name alone never gives permission to dispose of a leaf.
    private static class StagedFileCustody
    {
        private const uint ReadAttributes = 0x80, ListDirectory = 1, Delete = 0x10000, Synchronize = 0x100000;
        private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        private const FileShare ShareAll = FileShare.Read | FileShare.Write | FileShare.Delete;

        internal static SafeFileHandle CreateDirectory(SafeFileHandle parent, string path)
        {
            string leaf = Path.GetFileName(path);
            if (leaf.Length == 0 || leaf.Length > 32 || !leaf.All(c => char.IsAsciiLetterOrDigit(c)))
                throw new InvalidDataException("A fixed inert stage directory name is required.");
            IntPtr buffer = Marshal.StringToHGlobalUni(leaf);
            IntPtr objectName = IntPtr.Zero;
            bool retained = false;
            try
            {
                objectName = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
                ushort length = checked((ushort)(leaf.Length * sizeof(char)));
                Marshal.StructureToPtr(new UnicodeString { Length = length, Capacity = (ushort)(length + 2), Buffer = buffer },
                    objectName, false);
                parent.DangerousAddRef(ref retained);
                var attributes = new ObjectAttributes
                {
                    Size = Marshal.SizeOf<ObjectAttributes>(), Parent = parent.DangerousGetHandle(), Name = objectName,
                    Flags = 0x40 | 0x1000, // case-insensitive, do not reparse
                };
                int result = NtCreateFile(out var raw, ReadAttributes | ListDirectory | Synchronize, ref attributes, out var io,
                    IntPtr.Zero, 0x80, ShareAll, 2, 1 | 0x20, IntPtr.Zero, 0); // FILE_CREATE, directory, synchronous
                var created = new SafeFileHandle(raw, ownsHandle: true);
                try
                {
                    if (result != 0)
                        throw new IOException("Cannot exclusively create the disposable directory: NTSTATUS " + result.ToString("X8"));
                    if (io.Information != 2) throw new InvalidDataException("Directory was not created by this operation.");
                    StagedInputHandle.RequireNamedDirectory(created, path);
                    return created;
                }
                catch { created.Dispose(); throw; }
            }
            finally
            {
                if (retained) parent.DangerousRelease();
                if (objectName != IntPtr.Zero) Marshal.FreeHGlobal(objectName);
                Marshal.FreeHGlobal(buffer);
            }
        }

        internal static SafeFileHandle PinDirectory(SafeFileHandle created, string path)
        {
            // Keep the name fixed while the directory is in use, without a
            // DELETE access request that could conflict with child CWD open.
            var pin = CreateFileW(path, ListDirectory | ReadAttributes, FileShare.Read | FileShare.Write,
                IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            try
            {
                StagedInputHandle.RequireNamedDirectory(pin, path);
                RequireSameFile(created, pin);
                return pin;
            }
            catch { pin.Dispose(); throw; }
        }

        internal static SafeFileHandle RetainNewFile(FileStream created)
        {
            string path = created.Name;
            StagedInputHandle.RequireSingleNamedFile(created.SafeFileHandle, path);
            // Attribute-only custody does not take a data sharing lock. This
            // keeps the creation object alive even if its name disappears.
            var retained = CreateFileW(path, ReadAttributes, ShareAll, IntPtr.Zero, FileMode.Open,
                OpenReparsePoint, IntPtr.Zero);
            try
            {
                StagedInputHandle.RequireSingleNamedFile(retained, path);
                RequireSameFile(created.SafeFileHandle, retained);
                return retained;
            }
            catch { retained.Dispose(); throw; }
        }

        internal static void RequireSameFile(SafeFileHandle original, SafeFileHandle current)
        {
            uint size = (uint)Marshal.SizeOf<FileIdentity>();
            if (!GetFileInformationByHandleEx(original, 18, out var a, size) ||
                !GetFileInformationByHandleEx(current, 18, out var b, size) ||
                a.Volume != b.Volume || a.Low != b.Low || a.High != b.High ||
                (a.Low == 0 && a.High == 0))
                throw new InvalidDataException("Opened file does not match the retained creation object.");
        }

        internal static SafeFileHandle OpenFileForRetirement(string path, SafeFileHandle created, uint links = 1)
        {
            // This path is only a way to acquire the deletion handle. Check
            // the exact entry and the already-open original before using it.
            var file = CreateFileW(path, Delete | ReadAttributes, FileShare.Read, IntPtr.Zero, FileMode.Open,
                OpenReparsePoint, IntPtr.Zero);
            try
            {
                StagedInputHandle.RequireNamedFile(file, path, links);
                RequireSameFile(created, file);
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        internal static void RetireDirectory(SafeFileHandle created, string path)
        {
            // Compare against the still-live original creation handle; a
            // re-opened name by itself has no authority to name new custody.
            StagedInputHandle.RequireNamedDirectory(created, path);
            using var delete = CreateFileW(path, Delete | ReadAttributes, FileShare.Read | FileShare.Write,
                IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            StagedInputHandle.RequireNamedDirectory(delete, path);
            RequireSameFile(created, delete);
            MarkForRetirement(delete);
        }

        internal static void MarkForRetirement(SafeFileHandle handle)
        {
            byte delete = 1;
            if (!SetDisposition(handle, 4, ref delete, sizeof(byte)))
                throw new IOException("Windows refused exact-object tool cleanup.", new Win32Exception(Marshal.GetLastWin32Error()));
        }

        internal static void UnlinkKnownSyntheticTestEntry(SafeFileHandle handle)
        {
            // The one deliberate fixture alias must be removed immediately
            // while its separately retained original entry is still open.
            uint deleteLink = 1 | 2; // FILE_DISPOSITION_DELETE | FILE_DISPOSITION_POSIX_SEMANTICS
            if (!SetDispositionEx(handle, 21, ref deleteLink, sizeof(uint)))
                throw new IOException("Windows refused cleanup of the explicit test link.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString { public ushort Length, Capacity; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectAttributes
        {
            public int Size;
            public IntPtr Parent, Name;
            public uint Flags;
            public IntPtr Security, SecurityQos;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock { public nint Status; public nuint Information; }
        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdentity { public ulong Volume, Low, High; }

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern int NtCreateFile(out IntPtr file, uint access, ref ObjectAttributes attributes,
            out IoStatusBlock io, IntPtr size, uint fileAttributes, FileShare share, uint disposition, uint options,
            IntPtr ea, uint eaLength);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr attributes, FileMode disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int klass, out FileIdentity id, uint size);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDisposition(SafeFileHandle file, int klass, ref byte info, uint size);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDispositionEx(SafeFileHandle file, int klass, ref uint info, uint size);
    }
}
