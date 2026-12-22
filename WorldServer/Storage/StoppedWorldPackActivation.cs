using System;
using System.IO;
using Phase = SailwindCoop.WorldServer.StoppedWorldPackProof.ActivationPhase;

namespace SailwindCoop.WorldServer
{
    // A verified, separately confirmed offline action. Ordinary startup never activates anything.
    internal sealed class StoppedWorldPackActivation : IDisposable
    {
        internal enum Outcome { Committed = 1, AlreadyCommitted = 2 }

        internal sealed class Intent
        {
            internal readonly string Source, Destination, Fingerprint;
            internal readonly Guid DeliveryId, WorldId, Owner, PendingRecipient;
            internal readonly ulong Epoch, LastOperation;
            internal readonly long Generation;
            internal bool ConfirmsExistingActivation { get; }

            internal Intent(string source, string destination, StoppedWorldPackProof proof, Phase phase)
            {
                Source = source; Destination = destination; Fingerprint = proof.Fingerprint;
                DeliveryId = proof.DeliveryId; WorldId = proof.WorldId; Owner = proof.Owner;
                PendingRecipient = proof.Recipient; Epoch = proof.Epoch;
                LastOperation = proof.Operation; Generation = proof.Generation;
                ConfirmsExistingActivation = phase == Phase.Activated;
            }
        }

        private readonly object _gate = new object();
        private readonly StoppedWorldPackProof _receipt;
        private readonly StoppedWorldCopyCut _cut;
        private readonly Phase _selectedPhase;
        private CheckpointWriter _source, _destination;
        private bool _operationActive;
        internal Intent Preview { get; }
        internal bool MatchesSelectedDelivery(StoppedWorldPackProof hint) => hint != null && _receipt.SameDelivery(hint);
#if HEADLESS_SERVER
        internal Action AfterFenceRetentionForTest { get; set; }
        internal Action BeforeFinalRenameForTest { get; set; }
        internal Action AfterFinalRenameForTest { get; set; }
#endif

        private StoppedWorldPackActivation(CheckpointWriter source, CheckpointWriter destination,
            StoppedWorldPackProof receipt, StoppedWorldCopyCut cut, Phase phase)
        {
            _source = source; _destination = destination; _receipt = receipt; _cut = cut;
            _selectedPhase = phase;
            Preview = new Intent(source.RequireStoppedWorldLease(), destination.RequireStoppedWorldLease(), receipt, phase);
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
                var cut = StoppedWorldCopyCut.CaptureForFullTransfer(source, selectedCurrentFingerprint, selectedLocalIdentityPath, retired);
                var phase = StoppedWorldPackProof.ReadActivationPhase(destination);
                var prepared = new StoppedWorldPackActivation(source, destination, retired, cut, phase);
                prepared.Recheck(phase);
                return prepared;
            }
            catch
            {
                try { destination?.Dispose(); }
                finally { source?.Dispose(); }
                throw;
            }
        }

        internal Outcome Activate(Intent exactPreview)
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

                    using var origin = _cut.HoldSourceOriginForOperation();
                    Recheck(_selectedPhase);
                    // An interrupted caller may not have received the outcome.
                    // The exact unchanged activation is already durable: never
                    // repeat either rename or grant, and never roll back a
                    // destination that has since advanced. Use ordinary Continue.
                    if (_selectedPhase == Phase.Activated) return Outcome.AlreadyCommitted;

                    // Durable states, all under the same two independent leases:
                    // staged + delivered -> retained + delivered -> retained + activated.
                    // The retired source is never edited. The delivery fence always
                    // denies a host until the last single non-replacing rename.
                    if (_selectedPhase == Phase.Delivered)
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
                    Recheck(Phase.Retained);
                    StoppedWorldPackProof.CommitActivation(_destination);

                    // No rollback, re-open or ordinary save here. A fresh host
                    // can open only after the destination lease is released.
                    RecheckMarkers(Phase.Activated);
#if HEADLESS_SERVER
                    AfterFinalRenameForTest?.Invoke();
#endif
                    return Outcome.Committed;
                }
                finally
                {
                    try { Release(); }
                    finally { _operationActive = false; }
                }
            }
        }

        private void Recheck(Phase expected)
        {
            string source = _source.RequireStoppedWorldLease();
            RecheckMarkers(expected);
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(source);
            var verified = _cut.VerifyStage(_destination);
            string image = StoppedWorldPackCopy.ReadDeliveredImagePin(_destination, _receipt.Generation, _source, expected);
            _receipt.MatchCut(_cut, verified, image);
            verified.RecheckOwnerAndPrimaries();
            StoppedWorldPackCopy.RequireNoLooseTransferInputs(source);
            RecheckMarkers(expected);
            StoppedWorldPackCopy.RequireKnownDeliveryFence(_destination, activationPending: expected != Phase.Delivered);
        }

        private void RecheckMarkers(Phase expected)
        {
            if (StoppedWorldPackProof.ReadActivationPhase(_destination) != expected)
                throw new InvalidDataException("The exact World Pack activation phase changed. Select the current state again.");
            if (!_receipt.SameDelivery(StoppedWorldPackProof.Read(_source, retired: true)))
                throw new InvalidDataException("The durable retirement receipt does not match this World Pack.");
            if (expected == Phase.Activated)
                _receipt.VerifyActivated(_destination);
            else if (!_receipt.SameDelivery(StoppedWorldPackProof.Read(_destination, retired: false)))
                throw new InvalidDataException("The durable delivery receipt does not match this World Pack.");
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
