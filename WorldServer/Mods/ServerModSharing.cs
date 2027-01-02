#if !THUNDERSTORE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
#if HEADLESS_SERVER
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
#endif

namespace SailwindCoop.WorldServer
{
    internal sealed class OfferedModItem
    {
        public ModEntry Entry;
        public string BasePluginsRoot = "";
        public string SnapshotRoot = "";
    }

    internal sealed partial class ServerModCatalogSnapshot
    {
        public OfferedModItem[] Items = Array.Empty<OfferedModItem>();
        public string ResolvedSourceDir = "";
        public string Stamp = "";
        public int TotalFiles;
        public long TotalBytes;
    }

    /// <summary>
    /// Discovers, hashes, and streams client BepInEx mods on a Dedicated or Embedded WorldServer
    /// for Full-edition clients (compiled only when THUNDERSTORE is not defined).
    /// Supports both Sailwind Server Panel's <c>mods/installed/&lt;id&gt;/{manifest.json,payload}</c> store
    /// and a standalone <c>client_mods/</c> (<c>BepInEx/plugins</c>-style) folder, plus live host plugins
    /// supplied by an in-game EmbeddedHostController.
    /// </summary>
    internal sealed partial class ServerModSharing : IDisposable
    {
        public const int ChunksPerTick = 64;
        public const int MaxRawBytesPerTick = 2 * 1024 * 1024;
        public const int MaxQueuedPacketsPerLane = 64;
        public const int RelayChunksPerTick = 8;
        public const int RelayMaxReliableQueue = 24;
        public const int MaxFilesPerTick = 16;
        public const int MaxQueuedRequests = 16;
        public const ushort CancelIndex = ushort.MaxValue;
        private const long MinRescanIntervalMs = 1500L;

        private static readonly StringComparison PathComparison =
            Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        private sealed class QueuedFileRequest
        {
            public string FilePath;
            public ModListFile TargetFile;
            public ushort Mod;
            public ushort File;
            public ushort TransferId;
        }

        private sealed class SessionUploadState
        {
            public uint SessionId;
            public ModUpload Active;
            public readonly Queue<QueuedFileRequest> Queue = new Queue<QueuedFileRequest>();
            public long QueuedBytes;
            public int NextLane;
        }

        private readonly Dictionary<uint, SessionUploadState> _uploads = new Dictionary<uint, SessionUploadState>();
        private readonly List<uint> _finished = new List<uint>();
        private Func<bool> _explicitShareEnabledProvider;
        private long _lastScanCheckMs = -10000L;

        public bool IsShareEnabled
        {
            get
            {
                if (_hasExplicitSource && _explicitShareEnabledProvider != null)
                {
                    try { return _explicitShareEnabledProvider(); }
                    catch { return false; }
                }
                return _config.ShareMods;
            }
        }

        public void Invalidate()
        {
            _cacheDirty = true;
            _lastScanCheckMs = -10000L;
        }

        private ServerModCatalogSnapshot GetDirectorySnapshot(long nowMs)
        {
            if (!_cacheDirty && nowMs - _lastScanCheckMs < MinRescanIntervalMs)
                return _cached;

            _lastScanCheckMs = nowMs;
            string sourceDir = ResolveClientModsDirectory();
            string stamp = ComputeDirectoryStamp(sourceDir);
            if (!_cacheDirty && string.Equals(stamp, _cached.Stamp, StringComparison.Ordinal))
                return _cached;

            _cached = BuildDirectorySnapshot(sourceDir, stamp);
            _cacheDirty = false;
            return _cached;
        }

        public void OnFileRequest(WorldClientSession session, ModFileRequestMsg msg, IWorldServerTransport transport, long nowMs, bool isDraining = false)
        {
            if (session == null || msg == null || transport == null)
                return;

            if (msg.Mod == CancelIndex && msg.File == CancelIndex)
            {
                DropSession(session.SessionId);
                return;
            }

            try
            {
                if (isDraining)
                    throw new InvalidOperationException("server is draining");
                if (!IsShareEnabled)
                    throw new InvalidOperationException("mod sharing is disabled on this server");

                ServerModCatalogSnapshot catalog = session.OfferedModCatalog;
                if (catalog == null || catalog.Items == null || msg.Mod >= catalog.Items.Length)
                    throw new IndexOutOfRangeException("mod index " + msg.Mod);

                OfferedModItem item = catalog.Items[msg.Mod];
                ModEntry entry = item?.Entry;
                if (entry == null || !entry.Complete || entry.Files == null || msg.File >= entry.Files.Length)
                    throw new IndexOutOfRangeException("file index " + msg.File + " of mod " + msg.Mod);

                var targetFile = entry.Files[msg.File];
                _uploads.TryGetValue(session.SessionId, out SessionUploadState existing);
                int pendingCount = existing != null ? existing.Queue.Count : 0;
                long pendingBytes = existing != null ? existing.QueuedBytes : 0L;

                int maxRequests = Math.Max(32, catalog.TotalFiles * 2 + 8);
                long maxBytes = Math.Max(16L * 1024 * 1024, catalog.TotalBytes * 2L);
                if (session.ModSyncFileRequests + pendingCount >= maxRequests ||
                    session.ModSyncBytesSent + pendingBytes + targetFile.Size > maxBytes)
                {
                    throw new InvalidOperationException("mod download quota exceeded for this join session");
                }

                if (existing != null)
                {
                    if (existing.Queue.Count >= MaxQueuedRequests)
                        throw new InvalidOperationException("too many queued mod file requests");
                    if (msg.TransferId != 0)
                    {
                        if (existing.Active != null && existing.Active.TransferId == msg.TransferId)
                            throw new InvalidOperationException("duplicate transfer id " + msg.TransferId);
                        foreach (QueuedFileRequest q in existing.Queue)
                            if (q.TransferId == msg.TransferId)
                                throw new InvalidOperationException("duplicate transfer id " + msg.TransferId);
                    }
                }

                string snapshotRoot = !string.IsNullOrWhiteSpace(item.SnapshotRoot)
                    ? item.SnapshotRoot
                    : item.BasePluginsRoot;
                if (string.IsNullOrWhiteSpace(item.BasePluginsRoot) ||
                    string.IsNullOrWhiteSpace(snapshotRoot) ||
                    HasReparsePoint(snapshotRoot) ||
                    HasReparsePoint(item.BasePluginsRoot))
                {
                    throw new IOException("mod source root is unavailable");
                }

                string modRoot = string.IsNullOrEmpty(entry.Folder)
                    ? Path.GetFullPath(item.BasePluginsRoot)
                    : ModPathRules.Resolve(item.BasePluginsRoot, entry.Folder);

                if (!string.IsNullOrEmpty(entry.Folder) && HasReparsePoint(modRoot))
                    throw new IOException("mod folder contains a symlink or reparse point");

                string filePath = ModPathRules.Resolve(modRoot, targetFile.Path);
                if (HasReparsePointBetween(snapshotRoot, filePath))
                    throw new IOException("mod file path traverses a symlink or reparse point");

                if (existing == null)
                {
                    var upload = new ModUpload(filePath, targetFile, msg.Mod, msg.File, msg.TransferId);
                    existing = new SessionUploadState
                    {
                        SessionId = session.SessionId,
                        Active = upload,
                    };
                    _uploads[session.SessionId] = existing;
                    session.ModSyncFileRequests++;
                    session.ModSyncBytesSent += targetFile.Size;
                }
                else if (existing.Active == null && existing.Queue.Count == 0)
                {
                    existing.Active = new ModUpload(filePath, targetFile, msg.Mod, msg.File, msg.TransferId);
                    session.ModSyncFileRequests++;
                    session.ModSyncBytesSent += targetFile.Size;
                }
                else
                {
                    existing.Queue.Enqueue(new QueuedFileRequest
                    {
                        FilePath = filePath,
                        TargetFile = targetFile,
                        Mod = msg.Mod,
                        File = msg.File,
                        TransferId = msg.TransferId,
                    });
                    existing.QueuedBytes += targetFile.Size;
                }

                session.ModCheckLastProgressMs = Math.Max(1L, nowMs);
            }
            catch (Exception ex)
            {
                _log?.Invoke("Refused mod file request (mod=" + msg.Mod + ", file=" + msg.File +
                    ", peer=" + session.SessionId + "): " + ex.Message);
                transport.SendToPeer(
                    session.SessionId,
                    PeerExt.FileTransferChannel,
                    DeliveryMethod.ReliableOrdered,
                    new ModFileEndMsg { Mod = msg.Mod, File = msg.File, TransferId = msg.TransferId, Ok = false });
            }
        }

        public void PumpUploads(IDictionary<uint, WorldClientSession> sessionsById, IWorldServerTransport transport, long nowMs, bool isDraining = false)
        {
            if (_uploads.Count == 0 || sessionsById == null || transport == null)
                return;

            if (!IsShareEnabled || isDraining)
            {
                AbortAllUploads(transport);
                return;
            }

            _finished.Clear();
            LiteNetLibWorldTransport liteNet = transport as LiteNetLibWorldTransport;

            foreach (KeyValuePair<uint, SessionUploadState> pair in _uploads)
            {
                SessionUploadState state = pair.Value;
                if (!sessionsById.TryGetValue(pair.Key, out WorldClientSession sess) ||
                    sess == null ||
                    sess.Stage != PeerJoinStage.CheckingMods)
                {
                    _finished.Add(pair.Key);
                    continue;
                }

                bool isRelay = liteNet != null && liteNet.IsRelaySession(pair.Key);
                int maxChunks = isRelay ? RelayChunksPerTick : ChunksPerTick;
                int chunksSent = 0;
                int rawBytesProcessed = 0;
                int filesFinished = 0;
                bool saturated = false;

                while (chunksSent < maxChunks && rawBytesProcessed < MaxRawBytesPerTick && filesFinished < MaxFilesPerTick && !saturated)
                {
                    if (state.Active == null)
                    {
                        if (state.Queue.Count == 0)
                        {
                            _finished.Add(pair.Key);
                            break;
                        }
                        QueuedFileRequest next = state.Queue.Dequeue();
                        state.QueuedBytes = Math.Max(0L, state.QueuedBytes - next.TargetFile.Size);
                        try
                        {
                            state.Active = new ModUpload(next.FilePath, next.TargetFile, next.Mod, next.File, next.TransferId);
                            rawBytesProcessed += state.Active.RawBytesRead;
                            sess.ModSyncFileRequests++;
                            sess.ModSyncBytesSent += next.TargetFile.Size;
                        }
                        catch (Exception ex)
                        {
                            _log?.Invoke("Failed opening queued mod=" + next.Mod + " file=" + next.File +
                                " for peer=" + pair.Key + ": " + ex.Message);
                            SendRefusedEnd(transport, pair.Key, next.Mod, next.File, next.TransferId);
                            FailQueuedRequests(transport, pair.Key, state);
                            _finished.Add(pair.Key);
                            break;
                        }
                    }

                    ModUpload file = state.Active;
                    try
                    {
                        while (chunksSent < maxChunks && rawBytesProcessed < MaxRawBytesPerTick && !file.Done)
                        {
                            byte lane;
                            DeliveryMethod method;
                            if (isRelay)
                            {
                                if (liteNet.GetReliableQueueCount(pair.Key, PeerExt.FileTransferChannel, ordered: true) >= RelayMaxReliableQueue)
                                {
                                    saturated = true;
                                    break;
                                }
                                lane = PeerExt.FileTransferChannel;
                                method = DeliveryMethod.ReliableOrdered;
                            }
                            else
                            {
                                if (!TryPickDirectLane(liteNet, pair.Key, ref state.NextLane, out lane))
                                {
                                    saturated = true;
                                    break;
                                }
                                method = DeliveryMethod.ReliableUnordered;
                            }

                            int rawBefore = file.RawBytesRead;
                            byte[] data = file.NextChunk(out int index);
                            rawBytesProcessed += Math.Max(0, file.RawBytesRead - rawBefore);
                            transport.SendToPeer(
                                pair.Key,
                                lane,
                                method,
                                new ModFileChunkMsg
                                {
                                    Mod = file.Mod,
                                    File = file.File,
                                    TransferId = file.TransferId,
                                    Encoding = file.Encoding,
                                    Index = index,
                                    Data = data,
                                });
                            chunksSent++;
                            sess.ModCheckLastProgressMs = Math.Max(1L, nowMs);
                        }

                        if (!file.Done)
                            break;

                        transport.SendToPeer(
                            pair.Key,
                            PeerExt.FileTransferChannel,
                            DeliveryMethod.ReliableOrdered,
                            new ModFileEndMsg
                            {
                                Mod = file.Mod,
                                File = file.File,
                                TransferId = file.TransferId,
                                Ok = true,
                                Encoding = file.Encoding,
                                TotalChunks = file.ChunksSent,
                            });
                        sess.ModCheckLastProgressMs = Math.Max(1L, nowMs);
                        try { file.Dispose(); } catch { }
                        state.Active = null;
                        filesFinished++;
                        if (state.Queue.Count == 0)
                        {
                            _finished.Add(pair.Key);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke("Failed streaming mod=" + file.Mod + " file=" + file.File +
                            " to peer=" + pair.Key + ": " + ex.Message);
                        SendRefusedEnd(transport, pair.Key, file.Mod, file.File, file.TransferId);
                        FailQueuedRequests(transport, pair.Key, state);
                        _finished.Add(pair.Key);
                        break;
                    }
                }
            }

            for (int i = 0; i < _finished.Count; i++)
                DropSession(_finished[i]);
        }

        // Strict round-robin with per-lane backpressure keeps all 4 lanes full on healthy links
        // while mathematically bounding cross-lane skew if one lane drops a packet and stalls.
        private static bool TryPickDirectLane(LiteNetLibWorldTransport liteNet, uint sessionId, ref int nextLane, out byte lane)
        {
            const int count = PeerExt.ChannelCount;
            int candidate = nextLane % count;
            if (liteNet != null && liteNet.GetReliableQueueCount(sessionId, (byte)candidate, ordered: false) >= MaxQueuedPacketsPerLane)
            {
                lane = 0;
                return false;
            }
            lane = (byte)candidate;
            nextLane = (candidate + 1) % count;
            return true;
        }

        private static void SendRefusedEnd(IWorldServerTransport transport, uint sessionId, ushort mod, ushort file, ushort transferId)
        {
            if (transport == null) return;
            try
            {
                transport.SendToPeer(
                    sessionId,
                    PeerExt.FileTransferChannel,
                    DeliveryMethod.ReliableOrdered,
                    new ModFileEndMsg { Mod = mod, File = file, TransferId = transferId, Ok = false });
            }
            catch { }
        }

        private static void FailQueuedRequests(IWorldServerTransport transport, uint sessionId, SessionUploadState state)
        {
            while (state.Queue.Count > 0)
            {
                QueuedFileRequest q = state.Queue.Dequeue();
                SendRefusedEnd(transport, sessionId, q.Mod, q.File, q.TransferId);
            }
            state.QueuedBytes = 0L;
        }

        public void AbortAllUploads(IWorldServerTransport transport)
        {
            if (_uploads.Count == 0)
                return;

            foreach (KeyValuePair<uint, SessionUploadState> pair in _uploads)
            {
                SessionUploadState state = pair.Value;
                if (state.Active != null)
                    SendRefusedEnd(transport, pair.Key, state.Active.Mod, state.Active.File, state.Active.TransferId);
                FailQueuedRequests(transport, pair.Key, state);
                try { state.Active?.Dispose(); } catch { }
            }
            _uploads.Clear();
        }

        public void DropSession(uint sessionId)
        {
            if (!_uploads.TryGetValue(sessionId, out SessionUploadState state))
                return;
            try { state.Active?.Dispose(); } catch { }
            state.Queue.Clear();
            state.QueuedBytes = 0L;
            _uploads.Remove(sessionId);
        }

        public void Dispose()
        {
            foreach (SessionUploadState state in _uploads.Values)
            {
                try { state.Active?.Dispose(); } catch { }
                state.Queue.Clear();
                state.QueuedBytes = 0L;
            }
            _uploads.Clear();
        }

        private string ResolveBaseConfigDirectory()
        {
            if (!string.IsNullOrWhiteSpace(_config.ConfigFilePath))
            {
                string dir = Path.GetDirectoryName(_config.ConfigFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    return Path.GetFullPath(dir);
            }
            if (!string.IsNullOrWhiteSpace(_config.SecondarySaveSearchDir))
                return Path.GetFullPath(_config.SecondarySaveSearchDir);
            if (!string.IsNullOrWhiteSpace(_worldDir))
                return Path.GetFullPath(_worldDir);
            return Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory ?? ".");
        }

        internal string ResolveClientModsDirectory()
        {
            string baseDir = ResolveBaseConfigDirectory();
            string configured = (_config.ClientModsDirectory ?? "").Trim();
            if (configured.Length > 0)
            {
                if (!TryValidateClientModsDirectory(baseDir, configured, out string validatedDir, out string rejectReason))
                {
                    _log?.Invoke("[ModSharing] Rejected ClientModsDirectory '" + configured + "': " + rejectReason);
                    return "";
                }
                return validatedDir;
            }

            string localClientMods = Path.Combine(baseDir, "client_mods");
            if (DirectoryHasModCandidates(localClientMods) &&
                TryValidateClientModsDirectory(baseDir, localClientMods, out string validatedLocal, out _))
            {
                return validatedLocal;
            }

            try
            {
                string panelInstalled = Path.GetFullPath(Path.Combine(baseDir, "..", "mods", "installed"));
                if (Directory.Exists(panelInstalled) &&
                    TryValidateClientModsDirectory(baseDir, panelInstalled, out string validatedPanel, out _))
                {
                    return validatedPanel;
                }
            }
            catch { }

            return TryValidateClientModsDirectory(baseDir, localClientMods, out string fallbackLocal, out _)
                ? fallbackLocal
                : "";
        }

        private bool TryValidateClientModsDirectory(string baseDir, string candidateRaw, out string fullModsDir, out string rejectReason)
        {
            fullModsDir = "";
            rejectReason = "";
            if (string.IsNullOrWhiteSpace(candidateRaw))
            {
                rejectReason = "empty path";
                return false;
            }

            string raw = candidateRaw.Trim();
            if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
            {
                rejectReason = "UNC network paths are not permitted";
                return false;
            }
            if (raw.Length >= 2 && char.IsLetter(raw[0]) && raw[1] == ':' &&
                (raw.Length == 2 || (raw[2] != '\\' && raw[2] != '/')))
            {
                rejectReason = "drive-relative paths are not permitted";
                return false;
            }

            string resolved;
            try
            {
                resolved = Path.IsPathRooted(raw)
                    ? Path.GetFullPath(raw)
                    : Path.GetFullPath(Path.Combine(baseDir, raw));
            }
            catch (Exception ex)
            {
                rejectReason = ex.Message;
                return false;
            }

            string trimmedResolved = TrimNonRootSep(resolved);
            string root = TrimNonRootSep(Path.GetPathRoot(trimmedResolved) ?? "");
            if (!string.IsNullOrEmpty(root) && string.Equals(trimmedResolved, root, PathComparison))
            {
                rejectReason = "filesystem root directory is not permitted";
                return false;
            }

            string trimmedBase = TrimNonRootSep(Path.GetFullPath(baseDir));
            if (IsSameOrAncestorDirectory(trimmedResolved, trimmedBase))
            {
                rejectReason = "cannot point to or contain the server configuration directory";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_worldDir))
            {
                string trimmedWorld = TrimNonRootSep(Path.GetFullPath(_worldDir));
                if (IsSameOrAncestorDirectory(trimmedResolved, trimmedWorld))
                {
                    rejectReason = "cannot point to or contain the active world directory";
                    return false;
                }

                string[] reservedWorldDirs = { "generations", "operations", "checkpoints", "logs", "backups", "plugin_data" };
                for (int i = 0; i < reservedWorldDirs.Length; i++)
                {
                    string reserved = TrimNonRootSep(Path.GetFullPath(Path.Combine(trimmedWorld, reservedWorldDirs[i])));
                    if (IsSameOrAncestorDirectory(trimmedResolved, reserved) || IsSameOrAncestorDirectory(reserved, trimmedResolved))
                    {
                        rejectReason = "cannot overlap internal world persistence folder '" + reservedWorldDirs[i] + "'";
                        return false;
                    }
                }
            }

            string[] reservedServerDirs = { "logs", "server_plugins", "backups", "staging" };
            for (int i = 0; i < reservedServerDirs.Length; i++)
            {
                string reserved = TrimNonRootSep(Path.GetFullPath(Path.Combine(trimmedBase, reservedServerDirs[i])));
                if (IsSameOrAncestorDirectory(trimmedResolved, reserved) || IsSameOrAncestorDirectory(reserved, trimmedResolved))
                {
                    rejectReason = "cannot overlap internal server folder '" + reservedServerDirs[i] + "'";
                    return false;
                }
            }

            if (HasReparsePoint(trimmedResolved))
            {
                rejectReason = "directory is a symlink or reparse point";
                return false;
            }

            string commonBase = FindCommonDirectoryAncestor(trimmedBase, trimmedResolved);
            if (!string.IsNullOrEmpty(commonBase) &&
                !string.Equals(commonBase, root, PathComparison) &&
                HasReparsePointBetween(commonBase, trimmedResolved, checkRoot: false))
            {
                rejectReason = "path traverses a symlink or reparse point";
                return false;
            }

            fullModsDir = trimmedResolved;
            return true;
        }

        private static bool IsSameOrAncestorDirectory(string candidateAncestor, string targetDir)
        {
            if (string.IsNullOrEmpty(candidateAncestor) || string.IsNullOrEmpty(targetDir))
                return false;
            string anc = TrimNonRootSep(candidateAncestor);
            string tgt = TrimNonRootSep(targetDir);
            if (string.Equals(anc, tgt, PathComparison))
                return true;
            string prefix = anc.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? anc
                : (anc + Path.DirectorySeparatorChar);
            return tgt.StartsWith(prefix, PathComparison);
        }

        private static string FindCommonDirectoryAncestor(string pathA, string pathB)
        {
            if (string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB))
                return "";
            string cur = TrimNonRootSep(pathA);
            while (!string.IsNullOrEmpty(cur))
            {
                if (IsSameOrAncestorDirectory(cur, pathB))
                    return cur;
                string parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, PathComparison))
                    break;
                cur = TrimNonRootSep(parent);
            }
            return "";
        }

        private static bool DirectoryHasModCandidates(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return false;
                if (Directory.GetDirectories(dir).Length > 0) return true;
                if (Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Length > 0) return true;
            }
            catch { }
            return false;
        }

        private static string ComputeDirectoryStamp(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return "empty";

            try
            {
                string fullRoot = TrimNonRootSep(Path.GetFullPath(dir));
                if (HasReparsePoint(fullRoot))
                    return "reparse:" + fullRoot;

                var sb = new StringBuilder(512);
                sb.Append(fullRoot).Append('|');
                int prefixLen = fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? fullRoot.Length
                    : (fullRoot.Length + 1);

                var stack = new Stack<string>();
                stack.Push(fullRoot);

                while (stack.Count > 0)
                {
                    string cur = stack.Pop();
                    string relDir = cur.Length >= prefixLen
                        ? cur.Substring(prefixLen).Replace(Path.DirectorySeparatorChar, '/')
                        : "";
                    sb.Append('D').Append(relDir).Append('@').Append(Directory.GetLastWriteTimeUtc(cur).Ticks).Append(';');

                    string[] files = Directory.GetFiles(cur);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int f = 0; f < files.Length; f++)
                    {
                        string fp = files[f];
                        string fn = Path.GetFileName(fp);
                        if (string.IsNullOrEmpty(fn) || fn.StartsWith(ModCatalog.MarkerPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (HasReparsePoint(fp))
                        {
                            sb.Append("!F").Append(fn).Append(';');
                            continue;
                        }
                        var fi = new FileInfo(fp);
                        string relFile = fp.Length >= prefixLen
                            ? fp.Substring(prefixLen).Replace(Path.DirectorySeparatorChar, '/')
                            : fn;
                        sb.Append('F').Append(relFile).Append('=').Append(fi.Length).Append('@').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
                    }

                    string[] subDirs = Directory.GetDirectories(cur);
                    Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
                    for (int d = subDirs.Length - 1; d >= 0; d--)
                    {
                        string sub = subDirs[d];
                        string name = Path.GetFileName(sub);
                        if (string.IsNullOrEmpty(name) || name[0] == '.' ||
                            string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (HasReparsePoint(sub))
                        {
                            sb.Append("!D").Append(name).Append(';');
                            continue;
                        }
                        stack.Push(sub);
                    }
                }

                return sb.ToString();
            }
            catch
            {
                return "err:" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            }
        }

        partial void AttachExplicitSource(ServerModCatalogSnapshot snapshot, string pluginsRoot)
        {
            string root = TrimNonRootSep(Path.GetFullPath(pluginsRoot));
            snapshot.ResolvedSourceDir = root;
            snapshot.Stamp = "explicit";
            snapshot.Items = new OfferedModItem[snapshot.Entries.Length];
            for (int i = 0; i < snapshot.Entries.Length; i++)
            {
                ModEntry entry = snapshot.Entries[i];
                snapshot.Items[i] = new OfferedModItem { Entry = entry, BasePluginsRoot = root, SnapshotRoot = root };
                AccumulateCatalogTotals(entry, ref snapshot.TotalFiles, ref snapshot.TotalBytes);
            }
        }

        private ServerModCatalogSnapshot BuildDirectorySnapshot(string sourceDir, string stamp)
        {
            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
            {
                return new ServerModCatalogSnapshot
                {
                    ResolvedSourceDir = sourceDir ?? "",
                    Stamp = stamp ?? "empty",
                };
            }

            if (HasReparsePoint(sourceDir))
            {
                _log?.Invoke("[ModSharing] Refusing client mods directory with symlink/reparse point: " + sourceDir);
                return ServerModCatalogSnapshot.Empty;
            }

            var collected = new SortedDictionary<string, OfferedModItem>(StringComparer.OrdinalIgnoreCase);
            var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var flatDirsToInspect = new List<string>();
            bool checkRootDlls = true;

            try
            {
                string[] topDirs = Directory.GetDirectories(sourceDir);
                Array.Sort(topDirs, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < topDirs.Length; i++)
                {
                    string subDir = topDirs[i];
                    string subName = Path.GetFileName(subDir);
                    if (string.IsNullOrEmpty(subName) || subName[0] == '.' ||
                        string.Equals(subName, "__MACOSX", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (HasReparsePoint(subDir))
                    {
                        _log?.Invoke("[ModSharing] Skipping symlinked mod folder: " + subName);
                        continue;
                    }

                    string payloadDir = Path.Combine(subDir, "payload");
                    string manifestPath = Path.Combine(subDir, "manifest.json");
                    if (Directory.Exists(payloadDir))
                    {
                        checkRootDlls = false;
                        ScanPanelModDirectory(sourceDir, subName, manifestPath, payloadDir, collected, seenGuids);
                    }
                    else
                    {
                        flatDirsToInspect.Add(subDir);
                    }
                }

                if (flatDirsToInspect.Count > 0 || checkRootDlls)
                {
                    ScanFlatPluginsDirectory(sourceDir, sourceDir, flatDirsToInspect, checkRootDlls, collected, seenGuids);
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("[ModSharing] Error scanning client mods directory '" + sourceDir + "': " + ex.Message);
            }

            if (collected.Count == 0)
            {
                return new ServerModCatalogSnapshot
                {
                    ResolvedSourceDir = sourceDir,
                    Stamp = stamp,
                };
            }

            var items = new List<OfferedModItem>(collected.Count);
            var entries = new List<ModEntry>(collected.Count);
            int totalFiles = 0;
            long totalBytes = 0L;
            foreach (KeyValuePair<string, OfferedModItem> kv in collected)
            {
                items.Add(kv.Value);
                entries.Add(kv.Value.Entry);
                AccumulateCatalogTotals(kv.Value.Entry, ref totalFiles, ref totalBytes);
            }

            return new ServerModCatalogSnapshot
            {
                Items = items.ToArray(),
                Entries = entries.ToArray(),
                ResolvedSourceDir = sourceDir,
                Stamp = stamp,
                TotalFiles = totalFiles,
                TotalBytes = totalBytes,
            };
        }

        internal static void AccumulateCatalogTotals(ModEntry entry, ref int totalFiles, ref long totalBytes)
        {
            if (entry == null || entry.Files == null) return;
            totalFiles += entry.Files.Length;
            for (int f = 0; f < entry.Files.Length; f++)
            {
                if (entry.Files[f].Size > 0)
                    totalBytes += entry.Files[f].Size;
            }
        }

        private void ScanPanelModDirectory(
            string snapshotRoot,
            string modFolderId,
            string manifestPath,
            string payloadDir,
            SortedDictionary<string, OfferedModItem> collected,
            HashSet<string> seenGuids)
        {
            if (HasReparsePointTree(payloadDir))
            {
                _log?.Invoke("[ModSharing] Skipping mod '" + modFolderId + "' because payload contains a symlink/reparse point.");
                return;
            }

            Dictionary<string, object> manifestMap = null;
            if (File.Exists(manifestPath))
            {
                try
                {
                    string json = File.ReadAllText(manifestPath, Encoding.UTF8);
                    manifestMap = SimpleJson.ParseObject(json);
                }
                catch (Exception ex)
                {
                    _log?.Invoke("[ModSharing] Could not parse manifest.json for '" + modFolderId + "': " + ex.Message);
                    return;
                }

                if (!SimpleJson.GetBool(manifestMap, "Enabled", true))
                    return;

                string id = SimpleJson.GetString(manifestMap, "Id", "");
                if (string.Equals(id, "sailwindcoop-official", StringComparison.OrdinalIgnoreCase))
                    return;
            }

            string effectiveRoot = ResolveEffectivePluginsRoot(payloadDir);
            List<LoadedPlugin> discovered = DiscoverPluginsInTree(payloadDir, effectiveRoot, manifestMap);
            if (discovered.Count == 0)
                return;

            List<ModEntry> built = ModCatalog.Build(
                effectiveRoot,
                discovered,
                CoreExcludedGuids,
                msg => _log?.Invoke("[ModSharing] " + msg));

            AddBuiltEntries(built, effectiveRoot, snapshotRoot, collected, seenGuids);
        }

        private static string ResolveEffectivePluginsRoot(string dir)
        {
            string bepDir = Path.Combine(dir, "BepInEx");
            string bepPlugins = Path.Combine(bepDir, "plugins");
            if (Directory.Exists(bepPlugins) && !HasReparsePoint(bepDir) && !HasReparsePoint(bepPlugins))
                return bepPlugins;

            string plainPlugins = Path.Combine(dir, "plugins");
            if (Directory.Exists(plainPlugins) &&
                Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Length == 0 &&
                !HasReparsePoint(plainPlugins))
            {
                return plainPlugins;
            }

            return dir;
        }

        private void ScanFlatPluginsDirectory(
            string snapshotRoot,
            string rootDir,
            List<string> candidateSubDirs,
            bool includeRootDlls,
            SortedDictionary<string, OfferedModItem> collected,
            HashSet<string> seenGuids)
        {
            string effectiveRoot = ResolveEffectivePluginsRoot(rootDir);
            if (!string.Equals(effectiveRoot, rootDir, StringComparison.Ordinal))
            {
                candidateSubDirs = new List<string>();
                string[] innerDirs = Directory.GetDirectories(effectiveRoot);
                Array.Sort(innerDirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < innerDirs.Length; i++)
                {
                    string name = Path.GetFileName(innerDirs[i]);
                    if (!string.IsNullOrEmpty(name) && name[0] != '.' &&
                        !string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateSubDirs.Add(innerDirs[i]);
                    }
                }
                rootDir = effectiveRoot;
                includeRootDlls = true;
            }

            var discovered = new List<LoadedPlugin>();

            if (includeRootDlls)
            {
                string[] rootDlls = Directory.GetFiles(rootDir, "*.dll", SearchOption.TopDirectoryOnly);
                Array.Sort(rootDlls, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < rootDlls.Length; i++)
                {
                    if (HasReparsePoint(rootDlls[i])) continue;
                    InspectDllInto(rootDlls[i], discovered);
                }
            }

            for (int i = 0; i < candidateSubDirs.Count; i++)
            {
                string sub = candidateSubDirs[i];
                if (HasReparsePointTree(sub))
                {
                    _log?.Invoke("[ModSharing] Skipping folder with symlink/reparse point: " + Path.GetFileName(sub));
                    continue;
                }
                string[] dlls = Directory.GetFiles(sub, "*.dll", SearchOption.AllDirectories);
                Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);
                for (int d = 0; d < dlls.Length; d++)
                    InspectDllInto(dlls[d], discovered);
            }

            if (discovered.Count == 0)
                return;

            List<ModEntry> built = ModCatalog.Build(
                rootDir,
                discovered,
                CoreExcludedGuids,
                msg => _log?.Invoke("[ModSharing] " + msg));

            AddBuiltEntries(built, rootDir, snapshotRoot, collected, seenGuids);
        }

        private void AddBuiltEntries(
            List<ModEntry> built,
            string baseRoot,
            string snapshotRoot,
            SortedDictionary<string, OfferedModItem> collected,
            HashSet<string> seenGuids)
        {
            if (built == null) return;
            string fullBaseRoot = TrimNonRootSep(Path.GetFullPath(baseRoot));
            string fullSnapshotRoot = TrimNonRootSep(Path.GetFullPath(!string.IsNullOrWhiteSpace(snapshotRoot) ? snapshotRoot : baseRoot));
            for (int i = 0; i < built.Count; i++)
            {
                ModEntry entry = built[i];
                if (entry == null || entry.Plugins == null || entry.Plugins.Length == 0)
                    continue;

                string unitKey = !string.IsNullOrEmpty(entry.Folder)
                    ? (entry.Folder + "/")
                    : (entry.Files != null && entry.Files.Length > 0 ? entry.Files[0].Path : entry.DisplayName);

                if (collected.ContainsKey(unitKey))
                {
                    _log?.Invoke("[ModSharing] Duplicate mod unit '" + unitKey + "' skipped.");
                    continue;
                }

                bool duplicateGuid = false;
                for (int p = 0; p < entry.Plugins.Length; p++)
                {
                    string g = entry.Plugins[p]?.Guid;
                    if (!string.IsNullOrEmpty(g) && seenGuids.Contains(g))
                    {
                        duplicateGuid = true;
                        _log?.Invoke("[ModSharing] Duplicate plugin GUID '" + g + "' in '" + unitKey + "' skipped.");
                        break;
                    }
                }
                if (duplicateGuid)
                    continue;

                for (int p = 0; p < entry.Plugins.Length; p++)
                {
                    string g = entry.Plugins[p]?.Guid;
                    if (!string.IsNullOrEmpty(g))
                        seenGuids.Add(g);
                }

                collected[unitKey] = new OfferedModItem
                {
                    Entry = entry,
                    BasePluginsRoot = fullBaseRoot,
                    SnapshotRoot = fullSnapshotRoot,
                };
            }
        }

        private static List<LoadedPlugin> DiscoverPluginsInTree(string payloadDir, string effectiveRoot, Dictionary<string, object> manifestMap)
        {
            var discovered = new List<LoadedPlugin>();
            var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] dlls = Directory.GetFiles(effectiveRoot, "*.dll", SearchOption.AllDirectories);
            Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < dlls.Length; i++)
            {
                var perFile = new List<LoadedPlugin>();
                InspectDllInto(dlls[i], perFile);
                for (int p = 0; p < perFile.Count; p++)
                {
                    if (seenGuids.Add(perFile[p].Guid))
                        discovered.Add(perFile[p]);
                }
            }

            if (manifestMap != null)
            {
                List<Dictionary<string, object>> manifestPlugins = SimpleJson.GetObjectList(manifestMap, "Plugins");
                for (int i = 0; i < manifestPlugins.Count; i++)
                {
                    Dictionary<string, object> pObj = manifestPlugins[i];
                    string guid = (SimpleJson.GetString(pObj, "Guid", "") ?? "").Trim();
                    if (guid.Length == 0 || seenGuids.Contains(guid))
                        continue;

                    string name = (SimpleJson.GetString(pObj, "Name", guid) ?? guid).Trim();
                    string version = (SimpleJson.GetString(pObj, "Version", "") ?? "").Trim();
                    string rawRelPath = (SimpleJson.GetString(pObj, "RelativePath", "") ?? "").Trim().Replace('\\', '/');
                    if (rawRelPath.Length == 0)
                        continue;

                    string strippedRelPath = rawRelPath;
                    if (strippedRelPath.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase))
                        strippedRelPath = strippedRelPath.Substring("BepInEx/plugins/".Length);
                    else if (strippedRelPath.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase))
                        strippedRelPath = strippedRelPath.Substring("plugins/".Length);

                    try
                    {
                        string resolvedDll = null;
                        if (ModPathRules.IsSafeRelativePath(rawRelPath))
                        {
                            string candidate = ModPathRules.Resolve(payloadDir, rawRelPath);
                            if (File.Exists(candidate) && IsSameOrAncestorDirectory(effectiveRoot, candidate))
                                resolvedDll = candidate;
                        }
                        if (resolvedDll == null && strippedRelPath.Length > 0 && ModPathRules.IsSafeRelativePath(strippedRelPath))
                        {
                            string candidate = ModPathRules.Resolve(effectiveRoot, strippedRelPath);
                            if (File.Exists(candidate))
                                resolvedDll = candidate;
                        }

                        if (!string.IsNullOrEmpty(resolvedDll))
                        {
                            seenGuids.Add(guid);
                            discovered.Add(new LoadedPlugin
                            {
                                Guid = guid,
                                Name = name.Length > 0 ? name : guid,
                                Version = version,
                                Location = resolvedDll,
                            });
                        }
                    }
                    catch { }
                }
            }

            return discovered;
        }

        private static void InspectDllInto(string dllPath, List<LoadedPlugin> target)
        {
#if HEADLESS_SERVER
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                return;

            try
            {
                using (var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var pe = new PEReader(fs))
                {
                    if (!pe.HasMetadata)
                        return;

                    MetadataReader mr = pe.GetMetadataReader();
                    foreach (TypeDefinitionHandle typeHandle in mr.TypeDefinitions)
                    {
                        TypeDefinition td = mr.GetTypeDefinition(typeHandle);
                        foreach (CustomAttributeHandle caHandle in td.GetCustomAttributes())
                        {
                            CustomAttribute ca = mr.GetCustomAttribute(caHandle);
                            if (!string.Equals(GetAttributeTypeFullName(mr, ca), "BepInEx.BepInPlugin", StringComparison.Ordinal))
                                continue;

                            if (TryReadSerStrings(mr, ca.Value, 3, out string[] vals) &&
                                vals != null &&
                                !string.IsNullOrWhiteSpace(vals[0]))
                            {
                                string guid = vals[0].Trim();
                                string name = (vals[1] ?? "").Trim();
                                string version = (vals[2] ?? "").Trim();
                                target.Add(new LoadedPlugin
                                {
                                    Guid = guid,
                                    Name = name.Length > 0 ? name : guid,
                                    Version = version,
                                    Location = Path.GetFullPath(dllPath),
                                });
                            }
                        }
                    }
                }
            }
            catch
            {
                // Native/unmanaged or malformed DLL inside a mod folder is skipped as a non-plugin binary;
                // ModCatalog.BuildFolder still includes it as a regular file of its mod folder.
            }
#else
            _ = dllPath;
            _ = target;
#endif
        }

#if HEADLESS_SERVER
        private static string GetAttributeTypeFullName(MetadataReader mr, CustomAttribute ca)
        {
            EntityHandle ctorParent = default;
            if (ca.Constructor.Kind == HandleKind.MemberReference)
            {
                MemberReference memberRef = mr.GetMemberReference((MemberReferenceHandle)ca.Constructor);
                ctorParent = memberRef.Parent;
            }
            else if (ca.Constructor.Kind == HandleKind.MethodDefinition)
            {
                MethodDefinition methodDef = mr.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor);
                ctorParent = methodDef.GetDeclaringType();
            }

            if (ctorParent.Kind == HandleKind.TypeReference)
            {
                TypeReference tr = mr.GetTypeReference((TypeReferenceHandle)ctorParent);
                string ns = mr.GetString(tr.Namespace);
                string name = mr.GetString(tr.Name);
                return string.IsNullOrEmpty(ns) ? name : (ns + "." + name);
            }
            if (ctorParent.Kind == HandleKind.TypeDefinition)
            {
                TypeDefinition td = mr.GetTypeDefinition((TypeDefinitionHandle)ctorParent);
                string ns = mr.GetString(td.Namespace);
                string name = mr.GetString(td.Name);
                return string.IsNullOrEmpty(ns) ? name : (ns + "." + name);
            }
            return "";
        }

        private static bool TryReadSerStrings(MetadataReader mr, BlobHandle valueHandle, int count, out string[] values)
        {
            values = null;
            if (valueHandle.IsNil)
                return false;

            BlobReader blob = mr.GetBlobReader(valueHandle);
            if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 0x0001)
                return false;

            var result = new string[count];
            for (int i = 0; i < count; i++)
            {
                if (blob.RemainingBytes <= 0)
                    return false;
                result[i] = blob.ReadSerializedString() ?? "";
            }
            values = result;
            return true;
        }
#endif

        private static bool HasReparsePoint(string path)
        {
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                    return false;
#if HEADLESS_SERVER
                FileSystemInfo fsi = Directory.Exists(path)
                    ? (FileSystemInfo)new DirectoryInfo(path)
                    : new FileInfo(path);
                if (fsi.LinkTarget != null)
                    return true;
#endif
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

        private static bool HasReparsePointTree(string rootDir)
        {
            if (HasReparsePoint(rootDir))
                return true;
            try
            {
                var stack = new Stack<string>();
                stack.Push(rootDir);
                int visited = 0;
                while (stack.Count > 0)
                {
                    if (++visited > 16384)
                        return true;
                    string cur = stack.Pop();
                    string[] files = Directory.GetFiles(cur);
                    for (int i = 0; i < files.Length; i++)
                    {
                        if (HasReparsePoint(files[i]))
                            return true;
                    }
                    string[] dirs = Directory.GetDirectories(cur);
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        if (HasReparsePoint(dirs[i]))
                            return true;
                        stack.Push(dirs[i]);
                    }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool HasReparsePointBetween(string rootDir, string targetPath, bool checkRoot = true)
        {
            try
            {
                string fullRoot = TrimNonRootSep(Path.GetFullPath(rootDir));
                string current = TrimNonRootSep(Path.GetFullPath(targetPath));
                string rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? fullRoot
                    : (fullRoot + Path.DirectorySeparatorChar);

                while (!string.IsNullOrEmpty(current) &&
                       current.Length > fullRoot.Length &&
                       current.StartsWith(rootPrefix, PathComparison))
                {
                    if (HasReparsePoint(current))
                        return true;
                    string parent = Path.GetDirectoryName(current);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
                        break;
                    current = TrimNonRootSep(parent);
                }

                return checkRoot && HasReparsePoint(fullRoot);
            }
            catch
            {
                return true;
            }
        }

        private static string TrimNonRootSep(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return "";
            string root = Path.GetPathRoot(fullPath) ?? "";
            int minLen = root.Length > 0 ? root.Length : 1;
            int end = fullPath.Length;
            while (end > minLen &&
                   (fullPath[end - 1] == Path.DirectorySeparatorChar ||
                    fullPath[end - 1] == Path.AltDirectorySeparatorChar))
            {
                end--;
            }
            return end == fullPath.Length ? fullPath : fullPath.Substring(0, end);
        }
    }
}
#endif
