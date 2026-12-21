using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        // Acquire the very same writer lease as a headless server, but neither
        // create missing files nor advertise the lock holder before verifying origin.
        internal static CheckpointWriter OpenForOwnedEmbeddedContinue(string worldDir)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(worldDir, allowMissing: false);
            RequireUnstagedForHosting(worldDir);
            var writer = new CheckpointWriter(worldDir, createDirectories: false);
            try
            {
                string path = Path.Combine(worldDir, "world.lock");
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("The existing Embedded world lock must be a regular file.");
                writer._lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                RequireUnstagedForHosting(worldDir);
                RequireNoPendingReplacement(worldDir);
                return writer;
            }
            catch { writer.Dispose(); throw; }
        }

        internal void ReadStoppedEmbeddedCurrent(out WorldDatabase db, out GenerationManifest manifest, bool verifyTemplate)
        {
            string path = RequireStoppedWorldLease();
            ReadVerifiedEmbeddedCurrent(path, out db, out _, out manifest);
            if (verifyTemplate) ReadCheckpointTemplate(path, manifest, out _);
        }

        private static void ReadVerifiedEmbeddedCurrent(string worldDir, out WorldDatabase db,
            out List<OperationReceiptRecord> receipts, out GenerationManifest manifest)
        {
            var activation = StoppedWorldPackProof.ReadCompletedActivationIfPresent(worldDir);
            if (!(activation == null
                ? TryLoadCurrentValidReadOnly(worldDir, out db, out receipts, out manifest)
                : TryLoadActivatedCurrentReadOnly(worldDir, out db, out receipts, out manifest)))
                throw new InvalidDataException("The selected Embedded world has no verified current checkpoint. Restore it explicitly before hosting.");
            DedicatedWorldProfile.RequirePlayableCheckpoint(db, manifest);
            activation?.VerifySelectedCheckpoint(db, manifest);
            if (db.WorldEpoch == 0 || db.ServerTick != manifest.ServerTick || db.LastOperationId != manifest.LastOperationId ||
                manifest.Generation >= long.MaxValue - 1)
                throw new InvalidDataException("The current Embedded checkpoint's generation or applied cut is invalid.");
        }

        internal void LoadOwnedEmbeddedCurrent(out WorldDatabase db, out List<OperationReceiptRecord> receipts,
            out GenerationManifest manifest)
        {
            if (_disposed || _lockStream?.CanWrite != true)
                throw new InvalidOperationException("An existing Embedded world needs its writer lock.");
            ReadVerifiedEmbeddedCurrent(_worldDir, out db, out receipts, out manifest);
            LoadCheckpointTemplate(manifest);
            _nextGeneration = manifest.Generation + 1;
        }

        internal void MarkVerifiedEmbeddedWriter()
        {
            if (_disposed || _lockStream?.CanWrite != true)
                throw new InvalidOperationException("An existing Embedded world needs its verified writer lock.");
            WriteWorldLockMarker();
        }
    }
}
