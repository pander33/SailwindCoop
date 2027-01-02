using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using BepInEx;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Client-side template cache and SaveContainer builder for dedicated / bubble joins.
    /// Fetches template.save on cache miss without stopping live server simulation,
    /// overlays JoinBootstrapData into slot6.save, and notifies readiness for CatchUp.
    /// </summary>
    public sealed class ClientBootstrapSynthesizer
    {
        internal SaveContainer OwnerPersonalSource { get; set; }

        private sealed class CanonicalPersonalSource
        {
            internal SaveContainer Save;
            internal string WorldId;
            internal ulong Epoch;
            internal int NativeQuestLength;
            internal Func<bool> Current;
            internal HostThisGameSourcePose HostResume;
        }
        private CanonicalPersonalSource _canonicalPersonalSource;

        internal void BindCanonicalOwnerPersonalSource(SaveContainer source, string worldId, ulong epoch,
            int nativeQuestLength, Func<bool> current)
        {
            if (source == null || string.IsNullOrEmpty(worldId) || epoch == 0 || current == null)
                throw new ArgumentException("An exact owner route and source are required.");
            OwnerPersonalSource = source;
            _canonicalPersonalSource = new CanonicalPersonalSource { Save = source, WorldId = worldId,
                Epoch = epoch, NativeQuestLength = nativeQuestLength, Current = current };
        }

        internal void BindHostThisGameResumePose(SaveContainer source, HostThisGameSourcePose pose)
        {
            if (pose == null || _canonicalPersonalSource == null || !ReferenceEquals(source, _canonicalPersonalSource.Save))
                throw new InvalidOperationException("The host resume does not belong to this canonical owner source.");
            _canonicalPersonalSource.HostResume = pose;
        }

        private CanonicalPersonalSource TakeCanonicalOwnerPersonalSource(string worldId, ulong epoch)
        {
            var source = _canonicalPersonalSource;
            bool same = ReferenceEquals(OwnerPersonalSource, source?.Save);
            ClearOwnerPersonalSource();
            return same && source != null && source.WorldId == worldId && source.Epoch == epoch && source.Current()
                ? source : null;
        }

        private void ClearOwnerPersonalSource()
        {
            OwnerPersonalSource = null;
            _canonicalPersonalSource = null;
        }

        private sealed class LegacyGuestPersonalSource
        {
            internal LegacyGuestPersonalSnapshot Snapshot;
            internal string WorldId;
            internal ulong Epoch;
            internal Guid PlayerId;
        }
        private readonly List<LegacyGuestPersonalSource> _legacyGuestPersonalSources =
            new List<LegacyGuestPersonalSource>();

        internal void BindLegacyGuestPersonalSource(
            SaveContainer source, string worldId, ulong epoch, Guid playerId, int nativeQuestLength = 0)
        {
            if (string.IsNullOrEmpty(worldId) || epoch == 0UL || playerId == Guid.Empty)
                return;
            ClearLegacyGuestPersonalSource(worldId, epoch, playerId);
            if (source == null) return;
            _legacyGuestPersonalSources.Add(new LegacyGuestPersonalSource
            {
                Snapshot = new LegacyGuestPersonalSnapshot(source, nativeQuestLength),
                WorldId = worldId,
                Epoch = epoch,
                PlayerId = playerId,
            });
        }

        private LegacyGuestPersonalSource GetLegacyGuestPersonalSource(string worldId, ulong epoch, Guid playerId)
        {
            if (string.IsNullOrEmpty(worldId) || epoch == 0UL || playerId == Guid.Empty)
                return null;
            for (int i = 0; i < _legacyGuestPersonalSources.Count; i++)
            {
                var source = _legacyGuestPersonalSources[i];
                if (source.Epoch == epoch && source.PlayerId == playerId &&
                    string.Equals(source.WorldId, worldId, StringComparison.Ordinal))
                    return source;
            }
            return null;
        }

        internal void ClearLegacyGuestPersonalSource(string worldId, ulong epoch, Guid playerId)
        {
            if (string.IsNullOrEmpty(worldId) || epoch == 0UL || playerId == Guid.Empty)
                return;
            for (int i = _legacyGuestPersonalSources.Count - 1; i >= 0; i--)
            {
                var source = _legacyGuestPersonalSources[i];
                if (source.Epoch == epoch && source.PlayerId == playerId &&
                    string.Equals(source.WorldId, worldId, StringComparison.Ordinal))
                    _legacyGuestPersonalSources.RemoveAt(i);
            }
        }

        private const string NeutralTemplateMarker = "SW_NEUTRAL_TEMPLATE_V1";

        // Both streams are ReliableOrdered and start at chunk 0. Keep only actual
        // bytes received. Do not allocate a full buffer from an announcement.
        internal sealed class JoinChunkBuffer
        {
            private const int MinChunkBytes = 1024; // WorldServer chunk-size floor except for the tail.
            private readonly List<byte[]> _chunks = new List<byte[]>();
            private int _totalBytes, _chunkCount, _received;
            internal bool Active => _totalBytes > 0;

            internal static bool ValidCount(int bytes, int count) =>
                bytes > 0 && count > 0 && count <= 1 + (bytes - 1) / MinChunkBytes &&
                bytes <= (long)count * BubbleWire.MaxChunkBytes;

            internal void Begin(int totalBytes, int chunkCount = 0)
            {
                Clear();
                _totalBytes = totalBytes;
                _chunkCount = chunkCount;
            }

            internal bool Append(int index, byte[] data)
            {
                if (!Active || index != _chunks.Count || (_chunkCount > 0 && index >= _chunkCount) ||
                    data == null || data.Length == 0 || data.Length > BubbleWire.MaxChunkBytes ||
                    data.Length > _totalBytes - _received ||
                    (data.Length < MinChunkBytes && data.Length != _totalBytes - _received))
                    return false;
                _chunks.Add(data);
                _received += data.Length;
                return true;
            }

            private bool Complete => Active && _received == _totalBytes &&
                (_chunkCount == 0 || _chunks.Count == _chunkCount);

            internal bool FinishPayload(int rawLength, out byte[] bytes)
            {
                if (_totalBytes == rawLength) return Finish(out bytes);
                bytes = null;
                try
                {
                    if (!Complete || rawLength < _totalBytes || rawLength > MaxRawBytes) return false;
                    using (var input = new ChunkReader(_chunks))
                        bytes = SaveCompression.UnpackStream(input, _received, rawLength);
                    return true;
                }
                finally { Clear(); }
            }

            // Forward-only. The inflater consumes these owned arrays synchronously.
            private sealed class ChunkReader : Stream
            {
                private readonly List<byte[]> _parts;
                private int _index, _offset;
                internal ChunkReader(List<byte[]> parts) => _parts = parts;

                public override int Read(byte[] buffer, int offset, int count)
                {
                    if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                    if (offset < 0 || count < 0 || offset > buffer.Length - count)
                        throw new ArgumentOutOfRangeException();
                    int written = 0;
                    while (written < count && _index < _parts.Count)
                    {
                        byte[] part = _parts[_index];
                        int n = Math.Min(count - written, part.Length - _offset);
                        Buffer.BlockCopy(part, _offset, buffer, offset + written, n);
                        written += n;
                        _offset += n;
                        if (_offset == part.Length)
                        {
                            _parts[_index++] = null;
                            _offset = 0;
                        }
                    }
                    return written;
                }

                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
                public override void Flush() { }
            }

            internal bool Finish(out byte[] bytes)
            {
                bytes = null;
                try
                {
                    if (!Complete) return false;
                    bytes = new byte[_totalBytes];
                    int offset = 0;
                    foreach (var chunk in _chunks)
                    {
                        Buffer.BlockCopy(chunk, 0, bytes, offset, chunk.Length);
                        offset += chunk.Length;
                    }
                    return true;
                }
                finally { Clear(); }
            }

            internal void Clear()
            {
                _chunks.Clear();
                _totalBytes = _chunkCount = _received = 0;
            }
        }

        // Match the P2P save ceiling, while bounding wire payloads independently.
        internal const int MaxTemplateBytes = 128 * 1024 * 1024;
        private bool _largeWorldBootstrap;
        internal const int MaxPackedBytes = JoinBootstrapCodec.MaxPackedBytes;
        internal const int MaxRawBytes = JoinBootstrapCodec.MaxRawBytes;
        private readonly JoinChunkBuffer _templateChunks = new JoinChunkBuffer();
        private readonly JoinChunkBuffer _bootstrapChunks = new JoinChunkBuffer();
        private string _expectedTemplateSha = "";
        private ulong _bootstrapSessionId;
        private long _bootstrapBaselineTick;
        private int _bootstrapRawBytes;
        private uint _bootstrapCrc32;
        private byte[] _cachedTemplateBytes;
        private bool _refreshReceived;

        public string CacheRootDir => Path.Combine(Paths.BepInExRootPath, "cache", "SailwindCoop", "templates");
        public bool TemplateReady => _cachedTemplateBytes != null;
        public bool BootstrapReady { get; private set; }
        private byte[] _shipyardProofTemplate;
        private ShipyardRigGeneration.Baseline _shipyardProof;

        // Used before a native payment. The template is immutable and checked once, including for
        // same-scene Embedded/fast reconnect, where cold synthesis was intentionally skipped.
        internal bool BlocksLegacyShipyardRefit(ushort targetIndex, uint expectedGeneration,
            IEnumerable<VesselManifestDto> current, RefitBody order)
        {
            if (order == null || current == null) return false;
            if (!ReferenceEquals(_shipyardProofTemplate, _cachedTemplateBytes))
            {
                _shipyardProof = ShipyardRigGeneration.ReadPublicBaseline(_cachedTemplateBytes);
                _shipyardProofTemplate = _cachedTemplateBytes;
            }
            VesselRecord target = null;
            var fleet = new List<VesselRecord>();
            foreach (var row in current)
            {
                if (row == null || row.IsDynamicClone || row.VesselId == Guid.Empty) continue;
                var hull = new VesselRecord { VesselId = row.VesselId, BoatIndex = row.BoatIndex,
                    PrefabIndex = row.PrefabIndex, Generation = row.Generation, HasCustomRig = row.HasCustomRig,
                    PartLayout = row.PartLayout, Sails = row.Sails, ModRig = row.ModRig };
                fleet.Add(hull);
                if (row.BoatIndex == targetIndex && row.Generation == expectedGeneration) target = hull;
            }
            return target != null && !ShipyardRigGeneration.CanProjectRefit(_shipyardProof, fleet, target, order);
        }
        public JoinBootstrapData LastBootstrap { get; private set; }
        internal Func<JoinBootstrapData, string> NativeProjectionError;
        private List<ItemRecord> _deferredSceneItems;

        internal List<ItemRecord> TakeDeferredSceneItems()
        {
            var pending = _deferredSceneItems;
            _deferredSceneItems = null;
            return pending;
        }
        private ulong _expectedWorldEpoch;
        private string _expectedWorldId = "";
        private Guid _expectedPlayerId;
        public long AppliedBaselineTick { get; private set; }
        public string LastError { get; private set; } = "";
        public bool SkipDiskStage { get; set; }
        public byte[] LastSynthesizedSaveBytes { get; private set; }
        internal HashSet<int> StagedPrefabIndices { get; } = new HashSet<int>();
        internal string StagedLoadPath { get; private set; }
        internal string StagedSlotTargetPath { get; private set; }
        internal LocalInstanceSlot.Lease ProfileLease { get; private set; }
        internal PrintedReceiptBook ReceiptBook { get; private set; }
        internal bool PreserveNativeReceiptDraft { get; private set; }

        private void PrepareReceiptBook(JoinBootstrapData decoded, TradeReceipt[] boundImport, bool inPlace)
        {
            PreserveNativeReceiptDraft = inPlace;
            try
            {
                lock (LocalInstanceSlot.Gate)
                {
                    if (decoded?.Player?.PlayerId == Guid.Empty || decoded?.Player?.PlayerId != _expectedPlayerId ||
                        !MatchesDedicatedBootstrap(decoded, _expectedWorldId, _expectedWorldEpoch) ||
                        !LocalInstanceSlot.IsActiveOwnerLease(ProfileLease)) { ReceiptBook = null; return; }
                    if (ReceiptBook == null || !ReceiptBook.Matches(ProfileLease.Slot, _expectedWorldId, _expectedWorldEpoch, _expectedPlayerId))
                        ReceiptBook = PrintedReceiptBook.Open(ReceiptDirectory(), ProfileLease.Slot,
                            _expectedWorldId, _expectedWorldEpoch, _expectedPlayerId);
                    ReceiptBook.Seed(boundImport);
                }
            }
            catch (Exception e) { ReceiptBook = null; DedicatedClientSession.WarnReceipt(e); }
        }

        // A managed offline bootstrap has no Unity internal-call implementation. Do not let
        // the CLR bind this ECall while JIT-compiling a bootstrap with no leased profile.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ReceiptDirectory() => Application.persistentDataPath;

        internal void BindProfile(LocalInstanceSlot.Lease lease)
        {
            if (!LocalInstanceSlot.IsActiveOwnerLease(lease))
                throw new InvalidOperationException(LocalInstanceSlot.ProfileUnavailable);
            if (ProfileLease != lease)
            {
                // A stale path belongs to the old lease, even if its slot number was reused.
                StagedLoadPath = StagedSlotTargetPath = null;
                ReceiptBook = null;
                ProfileLease = lease;
            }
        }

        internal void ClearStagedLoadFile()
        {
            lock (LocalInstanceSlot.Gate)
            {
                string staged = StagedLoadPath;
                string target = StagedSlotTargetPath;
                StagedLoadPath = null;
                StagedSlotTargetPath = null;
                if (!LocalInstanceSlot.IsActiveOwnerLease(ProfileLease)) return;
                if (!string.IsNullOrEmpty(staged))
                {
                    try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                }

                string baseTarget = target;
                if (string.IsNullOrEmpty(baseTarget))
                {
                    try
                    {
                        if (SafeHasUnityPersistentDataPath())
                            baseTarget = TryGetDefaultSlotTargetPath();
                    }
                    catch
                    {
                        baseTarget = null;
                    }
                }

                string dir = !string.IsNullOrEmpty(staged) ? Path.GetDirectoryName(staged)
                    : (!string.IsNullOrEmpty(baseTarget) ? Path.GetDirectoryName(baseTarget) : null);

                string slotSaveFileName = !string.IsNullOrEmpty(baseTarget) ? Path.GetFileName(baseTarget) : null;
                if (string.IsNullOrEmpty(slotSaveFileName) && !string.IsNullOrEmpty(staged))
                {
                    string stagedName = Path.GetFileName(staged);
                    int dedIdx = !string.IsNullOrEmpty(stagedName)
                        ? stagedName.IndexOf(".ded-", StringComparison.OrdinalIgnoreCase)
                        : -1;
                    if (dedIdx > 0)
                        slotSaveFileName = stagedName.Substring(0, dedIdx);
                }

                CleanupOrphanStagedJoinFiles(dir, slotSaveFileName, staged);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SafeHasUnityPersistentDataPath()
            => !string.IsNullOrEmpty(UnityEngine.Application.persistentDataPath);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string TryGetDefaultSlotTargetPath()
            => LocalInstanceSlot.FormatSlotFileName(
                SaveSlots.GetSlotSavePath(CoopSettingsLogic.DedicatedCoopSaveSlot),
                LocalInstanceSlot.CurrentSlot);

        internal static void CleanupOrphanStagedJoinFiles(string directory, string slotSaveFileName, string keepStagedPath = null)
        {
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(slotSaveFileName) || !Directory.Exists(directory))
                return;

            try
            {
                foreach (string orphan in Directory.GetFiles(directory, slotSaveFileName + ".ded-*.join"))
                {
                    if (!string.Equals(orphan, keepStagedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(orphan); } catch { }
                    }
                }
            }
            catch { }
        }

        internal bool CommitStagedLoadFile()
        {
            lock (LocalInstanceSlot.Gate)
            {
                string staged = StagedLoadPath;
                string target = StagedSlotTargetPath;
                StagedLoadPath = null;
                StagedSlotTargetPath = null;
                if (!LocalInstanceSlot.IsActiveOwnerLease(ProfileLease)) return false;
                if (string.IsNullOrEmpty(staged)) return true;
                try
                {
                    if (string.IsNullOrEmpty(target) || !File.Exists(staged)) return false;
                    AtomicSaveFile.CommitVanillaSlot(staged, target);
                }
                catch (Exception e)
                {
                    Plugin.Logger?.LogWarning("[Bootstrap] Failed committing dedicated world slot: " + e.Message);
                    return false;
                }
                finally
                {
                    try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                }
                return true;
            }
        }

        public string TemplatePathFor(string sha256)
        {
            string safe = SanitizeSha(sha256);
            return Path.Combine(CacheRootDir, safe + ".save");
        }

        public bool HasCachedTemplate(string sha256, out byte[] bytes) =>
            TryReadCachedTemplateForSha(sha256, 0, out bytes);

        private bool TryReadCachedTemplateForSha(string sha256, int expectedBytes, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(sha256)) return false;
            try { return TryReadCachedTemplate(TemplatePathFor(sha256), sha256, expectedBytes, out bytes); }
            catch { return false; }
        }

        internal static bool TryReadCachedTemplate(string path, string sha256, int expectedBytes, out byte[] bytes)
        {
            bytes = null;
            // A missing cache entry is normal and should not allocate an exception.
            if (string.IsNullOrEmpty(sha256) || !File.Exists(path)) return false;
            try
            {
                // Check the open file's size before allocating; validate the actual bytes
                // read so an asset replaced between the two acknowledgements never wins.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long length = stream.Length;
                    if (length <= 0 || length > MaxTemplateBytes || (expectedBytes > 0 && length != expectedBytes))
                        return false;
                    byte[] candidate = new byte[(int)length];
                    int offset = 0;
                    while (offset < candidate.Length)
                    {
                        int n = stream.Read(candidate, offset, candidate.Length - offset);
                        if (n == 0) return false;
                        offset += n;
                    }
                    if (stream.ReadByte() == -1 &&
                        string.Equals(CheckpointWriter.ComputeSha256Hex(candidate), sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        bytes = candidate;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public void OnHelloExtAck(HelloExtAckMsg ack, Action<INetMessage, DeliveryMethod> send, string sentCachedSha = "")
        {
            if (ack == null || send == null) return;
            _expectedTemplateSha = ack.TemplateSha256 ?? "";
            _expectedWorldEpoch = ack.WorldEpoch;
            _expectedWorldId = ack.WorldId ?? "";
            _expectedPlayerId = ack.PlayerId;
            _bootstrapSessionId = ack.SessionId;
            _largeWorldBootstrap = ack.Mode == 1 && (ack.EffectiveModFeatures & HelloExtMsg.LargeWorldOffer) != 0;
            _bootstrapChunks.Clear();
            _templateChunks.Clear();
            _cachedTemplateBytes = null;
            BootstrapReady = false;
            _refreshReceived = false;
            LastError = "";
            if (ack.TemplateRawBytes <= 0 || ack.TemplateRawBytes > MaxTemplateBytes || string.IsNullOrEmpty(_expectedTemplateSha))
            {
                LastError = "Invalid world template size or checksum.";
                return;
            }

            if (TryReadCachedTemplateForSha(_expectedTemplateSha, ack.TemplateRawBytes, out byte[] cached))
            {
                _cachedTemplateBytes = cached;
                Plugin.Logger?.LogInfo("[Bootstrap] Template cache hit: " + _expectedTemplateSha);
                // Always signal cache-hit readiness over FileTransferChannel so Channel 0 ack precedes Channel 2 bootstrap.
                send(new TemplateRequestMsg
                {
                    TemplateSha256 = _expectedTemplateSha,
                    ResumeChunkIndex = -1,
                }, DeliveryMethod.ReliableOrdered);
                return;
            }

            _templateChunks.Begin(ack.TemplateRawBytes);
            Plugin.Logger?.LogInfo("[Bootstrap] Requesting missing template: " + _expectedTemplateSha);
            send(new TemplateRequestMsg
            {
                TemplateSha256 = _expectedTemplateSha,
                ResumeChunkIndex = 0,
            }, DeliveryMethod.ReliableOrdered);
        }

        public void OnTemplateChunk(TemplateChunkMsg msg)
        {
            if (msg == null || !_templateChunks.Append(msg.ChunkIndex, msg.Data))
            {
                _templateChunks.Clear();
                LastError = "Invalid world template chunk.";
            }
        }

        public void OnTemplateEnd(TemplateEndMsg msg)
        {
            if (msg == null || !msg.Ok)
            {
                _templateChunks.Clear();
                LastError = msg?.Error ?? "Template stream failed";
                Plugin.Logger?.LogWarning("[Bootstrap] Template transfer failed: " + LastError);
                return;
            }

            if (!_templateChunks.Finish(out byte[] assembled))
            {
                LastError = "Incomplete world template.";
                return;
            }

            string actualSha = CheckpointWriter.ComputeSha256Hex(assembled);
            if (!string.IsNullOrEmpty(_expectedTemplateSha) &&
                !string.Equals(actualSha, _expectedTemplateSha, StringComparison.OrdinalIgnoreCase))
            {
                LastError = "Template SHA-256 mismatch";
                Plugin.Logger?.LogWarning("[Bootstrap] " + LastError);
                return;
            }

            _cachedTemplateBytes = assembled;
            try
            {
                Directory.CreateDirectory(CacheRootDir);
                string templatePath = TemplatePathFor(actualSha);
                if (!File.Exists(templatePath) || new FileInfo(templatePath).Length != assembled.Length)
                    AtomicSaveFile.Write(templatePath, s => s.Write(assembled, 0, assembled.Length));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Bootstrap] Could not persist cached template: " + e.Message);
            }
        }

        public void OnJoinBootstrapBegin(JoinBootstrapBeginMsg msg)
        {
            if (msg == null || msg.SessionId != _bootstrapSessionId || !TemplateReady ||
                BootstrapReady || _bootstrapChunks.Active ||
                !JoinBootstrapCodec.FitsTransfer(msg.TotalBytes, msg.RawBytes) ||
                !JoinChunkBuffer.ValidCount(msg.TotalBytes, msg.ChunkCount))
            {
                _bootstrapChunks.Clear();
                LastError = "Invalid world bootstrap header.";
                return;
            }
            _bootstrapBaselineTick = msg.BaselineTick;
            _bootstrapRawBytes = msg.RawBytes;
            _bootstrapCrc32 = msg.PayloadCrc32;
            _bootstrapChunks.Begin(msg.TotalBytes, msg.ChunkCount);
            LastError = "";
        }

        public void OnJoinBootstrapChunk(JoinBootstrapChunkMsg msg)
        {
            if (msg == null || msg.SessionId != _bootstrapSessionId ||
                !_bootstrapChunks.Append(msg.ChunkIndex, msg.Data))
            {
                _bootstrapChunks.Clear();
                LastError = "Invalid world bootstrap chunk.";
            }
        }

        internal bool OnJoinRefreshBegin(JoinBootstrapBeginMsg msg)
        {
            if (msg == null || msg.SessionId != _bootstrapSessionId || !TemplateReady ||
                !BootstrapReady || _refreshReceived || _bootstrapChunks.Active ||
                !JoinBootstrapCodec.FitsTransfer(msg.TotalBytes, msg.RawBytes) ||
                !JoinChunkBuffer.ValidCount(msg.TotalBytes, msg.ChunkCount))
            {
                _bootstrapChunks.Clear();
                LastError = "Invalid world bootstrap header.";
                return false;
            }
            _bootstrapBaselineTick = msg.BaselineTick;
            _bootstrapRawBytes = msg.RawBytes;
            _bootstrapCrc32 = msg.PayloadCrc32;
            _bootstrapChunks.Begin(msg.TotalBytes, msg.ChunkCount);
            LastError = "";
            return true;
        }

        internal bool OnJoinRefreshChunk(JoinBootstrapChunkMsg msg)
        {
            if (msg == null || msg.SessionId != _bootstrapSessionId || !BootstrapReady || _refreshReceived ||
                !_bootstrapChunks.Append(msg.ChunkIndex, msg.Data))
            {
                _bootstrapChunks.Clear();
                LastError = "Invalid world bootstrap chunk.";
                return false;
            }
            return true;
        }

        internal bool OnJoinRefreshEnd(JoinBootstrapEndMsg msg, out JoinBootstrapData decoded)
        {
            decoded = null;
            if (msg == null || msg.SessionId != _bootstrapSessionId || msg.BaselineTick != _bootstrapBaselineTick ||
                !msg.Ok || !BootstrapReady || _refreshReceived)
            {
                _bootstrapChunks.Clear();
                LastError = msg != null && !msg.Ok && !string.IsNullOrEmpty(msg.Error)
                    ? msg.Error : "Invalid world bootstrap end.";
                return false;
            }

            byte[] raw;
            try
            {
                if (!_bootstrapChunks.FinishPayload(_bootstrapRawBytes, out raw))
                    raw = null;
            }
            catch (Exception e)
            {
                LastError = "Bootstrap decompression failed: " + e.Message;
                return false;
            }

            if (raw == null)
            {
                LastError = "Incomplete bootstrap chunks";
                return false;
            }

            if (Crc32.Compute(raw) != _bootstrapCrc32)
            {
                LastError = "Bootstrap CRC-32 mismatch";
                return false;
            }

            try
            {
                decoded = JoinBootstrapCodec.DecodeForPeer(raw, _largeWorldBootstrap);
            }
            catch (Exception e)
            {
                decoded = null;
                LastError = "Bootstrap decode failed: " + e.Message;
                return false;
            }

            if (_expectedWorldEpoch != 0UL && !MatchesDedicatedBootstrap(decoded, _expectedWorldId, _expectedWorldEpoch))
            {
                decoded = null;
                LastError = "Dedicated world changed during loading. Rejoin to load the latest world.";
                return false;
            }

            if (decoded?.Player == null || decoded.BaselineTick != _bootstrapBaselineTick ||
                decoded.Player.PlayerId == Guid.Empty || decoded.Player.PlayerId != LastBootstrap?.Player?.PlayerId)
            {
                decoded = null;
                LastError = "Invalid world bootstrap identity or baseline.";
                return false;
            }
            string projectionError = NativeProjectionError?.Invoke(decoded);
            if (projectionError != null) { LastError = projectionError; decoded = null; return false; }
            _refreshReceived = true;
            LastError = "";
            return true;
        }

        internal void AcceptRefreshBootstrap(JoinBootstrapData refresh)
        {
            if (refresh == null) return;
            LastBootstrap = refresh;
            AppliedBaselineTick = refresh.BaselineTick;
            _deferredSceneItems = null;
        }

        public bool OnJoinBootstrapEnd(JoinBootstrapEndMsg msg, int coopSlot, Action<INetMessage, DeliveryMethod> send)
            => OnJoinBootstrapEnd(msg, coopSlot, send, SkipDiskStage);

        public bool OnJoinBootstrapEnd(JoinBootstrapEndMsg msg, int coopSlot, Action<INetMessage, DeliveryMethod> send, bool skipDiskStage)
        {
            bool requiredOwnerSource = _canonicalPersonalSource != null;
            CanonicalPersonalSource canonical;
            try { canonical = TakeCanonicalOwnerPersonalSource(_expectedWorldId, _expectedWorldEpoch); }
            catch { canonical = null; }
            if (requiredOwnerSource && canonical == null)
            {
                LastError = "The original owner save no longer matches this join. Restart hosting this save.";
                SendBootstrapFailure(send);
                return false;
            }
            var ownerSource = canonical?.Save;
            if (msg == null || msg.SessionId != _bootstrapSessionId || msg.BaselineTick != _bootstrapBaselineTick || !msg.Ok)
            {
                LastError = msg != null && !msg.Ok && !string.IsNullOrEmpty(msg.Error)
                    ? msg.Error : "Invalid world bootstrap end.";
                SendBootstrapFailure(send);
                return false;
            }

            byte[] raw;
            try
            {
                if (!_bootstrapChunks.FinishPayload(_bootstrapRawBytes, out raw))
                    raw = null;
            }
            catch (Exception e)
            {
                LastError = "Bootstrap decompression failed: " + e.Message;
                SendBootstrapFailure(send);
                return false;
            }

            if (raw == null)
            {
                LastError = "Incomplete bootstrap chunks";
                SendBootstrapFailure(send);
                return false;
            }

            if (Crc32.Compute(raw) != _bootstrapCrc32)
            {
                LastError = "Bootstrap CRC-32 mismatch";
                SendBootstrapFailure(send);
                return false;
            }

            JoinBootstrapData decoded;
            try
            {
                decoded = JoinBootstrapCodec.DecodeForPeer(raw, _largeWorldBootstrap);
            }
            catch (Exception e)
            {
                LastError = "Bootstrap decode failed: " + e.Message;
                SendBootstrapFailure(send);
                return false;
            }
            if (_expectedWorldEpoch != 0UL && !MatchesDedicatedBootstrap(decoded, _expectedWorldId, _expectedWorldEpoch))
            {
                LastError = "Dedicated world changed during loading. Rejoin to load the latest world.";
                SendBootstrapFailure(send);
                return false;
            }
            Guid bootstrapPlayerId = decoded?.Player?.PlayerId ?? Guid.Empty;
            LegacyGuestPersonalSource legacyGuestSource = null;
            if (canonical == null && bootstrapPlayerId != Guid.Empty &&
                _expectedPlayerId != Guid.Empty && _expectedPlayerId == bootstrapPlayerId)
            {
                legacyGuestSource = GetLegacyGuestPersonalSource(decoded.WorldId, decoded.WorldEpoch, bootstrapPlayerId);
            }
            string projectionError = NativeProjectionError?.Invoke(decoded);
            if (projectionError != null) { LastError = projectionError; SendBootstrapFailure(send); return false; }
            LastBootstrap = decoded;
            _deferredSceneItems = null;
            PrepareReceiptBook(decoded, ownerSource?.tradeReceipts ?? legacyGuestSource?.Snapshot.TradeReceipts, skipDiskStage);

            LastSynthesizedSaveBytes = null;
            StagedPrefabIndices.Clear();
            // Embedded hosting and in-place reconnect already have a scene to reconcile.
            if (!skipDiskStage)
            {
                SaveContainer synthesizedContainer;
                byte[] synthesized;
                try
                {
                    var deferred = new List<ItemRecord>();
                    synthesizedContainer = SynthesizeSaveContainer(_cachedTemplateBytes, decoded, deferred);
                    if (canonical != null)
                    {
                        canonical.HostResume?.ApplyToSynthesized(synthesizedContainer, decoded);
                        synthesizedContainer.quests = OwnerPersonalOverlay.CopyQuests(ownerSource.quests, synthesizedContainer.quests, canonical.NativeQuestLength);
                    }
                    else if (legacyGuestSource != null)
                        legacyGuestSource.Snapshot.ApplyTo(synthesizedContainer);
                    synthesized = CompleteJoinSaveBytes(synthesizedContainer, deferred, ownerSource, ReceiptBook);
                    // Only the native loader's input matters here. Items deferred to
                    // later scene projection need not be present on the title screen.
                    if (synthesizedContainer.savedPrefabs != null)
                        foreach (var row in synthesizedContainer.savedPrefabs)
                            if (row != null && row.prefabIndex > 0) StagedPrefabIndices.Add(row.prefabIndex);
                    _deferredSceneItems = deferred;
                }
                catch (Exception e)
                {
                    LastError = "Bootstrap save synthesis failed: " + e.Message;
                    Plugin.Logger?.LogError("[Bootstrap] " + LastError);
                    SendBootstrapFailure(send);
                    return false;
                }
                LastSynthesizedSaveBytes = synthesized;

                bool unityAvailable = false;
                try
                {
                    unityAvailable = SafeHasUnityPersistentDataPath();
                }
                catch
                {
                    unityAvailable = false;
                }

                if (unityAvailable)
                {
                    try
                    {
                        lock (LocalInstanceSlot.Gate)
                        {
                            if (!LocalInstanceSlot.IsActiveOwnerLease(ProfileLease))
                                throw new IOException(LocalInstanceSlot.ProfileUnavailable);
                            int slot = CoopSettingsLogic.DedicatedCoopSaveSlot;
                            string rawSlotPath = SaveSlots.GetSlotSavePath(slot);
                            string instanceSlotPath = LocalInstanceSlot.FormatSlotFileName(rawSlotPath, ProfileLease.Slot);
                            ClearStagedLoadFile();
                            if (SafeIsStagedLoadReady())
                            {
                                string stagedPath = instanceSlotPath + ".ded-" + Guid.NewGuid().ToString("N") + ".join";
                                AtomicSaveFile.Write(stagedPath, s => s.Write(synthesized, 0, synthesized.Length));
                                StagedLoadPath = stagedPath;
                                StagedSlotTargetPath = instanceSlotPath;
                            }
                            else
                            {
                                // Without the staged read hook the game loads the target directly.
                                // Leave no pending commit: rotating again would back up the new slot.
                                AtomicSaveFile.WriteVanillaSlot(instanceSlotPath, s => s.Write(synthesized, 0, synthesized.Length));
                            }
                        }
                        ItemSync.Instance?.SetSaveBaseline(synthesizedContainer.savedPrefabs);
                        ItemSync.Instance?.SeedBootstrapItemRevisions(decoded.Items);
                    }
                    catch (Exception e)
                    {
                        LastError = "Failed to stage dedicated world slot: " + e.Message;
                        Plugin.Logger?.LogError("[Bootstrap] " + LastError);
                        SendBootstrapFailure(send);
                        return false;
                    }
                }
            }

            AppliedBaselineTick = _bootstrapBaselineTick;
            BootstrapReady = true;

            send?.Invoke(new ClientBootstrapReadyMsg
            {
                SessionId = _bootstrapSessionId,
                AppliedBaselineTick = AppliedBaselineTick,
                SceneLoadOk = true,
                Error = "",
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        // Shared by the actual cold join and the offline byte-identity check, with no Unity scene or disk access.
        private static byte[] CompleteJoinSaveBytes(SaveContainer container, List<ItemRecord> deferred,
            SaveContainer ownerSource, PrintedReceiptBook receiptBook)
        {
            if (deferred.Count > JoinBootstrapCodec.MaxItems)
                throw new InvalidDataException("Deferred item count exceeds the bootstrap item limit.");
            OwnerPersonalOverlay.Apply(container, ownerSource);
            receiptBook?.RestoreCold(container);
            return SerializeContainer(container);
        }
        internal static bool MatchesDedicatedBootstrap(JoinBootstrapData decoded, string worldId, ulong epoch)
            => decoded != null && decoded.SchemaVersion == WorldDatabase.CurrentSchemaVersion &&
               epoch != 0UL && decoded.WorldEpoch == epoch &&
               string.Equals(decoded.WorldId, worldId, StringComparison.Ordinal);

        private void SendBootstrapFailure(Action<INetMessage, DeliveryMethod> send)
        {
            _bootstrapChunks.Clear();
            send?.Invoke(new ClientBootstrapReadyMsg
            {
                SessionId = _bootstrapSessionId,
                AppliedBaselineTick = 0L,
                SceneLoadOk = false,
                Error = LastError ?? "Bootstrap failed",
            }, DeliveryMethod.ReliableOrdered);
        }

        public static SaveContainer SynthesizeSaveContainer(byte[] templateBytes, JoinBootstrapData bootstrap)
            => SynthesizeSaveContainer(templateBytes, bootstrap, null);

        internal static SaveContainer SynthesizeSaveContainer(byte[] templateBytes, JoinBootstrapData bootstrap,
            List<ItemRecord> deferredSceneItems)
            => SynthesizeSaveContainerCore(DeserializeOrCreateTemplate(templateBytes), bootstrap, deferredSceneItems, true);

        private static SaveContainer SynthesizeSaveContainerCore(SaveContainer container, JoinBootstrapData bootstrap,
            List<ItemRecord> deferredSceneItems, bool coldJoin, Dictionary<string,string> importedSource = null)
        {
            if (bootstrap == null) return container;
            if (coldJoin)
            {
                StripOldHammockTemplateState(container);
                SanitizeItemSpawnerCooldowns(container);
            }

            ResetPersonalState(container);
            if (container.modData == null)
                container.modData = new Dictionary<string, string>();
            Guid worldGuid = DeriveWorldGuid(bootstrap.WorldId);
            if (worldGuid != Guid.Empty)
                container.modData[DiceJournal.SaveKey] = worldGuid.ToString("N");
            Guid tradeWorld = TradeWorldIdentity.DeriveDedicated(bootstrap.WorldId, bootstrap.WorldEpoch);
            container.modData.Remove(TradeWorldIdentity.SaveKey);
            if (tradeWorld != Guid.Empty)
                container.modData[TradeWorldIdentity.SaveKey] = tradeWorld.ToString("N");
            var keepNativeParts = ShipyardExpansionRig.StampSave(container, bootstrap.Vessels, coldJoin, importedSource);

            container.day = bootstrap.GameDay;
            container.time = bootstrap.TimeOfDay;

            PlayerRecord player = bootstrap.Player ?? new PlayerRecord();
            int curLen = (container.playerCurrency != null && container.playerCurrency.Length > 0)
                ? container.playerCurrency.Length
                : 4;
            var cur = new int[curLen];
            if (player.Currencies != null)
                Array.Copy(player.Currencies, cur, Math.Min(curLen, player.Currencies.Length));
            container.playerCurrency = cur;
            container.currentCurrency = curLen > 0 ? Math.Max(0, Math.Min(curLen - 1, player.CurrentCurrency)) : 0;

            int repLen = (container.playerReputation != null && container.playerReputation.Length > 0)
                ? container.playerReputation.Length
                : 4;
            var rep = new int[repLen];
            if (player.Reputation != null)
                Array.Copy(player.Reputation, rep, Math.Min(repLen, player.Reputation.Length));
            container.playerReputation = rep;
            container.food = player.Food;
            container.foodDebt = player.FoodDebt > 0f ? player.FoodDebt : 0.01f;
            container.water = player.Water;
            container.sleep = player.Sleep;
            container.sleepDebt = player.SleepDebt > 0f ? player.SleepDebt : 0.01f;
            container.vitamins = player.HasCompletedInitialSpawn
                ? Mathf.Max(0.01f, player.Vitamins)
                : (player.Vitamins > 0f ? player.Vitamins : 100f);
            container.protein = player.HasCompletedInitialSpawn
                ? Mathf.Max(0.01f, player.Protein)
                : (player.Protein > 0f ? player.Protein : 100f);
            container.alcohol = player.Alcohol;
            container.tobaccoWhite = player.Tobacco;
            container.tobaccoGreen = player.TobaccoGreen;
            container.tobaccoBlack = player.TobaccoBlack;
            container.tobaccoBrown = player.TobaccoBrown;
            int portIdx = player.LastVisitedPort;
            container.lastVisitedPort = Port.ports != null
                ? (portIdx >= 0 && portIdx < Port.ports.Length && Port.ports[portIdx] != null ? portIdx : -1)
                : (portIdx >= -1 && portIdx <= 63 ? portIdx : -1);

            var vesselSceneMap = new Dictionary<Guid, int>();
            ApplyBootstrapObjectsAndPlayer(container, bootstrap, player, vesselSceneMap, coldJoin, keepNativeParts);
            // Only the transient join image: a belt record can still point at last
            // week's pickup coordinates. Native distance culling caches its first
            // reading before PutInInventory runs, even if the slot later succeeds.
            var joinPlayer = deferredSceneItems == null ? null :
                container.savedObjects?.Find(obj => obj != null && obj.sceneIndex == 0);

            var vesselById = new Dictionary<Guid, VesselRecord>(bootstrap.Vessels.Count);
            for (int i = 0; i < bootstrap.Vessels.Count; i++)
            {
                VesselRecord vr = bootstrap.Vessels[i];
                if (vr != null && vr.VesselId != Guid.Empty && !vesselById.ContainsKey(vr.VesselId))
                    vesselById[vr.VesselId] = vr;
            }

            if (deferredSceneItems != null && bootstrap.Items.Count > JoinBootstrapCodec.MaxItems)
                throw new InvalidDataException("Invalid bootstrap item count.");
            var itemById = new Dictionary<uint, ItemRecord>(bootstrap.Items.Count);
            for (int i = 0; i < bootstrap.Items.Count; i++)
            {
                ItemRecord item = bootstrap.Items[i];
                if (item == null || item.ItemId == 0 || itemById.ContainsKey(item.ItemId))
                {
                    if (deferredSceneItems != null)
                        throw new InvalidDataException("Missing or duplicate bootstrap item identity.");
                    continue;
                }
                if (deferredSceneItems != null && item.ItemId > int.MaxValue)
                    throw new InvalidDataException("Bootstrap item identity exceeds the native instance ID range.");
                itemById[item.ItemId] = item;
            }

            var rebuiltPrefabs = new List<SavePrefabData>(bootstrap.Items.Count);
            for (int i = 0; i < bootstrap.Items.Count; i++)
            {
                ItemRecord item = bootstrap.Items[i];
                DecodeItemMetadataKey(item.SceneKey, out int encodedParentObj, out int encodedInvSlot);
                bool stageOwnBelt = joinPlayer != null && item.Placement == ItemPlacementKind.PlayerBelt &&
                    player.PlayerId != Guid.Empty && item.HolderPlayerId == player.PlayerId && item.SlotKey < 5;
                if (deferredSceneItems != null && !stageOwnBelt && (encodedInvSlot >= 100 ||
                    (item.Placement == ItemPlacementKind.Container && item.ParentItemId != 0)))
                {
                    // The native save loader indexes CargoCarrier.carriers after two frames,
                    // before remote islands or mod-added carts necessarily exist. Keep these
                    // records in the server bootstrap, out of the temporary native load image.
                    deferredSceneItems.Add(item);
                    continue;
                }

                if (!stageOwnBelt && item.VesselId != Guid.Empty &&
                    vesselById.TryGetValue(item.VesselId, out var support) && support.IsDynamicClone &&
                    !vesselSceneMap.ContainsKey(item.VesselId))
                {
                    deferredSceneItems?.Add(item);
                    continue;
                }
                int parentObj = stageOwnBelt ? 0 : encodedParentObj;
                VesselRecord itemVessel = null;
                if (item.VesselId != Guid.Empty &&
                    vesselSceneMap.TryGetValue(item.VesselId, out int vScene) &&
                    (item.Placement == ItemPlacementKind.VesselDeck ||
                     item.Placement == ItemPlacementKind.Container ||
                     item.Placement == ItemPlacementKind.Fixture))
                {
                    parentObj = vScene;
                    vesselById.TryGetValue(item.VesselId, out itemVessel);
                }

                if (parentObj == 0 && item.ParentItemId != 0 &&
                    (item.Placement == ItemPlacementKind.Container || item.Placement == ItemPlacementKind.Fixture))
                {
                    parentObj = ResolveContainerAncestorParentObject(item, itemById, vesselSceneMap, vesselById, out itemVessel);
                }

                int invSlot = item.Placement == ItemPlacementKind.PlayerBelt
                    ? (int)item.SlotKey
                    : (encodedInvSlot >= 100 ? encodedInvSlot : -1);

                int crateId = !stageOwnBelt && item.ParentItemId > 0 ? unchecked((int)item.ParentItemId) : 0;

                // SaveablePrefab.Load treats data.position as body-local (SaveableObject.TransformPoint)
                // and data.rotation as world rotation. ItemRecord stores body-local rotation for
                // items directly bound to a vessel (VesselId != Guid.Empty), so compose with the
                // vessel's saved body rotation only for those records.
                Quaternion saveRot = SanitizeRotation(item.LocalRot);
                if (item.VesselId != Guid.Empty && itemVessel != null && item.Placement != ItemPlacementKind.PlayerBelt)
                    saveRot = SanitizeRotation(itemVessel.Rot) * saveRot;

                // The transient Dedicated loader has no authenticated crew
                // journal yet. Seed identity/placement now and project Good
                // labels after the server sends the matching journal and owners.
                int nativeMissionSlot = deferredSceneItems != null || item.MissionIndex < 0 ||
                    item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId != player.PlayerId ||
                    item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId != player.CrewId
                    ? -1 : item.MissionIndex;
                var prefab = new SavePrefabData(
                    stageOwnBelt ? (Vector3)joinPlayer.position : item.LocalPos,
                    saveRot,
                    item.PrefabIndex,
                    item.IsSold,
                    item.Nailed,
                    item.Health,
                    item.Amount,
                    invSlot,
                    crateId,
                    nativeMissionSlot,
                    parentObj,
                    item.DaysInStorage,
                    unchecked((int)item.ItemId));
                if (item.ExtraValues != null && item.ExtraValues.Length >= 5)
                {
                    prefab.extraValue0 = item.ExtraValues[0];
                    prefab.extraValue1 = item.ExtraValues[1];
                    prefab.extraValue2 = item.ExtraValues[2];
                    prefab.extraValue3 = item.ExtraValues[3];
                    prefab.extraValue4 = item.ExtraValues[4];
                }
                rebuiltPrefabs.Add(prefab);
            }
            container.savedPrefabs = rebuiltPrefabs;
            return EnsureLoadSafeFields(container);
        }

        private static JoinBootstrapData FilterBootstrapWithoutDynamicClones(JoinBootstrapData source)
        {
            var keptVessels = new List<VesselRecord>(source.Vessels.Count);
            var excludedVesselIds = new HashSet<Guid>();
            var excludedBoatIndices = new HashSet<ushort>();
            Vector3 firstExcludedPos = Vector3.zero;
            bool hasExcludedPos = false;
            Vector3 matchedExcludedPos = Vector3.zero;
            bool hasMatchedExcludedPos = false;
            for (int i = 0; i < source.Vessels.Count; i++)
            {
                VesselRecord vr = source.Vessels[i];
                if (vr == null) continue;
                if (vr.IsDynamicClone)
                {
                    if (!hasExcludedPos)
                    {
                        firstExcludedPos = vr.RealPos;
                        hasExcludedPos = true;
                    }
                    if (source.Player != null &&
                        ((vr.VesselId != Guid.Empty && vr.VesselId == source.Player.SupportVesselId) ||
                         (source.Player.SupportBoatIndex > 0 && vr.BoatIndex == source.Player.SupportBoatIndex)))
                    {
                        matchedExcludedPos = vr.RealPos;
                        hasMatchedExcludedPos = true;
                    }
                    if (vr.VesselId != Guid.Empty) excludedVesselIds.Add(vr.VesselId);
                    excludedBoatIndices.Add(vr.BoatIndex);
                }
                else
                {
                    keptVessels.Add(vr);
                }
            }

            bool playerNeedsRemap = source.Player != null &&
                source.Player.SupportKind == SupportAnchorKind.Vessel &&
                (excludedVesselIds.Contains(source.Player.SupportVesselId) ||
                 excludedBoatIndices.Contains(source.Player.SupportBoatIndex) ||
                 source.Player.SupportBoatIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex);

            bool hasGuideItem = false;
            for (int i = 0; i < source.Items.Count; i++)
            {
                ItemRecord item = source.Items[i];
                if (item != null && CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount))
                {
                    hasGuideItem = true;
                    break;
                }
            }

            if (excludedVesselIds.Count == 0 && excludedBoatIndices.Count == 0 && !playerNeedsRemap && !hasGuideItem)
                return source;

            var itemById = new Dictionary<uint, ItemRecord>(source.Items.Count);
            for (int i = 0; i < source.Items.Count; i++)
            {
                ItemRecord item = source.Items[i];
                if (item != null && item.ItemId != 0 && !itemById.ContainsKey(item.ItemId))
                    itemById[item.ItemId] = item;
            }

            var removedGuideIds = hasGuideItem ? new HashSet<uint>() : null;
            var keptItems = new List<ItemRecord>(source.Items.Count);
            for (int i = 0; i < source.Items.Count; i++)
            {
                ItemRecord item = source.Items[i];
                if (item == null) continue;
                if (CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount))
                {
                    if (item.ItemId != 0) removedGuideIds.Add(item.ItemId);
                    continue;
                }
                if (IsItemAnchoredToExcludedVessel(item, itemById, excludedVesselIds, excludedBoatIndices))
                    continue;
                keptItems.Add(item);
            }

            PlayerRecord playerCopy = source.Player != null ? source.Player.Clone() : null;
            if (playerCopy != null && removedGuideIds != null && removedGuideIds.Count > 0 && playerCopy.BeltItemIds != null)
            {
                for (int s = 0; s < playerCopy.BeltItemIds.Length; s++)
                    if (removedGuideIds.Contains(playerCopy.BeltItemIds[s]))
                        playerCopy.BeltItemIds[s] = 0;
            }
            if (playerCopy != null && playerNeedsRemap)
            {
                if (keptVessels.Count > 0)
                {
                    VesselRecord fallback = keptVessels[0];
                    playerCopy.SupportVesselId = fallback.VesselId;
                    playerCopy.SupportBoatIndex = fallback.BoatIndex;
                    playerCopy.SupportPos = new Vector3(0f, 2f, 0f);
                    playerCopy.SupportRot = Quaternion.identity;
                }
                else
                {
                    Vector3 fallbackRef = hasMatchedExcludedPos
                        ? matchedExcludedPos
                        : (hasExcludedPos ? firstExcludedPos : Vector3.zero);
                    playerCopy.SupportKind = SupportAnchorKind.Shore;
                    playerCopy.SupportVesselId = Guid.Empty;
                    playerCopy.SupportBoatIndex = 0;
                    playerCopy.SupportPos = WorldPortCatalog.FindNearestPort(fallbackRef, out PortCatalogEntry nearestPort, out _)
                        ? new Vector3(nearestPort.X, 1.5f, nearestPort.Z)
                        : Vector3.zero;
                    playerCopy.SupportRot = Quaternion.identity;
                }
            }

            var filtered = new JoinBootstrapData
            {
                WorldId = source.WorldId,
                SchemaVersion = source.SchemaVersion,
                WorldEpoch = source.WorldEpoch,
                BaselineTick = source.BaselineTick,
                GameDay = source.GameDay,
                TimeOfDay = source.TimeOfDay,
                DomainRevision = source.DomainRevision,
                Player = playerCopy,
                AllPurchasedHouses = (ushort[])(source.AllPurchasedHouses ?? Array.Empty<ushort>()).Clone(),
                AllPurchasedHouseCrewIds = (Guid[])(source.AllPurchasedHouseCrewIds ?? Array.Empty<Guid>()).Clone(),
                PlayerCrewHouses = (ushort[])(source.PlayerCrewHouses ?? Array.Empty<ushort>()).Clone(),
            };
            filtered.Vessels.AddRange(keptVessels);
            filtered.Items.AddRange(keptItems);
            return filtered;
        }

        private static bool IsItemAnchoredToExcludedVessel(
            ItemRecord item,
            Dictionary<uint, ItemRecord> itemById,
            HashSet<Guid> excludedVesselIds, HashSet<ushort> excludedBoatIndices)
        {
            ItemRecord cur = item;
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (cur.VesselId != Guid.Empty && excludedVesselIds.Contains(cur.VesselId))
                    return true;
                DecodeItemMetadataKey(cur.SceneKey, out int parentObj, out _);
                if (parentObj >= DynamicBoatCloneManager.FirstClonedSceneIndex ||
                    (parentObj > 0 && excludedBoatIndices.Contains((ushort)parentObj)))
                    return true;
                if (cur.ParentItemId == 0 || !itemById.TryGetValue(cur.ParentItemId, out ItemRecord parent))
                    break;
                cur = parent;
            }
            return false;
        }

        internal static void ResetPersonalState(SaveContainer sc)
        {
            if (sc == null) return;
            sc.playerGold = 0;
            int curLen = (sc.playerCurrency != null && sc.playerCurrency.Length > 0) ? sc.playerCurrency.Length : 4;
            int repLen = (sc.playerReputation != null && sc.playerReputation.Length > 0) ? sc.playerReputation.Length : 4;
            sc.playerCurrency = new int[curLen];
            sc.currentCurrency = 0;
            sc.playerReputation = new int[repLen];
            sc.savedMissions = new SaveMissionData[5];
            sc.loggedMissions = new LoggedMission[10];
            sc.tradeReceipts = new TradeReceipt[12];
            sc.quests = null;
            sc.playerKnownPrices = null;
            sc.currencyDayLogs = null;
            sc.dayLogs = new DaySheet[21];
            sc.foodDebt = 100f;
            sc.sleepDebt = 100f;
            sc.tobaccoWhite = 0f;
            sc.tobaccoGreen = 0f;
            sc.tobaccoBlack = 0f;
            sc.tobaccoBrown = 0f;
            EnsureLoadSafeFields(sc);
        }

        internal static void SanitizeItemSpawnerCooldowns(SaveContainer sc)
        {
            if (sc?.itemSpawnerCooldowns == null) return;
            var sanitized = (float[])sc.itemSpawnerCooldowns.Clone();
            for (int i = 0; i < sanitized.Length; i++)
            {
                float cd = sanitized[i];
                // Preserve vanilla unused slot markers (-5f in (-10f, 0f]); reset active timers
                // and taken one-time/secret markers (-999f) so WorldServer is the sole authority.
                if (float.IsNaN(cd) || float.IsInfinity(cd) || cd > 0f || cd <= -10f)
                    sanitized[i] = 0f;
            }
            sc.itemSpawnerCooldowns = sanitized;
        }

        private static int ResolveContainerAncestorParentObject(
            ItemRecord item,
            Dictionary<uint, ItemRecord> itemById,
            Dictionary<Guid, int> vesselSceneMap,
            Dictionary<Guid, VesselRecord> vesselById,
            out VesselRecord ancestorVessel)
        {
            ancestorVessel = null;
            ItemRecord chainCur = item;
            for (int depth = 0; depth < 8 && chainCur != null && chainCur.ParentItemId != 0; depth++)
            {
                if (!itemById.TryGetValue(chainCur.ParentItemId, out ItemRecord anc) || anc == null)
                    break;
                if (anc.VesselId != Guid.Empty && vesselSceneMap.TryGetValue(anc.VesselId, out int ancVesselScene))
                {
                    if (vesselById != null) vesselById.TryGetValue(anc.VesselId, out ancestorVessel);
                    return ancVesselScene;
                }
                DecodeItemMetadataKey(anc.SceneKey, out int ancParentObj, out _);
                if (ancParentObj > 0)
                    return ancParentObj;
                chainCur = anc;
            }
            return 0;
        }

        internal static void DecodeItemMetadataKey(string sceneKey, out int parentObject, out int inventorySlot)
        {
            parentObject = 0;
            inventorySlot = -1;
            if (string.IsNullOrWhiteSpace(sceneKey))
                return;

            string[] parts = sceneKey.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.StartsWith("parent:", StringComparison.Ordinal))
                {
                    if (int.TryParse(part.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p > 0)
                        parentObject = p;
                }
                else if (part.StartsWith("inv:", StringComparison.Ordinal))
                {
                    if (int.TryParse(part.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int inv) && inv >= 100)
                        inventorySlot = inv;
                }
            }
        }

        public static byte[] SynthesizeSaveBytes(byte[] templateBytes, JoinBootstrapData bootstrap)
        {
            SaveContainer container = SynthesizeSaveContainer(templateBytes, bootstrap);
            return SerializeContainer(container);
        }

        public static void StripDynamicClonesFromSaveContainer(SaveContainer container)
            => StripDynamicClonesFromSaveContainer(container, excludePrefabInstanceIds: null, forceRemapPlayer: false);

        public static void StripDynamicClonesFromSaveContainer(
            SaveContainer container,
            ICollection<int> excludePrefabInstanceIds,
            bool forceRemapPlayer = false,
            Vector3? explicitFallbackPos = null,
            Quaternion? explicitFallbackRot = null)
        {
            if (container == null) return;
            var excludedContainerIds = new HashSet<int>();
            if (excludePrefabInstanceIds != null)
            {
                foreach (int id in excludePrefabInstanceIds)
                {
                    if (id > 0) excludedContainerIds.Add(id);
                }
            }
            if (container.savedPrefabs != null)
            {
                for (int i = 0; i < container.savedPrefabs.Count; i++)
                {
                    SavePrefabData sp = container.savedPrefabs[i];
                    if (sp != null && DynamicBoatCloneManager.IsClonedSceneIndex(sp.itemParentObject) && sp.instanceId > 0)
                        excludedContainerIds.Add(sp.instanceId);
                }
                for (int pass = 0; pass < 8; pass++)
                {
                    int before = excludedContainerIds.Count;
                    for (int i = 0; i < container.savedPrefabs.Count; i++)
                    {
                        SavePrefabData sp = container.savedPrefabs[i];
                        if (sp != null && sp.crateId > 0 && excludedContainerIds.Contains(sp.crateId) && sp.instanceId > 0)
                            excludedContainerIds.Add(sp.instanceId);
                    }
                    if (excludedContainerIds.Count == before) break;
                }
                container.savedPrefabs.RemoveAll(sp =>
                    sp != null &&
                    (CoopGuideScrollPolicy.IsGuide(sp.prefabIndex, sp.itemAmount) ||
                     (sp.instanceId > 0 && excludedContainerIds.Contains(sp.instanceId)) ||
                     DynamicBoatCloneManager.IsClonedSceneIndex(sp.itemParentObject) ||
                     (sp.crateId > 0 && excludedContainerIds.Contains(sp.crateId))));
            }
            if (container.savedObjects != null)
            {
                SaveObjectData playerObj = null;
                var strippedClonePositions = new List<Vector3>();
                var keptOwnedBoats = new List<SaveObjectData>();
                for (int i = 0; i < container.savedObjects.Count; i++)
                {
                    SaveObjectData so = container.savedObjects[i];
                    if (so == null) continue;
                    if (so.sceneIndex == 0 && playerObj == null)
                    {
                        playerObj = so;
                    }
                    else if (DynamicBoatCloneManager.IsClonedSceneIndex(so.sceneIndex))
                    {
                        strippedClonePositions.Add(so.position);
                    }
                    else if (so.sceneIndex > 0 &&
                             !WorldPortCatalog.IsHouseSceneIndex((ushort)so.sceneIndex) &&
                             so.extraSetting)
                    {
                        keptOwnedBoats.Add(so);
                    }
                }

                bool nearStrippedClone = forceRemapPlayer;
                if (!nearStrippedClone && playerObj != null && strippedClonePositions.Count > 0)
                {
                    bool nearKeptOwnedBoat = false;
                    for (int i = 0; i < keptOwnedBoats.Count; i++)
                    {
                        if (Vector3.Distance(playerObj.position, keptOwnedBoats[i].position) <= 35f)
                        {
                            nearKeptOwnedBoat = true;
                            break;
                        }
                    }
                    if (!nearKeptOwnedBoat)
                    {
                        for (int i = 0; i < strippedClonePositions.Count; i++)
                        {
                            if (Vector3.Distance(playerObj.position, strippedClonePositions[i]) <= 65f)
                            {
                                nearStrippedClone = true;
                                break;
                            }
                        }
                    }
                }

                if (nearStrippedClone)
                {
                    Vector3 refPos = playerObj != null
                        ? playerObj.position
                        : (strippedClonePositions.Count > 0 ? strippedClonePositions[0] : Vector3.zero);
                    Vector3 safePos = Vector3.zero;
                    Quaternion safeRot = Quaternion.identity;
                    if (explicitFallbackPos.HasValue)
                    {
                        safePos = explicitFallbackPos.Value;
                        safeRot = SanitizeRotation(explicitFallbackRot ?? Quaternion.identity);
                    }
                    else if (keptOwnedBoats.Count > 0)
                    {
                        SaveObjectData bestBoat = keptOwnedBoats[0];
                        float bestDistSq = (bestBoat.position - refPos).sqrMagnitude;
                        for (int i = 1; i < keptOwnedBoats.Count; i++)
                        {
                            float dSq = (keptOwnedBoats[i].position - refPos).sqrMagnitude;
                            if (dSq < bestDistSq)
                            {
                                bestDistSq = dSq;
                                bestBoat = keptOwnedBoats[i];
                            }
                        }
                        safeRot = SanitizeRotation(bestBoat.rotation);
                        safePos = bestBoat.position + safeRot * new Vector3(0f, 2f, 0f);
                    }
                    else if (WorldPortCatalog.FindNearestPort(refPos, out PortCatalogEntry nearestPort, out _))
                    {
                        safePos = new Vector3(nearestPort.X, 1.5f, nearestPort.Z);
                        safeRot = Quaternion.identity;
                    }

                    if (playerObj != null)
                    {
                        playerObj.position = safePos;
                        playerObj.rotation = safeRot;
                    }
                    else
                    {
                        container.savedObjects.Insert(0, new SaveObjectData(
                            safePos,
                            safeRot,
                            Quaternion.identity,
                            0,
                            false,
                            0f,
                            0f,
                            0f,
                            null,
                            null,
                            null));
                    }
                }

                container.savedObjects.RemoveAll(so => so != null && DynamicBoatCloneManager.IsClonedSceneIndex(so.sceneIndex));
            }
            if (container.modData != null && container.modData.Count > 0)
            {
                var keysToRemove = new List<string>();
                foreach (var kv in container.modData)
                {
                    if (kv.Key != null && kv.Key.StartsWith("SEboatSails.", StringComparison.Ordinal) &&
                        int.TryParse(kv.Key.Substring("SEboatSails.".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sceneIdx) &&
                        DynamicBoatCloneManager.IsClonedSceneIndex(sceneIdx))
                    {
                        keysToRemove.Add(kv.Key);
                    }
                }
                for (int i = 0; i < keysToRemove.Count; i++)
                    container.modData.Remove(keysToRemove[i]);
            }
        }

        public static byte[] SynthesizeSaveBytesForExport(
            byte[] templateBytes,
            JoinBootstrapData bootstrap,
            byte[] preservePersonalFromSaveBytes = null)
            => SynthesizeSaveBytesForExportWithLiveOverlay(templateBytes, bootstrap, preservePersonalFromSaveBytes, null);

        public static byte[] SynthesizeSaveBytesForExportWithLiveOverlay(
            byte[] templateBytes,
            JoinBootstrapData bootstrap,
            byte[] preservePersonalFromSaveBytes,
            LiveSceneExportOverlay liveOverlay)
            => SynthesizeSaveBytesForExportFromDatabase(templateBytes, bootstrap, preservePersonalFromSaveBytes,
                liveOverlay, null, null, false, null, null);

        internal static byte[] SynthesizeSaveBytesForExportFromDatabase(
            byte[] templateBytes,
            JoinBootstrapData bootstrap,
            byte[] preservePersonalFromSaveBytes,
            LiveSceneExportOverlay liveOverlay,
            Dictionary<string, string> importedModData,
            CurrencyRatesDto authoritativeRates,
            bool importedCurrencyRates,
            IReadOnlyList<MissionEntry> crewJournal,
            EconomyStateMsg market,
            bool hostedOwner = false,
            ClimateStateMsg climate = null, WorldDatabase managedSave = null, OwnerExportView hostedView = null)
        {
            if (managedSave != null)
            {
                if (hostedOwner && hostedView != null && ReferenceEquals(hostedView.Database, managedSave)) hostedView.RequireHostedExportable();
                else OwnerExportView.RequireSoloExportable(managedSave);
                EconomyEngine.RequireNativeCreditExportable(managedSave, bootstrap?.Player?.PlayerId ?? Guid.Empty, projected: true);
            }
            JoinBootstrapData filtered = bootstrap != null ? FilterBootstrapWithoutDynamicClones(bootstrap) : null;
            SaveContainer container = DeserializeOrCreateTemplate(templateBytes);
            // The synthesized savedPrefabs are rebuilt from the checkpoint. Keep the
            // original native identities as independent evidence against a reused ID.
            var originalPrefabs = container.savedPrefabs;
            container = SynthesizeSaveContainerCore(container, filtered, null, false, importedModData);
            container.currencyRates = VanillaExportState.ExportCurrencyRates(authoritativeRates, importedCurrencyRates, container.currencyRates);
            // The vanilla market snapshot changes throughout a session while the
            // profile-side FX may still be the original import. Prefer current FX.
            if (market != null && market.HasFx && market.FxDay >= (authoritativeRates?.FxDay ?? 0))
                container.currencyRates = VanillaExportState.ExportCurrencyRates(
                    new CurrencyRatesDto { Rates = market.Rates, FxDay = market.FxDay }, true, container.currencyRates);
            if (importedModData != null)
            {
                foreach (var kv in importedModData)
                {
                    if (string.Equals(kv.Key, DiceJournal.SaveKey, StringComparison.Ordinal) ||
                        string.Equals(kv.Key, TradeWorldIdentity.SaveKey, StringComparison.Ordinal) ||
                        string.Equals(kv.Key, LocalSaveState.LiveHostSessionModKey, StringComparison.Ordinal) ||
                        ShipyardNativeSchema.IsManaged(kv.Key))
                        continue;
                    if (!container.modData.ContainsKey(kv.Key)) container.modData[kv.Key] = kv.Value;
                }
            }

            SaveContainer diskFallback = null;
            if (preservePersonalFromSaveBytes != null && preservePersonalFromSaveBytes.Length > 0)
            {
                try
                {
                    using (var ms = new MemoryStream(preservePersonalFromSaveBytes, false))
                        diskFallback = new BinaryFormatter().Deserialize(ms) as SaveContainer;
                }
                catch { }
                // The hosted stop replaces this very save: without it the owner's journals would be gone.
                if (hostedOwner && diskFallback == null)
                    throw new InvalidDataException("Your current save could not be read. It was not overwritten.");
            }
            LiveSceneSaveMerger.ApplyOverlay(container, liveOverlay, diskFallback);
            // The overlay supplies the native spawner layout, but shared timers are
            // owned by the checkpoint, including when no scene or old slot was available.
            container.itemSpawnerCooldowns = WorldServerHost.ProjectForageCooldownsForNativeSave(
                managedSave, container.itemSpawnerCooldowns, templateBytes);
            ClimateSaveBaseline.WriteNativeForExport(container.modData, climate, managedSave, importedModData);
            ApplyManagedHammockSave(container, managedSave, originalPrefabs, diskFallback?.savedPrefabs);
            if (managedSave != null)
            {
                var physicalVittles=VittlesNativeSave.Project(managedSave,container.modData,IndexSavedPrefabs(container.savedPrefabs));
                foreach(var row in container.savedPrefabs)
                    if(row!=null&&row.instanceId>0&&physicalVittles.Contains((uint)row.instanceId))
                        VittlesNativeSave.VerifyProjectedComponent(managedSave,(uint)row.instanceId,row.prefabIndex,row.itemHealth,row.itemAmount,
                            new[]{row.extraValue0,row.extraValue1,row.extraValue2,row.extraValue3,row.extraValue4});
            }
            ApplyVanillaMarketExport(container, market);
            // The server crew journal represents this player. A current in-game
            // capture takes precedence; an old empty checkpoint does not erase
            // the owner's existing disk journal. After hosting, the crew journal is
            // the only truth: finished missions of the old slot must not return.
            if (crewJournal != null && (hostedOwner || liveOverlay?.SavedMissions == null))
            {
                var missions = new SaveMissionData[5];
                foreach (MissionEntry m in crewJournal)
                {
                    if (m.MissionIndex >= missions.Length) continue;
                    if (m.PostalKind != 0 && !m.IsMailParcel)
                    {
                        // The journal cannot express a Postal Expansion letter; the owner's scene can.
                        if (hostedOwner && liveOverlay?.SavedMissions?.Length > m.MissionIndex)
                            missions[m.MissionIndex] = liveOverlay.SavedMissions[m.MissionIndex];
                        continue;
                    }
                    missions[m.MissionIndex] = new SaveMissionData(m.MissionIndex, m.OriginPort, m.DestinationPort,
                        m.GoodPrefabIndex, m.GoodCount, m.TotalPrice, m.InsuranceLevel, m.Distance,
                        m.DeliveredGoods, m.DueDay);
                }
                container.savedMissions = missions;
            }
            // Old standalone checkpoints can still carry the original save as a
            // template. Never reactivate its previous live-host identity on export.
            container.modData?.Remove(LocalSaveState.LiveHostSessionModKey);
            EnsureLoadSafeFields(container);
            StripDynamicClonesFromSaveContainer(container);
            TryRestoreVanillaBoatAttachments(container, filtered);
            if (hostedOwner)
            {
                AddMissingStockAttachments(container, filtered);
                KeepUnidentifiedObjects(container, diskFallback);
            }
            return SerializeContainer(container);
        }

        // The import leaves out what it cannot identify, such as a mod's house. The hosted stop replaces the
        // very save it came from, so the old row must stay there. Ropes and anchors follow their boat instead.
        private static void KeepUnidentifiedObjects(SaveContainer container, SaveContainer slot)
        {
            if (slot?.savedObjects == null) return;
            var skipped = new HashSet<int>(WorldPackExporter.ReadFleet(slot).Skipped);
            if (skipped.Count == 0) return;
            var written = new HashSet<int>();
            foreach (SaveObjectData row in container.savedObjects)
                if (row != null) written.Add(row.sceneIndex);
            foreach (SaveObjectData row in slot.savedObjects)
                if (row != null && row.extraSetting && skipped.Contains(row.sceneIndex) &&
                    LiveFleetSlots.Current.TryGetValue(row.sceneIndex, out var kind) &&
                    kind.Kind == VanillaSaveImporter.FleetSlotKind.Other &&
                    !IsAnchorOrMooringRopeInScene(row.sceneIndex) && written.Add(row.sceneIndex))
                    container.savedObjects.Add(row);
        }

        // The scene can have no usable gear for a boat far from the owner. The importer's stock
        // numbering still names its anchor and ropes, so an anchored boat does not drift off in solo.
        private static void AddMissingStockAttachments(SaveContainer container, JoinBootstrapData bootstrap)
        {
            if (bootstrap?.Vessels == null) return;
            foreach (VesselRecord vessel in bootstrap.Vessels)
            {
                if (vessel == null || vessel.IsStored) continue;
                int scene = vessel.PrefabIndex > 0 ? vessel.PrefabIndex : vessel.BoatIndex;
                if (!HasVanillaHullRecord(container, scene)) continue;
                if (vessel.AnchorSet && VanillaSaveImporter.IsStockAnchorScene(scene, scene + 9))
                    TryAddVanillaBoatAttachment(container, vessel, scene, scene + 9, vessel.RealPos, vessel.Rot, true);
                if (vessel.Moorings == null) continue;
                foreach (MooringLinkDto link in vessel.Moorings)
                    if (link != null && link.IsActive && !link.IsVesselTarget &&
                        VanillaSaveImporter.IsStockMooringScene(scene, link.MooringIndex, scene + 1 + link.MooringIndex))
                        TryAddVanillaBoatAttachment(container, vessel, scene, scene + 1 + link.MooringIndex,
                            link.TargetRealPos, vessel.Rot, false);
            }
        }

        private static void TryRestoreVanillaBoatAttachments(SaveContainer container, JoinBootstrapData bootstrap)
        {
            if (bootstrap?.Vessels == null || bootstrap.Vessels.Count == 0 || container.savedObjects == null) return;
            try { RestoreVanillaBoatAttachmentsInScene(container, bootstrap); }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[SaveExport] Native anchor/mooring registry unavailable: " + ex.GetType().Name);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RestoreVanillaBoatAttachmentsInScene(SaveContainer container, JoinBootstrapData bootstrap)
        {
            // Add only scene records whose native Unity components tell us
            // which exact boat and rope they belong to. Do not invent IDs
            // for a dry/headless export without the native scene registry.
            if (SaveLoadManager.instance == null) return;
            SaveableObject[] registry = SaveLoadManager.instance.GetCurrentObjects();
            if (registry == null) return;
            Vector3 worldOffset = FloatingOriginManager.instance != null
                ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            foreach (VesselRecord vessel in bootstrap.Vessels)
            {
                if (vessel == null || vessel.IsStored || vessel.IsDynamicClone)
                    continue;
                int scene = vessel.PrefabIndex > 0 ? vessel.PrefabIndex : vessel.BoatIndex;
                if (scene <= 0 || scene >= registry.Length || !HasVanillaHullRecord(container, scene)) continue;
                SaveableObject hull = registry[scene];
                if (hull == null || hull.sceneIndex != scene) continue;
                BoatMooringRopes gear = hull.GetComponentInChildren<BoatMooringRopes>(true);
                if (gear == null) gear = hull.GetComponentInParent<BoatMooringRopes>();
                if (gear == null) continue;
                if (vessel.AnchorSet && gear.anchor != null)
                {
                    for (int child = scene + 1; child <= scene + 10 && child < registry.Length; child++)
                    {
                        SaveableObject candidate = registry[child];
                        if (candidate == null || candidate.sceneIndex != child || candidate.anchor != gear.anchor)
                            continue;
                        if (TryAddVanillaBoatAttachment(container, vessel, scene, child,
                            candidate.transform.position - worldOffset, candidate.transform.rotation, true))
                            break;
                    }
                }

                if (gear.ropes == null || vessel.Moorings == null) continue;
                foreach (MooringLinkDto link in vessel.Moorings)
                {
                    if (link == null || !link.IsActive || link.IsVesselTarget || link.MooringIndex >= gear.ropes.Length) continue;
                    PickupableBoatMooringRope rope = gear.ropes[link.MooringIndex];
                    if (rope == null) continue;
                    SaveableObject component = rope.GetComponent<SaveableObject>();
                    if (component == null || component.sceneIndex <= scene || component.sceneIndex >= registry.Length ||
                        registry[component.sceneIndex] != component) continue;
                    TryAddVanillaBoatAttachment(container, vessel, scene, component.sceneIndex,
                        link.TargetRealPos, component.transform.rotation, false, MooringSync.NativeSaveSlot(link), link.SpringLength);
                }
            }
        }

        private static bool HasVanillaHullRecord(SaveContainer container, int scene)
        {
            foreach (SaveObjectData entry in container.savedObjects)
                if (entry != null && entry.sceneIndex == scene && entry.extraSetting)
                    return true;
            return false;
        }

        internal static bool TryAddVanillaBoatAttachment(SaveContainer container, VesselRecord vessel,
            int hullScene, int attachmentScene, Vector3 realPosition, Quaternion rotation, bool anchor,
            int dockSlot = 0, float springLength = 0f)
        {
            if (attachmentScene <= hullScene || attachmentScene > hullScene + 10 ||
                DynamicBoatCloneManager.IsClonedSceneIndex(attachmentScene) ||
                WorldPortCatalog.IsHouseSceneIndex((ushort)attachmentScene) ||
                !((realPosition - vessel.RealPos).sqrMagnitude <= 120f * 120f))
                return false;
            float length = anchor ? vessel.AnchorLength : 0f;
            if (anchor && (!vessel.AnchorSet || !(length > 0.001f && length <= 1.05f))) return false;
            foreach (SaveObjectData entry in container.savedObjects)
                if (entry != null && entry.sceneIndex == attachmentScene)
                    return false;
            bool savedRope = !anchor && VanillaSaveImporter.HasSavedMooringLength(dockSlot, springLength);
            container.savedObjects.Add(new SaveObjectData(realPosition, rotation, Quaternion.identity,
                attachmentScene, true, savedRope ? dockSlot : length, savedRope ? springLength : 0f, 0f, null, null, null));
            return true;
        }

        private static void ApplyVanillaMarketExport(SaveContainer container, EconomyStateMsg market)
        {
            if (market?.Ports == null || container.marketsSupply == null) return;
            var supply = (float[][])container.marketsSupply.Clone();
            foreach (MarketPort port in market.Ports)
            {
                int index = port.Port;
                // Preserve template/live rows whose vanilla table shape cannot
                // be matched, rather than inventing ports or loading mod values.
                if (index < 0 || index >= supply.Length || port.Supply == null || supply[index] == null ||
                    supply[index].Length != port.Supply.Length) continue;
                supply[index] = (float[])port.Supply.Clone();
            }
            container.marketsSupply = supply;
        }

        private static void StripOldHammockTemplateState(SaveContainer container)
        {
            string prefix=HangingHammocksCompat.NativeSavePrefix;
            if (string.IsNullOrEmpty(prefix) || container.modData==null || container.savedPrefabs==null) return;
            foreach(var row in container.savedPrefabs)
                if(row!=null && row.instanceId>0 && row.prefabIndex>0)
                    container.modData.Remove(prefix+row.instanceId.ToString(CultureInfo.InvariantCulture));
        }

        private static void ApplyManagedHammockSave(SaveContainer container, WorldDatabase db,
            List<SavePrefabData> originalPrefabs, List<SavePrefabData> diskPrefabs)
        {
            if (db == null) return;
            var native = IndexSavedPrefabs(container.savedPrefabs);
            Dictionary<uint,int> source = null;
            if (db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarItemDetails) ||
                db.Sidecars.ContainsKey(HammockSaveLedger.Key))
            {
                source = IndexSavedPrefabs(originalPrefabs);
                if (diskPrefabs != null)
                    foreach (var row in IndexSavedPrefabs(diskPrefabs))
                        source[row.Key] = source.TryGetValue(row.Key, out int old) && old != row.Value ? 0 : row.Value;
            }
            HammockSaveLedger.ApplyNative(db, container.modData, native, HangingHammocksCompat.NativeSavePrefix, source);
        }

        private static Dictionary<uint,int> IndexSavedPrefabs(List<SavePrefabData> rows)
        {
            var result = new Dictionary<uint,int>();
            if (rows != null)
                foreach (var row in rows)
                    if (row != null && row.instanceId > 0)
                    {
                        uint id = (uint)row.instanceId;
                        result[id] = result.ContainsKey(id) ? 0 : row.prefabIndex;
                    }
            return result;
        }

        internal static byte[] SerializeContainer(SaveContainer container)
        {
            using (var ms = new MemoryStream(4096))
            {
                new BinaryFormatter().Serialize(ms, container);
                return ms.ToArray();
            }
        }

        private static SaveObjectData TakeUnusedObject(Dictionary<int, List<SaveObjectData>> byScene, int sceneKey, HashSet<SaveObjectData> usedObjs)
        {
            if (!byScene.TryGetValue(sceneKey, out List<SaveObjectData> bucket))
                return null;
            for (int i = 0; i < bucket.Count; i++)
            {
                SaveObjectData candidate = bucket[i];
                if (!usedObjs.Contains(candidate))
                    return candidate;
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryEnsureDynamicBoatCloneRuntime(VesselRecord vessel)
        {
            // Offline save synthesis has no Unity registry. With a live registry, only
            // the clone we actually registered may receive this record and its cargo.
            if (ReferenceEquals(SaveLoadManager.instance, null)) return true;
            try
            {
                if (!DynamicBoatCloneManager.EnsureClone(vessel.BoatIndex, vessel.PrefabIndex, vessel.VesselId,
                        vessel.RealPos, vessel.Rot, suppressDefaultSails: vessel.HasCustomRig) ||
                    !DynamicBoatCloneManager.OwnsRoot(vessel.BoatIndex, SaveLoadManager.instance.GetObject(vessel.BoatIndex)))
                    return false;
                DynamicBoatCloneManager.MarkBootstrapApplied(vessel.BoatIndex, vessel.Generation,
                    deferLiveRigProof: DynamicBoatCloneManager.RequiresShipyardProof(vessel.HasCustomRig, vessel.ModRig));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Bootstrap] Cannot create clone " + vessel.BoatIndex + ": " + ex.Message);
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsValidSceneIndexInRuntimeRegistry(int sceneIdx)
        {
            if (sceneIdx <= 0) return false;
            try
            {
                if (SaveLoadManager.instance == null) return true;
                SaveableObject[] objs = SaveLoadManager.instance.GetCurrentObjects();
                return objs == null || (sceneIdx < objs.Length && objs[sceneIdx] != null);
            }
            catch
            {
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsAnchorOrMooringRopeInScene(int sceneIdx)
        {
            if (sceneIdx <= 0) return false;
            try
            {
                if (SaveLoadManager.instance == null) return false;
                SaveableObject[] objs = SaveLoadManager.instance.GetCurrentObjects();
                if (objs == null || sceneIdx >= objs.Length) return false;
                SaveableObject so = objs[sceneIdx];
                return so != null && (so.anchor != null || so.GetComponent<PickupableBoatMooringRope>() != null);
            }
            catch
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<int> TryReadOwnPartOptions(int sceneIdx)
        {
            if (sceneIdx <= 0) return null;
            try
            {
                if (SaveLoadManager.instance == null) return null;
                SaveableObject so = SaveLoadManager.instance.GetObject(sceneIdx);
                // GetData walks sails (possibly still under construction) and runs third-party save hooks.
                var parts = so != null ? so.GetComponent<BoatCustomParts>() : null;
                if (parts == null || parts.availableParts == null) return null;
                var options = new List<int>(parts.availableParts.Count);
                foreach (var part in parts.availableParts) options.Add(part.activeOption);
                return options;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Customization that leaves the vessel's own stock rig alone. Vanilla LoadData strips sails only
        /// for the slots in <c>masts</c>, so an empty array keeps the ones the hull starts with; the parts
        /// repeat the hull's own options. The template's data must not be used here: that hull may belong
        /// to another player and carry a refit. Never null: Shipyard Expansion's CleanLoad needs an object.
        /// </summary>
        private static SaveBoatCustomizationData KeepOwnStockCustomization()
            => new SaveBoatCustomizationData { masts = Array.Empty<bool>() };

        // Loading reads parts and colours by fixed index. A joining client's transient save is completed from its
        // own hull; an export keeps the recorded values, which HostedSlotVerifier compares with the world.
        internal static List<int> MergePartOptions(IList<int> recorded, List<int> own, bool joining, bool preserveNativeOrder)
        {
            var options = recorded != null ? new List<int>(recorded) : new List<int>();
            if (preserveNativeOrder || own == null || !joining && options.Count > 0) return options;
            if (options.Count > own.Count) options.RemoveRange(own.Count, options.Count - own.Count);
            for (int i = options.Count; i < own.Count; i++) options.Add(own[i]);
            return options;
        }

        private static void ApplyVesselCustomizationToSaveObject(SaveObjectData obj, VesselRecord vr, int sceneIdx,
            Dictionary<string, string> modData, bool joining, bool keepNativePartOrder)
        {
            if (obj == null || vr == null) return;
            // The template may contain a sold ship's entry at this scene index.
            modData?.Remove("SEboatSails." + sceneIdx);
            bool hasParts = vr.PartLayout != null && vr.PartLayout.Length > 0;
            bool hasColors = vr.HullColors != null && vr.HullColors.Length > 0;
            if (obj.customization == null)
                obj.customization = KeepOwnStockCustomization();
            var data = obj.customization;
            if (data.sails == null) data.sails = new List<SaveSailData>();
            // LoadData tests only the length of masts. A saved row with 48 slots and no sails is a hull whose
            // owner took them all down (the importer records no custom rig for it): it must stay bare.
            if (vr.HasCustomRig ? data.masts == null || data.masts.Length < 48 : data.masts != null && data.masts.Length > 0 && data.masts.Length < 48)
                data.masts = new bool[48];
            else if (data.masts == null)
                data.masts = Array.Empty<bool>();

            // Shipyard Expansion's ConvertSave precedes CleanLoad and indexes the hull's parts too.
            data.partActiveOptions = MergePartOptions(hasParts ? vr.PartLayout : (IList<int>)data.partActiveOptions,
                keepNativePartOrder ? null : TryReadOwnPartOptions(sceneIdx), joining, keepNativePartOrder);
            if (hasColors) data.customColors = (int[])vr.HullColors.Clone();
            // Native BoatCustomColors.LoadColors reads all five entries unconditionally.
            if (joining && data.customColors != null && data.customColors.Length < 5)
            {
                int[] colors = { -1, -1, -1, -1, -1 };
                data.customColors.CopyTo(colors, 0);
                data.customColors = colors;
            }
            if (vr.HasCustomRig)
            {
                data.sails.Clear();
                if (vr.Sails != null)
                {
                    for (int i = 0; i < vr.Sails.Length; i++)
                    {
                        NetSailConfiguration sc = vr.Sails[i];
                        if (sc == null) continue;
                        obj.customization.sails.Add(new SaveSailData
                        {
                            prefabIndex = sc.Prefab,
                            mastIndex = sc.Mast,
                            installHeight = sc.Height,
                            minAngle = sc.MinAngle,
                            maxAngle = sc.MaxAngle,
                            health = sc.Health,
                            sailColor = sc.Color,
                            scaleY = sc.ScaleY,
                            scaleZ = sc.ScaleZ,
                        });
                    }
                }
                if (modData != null && !string.IsNullOrEmpty(vr.ModRig))
                    modData["SEboatSails." + sceneIdx] = vr.ModRig;
                if (joining) ShipyardExpansionRig.PrepareColdJoinCloneRig(vr, data, sceneIdx);
            }
        }

        private static void ApplyBootstrapObjectsAndPlayer(
            SaveContainer container,
            JoinBootstrapData bootstrap,
            PlayerRecord player,
            Dictionary<Guid, int> vesselSceneMap,
            bool joining, HashSet<int> keepNativeParts)
        {
            if (container.savedObjects == null)
                container.savedObjects = new List<SaveObjectData>();

            var objsBySceneIndex = new Dictionary<int, List<SaveObjectData>>();
            var usedObjs = new HashSet<SaveObjectData>();
            SaveObjectData playerObj = null;
            for (int i = container.savedObjects.Count - 1; i >= 0; i--)
            {
                SaveObjectData existingObj = container.savedObjects[i];
                if (existingObj == null || existingObj.sceneIndex < 0 ||
                    (existingObj.sceneIndex > 0 && !IsValidSceneIndexInRuntimeRegistry(existingObj.sceneIndex)))
                {
                    container.savedObjects.RemoveAt(i);
                }
            }
            for (int i = 0; i < container.savedObjects.Count; i++)
            {
                SaveObjectData existingObj = container.savedObjects[i];
                if (existingObj == null || existingObj.sceneIndex < 0) continue;
                if (existingObj.sceneIndex == 0 && playerObj == null)
                    playerObj = existingObj;
                if (!objsBySceneIndex.TryGetValue(existingObj.sceneIndex, out List<SaveObjectData> bucket))
                {
                    bucket = new List<SaveObjectData>();
                    objsBySceneIndex[existingObj.sceneIndex] = bucket;
                }
                bucket.Add(existingObj);
            }

            for (int i = 0; i < bootstrap.Vessels.Count; i++)
            {
                VesselRecord vr = bootstrap.Vessels[i];
                bool isDynamicClone = vr.IsDynamicClone;
                SaveObjectData obj = null;
                if (isDynamicClone)
                {
                    if (!TryEnsureDynamicBoatCloneRuntime(vr))
                    {
                        if (objsBySceneIndex.TryGetValue(vr.BoatIndex, out var local))
                            usedObjs.UnionWith(local);
                        continue;
                    }
                    obj = TakeUnusedObject(objsBySceneIndex, vr.BoatIndex, usedObjs);
                }
                else
                {
                    if (vr.PrefabIndex > 0)
                        obj = TakeUnusedObject(objsBySceneIndex, vr.PrefabIndex, usedObjs);
                    if (obj == null && vr.BoatIndex > 0)
                        obj = TakeUnusedObject(objsBySceneIndex, vr.BoatIndex, usedObjs);
                }

                if (obj != null)
                {
                    usedObjs.Add(obj);
                    obj.position = vr.RealPos;
                    obj.rotation = vr.Rot;
                    obj.extraSetting = true;
                    obj.extraValue = vr.WaterLevel;
                    obj.extraValue1 = vr.HullDamage;
                    obj.extraValue2 = vr.Oakum;
                    ApplyVesselCustomizationToSaveObject(obj, vr, obj.sceneIndex, container.modData, joining, keepNativeParts?.Contains(obj.sceneIndex) == true);
                    vesselSceneMap[vr.VesselId] = obj.sceneIndex;
                }
                else
                {
                    int sceneIdx = isDynamicClone
                        ? vr.BoatIndex
                        : (vr.PrefabIndex > 0 ? vr.PrefabIndex : vr.BoatIndex);
                    if (sceneIdx > 0 && IsValidSceneIndexInRuntimeRegistry(sceneIdx))
                    {
                        var created = new SaveObjectData(
                            vr.RealPos,
                            vr.Rot,
                            Quaternion.identity,
                            sceneIdx,
                            true,
                            vr.WaterLevel,
                            vr.HullDamage,
                            vr.Oakum,
                            null,
                            null,
                            null);
                        ApplyVesselCustomizationToSaveObject(created, vr, sceneIdx, container.modData, joining, keepNativeParts?.Contains(sceneIdx) == true);
                        container.savedObjects.Add(created);
                        usedObjs.Add(created);
                        vesselSceneMap[vr.VesselId] = sceneIdx;
                    }
                    else if (sceneIdx > 0)
                    {
                        Plugin.Logger?.LogWarning("[Bootstrap] Skipping unknown vessel sceneIndex=" + sceneIdx + " not present in local SaveLoadManager registry.");
                    }
                }
            }

            // Apply crew-exclusive house ownership (201..206) and clear ownership on unowned boats/houses.
            var crewHouseSet = bootstrap.PlayerCrewHouses != null && bootstrap.PlayerCrewHouses.Length > 0
                ? new HashSet<ushort>(bootstrap.PlayerCrewHouses)
                : null;
            for (int i = container.savedObjects.Count - 1; i >= 0; i--)
            {
                SaveObjectData existingObj = container.savedObjects[i];
                if (existingObj == null) continue;
                if (existingObj.sceneIndex > 0 && existingObj.sceneIndex <= ushort.MaxValue &&
                    WorldPortCatalog.IsHouseSceneIndex((ushort)existingObj.sceneIndex))
                {
                    bool ownedHouse = crewHouseSet != null && crewHouseSet.Contains((ushort)existingObj.sceneIndex);
                    existingObj.extraSetting = ownedHouse;
                    usedObjs.Add(existingObj);
                    continue;
                }
                if (existingObj.sceneIndex > 0 && !usedObjs.Contains(existingObj))
                {
                    if (existingObj.customization == null &&
                        (IsAnchorOrMooringRopeInScene(existingObj.sceneIndex) ||
                         (existingObj.texture == null && existingObj.textures == null)))
                    {
                        container.savedObjects.RemoveAt(i);
                        continue;
                    }
                    existingObj.extraSetting = false;
                    existingObj.extraValue = 0f;
                }
            }
            if (crewHouseSet != null)
            {
                foreach (ushort houseIdx in crewHouseSet)
                {
                    if (!objsBySceneIndex.ContainsKey(houseIdx) && IsValidSceneIndexInRuntimeRegistry(houseIdx))
                    {
                        container.savedObjects.Add(new SaveObjectData(
                            Vector3.zero,
                            Quaternion.identity,
                            Quaternion.identity,
                            houseIdx,
                            true,
                            0f,
                            0f,
                            0f,
                            null,
                            null,
                            null));
                    }
                }
            }

            Vector3 spawnPos = player != null ? player.SupportPos : Vector3.zero;
            Quaternion spawnRot = player != null ? SanitizeRotation(player.SupportRot) : Quaternion.identity;
            if (player != null && player.SupportKind == SupportAnchorKind.Vessel)
            {
                if (TryFindBootstrapVessel(bootstrap.Vessels, player, out VesselRecord matchedVr))
                {
                    Vector3 hullLocal = HasValidDeckOffset(player.SupportPos)
                        ? player.SupportPos
                        : new Vector3(0f, 2f, 0f);
                    ResolveVesselSpawnPose(matchedVr, hullLocal, player.SupportRot, out spawnPos, out spawnRot);
                }
                else if (bootstrap.Vessels.Count > 0)
                {
                    ResolveVesselSpawnPose(bootstrap.Vessels[0], new Vector3(0f, 2f, 0f), Quaternion.identity, out spawnPos, out spawnRot);
                }
                else
                {
                    spawnPos = Vector3.zero;
                }
            }

            if (spawnPos != Vector3.zero || playerObj == null)
            {
                if (playerObj != null)
                {
                    if (spawnPos != Vector3.zero)
                    {
                        playerObj.position = spawnPos;
                        playerObj.rotation = spawnRot;
                    }
                }
                else
                {
                    container.savedObjects.Insert(0, new SaveObjectData(
                        spawnPos,
                        spawnRot,
                        Quaternion.identity,
                        0,
                        false,
                        0f,
                        0f,
                        0f,
                        null,
                        null,
                        null));
                }
            }
        }

        internal static bool TryResolveFreshJoinSpawnPose(
            JoinBootstrapData bootstrap,
            out Vector3 worldPos,
            out Quaternion worldRot,
            out ushort targetBoatIndex)
        {
            targetBoatIndex = 0;
            PlayerRecord player = bootstrap?.Player;
            worldPos = player != null ? player.SupportPos : Vector3.zero;
            worldRot = player != null ? SanitizeRotation(player.SupportRot) : Quaternion.identity;
            if (bootstrap == null || player == null)
                return false;

            if (player.SupportKind == SupportAnchorKind.Vessel)
            {
                if (TryFindBootstrapVessel(bootstrap.Vessels, player, out VesselRecord matchedVr))
                {
                    Vector3 hullLocal = HasValidDeckOffset(player.SupportPos)
                        ? player.SupportPos
                        : new Vector3(0f, 2f, 0f);
                    ResolveVesselSpawnPose(matchedVr, hullLocal, player.SupportRot, out worldPos, out worldRot);
                    targetBoatIndex = matchedVr.BoatIndex;
                }
                else
                {
                    ResolveFallbackPierPose(player.SupportSceneKey, out worldPos, out worldRot);
                    targetBoatIndex = 0;
                    return true;
                }
            }
            else if (!WorldServerHost.IsFinite(worldPos) || worldPos == Vector3.zero)
            {
                ResolveFallbackPierPose(player.SupportSceneKey, out worldPos, out worldRot);
                targetBoatIndex = 0;
                return true;
            }

            return true;
        }

        private static void ResolveFallbackPierPose(string supportSceneKey, out Vector3 dockPos, out Quaternion dockRot)
        {
            int region = 0;
            if (!string.IsNullOrEmpty(supportSceneKey))
            {
                if (supportSceneKey.IndexOf("Emerald", StringComparison.OrdinalIgnoreCase) >= 0) region = 1;
                else if (supportSceneKey.IndexOf("Aestrin", StringComparison.OrdinalIgnoreCase) >= 0) region = 2;
            }
            WorldDatabase.GetRegionStarterSpec(region, out _, out _, out _, out dockPos, out dockRot, out _, out _, out _, out _, out _);
        }

        private static bool HasValidDeckOffset(Vector3 pos)
        {
            if (float.IsNaN(pos.x) || float.IsNaN(pos.y) || float.IsNaN(pos.z) ||
                float.IsInfinity(pos.x) || float.IsInfinity(pos.y) || float.IsInfinity(pos.z))
                return false;
            return pos != Vector3.zero && pos.sqrMagnitude < 10000f;
        }

        private static bool TryFindBootstrapVessel(List<VesselRecord> vessels, PlayerRecord player, out VesselRecord matched)
        {
            matched = null;
            if (vessels == null || player == null) return false;
            if (player.SupportVesselId != Guid.Empty)
            {
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord vr = vessels[i];
                    if (vr != null && vr.VesselId == player.SupportVesselId &&
                        (player.SupportBoatIndex == 0 || vr.BoatIndex == player.SupportBoatIndex))
                    {
                        matched = vr;
                        return true;
                    }
                }
                return false;
            }
            if (player.SupportBoatIndex > 0)
            {
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord vr = vessels[i];
                    if (vr != null && vr.BoatIndex == player.SupportBoatIndex)
                    {
                        matched = vr;
                        return true;
                    }
                }
            }
            return false;
        }

        private static Quaternion SanitizeRotation(Quaternion q)
            => WorldPortCatalog.NormalizeOrIdentity(q);

        private static void ResolveVesselSpawnPose(
            VesselRecord vr,
            Vector3 hullLocalPos,
            Quaternion hullLocalRot,
            out Vector3 worldPos,
            out Quaternion worldRot)
        {
            Vector3 hullOffset = Vector3.zero;
            Quaternion hullInBody = Quaternion.identity;
            if (!TryResolveLiveHullInBody(vr.BoatIndex, vr.PrefabIndex, out hullOffset, out hullInBody) &&
                !BoatSync.TryGetCachedHullInBody(vr.BoatIndex, out hullOffset, out hullInBody))
            {
                WorldPortCatalog.TryGetVesselHullInBody(vr.PrefabIndex, out hullOffset, out hullInBody);
            }

            TryConvertHullLocalToBodyLocal(hullOffset, hullInBody, hullLocalPos, out Vector3 bodyLocalPos);
            Quaternion safeBodyRot = SanitizeRotation(vr.Rot);
            Quaternion bodyLocalRot = WorldPortCatalog.NormalizeOrIdentity(SanitizeRotation(hullInBody) * SanitizeRotation(hullLocalRot));
            worldPos = vr.RealPos + (safeBodyRot * bodyLocalPos);
            worldRot = WorldPortCatalog.NormalizeOrIdentity(safeBodyRot * bodyLocalRot);
        }

        private static bool TryResolveLiveHullInBody(ushort boatIndex, int sceneIndex, out Vector3 hullOffset, out Quaternion hullRot)
        {
            hullOffset = Vector3.zero;
            hullRot = Quaternion.identity;
            try
            {
                return TryResolveLiveHullInBodyCore(boatIndex, sceneIndex, out hullOffset, out hullRot);
            }
            catch
            {
                // Ignore when Unity scene objects or ECalls are unavailable (e.g. smoke harness).
                hullOffset = Vector3.zero;
                hullRot = Quaternion.identity;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryResolveLiveHullInBodyCore(ushort boatIndex, int sceneIndex, out Vector3 hullOffset, out Quaternion hullRot)
        {
            hullOffset = Vector3.zero;
            hullRot = Quaternion.identity;
            if (SaveLoadManager.instance == null) return false;
            Transform liveHull = BoatLocator.FindByIndex(boatIndex, out _);
            if (liveHull == null)
            {
                SaveableObject[] objs = SaveLoadManager.instance.GetCurrentObjects();
                int lookupIdx = objs != null && boatIndex < objs.Length &&
                                DynamicBoatCloneManager.OwnsRoot(boatIndex, objs[boatIndex])
                    ? boatIndex
                    : sceneIndex;
                if (lookupIdx > 0 && objs != null && lookupIdx < objs.Length && objs[lookupIdx] != null)
                    liveHull = EmbarkHull.Of(objs[lookupIdx]);
            }
            if (liveHull != null)
            {
                Transform liveBody = BoatSync.ResolveSaveableBody(liveHull);
                if (liveBody != null)
                {
                    hullOffset = Quaternion.Inverse(liveBody.rotation) * (liveHull.position - liveBody.position);
                    hullRot = Quaternion.Inverse(liveBody.rotation) * liveHull.rotation;
                    BoatSync.TryCacheHullInBody(boatIndex, liveHull, liveBody);
                    return true;
                }
            }
            return false;
        }

        internal static bool TryConvertHullLocalToBodyLocal(
            Vector3 hullOffsetInBody,
            Quaternion hullRotInBody,
            Vector3 hullLocalPos,
            out Vector3 bodyLocalPos)
        {
            bodyLocalPos = hullOffsetInBody + (hullRotInBody * hullLocalPos);
            return true;
        }

        internal static SaveContainer DeserializeOrCreateTemplate(byte[] templateBytes)
        {
            if (templateBytes != null && templateBytes.Length > 0)
            {
                string prefix = Encoding.UTF8.GetString(templateBytes, 0, Math.Min(NeutralTemplateMarker.Length, templateBytes.Length));
                if (!prefix.StartsWith(NeutralTemplateMarker, StringComparison.Ordinal))
                {
                    try
                    {
                        using (var ms = new MemoryStream(templateBytes, false))
                        {
                            if (new BinaryFormatter().Deserialize(ms) is SaveContainer sc)
                                return EnsureLoadSafeFields(sc);
                        }
                    }
                    catch { }
                }
            }

            SaveContainer captured = null;
            try
            {
                captured = TryCaptureLiveSceneTemplate();
            }
            catch { }

            var localDonor = EnsureLoadSafeFields(captured ?? CreateBlankSaveContainer());
            ShipyardNativeSchema.MarkLocalDonor(localDonor);
            return localDonor;
        }

        private static SaveContainer CreateBlankSaveContainer()
        {
            try
            {
                if (PlayerGold.currency == null)
                    PlayerGold.currency = new int[4];
                return new SaveContainer();
            }
            catch
            {
                return (SaveContainer)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SaveContainer));
            }
        }

        private static SaveContainer EnsureLoadSafeFields(SaveContainer sc)
        {
            if (sc.savedObjects == null) sc.savedObjects = new List<SaveObjectData>();
            if (sc.savedPrefabs == null) sc.savedPrefabs = new List<SavePrefabData>();
            if (sc.charts == null) sc.charts = new List<ChartData>();
            if (sc.savedMissions == null || sc.savedMissions.Length != 5)
            {
                var prev = sc.savedMissions;
                sc.savedMissions = new SaveMissionData[5];
                if (prev != null) Array.Copy(prev, sc.savedMissions, Math.Min(prev.Length, sc.savedMissions.Length));
            }
            if (sc.loggedMissions == null || sc.loggedMissions.Length < 10)
            {
                var prev = sc.loggedMissions;
                sc.loggedMissions = new LoggedMission[10];
                if (prev != null) Array.Copy(prev, sc.loggedMissions, Math.Min(prev.Length, sc.loggedMissions.Length));
            }
            for (int i = 0; i < sc.loggedMissions.Length; i++)
            {
                if (sc.loggedMissions[i] == null)
                    sc.loggedMissions[i] = new LoggedMission();
            }
            if (sc.dayLogs == null) sc.dayLogs = new DaySheet[21];
            if (sc.tradeReceipts == null || sc.tradeReceipts.Length < 12)
            {
                var prevTr = sc.tradeReceipts;
                sc.tradeReceipts = new TradeReceipt[12];
                if (prevTr != null) Array.Copy(prevTr, sc.tradeReceipts, Math.Min(prevTr.Length, sc.tradeReceipts.Length));
            }
            if (sc.portDemands == null) sc.portDemands = new int[0][];
            if (sc.playerCurrency == null || sc.playerCurrency.Length < 4)
            {
                var prevCur = sc.playerCurrency;
                sc.playerCurrency = new int[4];
                if (prevCur != null) Array.Copy(prevCur, sc.playerCurrency, prevCur.Length);
            }
            if (sc.playerReputation == null || sc.playerReputation.Length < 4)
            {
                var prevRep = sc.playerReputation;
                sc.playerReputation = new int[4];
                if (prevRep != null) Array.Copy(prevRep, sc.playerReputation, prevRep.Length);
            }
            if (sc.modData == null) sc.modData = new Dictionary<string, string>();
            if (sc.gameVersion < 1) sc.gameVersion = 1;
            float qNormSq = (float)sc.wavesRotation.x * (float)sc.wavesRotation.x +
                            (float)sc.wavesRotation.y * (float)sc.wavesRotation.y +
                            (float)sc.wavesRotation.z * (float)sc.wavesRotation.z +
                            (float)sc.wavesRotation.w * (float)sc.wavesRotation.w;
            if (qNormSq < 1e-4f || float.IsNaN(qNormSq) || float.IsInfinity(qNormSq))
                sc.wavesRotation = Quaternion.identity;
            if (sc.wavesInertia <= 0.1f || float.IsNaN(sc.wavesInertia) || float.IsInfinity(sc.wavesInertia))
                sc.wavesInertia = 10f;
            if (sc.wavesMagnitude <= 0.1f || float.IsNaN(sc.wavesMagnitude) || float.IsInfinity(sc.wavesMagnitude))
                sc.wavesMagnitude = 5f;
            if (sc.foodDebt <= 0f || float.IsNaN(sc.foodDebt) || float.IsInfinity(sc.foodDebt)) sc.foodDebt = 100f;
            if (sc.sleepDebt <= 0f || float.IsNaN(sc.sleepDebt) || float.IsInfinity(sc.sleepDebt)) sc.sleepDebt = 100f;
            // SaveLoadManager.LoadGame iterates currencyDayLogs[0..3] without inner null checks when currencyDayLogs != null.
            if (sc.currencyDayLogs != null)
            {
                for (int i = 0; i < sc.currencyDayLogs.Length; i++)
                {
                    if (sc.currencyDayLogs[i] == null)
                    {
                        sc.currencyDayLogs = null;
                        break;
                    }
                }
            }
            return sc;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SaveContainer TryCaptureLiveSceneTemplate()
        {
            if (SaveLoadManager.instance == null)
                return null;

            var sc = CreateBlankSaveContainer();
            sc.gameVersion = 1;
            sc.lastVisitedPort = -1;
            sc.day = 1;
            sc.time = 10f;
            sc.food = 100f;
            sc.water = 100f;
            sc.sleep = 100f;
            sc.vitamins = 100f;
            sc.protein = 100f;
            sc.foodDebt = 100f;
            sc.sleepDebt = 100f;
            sc.wavesRotation = Quaternion.identity;
            sc.wavesInertia = 10f;
            sc.wavesMagnitude = 5f;
            sc.savedObjects = new List<SaveObjectData>();
            sc.savedPrefabs = new List<SavePrefabData>();
            sc.modData = new Dictionary<string, string>();

            if (CurrencyMarket.instance != null && CurrencyMarket.instance.currentPrices != null)
                sc.currencyRates = (float[])CurrencyMarket.instance.currentPrices.Clone();

            Vector3 offset = FloatingOriginManager.instance != null
                ? FloatingOriginManager.instance.outCurrentOffset
                : Vector3.zero;

            SaveableObject[] objects = SaveLoadManager.instance.GetCurrentObjects();
            if (objects != null)
            {
                for (int i = 0; i < objects.Length; i++)
                {
                    SaveableObject obj = objects[i];
                    if (obj == null) continue;
                    SaveBoatCustomizationData cust = obj.customization != null ? obj.customization.GetData() : null;
                    // Start unowned in the neutral template; SynthesizeSaveContainer activates only server-owned vessels.
                    bool extra = cust != null ? false : obj.extraSetting;
                    if (obj.anchor != null)
                        extra = false;
                    if (obj.GetComponent<PickupableBoatMooringRope>() != null)
                        extra = false;
                    sc.savedObjects.Add(new SaveObjectData(
                        obj.transform.position - offset,
                        obj.transform.rotation,
                        Quaternion.identity,
                        obj.sceneIndex,
                        extra,
                        0f,
                        0f,
                        0f,
                        null,
                        null,
                        cust));
                }
            }

            if (Port.ports != null)
            {
                int portLen = Port.ports.Length;
                sc.portDemands = new int[portLen][];
                sc.marketsSupply = new float[portLen][];
                sc.marketsKnownPrices = new PriceReport[portLen][];
                sc.missionWarehouses = new int[portLen][];
                for (int i = 0; i < portLen; i++)
                {
                    Port p = Port.ports[i];
                    if (p == null) continue;
                    if (p.island != null)
                        sc.portDemands[i] = p.island.GetDemandSaveData();
                    IslandMarket m = p.GetComponent<IslandMarket>();
                    if (m != null)
                    {
                        sc.marketsSupply[i] = m.currentSupply;
                        sc.marketsKnownPrices[i] = m.knownPrices;
                    }
                    IslandMissionOffice office = p.GetComponent<IslandMissionOffice>();
                    if (office != null)
                        sc.missionWarehouses[i] = office.GetData();
                }
            }

            if (DayLogs.instance != null && DayLogs.instance.dayLogs != null && sc.currencyDayLogs != null)
            {
                int len = Math.Min(sc.currencyDayLogs.Length, DayLogs.instance.dayLogs.Length);
                for (int i = 0; i < len; i++)
                {
                    if (DayLogs.instance.dayLogs[i] != null)
                        sc.currencyDayLogs[i] = DayLogs.instance.dayLogs[i].GetSaveData();
                }
            }

            return sc;
        }

        public static Guid DeriveWorldGuid(string worldId) => TradeWorldIdentity.Derive(worldId);

        public void Reset()
        {
            // Retry only already-dirty native events; never snapshot a departing/empty scene.
            try { lock (LocalInstanceSlot.Gate) if (LocalInstanceSlot.IsActiveOwnerLease(ProfileLease)) ReceiptBook?.Depart(); }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
            ClearOwnerPersonalSource();
            _templateChunks.Clear();
            _bootstrapChunks.Clear();
            _expectedTemplateSha = "";
            _expectedWorldEpoch = 0UL;
            _expectedWorldId = "";
            _expectedPlayerId = Guid.Empty;
            _bootstrapSessionId = 0UL;
            _largeWorldBootstrap = false;
            _shipyardProofTemplate = null; _shipyardProof = null;
            _bootstrapBaselineTick = 0L;
            _cachedTemplateBytes = null;
            _bootstrapRawBytes = 0;
            _bootstrapCrc32 = 0u;
            BootstrapReady = false;
            _refreshReceived = false;
            LastBootstrap = null;
            _deferredSceneItems = null;
            LastSynthesizedSaveBytes = null;
            AppliedBaselineTick = 0L;
            LastError = "";
            if (!SafeIsCurrentlyLoading())
                ClearStagedLoadFile();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SafeIsCurrentlyLoading()
        {
            try { return GameState.currentlyLoading; }
            catch { return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool SafeIsStagedLoadReady()
        {
            try { return SavePatches.StagedLoadReady; }
            catch { return false; }
        }

        private static string SanitizeSha(string sha)
        {
            if (string.IsNullOrEmpty(sha)) return "empty";
            var sb = new StringBuilder(sha.Length);
            for (int i = 0; i < sha.Length; i++)
            {
                char c = sha[i];
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return sb.ToString();
        }
    }
}
