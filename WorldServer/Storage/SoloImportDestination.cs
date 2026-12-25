using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // Private authoring evidence for the next handoff step. SWSO2 is not a
    // startup marker: both legacy and destination-bound stages remain offline.
    internal sealed class SoloImportDestination
    {
        internal readonly string OwnerRoot;
        internal readonly string WorldDirectory;
        internal readonly Guid WorldId;

        private SoloImportDestination(string ownerRoot, Guid world)
        {
            OwnerRoot = ownerRoot;
            WorldId = world;
            WorldDirectory = Path.Combine(ownerRoot, world.ToString("N"));
        }

        // The caller already authenticated its selected slot and obtained its
        // ordinary Embedded worlds root, not a path chosen from a stage or save.
        internal static SoloImportDestination Select(string trustedOwnerRoot, Guid world, string nativePrimary, string keyPrimary)
        {
            var target = ForDelivery(trustedOwnerRoot, world);
            string prefix = WithSeparator(target.OwnerRoot);
            string nativeRoot = WithSeparator(Path.GetDirectoryName(nativePrimary));
            // An ordinary Embedded worlds folder can be a child of the
            // profile directory, but may not overlap the native save directory
            // or enclose the original identity.
            if (prefix.StartsWith(nativeRoot, EmbeddedLocalOwnerPin.PathComparison) ||
                nativeRoot.StartsWith(prefix, EmbeddedLocalOwnerPin.PathComparison) ||
                keyPrimary.StartsWith(prefix, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("The Embedded destination must be separate from the original Solo slot and key.");
            target.RequireUnoccupied();
            return target;
        }

        // Reopening delivered evidence cannot simply require an empty target.
        // The caller must independently verify a same-target occupied result.
        internal static SoloImportDestination ForDelivery(string trustedOwnerRoot, Guid world)
        {
            if (string.IsNullOrWhiteSpace(trustedOwnerRoot) || !Path.IsPathRooted(trustedOwnerRoot) || world == Guid.Empty)
                throw new InvalidDataException("Select the exact local Embedded worlds root and imported world UUID.");
            string canonicalRoot = StoppedWorldPackPreparation.ResolveNamedDirectory(trustedOwnerRoot);
            if (!string.Equals(trustedOwnerRoot, canonicalRoot, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("The selected Embedded worlds root must be its normalized full path.");
            if (!StoppedWorldPackProof.SupportsActivationVolume(canonicalRoot))
                throw new PlatformNotSupportedException("The selected Embedded destination requires local Windows NTFS storage.");

            var target = new SoloImportDestination(canonicalRoot, world);
            try
            {
                CheckpointWriter.RequireSoloImportPathBudget(target.WorldDirectory);
                CheckpointWriter.RequireSoloImportPathBudget(Path.Combine(canonicalRoot,
                    CheckpointWriter.WorldPackStagePrefix + world.ToString("N")));
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException("The selected Embedded destination is too long to stage an independent copy.", ex);
            }
            target.RequireParent();
            return target;
        }

        internal void RequireParent() => StoppedWorldPackPreparation.RequireIndependentStorageParent(OwnerRoot);
        internal bool Exists => StoppedWorldPackProof.MarkerExists(OwnerRoot, WorldId.ToString("N"));

        internal void RequireUnoccupied()
        {
            RequireParent();
            if (Exists)
                throw new InvalidDataException("The exact Embedded destination is already occupied. Nothing was replaced.");
        }

        private static string WithSeparator(string directory) =>
            directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        // Bounded canonical text in the existing Solo receipt. Paths are not
        // exported: pins bind the exact held inputs, stage, owner root and
        // selected canonical destination, not arbitrary future copies.
        internal byte[] EncodeStagedProof(int saveSlot, int profileSlot, Guid owner, string nativePath, string identityPath,
            string stageDirectory, string sourceDigest, string fingerprint, string configDigest, string catalogDigest = null, Guid attempt = default) =>
            Encoding.ASCII.GetBytes((attempt != Guid.Empty ? "SWSO4\n" : catalogDigest == null ? "SWSO2\n" : "SWSO3\n") + saveSlot.ToString(CultureInfo.InvariantCulture) + "\n" +
                profileSlot.ToString(CultureInfo.InvariantCulture) + "\n" + owner.ToString("N") + "\n" +
                WorldId.ToString("N") + "\n" + StoppedWorldPackProof.PathPin(nativePath) + "\n" +
                StoppedWorldPackProof.PathPin(identityPath) + "\n" + StoppedWorldPackProof.PathPin(stageDirectory) + "\n" +
                StoppedWorldPackProof.PathPin(OwnerRoot) + "\n" + StoppedWorldPackProof.PathPin(WorldDirectory) + "\n" +
                StoppedWorldPackProof.Digest(sourceDigest) + "\n" + StoppedWorldPackProof.Digest(fingerprint) + "\n" +
                StoppedWorldPackProof.Digest(configDigest) + "\n" +
                (attempt != Guid.Empty ? (catalogDigest == null ? "-" : StoppedWorldPackProof.Digest(catalogDigest)) + "\n" + attempt.ToString("N") + "\n" :
                    catalogDigest == null ? "" : StoppedWorldPackProof.Digest(catalogDigest) + "\n"));
    }
}
