using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One explicit, one-way decision. A delivery is not an authorization to
    // retire its original, and retirement does not authorize either host.
    internal sealed class StoppedWorldPackRetirement : IDisposable
    {
        internal sealed class Intent
        {
            internal readonly string Source, Destination, Fingerprint;
            internal readonly Guid DeliveryId, WorldId, Owner, PendingRecipient;
            internal readonly ulong Epoch, LastOperation;
            internal readonly long Generation;

            internal Intent(string source, string destination, StoppedWorldPackProof receipt)
            {
                Source = source; Destination = destination; Fingerprint = receipt.Fingerprint;
                DeliveryId = receipt.DeliveryId; WorldId = receipt.WorldId; Owner = receipt.Owner; PendingRecipient = receipt.Recipient;
                Epoch = receipt.Epoch; LastOperation = receipt.Operation; Generation = receipt.Generation;
            }
        }

        private readonly object _gate = new object();
        private readonly StoppedWorldPackProof _receipt;
        private readonly StoppedWorldCopyCut _selected;
        private CheckpointWriter _source, _destination;
        private bool _operationActive;
        internal Intent Preview { get; }
        internal bool MatchesSelectedDelivery(StoppedWorldPackProof hint) => hint != null && _receipt.SameDelivery(hint);
#if HEADLESS_SERVER
        internal Action BeforeFencePublicationForTest { get; set; }
        internal Action AfterFencePublicationForTest { get; set; }
#endif

        private StoppedWorldPackRetirement(CheckpointWriter source, CheckpointWriter destination,
            StoppedWorldPackProof receipt, StoppedWorldCopyCut selected)
        {
            _source = source; _destination = destination; _receipt = receipt; _selected = selected;
            Preview = new Intent(source.RequireStoppedWorldLease(), destination.RequireStoppedWorldLease(), receipt);
        }

        internal static StoppedWorldPackRetirement Prepare(string sourceDirectory, string deliveredDestination,
            Guid selectedDelivery, string selectedCurrentFingerprint, string selectedLocalIdentityPath) =>
            PrepareCore(sourceDirectory, deliveredDestination, selectedDelivery, selectedCurrentFingerprint, selectedLocalIdentityPath);

        // A lost response is not authority to repeat a delivery or retire a source. Discover
        // the ID from the exact published image under both stopped leases, then release them.
        // The separate retirement operation still requires fresh consent to the returned ID.
        internal static Guid ReadDeliveredId(string sourceDirectory, string deliveredDestination,
            string selectedCurrentFingerprint, string selectedLocalIdentityPath)
        {
            using var checkedDelivery = PrepareCore(sourceDirectory, deliveredDestination, null,
                selectedCurrentFingerprint, selectedLocalIdentityPath);
            return checkedDelivery.Preview.DeliveryId;
        }

        private static StoppedWorldPackRetirement PrepareCore(string sourceDirectory, string deliveredDestination,
            Guid? selectedDelivery, string selectedCurrentFingerprint, string selectedLocalIdentityPath)
        {
            string from = StoppedWorldPackPreparation.ResolveNamedDirectory(sourceDirectory);
            string to = StoppedWorldPackPreparation.ResolveNamedDirectory(deliveredDestination);
            if (!StoppedWorldPackDeliveryArea.SupportsLocalVolume(from) || !StoppedWorldPackDeliveryArea.SupportsLocalVolume(to))
                throw new PlatformNotSupportedException("World Pack retirement requires tested local fixed Windows volumes.");

            // This is a new intent, never a continuation of an already
            // completed source retirement or an election of a staged source.
            CheckpointWriter source = null, destination = null;
            try
            {
                source = CheckpointWriter.OpenExistingStoppedWorld(from);
                destination = CheckpointWriter.OpenExistingStoppedWorld(to);
                StoppedWorldPackProof receipt;
                try { receipt = StoppedWorldPackProof.Read(destination, retired: false); }
                catch (FileNotFoundException ex)
                {
                    throw new InvalidDataException("The selected destination has no verified World Pack delivery receipt.", ex);
                }
                receipt.MatchPaths(from, to, selectedDelivery ?? receipt.DeliveryId, selectedCurrentFingerprint);
                var cut = StoppedWorldCopyCut.CaptureForFullTransfer(source, selectedCurrentFingerprint, selectedLocalIdentityPath);
                var prepared = new StoppedWorldPackRetirement(source, destination, receipt, cut);
                prepared.Recheck();
                return prepared;
            }
            catch
            {
                try { destination?.Dispose(); }
                finally { source?.Dispose(); }
                throw;
            }
        }

        internal void Retire(Intent exactPreview)
        {
            lock (_gate)
            {
                RequireIdle();
                if (_source == null || _destination == null)
                    throw new InvalidOperationException("The World Pack retirement preparation ended.");
                // A reentrant test hook or mismatching preview cannot begin
                // another finally that releases the independent locks.
                _operationActive = true;
                try
                {
                    if (!ReferenceEquals(exactPreview, Preview))
                        throw new InvalidDataException("Confirm this exact World Pack retirement preview.");
                    using var origin = _selected.HoldSourceOriginForOperation();
                    Recheck();
                    _receipt.RetireSource(_source, () =>
                    {
#if HEADLESS_SERVER
                        BeforeFencePublicationForTest?.Invoke();
#endif
                        Recheck();
                    });
#if HEADLESS_SERVER
                    AfterFencePublicationForTest?.Invoke();
#endif
                    // No rollback here. If anything fails after the durable
                    // new name, future hosts still detect the retired source.
                }
                finally
                {
                    try { Release(); }
                    finally { _operationActive = false; }
                }
            }
        }

        private void Recheck()
        {
            string source = _source.RequireStoppedWorldLease();
            _selected.RequireUnretiredSource();
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(source);
            var verified = _selected.VerifyStage(_destination);
            string image = StoppedWorldPackCopy.ReadDeliveredImagePin(_destination, _receipt.Generation, _source);
            _receipt.MatchCut(_selected, verified, image);
            verified.RecheckOwnerAndPrimaries();
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(source);
            if (!_receipt.SameDelivery(StoppedWorldPackProof.Read(_destination, retired: false)))
                throw new InvalidDataException("The exact World Pack delivery receipt changed.");
            StoppedWorldPackCopy.RequireKnownDeliveryFence(_destination);
        }

        private void RequireIdle()
        {
            if (_operationActive) throw new InvalidOperationException("World Pack retirement already has an active operation.");
        }

        private void Release()
        {
            var destination = _destination;
            var source = _source;
            _destination = null;
            _source = null;
            try { destination?.Dispose(); }
            finally { source?.Dispose(); }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                RequireIdle();
                Release();
            }
        }
    }
}
