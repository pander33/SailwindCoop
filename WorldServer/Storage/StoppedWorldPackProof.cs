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

        internal static Guid RecordDelivery(CheckpointWriter source, CheckpointWriter destination,
            StoppedWorldCopyCut cut, StoppedWorldCopyCut.PreparedStage verified, string verifiedImagePin)
        {
            string from = source.RequireStoppedWorldLease(), to = destination.RequireStoppedWorldLease();
            var receipt = new StoppedWorldPackProof(Guid.NewGuid(), Guid.ParseExact(cut.WorldId, "N"), cut.OwnerPlayerId,
                cut.PendingRecipient ?? Guid.Empty, cut.WorldEpoch, cut.Generation, cut.OperationId, cut.Fingerprint,
                PathPin(from), PathPin(to), cut.PrimaryConfigDigest, verified.PrimaryConfigDigest, verifiedImagePin);
            receipt.PublishNew(to, retired: false, beforePublish: () =>
            {
                verified.RecheckOwnerAndPrimaries();
                StoppedWorldPackCopy.RequireKnownDeliveryFence(destination);
            });
            return receipt.DeliveryId;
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
                DestinationConfigPin != Digest(delivered.PrimaryConfigDigest) || ImagePin != Digest(image))
                throw new InvalidDataException("The delivered image, recipient or primary configuration changed. No World Pack retirement was approved.");
        }

        internal bool SameDelivery(StoppedWorldPackProof other) =>
            DeliveryId == other.DeliveryId && WorldId == other.WorldId && Owner == other.Owner && Recipient == other.Recipient &&
            Epoch == other.Epoch && Generation == other.Generation && Operation == other.Operation &&
            Fingerprint == other.Fingerprint && SourcePathPin == other.SourcePathPin && DestinationPathPin == other.DestinationPathPin &&
            SourceConfigPin == other.SourceConfigPin && DestinationConfigPin == other.DestinationConfigPin && ImagePin == other.ImagePin;

        internal static StoppedWorldPackProof Read(CheckpointWriter stopped, bool retired)
        {
            string name = retired ? RetirementMarker : DeliveryMarker;
            string path = Path.Combine(stopped.RequireStoppedWorldLease(), name);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("The selected World Pack proof must be a regular file.");
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file))
            {
                if (file.Length != Size || reader.ReadUInt32() != (retired ? RetiredKind : DeliveredKind))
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
                // FileStream is long-path aware; let the exact same
                // normalized drive path reach this native rename as well.
                if (!MoveFileExW(ExtendedLocalPath(temporary), ExtendedLocalPath(path), MoveWriteThrough))
                    throw new IOException("The local filesystem did not confirm the no-overwrite World Pack proof. Inspect the existing fence before retrying.",
                        new Win32Exception(Marshal.GetLastWin32Error()));
            });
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

        private static string PathPin(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.DirectorySeparatorChar == (char)92) full = full.ToUpperInvariant();
            return Digest(CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(full)));
        }

        private static string Digest(string value)
        {
            if (value == null || value.Length != 64) throw new InvalidDataException("A World Pack proof digest is invalid.");
            foreach (char c in value) if (!Uri.IsHexDigit(c)) throw new InvalidDataException("A World Pack proof digest is invalid.");
            return value.ToUpperInvariant();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string source, string destination, uint flags);
    }
}
