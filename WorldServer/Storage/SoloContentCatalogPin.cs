using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace SailwindCoop.WorldServer
{
    // Private import evidence only: neither the receipt nor a local path grants new
    // policy. Keep the approved digest independent of mutable successor checkpoints.
    internal static class SoloContentCatalogPin
    {
        internal static string Hash(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 2 || bytes.Length > WorldContentCatalog.MaxDocumentBytes)
                throw new InvalidDataException("The selected Solo world content catalog is outside its size limit.");
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        internal static void RequireDatabase(WorldDatabase db, string digest, bool fresh)
        {
            if (digest == null && !fresh) return; // SWSO2 existing worlds retain normal operator policy.
            bool pinned = db.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin);
            if (digest == null ? pinned : !pinned || pin == null || pin.Length != 32 ||
                BitConverter.ToString(pin).Replace("-", "") != digest)
                throw new InvalidDataException("The Solo world content catalog does not match the exact checkpoint pin.");
        }

        // Hold the original named, unlinked catalog through the stopped proof transition.
        internal static FileStream Hold(string directory, string digest, bool fresh)
        {
            string path = Path.Combine(directory, WorldContentCatalog.FileName);
            if (digest == null)
            {
                if (fresh && StoppedWorldPackProof.MarkerExists(directory, WorldContentCatalog.FileName))
                    throw new InvalidDataException("A legacy private Solo stage cannot contain an unapproved world content catalog.");
                return null;
            }
            FileStream file = null;
            try
            {
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
                if (!CheckpointWriter.IsRegularCheckpointEntry(path)) throw new InvalidDataException("A regular catalog primary is required.");
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!WindowsRegularReadHandle.Matches(file.SafeFileHandle, path)) throw new InvalidDataException("An exact unlinked catalog is required.");
                if (file.Length < 2 || file.Length > WorldContentCatalog.MaxDocumentBytes)
                    throw new InvalidDataException("World content catalog is outside its size limit.");
                using var sha = SHA256.Create();
                if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") != digest)
                    throw new InvalidDataException("World content catalog differs from its approved pin.");
                return file;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                file?.Dispose();
                throw new InvalidDataException("The approved Solo world content catalog is missing, linked or altered.", ex);
            }
        }

        // SWSO2/3 are unchanged. SWSO4 binds one fresh T08 attempt independently
        // of the exact native digest and optional World Content catalog digest.
        internal static bool IsCanonicalReceipt(string[] fields) =>
            fields.Length == 14 && fields[0] == "SWSO2" && fields[13].Length == 0 ||
            fields.Length == 15 && fields[0] == "SWSO3" && fields[14].Length == 0 && CanonicalDigest(fields[13]) ||
            fields.Length == 16 && fields[0] == "SWSO4" && fields[15].Length == 0 &&
            (fields[13] == "-" || CanonicalDigest(fields[13])) && Guid.TryParseExact(fields[14], "N", out var attempt) &&
            attempt != Guid.Empty && fields[14] == attempt.ToString("N");

        internal static string ReceiptDigest(string[] fields) => fields[0] == "SWSO3" ||
            (fields[0] == "SWSO4" && fields[13] != "-") ? fields[13] : null;

        internal static Guid ReceiptAttempt(string[] fields) => fields[0] == "SWSO4" ? Guid.ParseExact(fields[14], "N") : Guid.Empty;

        private static bool CanonicalDigest(string text) => text.Length == 64 &&
            text.All(c => c >= '0' && c <= '9' || c >= 'A' && c <= 'F');
    }
}
