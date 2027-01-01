using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    // A transferable backup is a bounded single-checkpoint ZIP. An ordinary local
    // checkpoint may be larger; never advertise it as a restorable backup or rotate
    // recovery points if its archive would fail these same restore bounds.
    internal static class WorldBackupArchiveContract
    {
        private const int MaxMarkerBytes = 1024;

        internal static void RequireEntryCount(int count)
        {
            if (count < 7 || count > 11 + AtomicCatalogCheckpoint.MaxReferences)
                throw new InvalidDataException("This is not a single-checkpoint server backup.");
        }

        internal static void RequireEntrySize(string name, long length)
        {
            long limit = name == "current.manifest" ? CheckpointWriter.MaxOfflineManifestBytes :
                name == CheckpointWriter.DurableCommandArchiveMarker ? MaxMarkerBytes : CheckpointWriter.MaxOfflineComponentBytes;
            if (length <= 0 || length > limit)
                throw new InvalidDataException("Backup entry " + name + " has " + length +
                    " bytes; restore supports 1 to " + limit + " bytes.");
        }

        internal static Dictionary<string, ZipArchiveEntry> ReadEntryTable(ZipArchive zip)
        {
            RequireEntryCount(zip.Entries.Count);
            var rows = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var e in zip.Entries)
            {
                RequireEntrySize(e.FullName, e.Length);
                int unixType = (e.ExternalAttributes >> 16) & 0xF000;
                if (unixType == 0xA000 || !rows.TryAdd(e.FullName, e))
                    throw new InvalidDataException("Invalid or duplicate backup entry.");
            }
            return rows;
        }

        internal sealed class RecoveryPoint
        {
            internal GenerationManifest Manifest;
            internal string Prefix, Template;
            internal byte[] PointerBytes;
            internal Dictionary<string, ZipArchiveEntry> Entries;
            internal AtomicCatalogCheckpoint Atomic;
        }

        internal const string OwnerPrefix = "SailwindCoop.Server:backup:v1:";
        internal static string Owner(string worldId) => OwnerPrefix +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(worldId))) + ":";

        // Rotation and restore must agree on completeness before either treats an
        // archive as a recovery point. Hashes alone cannot identify omitted files.
        internal static RecoveryPoint ReadRecoveryPoint(ZipArchive zip)
        {
            var rows = ReadEntryTable(zip);
            var manifest = ReadManifest(rows, out var pointerBytes);
            string prefix = "generations/" + manifest.Generation.ToString("D6", CultureInfo.InvariantCulture) + "/";
            string template = rows.ContainsKey(CheckpointWriter.Pro6TemplateName)
                ? CheckpointWriter.Pro6TemplateName : "template.save";
            var required = new HashSet<string>(StringComparer.Ordinal)
            {
                "current.manifest", template, prefix + "manifest.json", prefix + "world-state.bin",
                prefix + "profiles.bin", prefix + "markets.bin", prefix + "sidecars/sidecars.pack",
            };
            if (required.Any(name => !rows.ContainsKey(name)) ||
                rows[prefix + "manifest.json"].Length != pointerBytes.Length ||
                !ReadBytes(rows[prefix + "manifest.json"]).SequenceEqual(pointerBytes))
                throw new InvalidDataException("Unexpected, mismatched or missing backup entry.");
            var permitted = new HashSet<string>(required, StringComparer.Ordinal)
            {
                CheckpointWriter.DurableCommandArchiveMarker, WorldContentCatalog.FileName,
                CargoTradeCatalog.FileName, CargoCarrierFeeCatalog.FileName,
            };
            // Only the few pins are needed for ZIP verification, not the live mod
            // sidecar payloads. The same sidecar reader and size limits apply.
            byte[] sidecarPack = ReadBytes(rows[prefix + "sidecars/sidecars.pack"]);
            if (sidecarPack.Length < 4)
                throw new InvalidDataException("Missing or truncated backup sidecars.");
            var sidecars = CheckpointWriter.ReadVerifiedSidecarPack(sidecarPack, manifest, key =>
                key == AtomicCatalogCheckpoint.SidecarKey || key == WorldContentCatalog.PinKey ||
                key == CargoTradeCatalog.PinKey || key == CargoCarrierFeeCatalog.PinKey ||
                key == DurableWorldLayout.FeatureSidecar);
            var atomic = AtomicCatalogCheckpoint.Read(manifest.RequiredDurableFeatures, sidecars);
            if (atomic != null)
                foreach (var reference in atomic.References)
                {
                    if (!rows.TryGetValue(reference.RelativePath, out var entry) ||
                        entry.Length > AtomicCatalogManifestV1.MaxEncodedBytes)
                        throw new InvalidDataException("Missing or oversized checkpoint atomic catalog: " + reference.RelativePath);
                    permitted.Add(reference.RelativePath);
                }
            if (rows.Keys.Any(name => !permitted.Contains(name)))
                throw new InvalidDataException("Unexpected backup entry.");
            if (rows.TryGetValue(CheckpointWriter.DurableCommandArchiveMarker, out var marker))
            {
                var features = DurableWorldLayout.Decode(ReadBytes(marker));
                AdminLabFence.RequireOrdinary(features);
                var packedFeatures = sidecars.TryGetValue(DurableWorldLayout.FeatureSidecar, out var packed)
                    ? DurableWorldLayout.Decode(packed) : DurableWorldFeatures.None;
                if (manifest.SchemaVersion != WorldDatabase.DurableCommandSchemaVersion ||
                    packedFeatures != manifest.RequiredDurableFeatures ||
                    !DurableWorldLayout.MarkerCovers(features, manifest.RequiredDurableFeatures))
                    throw new InvalidDataException("Backup marker does not cover its checkpoint layout.");
            }
            else if (manifest.SchemaVersion == WorldDatabase.DurableCommandSchemaVersion ||
                manifest.RequiredDurableFeatures != DurableWorldFeatures.None)
                throw new InvalidDataException("Missing durable backup marker.");

            VerifyHash(rows[template], manifest.TemplateSha256);
            VerifyHash(rows[prefix + "world-state.bin"], manifest.WorldStateSha256, manifest);
            VerifyHash(rows[prefix + "profiles.bin"], manifest.ProfilesSha256);
            VerifyHash(rows[prefix + "markets.bin"], manifest.MarketsSha256);
            VerifyCatalog(rows, sidecars, WorldContentCatalog.PinKey, WorldContentCatalog.FileName, binary: true);
            VerifyCatalog(rows, sidecars, CargoTradeCatalog.PinKey, CargoTradeCatalog.FileName);
            VerifyCatalog(rows, sidecars, CargoCarrierFeeCatalog.PinKey, CargoCarrierFeeCatalog.FileName);
            if (atomic != null)
                foreach (var reference in atomic.References)
                    try
                    {
                        AtomicCatalogManifestV1.ReadPinnedForInspection(ReadBytes(rows[reference.RelativePath]), reference.Revision, reference.Pin);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new InvalidDataException("Backup checkpoint or layout verification failed: " + ex.Message, ex);
                    }
            return new RecoveryPoint
            {
                Manifest = manifest, Prefix = prefix, Template = template,
                PointerBytes = pointerBytes, Entries = rows, Atomic = atomic
            };
        }

        internal static GenerationManifest ReadManifest(Dictionary<string, ZipArchiveEntry> rows, out byte[] pointerBytes)
        {
            if (!rows.TryGetValue("current.manifest", out var pointer))
                throw new InvalidDataException("Invalid backup manifest.");
            pointerBytes = ReadBytes(pointer);
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(pointerBytes,
                    new System.Text.Json.JsonDocumentOptions { MaxDepth = 2 });
                if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    json.RootElement.EnumerateObject().Any(p => p.Value.ValueKind ==
                        System.Text.Json.JsonValueKind.Object || p.Value.ValueKind == System.Text.Json.JsonValueKind.Array))
                    throw new InvalidDataException("Invalid backup manifest shape.");
            }
            catch (System.Text.Json.JsonException ex) { throw new InvalidDataException("Invalid backup manifest JSON.", ex); }
            var manifest = GenerationManifest.FromJson(Encoding.UTF8.GetString(pointerBytes));
            if (manifest == null || manifest.Generation <= 0 || string.IsNullOrWhiteSpace(manifest.WorldId))
                throw new InvalidDataException("Invalid backup checkpoint identity.");
            AdminLabFence.RequireOrdinary(manifest.RequiredDurableFeatures);
            if (!IsSha256(manifest.WorldStateSha256) || !IsSha256(manifest.ProfilesSha256) ||
                !IsSha256(manifest.MarketsSha256) || !IsSha256(manifest.SidecarsSha256) ||
                !IsSha256(manifest.TemplateSha256))
                throw new InvalidDataException("Backup manifest is missing a valid checkpoint checksum.");
            return manifest;
        }

        private static bool IsSha256(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

        private static byte[] ReadBytes(ZipArchiveEntry entry)
        {
            var bytes = new byte[checked((int)entry.Length)];
            using var stream = entry.Open();
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Oversized backup entry: " + entry.FullName);
            return bytes;
        }

        private static void VerifyHash(ZipArchiveEntry entry, string expected, GenerationManifest worldState = null)
        {
            using var stream = entry.Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long remaining = entry.Length;
            if (worldState != null)
                remaining -= CheckWorldHeader(stream, hash, remaining, worldState);
            while (remaining > 0)
            {
                int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (n == 0) throw new InvalidDataException("Truncated backup entry: " + entry.FullName);
                hash.AppendData(buffer, 0, n);
                remaining -= n;
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException("Oversized backup entry: " + entry.FullName);
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup checksum mismatch: " + entry.FullName);
        }

        // Check the cut identity with the same bytes we hash. Bound the binary
        // string by the already-bounded manifest instead of trusting a length
        // from the world-state header. Full semantic loading still happens in
        // offline restore; no on-disk extraction is needed for routine retention.
        private static int CheckWorldHeader(Stream input, IncrementalHash hash, long length, GenerationManifest manifest)
        {
            byte[] expectedId;
            using (var buffer = new MemoryStream())
            {
                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
                    writer.Write(manifest.WorldId);
                expectedId = buffer.ToArray();
            }
            // magic + schema + binary WorldId + tick + day + timeOfDay + op id
            int headerLength = 32 + expectedId.Length;
            if (length < headerLength) throw new InvalidDataException("Truncated backup world-state header.");
            var header = new byte[headerLength];
            input.ReadExactly(header);
            hash.AppendData(header);
            using var reader = new BinaryReader(new MemoryStream(header, writable: false), Encoding.UTF8);
            uint magic = reader.ReadUInt32();
            int schema = reader.ReadInt32();
            if (magic < 0x57535431u || magic > 0x57535438u)
                throw new InvalidDataException("Invalid backup world-state magic.");
            int version = (int)(magic - 0x57535430u);
            // WST1–6 may carry an older internal schema stamp. Restore uses
            // the magic version; modern WST7/8 additionally require equality.
            if (version != manifest.SchemaVersion || (version >= 7 && schema != version) ||
                !reader.ReadBytes(expectedId.Length).SequenceEqual(expectedId) ||
                reader.ReadInt64() != manifest.ServerTick)
                throw new InvalidDataException("Backup checkpoint or layout verification failed: world-state identity mismatch.");
            reader.ReadInt32(); // game day
            reader.ReadSingle(); // time of day
            if (reader.ReadUInt64() != manifest.LastOperationId)
                throw new InvalidDataException("Backup checkpoint or layout verification failed: world-state operation mismatch.");
            return headerLength;
        }

        private static void VerifyCatalog(Dictionary<string, ZipArchiveEntry> rows, Dictionary<string, byte[]> sidecars,
            string key, string file, bool binary = false)
        {
            bool exists = rows.TryGetValue(file, out var entry);
            if (!sidecars.TryGetValue(key, out var pin))
            {
                if (exists) throw new InvalidDataException("Unexpected unpinned catalog: " + file);
                return;
            }
            if (!exists || pin == null || pin.Length != (binary ? 32 : 64))
                throw new InvalidDataException("Missing or invalid checkpoint catalog: " + file);
            VerifyHash(entry, binary ? Convert.ToHexString(pin) : Encoding.ASCII.GetString(pin));
        }
    }
}
