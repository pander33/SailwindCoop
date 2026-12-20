using System;
using System.Globalization;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // Artifact stage/inspection only. Caller owns the stopped world's exclusive lock.
    // Has no checkpoint, active revision, operator-config, restore or pruning API.
    internal static class AtomicCatalogPackStore
    {
        private static string ContentDirectory(string worldDirectory)
        {
            if (string.IsNullOrWhiteSpace(worldDirectory)) throw new ArgumentException("World directory is required.", nameof(worldDirectory));
            string root = Path.GetFullPath(worldDirectory);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Selected world does not exist.");
            RefuseLink(root);
            string dir = Path.Combine(root, "content");
            if (Directory.Exists(dir)) RefuseLink(dir);
            return dir;
        }
        private static void RefuseLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Atomic pack storage must not be a link: " + path);
        }
        private static string FileName(string dir, int revision)
        {
            if (revision <= 0) throw new InvalidDataException("Invalid atomic pack revision.");
            return Path.Combine(dir, revision.ToString(CultureInfo.InvariantCulture) + ".pack");
        }
        private static byte[] ReadExactBounded(string path)
        {
            RefuseLink(path);
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (f.Length <= 0 || f.Length > AtomicCatalogManifestV1.MaxEncodedBytes) throw new InvalidDataException("Invalid atomic pack file length.");
                var bytes = new byte[(int)f.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int n = f.Read(bytes, offset, bytes.Length - offset);
                    if (n == 0) throw new InvalidDataException("Truncated atomic pack file.");
                    offset += n;
                }
                if (f.ReadByte() != -1) throw new InvalidDataException("Atomic pack changed during read.");
                return bytes;
            }
        }

        internal static AtomicCatalogManifestV1 ReadSelected(string worldDirectory, int revision, string pin)
        {
            return AtomicCatalogManifestV1.ReadPinnedForInspection(ReadExactBounded(FileName(ContentDirectory(worldDirectory), revision)), revision, pin);
        }

        internal static string Stage(string worldDirectory, AtomicCatalogManifestV1 catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            string dir = ContentDirectory(worldDirectory);
            Directory.CreateDirectory(dir); RefuseLink(dir);
            string path = FileName(dir, catalog.Revision);
            if (File.Exists(path))
            {
                ReadSelected(worldDirectory, catalog.Revision, catalog.Pin);
                return path; // idempotent only for exactly the same bytes
            }
            string tmp = Path.Combine(dir, ".stage-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool ownTemp = false;
            try
            {
                using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownTemp = true;
                    byte[] data = catalog.CopyEncoded(); f.Write(data, 0, data.Length); f.Flush(true);
                }
                AtomicCatalogManifestV1.ReadPinnedForInspection(ReadExactBounded(tmp), catalog.Revision, catalog.Pin);
                File.Move(tmp, path); // never replace an existing revision
                ownTemp = false;
                ReadSelected(worldDirectory, catalog.Revision, catalog.Pin);
                return path;
            }
            finally
            {
                if (ownTemp) File.Delete(tmp);
            }
        }
    }
}
