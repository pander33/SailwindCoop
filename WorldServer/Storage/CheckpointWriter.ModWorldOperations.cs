using System;
using System.IO;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        internal void FenceModWorldOperations(WorldDatabase db) =>
            FenceOptionalFeature(db, DurableWorldFeatures.ModWorldOperationsV1);

        internal void FenceDiceMatches(WorldDatabase db) =>
            FenceOptionalFeature(db, DurableWorldFeatures.DiceMatchesV1);

        // Called only under the shared WAL writer lock, before the first append. On restart a marker
        // ahead of the checkpoint is legitimate even if the process stopped before the append.
        // This is the point of no return for older binaries: after it they refuse the world.
        internal void FenceOptionalFeature(WorldDatabase db, DurableWorldFeatures feature)
        {
            lock (_filesGate) FenceOptionalFeatureLocked(db, feature);
        }

        private void FenceOptionalFeatureLocked(WorldDatabase db, DurableWorldFeatures feature)
        {
            if (feature == DurableWorldFeatures.None || (feature & ~DurableWorldLayout.Promotable) != 0)
                throw new ArgumentOutOfRangeException(nameof(feature));
            if (_lockStream == null || db == null || !db.IsDurableCommandWorld ||
                (db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0 && feature != DurableWorldFeatures.VirtualCrewPayrollV1)
                throw new InvalidOperationException("The selected world cannot start " + feature + ".");
            var old = db.RequiredDurableFeatures;
            var onDisk = DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(_worldDir));
            if (!DurableWorldLayout.MarkerCovers(onDisk, old)) throw new InvalidDataException("Durable world marker changed.");
            // Another promotion may have stopped after its marker. Never publish a marker without it.
            var target = onDisk | feature;
            if (onDisk != target)
            {
                byte[] bytes = DurableWorldLayout.Encode(target);
                string path = Path.Combine(_worldDir, DurableCommandArchiveMarker);
                AtomicSaveFile.WriteStaged(path, s => s.Write(bytes, 0, bytes.Length),
                    p => AtomicSaveFile.CommitOnce(p, path, preserveBackup: false, replaceExisting: true));
            }
            // Even a retry following a failed/uncertain directory sync must flush and read back.
            SyncStorageDirectory(_generationsDir);
            if (DurableWorldLayout.Decode(ReadVerifiedDurableCommandMarker(_worldDir)) != target)
                throw new InvalidDataException("The storage fence for " + feature + " was not published.");
            db.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(old | feature);
        }
    }
}
