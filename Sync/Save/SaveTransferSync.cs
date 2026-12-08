using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Streams the host's world save to a joining client and loads it there with the client's own
    /// character profile overlaid (see <see cref="CoopProfile"/>). This is how the guest ends up in
    /// the HOST's world — the same islands, economy and (far-away) boat position — instead of needing
    /// a copy of the host's save on disk.
    ///
    /// <para><b>Host:</b> <see cref="SendSaveTo"/> serializes the host's current save file into
    /// reliable, ordered chunks (Begin → Chunk* → End).</para>
    /// <para><b>Client:</b> reassembles the bytes, deserializes the host <see cref="SaveContainer"/>,
    /// merges its profile, writes the merged save to the coop slot and triggers the game's normal
    /// load flow through <c>StartMenu</c>.</para>
    /// </summary>
    public sealed class SaveTransferSync
    {
        private const int ChunkSize = 16 * 1024;
        private const int MaxOutboundQueue = 96;
        private const int MaxChunksPerFrame = 16;

        private static readonly FieldInfo StartMenuAnimsPlaying =
            typeof(StartMenu).GetField("animsPlaying", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo StartMenuLoadGame =
            typeof(StartMenu).GetMethod("LoadGame", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(int) }, null);

        /// <summary>Sanity ceilings on a Begin header. Both numbers come straight off the wire and are
        /// used to size arrays, so a corrupt (or hostile) header would otherwise be an instant
        /// out-of-memory on the client. A Sailwind save is a few MB; these are generous.</summary>
        private const int MaxSaveBytes = 256 * 1024 * 1024;
        private const int MaxChunkCount = MaxSaveBytes / ChunkSize + 16;
        private const float RegistryWaitSeconds = 5f;
        private const long OutboundStallTimeoutMs = 60000;
        public const int FastResumeRawSentinel = -1;
        public const int FastResumeRejectRawSentinel = -2;
        public const string LiveHostSessionModKey = "SailwindCoop.LiveHostSession";

        private sealed class OutboundSnapshot
        {
            public NetPeer Peer;
            public uint NetId;
            public byte[] Bytes;
            public int Count;
            public int NextIndex;
            public long LastProgressTick;
            public string Suffix;
        }

        private readonly CoopNet _net;
        private readonly List<OutboundSnapshot> _outboundStreams = new List<OutboundSnapshot>();
        private readonly byte[] _chunkSlice = new byte[ChunkSize];
        private readonly SaveSnapshotChunkMsg _outboundChunkMsg = new SaveSnapshotChunkMsg();

        /// <summary>Which save slot (0..6) the client writes the merged host world into and loads.
        /// 6 (default) is a dedicated hidden co-op slot (slot6.save) that does not touch vanilla slots 0..5.</summary>
        public int CoopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;

        // Client reassembly state.
        private byte[] _assembled;
        private bool[] _receivedMask;
        private int _expectedChunks;
        private int _receivedChunks;
        private int _totalBytes;
        private int _rawBytes;      // announced size after unpacking; 0 = not compressed
        private int _hostGameVersion;
        private JoinWorldManifest _worldManifest;
        private bool _receiving;
        private int _loadEpoch;
        private int _routineGen;
        private int _savedSlot = -1;
        private bool _savedSlotHadFlag;
        private bool _savedSlotWasActive;
        private int _savedSlotTarget = -1;
        private bool _loadPending;
        private int _hostLoadSlot = -1;
        private string _stagedLoadPath;
        private bool _readingStagedWorld;

        internal bool LoadingHostWorld => LoadingHostCopyFor(SaveSlots.currentSlot);
        internal bool LoadingHostCopyFor(int slot) => _hostLoadSlot >= 0 && _hostLoadSlot == slot;
        internal bool DiscardLoadedWorld { get; set; }
        internal bool ProtectLocalSlot => _loadPending || DiscardLoadedWorld;

        internal string GetStagedLoadPath()
        {
            if (!LoadingHostWorld || _stagedLoadPath == null) return null;
            _readingStagedWorld = true;
            return _stagedLoadPath;
        }

        /// <summary>Raised on the client right after the merged save has been loaded, so the runtime
        /// can flip into the "in host's world" state. Runs on the Unity main thread. The argument is
        /// false when the session that asked for the load was torn down while it ran: the loaded
        /// world is still a host's copy, but nobody is connected to it.</summary>
        public event Action<bool> OnSaveLoaded;

        /// <summary>The transfer or the load of the host's world failed in this session. The host
        /// has been told; the join cannot go on. Cleared by <see cref="Reset"/>.</summary>
        public bool Failed { get; private set; }

        public bool Receiving => _receiving;
        public bool Sending => _outboundStreams.Count > 0;
        public bool CheckingWorldCompatibility { get; private set; }
        public float Progress => _expectedChunks > 0 ? (float)_receivedChunks / _expectedChunks : 0f;
        public event Action<uint> OnSendCompleted;
        public event Action<uint> OnSendFailed;
        public Action OnFastResumeCompleted;
        public Action OnFastReconnectFallbackRequired;
        public Func<bool> CanCompleteFastResume;

        internal bool FastReconnectExpected { get; set; }
        internal string LastLoadedWorldToken { get; private set; } = "";
        private string _pendingLoadedWorldToken = "";

        internal void ClearLoadedWorldToken()
        {
            LastLoadedWorldToken = "";
            _pendingLoadedWorldToken = "";
        }

        public SaveTransferSync(CoopNet net) { _net = net; }

        // -----------------------------------------------------------------
        // Host: serialize + stream the current save file.
        // -----------------------------------------------------------------

        internal bool TryPrepareWorldCompatibility(out byte[] data, out string problem)
        {
            data = null;
            try
            {
                if (!SharedPrefabRegistry.TryGetDirectory(out var entries))
                    throw new InvalidDataException("the host's item registry is not ready");
                var manifest = new JoinWorldManifest();
                SharedPrefabRegistry.Capture(entries, manifest);
                ShatteredSeasCompat.CaptureWorldBoats(manifest);
                manifest.TerraWorld = TerraIncognitaCompat.CaptureHostWorld();
                data = manifest.Encode();
                problem = null;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[SaveTransfer] Could not verify the host's world: " + e);
                problem = "Join failed: " + e.Message + ".";
                return false;
            }
        }

        /// <summary>Streams the given serialized SaveContainer bytes to one client.</summary>
        public void SendSaveTo(NetPeer peer, byte[] bytes, byte[] worldCompatibility)
            => SendSaveTo(peer, 0, bytes, SaveCompression.Pack(bytes), worldCompatibility);

        internal void SendSaveTo(NetPeer peer, uint netId, byte[] bytes, byte[] packed, byte[] worldCompatibility)
        {
            if (peer == null || bytes == null || bytes.Length == 0)
            {
                Plugin.Logger.LogWarning("[SaveTransfer] Nothing to send to client (empty save)");
                return;
            }

            // The host stays frozen until the client has the whole snapshot, and a reliable channel
            // moves a fixed amount per round trip: fewer bytes is a shorter freeze on a slow link.
            int rawLength = bytes.Length;
            if (packed != null && packed.Length > 0 && packed.Length < rawLength) bytes = packed;
            else
            {
                packed = null;
                Plugin.Logger.LogWarning("[SaveTransfer] World snapshot not compressed, sending " + rawLength + " bytes as is");
            }

            int count = (bytes.Length + ChunkSize - 1) / ChunkSize;
            peer.Send(new SaveSnapshotBeginMsg
            {
                TotalBytes = bytes.Length,
                ChunkCount = count,
                GameVersion = HostGameVersion(),
                RawBytes = packed != null ? rawLength : 0,
                WorldCompatibility = worldCompatibility,
            }, DeliveryMethod.ReliableOrdered);

            for (int i = _outboundStreams.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_outboundStreams[i].Peer, peer) || (netId != 0 && _outboundStreams[i].NetId == netId))
                    _outboundStreams.RemoveAt(i);

            _outboundStreams.Add(new OutboundSnapshot
            {
                Peer = peer,
                NetId = netId,
                Bytes = bytes,
                Count = count,
                NextIndex = 0,
                LastProgressTick = _net.Clock.LocalTick,
                Suffix = packed != null ? " (gzip of " + rawLength + ")" : "",
            });
            TickSend();
        }

        public void SendFastResumeTo(NetPeer peer, uint netId, byte[] worldCompatibility)
        {
            if (_net.Role != Role.Host || peer == null) return;
            peer.Send(new SaveSnapshotBeginMsg
            {
                TotalBytes = 0,
                ChunkCount = 0,
                GameVersion = HostGameVersion(),
                RawBytes = FastResumeRawSentinel,
                WorldCompatibility = worldCompatibility ?? Array.Empty<byte>(),
            }, DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[SaveTransfer] Sent fast in-place world resume to NetId=" + netId);
            if (netId != 0)
            {
                try { OnSendCompleted?.Invoke(netId); }
                catch (Exception e) { Plugin.Logger.LogWarning("[SaveTransfer] OnSendCompleted: " + e.Message); }
            }
        }

        public void SendFastResumeRejectTo(NetPeer peer, uint netId)
        {
            if (_net.Role != Role.Host || peer == null) return;
            peer.Send(new SaveSnapshotBeginMsg
            {
                TotalBytes = 0,
                ChunkCount = 0,
                GameVersion = HostGameVersion(),
                RawBytes = FastResumeRejectRawSentinel,
                WorldCompatibility = Array.Empty<byte>(),
            }, DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[SaveTransfer] Rejected stale fast-reconnect request from NetId=" + netId + " without host pause or save");
        }

        public void ClearRemoteActor(uint netId)
        {
            if (netId == 0) return;
            for (int i = _outboundStreams.Count - 1; i >= 0; i--)
                if (_outboundStreams[i].NetId == netId) _outboundStreams.RemoveAt(i);
        }

        public void TickSend()
        {
            if (_net.Role != Role.Host || _net.State != LinkState.Connected || _outboundStreams.Count == 0) return;
            for (int s = _outboundStreams.Count - 1; s >= 0; s--)
            {
                var stream = _outboundStreams[s];
                var peer = stream.Peer;
                if (peer == null || peer.ConnectionState != ConnectionState.Connected)
                {
                    _outboundStreams.RemoveAt(s);
                    continue;
                }
                int sentThisTick = 0;
                while (stream.NextIndex < stream.Count &&
                       sentThisTick < MaxChunksPerFrame &&
                       peer.GetPacketsCountInReliableQueue(PeerExt.FileTransferChannel, true) < MaxOutboundQueue)
                {
                    int idx = stream.NextIndex++;
                    int offset = idx * ChunkSize;
                    int len = Math.Min(ChunkSize, stream.Bytes.Length - offset);
                    byte[] data;
                    if (len == ChunkSize)
                    {
                        Buffer.BlockCopy(stream.Bytes, offset, _chunkSlice, 0, len);
                        data = _chunkSlice;
                    }
                    else
                    {
                        data = new byte[len];
                        Buffer.BlockCopy(stream.Bytes, offset, data, 0, len);
                    }
                    _outboundChunkMsg.Index = idx;
                    _outboundChunkMsg.Data = data;
                    peer.Send(_outboundChunkMsg, DeliveryMethod.ReliableOrdered);
                    _outboundChunkMsg.Data = Array.Empty<byte>();
                    sentThisTick++;
                }
                if (sentThisTick > 0)
                    stream.LastProgressTick = _net.Clock.LocalTick;
                else if (stream.NextIndex < stream.Count &&
                         _net.Clock.LocalTick - stream.LastProgressTick > OutboundStallTimeoutMs)
                {
                    Plugin.Logger.LogWarning("[SaveTransfer] Aborting stalled save transfer for NetId=" + stream.NetId);
                    _outboundStreams.RemoveAt(s);
                    try { peer.Send(new SaveSnapshotEndMsg { Ok = false }, DeliveryMethod.ReliableOrdered); } catch { }
                    try { peer.Disconnect(); } catch { }
                    if (stream.NetId != 0)
                    {
                        try { OnSendFailed?.Invoke(stream.NetId); }
                        catch (Exception e) { Plugin.Logger.LogWarning("[SaveTransfer] OnSendFailed: " + e.Message); }
                    }
                    continue;
                }
                if (stream.NextIndex >= stream.Count)
                {
                    peer.Send(new SaveSnapshotEndMsg { Ok = true }, DeliveryMethod.ReliableOrdered);
                    Plugin.Logger.LogInfo("[SaveTransfer] Sent host save to client: " + stream.Bytes.Length +
                                          " bytes in " + stream.Count + " chunks" + stream.Suffix);
                    _outboundStreams.RemoveAt(s);
                    if (stream.NetId != 0)
                    {
                        try { OnSendCompleted?.Invoke(stream.NetId); }
                        catch (Exception e) { Plugin.Logger.LogWarning("[SaveTransfer] OnSendCompleted: " + e.Message); }
                    }
                }
            }
        }

        /// <summary>Reads the host's current save file bytes (the world the client will join).</summary>
        public static byte[] ReadHostSaveBytes()
        {
            try
            {
                string path = SavePatches.CurrentWorldPath();
                if (!File.Exists(path))
                {
                    Plugin.Logger.LogWarning("[SaveTransfer] Host save file not found: " + path);
                    return null;
                }
                return File.ReadAllBytes(path);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("[SaveTransfer] Failed to read host save: " + e);
                return null;
            }
        }

        /// <summary>True while <c>SaveLoadManager.DoSaveGame</c> is mid-write (its private <c>busy</c> flag).
        /// Used to wait for a forced host save to finish before reading the file off disk.</summary>
        public static bool HostSaveBusy()
        {
            try
            {
                var slm = SaveLoadManager.instance;
                if (slm == null) return false;
                var f = typeof(SaveLoadManager).GetField("busy", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) return (bool)f.GetValue(slm);
            }
            catch { }
            return false;
        }

        internal static int HostGameVersion()
        {
            try
            {
                var slm = SaveLoadManager.instance;
                if (slm == null) return -1;
                var f = typeof(SaveLoadManager).GetField("gameVersion", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) return (int)f.GetValue(slm);
            }
            catch { }
            return -1;
        }

        // -----------------------------------------------------------------
        // Client: reassemble, merge, load.
        // -----------------------------------------------------------------

        public void OnBegin(SaveSnapshotBeginMsg msg)
        {
            if (_net.Role != Role.Client || Failed) return;
            if (msg.TotalBytes == 0 && msg.ChunkCount == 0 && msg.RawBytes == FastResumeRawSentinel)
            {
                HandleFastResumeBegin(msg);
                return;
            }
            if (FastReconnectExpected)
            {
                TriggerFastReconnectFallback();
                return;
            }
            FastReconnectExpected = false;
            if (_receiving || CheckingWorldCompatibility || _loadPending || GameState.playing || GameState.currentlyLoading)
            {
                Plugin.Logger.LogWarning("[SaveTransfer] Rejected unexpected world snapshot while client state is busy or in world");
                NotifyHostLoaded(false);
                return;
            }
            int localVersion = HostGameVersion();
            if (localVersion < 0 || msg.GameVersion < 0 || localVersion != msg.GameVersion)
            {
                CoopBehaviour.Notice("Join failed: game save versions differ or could not be verified (host " +
                    msg.GameVersion + ", local " + localVersion + ").");
                Reset();
                NotifyHostLoaded(false);
                return;
            }

            // Validate BEFORE allocating: these two numbers size arrays and arrive from the network.
            if (msg.TotalBytes <= 0 || msg.TotalBytes > MaxSaveBytes ||
                msg.RawBytes < 0 || msg.RawBytes > MaxSaveBytes ||
                msg.ChunkCount <= 0 || msg.ChunkCount > MaxChunkCount ||
                // The sender always slices at ChunkSize, so the counts must agree.
                msg.ChunkCount != (msg.TotalBytes + ChunkSize - 1) / ChunkSize)
            {
                Plugin.Logger.LogError("[SaveTransfer] Rejected save header: " + msg.TotalBytes +
                                       " bytes / " + msg.ChunkCount + " chunks is out of range or " +
                                       "inconsistent - transfer aborted");
                CoopBehaviour.Notice("Join failed: the host sent an invalid world snapshot.");
                Reset();
                NotifyHostLoaded(false);
                return;
            }

            try { _worldManifest = JoinWorldManifest.Decode(msg.WorldCompatibility); }
            catch (Exception e)
            {
                RejectWorld("the host's world compatibility list could not be read: " + e.Message);
                return;
            }

            _expectedChunks = msg.ChunkCount;
            _totalBytes = msg.TotalBytes;
            _rawBytes = msg.RawBytes;
            _hostGameVersion = msg.GameVersion;
            _assembled = new byte[_totalBytes];
            _receivedMask = new bool[_expectedChunks];
            _receivedChunks = 0;
            _receiving = true;
            Plugin.Logger.LogInfo("[SaveTransfer] Receiving host save: " + _totalBytes + " bytes, " +
                                  _expectedChunks + " chunks" + (_rawBytes > 0 ? ", gzip of " + _rawBytes : "") +
                                  " (gameVersion=" + _hostGameVersion + ")");
        }

        public void OnChunk(SaveSnapshotChunkMsg msg)
        {
            if (_net.Role != Role.Client || !_receiving) return;
            if (_assembled == null || _receivedMask == null || msg.Index < 0 || msg.Index >= _expectedChunks) return;
            // Check against the length this exact index MUST have, not just an upper bound. Capping at
            // ChunkSize alone still let a sender advertise a small TotalBytes and then push full-size
            // chunks, so the sum overran _assembled.
            int offset = msg.Index * ChunkSize;
            int expected = msg.Index == _expectedChunks - 1
                ? _totalBytes - offset
                : ChunkSize;
            if (msg.Data == null || msg.Data.Length != expected || offset + expected > _assembled.Length)
            {
                Plugin.Logger.LogError("[SaveTransfer] Rejected chunk " + msg.Index + ": length " +
                                       (msg.Data?.Length ?? -1) + ", expected " + expected + " - transfer aborted");
                Reset();
                NotifyHostLoaded(false);
                return;
            }
            if (!_receivedMask[msg.Index])
            {
                _receivedMask[msg.Index] = true;
                _receivedChunks++;
            }
            Buffer.BlockCopy(msg.Data, 0, _assembled, offset, expected);
        }

        public void OnEnd(SaveSnapshotEndMsg msg)
        {
            if (_net.Role != Role.Client || !_receiving) return;
            _receiving = false;

            try
            {
                if (!msg.Ok) { NotifyHostLoaded(false); return; }
                if (_receivedChunks != _expectedChunks)
                {
                    Plugin.Logger.LogError("[SaveTransfer] Received " + _receivedChunks + "/" +
                                           _expectedChunks + " chunks - receive aborted");
                    NotifyHostLoaded(false);
                    return;
                }

                byte[] bytes = _assembled;
                if (bytes == null || bytes.Length != _totalBytes)
                {
                    Plugin.Logger.LogError("[SaveTransfer] Assembled save size mismatch (" +
                                           (bytes?.Length ?? 0) + " != " + _totalBytes + ")");
                    NotifyHostLoaded(false);
                    return;
                }

                // A broken archive throws and lands in the catch below, like any unreadable save.
                if (_rawBytes > 0) bytes = SaveCompression.Unpack(bytes, _rawBytes);
                VerifyAndApplyHostSave(bytes);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("[SaveTransfer] Failed to apply host save: " + e);
                CoopBehaviour.Notice("Join failed: could not read or save the host world. Your previous files were preserved.");
                NotifyHostLoaded(false);
            }
            finally
            {
                _assembled = null;
                _receivedMask = null;
            }
        }

        /// <summary>Client -> host: report the load outcome so the host can lift its join-pause
        /// without waiting for the safety timeout.</summary>
        private void NotifyHostLoaded(bool ok)
        {
            if (!ok) Failed = true;
            try { _net.Broadcast(new ClientWorldLoadedMsg { Ok = ok }, DeliveryMethod.ReliableOrdered); }
            catch (Exception e) { Plugin.Logger.LogWarning("[SaveTransfer] ClientWorldLoaded not sent: " + e.Message); }
        }

        private void RejectWorld(string problem)
        {
            Plugin.Logger.LogWarning("[SaveTransfer] Join refused: " + problem);
            CoopBehaviour.Notice("Join failed: " + problem + ". The local save slot was preserved.");
            NotifyHostLoaded(false);
        }

        private void TriggerFastReconnectFallback()
        {
            FastReconnectExpected = false;
            Plugin.Logger.LogInfo("[SaveTransfer] Fast reconnect requires full world sync; switching to full world join");
            NotifyHostLoaded(false);
            OnFastReconnectFallbackRequired?.Invoke();
        }

        private void HandleFastResumeBegin(SaveSnapshotBeginMsg msg)
        {
            if (!FastReconnectExpected || _receiving || CheckingWorldCompatibility || _loadPending ||
                !GameState.playing || GameState.currentlyLoading)
            {
                FastReconnectExpected = false;
                Plugin.Logger.LogWarning("[SaveTransfer] Rejected fast resume outside an in-world fast-reconnect attempt");
                NotifyHostLoaded(false);
                return;
            }
            FastReconnectExpected = false;
            if (CanCompleteFastResume != null && !CanCompleteFastResume())
            {
                Plugin.Logger.LogInfo("[SaveTransfer] Fast reconnect window expired during handshake; falling back to full world join");
                TriggerFastReconnectFallback();
                return;
            }

            int localVersion = HostGameVersion();
            if (localVersion < 0 || msg.GameVersion < 0 || localVersion != msg.GameVersion)
            {
                CoopBehaviour.Notice("Join failed: game save versions differ or could not be verified (host " +
                    msg.GameVersion + ", local " + localVersion + ").");
                CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
                Reset();
                NotifyHostLoaded(false);
                return;
            }

            JoinWorldManifest manifest;
            try { manifest = JoinWorldManifest.Decode(msg.WorldCompatibility); }
            catch (Exception e)
            {
                CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
                RejectWorld("the host's world compatibility list could not be read: " + e.Message);
                return;
            }

            string problem = ValidateLiveWorldCompatibility(manifest, out GameObject[] entries, out bool localDivergence);
            if (problem != null)
            {
                if (localDivergence)
                {
                    Plugin.Logger.LogInfo("[SaveTransfer] Local world diverged on unverified boat (" + problem + "); falling back to full world join");
                    TriggerFastReconnectFallback();
                }
                else
                {
                    CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
                    RejectWorld(problem);
                }
                return;
            }

            Failed = false;
            DiscardLoadedWorld = false;
            ItemSync.Instance?.SetHostPrefabCatalog(manifest, entries);
            OnFastResumeCompleted?.Invoke();
            ItemSync.Instance?.PrepareInPlaceRejoin();
            NotifyHostLoaded(true);
        }

        private static string ValidateLiveWorldCompatibility(JoinWorldManifest manifest, out GameObject[] entries, out bool localDivergence)
        {
            localDivergence = false;
            if (!SharedPrefabRegistry.TryGetDirectory(out entries))
                return "the local item registry is not ready. Return to the title screen or restart the game";

            string problem = ShatteredSeasCompat.LiveWorldBoatProblem(manifest, out localDivergence);
            if (problem != null) return problem;

            bool requireExactCatalog = CoopBehaviour.Instance?.Mods?.VerifiedIdenticalMods == true;
            problem = SharedPrefabRegistry.LiveWorldItemProblem(manifest, entries, requireExactCatalog);
            if (problem != null) return problem;

            problem = TerraIncognitaCompat.ValidateGuestWorld(manifest.TerraWorld);
            if (problem != null) return problem.TrimEnd('.');

            bool scrambled = GameState.modData?.ContainsKey(ScrambledSeasCompat.SaveKey) == true;
            bool shuffled = GameState.modData?.ContainsKey(ShipShuffleCompat.SaveKey) == true;
            string settingsProblem = scrambled && !ScrambledSeasCompat.Ready
                ? "this world requires a compatible Scrambled Seas: NANDbrew Edition"
                : CoopBehaviour.Instance?.Mods?.WorldSettingsProblem(scrambled, shuffled)?.TrimEnd('.');
            return settingsProblem;
        }

        private static string ExtractWorldToken(SaveContainer host)
        {
            if (host == null || host.modData == null) return "";
            if (!host.modData.TryGetValue(LiveHostSessionModKey, out string rawGuid)) return "";
            return Guid.TryParse(rawGuid, out Guid worldGuid) && worldGuid != Guid.Empty
                ? FastReconnectPolicy.BuildWorldToken(worldGuid, host.gameVersion)
                : "";
        }

        internal static byte[] StampLiveSessionToken(byte[] saveBytes, Guid liveSessionGuid)
        {
            if (saveBytes == null || saveBytes.Length == 0 || liveSessionGuid == Guid.Empty) return saveBytes;
            try
            {
                var formatter = new BinaryFormatter();
                SaveContainer container;
                using (var input = new MemoryStream(saveBytes))
                    container = formatter.Deserialize(input) as SaveContainer;
                if (container == null) return saveBytes;

                string expected = liveSessionGuid.ToString("N");
                if (container.modData != null &&
                    container.modData.TryGetValue(LiveHostSessionModKey, out string existing) &&
                    string.Equals(existing, expected, StringComparison.Ordinal))
                    return saveBytes;

                if (container.modData == null) container.modData = new Dictionary<string, string>();
                container.modData[LiveHostSessionModKey] = expected;
                using (var output = new MemoryStream(saveBytes.Length + 128))
                {
                    formatter.Serialize(output, container);
                    return output.ToArray();
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[SaveTransfer] Failed to stamp live host session token: " + e.Message);
                return saveBytes;
            }
        }

        private void VerifyAndApplyHostSave(byte[] bytes)
        {
            if (_loadPending) throw new InvalidOperationException("A host world is already loading");
            SaveContainer host;
            using (var ms = new MemoryStream(bytes))
            {
                host = (SaveContainer)new BinaryFormatter().Deserialize(ms);
            }
            if (host == null || host.gameVersion != _hostGameVersion)
                throw new InvalidDataException("World version differs from the verified snapshot header");

            var runner = CoopBehaviour.Instance;
            if (runner == null) throw new InvalidOperationException("Co-op is not ready to load the world");
            CheckingWorldCompatibility = true;
            runner.StartCoroutine(VerifyWorldRegistry(host, _worldManifest, _loadEpoch));
        }

        private IEnumerator VerifyWorldRegistry(SaveContainer host, JoinWorldManifest manifest, int epoch)
        {
            float deadline = Time.realtimeSinceStartup + RegistryWaitSeconds;
            try
            {
                while (epoch == _loadEpoch && _net.Role == Role.Client && _net.State == LinkState.Connected)
                {
                    if (TryApplyVerifiedWorld(host, manifest, Time.realtimeSinceStartup >= deadline)) yield break;
                    yield return null;
                }
            }
            finally
            {
                if (epoch == _loadEpoch) CheckingWorldCompatibility = false;
            }
        }

        // A scene or package whose registry has yet to initialize can become ready on a later frame.
        // Keep the host paused and the guest slot untouched until it does, or fail this join cleanly.
        private bool TryApplyVerifiedWorld(SaveContainer host, JoinWorldManifest manifest, bool deadlineReached)
        {
            try
            {
                if (!SharedPrefabRegistry.TryGetDirectory(out var entries))
                {
                    if (!deadlineReached) return false;
                    RejectWorld("the local item registry did not become ready. Return to the title screen or restart the game");
                    return true;
                }

                string problem = ShatteredSeasCompat.WorldBoatProblem(manifest, host, out bool waitingForBoat);
                if (waitingForBoat && !deadlineReached) return false;
                if (problem != null)
                {
                    RejectWorld(problem);
                    return true;
                }

                bool requireExactCatalog = CoopBehaviour.Instance?.Mods?.VerifiedIdenticalMods == true;
                problem = SharedPrefabRegistry.WorldItemProblem(manifest, entries, host, out bool waitingForItem, requireExactCatalog);
                if (waitingForItem && !deadlineReached) return false;
                if (problem != null)
                {
                    RejectWorld(problem);
                    return true;
                }

                problem = TerraIncognitaCompat.ValidateGuestWorld(manifest.TerraWorld);
                if (problem != null)
                {
                    RejectWorld(problem.TrimEnd('.'));
                    return true;
                }

                ApplyHostSave(host, entries, manifest);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("[SaveTransfer] Failed to apply verified host save: " + e);
                CoopBehaviour.Notice("Join failed: could not verify or save the host world.");
                NotifyHostLoaded(false);
            }
            return true;
        }

        /// <summary>Overlays the guest profile and loads the already verified host world.</summary>
        private void ApplyHostSave(SaveContainer host, GameObject[] entries, JoinWorldManifest manifest)
        {
            bool scrambled = host.modData?.ContainsKey(ScrambledSeasCompat.SaveKey) == true;
            bool shuffled = host.modData?.ContainsKey(ShipShuffleCompat.SaveKey) == true;
            string worldProblem = scrambled && !ScrambledSeasCompat.Ready
                ? "this world requires a compatible Scrambled Seas: NANDbrew Edition."
                : CoopBehaviour.Instance.Mods.WorldSettingsProblem(scrambled, shuffled);
            if (worldProblem != null)
            {
                RejectWorld(worldProblem.TrimEnd('.'));
                return;
            }

            ItemSync.Instance?.SetSaveBaseline(host.savedPrefabs);
            _pendingLoadedWorldToken = ExtractWorldToken(host);
            host.modData?.Remove(LiveHostSessionModKey);
            CoopProfile.MergeInto(host);
            string itemProblem = SharedPrefabRegistry.PersonalItemProblem(entries, host);
            if (itemProblem != null)
            {
                RejectWorld(itemProblem);
                return;
            }

            // Vanilla leaves the previous world's static modData in place when the save has none.
            if (ScrambledSeasCompat.Ready && host.modData == null)
                host.modData = new Dictionary<string, string>();

            // Ship Shuffle 1.0.4 restores the saved berths in LoadModData. With no roster it
            // seeds a roster for the local scene without choosing any new berths. Only change
            // the guest's copy so the host can still shuffle additions when loading its save.
            host.modData?.Remove("ShipShuffle.BoatRoster");

            var runner = CoopBehaviour.Instance;
            if (runner == null || !SavePatches.StagedLoadReady)
            {
                RejectWorld("the staged world loader is unavailable. Check the game log");
                return;
            }

            int slot = CoopSettingsLogic.ClampSaveSlot(CoopSlot);
            bool needsDirectLoad = CoopSettingsLogic.IsDedicatedCoopSlot(slot) ||
                (SaveSlots.slotsActive != null && slot >= SaveSlots.slotsActive.Length);
            if (needsDirectLoad && StartMenuLoadGame == null)
            {
                RejectWorld("the dedicated co-op save loader is unavailable. Check the game log");
                return;
            }
            string rawPath = SaveSlots.GetSlotSavePath(slot);
            string path = CoopSettingsLogic.IsDedicatedCoopSlot(slot)
                ? LocalInstanceSlot.FormatSlotFileName(rawPath, LocalInstanceSlot.CurrentSlot)
                : rawPath;
            string stagedPath = path + "." + Guid.NewGuid().ToString("N") + ".join";
            AtomicSaveFile.Write(stagedPath, fs => new BinaryFormatter().Serialize(fs, host));
            ItemSync.Instance?.SetHostPrefabCatalog(manifest, entries);
            _stagedLoadPath = stagedPath;
            _readingStagedWorld = false;
            _loadPending = true;
            int token = ++_routineGen;
            try { runner.StartCoroutine(LoadRoutine(slot, path, stagedPath, manifest.TerraWorld, token)); }
            catch
            {
                if (token == _routineGen)
                {
                    _loadPending = false;
                    _stagedLoadPath = null;
                }
                RemoveStagedWorld(stagedPath);
                throw;
            }
        }

        /// <summary>Drives the game's own load path so player controller, blackout and flags are set up
        /// exactly like a normal "lontinue". Requires being at the title screen (<c>StartMenu</c>):
        /// the menu silently ignores clicks while its fade animations play (<c>animsPlaying</c>), so the
        /// click is retried until the game's load coroutine actually starts (<c>GameState.currentlyLoading</c>).</summary>
        private IEnumerator LoadRoutine(int slot, string path, string stagedPath, byte[] terraWorld, int token)
        {
            int epoch = _loadEpoch;
            string layoutProblem = null;
            int previousSlot = SaveSlots.currentSlot;
            bool hadSlotFlag = SaveSlots.slotsActive != null && slot >= 0 && slot < SaveSlots.slotsActive.Length;
            bool previousSlotActive = hadSlotFlag && SaveSlots.slotsActive[slot];
            _savedSlot = previousSlot;
            _savedSlotHadFlag = hadSlotFlag;
            _savedSlotWasActive = previousSlotActive;
            _savedSlotTarget = slot;
            SaveSlots.currentSlot = slot;
            if (hadSlotFlag) SaveSlots.slotsActive[slot] = true;

            try
            {
                for (float t = 0f; !GameState.currentlyLoading; t += Time.unscaledDeltaTime)
                {
                    if (epoch != _loadEpoch) yield break;
                    if (t >= 10f)
                    {
                        Plugin.Logger.LogError("[SaveTransfer] Failed to start host world load within 10 s " +
                                               "(StartMenu busy or unavailable)");
                        CoopBehaviour.Notice("Join failed: could not start loading the host's world. " +
                                             "Join again; if it repeats, restart the game.");
                        NotifyHostLoaded(false);
                        yield break;
                    }

                    var menu = UnityEngine.Object.FindObjectOfType<StartMenu>();
                    if (menu != null && AnimsPlaying(StartMenuAnimsPlaying, menu) == 0)
                    {
                        // Mark the guest copy before triggering load: the load can reach mod hooks before yielding.
                        _hostLoadSlot = slot;
                        SaveSlots.currentSlot = slot;
                        menu.selectedContinue = true;
                        bool inVanillaSlots = SaveSlots.slotsActive != null && slot >= 0 && slot < SaveSlots.slotsActive.Length;
                        try
                        {
                            TerraIncognitaCompat.BeginGuestLoad(terraWorld);
                            if (inVanillaSlots)
                            {
                                if (!hadSlotFlag)
                                {
                                    hadSlotFlag = true;
                                    previousSlotActive = SaveSlots.slotsActive[slot];
                                    _savedSlotHadFlag = true;
                                    _savedSlotWasActive = previousSlotActive;
                                }
                                SaveSlots.slotsActive[slot] = true;
                                menu.ButtonClick(slot, 0);
                            }
                            else
                            {
                                if (StartMenuLoadGame == null)
                                    throw new MissingMethodException("StartMenu", "LoadGame(int)");
                                // Dedicated co-op slot (e.g. slot 6 -> slot6.save) sits outside SaveSlots.slotsActive[0..5],
                                // so invoke StartMenu.LoadGame(0) directly instead of ButtonClick(slot, 0).
                                StartMenuLoadGame.Invoke(menu, new object[] { 0 });
                            }
                        }
                        catch (Exception e)
                        {
                            Exception root = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
                            Plugin.Logger.LogError("[SaveTransfer] " + (inVanillaSlots ? "ButtonClick" : "LoadGame") + ": " + root);
                            CoopBehaviour.Notice("Join failed: could not start loading the host's world (" + root.Message + ").");
                            DiscardLoadedWorld = GameState.currentlyLoading || GameState.playing;
                            NotifyHostLoaded(false);
                            yield break;
                        }
                        // LoadGameAnimation sets currentlyLoading synchronously; if it didn't, retry next frame.
                        if (GameState.currentlyLoading) break;
                        TerraIncognitaCompat.EndGuestLoad();
                        _hostLoadSlot = -1;
                    }

                    yield return null;
                }
                Plugin.Logger.LogInfo("[SaveTransfer] Started host world load through menu (slot " + slot + ")");

                // A disconnect cannot cancel the game's load. Keep the host-copy marker until it settles.
                for (float t = 0f; !GameState.playing && t < 60f; t += Time.unscaledDeltaTime)
                    yield return null;
                if (epoch != _loadEpoch) layoutProblem = "the join ended before the host's world was ready";
                else if (GameState.playing && _readingStagedWorld)
                {
                    try { layoutProblem = TerraIncognitaCompat.ValidateLoadedWorld(); }
                    catch (Exception e)
                    {
                        Plugin.Logger.LogWarning("[SaveTransfer] Terra Incognita layout check failed: " + e);
                        layoutProblem = "the Terra Incognita island layout could not be verified. Restart before retrying";
                    }
                    if (layoutProblem == null)
                    {
                        try
                        {
                            AtomicSaveFile.Commit(stagedPath, path, PreserveSlotBackup(path));
                            Plugin.Logger.LogInfo("[SaveTransfer] Verified host world written to slot " + slot + ": " + path);
                        }
                        catch (Exception e)
                        {
                            Plugin.Logger.LogError("[SaveTransfer] Could not commit the verified host world: " + e);
                            layoutProblem = "the verified world could not be written to the co-op slot";
                        }
                    }
                }
                else layoutProblem = "the staged host world did not finish loading";
                DiscardLoadedWorld = layoutProblem != null;
            }
            finally
            {
                RemoveStagedWorld(stagedPath);
                if (token == _routineGen)
                {
                    TerraIncognitaCompat.EndGuestLoad();
                    _hostLoadSlot = -1;
                    _loadPending = false;
                    _stagedLoadPath = null;
                    _savedSlotTarget = -1;
                    _savedSlotHadFlag = false;
                    if (DiscardLoadedWorld || (!GameState.currentlyLoading && !GameState.playing))
                    {
                        SaveSlots.currentSlot = previousSlot;
                        if (hadSlotFlag && SaveSlots.slotsActive != null && slot >= 0 && slot < SaveSlots.slotsActive.Length)
                            SaveSlots.slotsActive[slot] = previousSlotActive;
                    }
                }
            }

            // Checked here and not in the loop: only the session that asked for this load may hear
            // its outcome, and a teardown can land in the very frame the world comes up.
            bool current = epoch == _loadEpoch;
            bool ready = current && GameState.playing && layoutProblem == null;
            if (current)
            {
                if (layoutProblem != null)
                {
                    RejectWorld(layoutProblem);
                }
                else NotifyHostLoaded(ready);
            }
            if (GameState.playing && !DiscardLoadedWorld)
            {
                LastLoadedWorldToken = _pendingLoadedWorldToken ?? "";
                _pendingLoadedWorldToken = "";
                OnSaveLoaded?.Invoke(ready);
            }
            else
            {
                _pendingLoadedWorldToken = "";
            }
        }

        private static bool PreserveSlotBackup(string path)
        {
            if (!File.Exists(path)) return false;
            return !AtomicSaveFile.LooksLikeValidSaveFile(path);
        }

        private static void RemoveStagedWorld(string path)
        {
            try { File.Delete(path); }
            catch (Exception e) { Plugin.Logger.LogWarning("[SaveTransfer] Could not remove the staged world: " + e.Message); }
        }

        private static int AnimsPlaying(FieldInfo f, StartMenu menu)
        {
            try { return f != null ? (int)f.GetValue(menu) : 0; }
            catch { return 0; }
        }

        public void Reset()
        {
            _loadEpoch++;
            Failed = false;
            FastReconnectExpected = false;
            _pendingLoadedWorldToken = "";
            CheckingWorldCompatibility = false;
            _worldManifest = null;
            _assembled = null;
            _receivedMask = null;
            _outboundStreams.Clear();
            _outboundChunkMsg.Data = Array.Empty<byte>();
            _receiving = false;
            _receivedChunks = 0;
            _expectedChunks = 0;
            _totalBytes = 0;
            _rawBytes = 0;
            if (!GameState.currentlyLoading)
            {
                _routineGen++;
                if (_savedSlotTarget >= 0)
                {
                    if (!GameState.playing)
                    {
                        SaveSlots.currentSlot = _savedSlot;
                        if (_savedSlotHadFlag && SaveSlots.slotsActive != null && _savedSlotTarget < SaveSlots.slotsActive.Length)
                            SaveSlots.slotsActive[_savedSlotTarget] = _savedSlotWasActive;
                    }
                    _savedSlotTarget = -1;
                    _savedSlotHadFlag = false;
                }
                TerraIncognitaCompat.EndGuestLoad();
                _hostLoadSlot = -1;
                _loadPending = false;
                _stagedLoadPath = null;
                _readingStagedWorld = false;
            }
        }
    }
}
