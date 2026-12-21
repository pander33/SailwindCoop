using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // One app-owned spool on the tested Windows local-disk route. A path or
    // another process's on-disk marker does not grant this in-memory lease.
    internal sealed class StoppedWorldPackDeliveryArea : IDisposable
    {
        private readonly object _gate = new object();
        private FileStream _lease;
        private bool _operationActive;
        internal string DirectoryPath { get; }

        private StoppedWorldPackDeliveryArea(string directory, FileStream lease)
        {
            DirectoryPath = directory;
            _lease = lease;
        }

        internal static bool SupportsLocalVolume(string directory)
        {
            if (Path.DirectorySeparatorChar != (char)92) return false;
            string root = Path.GetPathRoot(Path.GetFullPath(directory));
            return root != null && root.Length == 3 && root[1] == ':' &&
                new DriveInfo(root).DriveType == DriveType.Fixed;
        }

        internal static StoppedWorldPackDeliveryArea CreateUnder(string localScratchRoot)
        {
            string root = Path.GetFullPath(localScratchRoot);
            if (!SupportsLocalVolume(root))
                throw new PlatformNotSupportedException("Fenced World Pack delivery is only verified on a local fixed Windows volume.");
            StoppedWorldPackPreparation.RequireIndependentStorageParent(root);
            string directory = ReserveNewChild(root, ".world-pack-delivery-area-");
            // On the supported Windows route this open child prevents a
            // rename of the spool itself. Move only a separate sibling payload.
            var lease = OpenNewReservation(Path.Combine(directory, ".delivery-area.lease"));
            return new StoppedWorldPackDeliveryArea(directory, lease);
        }

        internal string CreateEmptyStage()
        {
            lock (_gate)
            {
                RequireIdle();
                RequireActive();
                return ReserveNewChild(DirectoryPath, CheckpointWriter.WorldPackStagePrefix);
            }
        }

        internal void WithExactDestination(string stage, string destination, Action<string> operation)
        {
            lock (_gate)
            {
                RequireIdle();
                RequireActive();
                if (Path.GetDirectoryName(stage) != DirectoryPath || Path.GetDirectoryName(destination) != DirectoryPath)
                    throw new InvalidDataException("The selected stage and destination must be exact siblings in this owned delivery area.");
                if (Exists(destination))
                    throw new IOException("The proposed World Pack destination already exists. Nothing was replaced.");
                var elected = ReserveExactSibling(DirectoryPath, destination);

                _operationActive = true;
                try
                {
                    using (elected)
                    {
                        if (Exists(destination))
                            throw new IOException("The proposed World Pack destination already exists. Nothing was replaced.");
                        operation(ReserveNewChild(DirectoryPath, CheckpointWriter.WorldPackStagePrefix));
                    }
                }
                finally { _operationActive = false; }
            }
        }

        // Also used by the private Solo handoff into its independently
        // approved owner worlds root. A reservation is never a world lock.
        internal static FileStream ReserveExactSibling(string verifiedParent, string destination)
        {
            if (!string.Equals(Path.GetDirectoryName(destination), verifiedParent, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("Reserve only the exact sibling World Pack destination.");
            string leaf = Path.GetFileName(destination).ToUpperInvariant();
            string key = CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(leaf));
            string reservation = Path.Combine(verifiedParent, ".delivery-target-" + key + ".lease");
            try { return OpenNewReservation(reservation); }
            catch (IOException ex) when (Exists(reservation))
            {
                throw new IOException("This exact World Pack destination is already reserved.", ex);
            }
        }

        private void RequireIdle()
        {
            if (_operationActive) throw new InvalidOperationException("The owned World Pack delivery area already has an active operation.");
        }

        private void RequireActive()
        {
            if (_lease == null) throw new InvalidOperationException("The owned World Pack delivery area is no longer active.");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(DirectoryPath, allowMissing: false);
        }

        private static string ReserveNewChild(string parent, string prefix)
        {
            string child = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
            if (Exists(child)) throw new IOException("Cannot create exclusive World Pack scratch in the owned delivery area.");
            Directory.CreateDirectory(child);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(child, allowMissing: false);
            return child;
        }

        private static FileStream OpenNewReservation(string path) =>
            new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);

        private static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                RequireIdle();
                var lease = _lease;
                _lease = null;
                lease?.Dispose();
            }
        }
    }
}
