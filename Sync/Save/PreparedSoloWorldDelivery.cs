using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    // Private follow-up to SWSO2 staging. Neither Prepare nor retry reads a
    // native Solo save. Success delivers an inert image, not a PlayableWorldSelection.
    internal sealed class PreparedSoloWorldDelivery : IDisposable
    {
        internal enum Outcome { Delivered = 1, AlreadyDelivered = 2 }
        internal enum ActivationOutcome { Activated = 1, AlreadyActive = 2 }
#if EMBEDDED_HOST
        internal enum RecoveryState { Staged, Delivered, Active }
#endif

        internal sealed class Intent
        {
            internal readonly string StageDirectory, Destination, SourceDigest, Fingerprint;
            internal readonly Guid WorldId, Owner;

            internal Intent(string stage, string target, string source, string fingerprint, Guid world, Guid owner)
            {
                StageDirectory = stage; Destination = target; SourceDigest = source;
                Fingerprint = fingerprint; WorldId = world; Owner = owner;
            }
        }

        private sealed class StagedReceipt
        {
            internal readonly byte[] Bytes;
            internal readonly string SourceDigest, Fingerprint, ConfigDigest, CatalogDigest;
            internal readonly Guid World, Owner;

            private StagedReceipt(byte[] bytes, string[] fields, Guid world, Guid owner)
            {
                Bytes = bytes; World = world; Owner = owner;
                SourceDigest = fields[10]; Fingerprint = fields[11]; ConfigDigest = fields[12];
                CatalogDigest = SoloContentCatalogPin.ReceiptDigest(fields);
            }

            internal static StagedReceipt Read(string stage, string identity, SoloImportDestination target,
                string selectedSourceDigest, string selectedSourcePathPin, Guid selectedOwner)
            {
                using var file = PreparedSoloWorldImport.OpenPrimary(Path.Combine(stage, StoppedWorldPackProof.SoloImportReceipt));
                byte[] bytes = ReadBounded(file);
                var fields = Fields(bytes);
                if (!CanonicalSlot(fields[1], out int soloSlot) || soloSlot < CoopSettingsLogic.MinSaveSlot ||
                    soloSlot > CoopSettingsLogic.MaxVanillaSaveSlot || CoopSettingsLogic.IsDedicatedCoopSlot(soloSlot) ||
                    !CanonicalSlot(fields[2], out int profileSlot) || !LocalInstanceSlot.IsValidSlot(profileSlot) ||
                    Path.GetFileName(identity) != LocalInstanceSlot.FormatSlotFileName("coop_identity.key", profileSlot) ||
                    fields[3] != selectedOwner.ToString("N") || fields[4] != target.WorldId.ToString("N") ||
                    target.WorldId != SoloActiveProof.DeriveReceiptWorldId(soloSlot, selectedOwner, selectedSourceDigest.ToLowerInvariant(), fields) ||
                    fields[5] != selectedSourcePathPin || fields[6] != StoppedWorldPackProof.PathPin(identity) ||
                    fields[7] != StoppedWorldPackProof.PathPin(stage) ||
                    fields[8] != StoppedWorldPackProof.PathPin(target.OwnerRoot) ||
                    fields[9] != StoppedWorldPackProof.PathPin(target.WorldDirectory) ||
                    fields[10] != selectedSourceDigest)
                    throw new InvalidDataException("The selected Solo receipt is not bound to this exact slot, stage, source and Embedded destination.");
                for (int i = 5; i <= 12; ++i)
                    if (StoppedWorldPackProof.Digest(fields[i]) != fields[i])
                        throw new InvalidDataException("The selected Solo receipt is not canonical SWSO2 evidence.");
                return new StagedReceipt(bytes, fields, target.WorldId, selectedOwner);
            }

            private static string[] Fields(byte[] bytes)
            {
                var fields = Encoding.ASCII.GetString(bytes).Split('\n');
                if (!SoloContentCatalogPin.IsCanonicalReceipt(fields))
                    throw new InvalidDataException("The selected Solo receipt is not bound to this exact slot, stage, source and Embedded destination.");
                return fields;
            }

#if EMBEDDED_HOST
            // This string is only an input hint for the existing full validator.
            // Never take a path, identity, grant or claimed phase from this file.
            internal static string ReadSourceHint(FileStream held, Guid world, int slot)
            {
                var fields = Fields(ReadBounded(held));
                if (!CanonicalSlot(fields[1], out int actual) || actual != slot || fields[4] != world.ToString("N"))
                    throw new InvalidDataException("The private copy does not match the selected Solo slot and world.");
                return StoppedWorldPackProof.Digest(fields[10]);
            }
#endif

            internal void RequireSame(FileStream file)
            {
                if (!ReadBounded(file).SequenceEqual(Bytes))
                    throw new InvalidDataException("The exact destination-bound Solo receipt changed.");
            }

            private static byte[] ReadBounded(FileStream file)
            {
                const int Limit = 768;
                if (file.Length <= 0 || file.Length > Limit)
                    throw new InvalidDataException("The staged Solo receipt is outside its expected size.");
                file.Position = 0;
                using var reader = new BinaryReader(file, Encoding.ASCII, leaveOpen: true);
                int length = (int)file.Length;
                byte[] bytes = reader.ReadBytes(length);
                if (bytes.Length != length || file.ReadByte() != -1)
                    throw new InvalidDataException("The staged Solo receipt changed while reading.");
                return bytes;
            }

            private static bool CanonicalSlot(string value, out int slot) =>
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out slot) &&
                value == slot.ToString(CultureInfo.InvariantCulture);
        }

        private readonly object _gate = new object();
        private readonly SoloImportDestination _target;
        private readonly EmbeddedLocalOwnerPin _owner;
        private readonly Func<bool> _ownerStillSelected;
        private readonly StagedReceipt _receipt;
        private readonly StoppedWorldPackCopy.FencedSoloImage _image;
        private CheckpointWriter _stage;
        private bool _activationVerified;
        private FileStream _identity;
        private bool _delivering;
        internal Intent Preview { get; }

        private PreparedSoloWorldDelivery(CheckpointWriter stage, FileStream identity, SoloImportDestination target,
            EmbeddedLocalOwnerPin owner, Func<bool> ownerStillSelected, StagedReceipt receipt)
        {
            _stage = stage; _identity = identity; _target = target; _owner = owner;
            _ownerStillSelected = ownerStillSelected; _receipt = receipt;
            Preview = new Intent(stage.RequireSoloImportStoppedLease(), target.WorldDirectory, receipt.SourceDigest,
                receipt.Fingerprint, receipt.World, receipt.Owner);
            _image = ReadExactImage(stage, Preview.StageDirectory);
        }

        // Get the current root and key from the ordinary held owner profile, not
        // from the receipt, and keep checking that same profile/slot selection.
        internal static PreparedSoloWorldDelivery Prepare(string selectedStage, string trustedEmbeddedWorldsRoot,
            Guid selectedWorldId, string approvedSourceDigest, string approvedSourcePathPin,
            string selectedLocalIdentityPath, Func<bool> ownerStillSelected)
        {
            if (ownerStillSelected == null || !ownerStillSelected())
                throw new InvalidDataException("Confirm the current local owner before delivering the staged Solo world.");
            var target = SoloImportDestination.ForDelivery(trustedEmbeddedWorldsRoot, selectedWorldId);
            string stage = StoppedWorldPackPreparation.ResolveNamedDirectory(selectedStage);
            if (!string.Equals(stage, selectedStage, EmbeddedLocalOwnerPin.PathComparison) ||
                Path.GetFileName(stage) != CheckpointWriter.WorldPackStagePrefix + selectedWorldId.ToString("N") ||
                !StoppedWorldPackProof.SupportsActivationVolume(stage))
                throw new InvalidDataException("Select the exact checked private Solo stage for this world UUID.");
            string key = Path.GetFullPath(selectedLocalIdentityPath);
            if (!string.Equals(key, selectedLocalIdentityPath, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("Select the exact current local identity primary.");

            CheckpointWriter stopped = null;
            FileStream identity = null;
            try
            {
                stopped = CheckpointWriter.OpenExistingStoppedWorld(stage);
                identity = PreparedSoloWorldImport.OpenPrimary(key);
                var owner = EmbeddedLocalOwnerPin.ReadHeldPrimary(identity);
                var receipt = StagedReceipt.Read(stopped.RequireSoloImportStoppedLease(), key, target,
                    StoppedWorldPackProof.Digest(approvedSourceDigest), StoppedWorldPackProof.Digest(approvedSourcePathPin),
                    owner.PlayerId);
                var preparation = new PreparedSoloWorldDelivery(stopped, identity, target, owner, ownerStillSelected, receipt);
                preparation.RequireCurrentOwner();
                return preparation;
            }
            catch
            {
                try { identity?.Dispose(); }
                finally { stopped?.Dispose(); }
                throw;
            }
        }

#if EMBEDDED_HOST
        // Read-only, detached result. The selected owner and native path are
        // supplied independently by the current local profile; the recovery
        // code selects only a UUID at one exact app-owned private staging root.
        internal static RecoveryState InspectKnownStage(string trustedStagingRoot, string trustedEmbeddedRoot,
            Guid world, int slot, string expectedNativePathPin, string identity, Func<bool> current, out string digest)
        {
            if (current == null || !current() || world == Guid.Empty || slot < CoopSettingsLogic.MinSaveSlot ||
                slot > CoopSettingsLogic.MaxVanillaSaveSlot) throw new InvalidDataException("Select the original Solo slot and local profile.");
            string stage = PreparedSoloWorldImport.ReservedStagePath(trustedStagingRoot, world);
            using var held = PreparedSoloWorldImport.OpenPrimary(Path.Combine(stage, StoppedWorldPackProof.SoloImportReceipt));
            string source = StagedReceipt.ReadSourceHint(held, world, slot);
            using var verified = Prepare(stage, trustedEmbeddedRoot, world, source, expectedNativePathPin, identity, current);
            digest = verified.Preview.SourceDigest.ToLowerInvariant();
            if (!verified._target.Exists)
            {
                verified.RequireCurrentOwner();
                return RecoveryState.Staged;
            }
            using var target = CheckpointWriter.OpenExistingStoppedWorld(verified._target.WorldDirectory);
            if (verified.IsAlreadyActive(target)) return RecoveryState.Active;
            verified._image.RequireSame(verified.ReadExactImage(target, verified._target.WorldDirectory));
            verified.RequireCurrentOwner();
            return RecoveryState.Delivered;
        }
#endif

        internal Outcome Deliver(Intent exactPreview)
        {
            lock (_gate)
            {
                RequireIdle();
                if (_stage == null || _identity == null) throw new InvalidOperationException("The staged Solo delivery ended.");
                _delivering = true;
                try
                {
                    if (!ReferenceEquals(exactPreview, Preview))
                        throw new InvalidDataException("Confirm this exact staged Solo delivery preview.");
                    Recheck();
                    if (_target.Exists)
                    {
                        VerifyDelivered(acceptCompletedActivation: true);
                        return Outcome.AlreadyDelivered;
                    }
                    using var reservation = StoppedWorldPackDeliveryArea.ReserveExactSibling(_target.OwnerRoot, _target.WorldDirectory);
                    if (_target.Exists)
                    {
                        VerifyDelivered(acceptCompletedActivation: true);
                        return Outcome.AlreadyDelivered;
                    }
                    using var slot = OwnedWorldPublication.Reserve(_target.OwnerRoot, _target.WorldId);
                    string mirror = Path.Combine(_target.OwnerRoot, CheckpointWriter.WorldPackStagePrefix + Guid.NewGuid().ToString("N"));
                    StoppedWorldPackProof.CreateReservedSoloStageDirectory(mirror);
                    _image.Mirror(_stage, mirror);
                    // The separately created mirror may release its provisional
                    // read lease for the move. The authoritative stage never does.
                    using (var candidate = CheckpointWriter.OpenExistingStoppedWorld(mirror))
                        _image.RequireSame(ReadExactImage(candidate, mirror));
                    Recheck();
                    _image.VerifyMirror(mirror);
                    slot.Publish(() => StoppedWorldPackProof.MoveFencedSoloMirror(mirror, _target));

                    VerifyDelivered();
                    return Outcome.Delivered;
                }
                finally
                {
                    try { Release(); }
                    finally { _delivering = false; }
                }
            }
        }

        internal ActivationOutcome Activate(Intent exactPreview)
        {
            lock (_gate)
            {
                RequireIdle();
                if (_stage == null || _identity == null) throw new InvalidOperationException("The staged Solo delivery ended.");
                _delivering = true;
                try
                {
                    if (!ReferenceEquals(exactPreview, Preview))
                        throw new InvalidDataException("Confirm this exact staged Solo activation preview.");
                    Recheck();
                    if (!_target.Exists)
                        throw new InvalidDataException("Deliver the exact fenced Solo destination before activating it.");
                    using var target = CheckpointWriter.OpenExistingStoppedWorld(_target.WorldDirectory);
                    if (IsAlreadyActive(target)) { _activationVerified = true; return ActivationOutcome.AlreadyActive; }

                    // Hold both stopped leases continuously. The physical
                    // fence is not removed; a single immutable proof rename
                    // is the only transition recognized by Owned Continue.
                    _image.RequireSame(ReadExactImage(target, _target.WorldDirectory));
                    Recheck();
                    using var heldCatalog = SoloContentCatalogPin.Hold(_target.WorldDirectory, _receipt.CatalogDigest, fresh: true);
                    StoppedWorldPackProof.CommitSoloActivation(target, _target, _receipt.Bytes, () =>
                    {
                        _image.RequireSame(ReadExactImage(target, _target.WorldDirectory, verifyReceiptFile: false));
                        RequireCurrentOwner();
                    });
                    try
                    {
                        VerifyCompletedActivation(target, SoloActiveProof.ReadIfCompleted(_target.WorldDirectory));
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
                    {
                        throw new InvalidDataException("The Solo activation committed, but post-commit verification failed (" +
                            ex.Message + "). Verify the activated world again to reconcile.", ex);
                    }
                    _activationVerified = true;
                    return ActivationOutcome.Activated;
                }
                finally
                {
                    try { Release(); }
                    finally { _delivering = false; }
                }
            }
        }

        // Only a completed fresh Host-this-game attempt is disposable. The full destination
        // was already verified by Activate; recheck it and the exact stage while stopped.
        // The original native slot, active destination and old recovery stages are not removed.
        private const string RetiredStagePrefix = ".solo-completed-";
        internal bool TryRetireCompletedHostStage()
        {
            lock (_gate)
            {
                if (!_activationVerified || _stage != null || _delivering || !_ownerStillSelected() ||
                    !Encoding.ASCII.GetString(_receipt.Bytes).StartsWith("SWSO4\n", StringComparison.Ordinal)) return false;
                string stage = Preview.StageDirectory, parent = Path.GetDirectoryName(stage);
                string retired = Path.Combine(parent, RetiredStagePrefix + Preview.WorldId.ToString("N"));
                try
                {
                    if (stage != PreparedSoloWorldImport.ReservedStagePath(parent, Preview.WorldId) ||
                        !string.Equals(Path.GetDirectoryName(Path.GetFullPath(retired)), Path.GetFullPath(parent), EmbeddedLocalOwnerPin.PathComparison)) return false;
                    FinishInterruptedRetirements(parent);
                    EmbeddedOwnedWorld.RequireUnlinkedDirectory(stage, allowMissing: false);
                    using var target = CheckpointWriter.OpenExistingStoppedWorld(Preview.Destination);
                    var proof = SoloActiveProof.ReadIfCompleted(Preview.Destination);
                    if (proof == null || !proof.MatchesReceipt(_receipt.Bytes)) return false;
                    target.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: true);
                    proof.VerifySelectedCheckpoint(db, current);
                    using (var original = CheckpointWriter.OpenExistingStoppedWorld(stage))
                        _image.RequireSame(ReadExactImage(original, stage));
                    if (!_ownerStillSelected()) return false;
                    Directory.Move(stage, retired); // Never move/replace an existing directory.
                    // The verified image is now outside the staging enumeration, in our exact private
                    // cleanup name. Use the existing no-link-following retirement helper.
                    HostedWorldRetention.DeleteTree(retired);
                    return true;
                }
                catch (Exception e)
                {
                    Plugin.Logger?.LogWarning("[Hosted slot] Completed Solo staging copy was retained: " + e.Message);
                    return false;
                }
            }
        }

        // Only a verified copy ever gets this name, so what is left under it is an unfinished deletion.
        private static void FinishInterruptedRetirements(string parent)
        {
            foreach (string left in Directory.GetDirectories(parent, RetiredStagePrefix + "*"))
                try
                {
                    string id = Path.GetFileName(left).Substring(RetiredStagePrefix.Length);
                    if (Guid.TryParseExact(id, "N", out _)) HostedWorldRetention.DeleteTree(left);
                }
                catch (Exception e)
                {
                    Plugin.Logger?.LogWarning("[Hosted slot] An old Solo staging copy was not removed: " + e.Message);
                }
        }

        private bool IsAlreadyActive(CheckpointWriter target)
        {
            var completed = SoloActiveProof.ReadIfCompleted(target.RequireSoloImportStoppedLease());
            if (completed == null) return false;
            VerifyCompletedActivation(target, completed);
            return true;
        }

        private void VerifyCompletedActivation(CheckpointWriter target, SoloActiveProof evidence)
        {
            if (evidence == null || !evidence.MatchesReceipt(_receipt.Bytes))
                throw new InvalidDataException("The completed Solo activation does not match the selected source and destination.");
            evidence.RequireSelectedProfile(_owner);
            target.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: true);
            string configPath = Path.Combine(_target.WorldDirectory, "server.config.json");
            var config = ServerConfig.ReadRequiredPrimaryConfig(configPath, canonicalDedicated: true, out _);
            if (PlayableWorldStartup.RequiresStandaloneForServerPlugins(config))
                throw new InvalidDataException("Server plugins require the standalone Dedicated server.");
            if (!string.Equals(config.WorldId, evidence.WorldId.ToString("N"), StringComparison.Ordinal) ||
                !config.PointsAtWorld(configPath, _target.WorldDirectory))
                throw new InvalidDataException("The activated Solo world's primary configuration does not match this world.");
            EmbeddedOwnedWorld.RequireSoloImportRecipient(db, current, evidence, config);
            _owner.RequireExistingOrigin(db);
            RequireCurrentOwner();
            var reread = SoloActiveProof.ReadIfCompleted(target.RequireSoloImportStoppedLease());
            if (!evidence.Matches(reread))
                throw new InvalidDataException("The completed Solo activation changed while verifying the selected destination.");
        }

        private void VerifyDelivered(bool acceptCompletedActivation = false)
        {
            try
            {
                using var delivered = CheckpointWriter.OpenExistingStoppedWorld(_target.WorldDirectory);
                // Only a retry can acknowledge a later phase. Completed activation
                // independently proves this receipt, profile, world lineage and
                // private recipient under the destination's ordinary stopped lease.
                // A just-published mirror must still be the original fenced image.
                if (!acceptCompletedActivation || !IsAlreadyActive(delivered))
                    _image.RequireSame(ReadExactImage(delivered, _target.WorldDirectory));
                Recheck(); // The authoritative stage and the exact delivered path are both held.
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
            {
                throw new InvalidDataException("The occupied Embedded target could not be verified as the exact fenced Solo delivery. " +
                    "Nothing was replaced and no activation was attempted.", ex);
            }
        }

        private StoppedWorldPackCopy.FencedSoloImage ReadExactImage(CheckpointWriter stopped, string path,
            bool verifyReceiptFile = true)
        {
            if (verifyReceiptFile)
            {
                using var receiptFile = PreparedSoloWorldImport.OpenPrimary(Path.Combine(path, StoppedWorldPackProof.SoloImportReceipt));
                _receipt.RequireSame(receiptFile);
            }
            var files = PreparedSoloWorldImport.VerifyStoppedGenesis(stopped, path, _receipt.World, _receipt.Owner,
                _owner, _receipt.Fingerprint, _receipt.ConfigDigest, out _, out _, catalogDigest: _receipt.CatalogDigest);
            using var heldCatalog = SoloContentCatalogPin.Hold(path, _receipt.CatalogDigest, fresh: true);
            return StoppedWorldPackCopy.FencedSoloImage.Capture(stopped, files, _receipt.CatalogDigest);
        }

        private void Recheck()
        {
            RequireCurrentOwner();
            _target.RequireParent();
            _image.RequireSame(ReadExactImage(_stage, Preview.StageDirectory));
            RequireCurrentOwner();
        }

        private void RequireCurrentOwner()
        {
            if (!_ownerStillSelected() || !WindowsRegularReadHandle.Matches(_identity.SafeFileHandle, _identity.Name))
                throw new InvalidDataException("The selected local owner changed before the Solo delivery.");
            _identity.Position = 0;
            var exact = EmbeddedLocalOwnerPin.ReadHeldPrimary(_identity);
            if (!_owner.MatchesSelection(_identity.Name, exact.PlayerId, exact.PublicKey))
                throw new InvalidDataException("The selected local owner changed before the Solo delivery.");
        }

        private void RequireIdle()
        {
            if (_delivering) throw new InvalidOperationException("The staged Solo delivery already has an active operation.");
        }

        private void Release()
        {
            var stage = _stage; var identity = _identity;
            _stage = null; _identity = null;
            try { identity?.Dispose(); }
            finally { stage?.Dispose(); }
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
