using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    // Bounded local operational evidence, not a save, packet, or grant.
    // The paths are exact local bindings; hashes avoid exporting local names.
    internal sealed class StoppedWorldPackProof
    {
        internal const string DeliveryMarker = ".world-pack-delivered";
        internal const string RetirementMarker = ".world-pack-retired";
        internal const string ActivationPendingMarker = ".world-pack-activation-pending";
        internal const string ActivatedMarker = ".world-pack-activated";
        internal const string SoloImportReceipt = ".world-pack-solo-import";
        private const uint DeliveredKind = 0x31504457; // WDP1
        private const uint RetiredKind = 0x31505257; // WRP1
        private const int Size = 4 + 4 * 16 + 3 * 8 + 6 * 64;
        private const uint MoveWriteThrough = 0x8;

        internal readonly Guid DeliveryId, WorldId, Owner, Recipient;
        internal readonly ulong Epoch, Operation;
        internal readonly long Generation;
        internal readonly string Fingerprint, SourcePathPin, DestinationPathPin, SourceConfigPin, DestinationConfigPin, ImagePin;

        private StoppedWorldPackProof(Guid delivery, Guid world, Guid owner, Guid recipient,
            ulong epoch, long generation, ulong operation, string fingerprint, string sourcePathPin,
            string destinationPathPin, string sourceConfig, string destinationConfig, string image)
        {
            if (delivery == Guid.Empty || world == Guid.Empty || owner == Guid.Empty || epoch == 0 || generation <= 0 ||
                string.Equals(sourcePathPin, destinationPathPin, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A World Pack proof lacks a distinct destination or current ownership cut.");
            DeliveryId = delivery; WorldId = world; Owner = owner; Recipient = recipient;
            Epoch = epoch; Generation = generation; Operation = operation;
            Fingerprint = Digest(fingerprint); SourcePathPin = Digest(sourcePathPin); DestinationPathPin = Digest(destinationPathPin);
            SourceConfigPin = Digest(sourceConfig); DestinationConfigPin = Digest(destinationConfig); ImagePin = Digest(image);
        }

        // Write the proof to an unpublished, fenced payload, but bind it to the final name.
        // Before the directory rename it cannot authorize retirement; after it the caller
        // can recover the same delivery ID without writing another receipt.
        internal static StoppedWorldPackProof SealDelivery(CheckpointWriter source, CheckpointWriter payload,
            string to, StoppedWorldCopyCut cut, StoppedWorldCopyCut.PreparedStage verified, string verifiedImagePin)
        {
            string from = source.RequireStoppedWorldLease(), mirror = payload.RequireStoppedWorldLease();
            if (!string.Equals(Path.GetDirectoryName(mirror), Path.GetDirectoryName(to), EmbeddedLocalOwnerPin.PathComparison) ||
                string.Equals(mirror, to, EmbeddedLocalOwnerPin.PathComparison) ||
                !Path.GetFileName(mirror).StartsWith(CheckpointWriter.WorldPackStagePrefix, StringComparison.Ordinal))
                throw new InvalidDataException("A verified sibling payload is required before World Pack publication.");
            var receipt = new StoppedWorldPackProof(Guid.NewGuid(), Guid.ParseExact(cut.WorldId, "N"), cut.OwnerPlayerId,
                cut.PendingRecipient ?? Guid.Empty, cut.WorldEpoch, cut.Generation, cut.OperationId, cut.Fingerprint,
                PathPin(from), PathPin(to), cut.PrimaryConfigDigest, verified.PrimaryConfigDigest, cut.BindDeliveredImage(verifiedImagePin));
            receipt.PublishNew(mirror, retired: false, beforePublish: () =>
            {
                verified.RecheckOwnerAndPrimaries();
                StoppedWorldPackCopy.RequireKnownDeliveryFence(payload);
            });
            return receipt;
        }

        internal void VerifyDeliveryRecord(string directory)
        {
            if (!SameDelivery(ReadRegularProof(Path.Combine(directory, DeliveryMarker), DeliveredKind)))
                throw new InvalidDataException("The prepared World Pack delivery receipt changed.");
        }

        internal void MatchPaths(string source, string destination, Guid selectedDelivery, string selectedFingerprint)
        {
            if (selectedDelivery == Guid.Empty || DeliveryId != selectedDelivery || Fingerprint != Digest(selectedFingerprint) ||
                SourcePathPin != PathPin(source) || DestinationPathPin != PathPin(destination))
                throw new InvalidDataException("The selected source, destination, delivery ID or checkpoint does not match the recorded delivery.");
        }

        internal void MatchCut(StoppedWorldCopyCut selected, StoppedWorldCopyCut.PreparedStage delivered, string image)
        {
            if (WorldId != Guid.ParseExact(selected.WorldId, "N") || Owner != selected.OwnerPlayerId ||
                Recipient != (selected.PendingRecipient ?? Guid.Empty) || Epoch != selected.WorldEpoch ||
                Generation != selected.Generation || Operation != selected.OperationId ||
                Fingerprint != Digest(selected.Fingerprint) || SourceConfigPin != Digest(selected.PrimaryConfigDigest) ||
                DestinationConfigPin != Digest(delivered.PrimaryConfigDigest) || ImagePin != Digest(selected.BindDeliveredImage(image)))
                throw new InvalidDataException("The delivered image, recipient or primary configuration changed. Verify the stopped World Pack again.");
        }

        internal bool SameDelivery(StoppedWorldPackProof other) =>
            DeliveryId == other.DeliveryId && WorldId == other.WorldId && Owner == other.Owner && Recipient == other.Recipient &&
            Epoch == other.Epoch && Generation == other.Generation && Operation == other.Operation &&
            Fingerprint == other.Fingerprint && SourcePathPin == other.SourcePathPin && DestinationPathPin == other.DestinationPathPin &&
            SourceConfigPin == other.SourceConfigPin && DestinationConfigPin == other.DestinationConfigPin && ImagePin == other.ImagePin;

        internal static StoppedWorldPackProof Read(CheckpointWriter stopped, bool retired)
        {
            string name = retired ? RetirementMarker : DeliveryMarker;
            return ReadRegularProof(Path.Combine(stopped.RequireStoppedWorldLease(), name),
                retired ? RetiredKind : DeliveredKind);
        }

        private static StoppedWorldPackProof ReadRegularProof(string path, uint role)
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("The selected World Pack proof must be a regular file.");
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file))
            {
                if (file.Length != Size || reader.ReadUInt32() != role)
                    throw new InvalidDataException("The required local World Pack proof is incomplete or has the wrong role.");
                var result = new StoppedWorldPackProof(ReadGuid(reader), ReadGuid(reader), ReadGuid(reader), ReadGuid(reader),
                    reader.ReadUInt64(), reader.ReadInt64(), reader.ReadUInt64(), ReadDigest(reader), ReadDigest(reader),
                    ReadDigest(reader), ReadDigest(reader), ReadDigest(reader), ReadDigest(reader));
                if (file.Position != Size || file.ReadByte() != -1)
                    throw new InvalidDataException("The selected World Pack proof changed.");
                return result;
            }
        }

        internal void RetireSource(CheckpointWriter source, Action revalidate) =>
            PublishNew(source.RequireStoppedWorldLease(), retired: true, beforePublish: revalidate);

        // While an activation is pending, the original delivery name always
        // remains a hard fence. A retained prepare marker is also a fence if
        // its exact destination-bound audit is ever missing or invalid.
        internal enum ActivationPhase { Delivered, Retained, Activated }

        internal static ActivationPhase ReadActivationPhase(CheckpointWriter destination)
        {
            string root = destination.RequireStoppedWorldLease();
            bool staged = MarkerExists(root, CheckpointWriter.WorldPackStageMarker);
            bool retained = MarkerExists(root, ActivationPendingMarker);
            bool delivered = MarkerExists(root, DeliveryMarker);
            bool activated = MarkerExists(root, ActivatedMarker);
            if (staged && !retained && delivered && !activated) return ActivationPhase.Delivered;
            if (!staged && retained && delivered && !activated) return ActivationPhase.Retained;
            if (!staged && retained && !delivered && activated) return ActivationPhase.Activated;
            throw new InvalidDataException("The required World Pack activation markers are incomplete or ambiguous.");
        }

        internal static void RetainActivationFence(CheckpointWriter destination) =>
            RenameActivationMarker(destination, CheckpointWriter.WorldPackStageMarker, ActivationPendingMarker);

        internal static void CommitActivation(CheckpointWriter destination) =>
            RenameActivationMarker(destination, DeliveryMarker, ActivatedMarker);

        // Only the Windows NTFS rename path was exercised for this one-way
        // transition. Don't infer crash semantics from drive type alone.
        internal static bool SupportsActivationVolume(string directory) =>
            StoppedWorldPackDeliveryArea.SupportsLocalVolume(directory) &&
            string.Equals(new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))).DriveFormat,
                "NTFS", StringComparison.OrdinalIgnoreCase);

        private static void RenameActivationMarker(CheckpointWriter stopped, string before, string after)
        {
            string directory = stopped.RequireStoppedWorldLease();
            if (!SupportsActivationVolume(directory))
                throw new PlatformNotSupportedException("Durable World Pack activation requires tested local Windows NTFS storage.");
            MoveProofThrough(Path.Combine(directory, before), Path.Combine(directory, after));
        }

        internal void VerifyActivated(CheckpointWriter destination)
        {
            if (!SameDelivery(ReadActivePair(destination.RequireStoppedWorldLease())))
                throw new InvalidDataException("The activated World Pack audit changed. Inspect the destination offline.");
        }

        internal static bool HasActivationEvidence(string directory) =>
            MarkerExists(directory, ActivationPendingMarker) || MarkerExists(directory, ActivatedMarker);

        internal static StoppedWorldPackProof ReadCompletedActivationIfPresent(string directory)
        {
            if (!HasActivationEvidence(directory)) return null;
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
            var audit = ReadActivePair(directory);
            // Cheap early fence, also used by ordinary saves. Validate the
            // actual primary payload in the normal read/open path below.
            if (!CheckpointWriter.IsRegularCheckpointEntry(Path.Combine(directory, CheckpointWriter.DurableCommandArchiveMarker)) ||
                !CheckpointWriter.IsRegularCheckpointEntry(Path.Combine(directory, "current.manifest")) ||
                !CheckpointWriter.IsRegularCheckpointEntry(Path.Combine(directory, "world.lock")))
                throw new InvalidDataException("The activated World Pack has no complete layout, lock or literal current checkpoint. Recover it offline.");
            return audit;
        }

        internal GenerationManifest VerifyLiteralCurrent(string directory)
        {
            if (!CheckpointWriter.TryLoadActivatedCurrentReadOnly(directory, out var db, out _, out var current))
                throw new InvalidDataException("The activated World Pack has no verified literal current checkpoint. Recover it offline.");
            VerifySelectedCheckpoint(db, current);
            return current;
        }

        internal void VerifySelectedCheckpoint(WorldDatabase db, GenerationManifest current)
        {
            VerifyWorldLineage(db);
            if (current == null || current.Generation < Generation || current.Generation >= long.MaxValue - 1 ||
                current.LastOperationId != db.LastOperationId ||
                (current.Generation == Generation && Digest(current.DurableFingerprint()) != Fingerprint))
                throw new InvalidDataException("The selected checkpoint predates or differs from the verified World Pack activation cut.");
        }

        internal void VerifyWorldLineage(WorldDatabase db)
        {
            if (db == null || db.WorldId != WorldId.ToString("N") || db.WorldEpoch != Epoch ||
                !db.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] originBytes) ||
                !EmbeddedWorldOrigin.TryDecode(originBytes, out var origin) || origin.WorldId != WorldId ||
                origin.Epoch != Epoch || origin.OwnerPlayerId != Owner)
                throw new InvalidDataException("The active World Pack checkpoint does not match the recorded world lineage.");
            if (db.LastOperationId < Operation)
                throw new InvalidDataException("The selected checkpoint predates the verified World Pack activation operation cut.");
        }

        private static StoppedWorldPackProof ReadActivePair(string directory)
        {
            if (!MarkerExists(directory, ActivationPendingMarker) || !MarkerExists(directory, ActivatedMarker))
                throw new InvalidDataException("This World Pack is staged offline. Its activation evidence is incomplete.");
            StoppedWorldPackCopy.RequireKnownFence(directory, ActivationPendingMarker);
            // The final operation moves the original WDP1 receipt unchanged.
            // This audit does not require the playable world to remain at its
            // original cut, and never reads the retired source on startup.
            var audit = ReadRegularProof(Path.Combine(directory, ActivatedMarker), DeliveredKind);
            if (audit.DestinationPathPin != PathPin(directory))
                throw new InvalidDataException("The World Pack activation audit names another destination.");
            return audit;
        }

        internal static bool MarkerExists(string directory, string name)
        {
            try { File.GetAttributes(Path.Combine(directory, name)); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal static void CreateReservedSoloStageDirectory(string directory)
        {
            string leaf = Path.GetFileName(directory);
            string prefix = CheckpointWriter.WorldPackStagePrefix;
            if (!string.Equals(Path.GetFullPath(directory), directory, EmbeddedLocalOwnerPin.PathComparison) ||
                !leaf.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(leaf.Substring(prefix.Length), "N", out var id) || id == Guid.Empty)
                throw new InvalidDataException("A normalized, literal reserved Solo stage name is required.");
            if (!SupportsActivationVolume(directory))
                throw new PlatformNotSupportedException("Durable Solo staging requires local Windows NTFS storage.");
            StoppedWorldPackPreparation.RequireIndependentStorageParent(Path.GetDirectoryName(directory));
            // Unlike managed Directory.CreateDirectory, this call owns the
            // new name only on success. Never adopt an existing empty root.
            CreateExclusiveOfflineDirectory(directory);
        }

        // This is create-only on the filesystem itself, including when a name
        // is concurrently reserved. A pre-existing empty directory is never ours.
        internal static void CreateExclusiveOfflineDirectory(string directory)
        {
            if (!StoppedWorldPackDeliveryArea.SupportsLocalVolume(directory))
                throw new PlatformNotSupportedException("A fixed local Windows directory is required.");
            if (!CreateDirectoryW(ExtendedLocalPath(directory), IntPtr.Zero))
                throw new IOException("The exact new offline directory could not be reserved; nothing was replaced.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }

        internal static void PublishSoloImportReceipt(CheckpointWriter stopped, byte[] receipt, Action<string> revalidate)
        {
            string directory = stopped.RequireSoloImportStoppedLease();
            if (!SupportsActivationVolume(directory))
                throw new PlatformNotSupportedException("Durable Solo import receipts require local Windows NTFS storage.");
            string name = Path.Combine(directory, SoloImportReceipt);
            AtomicSaveFile.WriteStaged(name, stream => stream.Write(receipt, 0, receipt.Length), temporary =>
            {
                revalidate(temporary);
                MoveProofThrough(temporary, name);
            });
        }

        private void PublishNew(string directory, bool retired, Action beforePublish)
        {
            if (!StoppedWorldPackDeliveryArea.SupportsLocalVolume(directory))
                throw new PlatformNotSupportedException("Durable World Pack proof publication requires a tested local fixed Windows volume.");
            string name = retired ? RetirementMarker : DeliveryMarker;
            string path = Path.Combine(directory, name);
            // The common staged writer flushes the file. The local same-folder
            // rename additionally requests write-through, without copy/delete
            // or replacement flags. The only commit point is the new name.
            AtomicSaveFile.WriteStaged(path, stream => Write(stream, retired), temporary =>
            {
                beforePublish?.Invoke();
                MoveProofThrough(temporary, path);
            });
        }

        internal static void MoveFencedSoloMirror(string mirror, SoloImportDestination target)
        {
            string leaf = Path.GetFileName(mirror);
            string prefix = CheckpointWriter.WorldPackStagePrefix;
            if (!string.Equals(Path.GetDirectoryName(mirror), target.OwnerRoot, EmbeddedLocalOwnerPin.PathComparison) ||
                !leaf.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(leaf.Substring(prefix.Length), "N", out var id) || id == Guid.Empty)
                throw new InvalidDataException("Move only the elected fenced sibling mirror.");
            target.RequireParent();
            StoppedWorldPackCopy.RequireKnownFence(mirror, CheckpointWriter.WorldPackStageMarker);
            MoveProofThrough(mirror, target.WorldDirectory);
        }

        internal static void CommitSoloActivation(CheckpointWriter destination, SoloImportDestination target,
            byte[] expectedReceiptBytes, Action beforeCommit = null)
        {
            string path = destination.RequireSoloImportStoppedLease();
            if (expectedReceiptBytes == null || expectedReceiptBytes.Length == 0 ||
                !string.Equals(path, target.WorldDirectory, EmbeddedLocalOwnerPin.PathComparison) ||
                !SupportsActivationVolume(path) || MarkerExists(path, ActivatedMarker) ||
                MarkerExists(path, ActivationPendingMarker) || MarkerExists(path, DeliveryMarker) ||
                MarkerExists(path, RetirementMarker))
                throw new InvalidDataException("Only the exact unactivated Solo delivery may commit.");
            string fencePath = Path.Combine(path, CheckpointWriter.WorldPackStageMarker);
            string receiptPath = Path.Combine(path, SoloImportReceipt);
            if (!CheckpointWriter.IsRegularCheckpointEntry(fencePath) || !CheckpointWriter.IsRegularCheckpointEntry(receiptPath))
                throw new InvalidDataException("Only the exact unactivated Solo delivery may commit.");
            // Hold both the physical fence and the exact receipt handle with FILE_SHARE_READ ONLY
            // (denying concurrent writers, deleters, and renamers) and rename through the verified handle
            // via SetFileInformationByHandle(FileRenameInfo, ReplaceIfExists=false).
            using var heldFence = new FileStream(fencePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var receiptHandle = WindowsRegularReadHandle.OpenReadForHandleRename(receiptPath);
            using var heldReceipt = new FileStream(receiptHandle, FileAccess.Read);
            if (!WindowsRegularReadHandle.Matches(heldFence.SafeFileHandle, fencePath) ||
                !WindowsRegularReadHandle.Matches(receiptHandle, receiptPath))
                throw new InvalidDataException("Only the exact single-link unactivated Solo delivery may commit.");
            StoppedWorldPackCopy.RequireKnownFence(path, CheckpointWriter.WorldPackStageMarker);
            if (heldReceipt.Length != expectedReceiptBytes.Length)
                throw new InvalidDataException("The exact destination-bound Solo receipt changed before activation.");
            byte[] actual = new byte[expectedReceiptBytes.Length];
            int offset = 0;
            while (offset < actual.Length)
            {
                int read = heldReceipt.Read(actual, offset, actual.Length - offset);
                if (read == 0) break;
                offset += read;
            }
            if (offset != actual.Length || heldReceipt.ReadByte() != -1 ||
                !System.Linq.Enumerable.SequenceEqual(actual, expectedReceiptBytes))
                throw new InvalidDataException("The exact destination-bound Solo receipt changed before activation.");
            beforeCommit?.Invoke();
            if (!WindowsRegularReadHandle.Matches(heldFence.SafeFileHandle, fencePath) ||
                !WindowsRegularReadHandle.Matches(receiptHandle, receiptPath))
                throw new InvalidDataException("The exact destination-bound Solo receipt changed before activation.");
            WindowsRegularReadHandle.RenameNoOverwrite(receiptHandle, Path.Combine(path, ActivatedMarker));
        }

        private static void MoveProofThrough(string source, string destination)
        {
            // Callers construct same-directory paths. Request synchronous
            // publication, without cross-volume copy or replacement flags.
            // Use the same normalized local path for the native rename.
            if (!MoveFileExW(ExtendedLocalPath(source), ExtendedLocalPath(destination), MoveWriteThrough))
                throw new IOException("The local filesystem did not confirm the no-overwrite World Pack transition. Inspect the existing evidence before retrying.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }

        private void Write(Stream stream, bool retired)
        {
            using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
            {
                writer.Write(retired ? RetiredKind : DeliveredKind);
                writer.Write(DeliveryId.ToByteArray()); writer.Write(WorldId.ToByteArray());
                writer.Write(Owner.ToByteArray()); writer.Write(Recipient.ToByteArray());
                writer.Write(Epoch); writer.Write(Generation); writer.Write(Operation);
                foreach (string pin in new[] { Fingerprint, SourcePathPin, DestinationPathPin, SourceConfigPin, DestinationConfigPin, ImagePin })
                    writer.Write(Encoding.ASCII.GetBytes(pin));
            }
        }

        private static Guid ReadGuid(BinaryReader reader)
        {
            byte[] bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new InvalidDataException("Incomplete World Pack proof identity.");
            return new Guid(bytes);
        }

        private static string ReadDigest(BinaryReader reader) => Digest(Encoding.ASCII.GetString(reader.ReadBytes(64)));

        private static string ExtendedLocalPath(string path) => @"\\?\" + Path.GetFullPath(path);

        internal static string PathPin(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.DirectorySeparatorChar == (char)92) full = full.ToUpperInvariant();
            return Digest(CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(full)));
        }

        internal static string Digest(string value)
        {
            if (value == null || value.Length != 64) throw new InvalidDataException("A World Pack proof digest is invalid.");
            foreach (char c in value) if (!Uri.IsHexDigit(c)) throw new InvalidDataException("A World Pack proof digest is invalid.");
            return value.ToUpperInvariant();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string source, string destination, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
    }
}
