using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>Host side of one mod file transfer: streams the file in manifest-sized chunks with
    /// adaptive block-level Deflate compression (auto-falling back to raw on incompressible data).</summary>
    public sealed class ModUpload : IDisposable
    {
        private const int MinCompressBytes = 512;
        private const int FrameHeaderBytes = 8;
        private const int MaxBlocksPerChunk = 4;

        private static readonly HashSet<string> IncompressibleExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".gif",
            ".ogg", ".mp3", ".flac", ".aac", ".m4a",
            ".zip", ".gz", ".7z", ".rar", ".xz", ".bz2",
            ".mp4", ".webm", ".mkv",
        };

        public readonly ushort Mod;
        public readonly ushort File;
        public readonly ushort TransferId;
        public ModFileEncoding Encoding { get; private set; }
        public int ChunksSent { get; private set; }
        public int RawBytesRead => _rawRead;

        private FileStream _stream;
        private readonly int _rawSize;
        private int _rawRead;
        private byte[] _outBuf = Array.Empty<byte>();
        private int _outPos;
        private int _outLen;
        private byte[] _readBuf;
        private MemoryStream _compressBuf;

        /// <summary>Open the file only if it still fits the advertised transfer length.</summary>
        public ModUpload(string path, ModListFile file, ushort mod, ushort fileIndex, ushort transferId = 0)
        {
            Mod = mod;
            File = fileIndex;
            TransferId = transferId;
            _rawSize = file.Size;
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                if (_stream.Length != _rawSize)
                    throw new InvalidDataException("file size changed since the manifest was built");

                if (_rawSize == 0)
                {
                    Encoding = ModFileEncoding.Raw;
                    CloseStream();
                    return;
                }

                string ext = Path.GetExtension(file.Path ?? "");
                if (_rawSize <= MinCompressBytes || (!string.IsNullOrEmpty(ext) && IncompressibleExtensions.Contains(ext)))
                {
                    Encoding = ModFileEncoding.Raw;
                    return;
                }

                // Probe the first block (up to 256 KB): use FramedDeflate only when it saves >= 5%.
                int firstBlockLen = Math.Min(ModLimits.FrameBlockBytes, _rawSize);
                _readBuf = new byte[firstBlockLen];
                ReadExact(_readBuf, firstBlockLen);
                _compressBuf = new MemoryStream(firstBlockLen);
                int compressedLen = CompressBlock(_readBuf, firstBlockLen, _compressBuf);
                if (compressedLen > 0 && compressedLen <= (firstBlockLen * 95L) / 100L)
                {
                    Encoding = ModFileEncoding.FramedDeflate;
                    AppendFrame(_compressBuf.GetBuffer(), compressedLen, firstBlockLen);
                }
                else
                {
                    Encoding = ModFileEncoding.Raw;
                    AppendRaw(_readBuf, firstBlockLen);
                    _compressBuf.Dispose();
                    _compressBuf = null;
                    _readBuf = null;
                }

                if (_rawRead >= _rawSize)
                    CloseStream();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool Done => _outPos >= _outLen && _rawRead >= _rawSize;

        public byte[] NextChunk(out int index)
        {
            if (Done) throw new InvalidOperationException("mod upload is already complete");
            index = ChunksSent++;

            if (Encoding == ModFileEncoding.Raw && _outPos >= _outLen)
            {
                int remaining = _rawSize - _rawRead;
                int size = Math.Min(ModLimits.ChunkSize, remaining);
                var direct = new byte[size];
                ReadExact(direct, size);
                if (_rawRead >= _rawSize) CloseStream();
                return direct;
            }

            // Fill enough output bytes so normal non-final chunks are full ChunkSize,
            // while capping blocks per call so pathological all-zero files cannot blow past
            // the server's per-tick raw-byte budget in a single NextChunk call.
            int blocksFilled = 0;
            while (_outLen - _outPos < ModLimits.ChunkSize && _rawRead < _rawSize && blocksFilled < MaxBlocksPerChunk)
            {
                FillNextBlock();
                blocksFilled++;
            }

            int available = _outLen - _outPos;
            int take = Math.Min(ModLimits.ChunkSize, available);
            var data = new byte[take];
            Buffer.BlockCopy(_outBuf, _outPos, data, 0, take);
            _outPos += take;
            if (_outPos >= _outLen)
            {
                _outPos = 0;
                _outLen = 0;
                if (Encoding == ModFileEncoding.Raw)
                    _outBuf = Array.Empty<byte>();
            }
            return data;
        }

        private void FillNextBlock()
        {
            CompactOutBuffer();
            int remaining = _rawSize - _rawRead;
            if (remaining <= 0)
            {
                CloseStream();
                return;
            }

            if (Encoding == ModFileEncoding.Raw)
            {
                int toRead = Math.Min(ModLimits.ChunkSize, remaining);
                EnsureOutCapacity(toRead);
                ReadExact(_outBuf, _outLen, toRead);
                _outLen += toRead;
                if (_rawRead >= _rawSize) CloseStream();
                return;
            }

            int blockLen = Math.Min(ModLimits.FrameBlockBytes, remaining);
            if (_readBuf == null || _readBuf.Length < blockLen)
                _readBuf = new byte[blockLen];
            ReadExact(_readBuf, blockLen);
            if (_compressBuf == null)
                _compressBuf = new MemoryStream(blockLen);
            int compressedLen = CompressBlock(_readBuf, blockLen, _compressBuf);
            if (compressedLen > 0 && compressedLen <= (blockLen * 95L) / 100L)
                AppendFrame(_compressBuf.GetBuffer(), compressedLen, blockLen);
            else
                AppendFrame(_readBuf, 0, blockLen);

            if (_rawRead >= _rawSize)
                CloseStream();
        }

        private static int CompressBlock(byte[] raw, int rawLen, MemoryStream scratch)
        {
            scratch.SetLength(0);
            scratch.Position = 0;
            using (var deflate = new DeflateStream(scratch, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(raw, 0, rawLen);
            return (int)scratch.Length;
        }

        private void AppendFrame(byte[] payload, int compressedLen, int rawLen)
        {
            int payloadLen = compressedLen == 0 ? rawLen : compressedLen;
            EnsureOutCapacity(FrameHeaderBytes + payloadLen);
            WriteInt32LE(_outBuf, _outLen, compressedLen);
            WriteInt32LE(_outBuf, _outLen + 4, rawLen);
            Buffer.BlockCopy(payload, 0, _outBuf, _outLen + FrameHeaderBytes, payloadLen);
            _outLen += FrameHeaderBytes + payloadLen;
        }

        private void AppendRaw(byte[] raw, int rawLen)
        {
            EnsureOutCapacity(rawLen);
            Buffer.BlockCopy(raw, 0, _outBuf, _outLen, rawLen);
            _outLen += rawLen;
        }

        private void CompactOutBuffer()
        {
            if (_outPos == 0) return;
            int tail = _outLen - _outPos;
            if (tail > 0)
                Buffer.BlockCopy(_outBuf, _outPos, _outBuf, 0, tail);
            _outPos = 0;
            _outLen = tail;
        }

        private void EnsureOutCapacity(int additional)
        {
            int needed = _outLen + additional;
            if (_outBuf.Length >= needed) return;
            int newSize = Math.Max(needed, _outBuf.Length == 0 ? Math.Max(ModLimits.ChunkSize, needed) : _outBuf.Length * 2);
            var resized = new byte[newSize];
            if (_outLen > 0)
                Buffer.BlockCopy(_outBuf, 0, resized, 0, _outLen);
            _outBuf = resized;
        }

        private void ReadExact(byte[] dst, int count) => ReadExact(dst, 0, count);

        private void ReadExact(byte[] dst, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = _stream.Read(dst, offset + read, count - read);
                if (n <= 0) throw new EndOfStreamException("mod file ended early");
                read += n;
            }
            _rawRead += count;
        }

        private static void WriteInt32LE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)value;
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
        }

        private void CloseStream()
        {
            if (_stream != null) { _stream.Dispose(); _stream = null; }
            if (_compressBuf != null) { _compressBuf.Dispose(); _compressBuf = null; }
            _readBuf = null;
        }

        public void Dispose() => CloseStream();
    }

    /// <summary>One mod to download: either a fresh install (<see cref="IsUpdate"/> false) or an
    /// in-place replacement of an already-loaded differing mod (<see cref="IsUpdate"/> true).</summary>
    public sealed class ModDownloadPlan
    {
        public int Index;
        public ModEntry Entry;
        public bool IsUpdate;
        /// <summary>Existing file or folder inside <c>BepInEx/plugins</c> being replaced (updates only).</summary>
        public string ReplacePath;
        /// <summary>Final destination path inside <c>BepInEx/plugins</c> (updates only; null uses Missing rules).</summary>
        public string TargetPath;
    }

    /// <summary>
    /// Resolves whether a differing mod (<see cref="ModDiffKind.Different"/>) can be safely updated
    /// in place without touching unrelated plugins or <c>SailwindCoop</c> itself.
    /// </summary>
    public static class ModUpdateResolver
    {
        public static bool TryResolveUpdateTarget(
            ModDiff diff,
            string pluginsRoot,
            IList<LoadedPlugin> localPlugins,
            ICollection<string> excludedGuids,
            out ModDownloadPlan plan,
            out string problem)
#if !HEADLESS_SERVER
            => TryResolveUpdateTarget(diff, pluginsRoot, localPlugins, excludedGuids,
                ModSessionFilter.ActiveSuppressedPluginPaths(), out plan, out problem);

        internal static bool TryResolveUpdateTarget(
            ModDiff diff,
            string pluginsRoot,
            IList<LoadedPlugin> localPlugins,
            ICollection<string> excludedGuids,
            IEnumerable<ModSessionFilter.SuppressedPluginLocation> suppressedPlugins,
            out ModDownloadPlan plan,
            out string problem)
#endif
        {
            plan = null;
            problem = null;

            if (diff == null || diff.Entry == null || diff.Kind != ModDiffKind.Different)
            {
                problem = "not a differing mod";
                return false;
            }
            ModEntry entry = diff.Entry;
            if (!entry.Complete || entry.Files == null || entry.Files.Length == 0)
            {
                problem = "host does not offer complete files";
                return false;
            }
            string pathProblem = ModPathRules.Validate(entry);
            if (pathProblem != null)
            {
                problem = pathProblem;
                return false;
            }
            string fixedShapeProblem = ModCatalog.FixedFolderProblem(entry, null);
            if (fixedShapeProblem != null)
            {
                problem = fixedShapeProblem;
                return false;
            }
            if (string.IsNullOrEmpty(pluginsRoot) || localPlugins == null || entry.Plugins == null || entry.Plugins.Length == 0)
            {
                problem = "cannot locate local installation";
                return false;
            }

            var entryGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entry.Plugins.Length; i++)
            {
                string g = entry.Plugins[i]?.Guid;
                if (string.IsNullOrEmpty(g)) continue;
                if (ContainsGuid(excludedGuids, g))
                {
                    problem = "excluded plugin cannot be updated";
                    return false;
                }
                if (string.Equals(g, ModCatalog.ShatteredSeasGuid, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(pluginsRoot, "ClipperSaveCleaner.dll")))
                {
                    problem = "remove ClipperSaveCleaner.dll first";
                    return false;
                }
                entryGuids.Add(g);
            }
            if (entryGuids.Count == 0)
            {
                problem = "mod has no plugin GUIDs";
                return false;
            }

            string localFolder = null;
            string localRelative = null;
            string localUnitKey = null;
            int matchedCount = 0;

            for (int i = 0; i < localPlugins.Count; i++)
            {
                LoadedPlugin lp = localPlugins[i];
                if (lp == null || string.IsNullOrEmpty(lp.Guid) || !entryGuids.Contains(lp.Guid))
                    continue;
                if (!ModCatalog.TryUnit(pluginsRoot, lp.Location, out string folder, out string rel))
                {
                    problem = "installed outside BepInEx/plugins";
                    return false;
                }
                string key = folder.Length > 0 ? folder + "/" : rel;
                if (localUnitKey == null)
                {
                    localUnitKey = key;
                    localFolder = folder;
                    localRelative = rel;
                }
                else if (!string.Equals(localUnitKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    problem = "installed across multiple locations";
                    return false;
                }
                matchedCount++;
            }

            if (matchedCount == 0 || localUnitKey == null)
            {
                problem = "could not match local plugin files";
                return false;
            }

            bool localIsFolder = !string.IsNullOrEmpty(localFolder);
            // Never overwrite a folder or multi-plugin DLL that also holds an unrelated or excluded loaded plugin.
            for (int i = 0; i < localPlugins.Count; i++)
            {
                LoadedPlugin lp = localPlugins[i];
                if (lp == null || string.IsNullOrEmpty(lp.Location)) continue;
                if (!ModCatalog.TryUnit(pluginsRoot, lp.Location, out string f, out string r)) continue;
                string k = f.Length > 0 ? f + "/" : r;
                if (!string.Equals(k, localUnitKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(lp.Guid) || !entryGuids.Contains(lp.Guid) || ContainsGuid(excludedGuids, lp.Guid))
                {
                    problem = localIsFolder
                        ? "folder '" + localFolder + "' also contains another plugin"
                        : "file '" + localRelative + "' also contains another plugin";
                    return false;
                }
            }

#if !HEADLESS_SERVER
            // Never overwrite a folder or multi-plugin DLL that also holds a temporarily suppressed plugin.
            if (suppressedPlugins != null)
            {
                foreach (ModSessionFilter.SuppressedPluginLocation sp in suppressedPlugins)
                {
                    if (sp == null || string.IsNullOrEmpty(sp.FullPath)) continue;
                    if (!ModCatalog.TryUnit(pluginsRoot, sp.FullPath, out string f, out string r)) continue;
                    string k = f.Length > 0 ? f + "/" : r;
                    if (!string.Equals(k, localUnitKey, StringComparison.OrdinalIgnoreCase)) continue;
                    problem = localIsFolder
                        ? "folder '" + localFolder + "' also contains a temporarily suppressed plugin (" + sp.Guid + ")"
                        : "file '" + localRelative + "' also contains a temporarily suppressed plugin (" + sp.Guid + ")";
                    return false;
                }
            }
#endif

            string replacePath;
            string targetPath;
            try
            {
                replacePath = localIsFolder
                    ? ModPathRules.Resolve(pluginsRoot, localFolder)
                    : ModPathRules.Resolve(pluginsRoot, localRelative);

                if (!string.IsNullOrEmpty(entry.Folder))
                {
                    bool requiresFixed = false;
                    for (int i = 0; i < entry.Plugins.Length; i++)
                    {
                        if (ModCatalog.TryFixedFolderPackage(entry.Plugins[i].Guid, out _, out _))
                        {
                            requiresFixed = true;
                            break;
                        }
                    }

                    string preferredTarget = ModPathRules.Resolve(pluginsRoot, entry.Folder);
                    if (requiresFixed)
                    {
                        targetPath = preferredTarget;
                    }
                    else if (localIsFolder)
                    {
                        targetPath = replacePath;
                    }
                    else
                    {
                        targetPath = preferredTarget;
                    }
                }
                else
                {
                    targetPath = ModPathRules.Resolve(pluginsRoot, entry.Files[0].Path);
                }
            }
            catch (Exception e)
            {
                problem = e.Message;
                return false;
            }

            bool sameLocation = string.Equals(targetPath, replacePath, StringComparison.OrdinalIgnoreCase);
            if (!sameLocation && (Directory.Exists(targetPath) || File.Exists(targetPath)))
            {
                problem = "destination '" + Path.GetFileName(targetPath) + "' is already occupied";
                return false;
            }

            if (ContainsBadTsvChars(replacePath) || ContainsBadTsvChars(targetPath))
            {
                problem = "unsupported path characters";
                return false;
            }

            plan = new ModDownloadPlan
            {
                Index = diff.Index,
                Entry = entry,
                IsUpdate = true,
                ReplacePath = replacePath,
                TargetPath = targetPath,
            };
            return true;
        }

        private static bool ContainsGuid(ICollection<string> list, string guid)
        {
            if (list == null || string.IsNullOrEmpty(guid)) return false;
            foreach (string item in list)
                if (string.Equals(item, guid, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool ContainsBadTsvChars(string s)
            => string.IsNullOrEmpty(s) || s.IndexOf('\t') >= 0 || s.IndexOf('\r') >= 0 || s.IndexOf('\n') >= 0;
    }

    /// <summary>
    /// Client side of a mod download. Files are written to a staging folder outside
    /// <c>BepInEx/plugins</c> (the loader scans that tree recursively, so a half-written DLL there
    /// would load on the next start), checked against the manifest's SHA-256 and size, and only then
    /// moved into place. For updates of already-loaded mods, an immediate atomic swap is attempted
    /// first; if the OS holds a file lock on the loaded DLL (Windows Mono), the verified files are
    /// moved to <c>pendingRoot</c> and swapped cleanly right after <c>Sailwind.exe</c> exits.
    /// </summary>
    public sealed class ModDownload : IDisposable
    {
        private sealed class PendingFile
        {
            public int PlanIndex;
            public ushort ModIndex;
            public ushort FileIndex;
            public ModListFile File;
        }

        private sealed class ActiveFile : IDisposable
        {
            public readonly ushort Mod;
            public readonly ushort File;
            public readonly ushort TransferId;
            public readonly ModListFile Expected;
            public FileStream Stream;
            public SHA256 Sha;
            public bool EncodingKnown;
            public ModFileEncoding Encoding;
            public bool EndReceived;
            public int ExpectedChunks;
            public int NextChunk;
            public int Received;
            public readonly Dictionary<int, byte[]> Reorder = new Dictionary<int, byte[]>();

            // FramedDeflate streaming state (bounded to <= FrameBlockBytes).
            public readonly byte[] HeaderBuf = new byte[8];
            public int HeaderPos;
            public int FrameCompLen;
            public int FrameRawLen;
            public int FrameNeed;
            public int FramePos;
            public byte[] FrameBuf;

            public ActiveFile(ushort mod, ushort file, ushort transferId, ModListFile expected, FileStream stream)
            {
                Mod = mod;
                File = file;
                TransferId = transferId;
                Expected = expected;
                Stream = stream;
                Sha = SHA256.Create();
            }

            public void Dispose()
            {
                if (Stream != null) { Stream.Dispose(); Stream = null; }
                if (Sha != null) { Sha.Dispose(); Sha = null; }
                Reorder.Clear();
                FrameBuf = null;
            }
        }

        private readonly string _staging;
        private readonly string _plugins;
        private readonly List<ModDownloadPlan> _plans = new List<ModDownloadPlan>();
        private readonly List<PendingFile> _pending = new List<PendingFile>();
        private readonly Dictionary<ushort, ActiveFile> _active = new Dictionary<ushort, ActiveFile>();
        private readonly List<ushort> _issuedTransferIds = new List<ushort>();
        private readonly ICollection<ushort> _retiredTransferIds;
        private readonly int _pipelineDepth;
        private readonly byte[] _eofProbe = new byte[1];
        private byte[] _sharedDecompressBuf;
        private int _pendingCursor;
        private ushort _nextTransferId;

        public long TotalBytes { get; private set; }
        public long ReceivedBytes { get; private set; }
        public long ReusedBytes { get; private set; }
        public int ReusedFileCount { get; private set; }
        public long WireBytesReceived { get; private set; }
        public int ModCount => _plans.Count;
        public int ActiveCount => _active.Count;
        public bool IsComplete => _pendingCursor >= _pending.Count && _active.Count == 0;
        public ushort NextTransferId => _nextTransferId;
        internal string StagingDirectory => _staging;
        /// <summary>True once <see cref="Commit"/> has moved at least one mod into the plugins folder.</summary>
        public bool AnyCommitted { get; private set; }

        /// <param name="staging">Emptied and recreated; must be on the same volume as the plugins.</param>
        /// <param name="wanted">Manifest index and entry of every missing mod to fetch.</param>
        public ModDownload(string staging, string pluginsRoot, IEnumerable<KeyValuePair<int, ModEntry>> wanted,
            ushort startTransferId = 1, int pipelineDepth = ModLimits.MaxPipelineFiles, ICollection<ushort> retiredTransferIds = null)
            : this(staging, pluginsRoot, WrapMissing(wanted), startTransferId, pipelineDepth, retiredTransferIds)
        {
        }

        /// <param name="staging">Emptied and recreated; must be on the same volume as the plugins.</param>
        /// <param name="plans">Download plans for missing and/or differing mods to install or update.</param>
        public ModDownload(string staging, string pluginsRoot, IEnumerable<ModDownloadPlan> plans,
            ushort startTransferId = 1, int pipelineDepth = ModLimits.MaxPipelineFiles, ICollection<ushort> retiredTransferIds = null)
        {
            _staging = staging;
            _plugins = pluginsRoot;
            _nextTransferId = startTransferId == 0 ? (ushort)1 : startTransferId;
            _pipelineDepth = Math.Max(1, Math.Min(ModLimits.MaxPipelineFiles, pipelineDepth));
            _retiredTransferIds = retiredTransferIds;

            foreach (ModDownloadPlan plan in plans)
            {
                if (plan == null || plan.Entry == null) throw new InvalidDataException("empty mod plan");
                ModEntry entry = plan.Entry;
                string problem = ModPathRules.Validate(entry);
                if (problem == null && !entry.Complete) problem = "not offered for download";
                if (problem == null && entry.Files.Length == 0) problem = "no files";
                if (problem == null)
                    problem = ModCatalog.FixedFolderProblem(entry, plan.IsUpdate ? null : _plugins);
                if (problem == null && plan.IsUpdate && (string.IsNullOrEmpty(plan.ReplacePath) || string.IsNullOrEmpty(plan.TargetPath)))
                    problem = "missing update target";
                if (problem != null) throw new InvalidDataException("mod '" + entry.DisplayName + "': " + problem);
                _plans.Add(plan);
            }
            if (Directory.Exists(_staging)) Directory.Delete(_staging, true);
            Directory.CreateDirectory(_staging);

            try
            {
                byte[] copyBuf = null;
                for (int p = 0; p < _plans.Count; p++)
                {
                    ModDownloadPlan plan = _plans[p];
                    ModEntry entry = plan.Entry;
                    for (int f = 0; f < entry.Files.Length; f++)
                    {
                        ModListFile file = entry.Files[f];
                        if (plan.IsUpdate && TryReuseLocalFile(plan, file, StageRoot(p), ref copyBuf))
                        {
                            ReusedBytes += file.Size;
                            ReusedFileCount++;
                            continue;
                        }
                        _pending.Add(new PendingFile
                        {
                            PlanIndex = p,
                            ModIndex = (ushort)plan.Index,
                            FileIndex = (ushort)f,
                            File = file,
                        });
                        TotalBytes += file.Size;
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static IEnumerable<ModDownloadPlan> WrapMissing(IEnumerable<KeyValuePair<int, ModEntry>> wanted)
        {
            foreach (var mod in wanted)
                yield return new ModDownloadPlan { Index = mod.Key, Entry = mod.Value, IsUpdate = false };
        }

        private static bool TryReuseLocalFile(ModDownloadPlan plan, ModListFile expected, string stageRoot, ref byte[] copyBuf)
        {
            if (plan == null || expected == null || string.IsNullOrEmpty(plan.ReplacePath))
                return false;

            string sourcePath;
            try
            {
                if (!string.IsNullOrEmpty(plan.Entry.Folder))
                {
                    if (!Directory.Exists(plan.ReplacePath)) return false;
                    if (HasReparsePoint(plan.ReplacePath)) return false;
                    sourcePath = ModPathRules.Resolve(plan.ReplacePath, expected.Path);
                    if (HasReparsePointBetween(plan.ReplacePath, sourcePath)) return false;
                }
                else
                {
                    sourcePath = plan.ReplacePath;
                    if (HasReparsePoint(sourcePath)) return false;
                }
                if (!File.Exists(sourcePath)) return false;
                if (new FileInfo(sourcePath).Length != expected.Size) return false;
            }
            catch
            {
                return false;
            }

            string destPath = ModPathRules.Resolve(stageRoot, expected.Path);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                if (copyBuf == null) copyBuf = new byte[64 * 1024];
                int copied = 0;
                byte[] hash;
                using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sha = SHA256.Create())
                {
                    while (true)
                    {
                        int n = src.Read(copyBuf, 0, copyBuf.Length);
                        if (n <= 0) break;
                        if ((long)copied + n > expected.Size)
                        {
                            copied = -1;
                            break;
                        }
                        dst.Write(copyBuf, 0, n);
                        sha.TransformBlock(copyBuf, 0, n, null, 0);
                        copied += n;
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    hash = sha.Hash;
                }

                if (copied == expected.Size && ModCatalog.Equal(hash, expected.Hash))
                    return true;
            }
            catch
            {
            }

            try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            return false;
        }

        private static bool HasReparsePoint(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path)) return false;
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch { return true; }
        }

        private static bool HasReparsePointBetween(string root, string target)
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string cur = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (!string.IsNullOrEmpty(cur))
            {
                if (HasReparsePoint(cur)) return true;
                if (string.Equals(cur, fullRoot, StringComparison.OrdinalIgnoreCase)) return false;
                string parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return true;
        }

        private ushort AllocTransferId()
        {
            if (_retiredTransferIds != null && _retiredTransferIds.Count >= 60000)
                _retiredTransferIds.Clear();
            for (int tries = 0; tries < 65535; tries++)
            {
                ushort id = _nextTransferId++;
                if (_nextTransferId == 0) _nextTransferId = 1;
                if (id != 0 && !_active.ContainsKey(id) &&
                    (_retiredTransferIds == null || !_retiredTransferIds.Contains(id)))
                    return id;
            }
            throw new InvalidOperationException("exhausted mod transfer identifiers");
        }

        /// <summary>Opens the next file to request up to the pipeline depth. Returns false when the
        /// pipeline is full or no more files remain to request.</summary>
        public bool TryNext(out ushort mod, out ushort file, out ushort transferId)
        {
            mod = 0; file = 0; transferId = 0;
            if (_active.Count >= _pipelineDepth || _pendingCursor >= _pending.Count)
                return false;

            PendingFile next = _pending[_pendingCursor++];
            string path = ModPathRules.Resolve(StageRoot(next.PlanIndex), next.File.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            ushort id = AllocTransferId();
            var active = new ActiveFile(next.ModIndex, next.FileIndex, id, next.File, stream);
            _active[id] = active;
            _issuedTransferIds.Add(id);
            mod = next.ModIndex;
            file = next.FileIndex;
            transferId = id;
            return true;
        }

        /// <summary>Collects every <c>TransferId</c> issued by this download so retries can cleanly
        /// discard any late in-flight packets from a cancelled attempt.</summary>
        public void CollectRequestedTransferIds(ICollection<ushort> target)
        {
            if (target == null) return;
            for (int i = 0; i < _issuedTransferIds.Count; i++)
                target.Add(_issuedTransferIds[i]);
        }

        public bool OnChunk(ushort mod, ushort file, ushort transferId, ModFileEncoding encoding, int index, byte[] data)
        {
            ActiveFile active = RequireActive(mod, file, transferId);
            if (data == null || data.Length == 0 || data.Length > ModLimits.ChunkSize ||
                index < 0 || index >= ModLimits.MaxChunksPerFile)
                throw new InvalidDataException("unexpected chunk " + index + " of '" + active.Expected.Path + "'");
            if (encoding > ModFileEncoding.FramedDeflate)
                throw new InvalidDataException("unknown encoding for '" + active.Expected.Path + "'");
            if (active.EncodingKnown && active.Encoding != encoding)
                throw new InvalidDataException("conflicting encoding for '" + active.Expected.Path + "'");
            active.Encoding = encoding;
            active.EncodingKnown = true;

            if (active.EndReceived && index >= active.ExpectedChunks)
                throw new InvalidDataException("extra chunk " + index + " of '" + active.Expected.Path + "'");
            if (index < active.NextChunk || active.Reorder.ContainsKey(index))
                throw new InvalidDataException("duplicate or out-of-window chunk " + index + " of '" + active.Expected.Path + "'");

            WireBytesReceived += data.Length;

            if (index == active.NextChunk)
            {
                FeedOrderedBytes(active, data);
                active.NextChunk++;
                while (active.Reorder.TryGetValue(active.NextChunk, out byte[] buffered))
                {
                    active.Reorder.Remove(active.NextChunk);
                    FeedOrderedBytes(active, buffered);
                    active.NextChunk++;
                }
            }
            else
            {
                if (active.Reorder.Count >= ModLimits.MaxReorderChunks)
                    throw new InvalidDataException("too many out-of-order chunks for '" + active.Expected.Path + "'");
                active.Reorder[index] = data;
            }

            if (active.EndReceived && active.NextChunk == active.ExpectedChunks)
            {
                FinalizeActive(active);
                return true;
            }
            return false;
        }

        /// <summary>Processes a chunk, ignoring retired <c>TransferId</c>s from previously cancelled
        /// downloads in the same session. Returns false when the chunk was ignored.</summary>
        public bool TryOnChunk(ushort mod, ushort file, ushort transferId, ModFileEncoding encoding, int index, byte[] data,
            ICollection<ushort> retiredTransferIds, out bool fileCompleted)
        {
            fileCompleted = false;
            if (!_active.ContainsKey(transferId) && retiredTransferIds != null && retiredTransferIds.Contains(transferId))
                return false;
            fileCompleted = OnChunk(mod, file, transferId, encoding, index, data);
            return true;
        }

        /// <summary>Records the end marker for a file transfer and finalizes it once every chunk
        /// <c>0..totalChunks-1</c> has arrived. Returns true if the file finished on this call.</summary>
        public bool OnEnd(ushort mod, ushort file, ushort transferId, bool ok, ModFileEncoding encoding, int totalChunks)
        {
            ActiveFile active = RequireActive(mod, file, transferId);
            if (!ok) throw new InvalidDataException("the host could not send '" + active.Expected.Path + "'");
            if (active.EndReceived)
                throw new InvalidDataException("duplicate end marker for '" + active.Expected.Path + "'");
            if (encoding > ModFileEncoding.FramedDeflate)
                throw new InvalidDataException("unknown encoding for '" + active.Expected.Path + "'");
            if (totalChunks < active.NextChunk || totalChunks > ModLimits.MaxChunksPerFile)
                throw new InvalidDataException("invalid chunk count " + totalChunks + " for '" + active.Expected.Path + "'");
            if (totalChunks == 0 && active.Expected.Size != 0)
                throw new InvalidDataException("'" + active.Expected.Path + "' is incomplete (0 of " + active.Expected.Size + " bytes)");
            if (active.Expected.Size == 0 && totalChunks != 0)
                throw new InvalidDataException("empty file '" + active.Expected.Path + "' cannot have " + totalChunks + " chunk(s)");
            if (active.EncodingKnown && active.Encoding != encoding)
                throw new InvalidDataException("conflicting encoding for '" + active.Expected.Path + "'");
            foreach (int bufferedIndex in active.Reorder.Keys)
            {
                if (bufferedIndex >= totalChunks)
                    throw new InvalidDataException("extra chunk " + bufferedIndex + " of '" + active.Expected.Path + "'");
            }

            active.Encoding = encoding;
            active.EncodingKnown = true;
            active.ExpectedChunks = totalChunks;
            active.EndReceived = true;

            if (active.NextChunk == active.ExpectedChunks)
            {
                FinalizeActive(active);
                return true;
            }
            return false;
        }

        /// <summary>Processes a file end marker, ignoring retired <c>TransferId</c>s from previously
        /// cancelled downloads in the same session. Returns false when ignored.</summary>
        public bool TryOnEnd(ushort mod, ushort file, ushort transferId, bool ok, ModFileEncoding encoding, int totalChunks,
            ICollection<ushort> retiredTransferIds, out bool fileCompleted)
        {
            fileCompleted = false;
            if (!_active.ContainsKey(transferId) && retiredTransferIds != null && retiredTransferIds.Contains(transferId))
                return false;
            fileCompleted = OnEnd(mod, file, transferId, ok, encoding, totalChunks);
            return true;
        }

        private void FeedOrderedBytes(ActiveFile active, byte[] data)
        {
            if (active.Encoding == ModFileEncoding.Raw)
            {
                if ((long)active.Received + data.Length > active.Expected.Size)
                    throw new InvalidDataException("'" + active.Expected.Path + "' exceeded expected size (" + active.Expected.Size + " bytes)");
                active.Stream.Write(data, 0, data.Length);
                active.Sha.TransformBlock(data, 0, data.Length, null, 0);
                active.Received += data.Length;
                ReceivedBytes += data.Length;
                return;
            }

            int pos = 0;
            while (pos < data.Length)
            {
                if (active.FrameNeed == 0)
                {
                    int hdrTake = Math.Min(8 - active.HeaderPos, data.Length - pos);
                    Buffer.BlockCopy(data, pos, active.HeaderBuf, active.HeaderPos, hdrTake);
                    active.HeaderPos += hdrTake;
                    pos += hdrTake;
                    if (active.HeaderPos < 8) break;

                    int compLen = ReadInt32LE(active.HeaderBuf, 0);
                    int rawLen = ReadInt32LE(active.HeaderBuf, 4);
                    if (rawLen <= 0 || rawLen > ModLimits.FrameBlockBytes)
                        throw new InvalidDataException("invalid compressed block length in '" + active.Expected.Path + "'");
                    if ((long)active.Received + rawLen > active.Expected.Size)
                        throw new InvalidDataException("'" + active.Expected.Path + "' exceeded expected size (" + active.Expected.Size + " bytes)");
                    if (compLen < 0 || compLen > rawLen)
                        throw new InvalidDataException("invalid compressed frame size in '" + active.Expected.Path + "'");

                    active.FrameCompLen = compLen;
                    active.FrameRawLen = rawLen;
                    active.FrameNeed = compLen == 0 ? rawLen : compLen;
                    active.FramePos = 0;
                    if (active.FrameBuf == null || active.FrameBuf.Length < active.FrameNeed)
                        active.FrameBuf = new byte[active.FrameNeed];
                }

                int bodyTake = Math.Min(active.FrameNeed - active.FramePos, data.Length - pos);
                Buffer.BlockCopy(data, pos, active.FrameBuf, active.FramePos, bodyTake);
                active.FramePos += bodyTake;
                pos += bodyTake;

                if (active.FramePos == active.FrameNeed)
                {
                    if (active.FrameCompLen == 0)
                    {
                        active.Stream.Write(active.FrameBuf, 0, active.FrameRawLen);
                        active.Sha.TransformBlock(active.FrameBuf, 0, active.FrameRawLen, null, 0);
                    }
                    else
                    {
                        if (_sharedDecompressBuf == null)
                            _sharedDecompressBuf = new byte[ModLimits.FrameBlockBytes];
                        using (var ms = new MemoryStream(active.FrameBuf, 0, active.FrameCompLen, writable: false))
                        using (var deflate = new DeflateStream(ms, CompressionMode.Decompress, leaveOpen: true))
                        {
                            int total = 0;
                            while (total < active.FrameRawLen)
                            {
                                int n = deflate.Read(_sharedDecompressBuf, total, active.FrameRawLen - total);
                                if (n <= 0) break;
                                total += n;
                            }
                            if (total != active.FrameRawLen || deflate.Read(_eofProbe, 0, 1) != 0)
                                throw new InvalidDataException("corrupt compressed block in '" + active.Expected.Path + "'");
                        }
                        active.Stream.Write(_sharedDecompressBuf, 0, active.FrameRawLen);
                        active.Sha.TransformBlock(_sharedDecompressBuf, 0, active.FrameRawLen, null, 0);
                    }

                    active.Received += active.FrameRawLen;
                    ReceivedBytes += active.FrameRawLen;
                    active.HeaderPos = 0;
                    active.FrameNeed = 0;
                    active.FramePos = 0;
                }
            }
        }

        private void FinalizeActive(ActiveFile active)
        {
            if (active.Reorder.Count != 0)
                throw new InvalidDataException("missing chunks for '" + active.Expected.Path + "'");
            if (active.Encoding == ModFileEncoding.FramedDeflate && (active.HeaderPos != 0 || active.FrameNeed != 0))
                throw new InvalidDataException("truncated compressed frame in '" + active.Expected.Path + "'");
            if (active.Received != active.Expected.Size)
                throw new InvalidDataException("'" + active.Expected.Path + "' is incomplete (" + active.Received + " of " + active.Expected.Size + " bytes)");
            active.Sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (!ModCatalog.Equal(active.Sha.Hash, active.Expected.Hash))
                throw new InvalidDataException("'" + active.Expected.Path + "' does not match the host's checksum");

            _active.Remove(active.TransferId);
            active.Dispose();
        }

        private static int ReadInt32LE(byte[] buf, int offset) =>
            buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24);

        /// <summary>Moves every staged mod into the plugins folder and returns what was installed
        /// (paths relative to it). Call only after <see cref="IsComplete"/> is true.</summary>
        public List<string> Commit(string source)
            => Commit(source, pendingRoot: null, out _);

        /// <summary>
        /// Commits all staged missing and updated mods. Any update whose loaded DLL is locked by the OS
        /// is staged into <paramref name="pendingRoot"/> and listed in <paramref name="deferredNames"/>
        /// to be swapped right after the game process exits.
        /// </summary>
        /// <param name="overridesRoot">Where to keep the new files when a mod manager will restore its own
        /// (see <see cref="ManagedModOverrides"/>); null for an ordinary installation.</param>
        public List<string> Commit(string source, string pendingRoot, out List<string> deferredNames,
            string overridesRoot = null, Action<string> log = null)
        {
            deferredNames = new List<string>();
            if (!IsComplete) throw new InvalidOperationException("download is not complete");
            CloseAllStreams();
            using var lease = ManagedModOverrides.LockProfile(pendingRoot ?? overridesRoot);

            string pluginsFull = Path.GetFullPath(_plugins).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                 Path.DirectorySeparatorChar;

            // Resolve every target first: nothing moves unless all targets are valid and distinct.
            var targets = new string[_plans.Count];
            for (int i = 0; i < _plans.Count; i++)
            {
                ModDownloadPlan plan = _plans[i];
                ModEntry entry = plan.Entry;
                string name;
                string target;

                if (plan.IsUpdate)
                {
                    if (ModCatalog.FixedFolderProblem(entry, null) is string shapeProblem)
                        throw new IOException(shapeProblem);
                    target = Path.GetFullPath(plan.TargetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string replaceFull = Path.GetFullPath(plan.ReplacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (target.Length <= pluginsFull.Length || !target.StartsWith(pluginsFull, StringComparison.OrdinalIgnoreCase) ||
                        replaceFull.Length <= pluginsFull.Length || !replaceFull.StartsWith(pluginsFull, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("update target leaves the plugins folder");
                    bool sameLoc = string.Equals(target, replaceFull, StringComparison.OrdinalIgnoreCase);
                    if (!sameLoc && (File.Exists(target) || Directory.Exists(target)))
                        throw new IOException("'" + Path.GetFileName(target) + "' already exists in the plugins folder");
                    name = Path.GetFileName(target);
                }
                else
                {
                    if (ModCatalog.FixedFolderProblem(entry, _plugins) is string problem)
                        throw new IOException(problem);
                    if (ModCatalog.UnloadedDiskCollisionProblem(entry, _plugins) is string collision)
                        throw new IOException(collision);
                    if (string.IsNullOrEmpty(entry.Folder))
                    {
                        name = entry.Files[0].Path;
                        target = ModPathRules.Resolve(_plugins, name);
                        if (File.Exists(target) || Directory.Exists(target))
                            throw new IOException("'" + name + "' already exists in the plugins folder");
                    }
                    else
                    {
                        name = entry.Folder;
                        if (Exists(name)) name = entry.Folder + " (coop)";
                        if (Exists(name)) throw new IOException("folder '" + entry.Folder + "' already exists in the plugins folder");
                        target = ModPathRules.Resolve(_plugins, name);
                    }
                }

#if !HEADLESS_SERVER
                if (ModSessionFilter.TryFindSuppressedPluginInside(target, out var suppressed) ||
                    (plan.IsUpdate && ModSessionFilter.TryFindSuppressedPluginInside(plan.ReplacePath, out suppressed)))
                    throw new IOException("Cannot overwrite temporarily disabled plugin " + suppressed.Guid + ".");
#endif
                for (int j = 0; j < i; j++)
                    if (string.Equals(targets[j], target, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("two mods would install into '" + name + "'");
                targets[i] = target;
            }

            var installed = new List<string>();
            var pendingOps = new List<ModPendingOp>();
            var installedOverrides = new List<ManagedModOverrides.Prepared>();
            var pendingOverrides = new List<ManagedModOverrides.Prepared>();

            // Keep temporary update backups outside _staging so a Windows-locked lone DLL backup
            // can never poison _staging and break a subsequent download retry in the same session.
            string backupRoot = !string.IsNullOrEmpty(pendingRoot)
                ? Path.Combine(pendingRoot, "_trash")
                : Path.Combine(Path.GetDirectoryName(_staging.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? _staging, "_modsync-trash");
            TryCleanTrashDir(backupRoot);

            try
            {
                for (int i = 0; i < _plans.Count; i++)
                {
                    ModDownloadPlan plan = _plans[i];
                    ModEntry entry = plan.Entry;
                    bool isFolder = !string.IsNullOrEmpty(entry.Folder);
                    string stageSource = isFolder
                        ? StageRoot(i)
                        : ModPathRules.Resolve(StageRoot(i), entry.Files[0].Path);

                    if (isFolder)
                        File.WriteAllText(Path.Combine(StageRoot(i), ModCatalog.MarkerFile), Marker(entry, source), new UTF8Encoding(false));

                    if (!plan.IsUpdate)
                    {
                        if (isFolder) Directory.Move(stageSource, targets[i]);
                        else File.Move(stageSource, targets[i]);
                        AnyCommitted = true;
                        installed.Add(Path.GetFileName(targets[i]));
                        continue;
                    }

                    string replacePath = Path.GetFullPath(plan.ReplacePath);
                    if (isFolder)
                        PreserveScrambledSeasExports(entry, replacePath, stageSource);
                    var kept = ManagedModOverrides.TryPrepare(overridesRoot, _plugins, replacePath, targets[i], stageSource, log);

                    Directory.CreateDirectory(backupRoot);
                    string backupPath = Path.Combine(backupRoot, "_backup_" + i + "_" + Guid.NewGuid().ToString("N"));
                    bool replacedMoved = false;

                    try
                    {
                        if (Directory.Exists(replacePath))
                        {
                            Directory.Move(replacePath, backupPath);
                            replacedMoved = true;
                        }
                        else if (File.Exists(replacePath))
                        {
                            File.Move(replacePath, backupPath);
                            replacedMoved = true;
                        }

                        if (isFolder) Directory.Move(stageSource, targets[i]);
                        else File.Move(stageSource, targets[i]);

                        TryDeletePath(backupPath);
                        AnyCommitted = true;
                        installedOverrides.Add(kept);
                        installed.Add(Path.GetFileName(targets[i]));
                    }
                    catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && !string.IsNullOrEmpty(pendingRoot))
                    {
                        // Roll back backup if replace succeeded but moving new files into target failed.
                        if (replacedMoved)
                        {
                            try
                            {
                                if (Directory.Exists(backupPath) && !Directory.Exists(replacePath))
                                    Directory.Move(backupPath, replacePath);
                                else if (File.Exists(backupPath) && !File.Exists(replacePath))
                                    File.Move(backupPath, replacePath);
                            }
                            catch { }
                        }

                        // Defer swap until Sailwind.exe exits and releases OS locks on the loaded DLL.
                        string pendingStagedRoot = Path.Combine(pendingRoot, "staged");
                        Directory.CreateDirectory(pendingStagedRoot);
                        string pendingItemDir = Path.Combine(pendingStagedRoot, i + "_" + Guid.NewGuid().ToString("N"));
                        string pendingSource;
                        if (isFolder)
                        {
                            Directory.Move(stageSource, pendingItemDir);
                            pendingSource = pendingItemDir;
                        }
                        else
                        {
                            Directory.CreateDirectory(pendingItemDir);
                            pendingSource = Path.Combine(pendingItemDir, Path.GetFileName(stageSource));
                            File.Move(stageSource, pendingSource);
                        }

                        pendingOps.Add(new ModPendingOp
                        {
                            IsFolder = isFolder,
                            StagedPath = pendingSource,
                            TargetPath = targets[i],
                            ReplacePath = replacePath,
                        });
                        deferredNames.Add(Path.GetFileName(targets[i]));
                        pendingOverrides.Add(kept);
                    }
                    catch
                    {
                        if (replacedMoved)
                        {
                            try
                            {
                                if (Directory.Exists(backupPath) && !Directory.Exists(replacePath))
                                    Directory.Move(backupPath, replacePath);
                                else if (File.Exists(backupPath) && !File.Exists(replacePath))
                                    File.Move(backupPath, replacePath);
                            }
                            catch { }
                        }
                        throw;
                    }
                }

                if (pendingOps.Count > 0)
                    ModPendingUpdates.WritePendingLocked(pendingRoot, pendingOps);
                foreach (var prepared in pendingOverrides) ManagedModOverrides.TryPublish(prepared, log);
            }
            catch
            {
                // Clean up staged pending items from this failed batch so nothing is orphaned on disk.
                for (int p = 0; p < pendingOps.Count; p++)
                {
                    string staged = pendingOps[p].StagedPath;
                    TryDeletePath(pendingOps[p].IsFolder ? staged : Path.GetDirectoryName(staged));
                }
                throw;
            }
            finally
            {
                // Also after a failure: mods installed before it stay in the plugins folder.
                foreach (var prepared in installedOverrides) ManagedModOverrides.TryPublish(prepared, log);
                TryCleanTrashDir(backupRoot);
            }

            return installed;
        }

        private static void PreserveScrambledSeasExports(ModEntry entry, string replacePath, string stageSource)
        {
            if (entry?.Plugins == null || !Directory.Exists(replacePath) || !Directory.Exists(stageSource))
                return;
            bool isScrambledSeas = false;
            for (int i = 0; i < entry.Plugins.Length; i++)
            {
                if (string.Equals(entry.Plugins[i]?.Guid, ModCatalog.ScrambledSeasGuid, StringComparison.OrdinalIgnoreCase))
                {
                    isScrambledSeas = true;
                    break;
                }
            }
            if (!isScrambledSeas) return;

            try
            {
                string replaceFull = Path.GetFullPath(replacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                     Path.DirectorySeparatorChar;
                foreach (string file in Directory.GetFiles(replacePath, "*", SearchOption.AllDirectories))
                {
                    if (!ModCatalog.IsScrambledSeasExport(file)) continue;
                    string full = Path.GetFullPath(file);
                    if (!full.StartsWith(replaceFull, StringComparison.OrdinalIgnoreCase)) continue;
                    string rel = full.Substring(replaceFull.Length).Replace(Path.DirectorySeparatorChar, '/');
                    if (!ModPathRules.IsSafeRelativePath(rel)) continue;
                    string dest = ModPathRules.Resolve(stageSource, rel);
                    if (File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    File.Copy(file, dest, overwrite: false);
                }
            }
            catch { }
        }

        private static void TryCleanTrashDir(string trashDir)
        {
            if (string.IsNullOrEmpty(trashDir) || !Directory.Exists(trashDir)) return;
            try
            {
                foreach (string file in Directory.GetFiles(trashDir))
                    try { File.Delete(file); } catch { }
                foreach (string dir in Directory.GetDirectories(trashDir))
                    try { Directory.Delete(dir, true); } catch { }
                if (Directory.GetFileSystemEntries(trashDir).Length == 0)
                    Directory.Delete(trashDir, false);
            }
            catch { }
        }

        public void Dispose()
        {
            CloseAllStreams();
            try { if (Directory.Exists(_staging)) Directory.Delete(_staging, true); } catch { }
        }

        private static void TryDeletePath(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private bool Exists(string name)
        {
            string path = ModPathRules.Resolve(_plugins, name);
            return Directory.Exists(path) || File.Exists(path);
        }

        private string StageRoot(int position) => Path.Combine(_staging, position.ToString());

        private ActiveFile RequireActive(ushort mod, ushort file, ushort transferId)
        {
            if (!_active.TryGetValue(transferId, out ActiveFile active) ||
                active.Mod != mod || active.File != file)
                throw new InvalidDataException("data for a file that was not requested (mod " + mod + ", file " + file + ", transfer " + transferId + ")");
            return active;
        }

        private void CloseAllStreams()
        {
            foreach (ActiveFile active in _active.Values)
            {
                try { active.Dispose(); } catch { }
            }
            _active.Clear();
            _sharedDecompressBuf = null;
        }

        private static string Marker(ModEntry entry, string source)
        {
            var text = new StringBuilder();
            text.Append("{\n  \"installedBy\": \"SailwindCoop\",\n  \"host\": \"").Append(Escape(source));
            text.Append("\",\n  \"installedUtc\": \"").Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
            text.Append("\",\n  \"files\": [");
            for (int i = 0; i < entry.Files.Length; i++)
            {
                text.Append(i == 0 ? "\n" : ",\n").Append("    { \"path\": \"").Append(Escape(entry.Files[i].Path));
                text.Append("\", \"size\": ").Append(entry.Files[i].Size).Append(", \"sha256\": \"");
                foreach (byte b in entry.Files[i].Hash) text.Append(b.ToString("x2"));
                text.Append("\" }");
            }
            return text.Append("\n  ]\n}\n").ToString();
        }

        private static string Escape(string value)
        {
            var text = new StringBuilder();
            foreach (char c in value ?? "")
            {
                if (c == '"' || c == '\\') text.Append('\\').Append(c);
                else if (c < 32) text.Append(' ');
                else text.Append(c);
            }
            return text.ToString();
        }
    }

    public sealed class ModPendingOp
    {
        public bool IsFolder;
        public bool IsSelfUpdate;
        public bool IsPatcher;
        public string StagedPath = "";
        public string TargetPath = "";
        public string ReplacePath = "";
    }

    /// <summary>
    /// Persists verified mod updates that could not be swapped while loaded DLLs were locked by Windows,
    /// and applies them right after <c>Sailwind.exe</c> exits via a fixed PowerShell applier reading
    /// <c>ops.tsv</c> (no user/host strings interpolated into script code).
    /// </summary>
    public static class ModPendingUpdates
    {
        public const string OpsFileName = "ops.tsv";
        public const string ScriptFileName = "apply.ps1";

        private static readonly object PendingLock = new object();
        private static int _exitApplierLaunched;

        private const string ApplyScriptBody = @"param(
    [int]$TargetPid,
    [string]$OpsFile,
    [string]$PluginsRoot,
    [string]$PendingDir,
    [string]$RelaunchExe = '',
    [string]$RelaunchPreloader = '',
    [string]$SessionToken = '',
    [string]$StagedSessionFilter = '',
    [string]$SessionFilterTarget = '',
    [string]$ExtraRelaunchArgs = '',
    [string]$ManualPatcherPath = ''
)
$ErrorActionPreference = 'Stop'
$logPath = Join-Path $PendingDir 'apply.log'
function Write-Log([string]$msg) {
    try { Add-Content -LiteralPath $logPath -Value ((Get-Date -Format 'u') + ' ' + $msg) -Encoding UTF8 } catch { }
}
function Remove-PathSafe([string]$p) {
    try {
        if ([System.IO.Directory]::Exists($p)) { [System.IO.Directory]::Delete($p, $true) }
        elseif ([System.IO.File]::Exists($p)) { [System.IO.File]::Delete($p) }
    } catch { }
}
function Move-PathExact([string]$src, [string]$dst, [bool]$isDir) {
    if ($isDir) { [System.IO.Directory]::Move($src, $dst) }
    else { [System.IO.File]::Move($src, $dst) }
}

function Test-UnlinkedPath([string]$path) {
    try {
        for ($p = [IO.Path]::GetFullPath($path); $p; $p = [IO.Path]::GetDirectoryName($p)) {
            try {
                if ([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) { return $false }
            } catch [IO.FileNotFoundException] {
            } catch [IO.DirectoryNotFoundException] { }
        }
        return $true
    } catch { return $false }
}

if ($TargetPid -gt 0) {
    for ($w = 0; $w -lt 180; $w++) {
        $p = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
        if (-not $p) { break }
        Start-Sleep -Milliseconds 250
    }
    if (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue) {
        Write-Log ""Timed out waiting for target process $TargetPid to exit.""
        exit 1
    }
    Start-Sleep -Milliseconds 300
}

$lockPath = Join-Path ([System.IO.Path]::GetDirectoryName($PendingDir.TrimEnd('\','/'))) '.modsync.lock'
for ($i = 0; ; $i++) {
    try {
        $lease = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        break
    } catch [System.IO.IOException] {
        if ($i -ge 200) { throw }
        Start-Sleep -Milliseconds 50
    }
}
try {
$remaining = New-Object System.Collections.Generic.List[string]
$protectedPaths = @()
if ($env:SAILWINDCOOP_PROTECTED_PLUGINS) {
    $protectedPaths = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($env:SAILWINDCOOP_PROTECTED_PLUGINS)).Split([char]10)
    Remove-Item Env:\SAILWINDCOOP_PROTECTED_PLUGINS
}
if ([System.IO.File]::Exists($OpsFile)) {
    $sep = [System.IO.Path]::DirectorySeparatorChar
    $pluginsFull = [System.IO.Path]::GetFullPath($PluginsRoot).TrimEnd('\', '/') + $sep
    $stagedFull = [System.IO.Path]::GetFullPath((Join-Path $PendingDir 'staged')).TrimEnd('\', '/') + $sep
    $patcherPath = $null
    $pluginsDir = $PluginsRoot.TrimEnd('\', '/')
    $bepInExRoot = [System.IO.Path]::GetDirectoryName($pluginsDir)
    $comparison = [StringComparison]::OrdinalIgnoreCase
    if ($ManualPatcherPath -and [string]::Equals($pluginsDir, [IO.Path]::GetFullPath($pluginsDir), $comparison) -and
        [string]::Equals([IO.Path]::GetFileName($pluginsDir), 'plugins', $comparison) -and
        [string]::Equals([IO.Path]::GetFileName($bepInExRoot), 'BepInEx', $comparison)) {
        $instance = [IO.Directory]::GetParent($bepInExRoot)
        if (-not ($instance -and $instance.Parent -and $instance.Name -eq 'instance' -and
            [IO.File]::Exists([IO.Path]::Combine($instance.Parent.FullName, 'modpack.json')))) {
            $expected = [IO.Path]::Combine($bepInExRoot, 'patchers\SailwindCoop\SailwindCoop.Patcher.dll')
            if ([string]::Equals($ManualPatcherPath, $expected, $comparison)) { $patcherPath = $expected }
        }
    }
    $lines = [System.IO.File]::ReadAllLines($OpsFile, [System.Text.Encoding]::UTF8)

    for ($index = 0; $index -lt $lines.Length; $index++) {
        $line = $lines[$index]
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $parts = $line.Split([char]9)
        if ($parts.Length -lt 4 -or $parts[0] -cnotin 'FILE','FOLDER') { $remaining.Add($line); continue }
        $isFolder = $parts[0] -ceq 'FOLDER'
        $selfUpdate = $isFolder -and $parts.Length -eq 5 -and $parts[4] -ceq 'SELF'
        if ($parts.Length -ne 4 -and -not $selfUpdate) { $remaining.Add($line); continue }
        $companion = $null
        if ($selfUpdate -and $index + 1 -lt $lines.Length -and
            $lines[$index + 1].StartsWith(('PATCHER' + [char]9), [StringComparison]::Ordinal)) {
            $index++
            $companion = $lines[$index]
        }
        try {
            $staged = [System.IO.Path]::GetFullPath($parts[1]).TrimEnd('\', '/')
            $target = [System.IO.Path]::GetFullPath($parts[2]).TrimEnd('\', '/')
            $replace = [System.IO.Path]::GetFullPath($parts[3]).TrimEnd('\', '/')
        } catch {
            Write-Log ""Invalid pending update path: $($_.Exception.Message)""
            $remaining.Add($line)
            if ($companion) { $remaining.Add($companion) }
            continue
        }
        $blocked = $false
        foreach ($path in $protectedPaths) {
            if ($path -eq $target -or $path -eq $replace -or
                $path.StartsWith($target + $sep, [StringComparison]::OrdinalIgnoreCase) -or
                $path.StartsWith($replace + $sep, [StringComparison]::OrdinalIgnoreCase)) {
                $blocked = $true
                break
            }
        }
        $allowed = $target.Length -gt $pluginsFull.Length -and $target.StartsWith($pluginsFull, $comparison) -and
            $replace.Length -gt $pluginsFull.Length -and $replace.StartsWith($pluginsFull, $comparison) -and
            (Test-UnlinkedPath $target) -and (Test-UnlinkedPath $replace) -and (Test-UnlinkedPath $staged)
        if ($companion) {
            $patch = $companion.Split([char]9)
            $stagedPatcher = $staged + '.patcher.dll'
            $allowed = $allowed -and $patch.Length -eq 4 -and $patcherPath -and
                [string]::Equals($target, $replace, $comparison) -and
                [string]::Equals($patch[1], $stagedPatcher, $comparison) -and
                [string]::Equals($patch[2], $patcherPath, $comparison) -and
                [string]::Equals($patch[3], $patcherPath, $comparison) -and
                $patcherPath -notin $protectedPaths -and (Test-UnlinkedPath $patcherPath) -and
                -not [IO.Directory]::Exists($patcherPath) -and [IO.File]::Exists($stagedPatcher) -and
                (Test-UnlinkedPath $stagedPatcher)
        }
        $reason = $null
        if ($blocked) {
            $reason = ""Deferred replacement of a temporarily disabled plugin in $replace""
        }
        elseif (-not $allowed) { $reason = ""Refused out-of-root target: $target or $replace"" }
        elseif ($staged.Length -le $stagedFull.Length -or -not $staged.StartsWith($stagedFull, [System.StringComparison]::OrdinalIgnoreCase)) {
            $reason = ""Refused out-of-staging source: $staged""
        }
        elseif (($isFolder -and -not [System.IO.Directory]::Exists($staged)) -or
                (-not $isFolder -and -not [System.IO.File]::Exists($staged))) {
            $reason = ""Missing staged path: $staged""
        }
        if ($reason) {
            Write-Log $reason
            $remaining.Add($line)
            if ($companion) { $remaining.Add($companion) }
            continue
        }

        $backup = Join-Path $PendingDir (""_backup_"" + [Guid]::NewGuid().ToString('N'))
        $applied = $false
        for ($attempt = 0; $attempt -lt 12 -and -not $applied; $attempt++) {
            $movedOld = $false
            $oldWasDir = $false
            try {
                if ($selfUpdate -and [System.IO.Directory]::Exists($replace)) {
                    # The main profile can still change after the download, up to OnApplicationQuit.
                    foreach ($pattern in 'selected_avatar.txt', '*.bak') {
                        foreach ($file in [System.IO.Directory]::GetFiles($replace, $pattern)) {
                            $copyTo = [IO.Path]::Combine($staged, [IO.Path]::GetFileName($file))
                            if (-not (Test-UnlinkedPath $file) -or -not (Test-UnlinkedPath $copyTo)) {
                                throw 'Refused linked local settings file.'
                            }
                            [IO.File]::Copy($file, $copyTo, $true)
                        }
                    }
                }
                if ([System.IO.Directory]::Exists($replace)) {
                    [System.IO.Directory]::Move($replace, $backup)
                    $movedOld = $true
                    $oldWasDir = $true
                }
                elseif ([System.IO.File]::Exists($replace)) {
                    [System.IO.File]::Move($replace, $backup)
                    $movedOld = $true
                    $oldWasDir = $false
                }
                if (-not [string]::Equals($target, $replace, [System.StringComparison]::OrdinalIgnoreCase) -and
                    ([System.IO.Directory]::Exists($target) -or [System.IO.File]::Exists($target))) {
                    throw ""Target path already occupied: $target""
                }
                $parent = [System.IO.Path]::GetDirectoryName($target)
                if (-not [string]::IsNullOrEmpty($parent)) {
                    [System.IO.Directory]::CreateDirectory($parent) | Out-Null
                }
                Move-PathExact $staged $target $isFolder
                if ($companion) {
                    try {
                        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($patcherPath)) | Out-Null
                        if ([IO.File]::Exists($patcherPath)) {
                            [IO.File]::Replace($stagedPatcher, $patcherPath, [NullString]::Value)
                        } else {
                            [IO.File]::Move($stagedPatcher, $patcherPath)
                        }
                    } catch {
                        [IO.Directory]::Move($target, $staged)
                        throw
                    }
                }
                if ($movedOld) { Remove-PathSafe $backup }
                $applied = $true
            }
            catch {
                if ($movedOld) {
                    $backupExists = if ($oldWasDir) { [System.IO.Directory]::Exists($backup) } else { [System.IO.File]::Exists($backup) }
                    $replaceExists = [System.IO.Directory]::Exists($replace) -or [System.IO.File]::Exists($replace)
                    if ($backupExists -and -not $replaceExists) {
                        try { Move-PathExact $backup $replace $oldWasDir } catch { }
                    }
                    if ([System.IO.Directory]::Exists($backup) -or [System.IO.File]::Exists($backup)) {
                        Write-Log ""Restore failed for $replace. Original kept at $backup.""
                        break
                    }
                }
                Write-Log ""Attempt $($attempt + 1) failed for $target : $($_.Exception.Message)""
                Start-Sleep -Milliseconds 350
            }
        }
        if (-not $applied) {
            $remaining.Add($line)
            if ($companion) { $remaining.Add($companion) }
        }
    }
}

Remove-PathSafe (Join-Path $PendingDir '_trash')
try { [System.IO.Directory]::Delete((Join-Path $PendingDir '_selfupdate_tmp'), $false) } catch { }
if ($remaining.Count -eq 0) {
    if ([System.IO.File]::Exists($OpsFile)) { [System.IO.File]::Delete($OpsFile) }
    $filterPublishFailed = $false
    if (-not [string]::IsNullOrWhiteSpace($StagedSessionFilter) -and -not [string]::IsNullOrWhiteSpace($SessionFilterTarget)) {
        try {
            if ([System.IO.File]::Exists($StagedSessionFilter)) {
                $targetParent = [System.IO.Path]::GetDirectoryName($SessionFilterTarget)
                if (-not [string]::IsNullOrEmpty($targetParent)) { [System.IO.Directory]::CreateDirectory($targetParent) | Out-Null }
                $tempFilter = $SessionFilterTarget + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
                try {
                    [IO.File]::Copy($StagedSessionFilter, $tempFilter)
                    if ([IO.File]::Exists($SessionFilterTarget)) {
                        [IO.File]::Replace($tempFilter, $SessionFilterTarget, [NullString]::Value)
                    } else {
                        [IO.File]::Move($tempFilter, $SessionFilterTarget)
                    }
                } finally { Remove-PathSafe $tempFilter }
                Remove-PathSafe $StagedSessionFilter
            }
            else {
                $filterPublishFailed = $true
                Write-Log ""Staged session filter missing: $StagedSessionFilter""
            }
        }
        catch {
            $filterPublishFailed = $true
            Write-Log ""Failed to publish session filter: $($_.Exception.Message)""
        }
    }
    # Other copies may still be preparing their own payloads.
    try { [System.IO.Directory]::Delete((Join-Path $PendingDir 'staged'), $false) } catch { }
    $relaunchFailed = $false
    if (-not $filterPublishFailed -and -not [string]::IsNullOrWhiteSpace($RelaunchExe) -and [System.IO.File]::Exists($RelaunchExe)) {
        try {
            $workDir = [System.IO.Path]::GetDirectoryName($RelaunchExe)
            $start = @{ FilePath = $RelaunchExe }
            if (-not [string]::IsNullOrEmpty($workDir)) { $start.WorkingDirectory = $workDir }
            $argParts = New-Object System.Collections.Generic.List[string]
            if (-not [string]::IsNullOrEmpty($RelaunchPreloader)) {
                # A mod manager keeps BepInEx outside the game folder. Doorstop 4 and 3 name the options differently.
                $argParts.Add('--doorstop-enabled true --doorstop-target-assembly ""' + $RelaunchPreloader +
                    '"" --doorstop-enable true --doorstop-target ""' + $RelaunchPreloader + '""')
            }
            if (-not [string]::IsNullOrWhiteSpace($ExtraRelaunchArgs)) {
                if ($ExtraRelaunchArgs.StartsWith('b64:')) {
                    $ExtraRelaunchArgs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($ExtraRelaunchArgs.Substring(4)))
                }
                $argParts.Add($ExtraRelaunchArgs)
            }
            if ($argParts.Count -gt 0) {
                $start.ArgumentList = ($argParts -join ' ')
            }
            if (-not [string]::IsNullOrWhiteSpace($SessionToken)) {
                $env:SAILWINDCOOP_MOD_SESSION = $SessionToken
            }
            else {
                Remove-Item Env:\SAILWINDCOOP_MOD_SESSION -ErrorAction SilentlyContinue
            }
            Start-Process @start
        }
        catch {
            $relaunchFailed = $true
            Write-Log ""Failed to relaunch $RelaunchExe : $($_.Exception.Message)""
        }
    }
    if (-not $relaunchFailed -and -not $filterPublishFailed) { Remove-PathSafe $logPath }
}
else {
    $queueTemp = $OpsFile + '.' + [Guid]::NewGuid().ToString('N')
    try {
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllLines($queueTemp, $remaining, $utf8NoBom)
        [System.IO.File]::Replace($queueTemp, $OpsFile, $queueTemp + '.bak')
        Remove-PathSafe ($queueTemp + '.bak')
    } catch {
        Write-Log ""Could not save remaining updates: $($_.Exception.Message)""
    } finally { Remove-PathSafe $queueTemp }
}
} finally { $lease.Dispose() }
";

        public static bool HasPending(string pendingRoot)
            => !string.IsNullOrEmpty(pendingRoot) && File.Exists(Path.Combine(pendingRoot, OpsFileName));

        internal const string PatcherSuffix = ".patcher.dll";
        internal static readonly StringComparison PathComparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // A lexical prefix alone does not constrain a move through a junction or symlink.
        // Check existing ancestors even when the last directories still need to be created.
        internal static bool IsUnlinkedPath(string path)
        {
            try
            {
                for (string p = Path.GetFullPath(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                {
                    try { if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return false; }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
                return true;
            }
            catch { return false; }
        }

        private static bool IsCanonicalAbsolutePath(string path, out string full)
        {
            full = null;
            if (string.IsNullOrWhiteSpace(path)) return false;
            string sep = Path.DirectorySeparatorChar.ToString();
            string normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                .TrimEnd(Path.DirectorySeparatorChar);
            string resolved = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(resolved, normalized, PathComparison)) return false;
            full = resolved;
            return !string.IsNullOrEmpty(sep);
        }

        internal static bool TryResolveManualPatcherPath(string gameRoot, string bepInExRoot, string pluginsRoot, out string path)
        {
            path = null;
            try
            {
                if (!IsCanonicalAbsolutePath(gameRoot, out string fullGame) ||
                    !IsCanonicalAbsolutePath(bepInExRoot, out string fullBep) ||
                    !IsCanonicalAbsolutePath(pluginsRoot, out string fullPlugins))
                    return false;
                string expected = Path.Combine(fullGame, "BepInEx");
                return string.Equals(fullBep, expected, PathComparison) &&
                    string.Equals(fullPlugins, Path.Combine(expected, "plugins"), PathComparison) &&
                    TryResolveVerifiedPatcherPath(fullPlugins, out path);
            }
            catch { return false; }
        }

        internal static bool TryResolveVerifiedPatcherPath(string pluginsRoot, out string patcherPath)
        {
            patcherPath = null;
            if (string.IsNullOrWhiteSpace(pluginsRoot)) return false;
            try
            {
                if (!IsCanonicalAbsolutePath(pluginsRoot, out string pluginsDir) ||
                    !string.Equals(Path.GetFileName(pluginsDir), "plugins", PathComparison) ||
                    !IsUnlinkedPath(pluginsDir)) return false;
                string bepInExRoot = Path.GetDirectoryName(pluginsDir);
                if (!string.Equals(Path.GetFileName(bepInExRoot), "BepInEx", PathComparison) ||
                    ManagedModOverrides.IsRestoringProfile(bepInExRoot)) return false;
                string expected = Path.Combine(bepInExRoot, "patchers", "SailwindCoop", "SailwindCoop.Patcher.dll");
                if (!IsUnlinkedPath(expected) || Directory.Exists(expected)) return false;
                patcherPath = expected;
                return true;
            }
            catch { return false; }
        }

        public static void WritePending(string pendingRoot, IList<ModPendingOp> ops)
        {
            using var lease = ManagedModOverrides.LockProfile(pendingRoot);
            WritePendingLocked(pendingRoot, ops);
        }

        internal static void WritePendingLocked(string pendingRoot, IList<ModPendingOp> ops)
        {
            if (string.IsNullOrEmpty(pendingRoot) || ops == null || ops.Count == 0) return;
            lock (PendingLock)
            {
                Directory.CreateDirectory(pendingRoot);
                string stagedRootFull = Path.GetFullPath(Path.Combine(pendingRoot, "staged"))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

                var newPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool replacesSelf = false;
                for (int i = 0; i < ops.Count; i++)
                {
                    if (ops[i].IsSelfUpdate && ops[i].IsFolder) replacesSelf = true;
                    if (ContainsBadTsvChars(ops[i].StagedPath) ||
                        ContainsBadTsvChars(ops[i].TargetPath) ||
                        ContainsBadTsvChars(ops[i].ReplacePath))
                    {
                        throw new InvalidDataException("Pending update path contains unsupported control characters.");
                    }
                    newPaths.Add(Path.GetFullPath(ops[i].TargetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    newPaths.Add(Path.GetFullPath(ops[i].ReplacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }

                var mergedLines = new List<string>();
                var superseded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string opsPath = Path.Combine(pendingRoot, OpsFileName);
                if (File.Exists(opsPath))
                {
                    string[] existingLines = File.ReadAllLines(opsPath, Encoding.UTF8);
                    for (int i = 0; i < existingLines.Length; i++)
                    {
                        string line = existingLines[i];
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        string[] parts = line.Split('\t');
                        if (parts.Length < 4) continue;
                        string oldStaged = Path.GetFullPath(parts[1]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string oldTarget = Path.GetFullPath(parts[2]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string oldReplace = Path.GetFullPath(parts[3]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        // A new release may omit the patcher. Discard its predecessor's companion op too.
                        if (newPaths.Contains(oldTarget) || newPaths.Contains(oldReplace) ||
                            (replacesSelf && (parts[0] == "PATCHER" ||
                                (parts[0] == "FOLDER" && parts.Length == 5 && parts[4] == "SELF"))))
                        {
                            // Superseded by the newer pending update for the same mod path.
                            if (oldStaged.Length > stagedRootFull.Length &&
                                oldStaged.StartsWith(stagedRootFull, PathComparison) && IsUnlinkedPath(oldStaged))
                            {
                                superseded.Add(oldStaged);
                            }
                            continue;
                        }
                        mergedLines.Add(line);
                    }
                }

                for (int i = 0; i < ops.Count; i++)
                {
                    ModPendingOp op = ops[i];
                    mergedLines.Add(
                        (op.IsPatcher ? "PATCHER" : op.IsFolder ? "FOLDER" : "FILE") + "\t" +
                        Path.GetFullPath(op.StagedPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "\t" +
                        Path.GetFullPath(op.TargetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "\t" +
                        Path.GetFullPath(op.ReplacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                        (!op.IsPatcher && op.IsSelfUpdate ? "\tSELF" : ""));
                }

                // Publishing the queue is the commit point. Callers discard the new payload on failure.
                PublishOperations(Path.Combine(pendingRoot, ScriptFileName), new List<string> { ApplyScriptBody });
                PublishOperations(opsPath, mergedLines);
                Interlocked.Exchange(ref _exitApplierLaunched, 0);
                foreach (string line in mergedLines) superseded.Remove(line.Split('\t')[1]);
                foreach (string oldStaged in superseded) TryDeletePathSafe(oldStaged);
            }
        }

        private static void PublishOperations(string path, List<string> lines)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temp, lines, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { TryDeletePathSafe(temp); }
        }

        /// <summary>Applies pending updates synchronously when files are unlocked (also used by RuntimeSmoke).</summary>
        public static bool TryApplyPendingNow(string pendingRoot, string pluginsRoot, Action<string> log = null,
            string manualPatcherPath = null)
        {
            using var lease = ManagedModOverrides.LockProfile(pendingRoot);
            return TryApplyPendingLocked(pendingRoot, pluginsRoot, log, manualPatcherPath);
        }

        private static bool TryApplyPendingLocked(string pendingRoot, string pluginsRoot, Action<string> log, string manualPatcherPath)
        {
            lock (PendingLock)
            {
                if (!HasPending(pendingRoot) || string.IsNullOrEmpty(pluginsRoot))
                    return false;

                string opsPath = Path.Combine(pendingRoot, OpsFileName);
                string pluginsFull = Path.GetFullPath(pluginsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                     Path.DirectorySeparatorChar;
                string stagedFull = Path.GetFullPath(Path.Combine(pendingRoot, "staged"))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string[] lines = File.ReadAllLines(opsPath, Encoding.UTF8);
                var remaining = new List<string>();
                if (!TryResolveVerifiedPatcherPath(pluginsRoot, out string patcherPath) ||
                    !string.Equals(patcherPath, manualPatcherPath, PathComparison)) patcherPath = null;
                // A PATCHER is only valid as the immediate companion of its SELF folder.
                bool appliedAny = false;

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string[] parts = line.Split('\t');
                    if (parts.Length < 4 || (parts[0] != "FILE" && parts[0] != "FOLDER"))
                    {
                        remaining.Add(line);
                        continue;
                    }

                    bool isFolder = parts[0] == "FOLDER";
                    bool selfUpdate = isFolder && parts.Length == 5 && parts[4] == "SELF";
                    if (parts.Length != 4 && !selfUpdate) { remaining.Add(line); continue; }
                    string companion = selfUpdate && i + 1 < lines.Length &&
                        lines[i + 1].StartsWith("PATCHER\t", StringComparison.Ordinal) ? lines[++i] : null;
                    void Defer()
                    {
                        remaining.Add(line);
                        if (companion != null) remaining.Add(companion);
                    }
                    string staged, target, replace;
                    try
                    {
                        staged = Path.GetFullPath(parts[1]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        target = Path.GetFullPath(parts[2]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        replace = Path.GetFullPath(parts[3]).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                    catch (Exception e)
                    {
                        log?.Invoke("invalid pending update path: " + e.Message);
                        Defer();
                        continue;
                    }
                    if (target.Length <= pluginsFull.Length || !target.StartsWith(pluginsFull, PathComparison) ||
                        replace.Length <= pluginsFull.Length || !replace.StartsWith(pluginsFull, PathComparison) ||
                        !IsUnlinkedPath(target) || !IsUnlinkedPath(replace))
                    {
                        log?.Invoke("refused unsafe pending mod update: " + target);
                        Defer();
                        continue;
                    }
                    if (staged.Length <= stagedFull.Length || !staged.StartsWith(stagedFull, PathComparison) ||
                        !IsUnlinkedPath(staged))
                    {
                        log?.Invoke("refused unsafe pending mod source: " + staged);
                        Defer();
                        continue;
                    }
                    string stagedPatcher = staged + PatcherSuffix;
                    if (companion != null)
                    {
                        string[] patch = companion.Split('\t');
                        if (patch.Length != 4 || patcherPath == null ||
                            !string.Equals(target, replace, PathComparison) ||
                            !string.Equals(patch[1], stagedPatcher, PathComparison) ||
                            !string.Equals(patch[2], patcherPath, PathComparison) ||
                            !string.Equals(patch[3], patcherPath, PathComparison) ||
                            !File.Exists(stagedPatcher) || !IsUnlinkedPath(stagedPatcher)
#if !HEADLESS_SERVER
                            || ModSessionFilter.TryFindSuppressedPluginInside(patcherPath, out _)
#endif
                            )
                        {
                            log?.Invoke("refused unsafe or unavailable pending patcher");
                            Defer();
                            continue;
                        }
                    }
                    if ((isFolder && !Directory.Exists(staged)) || (!isFolder && !File.Exists(staged))
#if !HEADLESS_SERVER
                        || ModSessionFilter.TryFindSuppressedPluginInside(target, out _)
                        || ModSessionFilter.TryFindSuppressedPluginInside(replace, out _)
#endif
                        )
                    {
                        Defer();
                        continue;
                    }

                    string backup = Path.Combine(pendingRoot, "_backup_" + i + "_" + Guid.NewGuid().ToString("N"));
                    bool movedOld = false;
                    bool oldWasDir = false;
                    try
                    {
                        if (selfUpdate && Directory.Exists(replace))
                        {
                            foreach (string pattern in new[] { "selected_avatar.txt", "*.bak" })
                                foreach (string file in Directory.GetFiles(replace, pattern))
                                {
                                    string copyTo = Path.Combine(staged, Path.GetFileName(file));
                                    if (!IsUnlinkedPath(file) || !IsUnlinkedPath(copyTo))
                                        throw new IOException("Refused linked local settings file.");
                                    File.Copy(file, copyTo, overwrite: true);
                                }
                        }
                        if (Directory.Exists(replace)) { Directory.Move(replace, backup); movedOld = true; oldWasDir = true; }
                        else if (File.Exists(replace)) { File.Move(replace, backup); movedOld = true; oldWasDir = false; }

                        if (!string.Equals(target, replace, StringComparison.OrdinalIgnoreCase) &&
                            (File.Exists(target) || Directory.Exists(target)))
                            throw new IOException("target occupied: " + target);

                        string parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                        if (isFolder) Directory.Move(staged, target);
                        else File.Move(staged, target);

                        if (companion != null)
                        {
                            try
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(patcherPath));
                                if (File.Exists(patcherPath)) File.Replace(stagedPatcher, patcherPath, null);
                                else File.Move(stagedPatcher, patcherPath);
                            }
                            catch
                            {
                                // Return the new folder to staging before restoring the old one.
                                Directory.Move(target, staged);
                                throw;
                            }
                        }
                        TryDeletePathSafe(backup);
                        appliedAny = true;
                    }
                    catch (Exception e)
                    {
                        if (movedOld)
                        {
                            try
                            {
                                if (oldWasDir && Directory.Exists(backup) && !Directory.Exists(replace)) Directory.Move(backup, replace);
                                else if (!oldWasDir && File.Exists(backup) && !File.Exists(replace)) File.Move(backup, replace);
                            }
                            catch (Exception restoreError)
                            {
                                log?.Invoke("original retained at " + backup + ": " + restoreError.Message);
                            }
                        }
                        log?.Invoke("pending mod update deferred (" + Path.GetFileName(target) + "): " + e.Message);
                        Defer();
                    }
                }

                TryDeletePathSafe(Path.Combine(pendingRoot, "_trash"));
                try { Directory.Delete(Path.Combine(pendingRoot, "_selfupdate_tmp"), false); } catch { }
                if (remaining.Count == 0)
                {
                    TryDeletePathSafe(opsPath);
                    try { Directory.Delete(Path.Combine(pendingRoot, "staged"), false); } catch { }
                }
                else
                {
                    PublishOperations(opsPath, remaining);
                }

                return appliedAny;
            }
        }

        internal static Func<bool> RelaunchHelperOverride = null;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string module);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        internal static bool CanRelaunchHelper()
        {
            var canRelaunch = RelaunchHelperOverride;
            if (canRelaunch != null) return canRelaunch();
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
            try
            {
                // Wine may expose a powershell.exe stub that cannot run the exit helper.
                foreach (string name in new[] { "STEAM_COMPAT_DATA_PATH", "PROTON_VERSION", "WINEPREFIX", "WINELOADER" })
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) return false;
                IntPtr ntdll = GetModuleHandleW("ntdll.dll");
                if (ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero)
                    return false;

                string psExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe");
                return File.Exists(psExe);
            }
            catch { return false; }
        }

        internal static string CollectPreservedRelaunchArgs(string[] commandLineArgs)
        {
            if (commandLineArgs == null || commandLineArgs.Length <= 1) return "";
            var parts = new List<string>();
            for (int i = 1; i < commandLineArgs.Length; i++)
            {
                string arg = commandLineArgs[i];
                if (string.IsNullOrEmpty(arg)) continue;
                if (string.Equals(arg, "-coop-slot", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-coop-client", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-coop-profile", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-coop-name", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= commandLineArgs.Length || string.IsNullOrEmpty(commandLineArgs[i + 1]) ||
                        commandLineArgs[i + 1].StartsWith("-", StringComparison.Ordinal)) continue;
                    string val = commandLineArgs[++i];
                    if (val.IndexOf('"') >= 0 ||
                        val.IndexOf('\r') >= 0 || val.IndexOf('\n') >= 0 || val.IndexOf('\t') >= 0)
                        continue;
                    if (val.IndexOf(' ') >= 0)
                    {
                        int trailing = val.Length - val.TrimEnd('\\').Length;
                        val = "\"" + val + new string('\\', trailing) + "\"";
                    }
                    parts.Add(arg + " " + val);
                }
            }
            return string.Join(" ", parts.ToArray());
        }

        /// <summary>Spawns the detached exit applier (and optional game relauncher) once when <c>Sailwind.exe</c> is shutting down.</summary>
        public static void LaunchOnExit(
            string pendingRoot,
            string pluginsRoot,
            Action<string> log = null,
            string relaunchExe = null,
            string relaunchPreloader = null,
            string sessionToken = null,
            string stagedSessionFilterPath = null,
            string sessionFilterTargetPath = null,
            string extraRelaunchArgs = null,
            string manualPatcherPath = null)
        {
            try
            {
                string cleanExe = null;
                if (!string.IsNullOrWhiteSpace(relaunchExe))
                {
                    try
                    {
                        string candidate = Path.GetFullPath(relaunchExe);
                        if (candidate.IndexOf('"') < 0 && candidate.IndexOf('\r') < 0 && candidate.IndexOf('\n') < 0 && File.Exists(candidate))
                            cleanExe = candidate;
                    }
                    catch { cleanExe = null; }
                }

#if !HEADLESS_SERVER
                string cleanToken = ModSessionFilter.IsValidToken(sessionToken) ? sessionToken : null;
#else
                string cleanToken = null;
#endif
                string cleanStagedFilter = null;
                string cleanFilterTarget = null;
                if (!string.IsNullOrWhiteSpace(stagedSessionFilterPath) && !string.IsNullOrWhiteSpace(sessionFilterTargetPath))
                {
                    try
                    {
                        string s = Path.GetFullPath(stagedSessionFilterPath);
                        string t = Path.GetFullPath(sessionFilterTargetPath);
                        if (s.IndexOf('"') < 0 && t.IndexOf('"') < 0 && s.IndexOf('\r') < 0 && t.IndexOf('\r') < 0 &&
                            s.IndexOf('\n') < 0 && t.IndexOf('\n') < 0)
                        {
                            cleanStagedFilter = s;
                            cleanFilterTarget = t;
                        }
                    }
                    catch { }
                }

                bool hasPending = HasPending(pendingRoot);
                bool hasStagedFilter = !string.IsNullOrEmpty(cleanStagedFilter) && !string.IsNullOrEmpty(cleanFilterTarget);
                bool wantsRelaunch = !string.IsNullOrEmpty(cleanExe);
                if ((!hasPending && !wantsRelaunch && !hasStagedFilter) || string.IsNullOrEmpty(pendingRoot) || string.IsNullOrEmpty(pluginsRoot))
                    return;
                if (Interlocked.Exchange(ref _exitApplierLaunched, 1) != 0)
                    return;

                // Native Linux and Wine/Proton cannot rely on the Windows exit helper.
                if (!CanRelaunchHelper())
                {
                    using var fallbackLease = ManagedModOverrides.LockProfile(pendingRoot);
                    if (HasPending(pendingRoot)) TryApplyPendingLocked(pendingRoot, pluginsRoot, log, manualPatcherPath);
                    if (hasStagedFilter && !HasPending(pendingRoot))
                    {
                        // Replace/rename must be local to the destination volume. Keep the staged
                        // file and the previous filter intact if publication is denied.
                        string temp = cleanFilterTarget + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(cleanFilterTarget));
                            File.Copy(cleanStagedFilter, temp);
                            if (File.Exists(cleanFilterTarget)) File.Replace(temp, cleanFilterTarget, null);
                            else File.Move(temp, cleanFilterTarget);
                            TryDeletePathSafe(cleanStagedFilter);
                        }
                        catch (Exception e) { log?.Invoke("could not publish session filter: " + e.Message); }
                        finally { TryDeletePathSafe(temp); }
                    }
                    Interlocked.Exchange(ref _exitApplierLaunched, 0);
                    return;
                }

                using (ManagedModOverrides.LockProfile(pendingRoot))
                {
                    string cleanPending = Path.GetFullPath(pendingRoot).TrimEnd('\\', '/');
                    string cleanPlugins = Path.GetFullPath(pluginsRoot).TrimEnd('\\', '/');
                    string scriptPath = Path.Combine(cleanPending, ScriptFileName);
                    string opsPath = Path.Combine(cleanPending, OpsFileName);
                    if (cleanPending.IndexOf('"') >= 0 || cleanPlugins.IndexOf('"') >= 0)
                        throw new InvalidDataException("unsupported quote character in path");

                    Directory.CreateDirectory(cleanPending);
                    PublishOperations(scriptPath, new List<string> { ApplyScriptBody });

                    string psExe = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        @"WindowsPowerShell\v1.0\powershell.exe");

                    int pid = Process.GetCurrentProcess().Id;
                    string args = "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" +
                                  scriptPath + "\" -TargetPid " + pid +
                                  " -OpsFile \"" + opsPath + "\"" +
                                  " -PluginsRoot \"" + cleanPlugins + "\"" +
                                  " -PendingDir \"" + cleanPending + "\"";
                    if (manualPatcherPath != null && TryResolveVerifiedPatcherPath(pluginsRoot, out string verified) &&
                        string.Equals(verified, manualPatcherPath, PathComparison))
                        args += " -ManualPatcherPath \"" + verified + "\"";
                    if (wantsRelaunch)
                        args += " -RelaunchExe \"" + cleanExe + "\"";
                    if (wantsRelaunch && !string.IsNullOrEmpty(relaunchPreloader) &&
                        relaunchPreloader.IndexOf('"') < 0 && File.Exists(relaunchPreloader))
                        args += " -RelaunchPreloader \"" + relaunchPreloader + "\"";
                    if (!string.IsNullOrEmpty(cleanToken))
                        args += " -SessionToken \"" + cleanToken + "\"";
                    if (hasStagedFilter)
                        args += " -StagedSessionFilter \"" + cleanStagedFilter + "\" -SessionFilterTarget \"" + cleanFilterTarget + "\"";
                    if (wantsRelaunch && !string.IsNullOrWhiteSpace(extraRelaunchArgs))
                        args += EncodeRelaunchArgs(extraRelaunchArgs);
                    var psi = new ProcessStartInfo
                    {
                        FileName = psExe,
                        Arguments = args,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    // Doorstop marks its own process, and a previous launch must not leak an old session token.
                    foreach (string name in new System.Collections.ArrayList(psi.EnvironmentVariables.Keys))
                        if (name.StartsWith("DOORSTOP_", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, "SAILWINDCOOP_MOD_SESSION", StringComparison.OrdinalIgnoreCase))
                            psi.EnvironmentVariables.Remove(name);
#if !HEADLESS_SERVER
                    const string protectedPaths = "SAILWINDCOOP_PROTECTED_PLUGINS";
                    psi.EnvironmentVariables.Remove(protectedPaths);
                    var hidden = ModSessionFilter.ActiveSuppressedPluginPaths();
                    if (hidden.Count != 0)
                        psi.EnvironmentVariables[protectedPaths] = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                            string.Join("\n", hidden.ConvertAll(x => x.FullPath).ToArray())));
#endif
                    Process.Start(psi);
                    log?.Invoke(!wantsRelaunch
                        ? "scheduled pending mod updates to finish after Sailwind exits"
                        : hasPending
                            ? "scheduled pending mod updates and game relaunch after Sailwind exits"
                            : "scheduled game relaunch after Sailwind exits");
                }
            }
            catch (Exception e)
            {
                Interlocked.Exchange(ref _exitApplierLaunched, 0);
                log?.Invoke("failed to launch pending mod update applier: " + e.Message);
            }
        }

        // Windows PowerShell -File interprets a leading '-' as a parameter name, even
        // when quoted. Keep this a single argument through both command-line parsers.
        internal static string EncodeRelaunchArgs(string args) =>
            " -ExtraRelaunchArgs b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(args));

        private static bool ContainsBadTsvChars(string s)
            => string.IsNullOrEmpty(s) || s.IndexOf('\t') >= 0 || s.IndexOf('\r') >= 0 || s.IndexOf('\n') >= 0;

        private static void TryDeletePathSafe(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }
}
