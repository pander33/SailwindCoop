using System;
using System.IO;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        // Called only under the shared WAL writer lock, before the first append. On restart a marker one
        // bit ahead of the checkpoint is legitimate even if the process stopped before the append.
        internal void FenceModWorldOperations(WorldDatabase db)
        {
            if (_lockStream == null || db == null || !db.IsDurableCommandWorld ||
                (db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidOperationException("The selected world cannot start mod world operations.");
            var old = db.RequiredDurableFeatures;
            var target = old | DurableWorldFeatures.ModWorldOperationsV1;
            var onDisk = DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(_worldDir));
            if (!DurableWorldLayout.MarkerCovers(onDisk, old)) throw new InvalidDataException("Durable world marker changed.");
            byte[] bytes = DurableWorldLayout.Encode(target);
            if (onDisk != target)
            {
                string path = Path.Combine(_worldDir, DurableCommandArchiveMarker);
                AtomicSaveFile.WriteStaged(path, s => s.Write(bytes, 0, bytes.Length),
                    p => AtomicSaveFile.CommitOnce(p, path, preserveBackup: false, replaceExisting: true));
            }
            // Even a retry following a failed/uncertain directory sync must flush and read back.
            SyncStorageDirectory(_generationsDir);
            if (DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(_worldDir)) != target)
                throw new InvalidDataException("Mod world operation fence was not published.");
            db.Sidecars[DurableWorldLayout.FeatureSidecar] = bytes;
        }
    }
}
