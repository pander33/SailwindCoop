using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // Private stopped-world transaction. There is deliberately no runtime or
    // operator CLI caller. The ordinary startup gate never activates anything.
    internal sealed class StoppedWorldPackActivation : IDisposable
    {
        internal sealed class Intent
        {
            internal readonly string Source, Destination, Fingerprint;
            internal readonly Guid DeliveryId, WorldId, Owner, PendingRecipient;
            internal readonly ulong Epoch, LastOperation;
            internal readonly long Generation;

            internal Intent(string source, string destination, StoppedWorldPackProof proof)
            {
                Source = source; Destination = destination; Fingerprint = proof.Fingerprint;
                DeliveryId = proof.DeliveryId; WorldId = proof.WorldId; Owner = proof.Owner;
                PendingRecipient = proof.Recipient; Epoch = proof.Epoch;
                LastOperation = proof.Operation; Generation = proof.Generation;
            }
        }

        private readonly object _gate = new object();
        private readonly StoppedWorldPackProof _receipt;
        private readonly StoppedWorldCopyCut _cut;
        private CheckpointWriter _source, _destination;
        private bool _operationActive;
        internal Intent Preview { get; }
#if HEADLESS_SERVER
        internal Action AfterFenceRetentionForTest { get; set; }
        internal Action BeforeFinalRenameForTest { get; set; }
        internal Action AfterFinalRenameForTest { get; set; }
#endif

        private StoppedWorldPackActivation(CheckpointWriter source, CheckpointWriter destination,
            StoppedWorldPackProof receipt, StoppedWorldCopyCut cut)
        {
            _source = source; _destination = destination; _receipt = receipt; _cut = cut;
            Preview = new Intent(source.RequireStoppedWorldLease(), destination.RequireStoppedWorldLease(), receipt);
        }

        internal static StoppedWorldPackActivation Prepare(string sourceDirectory, string deliveredDestination,
            Guid selectedDelivery, string selectedCurrentFingerprint, string selectedLocalIdentityPath)
        {
            string from = StoppedWorldPackPreparation.ResolveNamedDirectory(sourceDirectory);
            string to = StoppedWorldPackPreparation.ResolveNamedDirectory(deliveredDestination);
            if (!StoppedWorldPackProof.SupportsActivationVolume(from) || !StoppedWorldPackProof.SupportsActivationVolume(to))
                throw new PlatformNotSupportedException("World Pack activation requires tested local Windows NTFS storage.");

            CheckpointWriter source = null, destination = null;
            try
            {
                source = CheckpointWriter.OpenExistingStoppedWorld(from);
                destination = CheckpointWriter.OpenExistingStoppedWorld(to);
                StoppedWorldPackProof retired;
                try { retired = StoppedWorldPackProof.Read(source, retired: true); }
                catch (FileNotFoundException ex)
                {
                    throw new InvalidDataException("The original world has no durable World Pack retirement proof.", ex);
                }
                retired.MatchPaths(from, to, selectedDelivery, selectedCurrentFingerprint);
                var cut = StoppedWorldCopyCut.Capture(source, selectedCurrentFingerprint, selectedLocalIdentityPath);
                var prepared = new StoppedWorldPackActivation(source, destination, retired, cut);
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

        internal void Activate(Intent exactPreview)
        {
            lock (_gate)
            {
                RequireIdle();
                if (_source == null || _destination == null)
                    throw new InvalidOperationException("The stopped World Pack activation preparation ended.");
                // A reentrant test callback cannot dispatch a second action
                // or close either of the original leases.
                _operationActive = true;
                try
                {
                    if (!ReferenceEquals(exactPreview, Preview))
                        throw new InvalidDataException("Confirm this exact World Pack activation preview.");

                    // Durable states, all under the same two independent leases:
                    // staged + delivered -> retained + delivered -> retained + activated.
                    // The retired source is never edited. The delivery fence always
                    // denies a host until the last single non-replacing rename.
                    if (Recheck())
                    {
                        StoppedWorldPackProof.RetainActivationFence(_destination);
#if HEADLESS_SERVER
                        AfterFenceRetentionForTest?.Invoke();
#endif
                    }
#if HEADLESS_SERVER
                    BeforeFinalRenameForTest?.Invoke();
#endif
                    // Restart after a first-rename failure only reaches this
                    // boundary with a fresh preview and the same exact proof.
                    if (Recheck())
                        throw new InvalidDataException("The retained World Pack activation fence changed. The destination remains offline.");
                    StoppedWorldPackProof.CommitActivation(_destination);

                    // No rollback, re-open or ordinary save here. A fresh host
                    // can open only after the destination lease is released.
                    _receipt.VerifyActivated(_destination);
#if HEADLESS_SERVER
                    AfterFinalRenameForTest?.Invoke();
#endif
                }
                finally
                {
                    try { Release(); }
                    finally { _operationActive = false; }
                }
            }
        }

        private bool Recheck()
        {
            string source = _source.RequireStoppedWorldLease();
            _destination.RequireStoppedWorldLease();
            bool needsFirst = RecheckMarkers();
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(source);
            var verified = _cut.VerifyStage(_destination);
            string image = StoppedWorldPackCopy.ReadDeliveredImagePin(_destination, _receipt.Generation, _source,
                activationPending: !needsFirst);
            _receipt.MatchCut(_cut, verified, image);
            verified.RecheckOwnerAndPrimaries();
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(source);
            if (RecheckMarkers() != needsFirst)
                throw new InvalidDataException("The exact World Pack activation markers changed.");
            StoppedWorldPackCopy.RequireKnownDeliveryFence(_destination, activationPending: !needsFirst);
            return needsFirst;
        }

        private bool RecheckMarkers()
        {
            bool needsFirst = StoppedWorldPackProof.ActivationNeedsFirstRename(_destination);
            if (!_receipt.SameDelivery(StoppedWorldPackProof.Read(_source, retired: true)) ||
                !_receipt.SameDelivery(StoppedWorldPackProof.Read(_destination, retired: false)))
                throw new InvalidDataException("The durable retirement and delivery receipts do not match this World Pack.");
            return needsFirst;
        }

        private void RequireIdle()
        {
            if (_operationActive) throw new InvalidOperationException("The stopped World Pack activation already has an active operation.");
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
