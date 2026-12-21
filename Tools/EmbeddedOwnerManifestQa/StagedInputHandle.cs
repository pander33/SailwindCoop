using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SailwindCoop.Tools.EmbeddedOwnerQa
{
    // Private offline preflight only. Match M2's windows_paths.py rule on the
    // exact handle that will be read, not on a separately opened pathname.
    public static class StagedInputHandle
    {
        private const uint FileTypeDisk = 1;
        private const int FileStandardInfoClass = 1;
        private const int FileAttributeTagInfoClass = 9;
        private const uint DirectoryOrReparse = 0x10 | 0x400;
        private const int MaxNormalizedPath = 32768;

        [StructLayout(LayoutKind.Sequential)]
        private struct StandardInfo
        {
            public long AllocationSize;
            public long EndOfFile;
            public uint NumberOfLinks;
            public byte DeletePending;
            public byte Directory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTagInfo
        {
            public uint Attributes;
            public uint ReparseTag;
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

        public static void RequireSingleNamedFile(SafeFileHandle file, string expectedPath) =>
            RequireNamedFile(file, expectedPath, 1);

        // Only the explicit inert hard-link test needs an expected count of two.
        internal static void RequireNamedFile(SafeFileHandle file, string expectedPath, uint expectedLinks)
        {
            if (file == null || file.IsClosed || file.IsInvalid || GetFileType(file) != FileTypeDisk ||
                !QueryAttributes(file, FileAttributeTagInfoClass, out var tags, (uint)Marshal.SizeOf<AttributeTagInfo>()) ||
                (tags.Attributes & DirectoryOrReparse) != 0 ||
                !QueryStandard(file, FileStandardInfoClass, out var standard, (uint)Marshal.SizeOf<StandardInfo>()) ||
                standard.Directory != 0)
                throw new InvalidDataException("Could not verify an ordinary staged QA input handle.");

            if (standard.DeletePending != 0 || standard.NumberOfLinks != expectedLinks)
                throw new InvalidDataException("Staged QA input handle has multiple, missing or unstable links.");

            RequireExactPath(file, expectedPath);
        }

        public static void RequireNamedDirectory(SafeFileHandle file, string expectedPath)
        {
            if (file == null || file.IsClosed || file.IsInvalid || GetFileType(file) != FileTypeDisk ||
                !QueryAttributes(file, FileAttributeTagInfoClass, out var tags, (uint)Marshal.SizeOf<AttributeTagInfo>()) ||
                (tags.Attributes & DirectoryOrReparse) != 0x10 ||
                !QueryStandard(file, FileStandardInfoClass, out var standard, (uint)Marshal.SizeOf<StandardInfo>()) ||
                standard.Directory == 0 || standard.DeletePending != 0)
                throw new InvalidDataException("Could not verify an ordinary staged QA directory handle.");
            RequireExactPath(file, expectedPath);
        }

        private static void RequireExactPath(SafeFileHandle file, string expectedPath)
        {
            // Default flags request a normalized DOS path, including the \\?\ prefix.
            // Conservatively reject aliases or platforms where it cannot be proved.
            var normalized = new StringBuilder(MaxNormalizedPath);
            uint length = GetFinalPathNameByHandleW(file, normalized, MaxNormalizedPath, 0);
            if (length == 0 || length >= MaxNormalizedPath ||
                !string.Equals(normalized.ToString(), @"\\?\" + Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Opened QA input resolves outside its exact staged path.");
        }
    }
}
