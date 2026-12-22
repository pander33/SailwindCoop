using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SailwindCoop.WorldServer
{
    // Observe the actual open NTFS file rather than trusting its pathname.
    // No bytes, identity material, or file writes are involved.
    internal static class WindowsRegularReadHandle
    {
        private const uint FileTypeDisk = 1;
        private const int StandardInfoClass = 1, FileRenameInfoClass = 3, AttributeTagInfoClass = 9;
        private const uint DirectoryReparseOrDevice = 0x10 | 0x400 | 0x40;
        private const uint GenericRead = 0x80000000u, DeleteAccess = 0x00010000u;
        private const uint FileShareReadOnly = 0x00000001u;
        // A rename into a directory opens that directory for writing. A pin only has to
        // refuse a rename or removal of the directory itself, so it withholds DELETE alone.
        private const uint FileShareReadWrite = 0x00000003u;
        private const uint OpenExisting = 3u;
        private const uint FileFlagOpenReparsePoint = 0x00200000u;
        private const int MaximumPath = 32768;

        [StructLayout(LayoutKind.Sequential)]
        private struct StandardInfo
        {
            public long AllocationSize, EndOfFile;
            public uint NumberOfLinks;
            public byte DeletePending, Directory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTagInfo
        {
            public uint Attributes, ReparseTag;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetFileType(SafeFileHandle file);

        [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "GetFileInformationByHandleEx")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryStandard(SafeFileHandle file, int infoClass,
            out StandardInfo info, uint size);

        [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "GetFileInformationByHandleEx")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryAttributes(SafeFileHandle file, int infoClass,
            out AttributeTagInfo info, uint size);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,
            [Out] StringBuilder path, uint capacity, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
            byte[] fileInformation, uint bufferSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct DirectoryFileId { public ulong Volume, Low, High; }

        [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "GetFileInformationByHandleEx")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFileId(SafeFileHandle file, int klass, out DirectoryFileId id, uint size);

        // The entire chain is acquired root-to-leaf. Directory reparse points,
        // pending deletion and existing incompatible writers are refused, not followed.
        internal static SafeFileHandle PinOrdinaryDirectory(string path, out string storageIdentity) =>
            OpenOrdinaryDirectory(path, 0x81 /* list + attributes */, FileShareReadWrite, out storageIdentity);

        internal static SafeFileHandle OpenDirectoryForSiblingPublication(string path) =>
            OpenOrdinaryDirectory(path, DeleteAccess | 0x80 /* read attributes */, FileShareReadOnly, out _);

        private static SafeFileHandle OpenOrdinaryDirectory(string path, uint access, uint share, out string storageIdentity)
        {
            var handle = CreateFileW(@"\\?\" + path, access, share,
                IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | 0x02000000 /* backup semantics */, IntPtr.Zero);
            try
            {
                if (handle == null || handle.IsInvalid || GetFileType(handle) != FileTypeDisk ||
                    !QueryAttributes(handle, AttributeTagInfoClass, out var tags, (uint)Marshal.SizeOf<AttributeTagInfo>()) ||
                    (tags.Attributes & DirectoryReparseOrDevice) != 0x10 ||
                    !QueryStandard(handle, StandardInfoClass, out var standard, (uint)Marshal.SizeOf<StandardInfo>()) ||
                    standard.Directory == 0 || standard.DeletePending != 0 || !MatchesFinalName(handle, path))
                    throw new IOException("Cannot retain the exact ordinary local directory. Leave both worlds unchanged.");
                storageIdentity = ObjectIdentity(handle);
                return handle;
            }
            catch { handle?.Dispose(); throw; }
        }

        internal static string NamedFileIdentity(SafeFileHandle handle, string path)
        {
            if (!Matches(handle, path)) throw new InvalidDataException("The selected ordinary primary changed.");
            return ObjectIdentity(handle);
        }

        private static string ObjectIdentity(SafeFileHandle handle)
        {
            if (!QueryFileId(handle, 18 /* FileIdInfo */, out var id, (uint)Marshal.SizeOf<DirectoryFileId>()))
                throw new IOException("Cannot identify the selected local filesystem object.");
            return id.Volume.ToString("X16") + id.Low.ToString("X16") + id.High.ToString("X16");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NtUnicodeString { internal ushort Length, MaximumLength; internal IntPtr Buffer; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NtObjectAttributes
        {
            internal uint Length;
            internal IntPtr Root, Name;
            internal uint Attributes;
            internal IntPtr Security, SecurityQos;
        }

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref NtObjectAttributes attributes,
            out IoStatusBlock status, IntPtr size, uint fileAttributes, uint share, uint disposition, uint options,
            IntPtr extendedAttributes, uint extendedLength);

        // FILE_CREATE on a single canonical leaf, relative to a retained directory,
        // returns the handle for the newly created object in the same operation.
        // Never open an existing UUID and never release its no-delete share between
        // publishing the name and the CheckpointWriter taking its ordinary world.lock.
        internal static SafeFileHandle CreatePinnedWorld(SafeFileHandle parent, Guid world)
        {
            if (world == Guid.Empty || parent == null || parent.IsInvalid || parent.IsClosed)
                throw new InvalidDataException("A currently held Owned root and a world UUID are required.");
            string leaf = world.ToString("N");
            IntPtr chars = Marshal.StringToHGlobalUni(leaf), pName = IntPtr.Zero;
            bool retained = false;
            try
            {
                var unicode = new NtUnicodeString { Length = (ushort)(leaf.Length * 2),
                    MaximumLength = (ushort)((leaf.Length + 1) * 2), Buffer = chars };
                pName = Marshal.AllocHGlobal(Marshal.SizeOf<NtUnicodeString>());
                Marshal.StructureToPtr(unicode, pName, false);
                parent.DangerousAddRef(ref retained);
                var attrs = new NtObjectAttributes { Length = (uint)Marshal.SizeOf<NtObjectAttributes>(),
                    Root = parent.DangerousGetHandle(), Name = pName, Attributes = 0x40 /* OBJ_CASE_INSENSITIVE */ };
                int rc = NtCreateFile(out var opened, 0x100081 /* synchronize, attributes, list */, ref attrs,
                    out _, IntPtr.Zero, 0x10, FileShareReadWrite, 2 /* FILE_CREATE */,
                    0x200021 /* open reparse point, synchronous nonalert, directory */, IntPtr.Zero, 0);
                if (rc == 0 && opened != null && !opened.IsInvalid) return opened;
                opened?.Dispose();
                if (unchecked((uint)rc) == 0xC0000035) // STATUS_OBJECT_NAME_COLLISION
                    throw new InvalidDataException("This New selection is no longer an empty Embedded directory.");
                throw new IOException("NTFS could not create and retain the new world directory (NTSTATUS 0x" +
                    unchecked((uint)rc).ToString("X8") + "). No existing directory was opened.");
            }
            finally
            {
                if (retained) parent.DangerousRelease();
                if (pName != IntPtr.Zero) Marshal.FreeHGlobal(pName);
                Marshal.FreeHGlobal(chars);
            }
        }

        internal static bool MatchesHeldDirectory(SafeFileHandle handle, string path) =>
            handle != null && !handle.IsClosed && !handle.IsInvalid && GetFileType(handle) == FileTypeDisk &&
            QueryAttributes(handle, AttributeTagInfoClass, out var tags, (uint)Marshal.SizeOf<AttributeTagInfo>()) &&
            (tags.Attributes & DirectoryReparseOrDevice) == 0x10 && MatchesFinalName(handle, path);

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock { internal IntPtr Status, Information; }

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status,
            byte[] information, uint length, int informationClass);

        // FILE_RENAME_INFORMATION, simple-name form (not a Win32 relative path):
        // RootDirectory=NULL means the open object's current directory, not the
        // process cwd. The zero first byte means no replace. No directory grants
        // are widened; failure is final. Only a fixed-format world UUID is legal.
        internal static void PublishOwnedSibling(SafeFileHandle payload, Guid world)
        {
            if (world == Guid.Empty || payload == null || payload.IsInvalid || payload.IsClosed)
                throw new InvalidDataException("A verified sibling payload and a world UUID are required.");
            byte[] leaf = Encoding.Unicode.GetBytes(world.ToString("N"));
            int lengthOffset = IntPtr.Size * 2, nameOffset = lengthOffset + sizeof(uint);
            byte[] info = new byte[nameOffset + leaf.Length + 2];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)leaf.Length), 0, info, lengthOffset, sizeof(uint));
            Buffer.BlockCopy(leaf, 0, info, nameOffset, leaf.Length);
            int result = NtSetInformationFile(payload, out _, info, (uint)info.Length, 10 /* FileRenameInformation */);
            if (result != 0)
                throw new IOException("NTFS refused the non-overwriting same-directory publication (NTSTATUS 0x" +
                    unchecked((uint)result).ToString("X8") + "). Keep the original world.");
        }

        private static bool MatchesFinalName(SafeFileHandle handle, string path)
        {
            var normalized = new StringBuilder(MaximumPath);
            uint length = GetFinalPathNameByHandleW(handle, normalized, MaximumPath, 0);
            return length > 0 && length < MaximumPath && string.Equals(normalized.ToString(),
                @"\\?\" + Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        }

        // For untrusted on-disk locator text, do not follow a link even to
        // open it. Validate the single ordinary file before reading any bytes.
        internal static SafeFileHandle OpenExactReadOnly(string path)
        {
            var handle = CreateFileW(@"\\?\" + Path.GetFullPath(path), GenericRead, FileShareReadOnly,
                IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            try
            {
                if (!Matches(handle, path))
                    throw new IOException("The named locator is missing, busy or not a single ordinary file. No delivery was confirmed.");
                return handle;
            }
            catch { handle?.Dispose(); throw; }
        }

        internal static SafeFileHandle OpenReadForHandleRename(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || Environment.OSVersion.Platform != PlatformID.Win32NT)
                throw new PlatformNotSupportedException("Handle-based atomic rename requires Windows NTFS.");
            var handle = CreateFileW(@"\\?\" + Path.GetFullPath(path),
                GenericRead | DeleteAccess, FileShareReadOnly, IntPtr.Zero,
                OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle == null || handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle?.Dispose();
                throw new IOException("Could not open exact proof file exclusively for handle rename.",
                    new Win32Exception(err));
            }
            return handle;
        }

        internal static void RenameNoOverwrite(SafeFileHandle handle, string destinationPath)
        {
            if (handle == null || handle.IsClosed || handle.IsInvalid ||
                string.IsNullOrWhiteSpace(destinationPath) ||
                Environment.OSVersion.Platform != PlatformID.Win32NT)
                throw new InvalidDataException("Invalid handle or destination for atomic proof rename.");

            string extendedDest = @"\\?\" + Path.GetFullPath(destinationPath);
            byte[] nameBytes = Encoding.Unicode.GetBytes(extendedDest);
            // FILE_RENAME_INFO layout:
            //   x64: [0]=ReplaceIfExists (0), [1..7]=pad, [8..15]=RootDirectory (0), [16..19]=FileNameLength, [20..]=FileName + NUL
            //   x86: [0]=ReplaceIfExists (0), [1..3]=pad, [4..7]=RootDirectory (0),  [8..11]=FileNameLength,  [12..]=FileName + NUL
            int headerSize = IntPtr.Size == 8 ? 20 : 12;
            int lengthOffset = IntPtr.Size == 8 ? 16 : 8;
            byte[] buffer = new byte[headerSize + nameBytes.Length + 2];
            buffer[0] = 0; // ReplaceIfExists = FALSE (no overwrite)
            byte[] lenBytes = BitConverter.GetBytes((uint)nameBytes.Length);
            Buffer.BlockCopy(lenBytes, 0, buffer, lengthOffset, 4);
            Buffer.BlockCopy(nameBytes, 0, buffer, headerSize, nameBytes.Length);
            if (!SetFileInformationByHandle(handle, FileRenameInfoClass, buffer, (uint)buffer.Length))
            {
                throw new IOException(
                    "The local filesystem did not confirm the no-overwrite World Pack transition. Inspect the existing evidence before retrying.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }

        internal static bool Matches(SafeFileHandle handle, string expectedPath)
        {
            if (handle == null || string.IsNullOrWhiteSpace(expectedPath) ||
                Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
            try
            {
                if (handle == null || handle.IsClosed || handle.IsInvalid || GetFileType(handle) != FileTypeDisk ||
                    !QueryAttributes(handle, AttributeTagInfoClass, out var tags, (uint)Marshal.SizeOf<AttributeTagInfo>()) ||
                    (tags.Attributes & DirectoryReparseOrDevice) != 0 ||
                    !QueryStandard(handle, StandardInfoClass, out var standard, (uint)Marshal.SizeOf<StandardInfo>()) ||
                    standard.Directory != 0 || standard.DeletePending != 0 || standard.NumberOfLinks != 1)
                    return false;
                return MatchesFinalName(handle, expectedPath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                e is NotSupportedException || e is System.Security.SecurityException ||
                e is ObjectDisposedException || e is DllNotFoundException || e is EntryPointNotFoundException)
            { return false; }
        }
    }
}
