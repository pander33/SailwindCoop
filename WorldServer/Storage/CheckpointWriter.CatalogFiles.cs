using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        // Only names derived from the verified checkpoint grammar may enter the rollback image.
        internal static Dictionary<string, string> PinnedCatalogFiles(WorldDatabase world)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            void Legacy(string key, string name, bool binaryPin = false)
            {
                if (!world.Sidecars.TryGetValue(key, out byte[] pin)) return;
                if (pin == null || pin.Length != (binaryPin ? 32 : 64))
                    throw new InvalidDataException("Invalid checkpoint catalog pin: " + name);
                string expected = binaryPin ? IdentityCrypto.ToHex(pin) : Encoding.ASCII.GetString(pin);
                if (!expected.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid catalog digest: " + name);
                files.Add(name, expected.ToUpperInvariant());
            }
            Legacy(WorldContentCatalog.PinKey, WorldContentCatalog.FileName, binaryPin: true);
            Legacy(CargoTradeCatalog.PinKey, CargoTradeCatalog.FileName);
            Legacy(CargoCarrierFeeCatalog.PinKey, CargoCarrierFeeCatalog.FileName);
            var atomic = AtomicCatalogCheckpoint.Read(world.RequiredDurableFeatures, world.Sidecars);
            if (atomic != null)
                foreach (var reference in atomic.References)
                    files.Add(reference.RelativePath, reference.Pin.ToUpperInvariant());
            return files;
        }

        internal static bool CatalogFilesMatch(string world, IReadOnlyDictionary<string, string> dependencies)
        {
            try
            {
                foreach (var dependency in dependencies)
                {
                    // Names come only from PinnedCatalogFiles: a plain file, or content/<revision>.pack.
                    string relativeDir = Path.GetDirectoryName(dependency.Key);
                    if (!string.IsNullOrEmpty(relativeDir) && (relativeDir != AtomicCatalogPackStore.ContentDirectoryName ||
                        (File.GetAttributes(Path.Combine(world, relativeDir)) & FileAttributes.ReparsePoint) != 0)) return false;
                    string path = Path.Combine(world, dependency.Key);
                    if (!IsRegularCheckpointEntry(path)) return false;
                    using var file = File.OpenRead(path);
                    using var hash = SHA256.Create();
                    if (!string.Equals(IdentityCrypto.ToHex(hash.ComputeHash(file)), dependency.Value, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        // All four recovery pointers are copied. Include a pinned file used only by an older
        // still-readable cut, but never a loose catalog or a merely staged revision.
        internal static Dictionary<string, string> RollbackCatalogFiles(string root, WorldDatabase selected, GenerationManifest cut,
            out string recoveryPointers)
        {
            var files = PinnedCatalogFiles(selected);
            if (!CatalogFilesMatch(root, files))
                throw new IOException("Cannot verify the pinned checkpoint dependencies before upgrade.");
            var verifiedCuts = new Dictionary<string, bool>(StringComparer.Ordinal) { [cut.DurableFingerprint()] = true };
            var pointers = new List<string>(4);

            bool AddValidFallback(string path, string fingerprint)
            {
                if (!TryLoadFromManifestPointerCore(root, path, out var past, out _, out var verified,
                        allowPointerBackup: false, enforceOfflineBounds: false) ||
                    verified.DurableFingerprint() != fingerprint || verified.WorldId != cut.WorldId ||
                    past.WorldEpoch != selected.WorldEpoch ||
                    (!string.IsNullOrEmpty(cut.TemplateSha256) && !TemplateMatches(verified, cut.TemplateSha256))) return false;
                try
                {
                    AtomicCatalogCheckpoint.VerifyPacks(root, past);
                    var other = PinnedCatalogFiles(past);
                    if (!CatalogFilesMatch(root, other)) return false;
                    foreach (var pair in other) files[pair.Key] = pair.Value;
                    return true;
                }
                catch (InvalidDataException) { return false; } // Already invalid in the source.
            }
            foreach (var name in new[] { "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak" })
            {
                string path = Path.Combine(root, name);
                if (!IsRegularCheckpointEntry(path) || !TryReadManifestFile(path, out var probe)) continue;
                string fingerprint = probe.DurableFingerprint();
                if (!verifiedCuts.TryGetValue(fingerprint, out bool valid))
                    verifiedCuts[fingerprint] = valid = AddValidFallback(path, fingerprint);
                if (valid) pointers.Add(name + " " + fingerprint);
            }
            recoveryPointers = string.Join("\n", pointers);
            return files;
        }
    }
}
