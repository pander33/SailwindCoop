using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // One app-owned spool on the tested Windows local-disk route. A path or
    // another process's on-disk marker does not grant this in-memory lease.
    internal sealed class StoppedWorldPackDeliveryArea : IDisposable
    {
        internal const string SpoolPrefix = ".world-pack-delivery-area-";
        private readonly object _gate = new object();
        private FileStream _lease;
        private bool _operationActive;
        private readonly StoppedWorldPackOutputParent _ownedParent;
        private readonly string _ownedDestination;
        internal string DirectoryPath { get; }

        private StoppedWorldPackDeliveryArea(string directory, FileStream lease,
            StoppedWorldPackOutputParent ownedParent = null, string ownedDestination = null)
        {
            DirectoryPath = directory;
            _lease = lease; _ownedParent = ownedParent; _ownedDestination = ownedDestination;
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
            string directory = ReserveNewChild(root, SpoolPrefix);
            // On the supported Windows route this open child prevents a
            // rename of the spool itself. Move only a separate sibling payload.
            var lease = OpenReservation(Path.Combine(directory, ".delivery-area.lease"));
            return new StoppedWorldPackDeliveryArea(directory, lease);
        }

        // Unlike a private Dedicated spool, the actual Owned browser reads its
        // existing configured root. Keep the separately acquired directory chain
        // held; this create-only lease can publish only the selected world UUID.
        internal static StoppedWorldPackDeliveryArea ForOwnedWorld(StoppedWorldPackOutputParent parent,
            string selectedKey, Guid world)
        {
            if (parent == null || !parent.IsHeld || world == Guid.Empty)
                throw new InvalidDataException("A currently held existing Owned world root and a world UUID are required.");
            string root = parent.DirectoryPath;
            EmbeddedLocalProfilePaths.RequireSelectedWorldRoot(root, selectedKey);
            string destination = Path.Combine(root, world.ToString("N"));
            EmbeddedOwnedWorld.RequireRoomForDelivery(root);
            if (Exists(destination)) throw new IOException("That world UUID is already present. No existing world was moved or replaced.");
            var lease = OpenReservation(Path.Combine(root, ".world-pack-operator-area-" + world.ToString("N") + ".lease"));
            return new StoppedWorldPackDeliveryArea(root, lease, parent, destination);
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

        internal void WithExactDestination(string stage, string destination, Action<string, OwnedWorldPublication> operation)
        {
            lock (_gate)
            {
                RequireIdle();
                RequireActive();
                if (Path.GetDirectoryName(stage) != DirectoryPath || Path.GetDirectoryName(destination) != DirectoryPath ||
                    (_ownedDestination != null && !string.Equals(destination, _ownedDestination, StringComparison.Ordinal)))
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
                        using var slot = _ownedDestination == null ? null : OwnedWorldPublication.Reserve(
                            DirectoryPath, Guid.ParseExact(Path.GetFileName(destination), "N"));
                        operation(ReserveNewChild(DirectoryPath, CheckpointWriter.WorldPackStagePrefix), slot);
                    }
                }
                finally { _operationActive = false; }
            }
        }

        // Only the canonical Embedded UUID needs a same-parent native rename.
        // Lock the exact payload before its final inventory read; any later
        // name is only the new single leaf, never an address to re-resolve.
        internal Microsoft.Win32.SafeHandles.SafeFileHandle OpenOwnedPayload(string payload, string destination)
        {
            if (_ownedDestination == null) return null;
            RequireActive();
            string leaf = Path.GetFileName(payload);
            if (!_operationActive || _ownedDestination != destination ||
                Path.GetDirectoryName(payload) != DirectoryPath ||
                !leaf.StartsWith(CheckpointWriter.WorldPackStagePrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(leaf.Substring(CheckpointWriter.WorldPackStagePrefix.Length), "N", out var id) || id == Guid.Empty)
                throw new InvalidDataException("Only a verified payload and the elected Owned sibling can be published.");
            return WindowsRegularReadHandle.OpenDirectoryForSiblingPublication(payload);
        }

        // All three producers take this short root lease only to elect a capacity
        // claim or to publish its UUID, never for a mirror, checkpoint or world lifetime.
        internal static FileStream LockOwnedCapacity(string root, bool finishingClaim = false)
        {
            string reservation = Path.Combine(root, ".owned-delivery-capacity.lease");
            int patience = finishingClaim ? 500 : 50;
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try { return OpenReservation(reservation); }
                catch (Exception ex) when (IsReservationContention(ex))
                {
                    if (wait.ElapsedMilliseconds >= patience)
                        throw ReservationFailure(ex, reservation, "Another delivery has reserved this owner profile. Retry when it finishes.");
                    // An already prepared mirror can outlast an unrelated short
                    // election. No world.lock is acquired while this root is held.
                    System.Threading.Thread.Sleep(5);
                }
            }
        }

        // A delete-on-close lease that its previous holder is just releasing answers
        // "access denied", not a sharing violation.
        internal static bool IsReservationContention(Exception error)
        {
            if (error is UnauthorizedAccessException) return true;
            int code = error is IOException ? error.HResult & 0xFFFF : 0;
            return code == 32 || code == 80 || code == 183;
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
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try { return OpenReservation(reservation); }
                catch (Exception ex) when (IsReservationContention(ex))
                {
                    // Only a lease that is just being released is worth a short wait.
                    if (!(ex is UnauthorizedAccessException) || wait.ElapsedMilliseconds >= 250)
                        throw ReservationFailure(ex, reservation, "This exact World Pack destination is already reserved.");
                    System.Threading.Thread.Sleep(5);
                }
            }
        }

        private void RequireIdle()
        {
            if (_operationActive) throw new InvalidOperationException("The owned World Pack delivery area already has an active operation.");
        }

        private void RequireActive()
        {
            if (_lease == null || (_ownedParent != null && !_ownedParent.IsHeld)) throw new InvalidOperationException("The owned World Pack delivery area is no longer active.");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(DirectoryPath, allowMissing: false);
        }

        private static string ReserveNewChild(string parent, string prefix)
        {
            string child = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
            StoppedWorldPackProof.CreateExclusiveOfflineDirectory(child);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(child, allowMissing: false);
            return child;
        }

        // Access denied that outlasts the retry is a permission problem, not another delivery.
        private static IOException ReservationFailure(Exception error, string path, string busy) =>
            new IOException(error is UnauthorizedAccessException
                ? "The world folder lock " + path + " could not be created or opened. " + error.Message : busy, error);

        // The exclusive handle is the lease, not the name: a power loss or a restored
        // profile can leave the empty file behind, and nobody holds that one.
        internal static FileStream OpenReservation(string path)
        {
            var left = new FileInfo(path);
            if (left.Exists && (left.Length != 0 || (left.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new InvalidDataException("An unrelated file uses the name of a delivery reservation: " + path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        }

        internal static bool IsReservationHeld(string path)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (Exception ex) when (IsReservationContention(ex)) { return true; }
        }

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
