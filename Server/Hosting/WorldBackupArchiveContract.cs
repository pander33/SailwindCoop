using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    // A transferable backup is a bounded single-checkpoint ZIP. An ordinary local
    // checkpoint may be larger; never advertise it as a restorable backup or rotate
    // recovery points if its archive would fail these same restore bounds.
    internal static class WorldBackupArchiveContract
    {
        private const int MaxMarkerBytes = 1024;

        internal static void RequireEntryCount(int count)
        {
            if (count < 7 || count > 11 + AtomicCatalogCheckpoint.MaxReferences)
                throw new InvalidDataException("This is not a single-checkpoint server backup.");
        }

        internal static void RequireEntrySize(string name, long length)
        {
            long limit = name == "current.manifest" ? CheckpointWriter.MaxOfflineManifestBytes :
                name == CheckpointWriter.DurableCommandArchiveMarker ? MaxMarkerBytes : CheckpointWriter.MaxOfflineComponentBytes;
            if (length <= 0 || length > limit)
                throw new InvalidDataException("Backup entry " + name + " has " + length +
                    " bytes; restore supports 1 to " + limit + " bytes.");
        }

        internal static Dictionary<string, ZipArchiveEntry> ReadEntryTable(ZipArchive zip)
        {
            RequireEntryCount(zip.Entries.Count);
            var rows = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var e in zip.Entries)
            {
                RequireEntrySize(e.FullName, e.Length);
                int unixType = (e.ExternalAttributes >> 16) & 0xF000;
                if (unixType == 0xA000 || !rows.TryAdd(e.FullName, e))
                    throw new InvalidDataException("Invalid or duplicate backup entry.");
            }
            return rows;
        }
    }
}
