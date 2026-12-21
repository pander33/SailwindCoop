using System;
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
        private const int StandardInfoClass = 1, AttributeTagInfoClass = 9;
        private const uint DirectoryReparseOrDevice = 0x10 | 0x400 | 0x40;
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
                var normalized = new StringBuilder(MaximumPath);
                uint length = GetFinalPathNameByHandleW(handle, normalized, MaximumPath, 0);
                return length > 0 && length < MaximumPath && string.Equals(normalized.ToString(),
                    @"\\?\" + Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                e is NotSupportedException || e is System.Security.SecurityException ||
                e is ObjectDisposedException || e is DllNotFoundException || e is EntryPointNotFoundException)
            { return false; }
        }
    }
}
