using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // Only the explicit Solo activation renames this exact SWSO2 record to
    // the completed marker. An ordinary writer is never elected by this proof alone.
    internal sealed class SoloActiveProof
    {
        internal const ulong InitialEpoch = 1UL, InitialOperation = 0UL;
        internal const long InitialGeneration = 1L;
        private readonly byte[] _encoded;
        private readonly int _profileSlot;
        private readonly string _identityPathPin;
        internal readonly Guid WorldId, Owner;
        internal readonly string Fingerprint, PrimaryConfigDigest;

        private SoloActiveProof(byte[] encoded, Guid world, Guid owner, int profileSlot, string identityPathPin,
            string fingerprint, string configDigest)
        {
            _encoded = encoded; WorldId = world; Owner = owner;
            _profileSlot = profileSlot; _identityPathPin = identityPathPin;
            Fingerprint = fingerprint; PrimaryConfigDigest = configDigest;
        }

        // Must remain identical to the already emitted SWSO1/SWSO2 UUID rule.
        internal static Guid DeriveStageWorldId(int slot, Guid owner, string digest)
        {
            string choice = "SailwindCoop/SoloImport/v1\n" + slot.ToString(CultureInfo.InvariantCulture) +
                "\n" + owner.ToString("N") + "\n" + digest;
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(choice));
            var id = new byte[16];
            Buffer.BlockCopy(hash, 0, id, 0, id.Length);
            return new Guid(id);
        }

        internal static SoloActiveProof ReadIfCompleted(string path)
        {
            if (!StoppedWorldPackProof.MarkerExists(path, CheckpointWriter.WorldPackStageMarker) ||
                !StoppedWorldPackProof.MarkerExists(path, StoppedWorldPackProof.ActivatedMarker)) return null;

            // Unlike WDP1 this retains the physical stage fence under its
            // original name. Every other combination stays offline.
            const string Refusal = "The Solo world remains staged offline: its completed activation evidence is not exact.";
            if (!StoppedWorldPackProof.SupportsActivationVolume(path) ||
                StoppedWorldPackProof.MarkerExists(path, StoppedWorldPackProof.SoloImportReceipt) ||
                StoppedWorldPackProof.MarkerExists(path, StoppedWorldPackProof.ActivationPendingMarker) ||
                StoppedWorldPackProof.MarkerExists(path, StoppedWorldPackProof.RetirementMarker) ||
                StoppedWorldPackProof.MarkerExists(path, StoppedWorldPackProof.DeliveryMarker))
                throw new InvalidDataException(Refusal);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(path, allowMissing: false);

            string fence = Path.Combine(path, CheckpointWriter.WorldPackStageMarker);
            string marker = Path.Combine(path, StoppedWorldPackProof.ActivatedMarker);
            if (!CheckpointWriter.IsRegularCheckpointEntry(fence) || !CheckpointWriter.IsRegularCheckpointEntry(marker))
                throw new InvalidDataException(Refusal);
            using var heldFence = new FileStream(fence, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var file = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!WindowsRegularReadHandle.Matches(heldFence.SafeFileHandle, fence) ||
                !WindowsRegularReadHandle.Matches(file.SafeFileHandle, marker) || file.Length <= 0 || file.Length > 768)
                throw new InvalidDataException(Refusal);
            StoppedWorldPackCopy.RequireKnownFence(path, CheckpointWriter.WorldPackStageMarker);
            using var reader = new BinaryReader(file);
            int length = (int)file.Length;
            byte[] encoded = reader.ReadBytes(length);
            var fields = Encoding.ASCII.GetString(encoded).Split('\n');
            if (encoded.Length != length || file.ReadByte() != -1 || fields.Length != 14 || fields[0] != "SWSO2" ||
                fields[13].Length != 0 || !CanonicalNumber(fields[1], out int slot) || slot > 5 ||
                !CanonicalNumber(fields[2], out int profile) || profile > 63 ||
                !Guid.TryParseExact(fields[3], "N", out var owner) ||
                owner == Guid.Empty || fields[3] != owner.ToString("N") ||
                !Guid.TryParseExact(fields[4], "N", out var world) || world == Guid.Empty ||
                fields[4] != world.ToString("N") || Path.GetFileName(path) != fields[4] ||
                fields[8] != StoppedWorldPackProof.PathPin(Path.GetDirectoryName(path)) ||
                fields[9] != StoppedWorldPackProof.PathPin(path) ||
                world != DeriveStageWorldId(slot, owner, fields[10].ToLowerInvariant()))
                throw new InvalidDataException(Refusal);
            for (int i = 5; i <= 12; ++i)
                if (StoppedWorldPackProof.Digest(fields[i]) != fields[i])
                    throw new InvalidDataException(Refusal);
            // These slot ranges are the durable SWSO2 contract, not live UI configuration.
            return new SoloActiveProof(encoded, world, owner, profile, fields[6], fields[11], fields[12]);
        }

        private static bool CanonicalNumber(string text, out int number) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            text == number.ToString(CultureInfo.InvariantCulture);

        internal bool Matches(SoloActiveProof other) => other != null && MatchesReceipt(other._encoded);
        internal bool MatchesReceipt(byte[] sourceReceipt) => _encoded.SequenceEqual(sourceReceipt);

        internal void RequireSelectedProfile(EmbeddedLocalOwnerPin owner)
        {
            string keyName = _profileSlot == 0 ? "coop_identity.key" :
                "coop_identity." + _profileSlot.ToString(CultureInfo.InvariantCulture) + ".key";
            if (owner.PlayerId != Owner || !owner.MatchesStoredKeyLocation(keyName, _identityPathPin))
                throw new InvalidDataException("This Solo world requires the originally selected Embedded owner profile.");
        }

        internal void VerifyWorldLineage(WorldDatabase db)
        {
            if (db == null || db.WorldId != WorldId.ToString("N") || db.WorldEpoch != InitialEpoch ||
                !db.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] originBytes) ||
                !EmbeddedWorldOrigin.TryDecode(originBytes, out var origin) || origin.WorldId != WorldId ||
                origin.Epoch != InitialEpoch || origin.OwnerPlayerId != Owner)
                throw new InvalidDataException("The selected Solo world does not match the recorded owner or initial world epoch.");
        }

        internal void VerifySelectedCheckpoint(WorldDatabase db, GenerationManifest current)
        {
            VerifyWorldLineage(db);
            // SWSO2 is created only for epoch 1, generation 1, operation 0.
            // A successor need not retain gen 1, but must keep that lineage.
            if (current == null || current.Generation < InitialGeneration || current.LastOperationId != db.LastOperationId ||
                (current.Generation == InitialGeneration && (current.LastOperationId != InitialOperation ||
                    !string.Equals(current.DurableFingerprint(), Fingerprint, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("The selected checkpoint differs from the verified Solo world activation cut.");
        }
    }
}
