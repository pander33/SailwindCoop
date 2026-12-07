using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed class GenerationManifest
    {
        public string WorldId = "";
        public int SchemaVersion = WorldDatabase.CurrentSchemaVersion;
        public long Generation;
        public long ServerTick;
        public ulong LastOperationId;
        public string WorldStateSha256 = "";
        public string ProfilesSha256 = "";
        public string MarketsSha256 = "";
        public string TemplateSha256 = "";

        public string ToJson()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "WorldId", WorldId ?? "" },
                { "SchemaVersion", SchemaVersion },
                { "Generation", Generation },
                { "ServerTick", ServerTick },
                { "LastOperationId", LastOperationId.ToString(CultureInfo.InvariantCulture) },
                { "WorldStateSha256", WorldStateSha256 ?? "" },
                { "ProfilesSha256", ProfilesSha256 ?? "" },
                { "MarketsSha256", MarketsSha256 ?? "" },
                { "TemplateSha256", TemplateSha256 ?? "" },
            };
            return SimpleJson.SerializeObject(dict);
        }

        public static GenerationManifest FromJson(string json)
        {
            var map = SimpleJson.ParseObject(json);
            var m = new GenerationManifest();
            m.WorldId = SimpleJson.GetString(map, "WorldId", "");
            m.SchemaVersion = SimpleJson.GetInt(map, "SchemaVersion", WorldDatabase.CurrentSchemaVersion);
            m.Generation = SimpleJson.GetLong(map, "Generation", 0L);
            m.ServerTick = SimpleJson.GetLong(map, "ServerTick", 0L);
            string opStr = SimpleJson.GetString(map, "LastOperationId", "0");
            ulong.TryParse(opStr, NumberStyles.None, CultureInfo.InvariantCulture, out m.LastOperationId);
            m.WorldStateSha256 = SimpleJson.GetString(map, "WorldStateSha256", "");
            m.ProfilesSha256 = SimpleJson.GetString(map, "ProfilesSha256", "");
            m.MarketsSha256 = SimpleJson.GetString(map, "MarketsSha256", "");
            m.TemplateSha256 = SimpleJson.GetString(map, "TemplateSha256", "");
            return m;
        }
    }

    public sealed class CheckpointWriter : IDisposable
    {
        private readonly string _worldDir;
        private readonly string _generationsDir;
        private readonly string _currentManifestPath;
        private readonly string _previousManifestPath;
        private FileStream _lockStream;
        private long _nextGeneration = 1;
        private byte[] _templateBytes = Array.Empty<byte>();
        private string _templateSha256 = "";
        private bool _disposed;

        public string TemplateSha256 => _templateSha256;
        public byte[] TemplateBytes => _templateBytes;
        public long CurrentGeneration => _nextGeneration - 1;
        public bool LoadedFromPreviousFallback { get; private set; }

        public CheckpointWriter(string worldDir)
        {
            if (string.IsNullOrWhiteSpace(worldDir))
                throw new ArgumentException("World directory must not be empty.", nameof(worldDir));

            _worldDir = worldDir;
            _generationsDir = Path.Combine(_worldDir, "generations");
            _currentManifestPath = Path.Combine(_worldDir, "current.manifest");
            _previousManifestPath = Path.Combine(_worldDir, "previous.manifest");
            Directory.CreateDirectory(_worldDir);
            Directory.CreateDirectory(_generationsDir);
        }

        public void AcquireWorldLock()
        {
            if (_lockStream != null) return;
            string lockPath = Path.Combine(_worldDir, "world.lock");
            _lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            _lockStream.SetLength(0);
            byte[] marker = Encoding.UTF8.GetBytes("pid=" + System.Diagnostics.Process.GetCurrentProcess().Id +
                ";utc=" + DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) + Environment.NewLine);
            _lockStream.Write(marker, 0, marker.Length);
            _lockStream.Flush(true);
        }

        public void EnsureTemplate(byte[] initialBytes = null)
        {
            string templatePath = Path.Combine(_worldDir, "template.save");
            if (!File.Exists(templatePath))
            {
                byte[] seed = initialBytes ?? Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n");
                WriteFileDurable(templatePath, seed);
            }
            _templateBytes = File.ReadAllBytes(templatePath);
            _templateSha256 = ComputeSha256Hex(_templateBytes);
        }

        public GenerationManifest WriteCheckpoint(WorldDatabase snapshot, IReadOnlyList<OperationReceiptRecord> receipts)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CheckpointWriter));
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (string.IsNullOrEmpty(_templateSha256)) EnsureTemplate();

            long gen = Math.Max(1, _nextGeneration);
            string genFolderName = gen.ToString("D6", CultureInfo.InvariantCulture);
            string genDir = Path.Combine(_generationsDir, genFolderName);
            while (Directory.Exists(genDir))
            {
                gen++;
                genFolderName = gen.ToString("D6", CultureInfo.InvariantCulture);
                genDir = Path.Combine(_generationsDir, genFolderName);
            }
            Directory.CreateDirectory(genDir);
            string sidecarDir = Path.Combine(genDir, "sidecars");
            Directory.CreateDirectory(sidecarDir);

            byte[] worldBytes = snapshot.SerializeWorldState();
            byte[] profilesBytes = snapshot.SerializeProfiles(receipts);
            byte[] marketsBytes = snapshot.SerializeMarkets();

            WriteFileDurable(Path.Combine(genDir, "world-state.bin"), worldBytes);
            WriteFileDurable(Path.Combine(genDir, "profiles.bin"), profilesBytes);
            WriteFileDurable(Path.Combine(genDir, "markets.bin"), marketsBytes);

            foreach (var kv in snapshot.Sidecars)
            {
                string safeName = SanitizeFileName(kv.Key) + ".bin";
                WriteFileDurable(Path.Combine(sidecarDir, safeName), kv.Value ?? Array.Empty<byte>());
            }

            var manifest = new GenerationManifest
            {
                WorldId = snapshot.WorldId,
                SchemaVersion = snapshot.SchemaVersion,
                Generation = gen,
                ServerTick = snapshot.ServerTick,
                LastOperationId = snapshot.LastOperationId,
                WorldStateSha256 = ComputeSha256Hex(worldBytes),
                ProfilesSha256 = ComputeSha256Hex(profilesBytes),
                MarketsSha256 = ComputeSha256Hex(marketsBytes),
                TemplateSha256 = _templateSha256,
            };

            string json = manifest.ToJson();
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            WriteFileDurable(Path.Combine(genDir, "manifest.json"), jsonBytes);

            // Preserve the last validated pointer before switching current.manifest.
            if (File.Exists(_currentManifestPath))
            {
                try
                {
                    byte[] prevBytes = File.ReadAllBytes(_currentManifestPath);
                    GenerationManifest prevCheck = GenerationManifest.FromJson(Encoding.UTF8.GetString(prevBytes));
                    if (prevCheck.Generation > 0)
                        AtomicSaveFile.Write(_previousManifestPath, s => s.Write(prevBytes, 0, prevBytes.Length), preserveBackup: true);
                }
                catch
                {
                    // Previous manifest pointer keeps whatever good generation already existed.
                }
            }

            AtomicSaveFile.Write(_currentManifestPath, s => s.Write(jsonBytes, 0, jsonBytes.Length), preserveBackup: true);
            _nextGeneration = gen + 1;
            return manifest;
        }

        public bool TryLoadLatestValid(
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest loadedManifest)
        {
            db = null;
            receipts = new List<OperationReceiptRecord>();
            loadedManifest = null;
            LoadedFromPreviousFallback = false;

            if (TryLoadFromManifestPointer(_currentManifestPath, out db, out receipts, out loadedManifest))
            {
                _nextGeneration = loadedManifest.Generation + 1;
                return true;
            }

            if (TryLoadFromManifestPointer(_previousManifestPath, out db, out receipts, out loadedManifest))
            {
                LoadedFromPreviousFallback = true;
                _nextGeneration = loadedManifest.Generation + 1;
                return true;
            }

            return false;
        }

        private bool TryLoadFromManifestPointer(
            string pointerPath,
            out WorldDatabase db,
            out List<OperationReceiptRecord> receipts,
            out GenerationManifest manifest)
        {
            db = null;
            receipts = new List<OperationReceiptRecord>();
            manifest = null;
            if (!File.Exists(pointerPath) && !File.Exists(pointerPath + ".bak"))
                return false;

            try
            {
                manifest = AtomicSaveFile.Read(pointerPath, s =>
                {
                    using (var r = new StreamReader(s, Encoding.UTF8))
                        return GenerationManifest.FromJson(r.ReadToEnd());
                }, out _);

                if (manifest == null || manifest.Generation <= 0) return false;
                string genDir = Path.Combine(_generationsDir, manifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
                string worldPath = Path.Combine(genDir, "world-state.bin");
                string profilesPath = Path.Combine(genDir, "profiles.bin");
                string marketsPath = Path.Combine(genDir, "markets.bin");
                if (!File.Exists(worldPath) || !File.Exists(profilesPath) || !File.Exists(marketsPath))
                    return false;

                byte[] worldBytes = File.ReadAllBytes(worldPath);
                byte[] profilesBytes = File.ReadAllBytes(profilesPath);
                byte[] marketsBytes = File.ReadAllBytes(marketsPath);

                if (!string.Equals(ComputeSha256Hex(worldBytes), manifest.WorldStateSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ComputeSha256Hex(profilesBytes), manifest.ProfilesSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ComputeSha256Hex(marketsBytes), manifest.MarketsSha256, StringComparison.OrdinalIgnoreCase))
                    return false;

                var loaded = new WorldDatabase();
                loaded.LoadWorldState(worldBytes);
                receipts = loaded.LoadProfiles(profilesBytes);
                loaded.LoadMarkets(marketsBytes);
                db = loaded;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void WriteFileDurable(string path, byte[] bytes)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(data ?? Array.Empty<byte>());
                return IdentityCrypto.ToHex(digest);
            }
        }

        private static string SanitizeFileName(string key)
        {
            if (string.IsNullOrEmpty(key)) return "sidecar";
            var sb = new StringBuilder(key.Length);
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_lockStream != null)
            {
                try { _lockStream.Dispose(); } catch { }
                _lockStream = null;
            }
        }
    }
}
