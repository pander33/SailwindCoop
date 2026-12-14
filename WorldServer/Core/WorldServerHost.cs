using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public enum PeerJoinStage : byte
    {
        Connected = 0,
        Handshaked = 1,
        StreamingTemplate = 2,
        LoadingBootstrap = 3,
        WaitingCatchUpAck = 4,
        Playing = 5,
        WaitingSpawnChoice = 6,
        CheckingMods = 7,
    }

    public sealed class WorldClientSession
    {
        public uint SessionId;
        public uint NetId;
        public Guid PlayerId;
        public string IdentityPubKeyHex = "";
        public string PlayerName = "";
        public string Endpoint = "";
        public PeerJoinStage Stage = PeerJoinStage.Connected;
        public byte[] Challenge = Array.Empty<byte>();
        public bool ChallengeIssued;
        public long ConnectedAtMs;

        public bool TemplateTransferActive;
        public int TemplateNextChunkIndex;
        public long TemplateStartedMs;

        public uint SubscriptionId;
        public long LoadingStartedMs;
        public uint NextBarrierSeq = 1;
        public uint CatchUpBarrierMaxSeq;
        public uint LastWalletDeltaSeq;
        internal ushort RequestedRosterBoat;
        internal long NextVesselRosterRequestMs;
        public uint LastOnsenRequestId;
        public readonly Queue<KeyValuePair<byte, INetMessage>> CatchUpQueue = new Queue<KeyValuePair<byte, INetMessage>>();

        public int PingMs = 20;
        public float JitterMs = 2f;
        public float LossRate;
        public long JoinedPlayingAtMs;
        public long SpawnChoiceStartedMs;
        public bool SupportsInteractiveSpawn;
        public ushort AboardBoatIndex;
        public Vector3 PendingTeleportTargetPos;
        public ushort PendingTeleportTargetBoatIndex;
        public long PendingTeleportGuardUntilMs;
        public bool DegradedHost;
        public ModFeatures ModFeatures = ~ModFeatures.None;
        public ModCapabilityEntry[] Capabilities = Array.Empty<ModCapabilityEntry>();
        public ModRegistrationRecord[] ModApis = Array.Empty<ModRegistrationRecord>();
        public NegotiatedModApiEntry[] EffectiveModApis = Array.Empty<NegotiatedModApiEntry>();
        public bool InitialModBaselinesSent;
        public long SkipRepOverwriteUntilWallMs;
        public long LastCharStateLogicMs = -60000L;
        public long LastRepSyncLogicMs = -60000L;
        public byte SleepPresenceFlags;
        public long LastSleepPresenceMs;
        public long BubbleCheckpointsApplied;
        public long CharStatesApplied;

        public readonly PeerEndpointInfo Routing = new PeerEndpointInfo();
#if !THUNDERSTORE
        internal HelloExtMsg PendingAuthHello;
        internal Guid PendingAuthPlayerId;
        internal string PendingAuthPubKeyHex = "";
        internal string PendingAuthPlayerName = "";
        internal long ModCheckEnteredMs;
        internal long ModCheckLastProgressMs;
        internal long ModSyncBytesSent;
        internal int ModSyncFileRequests;
        internal ServerModCatalogSnapshot OfferedModCatalog;
#endif

        internal Guid EffectivePlayerId
        {
            get
            {
                if (PlayerId != Guid.Empty) return PlayerId;
#if !THUNDERSTORE
                return PendingAuthPlayerId;
#else
                return Guid.Empty;
#endif
            }
        }

        internal string EffectivePubKeyHex
        {
            get
            {
                if (!string.IsNullOrEmpty(IdentityPubKeyHex)) return IdentityPubKeyHex;
#if !THUNDERSTORE
                return PendingAuthPubKeyHex ?? "";
#else
                return "";
#endif
            }
        }

        internal string EffectivePlayerName
        {
            get
            {
                if (!string.IsNullOrEmpty(PlayerName)) return PlayerName;
#if !THUNDERSTORE
                return PendingAuthPlayerName ?? "";
#else
                return "";
#endif
            }
        }
    }

    /// <summary>
    /// Shared authoritative server kernel run both by Dedicated SailwindCoop.Server (.NET 10)
    /// and EmbeddedWorldServer inside PeerHost (net46). Holds 0 Unity scene/GPU dependencies.
    /// </summary>
    public sealed partial class WorldServerHost : IDisposable
    {
        public const ushort BubbleRelayExcludeSenderSubType = 0x5201;

        private readonly string _worldDir;
        private readonly IWorldServerTransport _transport;
        private readonly Dictionary<uint, WorldClientSession> _sessionsById = new Dictionary<uint, WorldClientSession>();
        private readonly Dictionary<uint, WorldClientSession> _sessionsByNetId = new Dictionary<uint, WorldClientSession>();
        private readonly Dictionary<uint, PeerEndpointInfo> _routingByNetId = new Dictionary<uint, PeerEndpointInfo>();
        private readonly Dictionary<Guid, uint> _onlineSessionByPlayerId = new Dictionary<Guid, uint>();
        private readonly List<HardDependencyEdge> _manualHardEdges = new List<HardDependencyEdge>();
        private readonly Dictionary<uint, PeerPrewarmState> _prewarmStateByNetId = new Dictionary<uint, PeerPrewarmState>();
        private readonly Dictionary<uint, BubbleWaveState> _bubbleWaveStateByBubbleId = new Dictionary<uint, BubbleWaveState>();
        private readonly Dictionary<uint, PendingCrewInvite> _pendingCrewInvites = new Dictionary<uint, PendingCrewInvite>();
        private readonly List<RecentShopTakenEntry> _recentShopTaken = new List<RecentShopTakenEntry>();
        private readonly Dictionary<int, double> _forageRespawnHours = new Dictionary<int, double>();
        private readonly Dictionary<ushort, bool> _houseDoorStates = new Dictionary<ushort, bool>();
        private readonly HashSet<uint> _liveMissionCargoItemIds = new HashSet<uint>();
        private readonly HashSet<string> _unlockedOnsenPaths = new HashSet<string>(StringComparer.Ordinal);
        private const string OnsenSidecarKey = "world_onsen";
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private struct RecentShopTakenEntry
        {
            public long ExpiresAtLogicMs;
            public int PrefabIndex;
            public Vector3 Pos;
        }

        private sealed class PendingCrewInvite
        {
            public uint InviteId;
            public Guid FromPlayerId;
            public string FromPlayerName = "";
            public Guid TargetPlayerId;
            public Guid CrewId;
            public long ExpiresAtMs;
        }

        private sealed class PeerPrewarmState
        {
            public readonly HashSet<ushort> SentBoats = new HashSet<ushort>();
            public bool WasLeader;
            public uint WaveSourceBubbleId;
            public uint WaveTargetLeaderNetId;
            public bool WaveHasCycle;
            public int WavePhaseCount;
        }

        private const float MaxTelemetryWindMps = 250f;
        private const long LiveWindTtlMs = 15000L;

        private sealed class BubbleWaveState
        {
            public float[] Phases = Array.Empty<float>();
            public WaveCycleDto Cycle = new WaveCycleDto { CurrentTime = -1f };
            public bool HasCycle;
            public bool HasWind;
            public Vector3 LiveWind;
            public uint WindLeaderNetId;
            public long LastWindLogicMs;
        }

        private uint _nextNetId = 2; // NetId 1 is reserved for WorldServer itself
        private uint _nextSubscriptionId = 1;
        private uint _nextInviteId = 1;
        private long _logicOffsetMs;
        private long _lastPluginTickMs;
        private long _lastClusterTickMs = -1000;
        private long _lastIdleStarterSweepMs;
        private long _lastCheckpointMs;
        private const float StarterHarbourRadiusMeters = 250f;
        private const float ClaimStarterPortRadiusMeters = 450f;
        private const long IdleStarterSweepIntervalMs = 60000L;
        private long _lastClockBroadcastMs = -2000L;
        private long _sleepWarpCooldownUntilLogicMs;

        public void GetEmbeddedClientFlushCounters(Guid playerId, out long bubbleCheckpointsApplied, out long charStatesApplied)
        {
            bubbleCheckpointsApplied = 0L;
            charStatesApplied = 0L;
            if (playerId == Guid.Empty)
                return;
            foreach (WorldClientSession sess in _sessionsById.Values)
            {
                if (sess != null && sess.PlayerId == playerId && sess.Stage == PeerJoinStage.Playing)
                {
                    bubbleCheckpointsApplied = sess.BubbleCheckpointsApplied;
                    charStatesApplied = sess.CharStatesApplied;
                    return;
                }
            }
        }
        private struct AuthorizedRefitLease
        {
            public long ExpiryLogicMs;
            public Guid VesselId;
            public Guid OwnerCrewId;
        }

        private readonly Dictionary<ulong, AuthorizedRefitLease> _authorizedRefitLeases = new Dictionary<ulong, AuthorizedRefitLease>();
        private readonly Dictionary<ushort, long> _lastFarStateTickByBoat = new Dictionary<ushort, long>();
        private static ulong RefitLeaseKey(uint bubbleId, ushort boatIndex) => ((ulong)bubbleId << 16) | boatIndex;

        private void InvalidateRefitLeasesForBoat(ushort boatIndex)
        {
            if (_authorizedRefitLeases.Count == 0) return;
            long nowMs = CurrentLogicMs();
            var toRemove = new List<ulong>();
            foreach (var kv in _authorizedRefitLeases)
            {
                ushort keyBoat = (ushort)(kv.Key & 0xFFFFUL);
                if ((boatIndex != 0 && keyBoat == boatIndex) || kv.Value.ExpiryLogicMs < nowMs)
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++)
                _authorizedRefitLeases.Remove(toRemove[i]);
        }

        private void PruneOrphanedRefitLeases()
        {
            if (_authorizedRefitLeases.Count == 0) return;
            long nowMs = CurrentLogicMs();
            var toRemove = new List<ulong>();
            foreach (var kv in _authorizedRefitLeases)
            {
                if (kv.Value.ExpiryLogicMs < nowMs ||
                    !Database.Vessels.TryGetValue(kv.Value.VesselId, out VesselRecord vr) ||
                    vr == null ||
                    vr.OwnerCrewId != kv.Value.OwnerCrewId)
                {
                    toRemove.Add(kv.Key);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
                _authorizedRefitLeases.Remove(toRemove[i]);
        }
        private bool _serverSleepWarpActive;
        private bool _warpAllTimeskip;
        private bool _warpTavern;
        private double _warpTavernStartGameHours = -1.0;
        private readonly HashSet<uint> _warpTavernMorningReachedPeers = new HashSet<uint>();
        private double _warpSleptGameHours;
        private float _clockWarpMultiplier = 1f;
        private byte _clockSleepingCount;
        private byte _clockEligibleCount;
        private byte _clockAfkCount;
        private bool _draining;
        private bool _shutdownSaved;
        private bool _paused;
        private uint _pauseRevision;
        private bool _disposed;

        private struct ScheduledPeerDisconnect
        {
            public uint SessionId;
            public long ExecuteAtMs;
            public RejectReason Reason;
            public string Detail;
        }
        private readonly List<ScheduledPeerDisconnect> _scheduledDisconnects = new List<ScheduledPeerDisconnect>();

        private PauseStateMsg BuildPauseStateMsg() => new PauseStateMsg
        {
            Revision = _pauseRevision,
            Reasons = _paused ? WorldPauseReason.Manual : WorldPauseReason.None,
            HostTimeScale = _paused ? 0f : 1f,
        };

        public long ClockMs => _clock.ElapsedMilliseconds;
        private long CurrentLogicMs() => Math.Max(1L, ClockMs + _logicOffsetMs);
        public long TemplateChunksSentCount { get; private set; }
        public long RejectedByDirectionGateCount { get; private set; }

        public ServerConfig Config { get; private set; }
        public WorldDatabase Database { get; private set; }
        public WalJournal Wal { get; private set; }
        public ReceiptCache Receipts { get; private set; }
        public CheckpointWriter Checkpoints { get; private set; }
        public IdentityStore Identity { get; private set; }
        public BubbleClusterer Clusterer { get; private set; }
        public HandoverCoordinator Handovers { get; private set; }
        public EconomyEngine Economy { get; private set; }
        public ServerDiceEngine Dice { get; private set; }
        public ServerModCompatCoordinator ModCompat { get; private set; }
        public RelayRouter Router { get; private set; }
        public ServerPluginHost PluginHost { get; private set; }
        public ModStateStore ModApi { get; private set; }
        public ModApiRouter ModRouter { get; private set; }
#if !THUNDERSTORE
        internal ServerModSharing ModSharing { get; private set; }
#endif
        private readonly Dictionary<uint, double[]> _pendingJoinWakeElapsedByNetId = new Dictionary<uint, double[]>();

        public int ConnectedPeerCount => _sessionsById.Count;
        public int PlayingCount
        {
            get
            {
                int count = 0;
                foreach (var s in _sessionsById.Values)
                    if (s.Stage == PeerJoinStage.Playing) count++;
                return count;
            }
        }
        public int ActiveBubbleCount => Clusterer.CurrentBubbles.Count;
        public bool IsPaused => _paused;
        public bool IsDraining => _draining;
        public long ReplayedWalRecords { get; private set; }
        public string WorldBootstrapOrigin { get; private set; } = "loaded";
        /// <summary>Optional sink invoked for live player/admin activity messages.</summary>
        public Action<string> LogSink;

        private void EmitLog(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            try { LogSink?.Invoke(message); } catch { }
        }

        private static string SanitizeForLog(string value, int maxLen = 48)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(Math.Min(value.Length, maxLen));
            for (int i = 0; i < value.Length && sb.Length < maxLen; i++)
            {
                char c = value[i];
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            return sb.ToString().Trim();
        }

        private void SaveConfigSafe()
        {
            try
            {
                string savePath = Config.ResolveSavePath(_worldDir);
                bool hasExisting = File.Exists(savePath) || File.Exists(savePath + ".bak");
                if (string.IsNullOrWhiteSpace(Config.ConfigFilePath) && !hasExisting)
                    return;

                if (hasExisting)
                {
                    string rawJson = AtomicSaveFile.Read(savePath, s =>
                    {
                        using (var r = new StreamReader(s, Encoding.UTF8))
                        {
                            return r.ReadToEnd();
                        }
                    }, out _);
                    Dictionary<string, object> map = SimpleJson.ParseObject(rawJson);
                    if (!string.IsNullOrEmpty(Config.WorldId))
                        map["WorldId"] = Config.WorldId;
                    if ((Config.AdminIds != null && Config.AdminIds.Count > 0) || map.ContainsKey("AdminIds"))
                        map["AdminIds"] = new List<string>(Config.AdminIds ?? new List<string>());
                    if ((Config.WhitelistIds != null && Config.WhitelistIds.Count > 0) || map.ContainsKey("WhitelistIds"))
                        map["WhitelistIds"] = new List<string>(Config.WhitelistIds ?? new List<string>());
                    if ((Config.BlacklistIds != null && Config.BlacklistIds.Count > 0) || map.ContainsKey("BlacklistIds"))
                        map["BlacklistIds"] = new List<string>(Config.BlacklistIds ?? new List<string>());

                    byte[] patchedBytes = Encoding.UTF8.GetBytes(SimpleJson.SerializeObject(map));
                    AtomicSaveFile.Write(savePath, s => s.Write(patchedBytes, 0, patchedBytes.Length), preserveBackup: false);
                }
                else
                {
                    Config.Save(savePath);
                }
            }
            catch (Exception ex)
            {
                EmitLog("Failed to save server.config.json: " + SanitizeForLog(ex.Message, 120));
            }
        }

        private static string UnwrapQuotes(string token)
        {
            string s = token != null ? token.Trim() : "";
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                s = s.Substring(1, s.Length - 2).Trim();
            return s;
        }

        private bool TryResolveTargetIdentifier(string token, out string resolvedId, out string error)
        {
            resolvedId = "";
            error = "";
            string trimmed = UnwrapQuotes(token);
            if (trimmed.Length == 0)
            {
                error = "Missing identifier.";
                return false;
            }

            bool parsedAsMissingNetId = false;
            uint missingNetId = 0;
            if (uint.TryParse(trimmed, out uint nid) && trimmed.Length <= 10)
            {
                if (_sessionsByNetId.TryGetValue(nid, out WorldClientSession sess) && sess.PlayerId != Guid.Empty)
                {
                    resolvedId = sess.PlayerId.ToString("N");
                    return true;
                }
                parsedAsMissingNetId = true;
                missingNetId = nid;
            }

            if (IdentityStore.TryNormalizePersistentIdentifier(trimmed, out string normalized))
            {
                resolvedId = normalized;
                return true;
            }

            var nameMatches = new List<Guid>();
            var seenOnlinePids = new HashSet<Guid>();
            foreach (var sess in _sessionsById.Values)
            {
                Guid effPid = sess.EffectivePlayerId;
                string effName = sess.EffectivePlayerName;
                if (effPid != Guid.Empty &&
                    !string.IsNullOrEmpty(effName) &&
                    string.Equals(effName, trimmed, StringComparison.OrdinalIgnoreCase) &&
                    seenOnlinePids.Add(effPid))
                {
                    nameMatches.Add(effPid);
                }
            }
            if (nameMatches.Count == 1)
            {
                resolvedId = nameMatches[0].ToString("N");
                return true;
            }
            if (nameMatches.Count > 1)
            {
                error = "Multiple online players match \"" + SanitizeForLog(trimmed) + "\"; specify NetId or PlayerId.";
                return false;
            }

            var knownMatches = new List<PlayerRecord>();
            foreach (var pr in Database.Players.Values)
            {
                if (pr != null && pr.PlayerId != Guid.Empty && string.Equals(pr.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                    knownMatches.Add(pr);
            }
            if (knownMatches.Count == 1)
            {
                resolvedId = knownMatches[0].PlayerId.ToString("N");
                return true;
            }
            if (knownMatches.Count > 1)
            {
                error = "Multiple known players match \"" + SanitizeForLog(trimmed) + "\"; specify PlayerId GUID.";
                return false;
            }

            error = parsedAsMissingNetId
                ? ("No online player with NetId " + missingNetId + ".")
                : ("Unknown identifier \"" + SanitizeForLog(trimmed) + "\". Use an online NetId, PlayerId GUID, or 64-char public key.");
            return false;
        }

        internal static bool HasExistingCheckpointArtifacts(string worldDir)
        {
            if (File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                File.Exists(Path.Combine(worldDir, "current.manifest.bak")) ||
                File.Exists(Path.Combine(worldDir, "previous.manifest")) ||
                File.Exists(Path.Combine(worldDir, "previous.manifest.bak")))
                return true;
            string gensDir = Path.Combine(worldDir, "generations");
            try
            {
                if (Directory.Exists(gensDir) &&
                    (Directory.GetDirectories(gensDir).Length > 0 || Directory.GetFiles(gensDir).Length > 0))
                    return true;
            }
            catch { }

            string opsDir = Path.Combine(worldDir, "operations");
            try
            {
                if (Directory.Exists(opsDir) && Directory.GetFiles(opsDir, "*.journal").Length > 0)
                    return true;
            }
            catch { }

            return false;
        }

        public WorldServerHost(string worldDir, IWorldServerTransport transport, ServerConfig overrideConfig = null)
            : this(worldDir, transport, overrideConfig, prelockedCheckpoints: null, offlineMaintenanceMode: false)
        {
        }

        internal WorldServerHost(string worldDir, IWorldServerTransport transport, ServerConfig overrideConfig,
            CheckpointWriter prelockedCheckpoints, bool offlineMaintenanceMode = false, bool deferModSharingScan = false)
        {
            Checkpoints = prelockedCheckpoints;
            try
            {
                _worldDir = worldDir ?? throw new ArgumentException("World directory must not be empty.", nameof(worldDir));
                _transport = transport ?? throw new ArgumentNullException(nameof(transport));

                Config = overrideConfig ?? ServerConfig.LoadOrCreate(_worldDir);
                if (ServerConfig.IsPlaceholderOrEmptyWorldId(Config.WorldId))
                {
                    Config.WorldId = Guid.NewGuid().ToString("N");
                    if (!offlineMaintenanceMode && !string.IsNullOrWhiteSpace(Config.ConfigFilePath))
                        SaveConfigSafe();
                }

                if (Checkpoints == null)
                {
                    Checkpoints = new CheckpointWriter(_worldDir);
                    Checkpoints.AcquireWorldLock();
                }

                Receipts = new ReceiptCache(Config.ReceiptRetentionCount, Config.ReceiptRetentionHours);
                Wal = new WalJournal(_worldDir, Config.WalSegmentRotateBytes);
                Identity = new IdentityStore(Config);
                Clusterer = new BubbleClusterer();
                Handovers = new HandoverCoordinator();
                Router = new RelayRouter(_transport);

                List<OperationReceiptRecord> checkpointReceipts;
                ulong checkpointOpId = 0UL;
                if (Checkpoints.TryLoadLatestValid(out WorldDatabase loadedDb, out checkpointReceipts, out GenerationManifest loadedManifest))
                {
                    Checkpoints.EnsureTemplate();
                    Database = loadedDb;
                    if (loadedManifest.SchemaVersion < 6) BackupBeforeUpgrade(_worldDir);
                    Database.RestoreSpawnSidecar();
                    Database.RestoreHousesSidecar();
                    WorldBootstrapOrigin = "checkpoint-gen-" + loadedManifest.Generation;
                    // ClockMs resets to 0 on every process start; clear per-process runtime vessel state
                    // so fresh checkpoints aren't rejected against an earlier process's LastCheckpointTick.
                    foreach (var vessel in Database.Vessels.Values)
                    {
                        vessel.LastCheckpointTick = 0L;
                        vessel.AssignedBubbleId = 0u;
                        vessel.SimState = VesselSimState.Parked;
                    }
                    checkpointOpId = loadedManifest.LastOperationId;
                    for (int i = 0; i < checkpointReceipts.Count; i++)
                        Receipts.Add(checkpointReceipts[i]);
                    if (!string.IsNullOrEmpty(Database.WorldId) && Database.WorldId != Config.WorldId)
                    {
                        Config.WorldId = Database.WorldId;
                        if (!offlineMaintenanceMode)
                            SaveConfigSafe();
                    }
                }
                else
                {
                    if (HasExistingCheckpointArtifacts(_worldDir))
                    {
                        throw new InvalidDataException("Existing world checkpoints in '" + _worldDir + "' are corrupted or unreadable; refusing to overwrite with a blank world.");
                    }

                    string droppedSave;
                    string explicitSave = !string.IsNullOrWhiteSpace(Config.ImportSavePath) ? Config.ImportSavePath : Config.ImportSave;
                    if (!string.IsNullOrWhiteSpace(explicitSave))
                    {
                        string candidate = explicitSave.Trim();
                        if (!Path.IsPathRooted(candidate))
                        {
                            string baseDir = !string.IsNullOrWhiteSpace(Config.ConfigFilePath)
                                ? (Path.GetDirectoryName(Config.ConfigFilePath) ?? _worldDir)
                                : (!string.IsNullOrWhiteSpace(Config.SecondarySaveSearchDir) ? Config.SecondarySaveSearchDir : _worldDir);
                            candidate = Path.Combine(baseDir, candidate);
                        }
                        string resolvedExplicit = Path.GetFullPath(candidate);
                        if (!File.Exists(resolvedExplicit))
                            throw new InvalidDataException("Explicit import save file not found: '" + resolvedExplicit + "'.");
                        if (!VanillaSaveImporter.LooksLikeNrbfSaveFile(resolvedExplicit))
                            throw new InvalidDataException("Explicit import save file is not a valid Sailwind save: '" + resolvedExplicit + "'.");
                        droppedSave = resolvedExplicit;
                    }
                    else
                    {
                        droppedSave = VanillaSaveImporter.FindDroppedSaveFile(_worldDir, null, Config.SecondarySaveSearchDir);
                    }
                    if (droppedSave != null)
                    {
                        byte[] rawSaveBytes = File.ReadAllBytes(droppedSave);
                        if (!VanillaSaveImporter.TryImportToDatabase(rawSaveBytes, Config.WorldId, out WorldDatabase importedDb, out _, out string importErr))
                            throw new InvalidDataException("Failed to import save '" + droppedSave + "': " + importErr);

                        importedDb.PersistSpawnSidecar();
                        Checkpoints.EnsureTemplate(rawSaveBytes, overwrite: true);
                        Database = importedDb;
                        WorldBootstrapOrigin = "imported:" + Path.GetFileName(droppedSave);
                    }
                    else
                    {
                        Checkpoints.EnsureTemplate();
                        Database = Config.UseRealStarterWorld
                            ? WorldDatabase.CreateStarterWorld(Config.WorldId, Config.StartRegion)
                            : WorldDatabase.CreateDefault(Config.WorldId);
                        WorldBootstrapOrigin = "new-world";
                    }
                    if (Config.WorldId != Database.WorldId)
                    {
                        Config.WorldId = Database.WorldId;
                        SaveConfigSafe();
                    }
                }

                Economy = new EconomyEngine(Database, Wal, Receipts, Config.IsSingleCrewMode)
                { OwnershipPolicy = Config.ItemOwnershipPolicy };
                Dice = new ServerDiceEngine(Economy, deferRollAdvance: true);
                PluginHost = new ServerPluginHost(EmitLog);
                Economy.PluginHooks = PluginHost;
                ModApi = new ModStateStore(Database, Economy, Wal, Receipts, Config, PluginHost);
                ModApi.ServerPluginDeltaEmitted += BroadcastServerPluginDelta;
                ModRouter = new ModApiRouter(_transport, PluginHost);
                foreach (VesselRecord kv in Database.Vessels.Values)
                {
                    if (kv != null && kv.ParkedAtUtcMs > 0L && !ModApi.HasParkedVessel(kv.VesselId))
                        kv.ParkedAtUtcMs = 0L;
                }

                List<WalRecord> replayRecords;
                List<WalRecord> allValid = Wal.OpenAndScan(checkpointOpId, out replayRecords);
                for (int i = 0; i < allValid.Count; i++)
                {
                    WalRecord rec = allValid[i];
                    Receipts.Add(new OperationReceiptRecord
                    {
                        OperationId = rec.OperationId,
                        PlayerId = rec.PlayerId,
                        ClientRequestGuid = rec.ClientRequestGuid,
                        OpKind = rec.OpKind,
                        Status = (byte)OperationReceiptStatus.Applied,
                        DomainRevision = Database.DomainRevision,
                        UtcMs = rec.UtcMs,
                        ResultPayload = rec.Receipt,
                    });
                }
                for (int i = 0; i < replayRecords.Count; i++)
                {
                    WalRecord rec = replayRecords[i];
                    if (rec.OpKind == (ushort)WalOpKind.ModStateTransaction)
                    {
                        ModApi.ApplyWalReplay(rec);
                    }
                    else
                    {
                        Economy.ApplyWalReplay(rec);
                        if (rec.OpKind == (ushort)WalOpKind.CrewMutation)
                            ModApi.PruneOrphanedState(Database);
                    }
                    ReplayedWalRecords++;
                }

                foreach (var item in Database.Items.Values)
                    if (item.MissionIndex >= 0) _liveMissionCargoItemIds.Add(item.ItemId);
                LoadUnlockedOnsenSidecar();
                if (loadedManifest != null && loadedManifest.SchemaVersion < 6)
                {
                    // Both manifest pointers must use v6 before accepting any new administrative mutations.
                    WriteAndPruneCheckpoint(adminBaseline: true);
                }
                if (!offlineMaintenanceMode)
                {
                    long nowWallMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (Config.IsSingleCrewMode)
                    {
                        foreach (Guid pid in new List<Guid>(Database.Players.Keys))
                            Economy.ReconcilePlayerForSingleCrewMode(pid, nowWallMs);
                    }
                    else
                    {
                        Economy.ReconcileWorldForSoloTeamsMode(nowWallMs);
                    }

                    int recoveredVessels = Economy.RecoverVesselsFromMissingCrews(nowWallMs);
                    if (recoveredVessels > 0) EmitLog("[Crew] Restored ownership of " + recoveredVessels + " vessel(s) from deleted crews.");
                    ModApi.PruneOrphanedState(Database);
                    if (Checkpoints.CurrentGeneration <= 0)
                        WriteAndPruneCheckpoint();
                }

                ModCompat = new ServerModCompatCoordinator(Database, Config);
#if !THUNDERSTORE
                ModSharing = new ServerModSharing(Config, _worldDir, EmitLog);
                if (!offlineMaintenanceMode && !deferModSharingScan)
                    ModSharing.GetSnapshot(0L);
#endif

                if (_transport is LiteNetLibWorldTransport liteNet)
                {
                    liteNet.PeerConnected += OnPeerConnected;
                    liteNet.PeerDisconnected += OnPeerDisconnected;
                    liteNet.PacketReceived += OnPacketReceived;
                    liteNet.PeerLatencyUpdated += OnPeerLatencyUpdated;
                }
            }
            catch
            {
                try { Wal?.Dispose(); } catch { }
                try { Checkpoints?.Dispose(); } catch { }
                throw;
            }
        }

        public void RegisterServerPlugin(ISailwindServerPlugin plugin, IDisposable loaderHandle = null)
        {
            if (plugin == null) throw new ArgumentNullException(nameof(plugin));
            var context = new ScopedServerPluginContext(this, plugin);
            PluginHost.RegisterPlugin(plugin, context, loaderHandle);
            EmitLog("Loaded server plugin: " + SanitizeForLog(plugin.DisplayName) + " (" + SanitizeForLog(plugin.PluginGuid) + " v" + SanitizeForLog(plugin.Version) + ")");
        }

        public void SetManualHardEdge(HardDependencyEdge edge)
        {
            _manualHardEdges.Add(edge);
        }

        public void ClearManualHardEdges()
        {
            _manualHardEdges.Clear();
        }

        public void OnPeerConnected(uint sessionId, string endpoint)
        {
            if (_draining)
            {
                _transport.DisconnectPeer(sessionId, RejectReason.SessionLocked, "Server is shutting down.");
                return;
            }

            int unauthedCount = 0;
            foreach (var existing in _sessionsById.Values)
            {
                if (existing.Stage == PeerJoinStage.Connected) unauthedCount++;
            }
            if (unauthedCount >= Math.Max(8, Config.MaxClients))
            {
                _transport.DisconnectPeer(sessionId, RejectReason.ServerFull, "Too many pending handshakes.");
                return;
            }

            byte[] challenge = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(challenge);

            var session = new WorldClientSession
            {
                SessionId = sessionId,
                Endpoint = endpoint ?? "",
                Challenge = challenge,
                ConnectedAtMs = CurrentLogicMs(),
            };
            session.Routing.PeerSessionId = sessionId;
            _sessionsById[sessionId] = session;
        }

        public void OnPeerDisconnected(uint sessionId, string reason)
        {
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;

            uint oldNetId = session.NetId;
            string oldName = session.PlayerName;
            bool wasPlaying = session.NetId != 0u && session.Stage == PeerJoinStage.Playing;
            bool hadMembership = session.NetId != 0u &&
                                 (session.Stage == PeerJoinStage.Playing || session.Stage == PeerJoinStage.WaitingCatchUpAck);
            long logicNowMs = CurrentLogicMs();

            _sessionsById.Remove(sessionId);
#if !THUNDERSTORE
            ModSharing?.DropSession(sessionId);
            session.OfferedModCatalog = null;
            session.PendingAuthHello = null;
            session.PendingAuthPlayerId = Guid.Empty;
            session.PendingAuthPubKeyHex = "";
            session.PendingAuthPlayerName = "";
#endif
            if (session.NetId != 0u)
            {
                _sessionsByNetId.Remove(session.NetId);
                _routingByNetId.Remove(session.NetId);
                _prewarmStateByNetId.Remove(session.NetId);
            }

            if (session.PlayerId != Guid.Empty &&
                _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint activeSess) &&
                activeSess == sessionId)
            {
                _onlineSessionByPlayerId.Remove(session.PlayerId);

                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.IsOnline = false;
                    pr.IsSleeping = false;
                    pr.CurrentNetId = 0;
                    pr.CurrentBubbleId = 0;
                    pr.LastSeenUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }

                // Release held items back to LastConfirmedSupport (prevent duplication or lost cargo on Alt+F4).
                Database.ReleaseDisconnectedPlayerHands(session.PlayerId);
                List<uint> affectedTables = Dice.HandlePlayerDisconnected(session.PlayerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out List<Guid> refundedPlayers);
                for (int i = 0; i < refundedPlayers.Count; i++)
                {
                    if (_onlineSessionByPlayerId.TryGetValue(refundedPlayers[i], out uint rSessId) &&
                        _sessionsById.TryGetValue(rSessId, out WorldClientSession rSess) &&
                        rSess.Stage == PeerJoinStage.Playing)
                        SendPersonalWalletSnapshot(rSess);
                }
                for (int i = 0; i < affectedTables.Count; i++)
                {
                    if (Dice.TryGetTableInfo(affectedTables[i], out uint dBubbleId, out _))
                        BroadcastDiceTableState(dBubbleId, affectedTables[i], syncSeatedWallets: false);
                }

                if (session.NetId != 0u)
                {
                    ModCompat?.OnPeerDisconnected(session.NetId, _transport, BuildActiveModCompatPeers());
                }
            }

            if (oldNetId != 0u)
            {
                _pendingJoinWakeElapsedByNetId.Remove(oldNetId);
                ModRouter?.OnPeerDisconnected(sessionId, oldNetId);
            }
            if (session.PlayerId != Guid.Empty)
                ModCompat?.OnSessionPeerDisconnected(session.PlayerId);
            if (wasPlaying && session.PlayerId != Guid.Empty)
                BroadcastPeerDirectoryDelta(oldNetId, session.PlayerId, session.PlayerName, Array.Empty<ModRegistrationRecord>(), deleted: true);
            if (wasPlaying && PluginHost != null && PluginHost.PluginCount > 0)
            {
                PluginHost.NotifyPeerLeft(BuildPeerSnapshot(session), string.IsNullOrWhiteSpace(reason) ? "disconnect" : reason);
            }

            session.SleepPresenceFlags = 0;
            UpdateServerSleepState(out _, out _, out _, out _, out bool sleepChangedOnLeave);
            if (sleepChangedOnLeave && !_draining)
                BroadcastWorldClockState(logicNowMs);

            if (hadMembership && !_draining)
                StepClustering(logicNowMs, forceRun: true);
            if (oldNetId != 0u)
            {
                var failovers = Handovers.HandleLeaderDisconnected(
                    oldNetId, logicNowMs, Database, boatIdx => FindReplacementBubble(boatIdx, oldNetId));
                DispatchHandoverSnapshots(failovers);
            }
            if (session.PlayerId != Guid.Empty && !_draining)
                BroadcastCrewRosterToAllPlaying();

            if (oldNetId != 0u)
            {
                EmitLog("Player \"" + SanitizeForLog(oldName) + "\" left the world (NetId=" + oldNetId +
                    ", reason=" + SanitizeForLog(string.IsNullOrWhiteSpace(reason) ? "disconnect" : reason, 48) +
                    ", Online=" + PlayingCount + "/" + Config.MaxClients + ")");
            }
        }

        public void OnPeerLatencyUpdated(uint sessionId, int pingMs)
        {
            if (_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                session.PingMs = Math.Max(0, pingMs);
        }

        public void OnPacketReceived(uint sessionId, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        {
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;

            if (type == MsgType.Hello)
            {
                RejectedByDirectionGateCount++;
                _transport.DisconnectPeer(sessionId, RejectReason.ProtocolMismatch, "Dedicated server requires HelloExt.");
                OnPeerDisconnected(sessionId, "legacy-hello");
                return;
            }

            if (session.Stage == PeerJoinStage.CheckingMods)
            {
#if !THUNDERSTORE
                if (type != MsgType.ModSyncResult &&
                    type != MsgType.ModFileRequest &&
                    type != MsgType.TimeSync &&
                    type != MsgType.Disconnect)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
#else
                if (type != MsgType.Disconnect)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
#endif
            }

            bool handshaked = session.Stage != PeerJoinStage.Connected;
            if (!MessageDirection.AcceptOnWorldServer(type, handshaked, session.Routing.IsBubbleLeader))
            {
                RejectedByDirectionGateCount++;
                return;
            }

            // Voice fast-path without decoding full envelope on control path
            if (type == MsgType.VoiceData)
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble voiceBubble))
                {
                    Router.RelayVoice(session.Routing, voiceBubble, _routingByNetId, payload);
                }
                return;
            }

            if (handshaked)
            {
                ModFeatures reqFeature = RequiredModFeatureForPacket(type);
                if (reqFeature != ModFeatures.None && (session.ModFeatures & reqFeature) == 0)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
            }

            if (type == MsgType.RadioAudio)
            {
                if (handshaked &&
                    session.Stage == PeerJoinStage.Playing &&
                    session.Routing.IsBubbleLeader &&
                    payload.Array != null &&
                    payload.Count >= 9 &&
                    payload.Count <= RadioAudioMsg.MaxPayloadBytes + 9 &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble radioBubble))
                {
                    for (int i = 0; i < radioBubble.MemberNetIds.Count; i++)
                    {
                        uint targetNetId = radioBubble.MemberNetIds[i];
                        if (targetNetId == session.NetId) continue;
                        if (!_sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession member) ||
                            member.Stage != PeerJoinStage.Playing ||
                            member.Routing.BubbleId != radioBubble.BubbleId ||
                            (member.ModFeatures & ModFeatures.SailwindRadio) == 0)
                            continue;
                        _transport.SendRawDirect(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, MsgType.RadioAudio, payload);
                    }
                }
                return;
            }

            // Dual-role bubble messages: BubbleLeader broadcasts state, non-leader forwards stamped request to BubbleLeader
            if (handshaked && (type == MsgType.ControlEvent || type == MsgType.PumpStroke || type == MsgType.ItemRequest))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble dualBubble))
                {
                    if (type == MsgType.ItemRequest && !session.Routing.IsBubbleLeader &&
                        Config.ItemOwnershipPolicy != ItemOwnershipPolicy.Open)
                    {
                        var itemReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(type, itemReader) is ItemRequestMsg action) ||
                            !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord sender)) return;
                        if (Database.Items.TryGetValue((uint)action.InstanceId, out ItemRecord item) &&
                            (action.Action == ItemAction.Consume ||
                             action.Action == ItemAction.Unseal ||
                             (action.Action == ItemAction.Inventory && action.InventorySlot >= 0) ||
                             (action.Action == ItemAction.Cargo && action.CargoPort >= 0) ||
                             (action.Action == ItemAction.Pickup &&
                              Config.ItemOwnershipPolicy == ItemOwnershipPolicy.StrictPersonal)) && !Economy.CanUse(sender, item))
                            return;
                    }
                    if (session.Routing.IsBubbleLeader)
                        Router.RelayBubbleBroadcast(session.Routing, dualBubble, _routingByNetId, type, payload, method);
                    else
                        Router.ForwardToBubbleLeader(session.Routing, dualBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            // BubbleLeader physical requests stamped via RelayStampedEnvelope
            if (handshaked && MessageDirection.IsBubbleLeaderRequest(type))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble reqBubble))
                {
                    if (type == MsgType.ResyncRequest && (session.ModFeatures & ModFeatures.EconomicEvents) != 0)
                    {
                        var resyncReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (Protocol.ReadBody(type, resyncReader) is ResyncRequestMsg resync && resync.Domain == ResyncDomain.World)
                            ModCompat?.SendBaselineSidecars(_transport, session.SessionId, ModFeatures.EconomicEvents);
                    }
                    if (type == MsgType.RefitRequest)
                    {
                        var refitReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.RefitRequest, refitReader) is RefitRequestMsg refitReq) ||
                            refitReq.BoatIndex == 0 ||
                            !reqBubble.SimulatedBoatIndices.Contains(refitReq.BoatIndex) ||
                            !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord refitPr) ||
                            !Database.TryGetVesselByBoatIndex(refitReq.BoatIndex, out VesselRecord refitVr))
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        if (!Config.IsSingleCrewMode &&
                            refitVr.OwnerCrewId != Guid.Empty &&
                            (refitVr.OwnerCrewId != refitPr.CrewId || !refitVr.AllowsControls(session.PlayerId)))
                        {
                            EmitLog("Rejected RefitRequest on vessel #" + refitReq.BoatIndex + " by non-owner player \"" +
                                SanitizeForLog(session.PlayerName) + "\".");
                            return;
                        }
                        if (!refitReq.Baseline)
                        {
                            _authorizedRefitLeases[RefitLeaseKey(reqBubble.BubbleId, refitReq.BoatIndex)] = new AuthorizedRefitLease
                            {
                                ExpiryLogicMs = CurrentLogicMs() + 15000L,
                                VesselId = refitVr.VesselId,
                                OwnerCrewId = refitVr.OwnerCrewId,
                            };
                        }
                    }
                    else if (type == MsgType.PostalBoardRequest)
                    {
                        var pbReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.PostalBoardRequest, pbReader) is PostalBoardRequestMsg pbReq))
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        ModCompat?.RecordPostalBoardRequester(session.Routing.BubbleId, pbReq.Request, session.SessionId, session.NetId);
                    }
                    else if (type == MsgType.PetRequest)
                    {
                        var petReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.PetRequest, petReader) is PetRequestMsg petReq) ||
                            petReq.Data == null || petReq.Data.Length == 0 || petReq.Data.Length > PetMessage.MaxBytes)
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        if (petReq.Data.Length >= 41 && (petReq.Data[0] == 15 || petReq.Data[0] == 18))
                        {
                            var purchaseBytes = new byte[16];
                            Buffer.BlockCopy(petReq.Data, 25, purchaseBytes, 0, 16);
                            ModCompat?.RecordPetPurchaseRequester(session.Routing.BubbleId, new Guid(purchaseBytes), session.SessionId, session.NetId);
                        }
                    }
                    if (type == MsgType.MissionDeliver || type == MsgType.TradeSale || type == MsgType.TradePurchase)
                    {
                        var accessReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        var request = Protocol.ReadBody(type, accessReader);
                        if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord sender)) return;
                        if (request is MissionDeliverMsg delivery && !delivery.PostalDropOff && !delivery.StagedCargo)
                        {
                            if (!Database.Items.TryGetValue((uint)delivery.InstanceId, out var cargo) ||
                                !Economy.CanDeliverCargo(sender, cargo, delivery.PrefabIndex, delivery.PortIndex)) return;
                        }
                        else if (request is MissionDeliverMsg other && Database.Items.TryGetValue((uint)other.InstanceId, out var special) &&
                            !Economy.CanUse(sender, special)) return;
                        if (request is TradePurchaseMsg batch)
                        {
                            foreach (var line in batch.Sales)
                                if (Database.Items.TryGetValue((uint)line.Instance, out ItemRecord entry) &&
                                    !Economy.CanSellCargo(sender, entry)) return;
                        }
                        if (request is TradeSaleMsg sale && Database.Items.TryGetValue((uint)sale.Instance, out ItemRecord sold) &&
                            !Economy.CanSellCargo(sender, sold)) return;
                    }
                    Router.ForwardToBubbleLeader(session.Routing, reqBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            if (handshaked && ServerModCompatCoordinator.IsHandledMsgType(type))
            {
                if (session.Stage == PeerJoinStage.Playing)
                {
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble compatBubble);
                    ModCompat?.HandleModMessage(type, payload, BuildModCompatSender(session, compatBubble), _transport, BuildActiveModCompatPeers());
                }
                return;
            }

            if (handshaked && type == MsgType.BubbleControlEnvelope)
            {
                var envReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                if (Protocol.ReadBody(MsgType.BubbleControlEnvelope, envReader) is BubbleControlEnvelopeMsg env &&
                    (env.SubType == (ushort)ModBubbleControlSubType.VesselLinkLease ||
                     env.SubType == (ushort)ModBubbleControlSubType.VesselLinkRelease))
                {
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble leaseBubble);
                        ModRouter?.HandleBubbleLeaseEnvelope(session, session.ModApis, leaseBubble, (ModBubbleControlSubType)env.SubType, env.Payload, CurrentLogicMs());
                    }
                    return;
                }
            }

            bool isPersonalBroadcast =
                type == MsgType.PlayerState ||
                type == MsgType.BeltState ||
                type == MsgType.PlayerSound ||
                type == MsgType.ChartCursor ||
                type == MsgType.CrewNote;

            // BubbleLeader -> BubbleMembers state frames (isolated per BubbleId)
            if (handshaked && MessageDirection.IsBubbleBroadcastState(type) &&
                !isPersonalBroadcast && type != MsgType.MissionReward)
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble stateBubble))
                {
                    if (type == MsgType.BubbleControlEnvelope && session.Routing.IsBubbleLeader)
                    {
                        if (payload.Array == null)
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        var envReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, envReader) is BubbleControlEnvelopeMsg env))
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        if (env.SubType == BubbleRelayExcludeSenderSubType)
                        {
                            if (env.Payload == null || env.Payload.Length < 6)
                            {
                                RejectedByDirectionGateCount++;
                                return;
                            }
                            var innerReader = new NetDataReader(env.Payload, 0, env.Payload.Length);
                            uint excludeNetId = innerReader.GetUInt();
                            MsgType innerType = (MsgType)innerReader.GetByte();
                            if (innerType != MsgType.ControlEvent &&
                                innerType != MsgType.PumpStroke &&
                                innerType != MsgType.ItemRequest)
                            {
                                RejectedByDirectionGateCount++;
                                return;
                            }
                            if (Protocol.ReadBody(innerType, innerReader) == null)
                            {
                                RejectedByDirectionGateCount++;
                                return;
                            }
                            Router.RelayBubbleBroadcast(
                                session.Routing,
                                stateBubble,
                                _routingByNetId,
                                innerType,
                                new ArraySegment<byte>(env.Payload, 5, env.Payload.Length - 5),
                                method,
                                excludeNetId);
                            return;
                        }
                        RejectedByDirectionGateCount++;
                        return;
                    }

                    if (session.Routing.IsBubbleLeader &&
                        stateBubble != null &&
                        stateBubble.LeaderNetId == session.NetId)
                    {
                        if (type == MsgType.EnvState || type == MsgType.WavePhases)
                        {
                            CacheLeaderWaveState(session.Routing.BubbleId, session.NetId, type, payload);
                        }
                        else if (type == MsgType.RefitState)
                        {
                            var refitReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (Protocol.ReadBody(MsgType.RefitState, refitReader) is RefitStateMsg refitMsg &&
                                !refitMsg.Baseline &&
                                refitMsg.Outcome == RefitOutcome.Applied)
                            {
                                if (!stateBubble.SimulatedBoatIndices.Contains(refitMsg.BoatIndex) ||
                                    !Database.TryGetVesselByBoatIndex(refitMsg.BoatIndex, out VesselRecord rsVr))
                                    return;
                                if (!Config.IsSingleCrewMode && rsVr.OwnerCrewId != Guid.Empty)
                                {
                                    bool ownerSameCrew = Database.Players.TryGetValue(session.PlayerId, out PlayerRecord leaderPr) &&
                                                         leaderPr != null &&
                                                         leaderPr.CrewId == rsVr.OwnerCrewId && rsVr.AllowsControls(session.PlayerId);
                                    ulong leaseKey = RefitLeaseKey(stateBubble.BubbleId, refitMsg.BoatIndex);
                                    bool hasLease = false;
                                    if (_authorizedRefitLeases.TryGetValue(leaseKey, out AuthorizedRefitLease lease))
                                    {
                                        hasLease = CurrentLogicMs() <= lease.ExpiryLogicMs &&
                                                   lease.VesselId == rsVr.VesselId &&
                                                   lease.OwnerCrewId == rsVr.OwnerCrewId;
                                        _authorizedRefitLeases.Remove(leaseKey);
                                    }
                                    if (!ownerSameCrew && !hasLease)
                                    {
                                        EmitLog("Rejected unauthorized RefitState on vessel #" + refitMsg.BoatIndex +
                                            " from BubbleLeader \"" + SanitizeForLog(session.PlayerName) + "\".");
                                        return;
                                    }
                                }
                                long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                if (!Economy.ApplyVesselRefit(session.PlayerId, refitMsg, wallNowMs))
                                    return;
                            }
                        }
                        else if (type == MsgType.ItemOperationResult)
                        {
                            var operationReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(type, operationReader) is ItemOperationResultMsg result)) return;
                            InheritOperationOwnership(stateBubble, session, result);
                        }
                        else if (type == MsgType.SpawnObject)
                        {
                            var spReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.SpawnObject, spReader) is SpawnObjectMsg spMsg) ||
                                !HandleBubbleLeaderSpawnObject(stateBubble, session, spMsg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                                return;
                        }
                        else if (type == MsgType.DespawnObject)
                        {
                            var dsoReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.DespawnObject, dsoReader) is DespawnObjectMsg dsoMsg) ||
                                !HandleBubbleLeaderDespawnObject(stateBubble, dsoMsg))
                                return;
                        }
                        else if (type == MsgType.ItemState)
                        {
                            var isReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.ItemState, isReader) is ItemStateMsg isMsg) ||
                                !HandleBubbleLeaderItemState(stateBubble, session, isMsg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                                return;
                        }
                        else if (type == MsgType.ItemExtra)
                        {
                            var ieReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.ItemExtra, ieReader) is ItemExtraStateMsg ieMsg) ||
                                !HandleBubbleLeaderItemExtra(stateBubble, ieMsg))
                                return;
                        }
                    }
                    Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            if (type == MsgType.FarBoatState)
            {
                var fbReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                if (Protocol.ReadBody(MsgType.FarBoatState, fbReader) is FarBoatStateMsg fb &&
                    session.Stage == PeerJoinStage.Playing &&
                    session.Routing.IsBubbleLeader &&
                    IsReasonablePos(fb.RealPos) &&
                    IsFinite(fb.Rot) &&
                    IsFinite(fb.RealVel) &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble fbBubble) &&
                    fbBubble.SimulatedBoatIndices.Contains(fb.BoatIndex))
                {
                    if (Database.TryGetVesselByBoatIndex(fb.BoatIndex, out VesselRecord vr))
                    {
                        if (vr.IsStored)
                            return;
                        if (CurrentLogicMs() < vr.SuppressPoseUpdatesUntilLogicMs)
                            return;
                        if (fb.Generation != 0u && vr.Generation != 0u && fb.Generation != vr.Generation)
                            return;
                        if (fb.Tick > 0L && _lastFarStateTickByBoat.TryGetValue(fb.BoatIndex, out long lastFbTick) && fb.Tick < lastFbTick)
                            return;
                        if (fb.Tick > 0L)
                            _lastFarStateTickByBoat[fb.BoatIndex] = fb.Tick;
                        vr.RealPos = fb.RealPos;
                        vr.Rot = fb.Rot;
                        vr.LinearVel = fb.RealVel;
                        UpdateStarterHarbourLeftFlag(vr);
                        foreach (var s in _sessionsById.Values)
                        {
                            if (s.Stage != PeerJoinStage.Playing ||
                                s.AboardBoatIndex != fb.BoatIndex ||
                                s.PendingTeleportGuardUntilMs > 0L)
                                continue;
                            Vector3 updatedPos = fb.RealPos;
                            if (s.PlayerId != Guid.Empty &&
                                Database.Players.TryGetValue(s.PlayerId, out PlayerRecord apr) &&
                                apr != null &&
                                apr.SupportKind == SupportAnchorKind.Vessel &&
                                apr.SupportBoatIndex == fb.BoatIndex &&
                                IsFinite(apr.SupportPos))
                            {
                                Vector3 candidatePos = fb.RealPos + (fb.Rot * apr.SupportPos);
                                if (IsReasonablePos(candidatePos))
                                    updatedPos = candidatePos;
                            }
                            if (IsReasonablePos(updatedPos))
                                s.Routing.RealPos = updatedPos;
                        }
                    }
                    var list = new List<ActiveBubble>(Clusterer.CurrentBubbles.Values);
                    Router.RelayFarBoatState(fb.BoatIndex, session.Routing, list, _routingByNetId, payload);
                }
                return;
            }

            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage msg = Protocol.ReadBody(type, reader);
            if (msg == null) return;

            HandleDecodedMessage(session, msg, payload, method);
        }

        private void HandleDecodedMessage(WorldClientSession session, INetMessage msg, ArraySegment<byte> rawPayload, DeliveryMethod method)
        {
            long logicNowMs = CurrentLogicMs();
            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            switch (msg)
            {
                case HelloExtMsg hello:
                    HandleHelloExt(session, hello, logicNowMs, wallNowMs);
                    break;

                case TemplateRequestMsg treq:
                    if (session.Stage != PeerJoinStage.Handshaked && session.Stage != PeerJoinStage.StreamingTemplate)
                        break;
                    if (!string.IsNullOrEmpty(treq.TemplateSha256) &&
                        string.Equals(treq.TemplateSha256, Checkpoints.TemplateSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (treq.ResumeChunkIndex < 0)
                        {
                            session.TemplateTransferActive = false;
                            GateSpawnOrBeginBootstrap(session, logicNowMs, wallNowMs);
                        }
                        else
                        {
                            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.TemplateChunkBytes));
                            int totalChunks = Math.Max(1, (Checkpoints.TemplateBytes.Length + chunkSize - 1) / chunkSize);
                            if (treq.ResumeChunkIndex >= totalChunks)
                            {
                                _transport.SendToPeer(session.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                                {
                                    Ok = false,
                                    TemplateSha256 = Checkpoints.TemplateSha256,
                                    Error = "Invalid template chunk index.",
                                });
                                break;
                            }
                            session.Stage = PeerJoinStage.StreamingTemplate;
                            session.TemplateTransferActive = true;
                            session.TemplateNextChunkIndex = treq.ResumeChunkIndex;
                            session.TemplateStartedMs = logicNowMs;
                        }
                    }
                    else
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                        {
                            Ok = false,
                            TemplateSha256 = Checkpoints.TemplateSha256,
                            Error = "Template hash mismatch.",
                        });
                    }
                    break;

                case SpawnSelectMsg spawnSel:
                    HandleSpawnSelect(session, spawnSel, logicNowMs, wallNowMs);
                    break;

                case CrewActionRequestMsg crewAction:
                    HandleCrewActionRequest(session, crewAction, logicNowMs, wallNowMs);
                    break;

                case CrewMissionRequestMsg crewMissionReq:
                    HandleCrewMissionRequest(session, crewMissionReq, wallNowMs);
                    break;

                case MissionRewardMsg missionReward:
                    HandleMissionReward(session, missionReward, wallNowMs);
                    break;

                case VesselPurchaseOrHouseRequestMsg purchaseReq:
                    HandleVesselPurchaseOrHouseRequest(session, purchaseReq, logicNowMs, wallNowMs);
                    break;

                case PlayerCharacterStateMsg charState:
                    ApplyPlayerCharacterState(session, charState, logicNowMs, wallNowMs, ignoreThrottle: false);
                    break;

                case ClientBootstrapReadyMsg ready:
                    HandleClientBootstrapReady(session, ready, logicNowMs);
                    break;

                case CatchUpAckMsg ack:
                    if (session.Stage == PeerJoinStage.WaitingCatchUpAck &&
                        ack.SubscriptionId == session.SubscriptionId &&
                        ack.LastSeq >= session.CatchUpBarrierMaxSeq)
                    {
                        session.Stage = PeerJoinStage.Playing;
                        session.Routing.IsPlaying = true;
                        session.JoinedPlayingAtMs = logicNowMs;
                        // Stored scene hulls are absent from the bootstrap but present in the Unity scene.
                        foreach (var stored in Database.Vessels.Values)
                            if (stored.IsStored && stored.BoatIndex < WorldDatabase.FirstClonedBoatIndex)
                                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                                    new VesselLifecycleStateMsg { Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                                        BoatIndex = stored.BoatIndex, VesselId = stored.VesselId, OwnerCrewId = stored.OwnerCrewId,
                                        ErrorReason = "stored", Succeeded = true });
                        StepClustering(logicNowMs, forceRun: true);
                        EmitLog("Player \"" + SanitizeForLog(session.PlayerName) + "\" joined the world (NetId=" + session.NetId +
                            ", Bubble=" + session.Routing.BubbleId +
                            ", Online=" + PlayingCount + "/" + Config.MaxClients + ")");
                        SendBubbleDiceBaselineToSession(session, session.Routing.BubbleId);
                        SendEconomyAuthorityToSession(session);
                        SendPersonalWalletSnapshot(session);
                        SendCrewRosterToSession(session);
                        SendCrewMissionsToSession(session);
                        ReplayBubbleWorldState(session, logicNowMs);
                        ReplayUnlockedOnsenToSession(session);
                        UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out _);
                        BroadcastWorldClockState(logicNowMs);
                        BroadcastCrewRosterToAllPlaying();
                        if (_paused)
                            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildPauseStateMsg());
                        BroadcastPeerDirectoryDelta(session.NetId, session.PlayerId, session.PlayerName, session.ModApis, deleted: false);
                        if (PluginHost != null && PluginHost.PluginCount > 0)
                            PluginHost.NotifyPeerJoined(BuildPeerSnapshot(session));
                    }
                    break;

                case GameplayNoticeMsg notice:
                    if (session.Stage == PeerJoinStage.Playing &&
                        session.Routing.IsBubbleLeader &&
                        session.Routing.BubbleId != 0u)
                    {
                        string detail = notice.Detail ?? "";
                        if (detail.Length > 256) detail = detail.Substring(0, 256);
                        notice.Detail = detail;
                        if (notice.ActorNetId != 0u &&
                            notice.ActorNetId != session.NetId &&
                            _sessionsByNetId.TryGetValue(notice.ActorNetId, out WorldClientSession noticeTarget) &&
                            noticeTarget.Stage == PeerJoinStage.Playing &&
                            noticeTarget.Routing.BubbleId == session.Routing.BubbleId)
                        {
                            _transport.SendToPeer(noticeTarget.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
                        }
                        else if (notice.ActorNetId == 0u &&
                                 notice.Kind == GameplayNoticeKind.BoatAlarm &&
                                 Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble alarmBubble))
                        {
                            for (int i = 0; i < alarmBubble.MemberNetIds.Count; i++)
                            {
                                uint memberNetId = alarmBubble.MemberNetIds[i];
                                if (memberNetId == 0u || memberNetId == session.NetId) continue;
                                if (_sessionsByNetId.TryGetValue(memberNetId, out WorldClientSession alarmTarget) &&
                                    alarmTarget.Stage == PeerJoinStage.Playing &&
                                    alarmTarget.Routing.BubbleId == alarmBubble.BubbleId)
                                {
                                    _transport.SendToPeer(alarmTarget.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
                                }
                            }
                        }
                    }
                    break;

                case BubbleCheckpointMsg cp:
                    HandleBubbleCheckpoint(session, cp);
                    break;

                case VesselHandoverSnapshotMsg hSnap:
                    if (!Database.TryGetVesselByBoatIndex(hSnap.BoatIndex, out var sourceVessel) || sourceVessel.IsStored ||
                        (hSnap.Generation != 0 && sourceVessel.Generation != 0 && hSnap.Generation != sourceVessel.Generation))
                        break;
                    if (Handovers.OnSnapshotReceived(session.NetId, hSnap, logicNowMs, out uint nextLeaderNetId, out VesselHandoverSnapshotMsg fwd))
                    {
                        // The same snapshot is forwarded to the next leader.
                        hSnap.Moorings = FilterStoredMoorings(hSnap.Moorings);
                        ApplyHandoverSnapshotToDb(hSnap);
                        if (_sessionsByNetId.TryGetValue(nextLeaderNetId, out WorldClientSession leaderSess))
                        {
                            if (ModApi != null)
                            {
                                SendModBaselines(leaderSess, ModApi.BuildVesselScopeBaselines(
                                    ModBaselineReason.VesselHandover,
                                    leaderSess.ModApis,
                                    new[] { hSnap.BoatIndex },
                                    0.0,
                                    0.0), PeerExt.InteractiveChannel);
                            }
                            SendHandoverSnapshot(leaderSess, fwd, logicNowMs);
                        }
                    }
                    break;

                case VesselHandoverCommitMsg hCommit:
                    if (Handovers.OnCommitReceived(session.NetId, hCommit, out PendingHandover committed) &&
                        Clusterer.CurrentBubbles.TryGetValue(committed.NewBubbleId, out ActiveBubble cBubble))
                    {
                        for (int i = 0; i < cBubble.MemberNetIds.Count; i++)
                        {
                            if (_sessionsByNetId.TryGetValue(cBubble.MemberNetIds[i], out WorldClientSession mSess))
                                _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, hCommit);
                        }
                    }
                    break;

                case MarketQueryMsg mq:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    MarketSnapshotMsg mSnap = Economy.QueryMarket(mq);
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, mSnap);
                    break;

                case PlayerStateMsg pState:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    if (!IsFinite(pState.Pos) || !IsFinite(pState.Rot) || !IsFinite(pState.Vel))
                        break;
                    // A late boat-local pose must neither reattach a player nor reach peers.
                    if (pState.Frame == CoordFrame.Boat &&
                        (!Database.TryGetVesselByBoatIndex(pState.BoatIndex, out var support) || support.IsStored))
                        break;
                    pState.NetId = session.NetId;
                    UpdatePlayerPoseFromState(session, pState);
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, pState);
                    break;

                case BeltStateMsg beltState:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    beltState.NetId = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, beltState);
                    break;

                case PlayerSoundMsg pSound:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    pSound.ActorNetId = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, pSound);
                    break;

                case ChartCursorMsg chartCursor:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    if (!IsFinite(chartCursor.X) || !IsFinite(chartCursor.Y) ||
                        !IsFinite(chartCursor.StartX) || !IsFinite(chartCursor.StartY))
                        break;
                    chartCursor.ActorNetId = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, chartCursor);
                    break;

                case CrewNoteMsg crewNote:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    crewNote.Actor = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, crewNote);
                    break;

                case ShopRequestMsg shopReq:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    HandleShopRequest(session, shopReq, wallNowMs);
                    break;

                case AvatarChangeMsg avatarChange:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    string bundle = avatarChange.BundleFile ?? "";
                    if (bundle.Length > BubbleWire.MaxAvatarChars) bundle = "npc:auto";
                    avatarChange.BundleFile = bundle;
                    avatarChange.NetId = session.NetId;
                    if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord avatarPr))
                        avatarPr.Avatar = bundle;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, avatarChange);
                    break;

                case HouseDoorMsg houseDoor:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        _houseDoorStates[houseDoor.Door] = houseDoor.Open;
                        BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, houseDoor);
                    }
                    break;

                case ShopTakenMsg shopTaken:
                    if (session.Stage == PeerJoinStage.Playing && IsFinite(shopTaken.Pos))
                    {
                        shopTaken.RemainingMs = ShopTakenMsg.RespawnMs;
                        RecordRecentShopTaken(shopTaken, logicNowMs);
                        BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, shopTaken);
                    }
                    break;

                case ForageTakenMsg forageTaken:
                    if (session.Stage == PeerJoinStage.Playing && IsFinite(forageTaken.Cooldown))
                    {
                        double nowHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
                        if ((forageTaken.Cooldown > 0f || forageTaken.Cooldown <= -10f) &&
                            (_forageRespawnHours.Count < 8192 || _forageRespawnHours.ContainsKey(forageTaken.Spawner)))
                            _forageRespawnHours[forageTaken.Spawner] = forageTaken.Cooldown <= -10f
                                ? double.PositiveInfinity
                                : nowHours + forageTaken.Cooldown;
                        BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, forageTaken);
                    }
                    break;

                case BoatPurchaseMsg boatPurchase:
                    if (session.Stage == PeerJoinStage.Playing &&
                        boatPurchase.Owned &&
                        boatPurchase.SceneIndex > 0 &&
                        boatPurchase.SceneIndex < WorldDatabase.FirstClonedBoatIndex &&
                        !WorldPortCatalog.IsHouseSceneIndex((ushort)boatPurchase.SceneIndex))
                    {
                        if (ClaimPurchasedBoatIfTracked(session.PlayerId, (ushort)boatPurchase.SceneIndex, wallNowMs) != null)
                        {
                            StepClustering(logicNowMs, forceRun: true);
                            foreach (var other in _sessionsById.Values)
                            {
                                if (other.SessionId != session.SessionId && other.Stage == PeerJoinStage.Playing)
                                    _transport.SendToPeer(other.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, boatPurchase);
                            }
                            BroadcastCrewRosterToAllPlaying();
                        }
                    }
                    break;

                case MoneyOfferMsg offer:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    offer.FromNetId = session.NetId;
                    if (offer.ToNetId != 0 && offer.ToNetId != session.NetId &&
                        _sessionsByNetId.TryGetValue(offer.ToNetId, out WorldClientSession offerTarget) &&
                        offerTarget.Stage == PeerJoinStage.Playing &&
                        offerTarget.Routing.BubbleId == session.Routing.BubbleId)
                    {
                        _transport.SendToPeer(offerTarget.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, offer);
                    }
                    break;

                case MoneyTransferMsg xfer:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    xfer.FromNetId = session.NetId;
                    xfer.Returned = false;
                    if (xfer.Amount > 0 && xfer.Currency < 4 && xfer.ToNetId != 0 && xfer.ToNetId != session.NetId &&
                        _sessionsByNetId.TryGetValue(xfer.ToNetId, out WorldClientSession rxSess) &&
                        rxSess.Stage == PeerJoinStage.Playing)
                    {
                        OperationReceiptMsg rec = Economy.TransferWallet(session.PlayerId, rxSess.PlayerId, Guid.NewGuid(), xfer.Currency, xfer.Amount, wallNowMs);
                        if (rec.Status == (byte)OperationReceiptStatus.Applied)
                        {
                            _transport.SendToPeer(rxSess.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, xfer);
                            BroadcastWalletStateToCrew(session.PlayerId);
                            BroadcastWalletStateToCrew(rxSess.PlayerId);
                            break;
                        }
                    }
                    xfer.Returned = true;
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, xfer);
                    break;

                case WalletDeltaMsg wDelta:
                {
                    if (session.Stage != PeerJoinStage.Playing || wDelta.Delta == null)
                        break;
                    bool deltaShared = (wDelta.Seq & 0x80000000u) != 0u;
                    uint rawSeq = wDelta.Seq & 0x7FFFFFFFu;
                    if (rawSeq == 0u || rawSeq <= session.LastWalletDeltaSeq)
                        break;
                    session.LastWalletDeltaSeq = rawSeq;
                    bool anyRejected = false;
                    int deltaCount = Math.Min(4, wDelta.Delta.Length);
                    for (int c = 0; c < deltaCount; c++)
                    {
                        if (wDelta.Delta[c] == 0) continue;
                        Guid reqGuid = BuildDeterministicWalletGuid(session.PlayerId, session.SubscriptionId, rawSeq, c);
                        OperationReceiptMsg rec = Economy.ApplyWalletDeltaExplicit(session.PlayerId, reqGuid, c, wDelta.Delta[c], deltaShared, wallNowMs);
                        if (rec.Status == (byte)OperationReceiptStatus.Rejected)
                            anyRejected = true;
                    }
                    bool activeShared = Economy.IsPlayerUsingSharedWallet(session.PlayerId);
                    bool modeMismatch = deltaShared != activeShared;
                    BroadcastWalletStateToCrew(session.PlayerId, excludeSessionId: (anyRejected || modeMismatch) ? 0u : session.SessionId);
                    if (activeShared && !deltaShared) SendCrewRosterToSession(session);
                    break;
                }

                case DiceRequestMsg diceReq:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    HandleDiceRequest(session, diceReq, wallNowMs);
                    break;

                case TimeSyncMsg tSync:
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new TimeSyncMsg
                    {
                        IsReply = true,
                        ClientSendTick = tSync.ClientSendTick,
                        ServerTick = CurrentLogicMs(),
                    });
                    break;

                case WorldAdminEnvelopeMsg adminReq:
                    HandleAdminEnvelope(session, adminReq);
                    break;

                case ModPacketReliableMsg modRel:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble relBubble);
                        ModRouter?.RouteReliablePacket(session, session.ModApis, relBubble, _sessionsByNetId, s => s.ModApis, modRel, logicNowMs);
                    }
                    break;

                case ModPacketUnreliableMsg modUnrel:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble unrelBubble);
                        ModRouter?.RouteUnreliablePacket(session, session.ModApis, unrelBubble, _sessionsByNetId, s => s.ModApis, modUnrel, logicNowMs);
                    }
                    break;

                case ModStateWriteMsg modWrite:
                    if (session.Stage == PeerJoinStage.Playing)
                        HandleModStateWrite(session, modWrite, logicNowMs, wallNowMs);
                    break;

                case ModStreamChunkMsg modStream:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble streamBubble);
                        ModRouter?.RouteStreamChunk(session, session.ModApis, streamBubble, _sessionsByNetId, s => s.ModApis, modStream, logicNowMs);
                    }
                    break;

                case SleepPresenceMsg sleepPres:
                    if (session.Stage == PeerJoinStage.Playing && sleepPres != null)
                    {
                        byte incomingFlags = sleepPres.Flags;
                        if (logicNowMs < _sleepWarpCooldownUntilLogicMs)
                            incomingFlags &= unchecked((byte)~(SleepPresenceMsg.InBed | SleepPresenceMsg.Wants));
                        session.SleepPresenceFlags = incomingFlags;
                        session.LastSleepPresenceMs = logicNowMs;
                        UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out bool sleepChanged);
                        if (sleepChanged)
                            BroadcastWorldClockState(logicNowMs);
                    }
                    break;

                case SleepRequestMsg sleepReq:
                    HandleOnsenSleepRequest(session, sleepReq);
                    break;

                case RecoverVesselRequestMsg recReq:
                    HandleRecoverVesselRequest(session, recReq, logicNowMs);
                    break;

#if !THUNDERSTORE
                case ModFileRequestMsg modFileReq:
                    if (session.Stage == PeerJoinStage.CheckingMods)
                        ModSharing?.OnFileRequest(session, modFileReq, _transport, logicNowMs, _draining);
                    break;

                case ModSyncResultMsg modSyncRes:
                    HandleModSyncResult(session, modSyncRes, logicNowMs, wallNowMs);
                    break;
#endif

                case DisconnectMsg _:
                    OnPeerDisconnected(session.SessionId, "client-disconnect");
                    break;
            }
        }

        private void BroadcastWithinBubble(WorldClientSession sender, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (sender.Stage != PeerJoinStage.Playing) return;
            if (!Clusterer.CurrentBubbles.TryGetValue(sender.Routing.BubbleId, out ActiveBubble bubble)) return;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint target = bubble.MemberNetIds[i];
                if (target == sender.NetId) continue;
                if (_sessionsByNetId.TryGetValue(target, out WorldClientSession mSess) && mSess.Stage == PeerJoinStage.Playing)
                    _transport.SendToPeer(mSess.SessionId, channel, method, msg);
            }
        }

        private void HandleShopRequest(WorldClientSession session, ShopRequestMsg shopReq, long wallNowMs)
        {
            OperationReceiptMsg shopReceipt;
            if (shopReq.Kind == ShopKind.Buy)
            {
                shopReceipt = Economy.BuyShopItem(
                    session.PlayerId,
                    Guid.NewGuid(),
                    1,
                    "chandlery",
                    shopReq.KeeperIndex,
                    wallNowMs,
                    out _);
            }
            else if (shopReq.Kind == ShopKind.Sell && shopReq.InstanceId > 0)
            {
                shopReceipt = Economy.SellTradeCargo(
                    session.PlayerId,
                    Guid.NewGuid(),
                    1,
                    0,
                    new[] { unchecked((uint)shopReq.InstanceId) },
                    0,
                    wallNowMs);
            }
            else
            {
                shopReceipt = new OperationReceiptMsg
                {
                    OperationId = 0UL,
                    ClientRequestGuid = Guid.NewGuid(),
                    Status = (byte)OperationReceiptStatus.Rejected,
                    DomainRevision = Database.DomainRevision,
                    ResultPayload = Encoding.UTF8.GetBytes("Unsupported shop operation."),
                };
            }
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, shopReceipt);
            if (shopReceipt.Status == (byte)OperationReceiptStatus.Applied)
            {
                EnqueueEconomyReceiptToLoadingPeers(session.SessionId, shopReceipt);
                BroadcastWalletStateToCrew(session.PlayerId, excludeSessionId: session.SessionId);
            }
        }

        private bool IsActiveTeamCrew(Guid crewId)
        {
            if (Config.IsSingleCrewMode || crewId == Guid.Empty)
                return false;
            return Database.Crews.TryGetValue(crewId, out CrewRecord c) &&
                   c != null &&
                   (c.IsExplicitTeam || c.MemberPlayerIds.Count > 1);
        }

        private void HandleDiceRequest(WorldClientSession session, DiceRequestMsg diceReq, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !IsFinite(diceReq.X) || !IsFinite(diceReq.Y) || !IsFinite(diceReq.Z) || !IsFinite(diceReq.Yaw))
                return;

            if (diceReq.Action == DiceAction.RequestBaseline)
            {
                SendBubbleDiceBaselineToSession(session, session.Routing.BubbleId);
                return;
            }

            long logicNowMs = CurrentLogicMs();
            if (Dice.HandleRequest(session.PlayerId, session.NetId, session.PlayerName, session.Routing.BubbleId, diceReq, wallNowMs, out uint tableId, out uint displacedBubbleId, logicNowMs, out List<Guid> refundedPlayerIds) &&
                tableId != 0)
            {
                bool syncWallets =
                    diceReq.Action == DiceAction.Ready ||
                    diceReq.Action == DiceAction.Start ||
                    diceReq.Action == DiceAction.Roll ||
                    diceReq.Action == DiceAction.Bank ||
                    diceReq.Action == DiceAction.LiarChallenge ||
                    diceReq.Action == DiceAction.CancelVote ||
                    diceReq.Action == DiceAction.Remove ||
                    diceReq.Action == DiceAction.Leave;
                BroadcastDiceTableState(session.Routing.BubbleId, tableId, syncWallets, sendBaseline: diceReq.Action == DiceAction.Place);
                if (refundedPlayerIds != null)
                {
                    for (int i = 0; i < refundedPlayerIds.Count; i++)
                    {
                        if (_onlineSessionByPlayerId.TryGetValue(refundedPlayerIds[i], out uint rSessId) &&
                            _sessionsById.TryGetValue(rSessId, out WorldClientSession rSess) &&
                            rSess.Stage == PeerJoinStage.Playing)
                        {
                            SendPersonalWalletSnapshot(rSess);
                        }
                    }
                }
                if (displacedBubbleId != 0 && displacedBubbleId != session.Routing.BubbleId &&
                    Clusterer.CurrentBubbles.TryGetValue(displacedBubbleId, out ActiveBubble displacedBubble))
                {
                    uint[] displacedTables = Dice.GetBubbleTableIds(displacedBubbleId);
                    var displacedBaseline = new DiceBaselineMsg { Revision = Dice.MaxRevision, Tables = displacedTables };
                    for (int i = 0; i < displacedBubble.MemberNetIds.Count; i++)
                    {
                        if (_sessionsByNetId.TryGetValue(displacedBubble.MemberNetIds[i], out WorldClientSession dSess) &&
                            dSess.Stage == PeerJoinStage.Playing)
                        {
                            _transport.SendToPeer(dSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, displacedBaseline);
                        }
                    }
                }
                Dice.PurgeIfRemoved(tableId);
            }
            else
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceResultMsg
                {
                    RequestId = diceReq.RequestId,
                    Result = DiceResultKind.ResyncNeeded,
                });
            }
        }

        private void SendBubbleDiceBaselineToSession(WorldClientSession sess, uint bubbleId)
        {
            if (sess == null || sess.Stage != PeerJoinStage.Playing) return;
            uint[] tableIds = Dice.GetBubbleTableIds(bubbleId);
            uint maxRev = Dice.MaxRevision;
            for (int i = 0; i < tableIds.Length; i++)
            {
                DiceStateMsg st = Dice.BuildStateForViewer(tableIds[i], sess.PlayerId);
                if (st == null) continue;
                if (st.Revision > maxRev) maxRev = st.Revision;
                _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, st);
            }
            _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceBaselineMsg
            {
                Revision = maxRev,
                Tables = tableIds,
            });
        }

        private void BroadcastDiceTableState(uint bubbleId, uint tableId, bool syncSeatedWallets, bool sendBaseline = false)
        {
            List<Guid> seatedPlayers = null;
            if (syncSeatedWallets)
                Dice.TryGetTableInfo(tableId, out _, out seatedPlayers);

            uint[] baselineIds = sendBaseline ? Dice.GetBubbleTableIds(bubbleId) : null;
            if (Clusterer.CurrentBubbles.TryGetValue(bubbleId, out ActiveBubble bubble))
            {
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                {
                    if (!_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession mSess) ||
                        mSess.Stage != PeerJoinStage.Playing)
                        continue;

                    DiceStateMsg view = Dice.BuildStateForViewer(tableId, mSess.PlayerId);
                    if (view == null) continue;
                    _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, view);
                    if (sendBaseline && baselineIds != null)
                    {
                        _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceBaselineMsg
                        {
                            Revision = Dice.MaxRevision,
                            Tables = baselineIds,
                        });
                    }
                }
            }

            if (syncSeatedWallets && seatedPlayers != null)
            {
                for (int i = 0; i < seatedPlayers.Count; i++)
                {
                    if (_onlineSessionByPlayerId.TryGetValue(seatedPlayers[i], out uint sId) &&
                        _sessionsById.TryGetValue(sId, out WorldClientSession seatSess) &&
                        seatSess.Stage == PeerJoinStage.Playing)
                    {
                        SendPersonalWalletSnapshot(seatSess);
                    }
                }
            }
        }

        private void SendPersonalWalletSnapshot(WorldClientSession target)
        {
            if (target == null || !Database.Players.TryGetValue(target.PlayerId, out PlayerRecord pr))
                return;
            int[] active = Economy.ResolveActiveWallet(pr, out CrewRecord sharedCrew);
            _transport.SendToPeer(target.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new WalletStateMsg
            {
                Shared = sharedCrew != null,
                AckSeq = target.LastWalletDeltaSeq,
                Currency = (int[])(active ?? new int[4]).Clone(),
            });
        }

        private void BroadcastWalletStateToCrew(Guid playerId, uint excludeSessionId = 0u)
        {
            if (!Database.Players.TryGetValue(playerId, out PlayerRecord pr))
                return;
            Economy.ResolveActiveWallet(pr, out CrewRecord sharedCrew);
            if (sharedCrew != null)
            {
                for (int i = 0; i < sharedCrew.MemberPlayerIds.Count; i++)
                {
                    if (_onlineSessionByPlayerId.TryGetValue(sharedCrew.MemberPlayerIds[i], out uint mSessId) &&
                        mSessId != excludeSessionId &&
                        _sessionsById.TryGetValue(mSessId, out WorldClientSession mSess) &&
                        mSess.Stage == PeerJoinStage.Playing)
                    {
                        SendPersonalWalletSnapshot(mSess);
                    }
                }
            }
            else if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint sessId) &&
                     sessId != excludeSessionId &&
                     _sessionsById.TryGetValue(sessId, out WorldClientSession pSess) &&
                     pSess.Stage == PeerJoinStage.Playing)
            {
                SendPersonalWalletSnapshot(pSess);
            }
        }

        private static Guid BuildDeterministicWalletGuid(Guid playerId, uint subId, uint seq, int currencyIdx)
        {
            byte[] bytes = playerId.ToByteArray();
            bytes[0] ^= (byte)(subId & 0xFF);
            bytes[1] ^= (byte)((subId >> 8) & 0xFF);
            bytes[2] ^= (byte)(seq & 0xFF);
            bytes[3] ^= (byte)((seq >> 8) & 0xFF);
            bytes[4] ^= (byte)((seq >> 16) & 0xFF);
            bytes[5] ^= (byte)((seq >> 24) & 0xFF);
            bytes[6] ^= (byte)(currencyIdx & 0xFF);
            return new Guid(bytes);
        }

        private void EnqueueEconomyReceiptToLoadingPeers(uint excludeSessionId, OperationReceiptMsg receipt)
        {
            foreach (var s in _sessionsById.Values)
            {
                if (s.SessionId != excludeSessionId && s.Stage == PeerJoinStage.LoadingBootstrap)
                    EnqueueCatchUp(s, PeerExt.MarketChannel, receipt);
            }
        }

        private void HandleHelloExt(WorldClientSession session, HelloExtMsg hello, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Connected)
                return;

            if (_draining)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Server is shutting down.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (hello == null || hello.ProtocolVersion != Protocol.Version)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.ProtocolMismatch, "Protocol mismatch.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            uint flags = Config.AllowSteamFriendJoin ? (uint)HelloExtServerFlags.AllowSteamFriendJoin : 0u;
            if (Config.AllowAllOnlineSleepFastForward) flags |= (uint)HelloExtServerFlags.AllowSleepFastForward;

            if (hello.RequestedMode == 0)
            {
                if (!string.IsNullOrEmpty(hello.WorldId) &&
                    !string.IsNullOrEmpty(Config.WorldId) &&
                    !string.Equals(hello.WorldId, Config.WorldId, StringComparison.Ordinal))
                {
                    _transport.DisconnectPeer(session.SessionId, RejectReason.WorldMismatch, "WorldId mismatch.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }

                session.ChallengeIssued = true;
                ModFeatures mode0Features = Config.PinFirstClientMods && ModCompat != null
                    ? ModCompat.GetEffectiveModFeatures()
                    : ModFeatures.None;
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtAckMsg
                {
                    Mode = 0,
                    WorldId = Database.WorldId,
                    SessionId = session.SessionId,
                    AssignedNetId = 0u,
                    PlayerId = Guid.Empty,
                    ServerTick = logicNowMs,
                    ChallengeOrAck = session.Challenge,
                    TemplateSha256 = Checkpoints.TemplateSha256,
                    TemplateRawBytes = Checkpoints.TemplateBytes.Length,
                    ServerFlags = flags | (uint)HelloExtServerFlags.TradeBookQuotes,
                    EffectiveModFeatures = (ulong)mode0Features,
                    PublicEndpoint = Config.PublicEndpoint ?? "",
                });
                return;
            }

            if (!session.ChallengeIssued)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Missing handshake challenge; send HelloExt mode 0 first.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            session.ChallengeIssued = false;

            if (!Identity.AuthorizeJoin(hello, Config.WorldId, Protocol.Version, session.Challenge, out Guid playerId, out RejectReason rejectReason, out string detail))
            {
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(detail, 120));
                _transport.DisconnectPeer(session.SessionId, rejectReason, detail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (PluginHost != null && PluginHost.PluginCount > 0)
            {
                string pubKeyHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
                ModHookVerdict authVerdict = PluginHost.EvaluateAuthenticating(new PeerAuthContext
                {
                    SessionId = session.SessionId,
                    PlayerId = playerId,
                    PlayerName = hello.PlayerName ?? "",
                    Endpoint = session.Endpoint ?? "",
                    IdentityPubKeyHex = pubKeyHex,
                    IsAdmin = Identity.IsAdmin(playerId, pubKeyHex),
                    ClientModApis = hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>(),
                });
                if (authVerdict.IsDenied)
                {
                    EmitLog("Plugin rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                        (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                        ": " + SanitizeForLog(authVerdict.Reason, 120));
                    _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, authVerdict.Reason);
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
            }

#if !THUNDERSTORE
            if ((hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) != 0 && ModSharing != null)
            {
                ServerModCatalogSnapshot catalog = ModSharing.GetSnapshot(logicNowMs);
                if (catalog != null && catalog.Entries != null && catalog.Entries.Length > 0)
                {
                    var staleModCheckIds = new List<uint>();
                    int activeModChecks = 0;
                    foreach (WorldClientSession existing in _sessionsById.Values)
                    {
                        if (existing.SessionId == session.SessionId || existing.Stage != PeerJoinStage.CheckingMods)
                            continue;
                        if (existing.PendingAuthPlayerId == playerId)
                            staleModCheckIds.Add(existing.SessionId);
                        else
                            activeModChecks++;
                    }
                    for (int i = 0; i < staleModCheckIds.Count; i++)
                    {
                        _transport.DisconnectPeer(staleModCheckIds[i], RejectReason.AlreadyConnected, "Reconnected from new connection.");
                        OnPeerDisconnected(staleModCheckIds[i], "reconnect-evicted");
                    }
                    if (activeModChecks >= Math.Max(8, Config.MaxClients))
                    {
                        _transport.DisconnectPeer(session.SessionId, RejectReason.ServerFull, "Too many pending mod checks.");
                        _sessionsById.Remove(session.SessionId);
                        return;
                    }

                    string compatProblem = "";
                    if (ModCompat != null)
                    {
                        if (!ModCompat.EvaluateClientModApis(
                                playerId, hello.ClientModApis, Config, PluginHost, commitSessionPins: false,
                                out _, out string modApiDetail, out _))
                        {
                            compatProblem = modApiDetail;
                        }
                        else if (!ModCompat.EvaluateCapabilities(
                                hello, Config, out _, out string capDetail, out _, commitPins: false))
                        {
                            compatProblem = capDetail;
                        }
                        else if (!EvaluateFirstClientOfferedSimulationMods(hello, catalog, out string simDetail))
                        {
                            compatProblem = simDetail;
                        }
                    }

                    if (!string.IsNullOrEmpty(compatProblem))
                        compatProblem = catalog.EnrichProblemText(compatProblem);

                    long enteredMs = Math.Max(1L, logicNowMs);
                    session.PendingAuthHello = hello;
                    session.PendingAuthPlayerId = playerId;
                    session.PendingAuthPubKeyHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
                    session.PendingAuthPlayerName = SanitizeForLog(hello.PlayerName ?? "");
                    session.ModCheckEnteredMs = enteredMs;
                    session.ModCheckLastProgressMs = enteredMs;
                    session.ModSyncBytesSent = 0L;
                    session.ModSyncFileRequests = 0;
                    session.OfferedModCatalog = catalog;
                    session.Stage = PeerJoinStage.CheckingMods;

                    ModFeatures manifestFeatures = Config.PinFirstClientMods && ModCompat != null
                        ? ModCompat.GetEffectiveModFeatures()
                        : ModFeatures.None;
                    ModRegistrationRecord[] manifestApis = ModCompat != null
                        ? ModCompat.GetPinnedModApisSnapshot()
                        : Array.Empty<ModRegistrationRecord>();

                    _transport.SendToPeer(
                        session.SessionId,
                        PeerExt.InteractiveChannel,
                        DeliveryMethod.ReliableOrdered,
                        new ModManifestMsg
                        {
                            FilesOffered = ModSharing.IsShareEnabled,
                            Mods = catalog.Entries,
                            Settings = ModSharing.BuildManifestSettings(Config.WorldName, compatProblem),
                            Features = manifestFeatures,
                            HostModApis = manifestApis,
                        });
                    return;
                }
            }
#endif

            CompleteAuthenticatedJoin(session, hello, playerId, logicNowMs, wallNowMs);
        }

#if !THUNDERSTORE
        private void HandleModSyncResult(WorldClientSession session, ModSyncResultMsg msg, long logicNowMs, long wallNowMs)
        {
            if (session == null || session.Stage != PeerJoinStage.CheckingMods || msg == null)
                return;

            HelloExtMsg hello = session.PendingAuthHello;
            Guid playerId = session.PendingAuthPlayerId;
            session.PendingAuthHello = null;
            session.PendingAuthPlayerId = Guid.Empty;
            session.PendingAuthPubKeyHex = "";
            session.PendingAuthPlayerName = "";
            session.OfferedModCatalog = null;
            ModSharing?.DropSession(session.SessionId);

            if (_draining)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Server is shutting down.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (msg.Decision != ModSyncDecision.Proceed || hello == null || playerId == Guid.Empty)
            {
                EmitLog("Player \"" + SanitizeForLog(hello != null ? hello.PlayerName : session.Endpoint) +
                    "\" left at mod check from " + SanitizeForLog(session.Endpoint, 64) + ".");
                _transport.DisconnectPeer(session.SessionId, RejectReason.None, "");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            string pubHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
            if (Identity.IsBanned(playerId, pubHex))
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Player is banned from this server.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (!Identity.IsAdmin(playerId, pubHex) && !Identity.IsWhitelisted(playerId, pubHex))
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Player is not on the server allowlist.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            CompleteAuthenticatedJoin(session, hello, playerId, logicNowMs, wallNowMs);
        }
#endif

#if !THUNDERSTORE
        private bool EvaluateFirstClientOfferedSimulationMods(HelloExtMsg hello, ServerModCatalogSnapshot catalog, out string detail)
        {
            detail = "";
            if (!Config.PinFirstClientMods || ModCompat == null || ModCompat.HasPinnedCapabilities)
                return true;
            if (catalog == null || catalog.Entries == null || catalog.Entries.Length == 0)
                return true;

            var clientCaps = new Dictionary<string, ModCapabilityEntry>(StringComparer.OrdinalIgnoreCase);
            if (hello != null && hello.Capabilities != null)
            {
                for (int i = 0; i < hello.Capabilities.Length; i++)
                {
                    ModCapabilityEntry cap = hello.Capabilities[i];
                    if (cap != null && !string.IsNullOrWhiteSpace(cap.Guid))
                        clientCaps[cap.Guid.Trim()] = cap;
                }
            }

            List<string> missing = null;
            List<string> mismatched = null;
            for (int i = 0; i < catalog.Entries.Length; i++)
            {
                ModPlugin[] plugins = catalog.Entries[i]?.Plugins;
                if (plugins == null) continue;
                for (int p = 0; p < plugins.Length; p++)
                {
                    ModPlugin plug = plugins[p];
                    if (plug == null || string.IsNullOrWhiteSpace(plug.Guid)) continue;
                    string guid = plug.Guid.Trim();
                    if (ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(guid) ||
                        !ServerModCompatCoordinator.IsWorldCriticalOrFeatureMod(guid))
                    {
                        continue;
                    }

                    string ver = (plug.Version ?? "").Trim();
                    if (!clientCaps.TryGetValue(guid, out ModCapabilityEntry clientEntry))
                    {
                        (missing ?? (missing = new List<string>())).Add(
                            ver.Length > 0 ? (guid + " (" + ver + ")") : guid);
                    }
                    else if (ver.Length > 0 &&
                             !string.Equals((clientEntry.Version ?? "").Trim(), ver, StringComparison.OrdinalIgnoreCase))
                    {
                        (mismatched ?? (mismatched = new List<string>())).Add(
                            guid + " (expected " + ver + ", client has " + (clientEntry.Version ?? "") + ")");
                    }
                }
            }

            if ((missing == null || missing.Count == 0) && (mismatched == null || mismatched.Count == 0))
                return true;

            var sb = new StringBuilder();
            if (missing != null && missing.Count > 0)
            {
                sb.Append(missing.Count == 1 ? "Missing server simulation mod: " : "Missing server simulation mods: ")
                  .Append(string.Join(", ", missing))
                  .Append('.');
            }
            if (mismatched != null && mismatched.Count > 0)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(mismatched.Count == 1 ? "Server simulation mod version mismatch for " : "Server simulation mod version mismatches: ")
                  .Append(string.Join(", ", mismatched))
                  .Append('.');
            }
            detail = sb.ToString();
            return false;
        }
#endif

        private void CompleteAuthenticatedJoin(WorldClientSession session, HelloExtMsg hello, Guid playerId, long logicNowMs, long wallNowMs)
        {
            if (_draining)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Server is shutting down.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            uint flags = Config.AllowSteamFriendJoin ? (uint)HelloExtServerFlags.AllowSteamFriendJoin : 0u;
            if (Config.AllowAllOnlineSleepFastForward) flags |= (uint)HelloExtServerFlags.AllowSleepFastForward;

            if (ModCompat != null && !ModCompat.EvaluateClientModApis(
                    playerId, hello.ClientModApis, Config, PluginHost, commitSessionPins: false,
                    out RejectReason modApiReject, out string modApiDetail, out _))
            {
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(modApiDetail, 120));
                _transport.DisconnectPeer(session.SessionId, modApiReject, modApiDetail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

#if !THUNDERSTORE
            ServerModCatalogSnapshot currentCatalog = ModSharing != null ? ModSharing.GetSnapshot(logicNowMs) : null;
            if (currentCatalog != null && !EvaluateFirstClientOfferedSimulationMods(hello, currentCatalog, out string firstClientSimProblem))
            {
                string enrichedSimProblem = currentCatalog.EnrichProblemText(firstClientSimProblem);
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(enrichedSimProblem, 120));
                _transport.DisconnectPeer(session.SessionId, RejectReason.ModVersionMismatch, enrichedSimProblem);
                _sessionsById.Remove(session.SessionId);
                return;
            }
#endif

            if (ModCompat != null && !ModCompat.EvaluateCapabilities(hello, Config, out RejectReason modReject, out string modDetail, out _, commitPins: true))
            {
#if !THUNDERSTORE
                if (currentCatalog != null)
                    modDetail = currentCatalog.EnrichProblemText(modDetail);
#endif
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(modDetail, 120));
                _transport.DisconnectPeer(session.SessionId, modReject, modDetail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            ModCapabilityEntry[] normalizedCaps = hello.Capabilities ?? Array.Empty<ModCapabilityEntry>();
            ModFeatures capsMask = ModFeatures.None;
            for (int i = 0; i < normalizedCaps.Length; i++)
            {
                ModCapabilityEntry entry = normalizedCaps[i];
                if (entry != null && !string.IsNullOrWhiteSpace(entry.Guid))
                    capsMask |= ModCapabilityMap.ClampClientFlags(entry.Guid, entry.FeatureFlags);
            }
            if (Config.PinFirstClientMods && ModCompat != null)
                capsMask &= ModCompat.GetEffectiveModFeatures();
            session.Capabilities = normalizedCaps;
            session.ModFeatures = capsMask;

            // Reconnect handling: cleanly terminate any stale session for the same PlayerId first
            if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint oldSessionId) && oldSessionId != session.SessionId)
            {
                _transport.DisconnectPeer(oldSessionId, RejectReason.AlreadyConnected, "Reconnected from new connection.");
                OnPeerDisconnected(oldSessionId, "reconnect-evicted");
            }

            NegotiatedModApiEntry[] effectiveModApis = Array.Empty<NegotiatedModApiEntry>();
            if (ModCompat != null)
            {
                ModCompat.EvaluateClientModApis(
                    playerId, hello.ClientModApis, Config, PluginHost, commitSessionPins: true,
                    out _, out _, out effectiveModApis);
            }
            session.ModApis = SanitizeSessionModApis(hello.ClientModApis);
            session.EffectiveModApis = effectiveModApis ?? Array.Empty<NegotiatedModApiEntry>();

            bool willDeferStarterGrant = Database.IsNewWorld || hello.SupportsInteractiveSpawn;
            PlayerRecord pr = Economy.EnsurePlayerCreated(playerId, hello.PlayerName, hello.Avatar, wallNowMs, Config.IsSingleCrewMode, deferStarterGrant: willDeferStarterGrant);
            if (Config.IsSingleCrewMode)
                Economy.ReconcilePlayerForSingleCrewMode(playerId, wallNowMs);
            uint netId = _nextNetId++;
            if (_nextNetId < 2) _nextNetId = 2;

            pr.IsOnline = true;
            pr.CurrentNetId = netId;
            pr.LastSeenUtcMs = wallNowMs;

            session.NetId = netId;
            session.PlayerId = playerId;
            session.IdentityPubKeyHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
            session.PlayerName = pr.Name;
            session.SupportsInteractiveSpawn = hello.SupportsInteractiveSpawn;
            session.Stage = PeerJoinStage.Handshaked;
            session.SubscriptionId = _nextSubscriptionId++;
            session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
            session.Routing.NetId = netId;
            session.Routing.RealPos = ResolveInitialSessionWorldPos(pr, session.SupportsInteractiveSpawn);

            _onlineSessionByPlayerId[playerId] = session.SessionId;
            _sessionsByNetId[netId] = session;
            _routingByNetId[netId] = session.Routing;

            EmitLog("Player \"" + SanitizeForLog(session.PlayerName) + "\" authenticated from " +
                SanitizeForLog(session.Endpoint, 64) + " (NetId=" + netId + ", PlayerId=" + playerId.ToString("N") + ")");

            ModFeatures effectiveModFeatures = Config.PinFirstClientMods && ModCompat != null
                ? ModCompat.GetEffectiveModFeatures()
                : capsMask;

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtAckMsg
            {
                Mode = 1,
                WorldId = Database.WorldId,
                SessionId = session.SessionId,
                AssignedNetId = netId,
                PlayerId = playerId,
                ServerTick = logicNowMs,
                ChallengeOrAck = session.Challenge,
                TemplateSha256 = Checkpoints.TemplateSha256,
                TemplateRawBytes = Checkpoints.TemplateBytes.Length,
                ServerFlags = flags | (uint)HelloExtServerFlags.TradeBookQuotes,
                EffectiveModFeatures = (ulong)effectiveModFeatures,
                PublicEndpoint = Config.PublicEndpoint ?? "",
                EffectiveModApis = session.EffectiveModApis,
            });
        }

        private void BeginBootstrapForSession(WorldClientSession session, long nowMs)
        {
            session.Stage = PeerJoinStage.LoadingBootstrap;
            session.LoadingStartedMs = nowMs;
            session.CatchUpQueue.Clear();

            long baselineTick = Database.ServerTick;
            byte[] packed = Database.BuildJoinBootstrapCompressed(session.PlayerId, baselineTick, out int rawBytes, out uint crc32);
            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.JoinBootstrapChunkBytes));
            int chunkCount = Math.Max(1, (packed.Length + chunkSize - 1) / chunkSize);

            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapBeginMsg
            {
                SessionId = session.SessionId,
                BaselineTick = baselineTick,
                TotalBytes = packed.Length,
                ChunkCount = chunkCount,
                RawBytes = rawBytes,
                PayloadCrc32 = crc32,
            });

            for (int c = 0; c < chunkCount; c++)
            {
                int offset = c * chunkSize;
                int count = Math.Min(chunkSize, packed.Length - offset);
                byte[] slice = new byte[count];
                if (count > 0) Buffer.BlockCopy(packed, offset, slice, 0, count);

                _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapChunkMsg
                {
                    SessionId = session.SessionId,
                    ChunkIndex = c,
                    Data = slice,
                });
            }

            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapEndMsg
            {
                SessionId = session.SessionId,
                BaselineTick = baselineTick,
                Ok = true,
                Error = "",
            });
        }

        private void GateSpawnOrBeginBootstrap(WorldClientSession session, long logicNowMs, long wallNowMs)
        {
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
            {
                BeginBootstrapForSession(session, logicNowMs);
                return;
            }

            if (!pr.HasCompletedInitialSpawn)
            {
                if (session.SupportsInteractiveSpawn &&
                    string.Equals(Config.NormalizedSpawnPolicy, ServerConfig.SpawnPolicyPlayerChoice, StringComparison.Ordinal))
                {
                    session.Stage = PeerJoinStage.WaitingSpawnChoice;
                    session.SpawnChoiceStartedMs = Math.Max(1L, logicNowMs);
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildSpawnOptionsMsg(pr));
                    return;
                }

                if (Database.IsNewWorld || session.SupportsInteractiveSpawn)
                {
                    CompletePlayerSpawnAndNotify(
                        session,
                        0,
                        Database.StartRegion,
                        Guid.Empty,
                        logicNowMs,
                        wallNowMs,
                        preserveExistingWorldSpawn: ShouldPreserveImportedSpawn(session.PlayerId, 0, Database.StartRegion));
                }
            }

            RestoreStoredVesselsOnReconnect(session, pr, logicNowMs, wallNowMs);
            EnsurePlayerSupportNotStored(session, pr);
            BeginBootstrapForSession(session, logicNowMs);
        }

        private void EnsurePlayerSupportNotStored(WorldClientSession session, PlayerRecord pr)
        {
            if (session == null || pr == null || pr.SupportKind != SupportAnchorKind.Vessel)
                return;
            VesselRecord supV = null;
            if (pr.SupportVesselId != Guid.Empty)
                Database.Vessels.TryGetValue(pr.SupportVesselId, out supV);
            if (supV == null && pr.SupportBoatIndex != 0 && pr.SupportBoatIndex != ushort.MaxValue)
                Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out supV);
            if (supV != null && !supV.IsStored)
                return;

            int fallbackRegion = supV != null
                ? Math.Max(0, Math.Min(2, (int)supV.StarterRegion))
                : Math.Max(0, Math.Min(2, Database.StartRegion));
            WorldDatabase.GetRegionStarterSpec(fallbackRegion, out _, out _, out _, out Vector3 dockPos, out Quaternion dockRot, out _, out string sceneKey, out _, out _, out _);
            pr.SupportKind = SupportAnchorKind.Shore;
            pr.SupportVesselId = Guid.Empty;
            pr.SupportBoatIndex = 0;
            pr.SupportSceneKey = sceneKey;
            pr.SupportPos = dockPos;
            pr.SupportRot = dockRot;
            session.AboardBoatIndex = 0;
            session.Routing.RealPos = dockPos;
        }

        private void RestoreStoredVesselsOnReconnect(WorldClientSession session, PlayerRecord pr, long logicNowMs, long wallNowMs)
        {
            if (session == null || pr == null || session.PlayerId == Guid.Empty)
                return;
            if (!Economy.RestoreStoredVesselsForPlayer(session.PlayerId, wallNowMs, out List<VesselRecord> restored) ||
                restored == null || restored.Count == 0)
                return;

            session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
            session.Routing.RealPos = ResolveInitialSessionWorldPos(pr, session.SupportsInteractiveSpawn);
            StepClustering(logicNowMs, forceRun: true);

            var peers = new List<WorldClientSession>(_sessionsById.Values);
            for (int i = 0; i < restored.Count; i++)
            {
                VesselRecord rv = restored[i];
                if (rv == null) continue;
                var restoredNotice = new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    Succeeded = true,
                    BoatIndex = rv.BoatIndex,
                    VesselId = rv.VesselId,
                    OwnerCrewId = rv.OwnerCrewId,
                    Manifest = BuildVesselManifest(rv),
                    ErrorReason = "restored",
                };
                for (int pi = 0; pi < peers.Count; pi++)
                {
                    WorldClientSession s = peers[pi];
                    if (s == null || s.SessionId == session.SessionId) continue;
                    if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                        _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, restoredNotice);
                    else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(s, PeerExt.InteractiveChannel, restoredNotice);
                }
            }
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[StarterStorage] Restored " + restored.Count + " stored starter boat(s) for \"" + SanitizeForLog(session.PlayerName) + "\".");
        }

        private SpawnOptionsMsg BuildSpawnOptionsMsg(PlayerRecord joiner)
        {
            var options = new List<SpawnOptionDto>();
            bool isSingle = Config.IsSingleCrewMode;
            byte nextOptId = 1;

            bool anySpawned = false;
            foreach (var p in Database.Players.Values)
            {
                if (p.PlayerId != joiner.PlayerId && p.HasCompletedInitialSpawn)
                {
                    anySpawned = true;
                    break;
                }
            }

            if (isSingle && (anySpawned || !Database.IsNewWorld) && Database.Vessels.Count > 0)
            {
                var vesselsSorted = new List<VesselRecord>(Database.Vessels.Values);
                vesselsSorted.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                for (int i = 0; i < vesselsSorted.Count && options.Count < SpawnOptionsMsg.MaxOptions - 3; i++)
                {
                    VesselRecord vr = vesselsSorted[i];
                    if (vr == null || vr.IsStored) continue;
                    string hullName = DescribeBoatSceneIndex(vr.PrefabIndex);
                    options.Add(new SpawnOptionDto
                    {
                        OptionId = nextOptId++,
                        Kind = 1,
                        Region = 0,
                        VesselId = vr.VesselId,
                        BoatIndex = vr.BoatIndex,
                        Title = "Join Crew Vessel: " + hullName + " (#" + vr.BoatIndex + ")",
                        Subtitle = "Spawn directly aboard active crew vessel",
                        HullName = hullName,
                        StarterAmount = 0,
                        CurrencyRegion = 0,
                    });
                }
            }
            else if (!isSingle)
            {
                var onlineBoatHostNames = new Dictionary<Guid, string>();
                var onlineVessels = new List<VesselRecord>();
                foreach (var s in _sessionsById.Values)
                {
                    if (s == null || s.Stage != PeerJoinStage.Playing || s.PlayerId == Guid.Empty || s.PlayerId == joiner.PlayerId)
                        continue;
                    string hostName = !string.IsNullOrWhiteSpace(s.PlayerName) ? SanitizeForLog(s.PlayerName, 24) : "Sailor";
                    if (s.AboardBoatIndex > 0 &&
                        Database.TryGetVesselByBoatIndex(s.AboardBoatIndex, out VesselRecord aboardVr) &&
                        aboardVr != null &&
                        !aboardVr.IsStored)
                    {
                        if (!onlineBoatHostNames.ContainsKey(aboardVr.VesselId))
                        {
                            onlineBoatHostNames[aboardVr.VesselId] = hostName;
                            onlineVessels.Add(aboardVr);
                        }
                    }
                    if (Database.Players.TryGetValue(s.PlayerId, out PlayerRecord opr) &&
                        opr != null &&
                        opr.CrewId != Guid.Empty &&
                        Database.Crews.TryGetValue(opr.CrewId, out CrewRecord oCrew) &&
                        oCrew != null)
                    {
                        for (int vi = 0; vi < oCrew.OwnedVesselIds.Count; vi++)
                        {
                            if (Database.Vessels.TryGetValue(oCrew.OwnedVesselIds[vi], out VesselRecord ownedVr) &&
                                ownedVr != null &&
                                !ownedVr.IsStored &&
                                !onlineBoatHostNames.ContainsKey(ownedVr.VesselId))
                            {
                                onlineBoatHostNames[ownedVr.VesselId] = hostName;
                                onlineVessels.Add(ownedVr);
                            }
                        }
                    }
                }
                onlineVessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                for (int i = 0; i < onlineVessels.Count && options.Count < SpawnOptionsMsg.MaxOptions - 3; i++)
                {
                    VesselRecord vr = onlineVessels[i];
                    string hostName = onlineBoatHostNames[vr.VesselId];
                    string hullName = DescribeBoatSceneIndex(vr.PrefabIndex);
                    options.Add(new SpawnOptionDto
                    {
                        OptionId = nextOptId++,
                        Kind = 1,
                        Region = byte.MaxValue,
                        VesselId = vr.VesselId,
                        BoatIndex = vr.BoatIndex,
                        Title = "Join " + hostName + "'s " + hullName + " (#" + vr.BoatIndex + ")",
                        Subtitle = "Spawn aboard as guest (keep starter boat for later)",
                        HullName = hullName,
                        StarterAmount = 0,
                        CurrencyRegion = 0,
                    });
                }
            }

            bool globalTreasurySeeded = false;
            if (isSingle && Database.Crews.TryGetValue(joiner.CrewId, out CrewRecord gCrew))
                globalTreasurySeeded = gCrew.StarterGrantClaimed && (anySpawned || !Database.IsNewWorld);

            for (int r = 0; r < 3; r++)
            {
                WorldDatabase.GetRegionStarterSpec(
                    r,
                    out ushort primaryBoatIndex,
                    out _,
                    out _,
                    out _,
                    out _,
                    out int[] starterCur,
                    out _,
                    out string regionTitle,
                    out string portName,
                    out string hullName);

                string subtitle;
                if (isSingle)
                {
                    subtitle = portName + " pier";
                }
                else
                {
                    bool primaryTaken = Database.TryGetVesselByBoatIndex(primaryBoatIndex, out VesselRecord existingPrim) &&
                                        existingPrim.OwnerCrewId != Guid.Empty &&
                                        (!Database.IsNewWorld || anySpawned);
                    bool pierBerthFree = !primaryTaken || Database.TryFindFreeStarterPierBerth(r, out _);
                    subtitle = !primaryTaken
                        ? portName + " - Starter " + hullName + " moored at pier"
                        : pierBerthFree
                            ? portName + " - Cloned " + hullName + " moored at pier"
                            : portName + " - Cloned " + hullName + " anchored in harbour";
                }

                int amount = globalTreasurySeeded ? 0 : starterCur[r];
                bool hideStarterBoatInfo = isSingle && (anySpawned || !Database.IsNewWorld);
                options.Add(new SpawnOptionDto
                {
                    OptionId = nextOptId++,
                    Kind = 0,
                    Region = (byte)r,
                    VesselId = Guid.Empty,
                    BoatIndex = hideStarterBoatInfo ? (ushort)0 : primaryBoatIndex,
                    Title = regionTitle,
                    Subtitle = subtitle,
                    HullName = hideStarterBoatInfo ? "" : hullName,
                    StarterAmount = amount,
                    CurrencyRegion = (byte)r,
                });
            }

            return new SpawnOptionsMsg
            {
                CrewMode = (byte)(isSingle ? 1 : 0),
                DefaultRegion = (byte)Math.Max(0, Math.Min(2, Database.StartRegion)),
                Options = options.ToArray(),
            };
        }

        private void HandleSpawnSelect(WorldClientSession session, SpawnSelectMsg msg, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.WaitingSpawnChoice)
                return;

            int kind = msg.Kind == 1 ? 1 : 0;
            int region;
            if (kind == 1)
            {
                if (msg.VesselId == Guid.Empty)
                {
                    kind = 0;
                    region = msg.Region <= 2 ? (int)msg.Region : Math.Max(0, Math.Min(2, Database.StartRegion));
                }
                else if (!Database.Vessels.TryGetValue(msg.VesselId, out VesselRecord targetVr) ||
                         targetVr == null ||
                         targetVr.IsStored)
                {
                    if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord retryPr))
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildSpawnOptionsMsg(retryPr));
                    }
                    return;
                }
                else if (WorldPortCatalog.FindNearestPort(targetVr.RealPos, out PortCatalogEntry nearPort, out _))
                {
                    region = Math.Max(0, Math.Min(2, nearPort.Region));
                }
                else if (targetVr.IsStarterVessel)
                {
                    region = Math.Max(0, Math.Min(2, (int)targetVr.StarterRegion));
                }
                else
                {
                    region = Math.Max(0, Math.Min(2, Database.StartRegion));
                }
            }
            else
            {
                region = Math.Max(0, Math.Min(2, (int)msg.Region));
            }
            CompletePlayerSpawnAndNotify(
                session,
                kind,
                region,
                msg.VesselId,
                logicNowMs,
                wallNowMs,
                preserveExistingWorldSpawn: ShouldPreserveImportedSpawn(session.PlayerId, kind, region));
            BeginBootstrapForSession(session, logicNowMs);
        }

        private bool ShouldPreserveImportedSpawn(Guid joiningPlayerId, int kind, int region)
        {
            if (Database.IsNewWorld || Database.ImportedCurrencyClaimed || Database.Vessels.Count == 0)
                return false;
            if (!Config.IsSingleCrewMode && kind == 1)
                return false;
            if (kind != 1 && region != Database.StartRegion)
                return false;
            bool anyOtherSpawned = false;
            foreach (var op in Database.Players.Values)
            {
                if (op.PlayerId != joiningPlayerId && op.HasCompletedInitialSpawn)
                {
                    anyOtherSpawned = true;
                    break;
                }
            }
            return !anyOtherSpawned || Economy.HasOrphanedImportedAssets();
        }

        private void CompletePlayerSpawnAndNotify(
            WorldClientSession session,
            int kind,
            int region,
            Guid requestedVesselId,
            long logicNowMs,
            long wallNowMs,
            bool preserveExistingWorldSpawn = false)
        {
            Economy.CompleteInitialPlayerSpawn(
                session.PlayerId,
                kind,
                region,
                requestedVesselId,
                wallNowMs,
                out bool createdNewVessel,
                out VesselRecord affectedVessel,
                preserveExistingWorldSpawn: preserveExistingWorldSpawn);

            if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
            {
                session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
                session.Routing.RealPos = ResolveInitialSessionWorldPos(pr, session.SupportsInteractiveSpawn);
            }

            if (createdNewVessel && affectedVessel != null)
            {
                BroadcastStarterVesselSpawn(affectedVessel, session.SessionId);
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
            }
        }

        private Vector3 ResolveInitialSessionWorldPos(PlayerRecord pr, bool supportsInteractiveSpawn = false)
        {
            if (pr != null && pr.SupportKind == SupportAnchorKind.Vessel)
            {
                if (pr.SupportVesselId != Guid.Empty &&
                    Database.Vessels.TryGetValue(pr.SupportVesselId, out VesselRecord vById) &&
                    vById != null &&
                    !vById.IsStored &&
                    IsReasonablePos(vById.RealPos))
                {
                    return vById.RealPos;
                }
                if (pr.SupportBoatIndex > 0 &&
                    Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out VesselRecord vByIdx) &&
                    vByIdx != null &&
                    !vByIdx.IsStored &&
                    IsReasonablePos(vByIdx.RealPos))
                {
                    return vByIdx.RealPos;
                }
            }
            if (pr != null && pr.SupportKind != SupportAnchorKind.Vessel && pr.SupportPos != Vector3.zero && IsReasonablePos(pr.SupportPos))
                return pr.SupportPos;
            if (Database.DefaultSpawnPos != Vector3.zero && IsReasonablePos(Database.DefaultSpawnPos))
                return Database.DefaultSpawnPos;
            if ((Database.IsNewWorld || Config.UseRealStarterWorld || supportsInteractiveSpawn) &&
                (pr == null || !pr.HasCompletedInitialSpawn))
            {
                WorldDatabase.GetRegionStarterSpec(
                    Database.StartRegion,
                    out _,
                    out _,
                    out _,
                    out Vector3 dockPos,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _);
                return dockPos;
            }
            return Vector3.zero;
        }

        private VesselRecord ClaimPurchasedBoatIfTracked(Guid playerId, ushort boatIndex, long nowWallMs)
        {
            if (boatIndex == 0 || boatIndex >= WorldDatabase.FirstClonedBoatIndex)
                return null;
            if (!Database.Players.TryGetValue(playerId, out PlayerRecord pr))
                return null;
            Vector3 worldPos = Database.DefaultSpawnPos;
            if (Database.TryGetVesselByBoatIndex(boatIndex, out VesselRecord existing) && existing != null && IsReasonablePos(existing.RealPos))
                worldPos = existing.RealPos;
            else if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint sessId) &&
                     _sessionsById.TryGetValue(sessId, out WorldClientSession sess) &&
                     sess.Routing.RealPos != Vector3.zero &&
                     IsReasonablePos(sess.Routing.RealPos))
                worldPos = sess.Routing.RealPos;
            else if (pr.SupportKind == SupportAnchorKind.Vessel &&
                     Database.Vessels.TryGetValue(pr.SupportVesselId, out VesselRecord supV) &&
                     supV != null && !supV.IsStored &&
                     IsReasonablePos(supV.RealPos))
                worldPos = supV.RealPos;
            else if (pr.SupportKind == SupportAnchorKind.Shore &&
                     pr.SupportPos != Vector3.zero &&
                     IsReasonablePos(pr.SupportPos))
                worldPos = pr.SupportPos;
            return Economy.ClaimOrRegisterPurchasedSceneVessel(boatIndex, playerId, worldPos, nowWallMs);
        }

        private void HandleCrewActionRequest(WorldClientSession session, CrewActionRequestMsg req, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null)
                return;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord actor))
                return;

            RefreshPendingCrewInvites(wallNowMs);

            switch (req.Action)
            {
                case CrewActionKind.RequestVesselRoster:
                    if (logicNowMs >= session.NextVesselRosterRequestMs && Config.LockVesselsToCrew &&
                        Database.TryGetVesselByBoatIndex(req.TargetBoatIndex, out var requestedBoat) && !requestedBoat.IsStored)
                    {
                        session.NextVesselRosterRequestMs = logicNowMs + 1000L;
                        session.RequestedRosterBoat = requestedBoat.BoatIndex;
                        SendCrewRosterToSession(session);
                    }
                    return;
                case CrewActionKind.SetVesselAccess:
                    if (Economy.SetVesselAccess(actor, req.TargetVesselId, req.BoolArg, wallNowMs))
                        BroadcastCrewRosterToAllPlaying();
                    return;
                case CrewActionKind.SetItemAccess:
                    if (Economy.ChangeAccess(actor, req.TargetItemId, (ItemAccessMode)req.CurrencyRegion, req.TargetPlayerId, wallNowMs))
                        FlushPendingCargoChanges();
                    return;
                case CrewActionKind.RequestJoinTeam:
                case CrewActionKind.DeclineJoinRequest:
                case CrewActionKind.SetJoinPolicy:
                    if (Economy.TeamAction(actor, req, wallNowMs)) BroadcastCrewRosterToAllPlaying();
                    else SendCrewRosterToSession(session);
                    return;
                case CrewActionKind.ApproveJoinRequest:
                case CrewActionKind.JoinOpenTeam:
                {
                    bool approve = req.Action == CrewActionKind.ApproveJoinRequest;
                    Guid joining = approve ? req.TargetPlayerId : actor.PlayerId;
                    if (Config.IsSingleCrewMode || !Database.Crews.TryGetValue(req.TargetCrewId, out CrewRecord target) ||
                        !target.IsExplicitTeam || target.IsGlobalSingleCrew ||
                        !Database.Players.TryGetValue(joining, out PlayerRecord player) ||
                        !Database.Crews.TryGetValue(player.CrewId, out CrewRecord source) || source.IsExplicitTeam ||
                        source.MemberPlayerIds.Count != 1) return;
                    if (approve)
                    {
                        if (target.LeaderPlayerId != actor.PlayerId || actor.CrewId != target.CrewId ||
                            target.JoinPolicy != CrewJoinPolicy.ByRequest || !target.PendingJoinRequests.Contains(joining)) return;
                    }
                    else if (target.JoinPolicy != CrewJoinPolicy.Open) return;
                    if (!Economy.JoinCrew(joining, target.CrewId, wallNowMs, out _)) return;
                    FlushPendingCargoChanges();
                    PrunePlayerCrewInvites(joining);
                    BroadcastWalletStateForCrewId(target.CrewId);
                    BroadcastCrewRosterToAllPlaying();
                    BroadcastCrewMissions(target.CrewId, 0u, false, 0, 0, 0, 0, false);
                    if (Database.OwnedHouses.Count > 0) BroadcastHouseOwnershipSyncToAll(0u, 0u);
                    return;
                }
                case CrewActionKind.CreateOrRename:
                {
                    if (!Economy.CreateOrRenameCrew(session.PlayerId, req.TextArg, req.BoolArg, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] CreateOrRename denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    FlushPendingCargoChanges();
                    BroadcastWalletStateToCrew(session.PlayerId);
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.InvitePlayer:
                {
                    if (Config.IsSingleCrewMode)
                    {
                        SendCrewRosterToSession(session);
                        return;
                    }
                    if (req.TargetPlayerId == Guid.Empty || req.TargetPlayerId == session.PlayerId)
                        return;
                    if (!Database.Players.TryGetValue(req.TargetPlayerId, out PlayerRecord targetPr) || !targetPr.IsOnline)
                    {
                        SendCrewInviteError(session, "This player is no longer online.");
                        return;
                    }
                    if (!Database.Crews.TryGetValue(actor.CrewId, out CrewRecord crew) ||
                        !CanInviteToCrew(actor, crew))
                    {
                        SendCrewInviteError(session, "Only the team leader can invite players.");
                        return;
                    }
                    if (!IsSoloInviteRecipient(targetPr))
                    {
                        SendCrewInviteError(session, "This player already belongs to a team.");
                        return;
                    }
                    if (crew.MemberPlayerIds.Count >= CrewRosterStateMsg.MaxMembers)
                    {
                        SendCrewInviteError(session, "Your team is full.");
                        return;
                    }

                    int pending = 0;
                    foreach (var inv in _pendingCrewInvites.Values)
                    {
                        if (inv.TargetPlayerId != req.TargetPlayerId) continue;
                        pending++;
                        if (inv.CrewId == crew.CrewId)
                        {
                            inv.ExpiresAtMs = wallNowMs + 180000L;
                            if (_onlineSessionByPlayerId.TryGetValue(req.TargetPlayerId, out uint exSessId) &&
                                _sessionsById.TryGetValue(exSessId, out WorldClientSession exTarget))
                                SendCrewRosterToSession(exTarget);
                            SendCrewInviteNotice(session, GameplayNoticeKind.CrewInviteSent, "Invitation renewed for " + SanitizeForLog(targetPr.Name, 64) + ".");
                            return;
                        }
                    }
                    if (pending >= CrewRosterStateMsg.MaxInvites)
                    {
                        SendCrewInviteError(session, "This player's invite list is full.");
                        return;
                    }

                    uint inviteId = _nextInviteId++;
                    if (_nextInviteId == 0) _nextInviteId = 1;
                    _pendingCrewInvites[inviteId] = new PendingCrewInvite
                    {
                        InviteId = inviteId,
                        FromPlayerId = session.PlayerId,
                        FromPlayerName = session.PlayerName ?? "",
                        TargetPlayerId = req.TargetPlayerId,
                        CrewId = crew.CrewId,
                        ExpiresAtMs = wallNowMs + 180000L,
                    };
                    if (_onlineSessionByPlayerId.TryGetValue(req.TargetPlayerId, out uint targetSessId) &&
                        _sessionsById.TryGetValue(targetSessId, out WorldClientSession targetSession))
                        SendCrewRosterToSession(targetSession);
                    SendCrewInviteNotice(session, GameplayNoticeKind.CrewInviteSent, "Invitation sent to " + SanitizeForLog(targetPr.Name, 64) + ".");
                    return;
                }

                case CrewActionKind.AcceptInvite:
                {
                    if (!_pendingCrewInvites.TryGetValue(req.InviteId, out PendingCrewInvite inv) ||
                        inv.TargetPlayerId != session.PlayerId)
                    {
                        SendCrewInviteError(session, "This invitation is no longer available.");
                        return;
                    }
                    if (!IsSoloInviteRecipient(actor))
                    {
                        SendCrewInviteError(session, "Leave your current team before accepting an invitation.");
                        return;
                    }
                    Guid prevCrewId = actor.CrewId;
                    if (!Economy.JoinCrew(session.PlayerId, inv.CrewId, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] AcceptInvite failed for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewInviteError(session, err);
                        return;
                    }
                    PrunePlayerCrewInvites(session.PlayerId);
                    FlushPendingCargoChanges();
                    BroadcastWalletStateToCrew(session.PlayerId);
                    BroadcastCrewRosterToAllPlaying();
                    BroadcastCrewMissions(inv.CrewId, excludeSessionId: 0u, false, 0, 0, 0, 0, false);
                    if (prevCrewId != Guid.Empty && prevCrewId != inv.CrewId)
                        BroadcastCrewMissions(prevCrewId, excludeSessionId: 0u, false, 0, 0, 0, 0, false);
                    RefreshPendingCrewInvites(wallNowMs);
                    if (Database.OwnedHouses.Count > 0)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return;
                }

                case CrewActionKind.DeclineInvite:
                {
                    if (_pendingCrewInvites.TryGetValue(req.InviteId, out PendingCrewInvite inv) &&
                        inv.TargetPlayerId == session.PlayerId)
                    {
                        _pendingCrewInvites.Remove(req.InviteId);
                    }
                    SendCrewRosterToSession(session);
                    return;
                }

                case CrewActionKind.LeaveToSolo:
                {
                    Guid prevCrewId = actor.CrewId;
                    if (!Economy.LeaveCrewToSolo(session.PlayerId, session.PlayerId, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] LeaveToSolo denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    FlushPendingCargoChanges();
                    SendPersonalWalletSnapshot(session);
                    SendCrewRosterToSession(session);
                    SendCrewMissionsToSession(session);
                    if (prevCrewId != Guid.Empty && Database.Crews.ContainsKey(prevCrewId))
                    {
                        BroadcastWalletStateForCrewId(prevCrewId);
                    }
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count > 0)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return;
                }

                case CrewActionKind.KickMember:
                {
                    Guid targetCrewId = actor.CrewId;
                    if (!Economy.LeaveCrewToSolo(session.PlayerId, req.TargetPlayerId, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] KickMember denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    FlushPendingCargoChanges();
                    if (_onlineSessionByPlayerId.TryGetValue(req.TargetPlayerId, out uint kickedSessId) &&
                        _sessionsById.TryGetValue(kickedSessId, out WorldClientSession kickedSess) &&
                        kickedSess.Stage == PeerJoinStage.Playing)
                    {
                        SendPersonalWalletSnapshot(kickedSess);
                        SendCrewRosterToSession(kickedSess);
                        SendCrewMissionsToSession(kickedSess);
                    }
                    if (targetCrewId != Guid.Empty && Database.Crews.ContainsKey(targetCrewId))
                        BroadcastWalletStateForCrewId(targetCrewId);
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count > 0)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return;
                }

                case CrewActionKind.PromoteLeader:
                {
                    if (!Economy.PromoteCrewLeader(session.PlayerId, req.TargetPlayerId, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] PromoteLeader denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.SetSharedTreasury:
                {
                    if (!Economy.SetCrewSharedTreasury(session.PlayerId, actor.CrewId, req.BoolArg, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] SetSharedTreasury denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastWalletStateForCrewId(actor.CrewId);
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.DepositToTreasury:
                {
                    if (!Economy.DepositReserveToTreasury(session.PlayerId, req.CurrencyRegion, req.Amount, wallNowMs, out _, out string err))
                    {
                        EmitLog("[Crew] DepositToTreasury denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastWalletStateForCrewId(actor.CrewId);
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.TeleportToCrewVessel:
                {
                    if (!Config.AllowCrewVesselTeleport)
                    {
                        EmitLog("[Crew] Vessel teleport disabled by server config.");
                        return;
                    }
                    if (!Database.Vessels.TryGetValue(req.TargetVesselId, out VesselRecord vr) || vr == null || vr.IsStored)
                        return;
                    if (!Config.IsSingleCrewMode && (vr.OwnerCrewId != actor.CrewId || !vr.AllowsControls(actor.PlayerId)))
                        return;

                    if (vr.BoatIndex >= WorldDatabase.FirstClonedBoatIndex)
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new BubblePrewarmMsg
                        {
                            TargetLeaderNetId = 0u,
                            LeaderOriginStepsX = 0,
                            LeaderOriginStepsZ = 0,
                            IncomingVessels = new[] { BuildVesselManifest(vr) },
                            Cycle = new WaveCycleDto { ServerTick = logicNowMs, CurrentTime = -1f },
                            PhasesWindAndInertia = Array.Empty<float>(),
                        });
                    }
                    Economy.SetPlayerVesselSupport(session.PlayerId, vr, wallNowMs);
                    session.AboardBoatIndex = vr.BoatIndex;
                    session.Routing.RealPos = vr.RealPos;
                    session.PendingTeleportTargetPos = vr.RealPos;
                    session.PendingTeleportTargetBoatIndex = vr.BoatIndex;
                    session.PendingTeleportGuardUntilMs = logicNowMs + 3000L;
                    Clusterer.ResetPlayerBubbleAffinity(session.NetId);
                    StepClustering(logicNowMs, forceRun: true);

                    uint leaderNetId = session.NetId;
                    if (Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble targetBubble))
                        leaderNetId = targetBubble.LeaderNetId;

                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SpawnGrantMsg
                    {
                        BubbleId = session.Routing.BubbleId,
                        BubbleEpoch = session.Routing.BubbleEpoch,
                        LeaderNetId = leaderNetId,
                        SupportKind = (byte)SupportAnchorKind.Vessel,
                        VesselId = vr.VesselId,
                        BoatIndex = vr.BoatIndex,
                        Generation = vr.Generation,
                        PosePos = vr.RealPos + (vr.Rot * new Vector3(0f, 1.8f, 0f)),
                        PoseRot = vr.Rot,
                        CatchUpBarrierSeq = Array.Empty<uint>(),
                    });
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.ClaimStarterSet:
                {
                    if (!session.Routing.IsBubbleLeader || session.Routing.BubbleId == 0u)
                        return;
                    VesselRecord cvr = null;
                    if (req.TargetVesselId != Guid.Empty)
                        Database.Vessels.TryGetValue(req.TargetVesselId, out cvr);
                    else if (req.TargetBoatIndex > 0)
                        Database.TryGetVesselByBoatIndex(req.TargetBoatIndex, out cvr);
                    if (cvr == null || cvr.IsStored || !cvr.StarterSetPending)
                        return;
                    if (!Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble stBubble) ||
                        !stBubble.SimulatedBoatIndices.Contains(cvr.BoatIndex))
                        return;
                    if (!Economy.ClaimStarterSet(session.PlayerId, cvr.VesselId, wallNowMs))
                        return;

                    byte starterRegion = (cvr.PrefabIndex == 90 || cvr.PrefabIndex == 80) ? (byte)1 : (cvr.PrefabIndex == 40 ? (byte)2 : (byte)0);
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindStarterSetGranted,
                        Succeeded = true,
                        BoatIndex = cvr.BoatIndex,
                        VesselId = cvr.VesselId,
                        OwnerCrewId = cvr.OwnerCrewId,
                        StarterRegion = starterRegion,
                    });
                    return;
                }

                case CrewActionKind.SellVessel:
                {
                    int housesBeforeSell = Database.OwnedHouses.Count;
                    VesselRecord targetSoldVr = null;
                    if (req.TargetVesselId != Guid.Empty)
                        Database.Vessels.TryGetValue(req.TargetVesselId, out targetSoldVr);
                    else if (req.TargetBoatIndex > 0)
                        Database.TryGetVesselByBoatIndex(req.TargetBoatIndex, out targetSoldVr);
                    List<uint> candidateSoldItemIds = null;
                    if (targetSoldVr != null)
                    {
                        foreach (var kvItem in Database.Items)
                        {
                            ItemRecord item = kvItem.Value;
                            if (item != null &&
                                item.Placement != ItemPlacementKind.Tombstone &&
                                Database.IsItemAttachedToVessel(item, targetSoldVr.VesselId))
                            {
                                (candidateSoldItemIds ?? (candidateSoldItemIds = new List<uint>())).Add(item.ItemId);
                            }
                        }
                    }

                    if (!Economy.SellCrewVessel(
                        session.PlayerId,
                        req.TargetVesselId,
                        req.TargetBoatIndex,
                        boatIdx => FindSessionAboardBoat(boatIdx, Guid.Empty) != null,
                        HasMissionCargoOnVessel,
                        wallNowMs,
                        out VesselRecord soldVr,
                        out int refundGold,
                        out string sellErr))
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                            Succeeded = false,
                            ErrorReason = sellErr,
                            BoatIndex = req.TargetBoatIndex,
                            VesselId = req.TargetVesselId,
                        });
                        return;
                    }

                    InvalidateRefitLeasesForBoat(soldVr.BoatIndex);
                    _lastFarStateTickByBoat.Remove(soldVr.BoatIndex);
                    Handovers.PurgeMissingVessels(Database);
                    var modDeleteDeltas = ModApi != null ? new List<ModStateDeltaEntry>() : null;
                    if (ModApi != null)
                        ModApi.PruneOrphanedState(Database, modDeleteDeltas);
                    StepClustering(logicNowMs, forceRun: true);
                    if (candidateSoldItemIds != null)
                    {
                        for (int idx = 0; idx < candidateSoldItemIds.Count; idx++)
                        {
                            uint iid = candidateSoldItemIds[idx];
                            if (Database.Items.TryGetValue(iid, out ItemRecord curItem) &&
                                curItem != null &&
                                curItem.Placement != ItemPlacementKind.Tombstone)
                                continue;
                            _liveMissionCargoItemIds.Remove(iid);
                            var dso = new DespawnObjectMsg
                            {
                                Kind = (byte)NetObjKind.Item,
                                InstanceId = unchecked((int)iid),
                            };
                            var recipients = new List<WorldClientSession>(_sessionsById.Values);
                            for (int ri = 0; ri < recipients.Count; ri++)
                            {
                                WorldClientSession s = recipients[ri];
                                if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, dso);
                                else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                                    EnqueueCatchUp(s, PeerExt.InteractiveChannel, dso);
                            }
                        }
                    }
                    if (modDeleteDeltas != null && modDeleteDeltas.Count > 0)
                        BroadcastModDeltas(1u, modDeleteDeltas);
                    BroadcastWalletStateForCrewId(soldVr.OwnerCrewId);
                    SendPersonalWalletSnapshot(session);
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count != housesBeforeSell)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);

                    var removedNotice = new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                        Succeeded = true,
                        BoatIndex = soldVr.BoatIndex,
                        VesselId = soldVr.VesselId,
                        OwnerCrewId = soldVr.OwnerCrewId,
                    };
                    var sellRecipients = new List<WorldClientSession>(_sessionsById.Values);
                    for (int ri = 0; ri < sellRecipients.Count; ri++)
                    {
                        WorldClientSession s = sellRecipients[ri];
                        if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, removedNotice);
                        else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                            EnqueueCatchUp(s, PeerExt.InteractiveChannel, removedNotice);
                    }
                    EmitLog("[Economy] Player \"" + SanitizeForLog(session.PlayerName) + "\" sold vessel #" + soldVr.BoatIndex +
                        " for " + refundGold + " Gold.");
                    return;
                }

                case CrewActionKind.RenameVessel:
                {
                    if (!Economy.RenameCrewVessel(session.PlayerId, req.TargetVesselId, req.TargetBoatIndex, req.TextArg, bypassAuth: false, wallNowMs, out VesselRecord renamedVr, out string err))
                    {
                        EmitLog("[Crew] RenameVessel denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    EmitLog("[Fleet] \"" + SanitizeForLog(session.PlayerName) + "\" renamed vessel #" + renamedVr.BoatIndex +
                        " to \"" + SanitizeForLog(renamedVr.CustomName, VesselManifestDto.MaxCustomNameChars) + "\"");
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.TransferVesselToCrew:
                {
                    Guid targetCrewId = Guid.Empty;
                    if (!string.IsNullOrWhiteSpace(req.TextArg))
                        Guid.TryParse(req.TextArg.Trim(), out targetCrewId);
                    if (!Economy.TransferCrewVessel(
                        session.PlayerId,
                        req.TargetVesselId,
                        req.TargetBoatIndex,
                        targetCrewId,
                        req.TargetPlayerId,
                        boatIdx => FindSessionAboardBoat(boatIdx, Guid.Empty) != null,
                        wallNowMs,
                        out VesselRecord transferredVr,
                        out string err))
                    {
                        EmitLog("[Crew] TransferVesselToCrew denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    InvalidateRefitLeasesForBoat(transferredVr.BoatIndex);
                    StepClustering(logicNowMs, forceRun: true);
                    EmitLog("[Fleet] \"" + SanitizeForLog(session.PlayerName) + "\" transferred vessel #" + transferredVr.BoatIndex +
                        " to crew " + transferredVr.OwnerCrewId.ToString("N"));
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.WithdrawFromTreasury:
                {
                    if (!Economy.WithdrawFromTreasury(session.PlayerId, req.CurrencyRegion, req.Amount, wallNowMs, out int withdrawnAmt, out string err))
                    {
                        EmitLog("[Crew] WithdrawFromTreasury denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastWalletStateForCrewId(actor.CrewId);
                    SendPersonalWalletSnapshot(session);
                    BroadcastCrewRosterToAllPlaying();
                    EmitLog("[Crew] \"" + SanitizeForLog(session.PlayerName) + "\" withdrew " + withdrawnAmt + " (currency=" + req.CurrencyRegion + ") to personal reserve.");
                    return;
                }

                case CrewActionKind.ClaimStarterBoat:
                {
                    if (Config.IsSingleCrewMode)
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                            Succeeded = false,
                            ErrorReason = "Starter boats are shared in single_crew mode.",
                        });
                        SendCrewRosterToSession(session);
                        return;
                    }

                    Vector3 playerPos = IsReasonablePos(session.Routing.RealPos) && session.Routing.RealPos != Vector3.zero
                        ? session.Routing.RealPos
                        : ResolveInitialSessionWorldPos(actor, session.SupportsInteractiveSpawn);
                    int matchedRegion = -1;
                    float bestSq = ClaimStarterPortRadiusMeters * ClaimStarterPortRadiusMeters;
                    for (int r = 0; r < 3; r++)
                    {
                        WorldDatabase.GetRegionStarterSpec(r, out _, out _, out _, out Vector3 dockPos, out _, out _, out _, out _, out _, out _);
                        float sq = (playerPos - dockPos).sqrMagnitude;
                        if (sq <= bestSq)
                        {
                            bestSq = sq;
                            matchedRegion = r;
                        }
                    }

                    if (matchedRegion < 0)
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                            Succeeded = false,
                            ErrorReason = "Move to Neverdin, Crab Beach, or Siren Song to claim your starter boat.",
                        });
                        SendCrewRosterToSession(session);
                        return;
                    }

                    if (!Economy.ClaimStarterBoatLater(session.PlayerId, matchedRegion, wallNowMs, out VesselRecord claimedVr, out string claimErr))
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                            Succeeded = false,
                            ErrorReason = claimErr ?? "Cannot claim starter boat.",
                        });
                        SendCrewRosterToSession(session);
                        return;
                    }

                    BroadcastStarterVesselSpawn(claimedVr);
                    StepClustering(logicNowMs, forceRun: true);
                    BroadcastCrewRosterToAllPlaying();
                    EmitLog("[Starter] Player \"" + SanitizeForLog(session.PlayerName) + "\" claimed starter boat #" +
                        claimedVr.BoatIndex + " in region " + matchedRegion + ".");
                    return;
                }
            }
        }

        private bool IsItemInBubbleScope(ItemRecord rec, ActiveBubble bubble)
        {
            if (rec == null || bubble == null)
                return rec == null;
            if (rec.Placement == ItemPlacementKind.Tombstone || Database.IsItemAnchoredToStoredVessel(rec))
                return false;
            ItemRecord cur = rec;
            var visited = new HashSet<uint>();
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt)
                {
                    if (cur.HolderPlayerId == Guid.Empty)
                        return false;
                    if (!_onlineSessionByPlayerId.TryGetValue(cur.HolderPlayerId, out uint hsId) ||
                        !_sessionsById.TryGetValue(hsId, out WorldClientSession hs) ||
                        hs.Stage != PeerJoinStage.Playing ||
                        hs.Routing.BubbleId != bubble.BubbleId ||
                        !bubble.MemberNetIds.Contains(hs.NetId))
                        return false;
                    return true;
                }
                if (cur.ParentItemId != 0u &&
                    visited.Add(cur.ItemId) &&
                    Database.Items.TryGetValue(cur.ParentItemId, out ItemRecord parent) &&
                    parent != null)
                {
                    cur = parent;
                    continue;
                }
                if (cur.VesselId != Guid.Empty &&
                    (cur.Placement == ItemPlacementKind.VesselDeck ||
                     cur.Placement == ItemPlacementKind.Container ||
                     cur.Placement == ItemPlacementKind.Fixture))
                {
                    return Database.Vessels.TryGetValue(cur.VesselId, out VesselRecord cv) &&
                           cv != null &&
                           cv.AssignedBubbleId == bubble.BubbleId &&
                           bubble.SimulatedBoatIndices.Contains(cv.BoatIndex);
                }
                if (HasNonWorldSceneMetadata(cur.SceneKey))
                {
                    if (TryExtractCargoInventorySlot(cur.SceneKey, out int invSlot) &&
                        invSlot >= 100 &&
                        WorldPortCatalog.TryGetPort(invSlot - 100, out PortCatalogEntry invPort))
                    {
                        return IsWorldPosNearBubble(new Vector3(invPort.X, 0f, invPort.Z), bubble, 4500f);
                    }
                    return true;
                }
                Vector3 shorePos = cur.LocalPos != Vector3.zero ? cur.LocalPos : cur.LastConfirmedPos;
                return IsWorldPosNearBubble(shorePos, bubble, 4500f);
            }
            return false;
        }

        private bool IsWorldPosNearBubble(Vector3 realPos, ActiveBubble bubble, float maxDistMeters)
        {
            if (bubble == null || !IsFinite(realPos))
                return false;
            float maxDistSq = maxDistMeters * maxDistMeters;
            if ((realPos - bubble.Centroid).sqrMagnitude <= maxDistSq)
                return true;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession ms) &&
                    ms != null &&
                    (realPos - ms.Routing.RealPos).sqrMagnitude <= maxDistSq)
                    return true;
            }
            for (int i = 0; i < bubble.SimulatedBoatIndices.Count; i++)
            {
                if (Database.TryGetVesselByBoatIndex(bubble.SimulatedBoatIndices[i], out VesselRecord bv) &&
                    bv != null &&
                    (realPos - bv.RealPos).sqrMagnitude <= maxDistSq)
                    return true;
            }
            return false;
        }

        private WorldClientSession FindSessionAboardBoat(ushort boatIndex, Guid vesselId, uint excludeSessionId = 0u)
        {
            foreach (var ps in _sessionsById.Values)
            {
                if (ps == null || ps.SessionId == excludeSessionId) continue;
                if (ps.Stage != PeerJoinStage.Playing && ps.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                if (ps.AboardBoatIndex == boatIndex)
                    return ps;
                if (vesselId != Guid.Empty &&
                    ps.PlayerId != Guid.Empty &&
                    Database.Players.TryGetValue(ps.PlayerId, out PlayerRecord spr) &&
                    spr != null &&
                    spr.SupportKind == SupportAnchorKind.Vessel &&
                    spr.SupportVesselId == vesselId)
                    return ps;
            }
            return null;
        }

        private void PublishItemUpdate(INetMessage message)
        {
            // Catch-up overflow can disconnect a peer during enumeration.
            foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                    _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, message);
                else if (peer.Stage == PeerJoinStage.LoadingBootstrap)
                    EnqueueCatchUp(peer, PeerExt.InteractiveChannel, message);
            }
        }

        private void PublishOwnership(ItemRecord item)
        {
            PublishItemUpdate(new ItemOwnershipMsg
            {
                ItemId = item.ItemId, Mode = (byte)item.AccessMode,
                Owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId,
                MissionIndex = item.MissionIndex,
            });
        }

        private void FlushPendingCargoChanges()
        {
            if (Economy.CancelledCargo.Count > 0)
            {
                for (int i = 0; i < Economy.CancelledCargo.Count; i++)
                {
                    uint id = Economy.CancelledCargo[i];
                    _liveMissionCargoItemIds.Remove(id);
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)id });
                }
                Economy.CancelledCargo.Clear();
            }
            if (Economy.ReassignedCargo.Count > 0)
            {
                for (int i = 0; i < Economy.ReassignedCargo.Count; i++)
                    PublishOwnership(Economy.ReassignedCargo[i]);
                Economy.ReassignedCargo.Clear();
            }
        }

        private void InheritOperationOwnership(ActiveBubble bubble, WorldClientSession leader, ItemOperationResultMsg result)
        {
            if (result.Status != ItemOperationBody.Applied) return;
            ItemRecord source = null;
            foreach (int id in result.Consumed)
                if (Database.Items.TryGetValue((uint)id, out var input) && input.AccessMode != ItemAccessMode.Public &&
                    IsItemInBubbleScope(input, bubble)) { source = input; break; }
            if (source == null)
                foreach (var state in result.Changed)
                    if (Database.Items.TryGetValue((uint)state.InstanceId, out var input) &&
                        input.AccessMode != ItemAccessMode.Public && state.Amount < input.Amount &&
                        IsItemInBubbleScope(input, bubble)) { source = input; break; }
            if (source == null) return;

            void Inherit(ItemRecord output)
            {
                if (output.AccessMode != ItemAccessMode.Public || output.Placement == ItemPlacementKind.Tombstone ||
                    output.MissionIndex >= 0 || !IsItemInBubbleScope(output, bubble)) return;
                output.AccessMode = source.AccessMode;
                output.OwnerPlayerId = source.OwnerPlayerId;
                output.OwnerCrewId = source.OwnerCrewId;
                PublishOwnership(output);
            }

            foreach (var state in result.Changed)
                if (Database.Items.TryGetValue((uint)state.InstanceId, out var output) && state.Amount > output.Amount)
                    Inherit(output);
            foreach (var created in result.Created)
            {
                var state = created.State;
                if (state.InstanceId <= 0 || state.PrefabIndex <= 0) continue;
                if (!Database.Items.TryGetValue((uint)state.InstanceId, out var output))
                {
                    var spawn = new SpawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item, InstanceId = state.InstanceId, PrefabIndex = state.PrefabIndex,
                        Frame = state.Frame, BoatIndex = state.BoatIndex, Pos = state.Pos, Rot = state.Rot,
                        HolderNetId = state.HolderNetId, InventorySlot = state.InventorySlot, CrateId = state.CrateId,
                        CargoPort = state.CargoPort, Health = state.Health, Amount = state.Amount, Nailed = state.Nailed,
                        Revision = state.Revision, Extras = state.Extras, Details = state.Details,
                    };
                    if (!HandleBubbleLeaderSpawnObject(bubble, leader, spawn, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ||
                        !Database.Items.TryGetValue((uint)state.InstanceId, out output)) continue;
                }
                if (output.PrefabIndex == state.PrefabIndex) Inherit(output);
            }
        }

        // Live messages carry ItemDetails. Persist the layout used by SaveablePrefab.PrepareSaveData.
        private static void SaveItemDetails(ItemRecord item, ItemDetails details)
        {
            if (details == null) return;
            var extra = item.ExtraValues;
            if (details.RecipeKind == 1)
            {
                if (!IsFinite(details.Water) || !IsFinite(details.Energy) || !IsFinite(details.UncookedEnergy) ||
                    !IsFinite(details.SoupSpoiled) || !IsFinite(details.SoupSalted) ||
                    !IsFinite(details.Vitamins) || !IsFinite(details.Protein)) return;
                item.Health = details.Water;
                item.Amount = details.Energy;
                extra[0] = details.UncookedEnergy;
                extra[1] = details.SoupSpoiled;
                extra[2] = details.SoupSalted;
                extra[3] = details.Vitamins;
                extra[4] = details.Protein;
            }
            else if (details.RecipeKind == 2)
            {
                if (!IsFinite(details.Water) || !IsFinite(details.TeaAmount) || !IsFinite(details.CookedTeaAmount)) return;
                item.Health = details.Water;
                item.Amount = details.TeaType;
                extra[0] = details.TeaAmount;
                extra[1] = details.CookedTeaAmount;
            }
            else if (details.HasFood && IsFinite(details.Dried) && IsFinite(details.Smoked) &&
                IsFinite(details.Salted) && IsFinite(details.Spoiled))
            {
                extra[0] = details.Dried;
                extra[1] = details.Smoked;
                extra[2] = details.Salted;
                extra[3] = details.Spoiled;
            }
        }

        private bool CanPlaceInCrate(ActiveBubble bubble, int instanceId, int crateId)
        {
            if (crateId <= 0) return true;
            if (!Database.Items.TryGetValue((uint)crateId, out var parent) || !IsItemInBubbleScope(parent, bubble))
                return false;
            // Keep the entire chain within the eight records understood by bootstrap.
            for (int depth = 1; depth < 8 && parent != null; depth++)
            {
                if (parent.ItemId == (uint)instanceId || parent.Placement == ItemPlacementKind.Tombstone) return false;
                if (parent.ParentItemId == 0) return true;
                if (!Database.Items.TryGetValue(parent.ParentItemId, out parent)) return false;
            }
            return false;
        }

        private bool HandleBubbleLeaderSpawnObject(ActiveBubble stateBubble, WorldClientSession leaderSess, SpawnObjectMsg sp, long wallNowMs)
        {
            if (sp == null)
                return false;
            if (sp.Kind != (byte)NetObjKind.Item || sp.InstanceId <= 0 || sp.PrefabIndex <= 0)
                return true;
            if (!CanPlaceInCrate(stateBubble, sp.InstanceId, sp.CrateId)) return false;
            if (Database.Items.TryGetValue((uint)sp.InstanceId, out var existing) &&
                (Math.Max(1u, sp.Revision) < existing.ItemRevision || Database.IsItemAnchoredToStoredVessel(existing)))
                return false;
            if (sp.IsSnapshot) return true;
            if (!IsFinite(sp.Pos) || !IsFinite(sp.Rot))
                return false;
            bool hasBoatIndex = sp.BoatIndex != 0 && sp.BoatIndex != ushort.MaxValue;
            if (sp.Frame == CoordFrame.Boat && !hasBoatIndex)
                return false;
            if (hasBoatIndex && !stateBubble.SimulatedBoatIndices.Contains(sp.BoatIndex))
                return false;
            WorldClientSession holderSess = null;
            if (sp.HolderNetId != 0u &&
                (!stateBubble.MemberNetIds.Contains(sp.HolderNetId) ||
                 !_sessionsByNetId.TryGetValue(sp.HolderNetId, out holderSess) ||
                 holderSess.Stage != PeerJoinStage.Playing ||
                 holderSess.Routing.BubbleId != stateBubble.BubbleId ||
                 holderSess.PlayerId == Guid.Empty))
                return false;

            uint iid = unchecked((uint)sp.InstanceId);
            if (existing != null)
            {
                if (existing.Placement == ItemPlacementKind.Tombstone)
                    return true;
                if (!IsItemInBubbleScope(existing, stateBubble))
                    return false;
            }

            if (iid < 0x80000000u && iid >= Database.NextItemId)
                Database.NextItemId = iid + 1u;

            ItemPlacementKind placement = ItemPlacementKind.WorldShore;
            Guid vesselId = Guid.Empty;
            uint parentItemId = 0u;
            Guid holderId = Guid.Empty;
            byte slotKey = 0;

            VesselRecord boundVessel = null;
            if (sp.InventorySlot >= 0 && sp.InventorySlot < 5 && holderSess != null)
            {
                placement = ItemPlacementKind.PlayerBelt;
                holderId = holderSess.PlayerId;
                slotKey = (byte)sp.InventorySlot;
            }
            else if (sp.CrateId > 0)
            {
                placement = ItemPlacementKind.Container;
                parentItemId = unchecked((uint)sp.CrateId);
                if (sp.Frame == CoordFrame.Boat && hasBoatIndex && Database.TryGetVesselByBoatIndex(sp.BoatIndex, out VesselRecord cVr))
                {
                    vesselId = cVr.VesselId;
                    boundVessel = cVr;
                }
            }
            else if (sp.Frame == CoordFrame.Boat && hasBoatIndex && Database.TryGetVesselByBoatIndex(sp.BoatIndex, out VesselRecord vr))
            {
                placement = ItemPlacementKind.VesselDeck;
                vesselId = vr.VesselId;
                boundVessel = vr;
            }

            // ItemSync wire poses for CoordFrame.Boat are hull-local (currentActualBoat), whereas
            // ItemRecord.LocalPos/LocalRot store canonical SaveableObject body-local coordinates.
            Vector3 storedPos = sp.Pos;
            Quaternion storedRot = WorldPortCatalog.NormalizeOrIdentity(sp.Rot);
            if (boundVessel != null && sp.Frame == CoordFrame.Boat && placement != ItemPlacementKind.PlayerBelt)
            {
                WorldPortCatalog.ConvertHullLocalToBodyLocal(
                    boundVessel.PrefabIndex, sp.Pos, sp.Rot, out storedPos, out storedRot);
            }

            ItemRecord rec = existing;
            if (rec == null)
            {
                rec = new ItemRecord { ItemId = iid, MissionIndex = sp.MissionIndex };
                Database.Items[iid] = rec;
                if (sp.StarterItem && boundVessel != null && boundVessel.OriginalOwnerPlayerId != Guid.Empty)
                {
                    rec.AccessMode = ItemAccessMode.Personal;
                    rec.OwnerPlayerId = boundVessel.OriginalOwnerPlayerId;
                    PublishOwnership(rec);
                }
                else if (sp.Purchased || sp.MissionIndex >= 0)
                {
                    Guid buyer = leaderSess.PlayerId;
                    if (sp.AuthorRequester != 0 && stateBubble.MemberNetIds.Contains(sp.AuthorRequester) &&
                        _sessionsByNetId.TryGetValue(sp.AuthorRequester, out WorldClientSession author))
                        buyer = author.PlayerId;
                    Economy.AssignPurchase(rec, buyer, sp.MissionIndex >= 0);
                    PublishOwnership(rec);
                }
            }

            string liveSceneKey = (placement != ItemPlacementKind.PlayerBelt &&
                                   placement != ItemPlacementKind.PlayerHand &&
                                   sp.CargoPort >= 0)
                ? VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + sp.CargoPort)
                : "";

            rec.PrefabIndex = sp.PrefabIndex;
            rec.Placement = placement;
            rec.VesselId = vesselId;
            rec.ParentItemId = parentItemId;
            rec.HolderPlayerId = holderId;
            rec.SlotKey = slotKey;
            rec.SceneKey = liveSceneKey;
            rec.LocalPos = storedPos;
            rec.LocalRot = storedRot;
            rec.Nailed = sp.Nailed;
            rec.Health = !IsFinite(sp.Health) ? 100f : sp.Health;
            rec.Amount = !IsFinite(sp.Amount) ? 1f : sp.Amount;
            rec.ItemRevision = Math.Max(1u, sp.Revision);
            rec.LastTickUtcMs = wallNowMs;
            if (placement == ItemPlacementKind.VesselDeck)
            {
                rec.LastConfirmedKind = SupportAnchorKind.Vessel;
                rec.LastConfirmedVesselId = vesselId;
                rec.LastConfirmedSceneKey = liveSceneKey;
                rec.LastConfirmedPos = storedPos;
                rec.LastConfirmedRot = storedRot;
            }
            else if (placement == ItemPlacementKind.WorldShore)
            {
                rec.LastConfirmedKind = SupportAnchorKind.Shore;
                rec.LastConfirmedVesselId = Guid.Empty;
                rec.LastConfirmedSceneKey = liveSceneKey;
                rec.LastConfirmedPos = storedPos;
                rec.LastConfirmedRot = storedRot;
            }
            if (sp.Extras != null && sp.Extras.Length > 0 && AreFloatsFinite(sp.Extras))
            {
                for (int i = 0; i < 5 && i < sp.Extras.Length; i++)
                    rec.ExtraValues[i] = sp.Extras[i];
            }
            SaveItemDetails(rec, sp.Details);

            if (rec.MissionIndex >= 0)
                _liveMissionCargoItemIds.Add(iid);
            else
                _liveMissionCargoItemIds.Remove(iid);
            return true;
        }

        private bool HandleBubbleLeaderDespawnObject(ActiveBubble stateBubble, DespawnObjectMsg dso)
        {
            if (dso == null)
                return false;
            if (dso.Kind != (byte)NetObjKind.Item || dso.InstanceId <= 0)
                return true;
            uint iid = unchecked((uint)dso.InstanceId);
            if (Database.Items.TryGetValue(iid, out ItemRecord rec) && rec != null)
            {
                if (!IsItemInBubbleScope(rec, stateBubble))
                    return false;
                rec.Placement = ItemPlacementKind.Tombstone;
                rec.TombstoneReason = "BubbleDespawn";
                rec.LifecycleRevision++;
            }
            _liveMissionCargoItemIds.Remove(iid);
            return true;
        }

        private bool HandleBubbleLeaderItemState(ActiveBubble stateBubble, WorldClientSession leaderSess, ItemStateMsg st, long wallNowMs)
        {
            if (st == null || st.InstanceId <= 0 || st.PrefabIndex <= 0)
                return false;
            if (!IsFinite(st.Pos) || !IsFinite(st.Rot) || !IsFinite(st.Vel))
                return false;
            bool hasBoatIndex = st.BoatIndex != 0 && st.BoatIndex != ushort.MaxValue;
            if (st.Frame == CoordFrame.Boat && !hasBoatIndex)
                return false;
            if (hasBoatIndex && !stateBubble.SimulatedBoatIndices.Contains(st.BoatIndex))
                return false;
            WorldClientSession holderSess = null;
            if (st.HolderNetId != 0u &&
                (!stateBubble.MemberNetIds.Contains(st.HolderNetId) ||
                 !_sessionsByNetId.TryGetValue(st.HolderNetId, out holderSess) ||
                 holderSess.Stage != PeerJoinStage.Playing ||
                 holderSess.Routing.BubbleId != stateBubble.BubbleId ||
                 holderSess.PlayerId == Guid.Empty))
                return false;

            uint iid = unchecked((uint)st.InstanceId);
            if (!CanPlaceInCrate(stateBubble, st.InstanceId, st.CrateId)) return false;
            if (!Database.Items.TryGetValue(iid, out ItemRecord rec) || rec == null)
                return true;
            if (rec.Placement == ItemPlacementKind.Tombstone || Math.Max(1u, st.Revision) < rec.ItemRevision)
                return false;
            if (!IsItemInBubbleScope(rec, stateBubble))
                return false;
            if (!st.Sold)
                return true;

            VesselRecord vr = null;
            if (st.Frame == CoordFrame.Boat && hasBoatIndex)
                Database.TryGetVesselByBoatIndex(st.BoatIndex, out vr);

            rec.PrefabIndex = st.PrefabIndex;
            rec.Nailed = st.Nailed;
            if (IsFinite(st.Health)) rec.Health = st.Health;
            if (IsFinite(st.Amount)) rec.Amount = st.Amount;
            rec.ItemRevision = Math.Max(rec.ItemRevision, Math.Max(1u, st.Revision));
            rec.LastTickUtcMs = wallNowMs;
            if (st.Extras != null && st.Extras.Length > 0 && AreFloatsFinite(st.Extras))
            {
                for (int i = 0; i < 5 && i < st.Extras.Length; i++)
                    rec.ExtraValues[i] = st.Extras[i];
            }
            SaveItemDetails(rec, st.Details);

            // Convert hull-local wire poses (CoordFrame.Boat) to canonical body-local coordinates
            // before persisting into ItemRecord.
            Vector3 boatBodyPos = st.Pos;
            Quaternion boatBodyRot = WorldPortCatalog.NormalizeOrIdentity(st.Rot);
            if (vr != null && st.Frame == CoordFrame.Boat)
            {
                WorldPortCatalog.ConvertHullLocalToBodyLocal(
                    vr.PrefabIndex, st.Pos, st.Rot, out boatBodyPos, out boatBodyRot);
            }

            string cargoSceneKey = st.CargoPort >= 0 ? VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + st.CargoPort) : "";

            if (holderSess != null)
            {
                rec.Placement = ItemPlacementKind.PlayerHand;
                rec.HolderPlayerId = holderSess.PlayerId;
                rec.VesselId = vr != null ? vr.VesselId : Guid.Empty;
                rec.ParentItemId = 0u;
                rec.SlotKey = 0;
                rec.SceneKey = "";
            }
            else if (st.InventorySlot >= 0 && st.InventorySlot < 5)
            {
                Guid beltHolderId = (rec.Placement == ItemPlacementKind.PlayerBelt || rec.Placement == ItemPlacementKind.PlayerHand)
                    ? rec.HolderPlayerId
                    : Guid.Empty;
                if (beltHolderId == Guid.Empty && stateBubble.MemberNetIds.Count == 1)
                    beltHolderId = leaderSess.PlayerId;
                if (beltHolderId != Guid.Empty &&
                    _onlineSessionByPlayerId.TryGetValue(beltHolderId, out uint bsId) &&
                    _sessionsById.TryGetValue(bsId, out WorldClientSession bs) &&
                    bs.Stage == PeerJoinStage.Playing &&
                    bs.Routing.BubbleId == stateBubble.BubbleId)
                {
                    rec.Placement = ItemPlacementKind.PlayerBelt;
                    rec.HolderPlayerId = beltHolderId;
                    rec.SlotKey = (byte)st.InventorySlot;
                    rec.ParentItemId = 0u;
                    rec.VesselId = Guid.Empty;
                    rec.SceneKey = "";
                    rec.LocalPos = st.Pos;
                    rec.LocalRot = st.Rot;
                }
                else if (vr != null)
                {
                    rec.Placement = ItemPlacementKind.VesselDeck;
                    rec.VesselId = vr.VesselId;
                    rec.ParentItemId = 0u;
                    rec.HolderPlayerId = Guid.Empty;
                    rec.SlotKey = 0;
                    rec.SceneKey = cargoSceneKey;
                    rec.LocalPos = boatBodyPos;
                    rec.LocalRot = boatBodyRot;
                    rec.LastConfirmedKind = SupportAnchorKind.Vessel;
                    rec.LastConfirmedVesselId = vr.VesselId;
                    rec.LastConfirmedSceneKey = cargoSceneKey;
                    rec.LastConfirmedPos = boatBodyPos;
                    rec.LastConfirmedRot = boatBodyRot;
                }
            }
            else if (st.CrateId > 0)
            {
                rec.Placement = ItemPlacementKind.Container;
                rec.ParentItemId = unchecked((uint)st.CrateId);
                rec.HolderPlayerId = Guid.Empty;
                rec.SlotKey = 0;
                rec.VesselId = vr != null ? vr.VesselId : Guid.Empty;
                rec.SceneKey = cargoSceneKey;
                rec.LocalPos = vr != null ? boatBodyPos : st.Pos;
                rec.LocalRot = vr != null ? boatBodyRot : WorldPortCatalog.NormalizeOrIdentity(st.Rot);
            }
            else if (vr != null)
            {
                rec.Placement = ItemPlacementKind.VesselDeck;
                rec.VesselId = vr.VesselId;
                rec.ParentItemId = 0u;
                rec.HolderPlayerId = Guid.Empty;
                rec.SlotKey = 0;
                rec.SceneKey = cargoSceneKey;
                rec.LocalPos = boatBodyPos;
                rec.LocalRot = boatBodyRot;
                rec.LastConfirmedKind = SupportAnchorKind.Vessel;
                rec.LastConfirmedVesselId = vr.VesselId;
                rec.LastConfirmedSceneKey = cargoSceneKey;
                rec.LastConfirmedPos = boatBodyPos;
                rec.LastConfirmedRot = boatBodyRot;
            }
            else
            {
                rec.Placement = ItemPlacementKind.WorldShore;
                rec.VesselId = Guid.Empty;
                rec.ParentItemId = 0u;
                rec.HolderPlayerId = Guid.Empty;
                rec.SlotKey = 0;
                rec.SceneKey = cargoSceneKey;
                rec.LocalPos = st.Pos;
                rec.LocalRot = st.Rot;
                rec.LastConfirmedKind = SupportAnchorKind.Shore;
                rec.LastConfirmedVesselId = Guid.Empty;
                rec.LastConfirmedSceneKey = cargoSceneKey;
                rec.LastConfirmedPos = st.Pos;
                rec.LastConfirmedRot = st.Rot;
            }
            return true;
        }

        private static bool HasNonWorldSceneMetadata(string sceneKey)
        {
            if (string.IsNullOrEmpty(sceneKey))
                return false;
            return sceneKey.IndexOf("parent:", StringComparison.Ordinal) >= 0 ||
                   sceneKey.IndexOf("inv:", StringComparison.Ordinal) >= 0;
        }

        private static bool TryExtractCargoInventorySlot(string sceneKey, out int invSlot)
        {
            invSlot = -1;
            if (string.IsNullOrEmpty(sceneKey))
                return false;
            int idx = sceneKey.IndexOf("inv:", StringComparison.Ordinal);
            if (idx < 0)
                return false;
            int start = idx + 4;
            int end = start;
            while (end < sceneKey.Length && sceneKey[end] >= '0' && sceneKey[end] <= '9')
                end++;
            return end > start && int.TryParse(sceneKey.Substring(start, end - start), out invSlot);
        }

        private bool HandleBubbleLeaderItemExtra(ActiveBubble stateBubble, ItemExtraStateMsg extra)
        {
            if (extra == null || extra.InstanceId <= 0 || !AreFloatsFinite(extra.Values))
                return false;
            uint iid = unchecked((uint)extra.InstanceId);
            if (!Database.Items.TryGetValue(iid, out ItemRecord rec) || rec == null)
                return true;
            if (rec.Placement == ItemPlacementKind.Tombstone)
                return false;
            if (!IsItemInBubbleScope(rec, stateBubble))
                return false;
            if (extra.Values != null && extra.Values.Length > 0)
            {
                if (rec.ExtraValues == null || rec.ExtraValues.Length < 5)
                    rec.ExtraValues = new float[5];
                for (int i = 0; i < 5 && i < extra.Values.Length; i++)
                    rec.ExtraValues[i] = extra.Values[i];
            }
            return true;
        }

        private bool HasMissionCargoOnVessel(Guid vesselId)
        {
            if (vesselId == Guid.Empty) return false;
            foreach (var cr in Database.Contracts.Values)
            {
                if (cr?.CargoItemIds == null) continue;
                for (int i = 0; i < cr.CargoItemIds.Count; i++)
                {
                    if (Database.Items.TryGetValue(cr.CargoItemIds[i], out ItemRecord item) &&
                        Database.IsItemAttachedToVessel(item, vesselId))
                    {
                        return true;
                    }
                }
            }
            foreach (uint mid in _liveMissionCargoItemIds)
            {
                if (Database.Items.TryGetValue(mid, out ItemRecord item) &&
                    Database.IsItemAttachedToVessel(item, vesselId))
                {
                    return true;
                }
            }
            return false;
        }

        private void HandleVesselPurchaseOrHouseRequest(WorldClientSession session, VesselPurchaseOrHouseRequestMsg req, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null || session.PlayerId == Guid.Empty)
                return;

            if (WorldPortCatalog.IsHouseSceneIndex(req.SceneIndex))
            {
                int price = Math.Max(5000, req.ExpectedPrice);
                if (!Economy.PurchaseExclusiveHouse(session.PlayerId, req.SceneIndex, price, wallNowMs, out string houseErr))
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindHouseOwnershipSync,
                        RequestId = req.ClientRequestId,
                        Succeeded = false,
                        ErrorReason = houseErr,
                        BoatIndex = req.SceneIndex,
                    });
                    return;
                }

                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord buyerPr))
                    BroadcastWalletStateForCrewId(buyerPr.CrewId);
                SendPersonalWalletSnapshot(session);
                BroadcastCrewRosterToAllPlaying();
                BroadcastHouseOwnershipSyncToAll(req.ClientRequestId, session.SessionId, req.SceneIndex);
                EmitLog("[Economy] Player \"" + SanitizeForLog(session.PlayerName) + "\" purchased house #" + req.SceneIndex + " for " + price + " Gold.");
                return;
            }

            if (!WorldPortCatalog.IsPurchasableShipSceneIndex(req.SceneIndex) || !IsReasonablePos(req.SpawnPos) || !IsFinite(req.SpawnRot))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Unsupported vessel scene index.",
                    BoatIndex = req.SceneIndex,
                });
                return;
            }

            int shipPrice = WorldPortCatalog.GetShipGoldPrice(req.SceneIndex, req.ExpectedPrice);
            ushort cloneBoatIdx = Database.AllocateClonedBoatIndex();
            if (cloneBoatIdx < WorldDatabase.FirstClonedBoatIndex)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Maximum cloned vessel capacity reached.",
                    BoatIndex = req.SceneIndex,
                });
                return;
            }
            Vector3 clampedSpawnPos = new Vector3(
                req.SpawnPos.x,
                Math.Max(-5f, Math.Min(25f, req.SpawnPos.y)),
                req.SpawnPos.z);
            Quaternion normSpawnRot = req.SpawnRot.normalized;
            float qSq = normSpawnRot.x * normSpawnRot.x + normSpawnRot.y * normSpawnRot.y + normSpawnRot.z * normSpawnRot.z + normSpawnRot.w * normSpawnRot.w;
            if (!IsFinite(normSpawnRot) || qSq < 0.01f)
                normSpawnRot = Quaternion.identity;
            Vector3 berthPos = Database.FindClearBerthNear(clampedSpawnPos);
            if (!Economy.PurchaseCloneVessel(
                session.PlayerId,
                req.SceneIndex,
                cloneBoatIdx,
                shipPrice,
                berthPos,
                normSpawnRot,
                wallNowMs,
                out VesselRecord spawnedVr,
                out string shipErr))
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = shipErr,
                    BoatIndex = req.SceneIndex,
                });
                return;
            }

            VesselManifestDto manifest = BuildVesselManifest(spawnedVr);
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    RequestId = s.SessionId == session.SessionId ? req.ClientRequestId : 0u,
                    Succeeded = true,
                    BoatIndex = spawnedVr.BoatIndex,
                    VesselId = spawnedVr.VesselId,
                    OwnerCrewId = spawnedVr.OwnerCrewId,
                    Manifest = manifest,
                });
            }

            StepClustering(logicNowMs, forceRun: true);
            BroadcastWalletStateForCrewId(spawnedVr.OwnerCrewId);
            SendPersonalWalletSnapshot(session);
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[Economy] Player \"" + SanitizeForLog(session.PlayerName) + "\" purchased " +
                WorldPortCatalog.DescribeHull(spawnedVr.PrefabIndex) + " clone #" + spawnedVr.BoatIndex + " for " + shipPrice + " Gold.");
        }

        private void ApplyPlayerShoreRecovery(PlayerRecord pr, WorldClientSession session, PortCatalogEntry port, Vector3 portShorePos, long logicNowMs)
        {
            pr.SupportKind = SupportAnchorKind.Shore;
            pr.SupportVesselId = Guid.Empty;
            pr.SupportBoatIndex = 0;
            pr.SupportSceneKey = port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh";
            pr.SupportPos = portShorePos;
            pr.LastVisitedPort = (short)port.PortIndex;
            session.AboardBoatIndex = 0;
            session.Routing.RealPos = portShorePos;
            session.PendingTeleportGuardUntilMs = logicNowMs + 2500L;
            session.PendingTeleportTargetPos = portShorePos;
            session.PendingTeleportTargetBoatIndex = 0;
            if (session.NetId != 0u)
                Clusterer.ResetPlayerBubbleAffinity(session.NetId);
        }

        private void HandleRecoverVesselRequest(WorldClientSession session, RecoverVesselRequestMsg req, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null)
                return;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                return;

            PortCatalogEntry port;
            if (!WorldPortCatalog.TryGetPort(req.DestinationPortIndex, out port) &&
                !WorldPortCatalog.FindNearestPort(session.Routing.RealPos, out port, out _))
            {
                port = WorldPortCatalog.Ports[0];
            }

            Vector3 portShorePos = new Vector3(port.X, 1.5f, port.Z);
            if (req.Mode != RecoverVesselRequestMsg.ModePlayerAndVessel || req.BoatIndex == 0)
            {
                ApplyPlayerShoreRecovery(pr, session, port, portShorePos, logicNowMs);
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = true,
                    BoatIndex = 0,
                    RealPos = portShorePos,
                });
                return;
            }

            if (!Database.TryGetVesselByBoatIndex(req.BoatIndex, out VesselRecord vr) || vr == null || vr.IsStored)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Vessel not found for recovery.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            bool crewMatch = vr.OwnerCrewId != Guid.Empty
                ? vr.OwnerCrewId == pr.CrewId && (Config.IsSingleCrewMode || vr.AllowsControls(pr.PlayerId))
                : Config.IsSingleCrewMode;
            if (!crewMatch)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "You cannot recover another crew's vessel.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            WorldClientSession blockingOther = FindSessionAboardBoat(vr.BoatIndex, vr.VesselId, session.SessionId);
            if (blockingOther != null)
            {
                ApplyPlayerShoreRecovery(pr, session, port, portShorePos, logicNowMs);
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = req.ClientRequestId,
                    Succeeded = false,
                    ErrorReason = "Recovered player; left boat with \"" + SanitizeForLog(blockingOther.PlayerName, 40) + "\" aboard.",
                    BoatIndex = req.BoatIndex,
                });
                return;
            }

            ApplyPlayerShoreRecovery(pr, session, port, portShorePos, logicNowMs);
            InvalidateRefitLeasesForBoat(vr.BoatIndex);
            _lastFarStateTickByBoat.Remove(vr.BoatIndex);

            vr.Moorings.Clear();
            foreach (VesselRecord otherV in Database.Vessels.Values)
            {
                if (otherV?.Moorings == null || otherV.Moorings.Count == 0) continue;
                for (int m = otherV.Moorings.Count - 1; m >= 0; m--)
                {
                    MooringLinkDto link = otherV.Moorings[m];
                    if (link != null && link.IsVesselTarget && link.TargetBoatIndex == vr.BoatIndex)
                        otherV.Moorings.RemoveAt(m);
                }
            }
            Handovers.CancelBoat(vr.BoatIndex);
            Clusterer.ResetVesselBubbleAffinity(vr.BoatIndex);
            foreach (ActiveBubble bubble in Clusterer.CurrentBubbles.Values)
                bubble?.SimulatedBoatIndices.Remove(vr.BoatIndex);

            vr.AnchorSet = true;
            vr.AnchorHeld = true;
            vr.AnchorLength = 12f;
            vr.LinearVel = default(Vector3);
            vr.AngularVel = default(Vector3);
            vr.WaterLevel = 0f;
            vr.NeedsInitialDockMooring = false;
            vr.SimState = VesselSimState.Parked;
            vr.AssignedBubbleId = 0u;
            vr.Generation++;
            vr.SuppressPoseUpdatesUntilLogicMs = logicNowMs + 3000L;

            float safeY = IsFinite(vr.RealPos.y)
                ? Math.Max(-1f, Math.Min(2f, vr.RealPos.y))
                : 0f;
            vr.RealPos = Database.FindClearBerthNear(new Vector3(port.X, safeY, port.Z));
            Vector3 fwd = vr.Rot * new Vector3(0f, 0f, 1f);
            fwd.y = 0f;
            if (fwd.sqrMagnitude > 1e-4f)
            {
                float halfYaw = (float)Math.Atan2(fwd.x, fwd.z) * 0.5f;
                vr.Rot = new Quaternion(0f, (float)Math.Sin(halfYaw), 0f, (float)Math.Cos(halfYaw));
            }
            else
            {
                vr.Rot = Quaternion.identity;
            }

            VesselManifestDto manifest = BuildVesselManifest(vr);
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                    RequestId = s.SessionId == session.SessionId ? req.ClientRequestId : 0u,
                    Succeeded = true,
                    BoatIndex = vr.BoatIndex,
                    VesselId = vr.VesselId,
                    RealPos = vr.RealPos,
                    Rot = vr.Rot,
                    OwnerCrewId = vr.OwnerCrewId,
                    Manifest = manifest,
                });
            }
            StepClustering(logicNowMs, forceRun: true);
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[World] Recovered player \"" + SanitizeForLog(session.PlayerName) + "\" and vessel #" + vr.BoatIndex +
                " to " + port.Name + ".");
        }

        private void HandleOnsenSleepRequest(WorldClientSession session, SleepRequestMsg req)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null || req.Baseline)
                return;
            if (req.Phase != SleepPhase.Awake || req.Address == null || req.Address.Source != SleepSource.Onsen)
                return;
            string path = req.Address.Path ?? "";
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || req.RequestId == 0u)
                return;

            bool newRequest = session.LastOnsenRequestId == 0u ||
                unchecked((int)(req.RequestId - session.LastOnsenRequestId)) > 0;
            if (newRequest)
                session.LastOnsenRequestId = req.RequestId;
            bool unlockedHere = newRequest &&
                Economy.RecordOnsenUnlock(session.PlayerId, path, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (unlockedHere)
                _unlockedOnsenPaths.Add(path);
            else if (!_unlockedOnsenPaths.Contains(path))
                return;

            var reply = new SleepStateMsg
            {
                Revision = 1,
                CycleActor = session.NetId,
                CycleId = req.RequestId,
                Phase = SleepPhase.Awake,
                Requester = session.NetId,
                RequestId = req.RequestId,
                Reply = SleepReply.Applied,
                EntranceCommitted = true,
                Entrance = new SleepAddress
                {
                    Source = SleepSource.Onsen,
                    Path = path,
                    InstanceId = req.Address.InstanceId,
                    PrefabIndex = req.Address.PrefabIndex,
                    Timeskip = req.Address.Timeskip,
                },
            };
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage == PeerJoinStage.Playing && (unlockedHere || s == session))
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, reply);
            }
        }

        private void LoadUnlockedOnsenSidecar()
        {
            _unlockedOnsenPaths.Clear();
            if (!Database.Sidecars.TryGetValue(OnsenSidecarKey, out byte[] bytes) || bytes == null || bytes.Length < 4)
                return;
            try
            {
                using (var ms = new MemoryStream(bytes, writable: false))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    int count = br.ReadInt32();
                    if (count < 0 || count > 64) return;
                    for (int i = 0; i < count; i++)
                    {
                        string path = br.ReadString();
                        if (!string.IsNullOrWhiteSpace(path) && path.Length <= 1024)
                            _unlockedOnsenPaths.Add(path);
                    }
                }
            }
            catch { }
        }

        private void SaveUnlockedOnsenSidecar()
        {
            var sorted = new List<string>(_unlockedOnsenPaths);
            sorted.Sort(StringComparer.Ordinal);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                    bw.Write(sorted[i] ?? "");
                bw.Flush();
                Database.Sidecars[OnsenSidecarKey] = ms.ToArray();
            }
        }

        private void ReplayUnlockedOnsenToSession(WorldClientSession session)
        {
            if (session == null || _unlockedOnsenPaths.Count == 0)
                return;
            foreach (string path in _unlockedOnsenPaths)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SleepStateMsg
                {
                    Revision = 1,
                    CycleActor = 1u,
                    CycleId = 1u,
                    Phase = SleepPhase.Awake,
                    Requester = 0u,
                    RequestId = 0u,
                    Reply = SleepReply.Applied,
                    EntranceCommitted = true,
                    Entrance = new SleepAddress
                    {
                        Source = SleepSource.Onsen,
                        Path = path,
                    },
                });
            }
        }

        private float UpdateServerSleepState(
            out bool anyTavernOrHouse,
            out bool allTimeskip,
            out bool allRested,
            out bool allMorningWindow,
            out bool stateChanged)
            => UpdateServerSleepState(CurrentLogicMs(), out anyTavernOrHouse, out allTimeskip, out allRested, out allMorningWindow, out stateChanged);

        private float UpdateServerSleepState(
            long logicNowMs,
            out bool anyTavernOrHouse,
            out bool allTimeskip,
            out bool allRested,
            out bool allMorningWindow,
            out bool stateChanged)
        {
            anyTavernOrHouse = false;
            allTimeskip = true;
            allRested = true;
            allMorningWindow = true;
            stateChanged = false;

            int playing = 0;
            int sleepingCount = 0;
            int afkCount = 0;
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                playing++;
                if (s.LastSleepPresenceMs > 0L && logicNowMs - s.LastSleepPresenceMs > 12000L && s.SleepPresenceFlags != 0)
                {
                    s.SleepPresenceFlags = 0;
                    stateChanged = true;
                }
                byte flags = s.SleepPresenceFlags;
                bool sleeping = (flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0;
                if (s.PlayerId != Guid.Empty && Database.Players.TryGetValue(s.PlayerId, out PlayerRecord spr) && spr != null)
                    spr.IsSleeping = sleeping;
                if (sleeping)
                {
                    sleepingCount++;
                    anyTavernOrHouse |= (flags & SleepPresenceMsg.Tavern) != 0;
                    allTimeskip &= (flags & SleepPresenceMsg.Timeskip) != 0;
                    allRested &= (flags & SleepPresenceMsg.Rested) != 0;
                    allMorningWindow &= (flags & SleepPresenceMsg.MorningWindow) != 0;
                }
                else if ((flags & SleepPresenceMsg.Afk) != 0)
                {
                    afkCount++;
                    allTimeskip &= (flags & SleepPresenceMsg.Timeskip) != 0;
                }
            }

            int eligibleCount = Math.Max(0, playing - afkCount);
            if (sleepingCount == 0)
            {
                allTimeskip = false;
                allRested = false;
                allMorningWindow = false;
            }

            bool prevWarp = _serverSleepWarpActive;
            float nextMult = 1f;
            bool eligibleAllSleeping = Config.AllowAllOnlineSleepFastForward &&
                                       !_paused &&
                                       eligibleCount > 0 &&
                                       sleepingCount > 0 &&
                                       sleepingCount >= eligibleCount;

            if (!eligibleAllSleeping)
            {
                if (_serverSleepWarpActive)
                {
                    _serverSleepWarpActive = false;
                    _warpAllTimeskip = false;
                    _warpTavern = false;
                    _warpTavernStartGameHours = -1.0;
                    _warpSleptGameHours = 0.0;
                    _warpTavernMorningReachedPeers.Clear();
                    stateChanged = true;
                }
            }
            else
            {
                if (!_serverSleepWarpActive)
                {
                    if (!(allRested && !allTimeskip))
                    {
                        _serverSleepWarpActive = true;
                        _warpSleptGameHours = 0.0;
                        _warpTavernMorningReachedPeers.Clear();
                        _warpAllTimeskip = allTimeskip;
                        bool nextTavern = anyTavernOrHouse && allTimeskip;
                        _warpTavern = nextTavern;
                        _warpTavernStartGameHours = nextTavern ? 0.0 : -1.0;
                        stateChanged = true;
                    }
                }
                if (_serverSleepWarpActive)
                {
                    nextMult = allTimeskip ? 18f : 9f;
                    _warpAllTimeskip = allTimeskip;
                    bool nextTavern = anyTavernOrHouse && allTimeskip;
                    if (nextTavern && !_warpTavern)
                    {
                        _warpTavernStartGameHours = _warpSleptGameHours;
                        _warpTavernMorningReachedPeers.Clear();
                    }
                    else if (!nextTavern)
                    {
                        _warpTavernStartGameHours = -1.0;
                        _warpTavernMorningReachedPeers.Clear();
                    }
                    _warpTavern = nextTavern;
                }
            }

            byte nextSleepingByte = (byte)Math.Min(255, sleepingCount);
            byte nextEligibleByte = (byte)Math.Min(255, eligibleCount);
            byte nextAfkByte = (byte)Math.Min(255, afkCount);
            if (_clockSleepingCount != nextSleepingByte ||
                _clockEligibleCount != nextEligibleByte ||
                _clockAfkCount != nextAfkByte ||
                prevWarp != _serverSleepWarpActive ||
                Math.Abs(_clockWarpMultiplier - nextMult) > 0.01f)
            {
                stateChanged = true;
            }

            _clockSleepingCount = nextSleepingByte;
            _clockEligibleCount = nextEligibleByte;
            _clockAfkCount = nextAfkByte;
            _clockWarpMultiplier = nextMult;
            return nextMult;
        }

        private static float ComputeLocalSolarHour(float globalTimeOfDay, float realX)
        {
            float t = (globalTimeOfDay + (realX / (9000f * 15f))) % 24f;
            if (t < 0f) t += 24f;
            return t;
        }

        private bool UpdateAndCheckTavernMorningReady()
        {
            int sleepingTavernPeers = 0;
            bool anyExplicitTavernFlag = false;
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                byte flags = s.SleepPresenceFlags;
                if ((flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0 &&
                    (flags & SleepPresenceMsg.Tavern) != 0)
                {
                    anyExplicitTavernFlag = true;
                    break;
                }
            }

            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                byte flags = s.SleepPresenceFlags;
                if ((flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) == 0)
                    continue;
                if (anyExplicitTavernFlag && (flags & SleepPresenceMsg.Tavern) == 0)
                    continue;

                sleepingTavernPeers++;
                float localTime = ComputeLocalSolarHour(Database.TimeOfDay, s.Routing.RealPos.x);
                bool inMorningBand = (localTime >= 6.84f && localTime <= 7.8f) ||
                                     (flags & SleepPresenceMsg.MorningWindow) != 0;
                double tavernElapsedHours = _warpTavernStartGameHours >= 0.0
                    ? (_warpSleptGameHours - _warpTavernStartGameHours)
                    : _warpSleptGameHours;
                if (inMorningBand && tavernElapsedHours >= 3.3)
                    _warpTavernMorningReachedPeers.Add(s.NetId);
            }

            if (sleepingTavernPeers == 0)
                return false;

            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                byte flags = s.SleepPresenceFlags;
                if ((flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) == 0)
                    continue;
                if (anyExplicitTavernFlag && (flags & SleepPresenceMsg.Tavern) == 0)
                    continue;
                if (!_warpTavernMorningReachedPeers.Contains(s.NetId))
                    return false;
            }
            return true;
        }

        private void CheckServerSleepWarpCompletion(
            long logicNowMs,
            float prevTimeOfDay,
            bool allRested,
            bool allMorningWindow,
            ref bool stateChanged)
        {
            if (!_serverSleepWarpActive)
                return;

            _ = prevTimeOfDay;
            _ = allMorningWindow;
            bool done;
            if (_warpTavern)
            {
                double tavernElapsedHours = _warpTavernStartGameHours >= 0.0
                    ? (_warpSleptGameHours - _warpTavernStartGameHours)
                    : _warpSleptGameHours;
                done = UpdateAndCheckTavernMorningReady() || tavernElapsedHours >= 21.5;
            }
            else if (_warpAllTimeskip)
                done = _warpSleptGameHours >= 4.5;
            else
                done = _warpSleptGameHours >= 4.5 || (allRested && _warpSleptGameHours >= 2.0);

            if (!done)
                return;

            string reason = _warpTavern ? "morning" : (allRested ? "crew rested" : "slept long enough");
            _serverSleepWarpActive = false;
            _warpAllTimeskip = false;
            _warpTavern = false;
            _warpTavernStartGameHours = -1.0;
            _clockWarpMultiplier = 1f;
            _warpSleptGameHours = 0.0;
            _warpTavernMorningReachedPeers.Clear();
            _clockSleepingCount = 0;
            _sleepWarpCooldownUntilLogicMs = logicNowMs + 1500L;
            stateChanged = true;

            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                if ((s.SleepPresenceFlags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0)
                {
                    s.SleepPresenceFlags = 0;
                    if (s.PlayerId != Guid.Empty && Database.Players.TryGetValue(s.PlayerId, out PlayerRecord spr) && spr != null)
                        spr.IsSleeping = false;
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new GameplayNoticeMsg
                    {
                        Kind = GameplayNoticeKind.SleepEnded,
                        ActorNetId = 0u,
                        Detail = reason,
                    });
                }
            }
        }

        private WorldClockStateMsg BuildWorldClockStateMsg(long logicNowMs) => new WorldClockStateMsg
        {
            ServerLogicClockMs = Math.Max(0L, logicNowMs),
            GameDay = Math.Max(0, Database.GameDay),
            GlobalTimeOfDay = Math.Max(0f, Math.Min(23.9999f, Database.TimeOfDay)),
            TimeScale = _clockWarpMultiplier,
            WarpActive = _serverSleepWarpActive,
            SleepingCount = _clockSleepingCount,
            EligibleCount = _clockEligibleCount,
            AfkCount = _clockAfkCount,
        };

        private void SendWorldClockStateToSession(WorldClientSession session, long logicNowMs)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing)
                return;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                BuildWorldClockStateMsg(logicNowMs));
        }

        private void BroadcastWorldClockState(long logicNowMs)
        {
            WorldClockStateMsg msg = BuildWorldClockStateMsg(logicNowMs);
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage == PeerJoinStage.Playing)
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
            }
        }

        private void BroadcastHouseOwnershipSyncToAll(uint requestId, uint requesterSessionId, ushort focusSceneIdx = 0)
        {
            int count = Database.OwnedHouses.Count;
            var scenes = new ushort[count];
            var owners = new Guid[count];
            int idx = 0;
            foreach (var kv in Database.OwnedHouses)
            {
                scenes[idx] = kv.Key;
                owners[idx] = kv.Value;
                idx++;
            }
            Guid focusOwner = focusSceneIdx != 0 && Database.OwnedHouses.TryGetValue(focusSceneIdx, out Guid fo) ? fo : Guid.Empty;
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindHouseOwnershipSync,
                    RequestId = s.SessionId == requesterSessionId ? requestId : 0u,
                    Succeeded = true,
                    BoatIndex = focusSceneIdx,
                    OwnerCrewId = focusOwner,
                    HouseSceneIndices = scenes,
                    HouseOwnerCrewIds = owners,
                });
            }
        }

        private void RecordRecentShopTaken(ShopTakenMsg msg, long logicNowMs)
        {
            PruneRecentShopTaken(logicNowMs);
            for (int i = 0; i < _recentShopTaken.Count; i++)
            {
                RecentShopTakenEntry existing = _recentShopTaken[i];
                if (existing.PrefabIndex == msg.PrefabIndex && (existing.Pos - msg.Pos).sqrMagnitude < 0.01f)
                {
                    existing.ExpiresAtLogicMs = logicNowMs + ShopTakenMsg.RespawnMs;
                    _recentShopTaken[i] = existing;
                    return;
                }
            }
            if (_recentShopTaken.Count >= 256)
                _recentShopTaken.RemoveAt(0);
            _recentShopTaken.Add(new RecentShopTakenEntry
            {
                ExpiresAtLogicMs = logicNowMs + ShopTakenMsg.RespawnMs,
                PrefabIndex = msg.PrefabIndex,
                Pos = msg.Pos,
            });
        }

        private void PruneRecentShopTaken(long logicNowMs)
        {
            for (int i = _recentShopTaken.Count - 1; i >= 0; i--)
            {
                if (logicNowMs >= _recentShopTaken[i].ExpiresAtLogicMs)
                    _recentShopTaken.RemoveAt(i);
            }
        }

        private void ReplayRecentShopTakenToSession(WorldClientSession session, long logicNowMs)
        {
            if (session == null || _recentShopTaken.Count == 0) return;
            PruneRecentShopTaken(logicNowMs);
            Vector3 playerPos = session.Routing.RealPos;
            for (int i = 0; i < _recentShopTaken.Count; i++)
            {
                RecentShopTakenEntry entry = _recentShopTaken[i];
                if ((entry.Pos - playerPos).sqrMagnitude > 3000f * 3000f) continue;
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ShopTakenMsg
                {
                    PrefabIndex = entry.PrefabIndex,
                    Pos = entry.Pos,
                    RemainingMs = (int)(entry.ExpiresAtLogicMs - logicNowMs),
                });
            }
        }

        private void ReplayBubbleWorldState(WorldClientSession session, long logicNowMs)
        {
            ReplayRecentShopTakenToSession(session, logicNowMs);
            foreach (var door in _houseDoorStates)
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    new HouseDoorMsg { Door = door.Key, Open = door.Value });

            double nowHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            foreach (var spot in _forageRespawnHours)
            {
                if (spot.Value <= nowHours) continue;
                float remaining = double.IsPositiveInfinity(spot.Value) ? -999f : (float)(spot.Value - nowHours);
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    new ForageTakenMsg { Spawner = spot.Key, Cooldown = remaining });
            }
        }

        private void HandleMissionReward(WorldClientSession session, MissionRewardMsg reward, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord actor) ||
                !Database.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                return;

            var crewIds = new List<Guid>();
            var recipients = new List<WorldClientSession>();
            foreach (Guid playerId in crew.MemberPlayerIds)
            {
                if (playerId == actor.PlayerId ||
                    !_onlineSessionByPlayerId.TryGetValue(playerId, out uint sessionId) ||
                    !_sessionsById.TryGetValue(sessionId, out WorldClientSession teammate) ||
                    teammate.Stage != PeerJoinStage.Playing)
                    continue;
                crewIds.Add(playerId);
                recipients.Add(teammate);
            }

            int total = reward.Amount;
            if (!Economy.CreditCrewMissionReward(actor.PlayerId, reward.Region, total, crewIds, wallNowMs,
                out int each, out int actorAmount, out bool shared))
                return;

            SendPersonalWalletSnapshot(session);
            if (shared)
            {
                foreach (var teammate in recipients)
                    SendPersonalWalletSnapshot(teammate);
                return;
            }
            if (actorAmount != total)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    new MissionRewardMsg { Region = reward.Region, Amount = actorAmount, LocalDelivery = true });
            }

            reward.Amount = each;
            reward.ExpectedReward = WalletShare.Each(reward.ExpectedReward, recipients.Count + 1);
            reward.LocalDelivery = false;
            foreach (var teammate in recipients)
            {
                SendPersonalWalletSnapshot(teammate);
                _transport.SendToPeer(teammate.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, reward);
            }
        }

        // Each bubble sees a different point in time. Only apply slots that this sender
        // actually changed, and reject competing edits to the same slot atomically.
        internal static bool TryMergeJournal(IList<MissionEntry> current, CrewMissionRequestMsg req,
            out MissionEntry[] merged, out bool refresh)
        {
            merged = null;
            refresh = false;
            const int count = CrewMissionRequestMsg.MaxMissions;
            MissionEntry?[] Index(IList<MissionEntry> entries)
            {
                var slots = new MissionEntry?[count];
                foreach (var m in entries)
                {
                    if (m.MissionIndex >= count || slots[m.MissionIndex].HasValue) return null;
                    if (m.PostalKind == 0)
                    {
                        if (m.GoodCount <= 0 || m.GoodPrefabIndex <= 0 || m.DeliveredGoods < 0 ||
                            m.DeliveredGoods > m.GoodCount) return null;
                    }
                    else
                    {
                        if (m.GoodCount < 0 || m.GoodPrefabIndex < 0 || m.DeliveredGoods < 0 ||
                            (m.GoodCount > 0 && m.DeliveredGoods > m.GoodCount)) return null;
                    }
                    slots[m.MissionIndex] = m;
                }
                return slots;
            }
            var live = Index(current);
            var baseline = Index(req.BaseMissions);
            var next = Index(req.Missions);
            if (live == null || baseline == null || next == null) return false;
            var result = new List<MissionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if (!Nullable.Equals(baseline[i], next[i]))
                {
                    if (!Nullable.Equals(live[i], baseline[i])) return false;
                    live[i] = next[i];
                }
                else if (!Nullable.Equals(live[i], next[i])) refresh = true;
                if (live[i].HasValue) result.Add(live[i].Value);
            }
            merged = result.ToArray();
            return true;
        }

        private void HandleCrewMissionRequest(WorldClientSession session, CrewMissionRequestMsg req, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null)
                return;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord actor) ||
                !Database.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                return;

            if (req.Op == CrewMissionOp.RequestFullState)
            {
                SendCrewMissionsToSession(session);
                return;
            }

            if (req.Op > CrewMissionOp.DeliverCargo || req.SourceCrewId != crew.CrewId || req.Slot >= CrewMissionRequestMsg.MaxMissions ||
                !TryMergeJournal(crew.SavedMissions, req, out var merged, out bool refresh))
            {
                SendCrewMissionsToSession(session);
                return;
            }

            bool journalUnchanged = System.Linq.Enumerable.SequenceEqual(crew.SavedMissions, merged);
            if (journalUnchanged &&
                (req.Op != CrewMissionOp.DeliverCargo || (req.RepAmount == 0 && req.RewardAmount == 0 && !req.MissionCompleted)))
            {
                if (refresh || req.Op == CrewMissionOp.DeliverCargo) SendCrewMissionsToSession(session);
                return;
            }
            byte safeCurrencyRegion = req.CurrencyRegion < 4 ? req.CurrencyRegion : (byte)0;
            byte safeRepRegion = req.RepRegion < 4 ? req.RepRegion : (byte)0;

            if (req.Op == CrewMissionOp.DeliverCargo)
            {
                if (!journalUnchanged)
                    Economy.SyncCrewMissions(session.PlayerId, crew.CrewId, merged, wallNowMs);

                if (req.RepAmount != 0)
                {
                    Economy.ApplyCrewMissionReputation(session.PlayerId, crew.CrewId, safeRepRegion, req.RepAmount, wallNowMs);
                    for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
                    {
                        if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint rSessId) &&
                            _sessionsById.TryGetValue(rSessId, out WorldClientSession rSess))
                        {
                            rSess.SkipRepOverwriteUntilWallMs = wallNowMs + 5000L;
                        }
                    }
                }

                BroadcastCrewMissions(
                    crew.CrewId,
                    excludeSessionId: session.SessionId,
                    hasRewardNotice: req.RewardAmount != 0 || req.RepAmount != 0 || req.MissionCompleted,
                    req.RewardAmount,
                    safeCurrencyRegion,
                    safeRepRegion,
                    req.RepAmount,
                    req.MissionCompleted);
                if (refresh) SendCrewMissionsToSession(session);
                if (!crew.IsExplicitTeam) SendCrewRosterToSession(session);
                return;
            }

            Economy.SyncCrewMissions(session.PlayerId, crew.CrewId, merged, wallNowMs);
            if (refresh) SendCrewMissionsToSession(session);
            if (!crew.IsExplicitTeam) SendCrewRosterToSession(session);
            BroadcastCrewMissions(crew.CrewId, excludeSessionId: session.SessionId, false, 0, 0, 0, 0, false);
        }

        private void BroadcastWalletStateForCrewId(Guid crewId)
        {
            if (!Database.Crews.TryGetValue(crewId, out CrewRecord crew))
                return;
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint mSessId) &&
                    _sessionsById.TryGetValue(mSessId, out WorldClientSession mSess) &&
                    mSess.Stage == PeerJoinStage.Playing)
                {
                    SendPersonalWalletSnapshot(mSess);
                }
            }
        }

        private void SendCrewMissionsToSession(WorldClientSession session)
        {
            if (session == null || !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                return;
            if (!Database.Crews.TryGetValue(pr.CrewId, out CrewRecord crew))
                return;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CrewMissionStateMsg
            {
                CrewId = crew.CrewId,
                Revision = (uint)(Database.DomainRevision & 0xFFFFFFFFUL),
                Missions = crew.SavedMissions != null ? crew.SavedMissions.ToArray() : Array.Empty<MissionEntry>(),
            });
        }

        private void BroadcastCrewMissions(
            Guid crewId,
            uint excludeSessionId,
            bool hasRewardNotice,
            int rewardAmount,
            byte currencyRegion,
            byte repRegion,
            int repAmount,
            bool missionCompleted)
        {
            if (!Database.Crews.TryGetValue(crewId, out CrewRecord crew))
                return;
            var msg = new CrewMissionStateMsg
            {
                CrewId = crew.CrewId,
                Revision = (uint)(Database.DomainRevision & 0xFFFFFFFFUL),
                Missions = crew.SavedMissions != null ? crew.SavedMissions.ToArray() : Array.Empty<MissionEntry>(),
                HasRewardNotice = hasRewardNotice,
                RewardAmount = rewardAmount,
                CurrencyRegion = currencyRegion,
                RepRegion = repRegion,
                RepAmount = repAmount,
                MissionCompleted = missionCompleted,
            };
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint mSessId) &&
                    mSessId != excludeSessionId &&
                    _sessionsById.TryGetValue(mSessId, out WorldClientSession mSess) &&
                    mSess.Stage == PeerJoinStage.Playing)
                {
                    _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                }
            }
        }

        private void SendCrewRosterToSession(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing)
                return;
            CrewRosterStateMsg roster = BuildCrewRosterStateMsg(session.PlayerId, session.RequestedRosterBoat);
            if (roster != null)
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, roster);
        }

        private void BroadcastCrewRosterToAllPlaying()
        {
            FlushPendingCargoChanges();
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage == PeerJoinStage.Playing && s.PlayerId != Guid.Empty)
                    SendCrewRosterToSession(s);
            }
        }

        internal CrewRosterStateMsg BuildCrewRosterStateMsg(Guid viewerPlayerId, ushort requestedBoatIndex = 0)
        {
            if (!Database.Players.TryGetValue(viewerPlayerId, out PlayerRecord viewer) ||
                !Database.Crews.TryGetValue(viewer.CrewId, out CrewRecord crew))
                return null;

            string viewerPubKeyHex = "";
            uint viewerBubbleId = 0;
            if (_onlineSessionByPlayerId.TryGetValue(viewerPlayerId, out uint viewerSessId) &&
                _sessionsById.TryGetValue(viewerSessId, out WorldClientSession viewerSess))
            {
                viewerPubKeyHex = viewerSess.IdentityPubKeyHex ?? "";
                viewerBubbleId = viewerSess.Routing.BubbleId;
            }
            bool viewerIsAdmin = Identity.IsAdmin(viewerPlayerId, viewerPubKeyHex);

            var members = new List<CrewMemberDto>();
            for (int i = 0; i < crew.MemberPlayerIds.Count && members.Count < CrewRosterStateMsg.MaxMembers; i++)
            {
                Guid mid = crew.MemberPlayerIds[i];
                if (!Database.Players.TryGetValue(mid, out PlayerRecord mpr))
                    continue;
                uint netId = 0u;
                ushort aboard = 0;
                Vector3 memberRealPos = mpr.SupportPos;
                if (mpr.IsOnline && _onlineSessionByPlayerId.TryGetValue(mid, out uint sId) &&
                    _sessionsById.TryGetValue(sId, out WorldClientSession ms))
                {
                    netId = ms.NetId;
                    aboard = ms.AboardBoatIndex;
                    memberRealPos = ms.Routing.RealPos;
                    if (memberRealPos == Vector3.zero && aboard != 0 &&
                        Database.TryGetVesselByBoatIndex(aboard, out VesselRecord mav) && mav != null)
                        memberRealPos = mav.RealPos;
                }
                else if (mpr.SupportKind == SupportAnchorKind.Vessel)
                {
                    VesselRecord ov = null;
                    if (mpr.SupportVesselId != Guid.Empty)
                        Database.Vessels.TryGetValue(mpr.SupportVesselId, out ov);
                    if (ov == null && mpr.SupportBoatIndex != 0 && mpr.SupportBoatIndex != ushort.MaxValue)
                        Database.TryGetVesselByBoatIndex(mpr.SupportBoatIndex, out ov);
                    memberRealPos = (ov != null && !ov.IsStored) ? ov.RealPos : Database.DefaultSpawnPos;
                }
                members.Add(new CrewMemberDto
                {
                    PlayerId = mid,
                    Name = SanitizeForLog(mpr.Name),
                    OnlineNetId = netId,
                    Online = mpr.IsOnline,
                    IsLeader = crew.LeaderPlayerId == mid,
                    AboardBoatIndex = aboard,
                    LocationHint = WorldPortCatalog.FormatLocationHint(memberRealPos),
                });
            }

            var crewBoats = new List<ushort>();
            var boatOwners = new List<BoatCrewOwnerDto>();
            var vesselsSorted = new List<VesselRecord>();
            foreach (var vessel in Database.Vessels.Values)
                if (vessel != null && !vessel.IsStored)
                    vesselsSorted.Add(vessel);
            if (vesselsSorted.Count > CrewRosterStateMsg.MaxBoats)
            {
                int Priority(VesselRecord vessel)
                {
                    if (vessel.BoatIndex == requestedBoatIndex) return 0;
                    if (vessel.VesselId == viewer.SupportVesselId) return 1;
                    if (vessel.OwnerCrewId == crew.CrewId) return 2;
                    if (viewerBubbleId != 0 && vessel.AssignedBubbleId == viewerBubbleId) return 3;
                    return 4;
                }
                vesselsSorted.Sort((a, b) =>
                {
                    int priority = Priority(a).CompareTo(Priority(b));
                    return priority != 0 ? priority : a.BoatIndex.CompareTo(b.BoatIndex);
                });
                vesselsSorted.RemoveRange(CrewRosterStateMsg.MaxBoats, vesselsSorted.Count - CrewRosterStateMsg.MaxBoats);
            }
            vesselsSorted.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
            foreach (var vr in vesselsSorted)
            {
                if (vr.OwnerCrewId == crew.CrewId && crewBoats.Count < CrewRosterStateMsg.MaxBoats)
                    crewBoats.Add(vr.BoatIndex);

                string ownerName = "";
                if (vr.OwnerCrewId != Guid.Empty && Database.Crews.TryGetValue(vr.OwnerCrewId, out CrewRecord ownerCrew))
                    ownerName = SanitizeForLog(ownerCrew.Name);

                string vesselName = !string.IsNullOrWhiteSpace(vr.CustomName)
                    ? SanitizeForLog(vr.CustomName, VesselManifestDto.MaxCustomNameChars)
                    : WorldPortCatalog.DescribeHull(vr.PrefabIndex);

                bool ownCrewBoat = Config.IsSingleCrewMode || vr.OwnerCrewId == crew.CrewId;
                boatOwners.Add(new BoatCrewOwnerDto
                {
                    BoatIndex = vr.BoatIndex,
                    VesselId = vr.VesselId,
                    PrefabIndex = vr.PrefabIndex,
                    OwnerCrewId = vr.OwnerCrewId,
                    OwnerName = ownerName,
                    VesselName = vesselName,
                    SellRefundGold = WorldPortCatalog.GetSellRefundGold(vr.PrefabIndex, vr.PurchasePriceGold),
                    IsPersonalOwner = vr.OriginalOwnerPlayerId == viewerPlayerId,
                    PrivateControls = vr.PrivateControls && vr.OriginalOwnerPlayerId != Guid.Empty,
                    LocationHint = ownCrewBoat ? WorldPortCatalog.FormatLocationHint(vr.RealPos) : "",
                });
            }

            var onlinePlayers = new List<OnlinePlayerEntryDto>();
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.PlayerId == Guid.Empty) continue;
                if (!Database.Players.TryGetValue(s.PlayerId, out PlayerRecord opr)) continue;
                string cName = "";
                if (Database.Crews.TryGetValue(opr.CrewId, out CrewRecord oCrew))
                    cName = SanitizeForLog(oCrew.Name);
                onlinePlayers.Add(new OnlinePlayerEntryDto
                {
                    PlayerId = s.PlayerId,
                    NetId = s.NetId,
                    Name = SanitizeForLog(opr.Name),
                    CrewId = opr.CrewId,
                    CrewName = cName,
                    IsSolo = IsSoloInviteRecipient(opr),
                });
                if (onlinePlayers.Count >= CrewRosterStateMsg.MaxOnlinePlayers)
                    break;
            }

            var invites = new List<CrewInviteDto>();
            foreach (var inv in _pendingCrewInvites.Values)
            {
                if (inv.TargetPlayerId != viewerPlayerId) continue;
                string cName = "";
                bool shared = false;
                if (Database.Crews.TryGetValue(inv.CrewId, out CrewRecord invCrew))
                {
                    cName = SanitizeForLog(invCrew.Name);
                    shared = invCrew.UseSharedTreasury;
                }
                invites.Add(new CrewInviteDto
                {
                    InviteId = inv.InviteId,
                    FromPlayerId = inv.FromPlayerId,
                    FromPlayerName = SanitizeForLog(inv.FromPlayerName),
                    CrewId = inv.CrewId,
                    CrewName = cName,
                    UseSharedTreasury = shared,
                });
                if (invites.Count >= CrewRosterStateMsg.MaxInvites)
                    break;
            }

            var teams = new List<PublicTeamDto>();
            var applications = new List<CrewMemberDto>();
            int active = crew.ActiveContracts.Count;
            foreach (var mission in crew.SavedMissions)
                if (mission.GoodCount != 0 || mission.GoodPrefabIndex != 0) active++;
            if (!Config.IsSingleCrewMode)
            {
                if (!crew.IsExplicitTeam)
                {
                    foreach (var candidate in Database.Crews.Values)
                    {
                        if (!candidate.IsExplicitTeam || candidate.IsGlobalSingleCrew || candidate.MemberPlayerIds.Count == 0) continue;
                        Database.Players.TryGetValue(candidate.LeaderPlayerId, out PlayerRecord leader);
                        teams.Add(new PublicTeamDto
                        {
                            CrewId = candidate.CrewId, Name = candidate.Name, LeaderName = leader?.Name ?? "",
                            MemberCount = (byte)Math.Min(64, candidate.MemberPlayerIds.Count),
                            JoinPolicy = (byte)candidate.JoinPolicy, Shared = candidate.UseSharedTreasury,
                            Applied = candidate.PendingJoinRequests.Contains(viewerPlayerId),
                        });
                        if (teams.Count == 64) break;
                    }
                    teams.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                }
                if (crew.LeaderPlayerId == viewerPlayerId)
                    foreach (Guid id in crew.PendingJoinRequests)
                        if (Database.Players.TryGetValue(id, out PlayerRecord applicant))
                            applications.Add(new CrewMemberDto { PlayerId = id, Name = applicant.Name });
            }
            return new CrewRosterStateMsg
            {
                Teams = teams.ToArray(),
                Applications = applications.ToArray(),
                SoloMissions = crew.IsExplicitTeam ? (byte)0 : (byte)Math.Min(5, active),
                JoinPolicy = (byte)crew.JoinPolicy,
                OwnershipPolicy = (byte)Config.ItemOwnershipPolicy,
                CrewMode = (byte)(Config.IsSingleCrewMode ? 1 : 0),
                AllowCrewVesselTeleport = Config.AllowCrewVesselTeleport,
                LockVesselsToCrew = Config.LockVesselsToCrew,
                ViewerIsAdmin = viewerIsAdmin,
                LocalPlayerId = viewerPlayerId,
                CrewId = crew.CrewId,
                CrewName = SanitizeForLog(crew.Name),
                LeaderPlayerId = crew.LeaderPlayerId,
                IsSoloCrew = IsSoloInviteRecipient(viewer),
                UseSharedTreasury = crew.UseSharedTreasury,
                CanClaimStarterBoat = !Config.IsSingleCrewMode && viewer != null && viewer.HasCompletedInitialSpawn && !viewer.StarterBoatGranted,
                Treasury = (int[])(crew.Treasury ?? new int[4]).Clone(),
                PersonalCurrencies = (int[])(viewer.Currencies ?? new int[4]).Clone(),
                PersonalReserve = (int[])(viewer.PersonalReserve ?? new int[4]).Clone(),
                Members = members.ToArray(),
                CrewBoatIndices = crewBoats.ToArray(),
                BoatOwners = boatOwners.ToArray(),
                OnlinePlayers = onlinePlayers.ToArray(),
                PendingInvites = invites.ToArray(),
            };
        }

        private void PrunePlayerCrewInvites(Guid playerId)
        {
            if (_pendingCrewInvites.Count == 0 || playerId == Guid.Empty) return;
            List<uint> removeKeys = null;
            foreach (var kv in _pendingCrewInvites)
            {
                if (kv.Value.FromPlayerId == playerId || kv.Value.TargetPlayerId == playerId)
                    (removeKeys ?? (removeKeys = new List<uint>())).Add(kv.Key);
            }
            if (removeKeys != null)
            {
                for (int i = 0; i < removeKeys.Count; i++)
                    _pendingCrewInvites.Remove(removeKeys[i]);
            }
        }

        private bool IsSoloInviteRecipient(PlayerRecord player)
            => Database.Crews.TryGetValue(player.CrewId, out var crew) && !crew.IsExplicitTeam &&
               !crew.IsGlobalSingleCrew && crew.MemberPlayerIds.Count == 1 && crew.MemberPlayerIds[0] == player.PlayerId;

        private static bool CanInviteToCrew(PlayerRecord player, CrewRecord crew)
            => player.CrewId == crew.CrewId && crew.LeaderPlayerId == player.PlayerId && !crew.IsGlobalSingleCrew;

        private void SendCrewInviteError(WorldClientSession session, string detail)
        {
            SendCrewRosterToSession(session);
            SendCrewInviteNotice(session, GameplayNoticeKind.ActionUnavailable, detail);
        }

        private void SendCrewInviteNotice(WorldClientSession session, GameplayNoticeKind kind, string detail)
        {
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new GameplayNoticeMsg { Kind = kind, Detail = detail });
        }

        internal void RefreshPendingCrewInvites(long nowWallMs)
        {
            if (_pendingCrewInvites.Count == 0) return;
            List<uint> expired = null;
            HashSet<Guid> recipients = null;
            foreach (var kv in _pendingCrewInvites)
            {
                var invite = kv.Value;
                if (nowWallMs < invite.ExpiresAtMs &&
                    Database.Crews.TryGetValue(invite.CrewId, out var crew) &&
                    Database.Players.TryGetValue(invite.FromPlayerId, out var sender) && CanInviteToCrew(sender, crew) &&
                    Database.Players.TryGetValue(invite.TargetPlayerId, out var recipient) && IsSoloInviteRecipient(recipient))
                    continue;
                (expired ?? (expired = new List<uint>())).Add(kv.Key);
                (recipients ?? (recipients = new HashSet<Guid>())).Add(invite.TargetPlayerId);
            }
            if (expired == null) return;
            foreach (uint id in expired) _pendingCrewInvites.Remove(id);
            foreach (Guid recipient in recipients)
            {
                if (_onlineSessionByPlayerId.TryGetValue(recipient, out uint sessionId) &&
                    _sessionsById.TryGetValue(sessionId, out var session) && session.Stage == PeerJoinStage.Playing)
                    SendCrewRosterToSession(session);
            }
        }

        private void HandleClientBootstrapReady(WorldClientSession session, ClientBootstrapReadyMsg ready, long nowMs)
        {
            if (session.Stage != PeerJoinStage.LoadingBootstrap)
                return;

            if (!ready.SceneLoadOk)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.WorldMismatch, ready.Error);
                OnPeerDisconnected(session.SessionId, "bootstrap-failed");
                return;
            }

            // Assign bubble before emitting SpawnGrant so client knows authoritative leader/bubble
            session.LoadingStartedMs = nowMs;
            session.Stage = PeerJoinStage.WaitingCatchUpAck;
            StepClustering(nowMs, forceRun: true);

            while (session.CatchUpQueue.Count > 0)
            {
                var queued = session.CatchUpQueue.Dequeue();
                _transport.SendToPeer(session.SessionId, queued.Key, DeliveryMethod.ReliableOrdered, queued.Value);
            }

            ModCompat?.SendBaselineSidecars(_transport, session.SessionId, session.ModFeatures, session.Routing.BubbleId);
            if (ModApi != null)
            {
                double joinElapsedHours = 0.0;
                double joinElapsedRealSec = 0.0;
                if (_pendingJoinWakeElapsedByNetId.TryGetValue(session.NetId, out double[] pendingElapsed))
                {
                    joinElapsedHours = pendingElapsed[0];
                    joinElapsedRealSec = pendingElapsed[1];
                    _pendingJoinWakeElapsedByNetId.Remove(session.NetId);
                }
                Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble joinBubble);
                List<ModStateDeltaEntry> peerDir = BuildSystemPeerDirectoryEntries(session.NetId);
                List<ModStateBaselineMsg> modBaselines = ModApi.BuildWorldJoinBaselines(session.PlayerId, session.ModApis, joinBubble, peerDir, joinElapsedHours, joinElapsedRealSec);
                SendModBaselines(session, modBaselines, PeerExt.InteractiveChannel);
                session.InitialModBaselinesSent = true;
            }

            uint seq0 = session.NextBarrierSeq++;
            uint seq1 = session.NextBarrierSeq++;
            uint seq2 = session.NextBarrierSeq++;
            session.CatchUpBarrierMaxSeq = seq2;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.InteractiveChannel, Seq = seq0 });
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.MarketChannel, Seq = seq1 });
            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.BulkStateChannel, Seq = seq2 });

            PlayerRecord pr = Database.Players[session.PlayerId];
            uint leaderNetId = session.NetId;
            if (Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble b))
                leaderNetId = b.LeaderNetId;

            Vector3 spawnPos = pr.SupportPos;
            Quaternion spawnRot = pr.SupportRot;
            ushort boatIdx = 0;
            uint gen = 1;
            if (pr.SupportKind == SupportAnchorKind.Vessel &&
                Database.Vessels.TryGetValue(pr.SupportVesselId, out VesselRecord vessel) &&
                vessel != null && !vessel.IsStored)
            {
                boatIdx = vessel.BoatIndex;
                gen = vessel.Generation;
                spawnPos = vessel.RealPos;
                spawnRot = vessel.Rot;
            }

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SpawnGrantMsg
            {
                BubbleId = session.Routing.BubbleId,
                BubbleEpoch = session.Routing.BubbleEpoch,
                LeaderNetId = leaderNetId,
                SupportKind = (byte)pr.SupportKind,
                VesselId = pr.SupportVesselId,
                BoatIndex = boatIdx,
                Generation = gen,
                PosePos = spawnPos,
                PoseRot = spawnRot,
                CatchUpBarrierSeq = new[] { seq0, seq1, seq2 },
            });
        }

        private bool ApplyPlayerCharacterState(
            WorldClientSession session,
            PlayerCharacterStateMsg charState,
            long logicNowMs,
            long wallNowMs,
            bool ignoreThrottle)
        {
            if (session == null || charState == null ||
                session.Stage != PeerJoinStage.Playing ||
                session.PlayerId == Guid.Empty)
                return false;
            if (!ignoreThrottle && logicNowMs - session.LastCharStateLogicMs < 1000L)
                return false;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord charPr) || charPr == null)
                return false;

            session.LastCharStateLogicMs = logicNowMs;
            charPr.Food = ClampFiniteNeed(charState.Food, 0f, 200f, charPr.Food);
            charPr.FoodDebt = ClampFiniteNeed(charState.FoodDebt, 0f, 200f, charPr.FoodDebt);
            charPr.Water = ClampFiniteNeed(charState.Water, 0f, 200f, charPr.Water);
            charPr.Sleep = ClampFiniteNeed(charState.Sleep, 0f, 200f, charPr.Sleep);
            charPr.SleepDebt = ClampFiniteNeed(charState.SleepDebt, 0f, 200f, charPr.SleepDebt);
            charPr.Vitamins = ClampFiniteNeed(charState.Vitamins, 0.01f, 200f, charPr.Vitamins);
            charPr.Protein = ClampFiniteNeed(charState.Protein, 0.01f, 200f, charPr.Protein);
            charPr.Alcohol = ClampFiniteNeed(charState.Alcohol, 0f, 200f, charPr.Alcohol);
            charPr.Tobacco = ClampFiniteNeed(charState.TobaccoWhite, 0f, 200f, charPr.Tobacco);
            charPr.TobaccoGreen = ClampFiniteNeed(charState.TobaccoGreen, 0f, 200f, charPr.TobaccoGreen);
            charPr.TobaccoBlack = ClampFiniteNeed(charState.TobaccoBlack, 0f, 200f, charPr.TobaccoBlack);
            charPr.TobaccoBrown = ClampFiniteNeed(charState.TobaccoBrown, 0f, 200f, charPr.TobaccoBrown);
            if (charState.LastVisitedPort >= -1 && charState.LastVisitedPort <= 63)
                charPr.LastVisitedPort = charState.LastVisitedPort;
            if (wallNowMs >= session.SkipRepOverwriteUntilWallMs &&
                (ignoreThrottle || logicNowMs - session.LastRepSyncLogicMs >= 2000L))
            {
                session.LastRepSyncLogicMs = logicNowMs;
                Economy.SyncPlayerReputation(session.PlayerId, charState.Reputation, wallNowMs);
            }
            session.CharStatesApplied++;
            return true;
        }

        internal bool ApplyDirectEmbeddedClientFlush(Guid playerId, BubbleCheckpointMsg checkpoint, PlayerCharacterStateMsg charState)
        {
            if (_disposed || playerId == Guid.Empty) return false;
            WorldClientSession target = null;
            foreach (WorldClientSession sess in _sessionsById.Values)
            {
                if (sess != null && sess.PlayerId == playerId && sess.Stage == PeerJoinStage.Playing)
                {
                    target = sess;
                    break;
                }
            }
            if (target == null) return false;

            bool anyApplied = false;
            if (checkpoint != null)
            {
                HandleBubbleCheckpoint(target, checkpoint);
                anyApplied = true;
            }
            if (charState != null)
            {
                long logicNowMs = CurrentLogicMs();
                long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (ApplyPlayerCharacterState(target, charState, logicNowMs, wallNowMs, ignoreThrottle: true))
                    anyApplied = true;
            }
            return anyApplied;
        }

        private void HandleBubbleCheckpoint(WorldClientSession session, BubbleCheckpointMsg cp)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                session.Routing.BubbleId != cp.BubbleId ||
                session.Routing.BubbleEpoch != cp.BubbleEpoch)
                return;
            if (!Clusterer.CurrentBubbles.TryGetValue(cp.BubbleId, out ActiveBubble bubble) ||
                bubble.LeaderNetId != session.NetId)
                return;

            session.BubbleCheckpointsApplied++;

            long logicNowMs = CurrentLogicMs();
            var bubbleVesselIds = new HashSet<Guid>();
            for (int i = 0; i < cp.Vessels.Length; i++)
            {
                VesselCheckpointDto dto = cp.Vessels[i];
                if (!IsReasonablePos(dto.RealPos) || !IsFinite(dto.Rot) || !IsFinite(dto.LinearVel) || !IsFinite(dto.AngularVel) ||
                    !IsFinite(dto.RudderInput) || !IsFinite(dto.Anchor.CurrentLength) ||
                    !IsFinite(dto.Damage.HullDamage) || !IsFinite(dto.Damage.WaterLevel) || !IsFinite(dto.Damage.Oakum) ||
                    !AreFloatsFinite(dto.RopeLengths) || !AreMooringsFinite(dto.Moorings))
                    continue;
                if (!Database.Vessels.TryGetValue(dto.VesselId, out VesselRecord vr) &&
                    !Database.TryGetVesselByBoatIndex(dto.BoatIndex, out vr))
                    continue;
                if (vr.IsStored)
                    continue;
                if (vr.AssignedBubbleId != cp.BubbleId || !bubble.SimulatedBoatIndices.Contains(vr.BoatIndex))
                    continue;
                if (dto.Generation != 0u && vr.Generation != 0u && dto.Generation != vr.Generation)
                    continue;
                if (cp.Tick < vr.LastCheckpointTick)
                    continue;

                bubbleVesselIds.Add(vr.VesselId);
                if (logicNowMs < vr.SuppressPoseUpdatesUntilLogicMs)
                    continue;
                vr.RealPos = dto.RealPos;
                vr.Rot = dto.Rot;
                vr.LinearVel = dto.LinearVel;
                vr.AngularVel = dto.AngularVel;
                UpdateStarterHarbourLeftFlag(vr);
                vr.RopeLengths = (float[])(dto.RopeLengths ?? Array.Empty<float>()).Clone();
                vr.RudderInput = dto.RudderInput;
                vr.WheelLocked = dto.WheelLocked;
                vr.AnchorSet = dto.Anchor.Set;
                vr.AnchorHeld = dto.Anchor.Held;
                vr.AnchorLength = dto.Anchor.CurrentLength;
                vr.HullDamage = dto.Damage.HullDamage;
                vr.WaterLevel = dto.Damage.WaterLevel;
                vr.Oakum = dto.Damage.Oakum;
                vr.LastCheckpointTick = cp.Tick;
                vr.Moorings.Clear();
                vr.Moorings.AddRange(FilterStoredMoorings(dto.Moorings));
                if (vr.NeedsInitialDockMooring &&
                    (vr.Moorings.Count > 0 ||
                     dto.Anchor.Set ||
                     dto.LinearVel.sqrMagnitude > 1.0f))
                {
                    vr.NeedsInitialDockMooring = false;
                }
            }

            for (int i = 0; i < cp.SettledItems.Length; i++)
            {
                SettledItemPoseDto si = cp.SettledItems[i];
                if (!IsFinite(si.LocalPos) || !IsFinite(si.LocalRot) || !IsFinite(si.Health) || !IsFinite(si.Amount))
                    continue;
                if (!Database.Items.TryGetValue(si.ItemId, out ItemRecord ir) ||
                    ir == null ||
                    ir.Placement == ItemPlacementKind.Tombstone || Database.IsItemAnchoredToStoredVessel(ir) ||
                    ir.Placement == ItemPlacementKind.PlayerBelt ||
                    ir.Placement == ItemPlacementKind.PlayerHand ||
                    si.ItemRevision < ir.ItemRevision)
                    continue;

                Guid effectiveVesselId = si.VesselId != Guid.Empty
                    ? si.VesselId
                    : (ir.Placement == ItemPlacementKind.VesselDeck ? ir.VesselId : Guid.Empty);
                if (effectiveVesselId == Guid.Empty)
                    continue;
                if (!Database.Vessels.TryGetValue(effectiveVesselId, out VesselRecord targetVessel) ||
                    targetVessel.AssignedBubbleId != cp.BubbleId ||
                    !bubble.SimulatedBoatIndices.Contains(targetVessel.BoatIndex))
                    continue;
                if (!IsItemInBubbleScope(ir, bubble))
                    continue;
                if ((ir.Placement == ItemPlacementKind.Container || ir.Placement == ItemPlacementKind.Fixture) &&
                    ir.ParentItemId != 0u)
                    continue;
                if (TryExtractCargoInventorySlot(ir.SceneKey, out int existingInvSlot) && existingInvSlot >= 100)
                    continue;

                ir.Placement = ItemPlacementKind.VesselDeck;
                ir.VesselId = effectiveVesselId;
                ir.ParentItemId = 0u;
                ir.SceneKey = "";
                ir.LastConfirmedKind = SupportAnchorKind.Vessel;
                ir.LastConfirmedVesselId = effectiveVesselId;
                ir.LastConfirmedSceneKey = "";
                ir.LastConfirmedPos = si.LocalPos;
                ir.LastConfirmedRot = si.LocalRot;
                ir.LocalPos = si.LocalPos;
                ir.LocalRot = si.LocalRot;
                ir.Nailed = si.Nailed;
                ir.ItemRevision = Math.Max(ir.ItemRevision, si.ItemRevision);
                ir.Health = si.Health;
                ir.Amount = si.Amount;
            }
        }

        private void ApplyHandoverSnapshotToDb(VesselHandoverSnapshotMsg snap)
        {
            if (snap == null ||
                !IsReasonablePos(snap.RealPos) ||
                !IsFinite(snap.Rot) ||
                !IsFinite(snap.LinearVel) ||
                !IsFinite(snap.AngularVel) ||
                !IsFinite(snap.RudderInput) ||
                !IsFinite(snap.Anchor.CurrentLength) ||
                !IsFinite(snap.Damage.HullDamage) ||
                !IsFinite(snap.Damage.WaterLevel) ||
                !IsFinite(snap.Damage.Oakum) ||
                !AreFloatsFinite(snap.RopeLengths) ||
                !AreMooringsFinite(snap.Moorings) ||
                !Database.TryGetVesselByBoatIndex(snap.BoatIndex, out VesselRecord vr))
                return;
            if (vr.IsStored || CurrentLogicMs() < vr.SuppressPoseUpdatesUntilLogicMs || snap.Tick < vr.LastCheckpointTick)
                return;

            vr.RealPos = snap.RealPos;
            vr.Rot = snap.Rot;
            vr.LinearVel = snap.LinearVel;
            vr.AngularVel = snap.AngularVel;
            UpdateStarterHarbourLeftFlag(vr);
            vr.RopeLengths = (float[])(snap.RopeLengths ?? Array.Empty<float>()).Clone();
            vr.RudderInput = snap.RudderInput;
            vr.WheelLocked = snap.WheelLocked;
            vr.AnchorSet = snap.Anchor.Set;
            vr.AnchorHeld = snap.Anchor.Held;
            vr.AnchorLength = snap.Anchor.CurrentLength;
            vr.HullDamage = snap.Damage.HullDamage;
            vr.WaterLevel = snap.Damage.WaterLevel;
            vr.Oakum = snap.Damage.Oakum;
            vr.LastCheckpointTick = snap.Tick;
            vr.Moorings.Clear();
            if (snap.Moorings != null)
                vr.Moorings.AddRange(snap.Moorings);
            if (vr.NeedsInitialDockMooring &&
                ((snap.Moorings != null && snap.Moorings.Length > 0) ||
                 snap.Anchor.Set ||
                 snap.LinearVel.sqrMagnitude > 1.0f))
            {
                vr.NeedsInitialDockMooring = false;
            }

            if (snap.LiveItems != null)
            {
                for (int i = 0; i < snap.LiveItems.Length; i++)
                {
                    DeckItemPoseDto live = snap.LiveItems[i];
                    if (!IsFinite(live.LocalPos) || !IsFinite(live.LocalRot))
                        continue;
                    if (Database.Items.TryGetValue(live.ItemId, out ItemRecord ir) &&
                        ir.Placement != ItemPlacementKind.Tombstone &&
                        ir.Placement != ItemPlacementKind.PlayerBelt &&
                        ir.Placement != ItemPlacementKind.PlayerHand &&
                        live.ItemRevision >= ir.ItemRevision)
                    {
                        if (ir.Placement == ItemPlacementKind.VesselDeck && ir.VesselId != Guid.Empty && ir.VesselId != vr.VesselId)
                            continue;
                        ir.Placement = ItemPlacementKind.VesselDeck;
                        ir.VesselId = vr.VesselId;
                        ir.LocalPos = live.LocalPos;
                        ir.LocalRot = live.LocalRot;
                        ir.SceneKey = "";
                        ir.LastConfirmedSceneKey = "";
                        ir.ItemRevision = live.ItemRevision;
                    }
                }
            }
        }

        private void UpdatePlayerPoseFromState(WorldClientSession session, PlayerStateMsg state)
        {
            bool allowBoatAttach = false;
            VesselRecord vr = null;
            if (state.Frame == CoordFrame.Boat && Database.TryGetVesselByBoatIndex(state.BoatIndex, out vr))
            {
                bool sameBubble = Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble b) &&
                                  b.SimulatedBoatIndices.Contains(state.BoatIndex);
                allowBoatAttach = sameBubble || (vr.RealPos - session.Routing.RealPos).sqrMagnitude <= 250f * 250f;
            }

            Vector3 realPos;
            if (allowBoatAttach && vr != null)
                realPos = vr.RealPos + (vr.Rot * state.Pos);
            else if (state.Frame == CoordFrame.Boat)
                return;
            else
                realPos = state.Pos;

            if (!IsReasonablePos(realPos))
                return;
            bool teleportGuardActive = false;
            if (session.PendingTeleportGuardUntilMs > 0L)
            {
                long nowMs = CurrentLogicMs();
                if (nowMs > session.PendingTeleportGuardUntilMs)
                {
                    session.PendingTeleportGuardUntilMs = 0L;
                    session.PendingTeleportTargetBoatIndex = 0;
                }
                else if (state.Frame == CoordFrame.Boat)
                {
                    if (!allowBoatAttach || vr == null || vr.BoatIndex != session.PendingTeleportTargetBoatIndex)
                        return;
                    // Confirmed arrival aboard destination boat: release teleport guard.
                    session.PendingTeleportGuardUntilMs = 0L;
                    session.PendingTeleportTargetBoatIndex = 0;
                }
                else
                {
                    if ((realPos - session.PendingTeleportTargetPos).sqrMagnitude > 400f * 400f)
                        return;
                    // While BoatTeleport waits near target vessel before embark, update routing
                    // position without clearing the guard or overwriting pr.SupportVesselId.
                    teleportGuardActive = true;
                }
            }
            if (teleportGuardActive)
            {
                session.Routing.RealPos = realPos;
                return;
            }
            if (allowBoatAttach && vr != null)
            {
                session.AboardBoatIndex = state.BoatIndex;
                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.SupportKind = SupportAnchorKind.Vessel;
                    pr.SupportVesselId = vr.VesselId;
                    pr.SupportBoatIndex = vr.BoatIndex;
                    pr.SupportPos = state.Pos;
                }
            }
            else
            {
                session.AboardBoatIndex = 0;
                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.SupportKind = SupportAnchorKind.Shore;
                    pr.SupportVesselId = Guid.Empty;
                    pr.SupportBoatIndex = 0;
                    pr.SupportPos = realPos;
                }
            }
            session.Routing.RealPos = realPos;
        }

        private void HandleAdminEnvelope(WorldClientSession session, WorldAdminEnvelopeMsg msg)
        {
            string raw = msg.Payload != null && msg.Payload.Length > 0 ? Encoding.UTF8.GetString(msg.Payload) : "";
            string token = "";
            string arg = raw;
            if (raw.StartsWith("token:", StringComparison.Ordinal))
            {
                int nl = raw.IndexOf('\n');
                if (nl >= 0)
                {
                    token = raw.Substring(6, nl - 6).Trim();
                    arg = nl + 1 < raw.Length ? raw.Substring(nl + 1) : "";
                }
                else
                {
                    token = raw.Substring(6).Trim();
                    arg = "";
                }
            }

            bool isInProc = !string.IsNullOrEmpty(session.Endpoint) &&
                            session.Endpoint.StartsWith("inproc:", StringComparison.OrdinalIgnoreCase);
            bool isIdentityAdmin = isInProc || Identity.IsAdmin(session.PlayerId, session.IdentityPubKeyHex, "");
            bool authorized = isIdentityAdmin || Identity.IsAdmin(session.PlayerId, session.IdentityPubKeyHex, token);
            if (!authorized)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.CommandResult,
                    Payload = Encoding.UTF8.GetBytes("Unauthorized: admin privileges required."),
                });
                return;
            }

            EmitLog("Remote admin [" + SanitizeForLog(session.PlayerName) + " NetId=" + session.NetId + "]: " +
                (WorldAdminSubType)msg.SubType +
                (string.IsNullOrWhiteSpace(arg) ? "" : " " + SanitizeForLog(arg, 64)));

            string replyText;
            Action postReplyAction = null;
            switch ((WorldAdminSubType)msg.SubType)
            {
                case WorldAdminSubType.None:
                {
                    string normalizedCmd = arg != null ? arg.TrimStart() : "";
                    if (!isIdentityAdmin &&
                        (normalizedCmd.StartsWith("op ", StringComparison.OrdinalIgnoreCase) ||
                         normalizedCmd.StartsWith("deop ", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(normalizedCmd, "op", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(normalizedCmd, "deop", StringComparison.OrdinalIgnoreCase)))
                    {
                        replyText = "Denied: only operators in AdminIds or console can run op/deop.";
                    }
                    else
                    {
                        replyText = ExecuteAdminCommandCore(arg, session.SessionId, out postReplyAction);
                    }
                    break;
                }
                case WorldAdminSubType.StatusQuery:
                    replyText = ExecuteAdminCommandCore("status", session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.SaveNow:
                    replyText = ExecuteAdminCommandCore("save", session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.Drain:
                    replyText = ExecuteAdminCommandCore("drain", session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.Kick:
                    replyText = ExecuteAdminCommandCore("kick " + arg, session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.Ban:
                    replyText = ExecuteAdminCommandCore("ban " + arg, session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.ImportOwner:
                {
                    if (!isIdentityAdmin)
                    {
                        replyText = "Denied: only operators in AdminIds or console can register owner identity.";
                        break;
                    }
                    string pid = session.PlayerId != Guid.Empty ? session.PlayerId.ToString("N") : "";
                    if (!string.IsNullOrEmpty(pid))
                    {
                        Identity.GrantAdmin(pid);
                        if (!IdentityStore.ContainsMatchingIdentifier(Config.AdminIds, pid))
                        {
                            Config.AdminIds.Add(pid);
                            SaveConfigSafe();
                        }
                    }
                    replyText = !string.IsNullOrEmpty(pid)
                        ? "Owner identity registered: " + pid
                        : "Owner identity unavailable.";
                    break;
                }
                case WorldAdminSubType.PauseToggle:
                    replyText = ExecuteAdminCommandCore("pause " + arg, session.SessionId, out postReplyAction);
                    break;
                default:
                    replyText = "Unsupported admin envelope subtype: " + msg.SubType;
                    break;
            }
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.CommandResult,
                Payload = Encoding.UTF8.GetBytes(replyText ?? ""),
            });
            postReplyAction?.Invoke();
        }

        public string ExecuteAdminCommand(string commandLine)
        {
            string reply = ExecuteAdminCommandCore(commandLine, callerSessionId: null, out Action postReplyAction);
            postReplyAction?.Invoke();
            return reply;
        }

        private string ExecuteAdminCommandCore(string commandLine, uint? callerSessionId, out Action postReplyAction)
        {
            postReplyAction = null;
            if (string.IsNullOrWhiteSpace(commandLine)) return "Empty command.";
            string[] parts = commandLine.Trim().Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "help":
                case "?":
                    return "Commands: status, players (list), crew [list|create|join|leave|leader|treasury|assign-boat|rename-boat], save, pause [on|off], kick <netId|name>, reset-player <netId|name|playerId|pubKeyHex>, ban <netId|playerId>, unban <playerId>, bans, op <netId|playerId>, deop <id>, ops, whitelist [list|add|remove] [id], modapi [status|prune <guid>], plugins" +
#if !THUNDERSTORE
                           ", reload-mods" +
#endif
                           ", drain, stop";

                case "crew":
                    return ExecuteCrewAdminCommand(arg);

                case "modapi":
                {
                    string[] sub = string.IsNullOrWhiteSpace(arg)
                        ? Array.Empty<string>()
                        : arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    string action = sub.Length > 0 ? sub[0].ToLowerInvariant() : "status";
                    string param = sub.Length > 1 ? sub[1].Trim() : "";
                    if (action == "status")
                    {
                        return "ModApi: entries=" + (ModApi?.EntryCount ?? 0) +
                               " bytes=" + (ModApi?.TotalBytes ?? 0) +
                               " droppedRate=" + (ModRouter?.DroppedByRateLimitCount ?? 0) +
                               " droppedAuth=" + (ModRouter?.DroppedByAuthorityCount ?? 0) +
                               " rejectedStreams=" + (ModRouter?.RejectedStreamsCount ?? 0);
                    }
                    if (action == "prune")
                    {
                        if (string.IsNullOrWhiteSpace(param))
                            return "Usage: modapi prune <modGuid|0xModId>";
                        int removed = ModApi != null ? ModApi.PruneMod(param) : 0;
                        return "Pruned " + removed + " mod state entries for " + param + ".";
                    }
                    return "Usage: modapi [status|prune <modGuid|0xModId>]";
                }

                case "plugins":
                {
                    if (PluginHost == null || PluginHost.PluginCount == 0)
                        return "No server plugins loaded.";
                    ServerPluginRegistrationInfo[] infos = PluginHost.GetPluginInfos();
                    var sb = new StringBuilder();
                    sb.Append("Server plugins (" + infos.Length + "):");
                    for (int i = 0; i < infos.Length; i++)
                    {
                        ServerPluginRegistrationInfo p = infos[i];
                        sb.Append('\n')
                          .Append("  ").Append(SanitizeForLog(p.DisplayName)).Append(" (").Append(SanitizeForLog(p.PluginGuid))
                          .Append(" v").Append(SanitizeForLog(p.Version)).Append(')')
                          .Append(p.Suspended ? " [SUSPENDED]" : " [ACTIVE]")
                          .Append(" faults=").Append(p.ErrorCount);
                    }
                    return sb.ToString();
                }

                case "players":
                case "list":
                {
                    var list = new List<WorldClientSession>(_sessionsByNetId.Values);
                    list.Sort((a, b) => a.NetId.CompareTo(b.NetId));
                    var pendingModList = new List<WorldClientSession>();
                    foreach (var s in _sessionsById.Values)
                    {
                        if (s.NetId == 0u && s.Stage == PeerJoinStage.CheckingMods)
                            pendingModList.Add(s);
                    }
                    pendingModList.Sort((a, b) => a.SessionId.CompareTo(b.SessionId));

                    int totalVisible = _sessionsByNetId.Count + pendingModList.Count;
                    var sb = new StringBuilder();
                    sb.Append("Players online: ").Append(PlayingCount).Append('/').Append(Config.MaxClients);
                    if (totalVisible != PlayingCount)
                        sb.Append(" (").Append(totalVisible).Append(" connected)");
                    for (int i = 0; i < list.Count; i++)
                    {
                        WorldClientSession s = list[i];
                        sb.Append('\n')
                          .Append("  NetId=").Append(s.NetId)
                          .Append(" \"").Append(SanitizeForLog(s.PlayerName)).Append('"')
                          .Append(" [").Append(s.Stage).Append(']')
                          .Append(" Bubble=").Append(s.Routing.BubbleId)
                          .Append(s.Routing.IsBubbleLeader ? "*" : "");
                        if (s.AboardBoatIndex != 0)
                            sb.Append(" Boat=").Append(s.AboardBoatIndex);
                        sb.Append(" Ping=").Append(s.PingMs).Append("ms")
                          .Append(" PlayerId=").Append(s.PlayerId.ToString("N"));
                    }
                    for (int i = 0; i < pendingModList.Count; i++)
                    {
                        WorldClientSession s = pendingModList[i];
                        sb.Append('\n')
                          .Append("  Session=").Append(s.SessionId)
                          .Append(" \"").Append(SanitizeForLog(s.EffectivePlayerName)).Append('"')
                          .Append(" [").Append(s.Stage).Append(']')
                          .Append(" Ping=").Append(s.PingMs).Append("ms")
                          .Append(" PlayerId=").Append(s.EffectivePlayerId.ToString("N"));
                    }
                    return sb.ToString();
                }

                case "status":
                    if (string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase))
                        return SimpleJson.SerializeObject(BuildPanelStatusObject(_draining ? "draining" : "running", 0, _clock.ElapsedMilliseconds / 1000L, ""));
                    return "World=" + Database.WorldId +
                           " Tick=" + Database.ServerTick +
                           " Day=" + Database.GameDay +
                           " Peers=" + _sessionsById.Count +
                           " Playing=" + PlayingCount +
                           " Bubbles=" + Clusterer.CurrentBubbles.Count +
                           " OpId=" + Database.LastOperationId +
                           " Gen=" + Checkpoints.CurrentGeneration +
                           " Paused=" + _paused;

                case "panel-snapshot":
                    return SimpleJson.SerializeObject(BuildPanelStatusObject(_draining ? "draining" : "running", 0, _clock.ElapsedMilliseconds / 1000L, ""));

#if !THUNDERSTORE
                case "reload-mods":
                case "reloadmods":
                {
                    string cfgPath = Config.ResolveSavePath(_worldDir);
                    if (!string.IsNullOrWhiteSpace(cfgPath) && (File.Exists(cfgPath) || File.Exists(cfgPath + ".bak")))
                    {
                        if (ServerConfig.TryLoadReadOnlyFromFile(cfgPath, out ServerConfig diskCfg, out string loadErr) && diskCfg != null)
                        {
                            Config.RequiredModGuids = diskCfg.RequiredModGuids ?? new List<string>();
                            Config.PinFirstClientMods = diskCfg.PinFirstClientMods;
                            Config.ShareMods = diskCfg.ShareMods;
                            Config.ClientModsDirectory = diskCfg.ClientModsDirectory ?? "";
                        }
                        else if (!string.IsNullOrEmpty(loadErr))
                        {
                            return loadErr;
                        }
                    }
                    ModSharing?.AbortAllUploads(_transport);
                    ModSharing?.Invalidate();
                    ServerModCatalogSnapshot snap = ModSharing != null ? ModSharing.GetSnapshot(CurrentLogicMs()) : ServerModCatalogSnapshot.Empty;
                    foreach (WorldClientSession sess in _sessionsById.Values)
                    {
                        if (sess.Stage == PeerJoinStage.CheckingMods)
                            sess.OfferedModCatalog = snap;
                    }
                    int sharedCount = snap != null && snap.Entries != null ? snap.Entries.Length : 0;
                    int reqCount = Config.RequiredModGuids != null ? Config.RequiredModGuids.Count : 0;
                    return "Reloaded client mods: catalog=" + sharedCount + ", shareMods=" + Config.ShareMods + ", required=" + reqCount;
                }
#endif

                case "save":
                    GenerationManifest m = WriteAndPruneCheckpoint();
                    return "Saved checkpoint generation " + m.Generation + " at OpId=" + m.LastOperationId;

                case "pause":
                {
                    bool nextPaused;
                    if (string.IsNullOrEmpty(arg))
                        nextPaused = !_paused;
                    else if (string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "true", StringComparison.OrdinalIgnoreCase))
                        nextPaused = true;
                    else if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "false", StringComparison.OrdinalIgnoreCase))
                        nextPaused = false;
                    else
                        return "Usage: pause [on|off]";

                    if (nextPaused != _paused)
                    {
                        _paused = nextPaused;
                        _pauseRevision++;
                        PauseStateMsg pMsg = BuildPauseStateMsg();
                        foreach (var sess in _sessionsById.Values)
                        {
                            if (sess.Stage == PeerJoinStage.Playing)
                                _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, pMsg);
                        }
                    }
                    return "Paused=" + _paused;
                }

                case "kick":
                {
                    string targetArg = UnwrapQuotes(arg);
                    if (string.IsNullOrWhiteSpace(targetArg))
                        return "Usage: kick <netId|playerName|playerId>";
                    if (uint.TryParse(targetArg, out uint kickNetId) && _sessionsByNetId.TryGetValue(kickNetId, out WorldClientSession kSess))
                    {
                        _transport.DisconnectPeer(kSess.SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                        OnPeerDisconnected(kSess.SessionId, "admin-kick");
                        return "Kicked NetId " + kickNetId;
                    }
                    if (IdentityStore.TryNormalizePersistentIdentifier(targetArg, out string normKickId) &&
                        (Guid.TryParse(normKickId, out Guid kickPid) || IdentityStore.TryDerivePlayerIdFromHexKey(normKickId, out kickPid)) &&
                        kickPid != Guid.Empty)
                    {
                        var pidSessions = new List<WorldClientSession>();
                        foreach (var sess in _sessionsById.Values)
                        {
                            if (sess.Stage != PeerJoinStage.Connected && sess.EffectivePlayerId == kickPid)
                                pidSessions.Add(sess);
                        }
                        if (pidSessions.Count > 0)
                        {
                            for (int i = 0; i < pidSessions.Count; i++)
                            {
                                _transport.DisconnectPeer(pidSessions[i].SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                                OnPeerDisconnected(pidSessions[i].SessionId, "admin-kick");
                            }
                            return "Kicked PlayerId " + kickPid.ToString("N");
                        }
                    }
                    var nameMatches = new List<WorldClientSession>();
                    foreach (var sess in _sessionsById.Values)
                    {
                        if (sess.Stage != PeerJoinStage.Connected &&
                            !string.IsNullOrEmpty(sess.EffectivePlayerName) &&
                            string.Equals(sess.EffectivePlayerName, targetArg, StringComparison.OrdinalIgnoreCase))
                        {
                            nameMatches.Add(sess);
                        }
                    }
                    if (nameMatches.Count == 1)
                    {
                        WorldClientSession target = nameMatches[0];
                        string targetName = SanitizeForLog(target.EffectivePlayerName);
                        uint targetNetId = target.NetId;
                        _transport.DisconnectPeer(target.SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                        OnPeerDisconnected(target.SessionId, "admin-kick");
                        return targetNetId != 0u
                            ? ("Kicked NetId " + targetNetId + " (\"" + targetName + "\")")
                            : ("Kicked \"" + targetName + "\"");
                    }
                    if (nameMatches.Count > 1)
                        return "Multiple players match \"" + SanitizeForLog(targetArg) + "\"; use kick <netId|playerId>.";
                    return "Unknown NetId or player name.";
                }

                case "reset-player":
                case "resetplayer":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                        return "Usage: reset-player <netId|playerName|playerId|pubKeyHex>";
                    if (!TryResolveTargetIdentifier(arg, out string resolvedId, out string idErr))
                        return idErr;
                    if ((!Guid.TryParse(resolvedId, out Guid targetPid) &&
                         !IdentityStore.TryDerivePlayerIdFromHexKey(resolvedId, out targetPid)) ||
                        targetPid == Guid.Empty)
                        return "Could not resolve target PlayerId.";

                    var toKick = new List<uint>();
                    foreach (var sess in _sessionsById.Values)
                    {
                        if (sess.EffectivePlayerId == targetPid)
                            toKick.Add(sess.SessionId);
                    }
                    var deferredDisconnects = new List<uint>();
                    for (int i = 0; i < toKick.Count; i++)
                    {
                        uint kickSid = toKick[i];
                        if (callerSessionId.HasValue && callerSessionId.Value == kickSid)
                            deferredDisconnects.Add(kickSid);
                        else
                            _transport.DisconnectPeer(kickSid, RejectReason.SessionLocked,
                                "Character reset by admin; reconnect to choose a new starting location.");
                        OnPeerDisconnected(kickSid, "admin-reset-player");
                    }
                    if (deferredDisconnects.Count > 0)
                    {
                        long disconnectAtMs = CurrentLogicMs() + 120L;
                        postReplyAction = () =>
                        {
                            for (int i = 0; i < deferredDisconnects.Count; i++)
                            {
                                _scheduledDisconnects.Add(new ScheduledPeerDisconnect
                                {
                                    SessionId = deferredDisconnects[i],
                                    ExecuteAtMs = disconnectAtMs,
                                    Reason = RejectReason.SessionLocked,
                                    Detail = "Character reset by admin; reconnect to choose a new starting location.",
                                });
                            }
                        };
                    }
                    if (toKick.Count > 0)
                        StepClustering(CurrentLogicMs(), forceRun: true);

                    PrunePlayerCrewInvites(targetPid);

                    int housesBeforeReset = Database.OwnedHouses.Count;
                    var preResetVessels = new List<VesselRecord>(Database.Vessels.Count);
                    foreach (VesselRecord curVr in Database.Vessels.Values)
                    {
                        if (curVr != null)
                            preResetVessels.Add(curVr);
                    }
                    var preResetWorldItemIds = new List<uint>();
                    foreach (ItemRecord curIr in Database.Items.Values)
                    {
                        if (curIr != null &&
                            curIr.Placement != ItemPlacementKind.Tombstone &&
                            curIr.Placement != ItemPlacementKind.PlayerBelt)
                        {
                            preResetWorldItemIds.Add(curIr.ItemId);
                        }
                    }
                    bool resetOk = Economy.ResetPlayer(
                        targetPid,
                        boatIdx => Handovers.HasActiveHandover(boatIdx),
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        out string summary,
                        out string resetErr);
                    if (!resetOk)
                        return toKick.Count > 0 ? ("Disconnected active session; " + resetErr) : resetErr;

                    var deletedResetVessels = new List<VesselRecord>();
                    for (int vi = 0; vi < preResetVessels.Count; vi++)
                    {
                        VesselRecord oldV = preResetVessels[vi];
                        if (!Database.Vessels.ContainsKey(oldV.VesselId))
                        {
                            deletedResetVessels.Add(oldV);
                            InvalidateRefitLeasesForBoat(oldV.BoatIndex);
                            _lastFarStateTickByBoat.Remove(oldV.BoatIndex);
                        }
                    }

                    PruneOrphanedRefitLeases();
                    Handovers.PurgeMissingVessels(Database);
                    var modDeleteDeltas = ModApi != null ? new List<ModStateDeltaEntry>() : null;
                    if (ModApi != null)
                        ModApi.PruneOrphanedState(Database, modDeleteDeltas);

                    StepClustering(CurrentLogicMs(), forceRun: true);
                    for (int idx = 0; idx < preResetWorldItemIds.Count; idx++)
                    {
                        uint iid = preResetWorldItemIds[idx];
                        if (Database.Items.TryGetValue(iid, out ItemRecord curItem) &&
                            curItem != null &&
                            curItem.Placement != ItemPlacementKind.Tombstone)
                            continue;
                        var dso = new DespawnObjectMsg
                        {
                            Kind = (byte)NetObjKind.Item,
                            InstanceId = unchecked((int)iid),
                        };
                        var resetItemRecipients = new List<WorldClientSession>(_sessionsById.Values);
                        for (int ri = 0; ri < resetItemRecipients.Count; ri++)
                        {
                            WorldClientSession playingSess = resetItemRecipients[ri];
                            if (playingSess.Stage == PeerJoinStage.Playing ||
                                playingSess.Stage == PeerJoinStage.WaitingCatchUpAck)
                                _transport.SendToPeer(playingSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, dso);
                            else if (playingSess.Stage == PeerJoinStage.LoadingBootstrap)
                                EnqueueCatchUp(playingSess, PeerExt.InteractiveChannel, dso);
                        }
                    }
                    for (int vi = 0; vi < deletedResetVessels.Count; vi++)
                    {
                        VesselRecord delVr = deletedResetVessels[vi];
                        if (delVr.BoatIndex == 0)
                            continue;
                        var removedMsg = new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                            Succeeded = true,
                            BoatIndex = delVr.BoatIndex,
                            VesselId = delVr.VesselId,
                            OwnerCrewId = delVr.OwnerCrewId,
                            ErrorReason = "reset",
                        };
                        var resetVesselRecipients = new List<WorldClientSession>(_sessionsById.Values);
                        for (int ri = 0; ri < resetVesselRecipients.Count; ri++)
                        {
                            WorldClientSession playingSess = resetVesselRecipients[ri];
                            if (playingSess.Stage == PeerJoinStage.Playing ||
                                playingSess.Stage == PeerJoinStage.WaitingCatchUpAck)
                                _transport.SendToPeer(playingSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, removedMsg);
                            else if (playingSess.Stage == PeerJoinStage.LoadingBootstrap)
                                EnqueueCatchUp(playingSess, PeerExt.InteractiveChannel, removedMsg);
                        }
                    }
                    if (modDeleteDeltas != null && modDeleteDeltas.Count > 0)
                        BroadcastModDeltas(1u, modDeleteDeltas);
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count != housesBeforeReset)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return summary;
                }

                case "ban":
                {
                    if (!TryResolveTargetIdentifier(arg, out string banId, out string err))
                        return string.IsNullOrWhiteSpace(arg) ? "Usage: ban <netId|playerId|pubKeyHex>" : err;
                    Identity.Ban(banId);
                    if (!IdentityStore.ContainsMatchingIdentifier(Config.BlacklistIds, banId))
                    {
                        Config.BlacklistIds.Add(banId);
                        SaveConfigSafe();
                    }
                    var toKick = new List<uint>();
                    foreach (var sess in _sessionsById.Values)
                    {
                        if (Identity.IsBanned(sess.EffectivePlayerId, sess.EffectivePubKeyHex))
                            toKick.Add(sess.SessionId);
                    }
                    for (int i = 0; i < toKick.Count; i++)
                    {
                        _transport.DisconnectPeer(toKick[i], RejectReason.SessionLocked, "Banned by operator.");
                        OnPeerDisconnected(toKick[i], "admin-ban");
                    }
                    return "Banned identifier " + banId;
                }

                case "unban":
                case "pardon":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                        return "Usage: unban <playerId|pubKeyHex>";
                    string lookup = arg.Trim();
                    string err = "";
                    bool resolved = IdentityStore.TryNormalizePersistentIdentifier(lookup, out string norm) ||
                                    TryResolveTargetIdentifier(lookup, out norm, out err);
                    if (!resolved)
                        norm = lookup;
                    bool memRemoved = Identity.Unban(norm);
                    int cfgRemoved = IdentityStore.RemoveMatchingIdentifier(Config.BlacklistIds, norm);
                    if (cfgRemoved > 0) SaveConfigSafe();
                    if (memRemoved || cfgRemoved > 0)
                        return "Unbanned identifier " + SanitizeForLog(norm, 80);
                    return resolved
                        ? ("Identifier not found in ban list: " + norm)
                        : err;
                }

                case "bans":
                case "banlist":
                    return (Config.BlacklistIds == null || Config.BlacklistIds.Count == 0)
                        ? "Ban list is empty."
                        : ("Banned (" + Config.BlacklistIds.Count + "): " + string.Join(", ", Config.BlacklistIds));

                case "op":
                {
                    if (!TryResolveTargetIdentifier(arg, out string opId, out string err))
                        return string.IsNullOrWhiteSpace(arg) ? "Usage: op <netId|playerId|pubKeyHex>" : err;
                    Identity.GrantAdmin(opId);
                    if (!IdentityStore.ContainsMatchingIdentifier(Config.AdminIds, opId))
                    {
                        Config.AdminIds.Add(opId);
                        SaveConfigSafe();
                    }
                    BroadcastCrewRosterToAllPlaying();
                    return "Granted admin to " + opId;
                }

                case "deop":
                {
                    string lookup = UnwrapQuotes(arg);
                    if (string.IsNullOrWhiteSpace(lookup))
                        return "Usage: deop <netId|playerId|pubKeyHex>";
                    bool resolved = TryResolveTargetIdentifier(lookup, out string deopId, out string err);
                    if (!resolved)
                        deopId = lookup;
                    bool memRemoved = Identity.RevokeAdmin(deopId);
                    int cfgRemoved = IdentityStore.RemoveMatchingIdentifier(Config.AdminIds, deopId);
                    if (cfgRemoved > 0) SaveConfigSafe();
                    if (memRemoved || cfgRemoved > 0)
                    {
                        BroadcastCrewRosterToAllPlaying();
                        return "Revoked admin from " + SanitizeForLog(deopId, 80);
                    }
                    return resolved
                        ? ("Admin not found: " + deopId)
                        : err;
                }

                case "ops":
                case "admins":
                    return (Config.AdminIds == null || Config.AdminIds.Count == 0)
                        ? "Admin list is empty."
                        : ("Admins (" + Config.AdminIds.Count + "): " + string.Join(", ", Config.AdminIds));

                case "whitelist":
                {
                    string[] sub = string.IsNullOrWhiteSpace(arg)
                        ? Array.Empty<string>()
                        : arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    string action = sub.Length > 0 ? sub[0].ToLowerInvariant() : "list";
                    string target = sub.Length > 1 ? sub[1].Trim() : "";
                    if (action == "list")
                    {
                        return (Config.WhitelistIds == null || Config.WhitelistIds.Count == 0)
                            ? "Whitelist is empty (all players allowed)."
                            : ("Whitelist (" + Config.WhitelistIds.Count + "): " + string.Join(", ", Config.WhitelistIds));
                    }
                    if (action == "add")
                    {
                        if (!TryResolveTargetIdentifier(target, out string wlId, out string err))
                            return string.IsNullOrWhiteSpace(target) ? "Usage: whitelist add <netId|playerId|pubKeyHex>" : err;
                        Identity.AddWhitelist(wlId);
                        if (!IdentityStore.ContainsMatchingIdentifier(Config.WhitelistIds, wlId))
                        {
                            Config.WhitelistIds.Add(wlId);
                            SaveConfigSafe();
                        }
                        DisconnectNonWhitelistedPeers();
                        return "Added to whitelist: " + wlId;
                    }
                    if (action == "remove")
                    {
                        string removeTarget = UnwrapQuotes(target);
                        if (string.IsNullOrWhiteSpace(removeTarget))
                            return "Usage: whitelist remove <netId|playerId|pubKeyHex>";
                        bool resolved = TryResolveTargetIdentifier(removeTarget, out string wlRemoveId, out string err);
                        if (!resolved)
                            wlRemoveId = removeTarget;
                        bool memRemoved = Identity.RemoveWhitelist(wlRemoveId);
                        int cfgRemoved = IdentityStore.RemoveMatchingIdentifier(Config.WhitelistIds, wlRemoveId);
                        if (cfgRemoved > 0) SaveConfigSafe();
                        DisconnectNonWhitelistedPeers();
                        if (memRemoved || cfgRemoved > 0)
                            return "Removed from whitelist: " + SanitizeForLog(wlRemoveId, 80);
                        return resolved
                            ? ("Not in whitelist: " + wlRemoveId)
                            : err;
                    }
                    return "Usage: whitelist [list|add <netId|playerId>|remove <netId|playerId>]";
                }

                case "drain":
                    if (string.IsNullOrEmpty(arg) ||
                        string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        _draining = true;
                        DisconnectPendingHandshakeSessionsForDrain();
                        return "Draining server; new joins disabled.";
                    }
                    if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        _draining = false;
                        return "Drain cancelled; new joins enabled.";
                    }
                    return "Usage: drain [on|off]";

                case "stop":
                    _draining = true;
                    DisconnectPendingHandshakeSessionsForDrain();
                    return "Draining server; new joins disabled (use server console 'stop' or SIGTERM to exit process).";

                default:
                    if (PluginHost != null && PluginHost.PluginCount > 0)
                    {
                        var cmdCtx = new AdminCommandContext
                        {
                            CommandLine = commandLine,
                            Command = cmd,
                            Arguments = arg,
                        };
                        if (PluginHost.TryHandleAdminCommand(cmdCtx))
                            return cmdCtx.Reply ?? "";
                    }
                    return "Unknown command: " + cmd + " (type 'help' for commands)";
            }
        }

        public void PollNetwork()
        {
            if (_disposed) return;
            if (_transport is LiteNetLibWorldTransport liteNet)
                liteNet.PollEvents();
        }

        private void FlushScheduledDisconnects(long nowMs)
        {
            if (_scheduledDisconnects.Count == 0) return;
            for (int i = _scheduledDisconnects.Count - 1; i >= 0; i--)
            {
                ScheduledPeerDisconnect d = _scheduledDisconnects[i];
                if (nowMs >= d.ExecuteAtMs)
                {
                    _scheduledDisconnects.RemoveAt(i);
                    _transport.DisconnectPeer(d.SessionId, d.Reason, d.Detail);
                }
            }
        }

        private void AdvanceDiceTables(long nowMs)
        {
            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<AdvancedDiceTable> advanced = Dice.AdvanceTables(nowMs, wallNowMs);
            if (advanced == null) return;
            for (int i = 0; i < advanced.Count; i++)
            {
                AdvancedDiceTable entry = advanced[i];
                BroadcastDiceTableState(entry.BubbleId, entry.TableId, syncSeatedWallets: entry.Completed, sendBaseline: entry.Removed);
                if (entry.Removed)
                    Dice.PurgeIfRemoved(entry.TableId);
            }
        }

        private string ExecuteCrewAdminCommand(string arg)
        {
            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string[] args = SplitQuotedTokens(arg);
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";

            if (sub == "list")
            {
                var sb = new StringBuilder();
                sb.Append("Crews (mode=").Append(Config.NormalizedCrewMode)
                  .Append(", total=").Append(Database.Crews.Count).Append("):");
                var crews = new List<CrewRecord>(Database.Crews.Values);
                crews.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                for (int i = 0; i < crews.Count; i++)
                {
                    CrewRecord c = crews[i];
                    string leaderName = c.LeaderPlayerId != Guid.Empty && Database.Players.TryGetValue(c.LeaderPlayerId, out PlayerRecord lpr)
                        ? SanitizeForLog(lpr.Name)
                        : "-";
                    sb.Append('\n')
                      .Append("  [").Append(c.CrewId.ToString("N").Substring(0, 8)).Append("] ")
                      .Append('"').Append(SanitizeForLog(c.Name)).Append('"')
                      .Append(c.IsGlobalSingleCrew ? " (global)" : (!c.IsExplicitTeam && c.MemberPlayerIds.Count <= 1 ? " (solo)" : " (team)"))
                      .Append(" members=").Append(c.MemberPlayerIds.Count)
                      .Append(" boats=").Append(c.OwnedVesselIds.Count)
                      .Append(" sharedTreasury=").Append(c.UseSharedTreasury)
                      .Append(" treasury=[").Append(string.Join(",", c.Treasury ?? new int[4])).Append(']')
                      .Append(" leader=").Append(leaderName);
                }
                return sb.ToString();
            }

            if (sub == "rename-boat" || sub == "rename_boat")
            {
                if (args.Length < 3)
                    return "Usage: crew rename-boat <boatIndex|vesselId> <newName|clear>";
                string targetTok = UnwrapQuotes(args[1]);
                Guid vGuid = Guid.Empty;
                if (!ushort.TryParse(targetTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort bIdx) || bIdx == 0)
                {
                    if (!Guid.TryParse(targetTok, out vGuid) || vGuid == Guid.Empty)
                        return "Usage: crew rename-boat <boatIndex|vesselId> <newName|clear>";
                }
                string rawBoatName = string.Join(" ", args, 2, args.Length - 2);
                if (string.Equals(rawBoatName.Trim(), "clear", StringComparison.OrdinalIgnoreCase))
                    rawBoatName = "";
                if (!Economy.RenameCrewVessel(Guid.Empty, vGuid, bIdx, rawBoatName, bypassAuth: true, wallNowMs, out VesselRecord renamedVr, out string err))
                    return err;
                BroadcastCrewRosterToAllPlaying();
                return string.IsNullOrEmpty(renamedVr.CustomName)
                    ? ("Cleared custom name on vessel #" + renamedVr.BoatIndex + " (" + WorldPortCatalog.DescribeHull(renamedVr.PrefabIndex) + ").")
                    : ("Renamed vessel #" + renamedVr.BoatIndex + " to \"" + SanitizeForLog(renamedVr.CustomName, VesselManifestDto.MaxCustomNameChars) + "\".");
            }

            if (Config.IsSingleCrewMode)
                return "Crew mutations are disabled in single_crew mode.";

            if (sub == "create")
            {
                if (args.Length < 2) return "Usage: crew create <leaderIdOrName> [crewName] [on|off]";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord leader, out string pErr))
                    return pErr;
                string rawName = args.Length >= 3 ? (args[2] ?? "").Trim() : "";
                string crewName = rawName.Length > 0 ? rawName : (leader.Name + "'s Crew");
                if (crewName.Length > 40) crewName = crewName.Substring(0, 40);
                bool shared = Database.Crews.TryGetValue(leader.CrewId, out CrewRecord existingCrew) && existingCrew.UseSharedTreasury;
                if (args.Length >= 4)
                {
                    if (string.Equals(args[3], "on", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(args[3], "true", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(args[3], "1", StringComparison.Ordinal))
                        shared = true;
                    else if (string.Equals(args[3], "off", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(args[3], "false", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(args[3], "0", StringComparison.Ordinal))
                        shared = false;
                    else
                        return "Usage: crew create <leaderIdOrName> [crewName] [on|off]";
                }
                if (!Economy.CreateOrRenameCrew(leader.PlayerId, crewName, shared, wallNowMs, out string err))
                    return err;
                BroadcastWalletStateToCrew(leader.PlayerId);
                BroadcastCrewRosterToAllPlaying();
                return "Crew \"" + SanitizeForLog(crewName) + "\" updated for " + SanitizeForLog(leader.Name) + ".";
            }

            if (sub == "join")
            {
                if (args.Length < 3) return "Usage: crew join <playerIdOrName> <crewIdOrName>";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord pr, out string pErr))
                    return pErr;
                if (!TryResolveCrewRecord(args[2], out CrewRecord targetCrew, out string cErr))
                    return cErr;
                Guid prevCrew = pr.CrewId;
                if (!Economy.JoinCrew(pr.PlayerId, targetCrew.CrewId, wallNowMs, out string err))
                    return err;
                FlushPendingCargoChanges();
                BroadcastWalletStateToCrew(pr.PlayerId);
                BroadcastCrewRosterToAllPlaying();
                BroadcastCrewMissions(targetCrew.CrewId, 0u, false, 0, 0, 0, 0, false);
                if (prevCrew != Guid.Empty && prevCrew != targetCrew.CrewId)
                    BroadcastCrewMissions(prevCrew, 0u, false, 0, 0, 0, 0, false);
                if (Database.OwnedHouses.Count > 0)
                    BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                return "Moved " + SanitizeForLog(pr.Name) + " to crew \"" + SanitizeForLog(targetCrew.Name) + "\".";
            }

            if (sub == "leave" || sub == "kick")
            {
                if (args.Length < 2) return "Usage: crew leave <playerIdOrName>";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord pr, out string pErr))
                    return pErr;
                Guid prevCrew = pr.CrewId;
                if (!Economy.LeaveCrewToSolo(Guid.Empty, pr.PlayerId, bypassLeaderCheck: true, wallNowMs, out string err))
                    return err;
                FlushPendingCargoChanges();
                if (_onlineSessionByPlayerId.TryGetValue(pr.PlayerId, out uint pSessId) &&
                    _sessionsById.TryGetValue(pSessId, out WorldClientSession pSess) &&
                    pSess.Stage == PeerJoinStage.Playing)
                {
                    SendPersonalWalletSnapshot(pSess);
                    SendCrewRosterToSession(pSess);
                    SendCrewMissionsToSession(pSess);
                }
                if (prevCrew != Guid.Empty) BroadcastWalletStateForCrewId(prevCrew);
                BroadcastCrewRosterToAllPlaying();
                if (Database.OwnedHouses.Count > 0)
                    BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                return "Moved " + SanitizeForLog(pr.Name) + " to an independent solo crew.";
            }

            if (sub == "leader")
            {
                if (args.Length < 2) return "Usage: crew leader <playerIdOrName>";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord pr, out string pErr))
                    return pErr;
                if (!Economy.PromoteCrewLeader(Guid.Empty, pr.PlayerId, bypassLeaderCheck: true, wallNowMs, out string err))
                    return err;
                BroadcastCrewRosterToAllPlaying();
                return SanitizeForLog(pr.Name) + " is now crew leader.";
            }

            if (sub == "treasury")
            {
                if (args.Length < 3) return "Usage: crew treasury <crewIdOrName> <on|off>";
                if (!TryResolveCrewRecord(args[1], out CrewRecord crew, out string cErr))
                    return cErr;
                bool enable = string.Equals(args[2], "on", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(args[2], "true", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(args[2], "1", StringComparison.Ordinal);
                if (!Economy.SetCrewSharedTreasury(Guid.Empty, crew.CrewId, enable, bypassLeaderCheck: true, wallNowMs, out string err))
                    return err;
                BroadcastWalletStateForCrewId(crew.CrewId);
                BroadcastCrewRosterToAllPlaying();
                return "Shared treasury " + (enable ? "enabled" : "disabled") + " for crew \"" + SanitizeForLog(crew.Name) + "\".";
            }

            if (sub == "assign-boat")
            {
                if (args.Length < 3 || !ushort.TryParse(args[1], out ushort boatIdx))
                    return "Usage: crew assign-boat <boatIndex> <crewIdOrName|none>";
                Guid targetCrewId = Guid.Empty;
                string targetName = "Unowned";
                if (!string.Equals(args[2], "none", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryResolveCrewRecord(args[2], out CrewRecord crew, out string cErr))
                        return cErr;
                    targetCrewId = crew.CrewId;
                    targetName = SanitizeForLog(crew.Name);
                }
                if (!Economy.AssignVesselToCrew(boatIdx, targetCrewId, wallNowMs, out string err))
                    return err;
                InvalidateRefitLeasesForBoat(boatIdx);
                BroadcastCrewRosterToAllPlaying();
                return "Assigned vessel #" + boatIdx + " to " + targetName + ".";
            }

            return "Usage: crew [list|create|join|leave|leader|treasury|assign-boat|rename-boat]";
        }

        private bool TryResolvePlayerRecord(string raw, out PlayerRecord player, out string error)
        {
            player = null;
            error = null;
            string token = UnwrapQuotes(raw);
            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Missing player identifier.";
                return false;
            }
            if (uint.TryParse(token, out uint netId) &&
                _sessionsByNetId.TryGetValue(netId, out WorldClientSession netSess) &&
                Database.Players.TryGetValue(netSess.PlayerId, out player))
            {
                return true;
            }
            if (Guid.TryParse(token, out Guid pid) && Database.Players.TryGetValue(pid, out player))
                return true;

            if (IdentityStore.TryDerivePlayerIdFromHexKey(token, out Guid pubKeyPid) &&
                Database.Players.TryGetValue(pubKeyPid, out player))
            {
                return true;
            }

            var exactMatches = new List<PlayerRecord>();
            var prefixMatches = new List<PlayerRecord>();
            foreach (var p in Database.Players.Values)
            {
                if (p == null) continue;
                if (string.Equals(p.Name, token, StringComparison.OrdinalIgnoreCase))
                    exactMatches.Add(p);
                else if (p.PlayerId.ToString("N").StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    prefixMatches.Add(p);
            }
            if (exactMatches.Count == 1) { player = exactMatches[0]; return true; }
            if (exactMatches.Count > 1)
            {
                error = "Multiple players share name \"" + SanitizeForLog(token) + "\"; specify NetId or PlayerId.";
                return false;
            }
            if (prefixMatches.Count == 1) { player = prefixMatches[0]; return true; }
            if (prefixMatches.Count > 1)
            {
                error = "Ambiguous PlayerId prefix \"" + SanitizeForLog(token) + "\".";
                return false;
            }
            error = "Player not found: " + SanitizeForLog(token);
            return false;
        }

        private bool TryResolveCrewRecord(string raw, out CrewRecord crew, out string error)
        {
            crew = null;
            error = null;
            string token = UnwrapQuotes(raw);
            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Missing crew identifier.";
                return false;
            }
            if (Guid.TryParse(token, out Guid cid) && Database.Crews.TryGetValue(cid, out crew))
                return true;
            var exactMatches = new List<CrewRecord>();
            var prefixMatches = new List<CrewRecord>();
            foreach (var c in Database.Crews.Values)
            {
                if (c == null) continue;
                if (string.Equals(c.Name, token, StringComparison.OrdinalIgnoreCase))
                    exactMatches.Add(c);
                else if (c.CrewId.ToString("N").StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    prefixMatches.Add(c);
            }
            if (exactMatches.Count == 1) { crew = exactMatches[0]; return true; }
            if (exactMatches.Count > 1)
            {
                error = "Multiple crews share name \"" + SanitizeForLog(token) + "\"; specify CrewId.";
                return false;
            }
            if (prefixMatches.Count == 1) { crew = prefixMatches[0]; return true; }
            if (prefixMatches.Count > 1)
            {
                error = "Ambiguous CrewId prefix \"" + SanitizeForLog(token) + "\".";
                return false;
            }
            error = "Crew not found: " + SanitizeForLog(token);
            return false;
        }

        private static string[] SplitQuotedTokens(string raw)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            var cur = new StringBuilder();
            bool inQuotes = false;
            bool tokenStarted = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    tokenStarted = true;
                    continue;
                }
                if (char.IsWhiteSpace(ch) && !inQuotes)
                {
                    if (tokenStarted || cur.Length > 0)
                    {
                        result.Add(cur.ToString());
                        cur.Length = 0;
                        tokenStarted = false;
                    }
                    continue;
                }
                cur.Append(ch);
                tokenStarted = true;
            }
            if (tokenStarted || cur.Length > 0)
                result.Add(cur.ToString());
            return result.ToArray();
        }

        public void Tick(long nowMs)
        {
            if (_disposed) return;
            long clockNow = ClockMs;
            if (nowMs > clockNow + _logicOffsetMs)
                _logicOffsetMs = nowMs - clockNow;
            long logicNowMs = Math.Max(1L, clockNow + _logicOffsetMs);

            PollNetwork();
            FlushScheduledDisconnects(logicNowMs);

            float timeScaleMult = UpdateServerSleepState(
                logicNowMs,
                out _,
                out _,
                out bool sleepAllRested,
                out bool sleepAllMorningWindow,
                out bool sleepStateChanged);

            if (!_paused && (!Config.PauseWhenEmpty || PlayingCount > 0))
            {
                Database.ServerTick++;
                // Sailwind SaveContainer.time / Sun.sun.globalTime is measured in hours [0..24), 24 min real-time per day.
                int tps = Math.Max(1, Math.Min(60, Config.TicksPerSecond));
                float deltaHours = timeScaleMult / (tps * WorldClockStateMsg.SecondsPerGameHour);
                float prevTimeOfDay = Database.TimeOfDay;
                Database.TimeOfDay += deltaHours;
                if (_serverSleepWarpActive)
                    _warpSleptGameHours += deltaHours;
                while (Database.TimeOfDay >= 24f)
                {
                    Database.TimeOfDay -= 24f;
                    Database.GameDay++;
                    double nowHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
                    var expiredSpots = new List<int>();
                    foreach (var spot in _forageRespawnHours)
                        if (spot.Value <= nowHours) expiredSpots.Add(spot.Key);
                    foreach (int spot in expiredSpots) _forageRespawnHours.Remove(spot);
                }
                if (_serverSleepWarpActive)
                    CheckServerSleepWarpCompletion(logicNowMs, prevTimeOfDay, sleepAllRested, sleepAllMorningWindow, ref sleepStateChanged);
            }

            PumpTemplateTransfers(logicNowMs);
#if !THUNDERSTORE
            ModSharing?.PumpUploads(_sessionsById, _transport, logicNowMs, _draining);
#endif
            CheckLoadingDeadlines(logicNowMs);
            AdvanceDiceTables(logicNowMs);
            ModRouter?.PumpMaintenance(logicNowMs);

            if (PluginHost != null && PluginHost.PluginCount > 0)
            {
                double dtSec = _lastPluginTickMs > 0 ? Math.Max(0.0, Math.Min(1.0, (logicNowMs - _lastPluginTickMs) / 1000.0)) : 0.0;
                _lastPluginTickMs = logicNowMs;
                PluginHost.TickAll(Database.ServerTick, dtSec);
            }

            if (logicNowMs - _lastClusterTickMs >= 250)
            {
                _lastClusterTickMs = logicNowMs;
                if (_pendingCrewInvites.Count > 0) RefreshPendingCrewInvites(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                StepClustering(logicNowMs, forceRun: false);
            }

            if (Config.StoreIdleStarterBoatAfterDays > 0 &&
                (_lastIdleStarterSweepMs == 0L || logicNowMs - _lastIdleStarterSweepMs >= IdleStarterSweepIntervalMs))
            {
                _lastIdleStarterSweepMs = logicNowMs;
                SweepIdleStarterBoats(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), logicNowMs);
            }

            var timeouts = Handovers.PollTimeouts(logicNowMs, Config.HandoverTimeoutMs, Database);
            DispatchHandoverSnapshots(timeouts);

            long cpIntervalMs = Math.Max(5, Config.CheckpointIntervalSeconds) * 1000L;
            if (_lastCheckpointMs == 0) _lastCheckpointMs = logicNowMs;
            if (logicNowMs - _lastCheckpointMs >= cpIntervalMs)
            {
                _lastCheckpointMs = logicNowMs;
                WriteAndPruneCheckpoint();
            }

            if (sleepStateChanged || _lastClockBroadcastMs < 0L || logicNowMs - _lastClockBroadcastMs >= 1000L)
            {
                _lastClockBroadcastMs = logicNowMs;
                BroadcastWorldClockState(logicNowMs);
            }
        }

        private static void UpdateStarterHarbourLeftFlag(VesselRecord vr)
        {
            if (vr == null || !vr.IsStarterVessel || vr.HasLeftStarterHarbour)
                return;
            int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));
            WorldDatabase.GetRegionStarterSpec(region, out _, out Vector3 pierBoatPos, out _, out _, out _, out _, out _, out _, out _, out _);
            if ((vr.RealPos - pierBoatPos).sqrMagnitude > StarterHarbourRadiusMeters * StarterHarbourRadiusMeters)
                vr.HasLeftStarterHarbour = true;
        }

        public int SweepIdleStarterBoats(long wallNowMs, long logicNowMs)
        {
            if (Config.StoreIdleStarterBoatAfterDays <= 0 || Config.IsSingleCrewMode)
                return 0;

            long thresholdMs = (long)Config.StoreIdleStarterBoatAfterDays * 86400000L;
            var candidates = new List<VesselRecord>(Database.Vessels.Values);
            int storedCount = 0;

            for (int i = 0; i < candidates.Count; i++)
            {
                VesselRecord v = candidates[i];
                if (v == null || v.IsStored || !v.IsStarterVessel || v.HasLeftStarterHarbour ||
                    v.OwnerCrewId == Guid.Empty || v.ActiveYardVisitId != Guid.Empty ||
                    Handovers.HasActiveHandover(v.BoatIndex))
                    continue;

                UpdateStarterHarbourLeftFlag(v);
                if (v.HasLeftStarterHarbour)
                    continue;

                if (!Database.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord ownerCrew) ||
                    ownerCrew == null || ownerCrew.IsGlobalSingleCrew)
                    continue;

                bool occupiedOrCrewOnline = false;
                foreach (var s in _sessionsById.Values)
                {
                    if (s == null)
                        continue;
                    if (s.AboardBoatIndex == v.BoatIndex)
                    {
                        occupiedOrCrewOnline = true;
                        break;
                    }
                    if (s.PlayerId != Guid.Empty &&
                        Database.Players.TryGetValue(s.PlayerId, out PlayerRecord opr) &&
                        opr != null)
                    {
                        if (opr.CrewId == v.OwnerCrewId ||
                            (opr.SupportKind == SupportAnchorKind.Vessel && opr.SupportVesselId == v.VesselId))
                        {
                            occupiedOrCrewOnline = true;
                            break;
                        }
                    }
                }
                if (occupiedOrCrewOnline)
                    continue;

                long latestOwnerActivityMs = 0L;
                bool anyCrewMemberOnline = false;
                if (v.OriginalOwnerPlayerId != Guid.Empty &&
                    Database.Players.TryGetValue(v.OriginalOwnerPlayerId, out PlayerRecord origOwner) &&
                    origOwner != null &&
                    origOwner.CrewId == v.OwnerCrewId)
                {
                    if (origOwner.IsOnline)
                        anyCrewMemberOnline = true;
                    latestOwnerActivityMs = Math.Max(latestOwnerActivityMs, origOwner.LastSeenUtcMs);
                }
                for (int m = 0; m < ownerCrew.MemberPlayerIds.Count; m++)
                {
                    if (Database.Players.TryGetValue(ownerCrew.MemberPlayerIds[m], out PlayerRecord mpr) && mpr != null)
                    {
                        if (mpr.IsOnline)
                        {
                            anyCrewMemberOnline = true;
                            break;
                        }
                        if (mpr.LastSeenUtcMs > latestOwnerActivityMs)
                            latestOwnerActivityMs = mpr.LastSeenUtcMs;
                    }
                }
                latestOwnerActivityMs = Math.Max(latestOwnerActivityMs, v.LastManualRestoreUtcMs);
                if (anyCrewMemberOnline || latestOwnerActivityMs <= 0L || wallNowMs - latestOwnerActivityMs < thresholdMs)
                    continue;

                var attachedItemIds = new List<uint>();
                foreach (var item in Database.Items.Values)
                {
                    if (item != null &&
                        item.Placement != ItemPlacementKind.Tombstone &&
                        Database.IsItemAttachedToVessel(item, v.VesselId))
                    {
                        attachedItemIds.Add(item.ItemId);
                    }
                }

                if (!Economy.StoreIdleStarterVessel(v.VesselId, wallNowMs, out VesselRecord storedVr) || storedVr == null)
                    continue;

                InvalidateRefitLeasesForBoat(storedVr.BoatIndex);
                _lastFarStateTickByBoat.Remove(storedVr.BoatIndex);
                Handovers.PurgeMissingVessels(Database);

                var recipients = new List<WorldClientSession>(_sessionsById.Values);
                var storedNotice = new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                    Succeeded = true,
                    BoatIndex = storedVr.BoatIndex,
                    VesselId = storedVr.VesselId,
                    OwnerCrewId = storedVr.OwnerCrewId,
                    ErrorReason = "stored",
                };
                for (int ri = 0; ri < recipients.Count; ri++)
                {
                    WorldClientSession s = recipients[ri];
                    if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                        _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, storedNotice);
                    else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(s, PeerExt.InteractiveChannel, storedNotice);
                }
                for (int idx = 0; idx < attachedItemIds.Count; idx++)
                {
                    var dso = new DespawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item,
                        InstanceId = unchecked((int)attachedItemIds[idx]),
                    };
                    for (int ri = 0; ri < recipients.Count; ri++)
                    {
                        WorldClientSession s = recipients[ri];
                        if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, dso);
                        else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                            EnqueueCatchUp(s, PeerExt.InteractiveChannel, dso);
                    }
                }

                storedCount++;
                EmitLog("[StarterStorage] Stored idle untouched starter boat #" + storedVr.BoatIndex +
                    " after " + Config.StoreIdleStarterBoatAfterDays + " day(s) offline (preserved " +
                    attachedItemIds.Count + " item(s)).");
            }

            if (storedCount > 0)
            {
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
            }
            return storedCount;
        }

        public ClusterStepResult StepClustering(long nowMs, bool forceRun = false)
        {
            var prevLeaders = new Dictionary<ushort, uint>();
            var prevBubblesByNetId = new Dictionary<uint, uint>(_sessionsByNetId.Count);
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                for (int i = 0; i < bubble.SimulatedBoatIndices.Count; i++)
                    prevLeaders[bubble.SimulatedBoatIndices[i]] = bubble.LeaderNetId;
            }
            foreach (var kv in _sessionsByNetId)
                prevBubblesByNetId[kv.Key] = kv.Value.Routing.BubbleId;

            var playerInputs = new List<ClusterPlayerInput>();
            foreach (var s in _sessionsByNetId.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                Guid crewId = Database.Players.TryGetValue(s.PlayerId, out PlayerRecord pr) ? pr.CrewId : Guid.Empty;
                playerInputs.Add(new ClusterPlayerInput
                {
                    NetId = s.NetId,
                    PlayerId = s.PlayerId,
                    CrewId = crewId,
                    RealPos = s.Routing.RealPos,
                    RealVel = default(Vector3),
                    AboardBoatIndex = s.AboardBoatIndex,
                    RttP95Ms = s.PingMs,
                    JitterMs = s.JitterMs,
                    LossRate = s.LossRate,
                    IsLoadingOrTeleporting = s.Stage != PeerJoinStage.Playing,
                    DegradedHost = s.DegradedHost,
                    SettlingAfterJoin = s.Stage == PeerJoinStage.Playing && s.JoinedPlayingAtMs != 0 && (nowMs - s.JoinedPlayingAtMs) < 5000L,
                });
            }

            var vesselInputs = new List<ClusterVesselInput>();
            foreach (var v in Database.Vessels.Values)
            {
                if (v == null || v.IsStored) continue;
                vesselInputs.Add(new ClusterVesselInput
                {
                    VesselId = v.VesselId,
                    BoatIndex = v.BoatIndex,
                    OwnerCrewId = v.OwnerCrewId,
                    RealPos = v.RealPos,
                    RealVel = v.LinearVel,
                });
            }

            var hardEdges = new List<HardDependencyEdge>(_manualHardEdges);
            Handovers.CollectHardDependencyEdges(hardEdges);
            ModRouter?.CollectActiveHardEdges(nowMs, hardEdges);
            foreach (var v in Database.Vessels.Values)
            {
                if (v == null || v.IsStored) continue;
                for (int m = 0; m < v.Moorings.Count; m++)
                {
                    var mooring = v.Moorings[m];
                    if (mooring.IsActive && mooring.IsVesselTarget && mooring.TargetBoatIndex != 0)
                    {
                        hardEdges.Add(new HardDependencyEdge
                        {
                            Kind = HardDependencyKind.TowOrMooring,
                            BoatIndexA = v.BoatIndex,
                            BoatIndexB = mooring.TargetBoatIndex,
                        });
                    }
                }
            }

            ClusterStepResult step = Clusterer.Step(nowMs, playerInputs, vesselInputs, hardEdges);

            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double currentGameHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            var wokenVesselInfoByBoat = new Dictionary<ushort, double[]>();

            // Apply updated Parked vs Prewarming vs Simulated vessel states
            for (int i = 0; i < step.ParkedBoatIndices.Count; i++)
            {
                if (Database.TryGetVesselByBoatIndex(step.ParkedBoatIndices[i], out VesselRecord vr))
                {
                    vr.AssignedBubbleId = 0;
                    if (vr.SimState != VesselSimState.Parked)
                    {
                        vr.SimState = VesselSimState.Parked;
                        if (vr.ParkedAtUtcMs == 0L && (ModApi == null || !ModApi.HasParkedVessel(vr.VesselId)))
                        {
                            vr.ParkedAtUtcMs = wallNowMs;
                            ModApi?.RecordVesselParked(vr.VesselId, currentGameHours);
                        }
                    }
                }
            }

            var prewarmingBoats = new HashSet<ushort>();
            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                for (int p = 0; p < step.Bubbles[b].PrewarmBoatIndices.Count; p++)
                    prewarmingBoats.Add(step.Bubbles[b].PrewarmBoatIndices[p]);
            }
            foreach (ushort pBoat in prewarmingBoats)
            {
                if (Database.TryGetVesselByBoatIndex(pBoat, out VesselRecord vr) &&
                    !step.BoatToBubbleId.ContainsKey(pBoat))
                {
                    vr.AssignedBubbleId = 0;
                    vr.SimState = VesselSimState.Prewarming;
                }
            }

            var coldWakeManifestsByBubbleId = new Dictionary<uint, List<VesselManifestDto>>();
            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                ActiveBubble bubble = step.Bubbles[b];
                List<VesselManifestDto> coldList = null;
                for (int v = 0; v < bubble.SimulatedBoatIndices.Count; v++)
                {
                    ushort boatIdx = bubble.SimulatedBoatIndices[v];
                    if (Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr))
                    {
                        bool wasSimulated = vr.SimState == VesselSimState.Simulated;
                        if (!wasSimulated && ModApi != null)
                        {
                            ModApi.ClearVesselParked(vr.VesselId, currentGameHours, wallNowMs, out double elapsedGameHours, out double elapsedRealSec);
                            wokenVesselInfoByBoat[boatIdx] = new[] { elapsedGameHours, elapsedRealSec };
                        }
                        if (!wasSimulated && !Handovers.HasActiveHandover(boatIdx))
                        {
                            (coldList ?? (coldList = new List<VesselManifestDto>())).Add(BuildVesselManifest(vr));
                        }
                        vr.SimState = VesselSimState.Simulated;
                        vr.AssignedBubbleId = bubble.BubbleId;
                    }

                    if (prevLeaders.TryGetValue(boatIdx, out uint oldLeader) &&
                        oldLeader != 0u &&
                        oldLeader != bubble.LeaderNetId && bubble.LeaderNetId != 0u)
                    {
                        VesselHandoverFreezeMsg freeze = Handovers.BeginHandover(
                            boatIdx,
                            vr != null ? vr.VesselId : Guid.Empty,
                            bubble.BubbleId,
                            bubble.BubbleEpoch,
                            oldLeader,
                            bubble.LeaderNetId,
                            nowMs);

                        if (_sessionsByNetId.TryGetValue(oldLeader, out WorldClientSession oldLeaderSess))
                            _transport.SendToPeer(oldLeaderSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, freeze);
                    }
                }
                if (coldList != null && coldList.Count > 0)
                    coldWakeManifestsByBubbleId[bubble.BubbleId] = coldList;

                for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                {
                    uint netId = bubble.MemberNetIds[m];
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess))
                    {
                        sess.Routing.BubbleId = bubble.BubbleId;
                        sess.Routing.BubbleEpoch = bubble.BubbleEpoch;
                        sess.Routing.IsBubbleLeader = bubble.LeaderNetId == netId;
                        Dice.ReassignOwnerBubble(sess.PlayerId, netId, bubble.BubbleId, step.BoatToBubbleId);
                    }
                }
            }

            // Send cold-wakeup vessel manifests (moorings, anchor, ropes, wheel, damage) before BubbleAssign.
            var coldBoatIndicesByBubbleId = new Dictionary<uint, HashSet<ushort>>();
            foreach (var kv in coldWakeManifestsByBubbleId)
            {
                if (!Clusterer.CurrentBubbles.TryGetValue(kv.Key, out ActiveBubble b)) continue;
                var sentSet = new HashSet<ushort>();
                for (int i = 0; i < kv.Value.Count; i++)
                    sentSet.Add(kv.Value[i].BoatIndex);
                coldBoatIndicesByBubbleId[kv.Key] = sentSet;
                for (int m = 0; m < b.MemberNetIds.Count; m++)
                {
                    if (!_sessionsByNetId.TryGetValue(b.MemberNetIds[m], out WorldClientSession sess)) continue;
                    SendPrewarmManifestChunks(
                        sess,
                        sess.Stage == PeerJoinStage.LoadingBootstrap,
                        0u,
                        0,
                        0,
                        kv.Value,
                        null,
                        null,
                        nowMs);
                }
            }

            // Pass 1: Emit BubbleAssign for every changed bubble before any compat/sidecar/baseline messages.
            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                bool sentBubbleColdWake = coldBoatIndicesByBubbleId.TryGetValue(tr.BubbleId, out HashSet<ushort> coldSentSet);
                for (int m = 0; m < tr.MemberNetIds.Length; m++)
                {
                    uint netId = tr.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess)) continue;

                    bool joinedBubble = !prevBubblesByNetId.TryGetValue(netId, out uint prevBId) || prevBId != tr.BubbleId;
                    if (joinedBubble && tr.SimulatedBoatIndices != null && tr.SimulatedBoatIndices.Length > 0)
                    {
                        List<VesselManifestDto> missingClones = null;
                        for (int sb = 0; sb < tr.SimulatedBoatIndices.Length; sb++)
                        {
                            ushort boatIdx = tr.SimulatedBoatIndices[sb];
                            if (boatIdx < WorldDatabase.FirstClonedBoatIndex) continue;
                            if (sentBubbleColdWake && coldSentSet.Contains(boatIdx)) continue;
                            if (Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr))
                                (missingClones ?? (missingClones = new List<VesselManifestDto>())).Add(BuildVesselManifest(vr));
                        }
                        if (missingClones != null && missingClones.Count > 0)
                        {
                            SendPrewarmManifestChunks(
                                sess,
                                sess.Stage == PeerJoinStage.LoadingBootstrap,
                                0u,
                                0,
                                0,
                                missingClones,
                                null,
                                null,
                                nowMs);
                        }
                    }

                    bool isLeader = tr.LeaderNetId == netId;
                    var assign = new BubbleAssignMsg
                    {
                        BubbleId = tr.BubbleId,
                        BubbleEpoch = tr.BubbleEpoch,
                        LeaderNetId = tr.LeaderNetId,
                        Reason = tr.Reason,
                        MemberNetIds = tr.MemberNetIds,
                        SimulatedBoatIndices = isLeader ? tr.SimulatedBoatIndices : Array.Empty<ushort>(),
                        SlavedBoatIndices = isLeader ? Array.Empty<ushort>() : tr.SimulatedBoatIndices,
                    };

                    if (sess.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(sess, PeerExt.InteractiveChannel, assign);
                    else
                        _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, assign);

                    if (sess.Stage == PeerJoinStage.Playing &&
                        (!prevBubblesByNetId.TryGetValue(netId, out uint prevBubbleId) || prevBubbleId != tr.BubbleId))
                    {
                        ModCompat?.OnPeerMovedBubble(prevBubbleId, tr.BubbleId);
                    }
                }
            }

            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                // Include the members whose bubble ID survived the merge.
                bool changedBubble = Array.Exists(tr.MemberNetIds, netId =>
                    prevBubblesByNetId.TryGetValue(netId, out uint previous) && previous != 0u && previous != tr.BubbleId);
                if (!changedBubble) continue;
                foreach (uint netId in tr.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess) && sess.Stage == PeerJoinStage.Playing)
                        ReplayBubbleWorldState(sess, nowMs);
            }

            if (ModCompat != null)
            {
                var leaderByBubbleId = new Dictionary<uint, uint>(Clusterer.CurrentBubbles.Count);
                foreach (var kv in Clusterer.CurrentBubbles)
                    leaderByBubbleId[kv.Key] = kv.Value.LeaderNetId;
                ModCompat.OnActiveBubblesChanged(
                    new HashSet<uint>(Clusterer.CurrentBubbles.Keys),
                    leaderByBubbleId,
                    _transport,
                    BuildActiveModCompatPeers(),
                    prevBubblesByNetId);
            }

            // Pass 2: Emit bubble-scoped compat baselines, avatars, and dice baselines AFTER BubbleAssign and OnActiveBubblesChanged.
            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                for (int m = 0; m < tr.MemberNetIds.Length; m++)
                {
                    uint netId = tr.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess)) continue;
                    bool isLeader = tr.LeaderNetId == netId;

                    if (sess.Stage == PeerJoinStage.Playing &&
                        (!prevBubblesByNetId.TryGetValue(netId, out uint prevBubbleId) || prevBubbleId != tr.BubbleId))
                    {
                        ModCompat?.SendBubbleScopedSidecars(_transport, sess.SessionId, sess.ModFeatures, tr.BubbleId);
                    }

                    if (ModApi != null && tr.SimulatedBoatIndices != null && tr.SimulatedBoatIndices.Length > 0)
                    {
                        if (sess.Stage == PeerJoinStage.LoadingBootstrap ||
                            (sess.Stage == PeerJoinStage.WaitingCatchUpAck && !sess.InitialModBaselinesSent))
                        {
                            if (isLeader)
                            {
                                double maxH = 0.0;
                                double maxR = 0.0;
                                for (int sbIdx = 0; sbIdx < tr.SimulatedBoatIndices.Length; sbIdx++)
                                {
                                    if (wokenVesselInfoByBoat.TryGetValue(tr.SimulatedBoatIndices[sbIdx], out double[] elapsedPair))
                                    {
                                        if (elapsedPair[0] > maxH) maxH = elapsedPair[0];
                                        if (elapsedPair[1] > maxR) maxR = elapsedPair[1];
                                    }
                                }
                                if (maxH > 0.0 || maxR > 0.0)
                                    _pendingJoinWakeElapsedByNetId[netId] = new[] { maxH, maxR };
                            }
                        }
                        else if (sess.Stage == PeerJoinStage.Playing ||
                                 (sess.Stage == PeerJoinStage.WaitingCatchUpAck && sess.InitialModBaselinesSent))
                        {
                            bool joinedNewBubble = !prevBubblesByNetId.TryGetValue(netId, out uint oldB) || oldB != tr.BubbleId;
                            if (isLeader)
                            {
                                for (int sbIdx = 0; sbIdx < tr.SimulatedBoatIndices.Length; sbIdx++)
                                {
                                    ushort boatIdx = tr.SimulatedBoatIndices[sbIdx];
                                    if (Handovers.HasActiveHandover(boatIdx))
                                        continue;
                                    bool woken = wokenVesselInfoByBoat.TryGetValue(boatIdx, out double[] elapsedPair);
                                    bool directFailover = prevLeaders.TryGetValue(boatIdx, out uint oldLdr) && oldLdr != 0u && oldLdr != netId && !_sessionsByNetId.ContainsKey(oldLdr);
                                    if (woken || directFailover || joinedNewBubble)
                                    {
                                        ModBaselineReason bReason = directFailover ? ModBaselineReason.Failover : ModBaselineReason.VesselHandover;
                                        double eHours = woken ? elapsedPair[0] : 0.0;
                                        double eSec = woken ? elapsedPair[1] : 0.0;
                                        SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(bReason, sess.ModApis, new[] { boatIdx }, eHours, eSec), PeerExt.InteractiveChannel);
                                    }
                                }
                            }
                            else if (joinedNewBubble)
                            {
                                SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(ModBaselineReason.ManualResync, sess.ModApis, tr.SimulatedBoatIndices, 0.0, 0.0), PeerExt.InteractiveChannel);
                            }
                        }
                    }

                    for (int k = 0; k < tr.MemberNetIds.Length; k++)
                    {
                        uint otherNetId = tr.MemberNetIds[k];
                        if (otherNetId == 0u || otherNetId == netId) continue;
                        if (_sessionsByNetId.TryGetValue(otherNetId, out WorldClientSession otherSess) &&
                            Database.Players.TryGetValue(otherSess.PlayerId, out PlayerRecord otherPr) &&
                            !string.IsNullOrEmpty(otherPr.Avatar))
                        {
                            var avMsg = new AvatarChangeMsg { NetId = otherNetId, BundleFile = otherPr.Avatar };
                            if (sess.Stage == PeerJoinStage.LoadingBootstrap)
                                EnqueueCatchUp(sess, PeerExt.InteractiveChannel, avMsg);
                            else
                                _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, avMsg);
                        }
                    }
                    if (sess.Stage == PeerJoinStage.Playing)
                        SendBubbleDiceBaselineToSession(sess, tr.BubbleId);
                }
            }
            RefreshPrimaryEconomyAuthority();
            EmitPrewarmNotifications(step);
            FlushPendingRestoredVesselItems();
            return step;
        }

        private void EmitPrewarmNotifications(ClusterStepResult step)
        {
            if (_bubbleWaveStateByBubbleId.Count > 0)
            {
                var staleIds = new List<uint>();
                foreach (KeyValuePair<uint, BubbleWaveState> kv in _bubbleWaveStateByBubbleId)
                {
                    if (!Clusterer.CurrentBubbles.TryGetValue(kv.Key, out ActiveBubble ab) || ab == null)
                    {
                        staleIds.Add(kv.Key);
                    }
                    else if (kv.Value != null && kv.Value.HasWind && kv.Value.WindLeaderNetId != ab.LeaderNetId)
                    {
                        kv.Value.HasWind = false;
                        kv.Value.WindLeaderNetId = 0u;
                        kv.Value.LastWindLogicMs = 0L;
                    }
                }
                for (int i = 0; i < staleIds.Count; i++)
                    _bubbleWaveStateByBubbleId.Remove(staleIds[i]);
            }

            if (_prewarmStateByNetId.Count > 0)
            {
                var stalePeers = new List<uint>();
                foreach (uint netId in _prewarmStateByNetId.Keys)
                {
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession s) ||
                        s.Stage != PeerJoinStage.Playing)
                    {
                        stalePeers.Add(netId);
                    }
                }
                for (int i = 0; i < stalePeers.Count; i++)
                    _prewarmStateByNetId.Remove(stalePeers[i]);
            }

            var transitionedBubbles = new HashSet<uint>();
            for (int t = 0; t < step.Transitions.Count; t++)
                transitionedBubbles.Add(step.Transitions[t].BubbleId);

            long logicNowMs = CurrentLogicMs();
            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                ActiveBubble bubble = step.Bubbles[b];
                var activePrewarmSet = new HashSet<ushort>(bubble.PrewarmBoatIndices);

                var groupOrder = new List<uint>();
                var vesselsBySrcBubble = new Dictionary<uint, List<VesselRecord>>();
                var activeWaveSourceOrder = new List<uint>();
                for (int i = 0; i < bubble.PrewarmBoatIndices.Count; i++)
                {
                    ushort boatIdx = bubble.PrewarmBoatIndices[i];
                    if (!Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr))
                        continue;

                    uint srcBubbleId = (vr.AssignedBubbleId != 0u &&
                        vr.AssignedBubbleId != bubble.BubbleId &&
                        Clusterer.CurrentBubbles.TryGetValue(vr.AssignedBubbleId, out ActiveBubble srcB) &&
                        srcB.LeaderNetId != 0u)
                        ? vr.AssignedBubbleId
                        : 0u;

                    if (!vesselsBySrcBubble.TryGetValue(srcBubbleId, out List<VesselRecord> list))
                    {
                        list = new List<VesselRecord>();
                        vesselsBySrcBubble[srcBubbleId] = list;
                        groupOrder.Add(srcBubbleId);
                        if (srcBubbleId != 0u)
                            activeWaveSourceOrder.Add(srcBubbleId);
                    }
                    list.Add(vr);
                }

                bool bubbleHadTransition = transitionedBubbles.Contains(bubble.BubbleId);

                for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                {
                    uint memberNetId = bubble.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(memberNetId, out WorldClientSession sess) ||
                        sess.Stage != PeerJoinStage.Playing)
                        continue;

                    if (!_prewarmStateByNetId.TryGetValue(memberNetId, out PeerPrewarmState state))
                    {
                        state = new PeerPrewarmState();
                        _prewarmStateByNetId[memberNetId] = state;
                    }

                    bool isLeader = bubble.LeaderNetId == memberNetId;
                    bool becameLeader = isLeader && !state.WasLeader;

                    uint currentWaveSrcBubbleId = 0u;
                    uint currentWaveLeaderNetId = 0u;
                    if (activeWaveSourceOrder.Count > 0)
                    {
                        currentWaveSrcBubbleId = (state.WaveSourceBubbleId != 0u &&
                            vesselsBySrcBubble.ContainsKey(state.WaveSourceBubbleId))
                            ? state.WaveSourceBubbleId
                            : activeWaveSourceOrder[0];
                        if (Clusterer.CurrentBubbles.TryGetValue(currentWaveSrcBubbleId, out ActiveBubble waveSrcBubble))
                            currentWaveLeaderNetId = waveSrcBubble.LeaderNetId;
                    }

                    bool hadActiveWave = state.WaveTargetLeaderNetId != 0u;
                    if (hadActiveWave && currentWaveLeaderNetId == 0u)
                    {
                        _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new BubblePrewarmMsg
                        {
                            TargetLeaderNetId = 0u,
                            LeaderOriginStepsX = 0,
                            LeaderOriginStepsZ = 0,
                            IncomingVessels = Array.Empty<VesselManifestDto>(),
                            Cycle = new WaveCycleDto { ServerTick = logicNowMs, CurrentTime = -1f },
                            PhasesWindAndInertia = Array.Empty<float>(),
                        });
                        state.WaveSourceBubbleId = 0u;
                        state.WaveTargetLeaderNetId = 0u;
                        state.WaveHasCycle = false;
                        state.WavePhaseCount = 0;
                    }

                    BubbleWaveState currentSrcWave = null;
                    if (currentWaveSrcBubbleId != 0u)
                        _bubbleWaveStateByBubbleId.TryGetValue(currentWaveSrcBubbleId, out currentSrcWave);
                    bool currentWaveHasCycle = currentSrcWave != null &&
                        currentSrcWave.HasCycle &&
                        IsFinite(currentSrcWave.Cycle.CurrentTime) &&
                        currentSrcWave.Cycle.CurrentTime > 0f;
                    int currentWavePhaseCount = (currentWaveLeaderNetId != 0u && currentSrcWave != null)
                        ? currentSrcWave.Phases.Length
                        : 0;

                    bool reemitActiveWave = currentWaveSrcBubbleId != 0u &&
                        currentWaveLeaderNetId != 0u &&
                        (currentWaveLeaderNetId != state.WaveTargetLeaderNetId ||
                         currentWaveSrcBubbleId != state.WaveSourceBubbleId ||
                         (currentWaveHasCycle && !state.WaveHasCycle) ||
                         (currentWavePhaseCount > 0 && state.WavePhaseCount == 0) ||
                         (isLeader && (becameLeader || bubbleHadTransition)));

                    for (int g = 0; g < groupOrder.Count; g++)
                    {
                        uint srcBubbleId = groupOrder[g];
                        List<VesselRecord> groupVessels = vesselsBySrcBubble[srcBubbleId];
                        bool reemitGroup = srcBubbleId != 0u && srcBubbleId == currentWaveSrcBubbleId && reemitActiveWave;

                        var manifests = new List<VesselManifestDto>(groupVessels.Count);
                        List<ushort> newBoats = null;
                        for (int v = 0; v < groupVessels.Count; v++)
                        {
                            VesselRecord vr = groupVessels[v];
                            if (!state.SentBoats.Contains(vr.BoatIndex))
                            {
                                manifests.Add(BuildVesselManifest(vr));
                                if (ModApi != null)
                                    (newBoats ?? (newBoats = new List<ushort>(groupVessels.Count))).Add(vr.BoatIndex);
                            }
                        }
                        if (manifests.Count == 0 && reemitGroup)
                        {
                            for (int v = 0; v < groupVessels.Count; v++)
                                manifests.Add(BuildVesselManifest(groupVessels[v]));
                        }
                        if (manifests.Count == 0)
                            continue;

                        uint targetLeaderNetId = 0u;
                        int originStepsX = 0;
                        int originStepsZ = 0;
                        BubbleWaveState srcWaveState = null;

                        if (srcBubbleId != 0u &&
                            Clusterer.CurrentBubbles.TryGetValue(srcBubbleId, out ActiveBubble srcBubble))
                        {
                            targetLeaderNetId = srcBubble.LeaderNetId;
                            if (_sessionsByNetId.TryGetValue(srcBubble.LeaderNetId, out WorldClientSession leaderSess) &&
                                Database.Players.TryGetValue(leaderSess.PlayerId, out PlayerRecord leaderPr))
                            {
                                Vector3 leaderPos = (leaderPr.SupportKind == SupportAnchorKind.Vessel &&
                                    Database.Vessels.TryGetValue(leaderPr.SupportVesselId, out VesselRecord lv))
                                    ? lv.RealPos
                                    : leaderPr.SupportPos;
                                if (IsFinite(leaderPos))
                                {
                                    // FloatingOriginManager.outCurrentOffset ≈ -realPos
                                    originStepsX = -(int)Math.Round(leaderPos.x / 1000.0);
                                    originStepsZ = -(int)Math.Round(leaderPos.z / 1000.0);
                                }
                            }
                            _bubbleWaveStateByBubbleId.TryGetValue(srcBubbleId, out srcWaveState);
                        }

                        bool hasValidWaveCycle = srcWaveState != null &&
                            srcWaveState.HasCycle &&
                            IsFinite(srcWaveState.Cycle.CurrentTime) &&
                            srcWaveState.Cycle.CurrentTime > 0f;

                        WaveCycleDto cycleDto = hasValidWaveCycle
                            ? new WaveCycleDto
                            {
                                ServerTick = srcWaveState.Cycle.ServerTick > 0L ? srcWaveState.Cycle.ServerTick : logicNowMs,
                                CurrentTime = srcWaveState.Cycle.CurrentTime,
                                DistanceToLand = srcWaveState.Cycle.DistanceToLand,
                                WindWeight = srcWaveState.Cycle.WindWeight,
                                WindDir = srcWaveState.Cycle.WindDir,
                            }
                            : new WaveCycleDto
                            {
                                ServerTick = logicNowMs,
                                CurrentTime = -1f,
                            };
                        float[] phasesDto = targetLeaderNetId != 0u && srcWaveState != null && srcWaveState.Phases.Length > 0
                            ? (float[])srcWaveState.Phases.Clone()
                            : Array.Empty<float>();

                        SendPrewarmManifestChunks(
                            sess,
                            enqueueIfLoading: false,
                            targetLeaderNetId,
                            originStepsX,
                            originStepsZ,
                            manifests,
                            cycleDto,
                            phasesDto,
                            logicNowMs);

                        if (srcBubbleId != 0u && srcBubbleId == currentWaveSrcBubbleId && targetLeaderNetId != 0u)
                        {
                            state.WaveSourceBubbleId = srcBubbleId;
                            state.WaveTargetLeaderNetId = targetLeaderNetId;
                            state.WaveHasCycle = hasValidWaveCycle;
                            state.WavePhaseCount = srcWaveState != null ? srcWaveState.Phases.Length : 0;
                        }
                        if (ModApi != null && newBoats != null && newBoats.Count > 0)
                        {
                            SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(ModBaselineReason.BubblePrewarm, sess.ModApis, newBoats.ToArray(), 0.0, 0.0), PeerExt.InteractiveChannel);
                        }
                    }

                    state.SentBoats.Clear();
                    foreach (ushort boatIdx in activePrewarmSet)
                        state.SentBoats.Add(boatIdx);
                    state.WasLeader = isLeader;
                }
            }
        }

        private void CacheLeaderWaveState(uint bubbleId, uint senderNetId, MsgType type, ArraySegment<byte> payload)
        {
            if (payload.Array == null || payload.Count <= 0)
                return;
            try
            {
                var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                INetMessage decoded = Protocol.ReadBody(type, reader);
                if (decoded is EnvStateMsg env)
                {
                    if (!IsFinite(env.Wind) ||
                        Math.Abs(env.Wind.x) > MaxTelemetryWindMps ||
                        Math.Abs(env.Wind.y) > MaxTelemetryWindMps ||
                        Math.Abs(env.Wind.z) > MaxTelemetryWindMps)
                    {
                        return;
                    }

                    if (!_bubbleWaveStateByBubbleId.TryGetValue(bubbleId, out BubbleWaveState state))
                    {
                        state = new BubbleWaveState();
                        _bubbleWaveStateByBubbleId[bubbleId] = state;
                    }
                    state.HasWind = true;
                    state.LiveWind = env.Wind;
                    state.WindLeaderNetId = senderNetId;
                    state.LastWindLogicMs = CurrentLogicMs();

                    if (env.HasCrest &&
                        IsFinite(env.CrestOceanTime) &&
                        IsFinite(env.CrestDistanceToLand) &&
                        IsFinite(env.CrestWindWavesWeight))
                    {
                        bool validTime = env.CrestOceanTime > 0f;
                        state.HasCycle = validTime;
                        state.Cycle = new WaveCycleDto
                        {
                            ServerTick = env.Tick > 0L ? env.Tick : CurrentLogicMs(),
                            CurrentTime = validTime ? env.CrestOceanTime : -1f,
                            DistanceToLand = env.CrestDistanceToLand,
                            WindWeight = env.CrestWindWavesWeight,
                            WindDir = env.Wind,
                        };
                    }
                }
                else if (decoded is WavePhasesMsg wp && wp.Sets != null && wp.Sets.Length > 0)
                {
                    var flat = new List<float>();
                    for (int s = 0; s < wp.Sets.Length && flat.Count < BubblePrewarmMsg.MaxPhases; s++)
                    {
                        float[] set = wp.Sets[s];
                        if (set == null) continue;
                        for (int k = 0; k < set.Length && flat.Count < BubblePrewarmMsg.MaxPhases; k++)
                        {
                            float v = set[k];
                            if (!IsFinite(v))
                                return;
                            flat.Add(v);
                        }
                    }
                    if (flat.Count == 0)
                        return;

                    if (!_bubbleWaveStateByBubbleId.TryGetValue(bubbleId, out BubbleWaveState state))
                    {
                        state = new BubbleWaveState();
                        _bubbleWaveStateByBubbleId[bubbleId] = state;
                    }
                    state.Phases = flat.ToArray();
                }
            }
            catch
            {
                // Ignore malformed optional wave prewarm frames so relay keeps flowing.
            }
        }

        private VesselManifestDto BuildVesselManifest(VesselRecord vr)
        {
            var deckItems = new List<ItemManifestDto>();
            foreach (var item in Database.Items.Values)
            {
                if (item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == vr.VesselId)
                {
                    if (deckItems.Count < VesselManifestDto.MaxItems)
                    {
                        deckItems.Add(new ItemManifestDto
                        {
                            ItemId = item.ItemId,
                            PrefabIndex = item.PrefabIndex,
                            LocalPos = item.LocalPos,
                            LocalRot = item.LocalRot,
                            Nailed = item.Nailed,
                            ItemRevision = item.ItemRevision,
                            Health = item.Health,
                            Amount = item.Amount,
                        });
                    }
                }
            }

            MooringLinkDto[] moorings = null;
            if (vr.Moorings != null && vr.Moorings.Count > 0)
            {
                moorings = new MooringLinkDto[vr.Moorings.Count];
                for (int i = 0; i < vr.Moorings.Count; i++)
                {
                    MooringLinkDto m = vr.Moorings[i];
                    moorings[i] = new MooringLinkDto
                    {
                        MooringIndex = m.MooringIndex,
                        IsVesselTarget = m.IsVesselTarget,
                        TargetDockId = m.TargetDockId,
                        TargetBoatIndex = m.TargetBoatIndex,
                        TargetCleatIndex = m.TargetCleatIndex,
                        SpringLength = m.SpringLength,
                        IsActive = m.IsActive,
                        TargetRealPos = m.TargetRealPos,
                    };
                }
            }

            return new VesselManifestDto
            {
                VesselId = vr.VesselId,
                BoatIndex = vr.BoatIndex,
                Generation = vr.Generation,
                PrefabIndex = vr.PrefabIndex,
                RealPos = vr.RealPos,
                Rot = vr.Rot,
                PartLayout = (int[])(vr.PartLayout ?? Array.Empty<int>()).Clone(),
                HullColors = (int[])(vr.HullColors ?? Array.Empty<int>()).Clone(),
                DeckItems = deckItems.ToArray(),
                RopeLengths = (float[])(vr.RopeLengths ?? Array.Empty<float>()).Clone(),
                RudderInput = vr.RudderInput,
                WheelLocked = vr.WheelLocked,
                Anchor = new AnchorSnapshotDto
                {
                    Set = vr.AnchorSet,
                    Held = vr.AnchorHeld,
                    CurrentLength = vr.AnchorLength,
                },
                Damage = new BoatDamageDto
                {
                    HullDamage = vr.HullDamage,
                    WaterLevel = vr.WaterLevel,
                    Oakum = vr.Oakum,
                },
                Moorings = moorings ?? Array.Empty<MooringLinkDto>(),
                NeedsInitialDockMooring = vr.NeedsInitialDockMooring,
                OwnerCrewId = vr.OwnerCrewId,
                CustomName = vr.CustomName ?? "",
                PurchasePriceGold = vr.PurchasePriceGold,
                StarterSetPending = vr.StarterSetPending,
                HasCustomRig = vr.HasCustomRig,
                Sails = VesselRecord.CloneSails(vr.Sails),
                ModRig = vr.ModRig ?? "",
            };
        }

        internal const float MaxWorldCoord = 2000000f;
        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static float ClampFiniteNeed(float v, float min, float max, float fallback)
            => !IsFinite(v) ? fallback : Math.Max(min, Math.Min(max, v));
        internal static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);
        internal static bool IsFinite(Quaternion q) => IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w);
        public static bool IsReasonablePos(Vector3 v) => IsFinite(v) && Math.Abs(v.x) <= MaxWorldCoord && Math.Abs(v.y) <= MaxWorldCoord && Math.Abs(v.z) <= MaxWorldCoord;

        private static bool AreFloatsFinite(float[] values)
        {
            if (values == null) return true;
            for (int i = 0; i < values.Length; i++)
                if (!IsFinite(values[i])) return false;
            return true;
        }

        private MooringLinkDto[] FilterStoredMoorings(MooringLinkDto[] links)
        {
            if (links == null || links.Length == 0) return Array.Empty<MooringLinkDto>();
            bool Stored(MooringLinkDto link) => link.IsVesselTarget &&
                Database.TryGetVesselByBoatIndex(link.TargetBoatIndex, out var target) && target.IsStored;
            return Array.Exists(links, Stored) ? Array.FindAll(links, link => !Stored(link)) : links;
        }

        private static bool AreMooringsFinite(MooringLinkDto[] moorings)
        {
            if (moorings == null) return true;
            for (int i = 0; i < moorings.Length; i++)
            {
                if (!IsFinite(moorings[i].SpringLength) || !IsReasonablePos(moorings[i].TargetRealPos))
                    return false;
            }
            return true;
        }

        private void SendPrewarmManifestChunks(
            WorldClientSession sess,
            bool enqueueIfLoading,
            uint targetLeaderNetId,
            int originStepsX,
            int originStepsZ,
            List<VesselManifestDto> manifests,
            WaveCycleDto firstChunkCycle,
            float[] firstChunkPhases,
            long logicNowMs)
        {
            if (sess == null || manifests == null || manifests.Count == 0) return;
            int offset = 0;
            bool firstChunk = true;
            const int maxChunkItems = 4096;
            while (offset < manifests.Count)
            {
                var chunk = new List<VesselManifestDto>();
                int itemTotal = 0;
                while (offset < manifests.Count && chunk.Count < BubblePrewarmMsg.MaxIncomingVessels)
                {
                    VesselManifestDto next = manifests[offset];
                    int itemCount = next != null && next.DeckItems != null ? next.DeckItems.Length : 0;
                    if (chunk.Count > 0 && itemTotal + itemCount > maxChunkItems)
                        break;
                    chunk.Add(next);
                    itemTotal += itemCount;
                    offset++;
                }

                var msg = new BubblePrewarmMsg
                {
                    TargetLeaderNetId = firstChunk ? targetLeaderNetId : 0u,
                    LeaderOriginStepsX = firstChunk ? originStepsX : 0,
                    LeaderOriginStepsZ = firstChunk ? originStepsZ : 0,
                    IncomingVessels = chunk.ToArray(),
                    Cycle = firstChunk && firstChunkCycle != null
                        ? firstChunkCycle
                        : new WaveCycleDto { ServerTick = logicNowMs, CurrentTime = -1f },
                    PhasesWindAndInertia = firstChunk && firstChunkPhases != null
                        ? firstChunkPhases
                        : Array.Empty<float>(),
                };
                if (enqueueIfLoading)
                    EnqueueCatchUp(sess, PeerExt.InteractiveChannel, msg);
                else
                    _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                firstChunk = false;
            }
        }

        private void PumpTemplateTransfers(long nowMs)
        {
            byte[] template = Checkpoints.TemplateBytes;
            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.TemplateChunkBytes));
            int totalChunks = Math.Max(1, (template.Length + chunkSize - 1) / chunkSize);
            int maxPerTick = Math.Max(1, Config.TemplateChunksPerTickPerClient);

            foreach (var sess in _sessionsById.Values)
            {
                if (!sess.TemplateTransferActive) continue;
                int sent = 0;
                while (sess.TemplateNextChunkIndex < totalChunks && sent < maxPerTick)
                {
                    int idx = sess.TemplateNextChunkIndex++;
                    int offset = idx * chunkSize;
                    int len = Math.Min(chunkSize, template.Length - offset);
                    byte[] slice = new byte[len];
                    if (len > 0) Buffer.BlockCopy(template, offset, slice, 0, len);

                    _transport.SendToPeer(sess.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateChunkMsg
                    {
                        ChunkIndex = idx,
                        Data = slice,
                    });
                    sent++;
                    sess.TemplateStartedMs = nowMs;
                    TemplateChunksSentCount++;
                }

                if (sess.TemplateNextChunkIndex >= totalChunks)
                {
                    sess.TemplateTransferActive = false;
                    sess.TemplateStartedMs = nowMs;
                    _transport.SendToPeer(sess.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                    {
                        Ok = true,
                        TemplateSha256 = Checkpoints.TemplateSha256,
                        Error = "",
                    });
                }
            }
        }

        private void CheckLoadingDeadlines(long nowMs)
        {
            long maxLoadMs = Math.Max(5, Config.CatchUpMaxLoadSeconds) * 1000L;
            const long maxHandshakeMs = 30000L;
            var timedOut = new List<uint>();
            foreach (var s in _sessionsById.Values)
            {
                if ((s.Stage == PeerJoinStage.Connected || s.Stage == PeerJoinStage.Handshaked) &&
                    s.ConnectedAtMs > 0 &&
                    nowMs - s.ConnectedAtMs > maxHandshakeMs)
                {
                    timedOut.Add(s.SessionId);
                }
                else if (s.Stage == PeerJoinStage.WaitingSpawnChoice)
                {
                    long startedMs = s.SpawnChoiceStartedMs > 0 ? s.SpawnChoiceStartedMs : s.ConnectedAtMs;
                    if (startedMs > 0 && nowMs - startedMs > 300000L)
                        timedOut.Add(s.SessionId);
                }
                else if (s.Stage == PeerJoinStage.CheckingMods)
                {
#if !THUNDERSTORE
                    long enteredMs = s.ModCheckEnteredMs > 0 ? s.ModCheckEnteredMs : s.ConnectedAtMs;
                    long lastProgressMs = s.ModCheckLastProgressMs > 0 ? s.ModCheckLastProgressMs : enteredMs;
                    if ((enteredMs > 0 && nowMs - enteredMs > 900000L) ||
                        (lastProgressMs > 0 && nowMs - lastProgressMs > 180000L))
                    {
                        timedOut.Add(s.SessionId);
                    }
#else
                    if (s.ConnectedAtMs > 0 && nowMs - s.ConnectedAtMs > 180000L)
                        timedOut.Add(s.SessionId);
#endif
                }
                else if (s.Stage == PeerJoinStage.StreamingTemplate)
                {
                    long startedMs = s.TemplateStartedMs > 0 ? s.TemplateStartedMs : s.ConnectedAtMs;
                    if (startedMs > 0 && nowMs - startedMs > maxLoadMs)
                        timedOut.Add(s.SessionId);
                }
                else if ((s.Stage == PeerJoinStage.LoadingBootstrap || s.Stage == PeerJoinStage.WaitingCatchUpAck) &&
                         s.LoadingStartedMs > 0 &&
                         nowMs - s.LoadingStartedMs > maxLoadMs)
                {
                    timedOut.Add(s.SessionId);
                }
            }
            for (int i = 0; i < timedOut.Count; i++)
            {
                _transport.DisconnectPeer(timedOut[i], RejectReason.SessionLocked, "Join load deadline exceeded.");
                OnPeerDisconnected(timedOut[i], "loading-timeout");
            }
        }

        private static ModFeatures RequiredModFeatureForPacket(MsgType type)
        {
            switch (type)
            {
                case MsgType.VittlesPourRequest:
                case MsgType.VittlesAction:
                    return ModFeatures.VittlesSoup;
                case MsgType.OvenDoorRequest:
                case MsgType.SoupMugState:
                    return ModFeatures.BetterStoves | ModFeatures.VittlesSoup;
                case MsgType.ClotheslineRequest:
                case MsgType.ClotheslineState:
                    return ModFeatures.Clothesline;
                case MsgType.PetRequest:
                case MsgType.PetState:
                    return ModFeatures.FurstMate;
                case MsgType.PostalBoardRequest:
                case MsgType.PostalBoard:
                    return ModFeatures.PostalExpansion;
                case MsgType.ThrowingHookPull:
                    return ModFeatures.ThrowingHooks;
                case MsgType.BoatColorState:
                    return ModFeatures.BoatColors;
                case MsgType.SailPaint:
                    return ModFeatures.SailCustomization;
                case MsgType.KeepsakeState:
                    return ModFeatures.SailorsKeepsakes;
                case MsgType.SeaLife:
                    return ModFeatures.SeaLife;
                case MsgType.HookAttachment:
                    return ModFeatures.HooksHangMore;
                case MsgType.BetterPortsDock:
                    return ModFeatures.BetterPorts;
                case MsgType.SailDamage:
                    return ModFeatures.SailDamage;
                case MsgType.PlayerHomeState:
                    return ModFeatures.PlayerHome;
                case MsgType.TarpState:
                    return ModFeatures.TentandPlank;
                case MsgType.AlarmClockState:
                    return ModFeatures.AlarmClock;
                case MsgType.LeopardState:
                    return ModFeatures.Leopard;
                case MsgType.ClimateState:
                    return ModFeatures.Climate;
                case MsgType.EconomicEventsState:
                    return ModFeatures.EconomicEvents;
                case MsgType.EncounterState:
                    return ModFeatures.RandomEncounters;
                case MsgType.FishingBoatState:
                    return ModFeatures.BetterNpcBoats;
                case MsgType.FinancedCargo:
                case MsgType.OfficeState:
                    return ModFeatures.EconomyOverhaul;
                case MsgType.RadioState:
                case MsgType.RadioRequest:
                case MsgType.RadioAudio:
                    return ModFeatures.SailwindRadio;
                case MsgType.PaintingState:
                case MsgType.PaintingImageRequest:
                case MsgType.PaintingImageChunk:
                    return ModFeatures.CustomPaintings;
                default:
                    return ModFeatures.None;
            }
        }

        private void RefreshPrimaryEconomyAuthority()
        {
            if (ModCompat == null) return;
            uint prevId = ModCompat.PrimaryEconomyNetId;
            uint nextId = 0u;
            int bestRank = -1;
            foreach (var sess in _sessionsByNetId.Values)
            {
                if (sess.Stage != PeerJoinStage.Playing || !sess.Routing.IsBubbleLeader || sess.NetId == 0u)
                    continue;
                int rank = 0;
                if ((sess.ModFeatures & (ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets)) != 0) rank += 2;
                if ((sess.ModFeatures & ModFeatures.EconomicEvents) != 0) rank++;
                if (rank > bestRank || (rank == bestRank &&
                    (sess.NetId == prevId || (nextId != prevId && sess.NetId < nextId))))
                {
                    nextId = sess.NetId;
                    bestRank = rank;
                }
            }
            if (nextId == prevId) return;

            ModCompat.SetPrimaryEconomyLeader(nextId);
            if (prevId != 0u && _sessionsByNetId.TryGetValue(prevId, out WorldClientSession oldEco) &&
                oldEco.Stage == PeerJoinStage.Playing)
            {
                SendEconomyAuthorityToSession(oldEco);
                var baseline = ModCompat.BuildBaselineMessages(oldEco.ModFeatures & ModFeatures.EconomicEvents);
                foreach (var item in baseline)
                    _transport.SendToPeer(oldEco.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, item.Message);
            }
            if (nextId != 0u && _sessionsByNetId.TryGetValue(nextId, out WorldClientSession newEco) &&
                newEco.Stage == PeerJoinStage.Playing)
            {
                const ModFeatures economyFeatures = ModFeatures.SharedMarkets | ModFeatures.BetterTradeBook |
                    ModFeatures.VirtualCrewTrade | ModFeatures.EconomyOverhaul | ModFeatures.EconomicEvents;
                var baselines = ModCompat.BuildBaselineMessages(newEco.ModFeatures & economyFeatures);
                foreach (var baseline in baselines)
                    _transport.SendToPeer(newEco.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, baseline.Message);
                SendEconomyAuthorityToSession(newEco);
            }
        }

        private void SendEconomyAuthorityToSession(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing) return;
            bool isAuthority = ModCompat != null && session.NetId != 0u && ModCompat.PrimaryEconomyNetId == session.NetId;
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.EconomyAuthority,
                Payload = new[] { (byte)(isAuthority ? 1 : 0) },
            });
        }

        private static ModCompatSenderContext BuildModCompatSender(WorldClientSession session, ActiveBubble bubble)
        {
            return new ModCompatSenderContext
            {
                SessionId = session.SessionId,
                NetId = session.NetId,
                PlayerId = session.PlayerId,
                BubbleId = session.Routing.BubbleId,
                BubbleEpoch = session.Routing.BubbleEpoch,
                IsBubbleLeader = bubble != null && bubble.LeaderNetId == session.NetId && session.Routing.IsBubbleLeader,
                IsPlaying = session.Stage == PeerJoinStage.Playing,
                ModFeatures = session.ModFeatures,
            };
        }

        private List<ModCompatSenderContext> BuildActiveModCompatPeers()
        {
            var list = new List<ModCompatSenderContext>(_sessionsByNetId.Count);
            foreach (var s in _sessionsByNetId.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.NetId == 0u) continue;
                Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out ActiveBubble b);
                list.Add(BuildModCompatSender(s, b));
            }
            return list;
        }

        private void EnqueueCatchUp(WorldClientSession session, byte channel, INetMessage msg)
        {
            if (session.CatchUpQueue.Count >= Math.Max(64, Config.CatchUpMaxPendingDeltas))
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Catch-up queue overflow.");
                OnPeerDisconnected(session.SessionId, "catchup-overflow");
                return;
            }
            session.CatchUpQueue.Enqueue(new KeyValuePair<byte, INetMessage>(channel, msg));
        }

        private void BroadcastStarterVesselSpawn(VesselRecord vessel, uint? bootstrapSessionId = null)
        {
            var notice = new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                Succeeded = true,
                BoatIndex = vessel.BoatIndex,
                VesselId = vessel.VesselId,
                OwnerCrewId = vessel.OwnerCrewId,
                Manifest = BuildVesselManifest(vessel),
                ErrorReason = bootstrapSessionId.HasValue ? VesselLifecycleStateMsg.InitialStarterSpawn : "starter",
            };
            foreach (WorldClientSession peer in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (peer.SessionId == bootstrapSessionId) continue;
                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                    _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
                else if (peer.Stage == PeerJoinStage.LoadingBootstrap)
                    EnqueueCatchUp(peer, PeerExt.InteractiveChannel, notice);
            }
        }

        private void SendHandoverSnapshot(WorldClientSession session, VesselHandoverSnapshotMsg snapshot, long nowMs)
        {
            if (snapshot == null) return;
            // Transfer the current starter-berth intent before the new leader applies the snapshot.
            if (Database.TryGetVesselByBoatIndex(snapshot.BoatIndex, out VesselRecord vessel) && vessel.IsStarterVessel)
            {
                SendPrewarmManifestChunks(session, enqueueIfLoading: false, 0u, 0, 0,
                    new List<VesselManifestDto> { BuildVesselManifest(vessel) }, null, null, nowMs);
            }
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, snapshot);
        }

        private void DispatchHandoverSnapshots(List<KeyValuePair<uint, VesselHandoverSnapshotMsg>> snapshots)
        {
            for (int i = 0; i < snapshots.Count; i++)
            {
                uint targetNetId = snapshots[i].Key;
                VesselHandoverSnapshotMsg snap = snapshots[i].Value;
                if (_sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession sess))
                {
                    if (ModApi != null && snap != null)
                    {
                        SendModBaselines(sess, ModApi.BuildVesselScopeBaselines(
                            ModBaselineReason.Failover,
                            sess.ModApis,
                            new[] { snap.BoatIndex },
                            0.0,
                            0.0), PeerExt.InteractiveChannel);
                    }
                    SendHandoverSnapshot(sess, snap, CurrentLogicMs());
                }
            }
        }

        private ActiveBubble FindReplacementBubble(ushort boatIndex, uint deadLeaderNetId)
        {
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                if (bubble.LeaderNetId != deadLeaderNetId && _sessionsByNetId.ContainsKey(bubble.LeaderNetId) &&
                    bubble.SimulatedBoatIndices.Contains(boatIndex))
                    return bubble;
            }
            return null;
        }

        private void DisconnectPendingHandshakeSessionsForDrain()
        {
#if !THUNDERSTORE
            ModSharing?.AbortAllUploads(_transport);
#endif
            var pending = new List<uint>();
            foreach (var sess in _sessionsById.Values)
            {
                if (sess.Stage == PeerJoinStage.Connected || sess.Stage == PeerJoinStage.CheckingMods)
                    pending.Add(sess.SessionId);
            }
            for (int i = 0; i < pending.Count; i++)
            {
                _transport.DisconnectPeer(pending[i], RejectReason.SessionLocked, "Server is shutting down.");
                OnPeerDisconnected(pending[i], "server-drain");
            }
        }

        private void DisconnectNonWhitelistedPeers()
        {
            var toKick = new List<uint>();
            foreach (var sess in _sessionsById.Values)
            {
                Guid effPid = sess.EffectivePlayerId;
                string effPubKey = sess.EffectivePubKeyHex;
                if (sess.Stage == PeerJoinStage.Connected || effPid == Guid.Empty)
                    continue;
                if (!Identity.IsAdmin(effPid, effPubKey) &&
                    !Identity.IsWhitelisted(effPid, effPubKey))
                {
                    toKick.Add(sess.SessionId);
                }
            }
            for (int i = 0; i < toKick.Count; i++)
            {
                _transport.DisconnectPeer(toKick[i], RejectReason.SessionLocked, "Player is not on the server allowlist.");
                OnPeerDisconnected(toKick[i], "admin-whitelist");
            }
        }

        public void DrainAndSave()
        {
            if (_shutdownSaved) return;
            _shutdownSaved = true;
            _draining = true;
#if !THUNDERSTORE
            try { ModSharing?.Dispose(); } catch { }
#endif
            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var ids = new List<uint>(_sessionsById.Keys);
            for (int i = 0; i < ids.Count; i++)
                _transport.DisconnectPeer(ids[i], RejectReason.None, "Server draining");
            for (int i = 0; i < _scheduledDisconnects.Count; i++)
            {
                ScheduledPeerDisconnect sd = _scheduledDisconnects[i];
                _transport.DisconnectPeer(sd.SessionId, sd.Reason, sd.Detail);
            }
            _scheduledDisconnects.Clear();

            foreach (var s in _sessionsById.Values)
            {
                if (s.PlayerId != Guid.Empty)
                {
                    Database.ReleaseDisconnectedPlayerHands(s.PlayerId);
                    Dice.HandlePlayerDisconnected(s.PlayerId, nowUtcMs, out _);
                    if (Database.Players.TryGetValue(s.PlayerId, out PlayerRecord pr))
                    {
                        pr.IsOnline = false;
                        pr.CurrentNetId = 0;
                        pr.CurrentBubbleId = 0;
                        pr.LastSeenUtcMs = nowUtcMs;
                    }
                }
            }
            _sessionsById.Clear();
            _sessionsByNetId.Clear();
            _routingByNetId.Clear();
            _onlineSessionByPlayerId.Clear();
            _pendingJoinWakeElapsedByNetId.Clear();
            _bubbleWaveStateByBubbleId.Clear();

            double drainGameHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            foreach (VesselRecord vr in Database.Vessels.Values)
            {
                if (vr != null && vr.SimState != VesselSimState.Parked)
                {
                    vr.SimState = VesselSimState.Parked;
                    vr.AssignedBubbleId = 0;
                    if (vr.ParkedAtUtcMs == 0L && (ModApi == null || !ModApi.HasParkedVessel(vr.VesselId)))
                    {
                        vr.ParkedAtUtcMs = nowUtcMs;
                        ModApi?.RecordVesselParked(vr.VesselId, drainGameHours);
                    }
                }
            }

            try { PluginHost?.ShutdownAll(); } catch { }
            WriteAndPruneCheckpoint();
        }

        private GenerationManifest WriteAndPruneCheckpoint(bool adminBaseline = false)
        {
            ModApi?.PruneOrphanedState(Database);
            ModApi?.SaveToSidecar(Database);
            var snapshot = Database.CloneSnapshot();
            var receipts = Receipts.Snapshot();
            GenerationManifest manifest = adminBaseline
                ? Checkpoints.WriteAdminBaseline(snapshot, receipts)
                : Checkpoints.WriteCheckpoint(snapshot, receipts);
            if (Config.CheckpointKeepGenerations > 0)
            {
                Checkpoints.PruneOldGenerations(Config.CheckpointKeepGenerations, out ulong minRetainedOpId);
                if (minRetainedOpId > 0UL)
                    Wal?.PruneCoveredSegments(minRetainedOpId);
            }
            return manifest;
        }

        public static string DescribeBoatSceneIndex(int sceneIndex)
            => WorldPortCatalog.DescribeHull(sceneIndex);

        public Dictionary<string, object> BuildPanelStatusObject(string state, int boundPort, long uptimeSeconds, string serverVersion)
        {
            int actualPort = boundPort;
            if (actualPort <= 0 && _transport is LiteNetLibWorldTransport liteNet)
                actualPort = liteNet.BoundPort;
            if (actualPort <= 0)
                actualPort = Config.Port;

            string resolvedState = !string.IsNullOrWhiteSpace(state)
                ? state
                : (_draining ? "draining" : "running");

            var onlineSorted = new List<WorldClientSession>(_sessionsById.Values);
            onlineSorted.Sort((a, b) =>
            {
                int cmp = a.NetId.CompareTo(b.NetId);
                return cmp != 0 ? cmp : a.SessionId.CompareTo(b.SessionId);
            });

            ModCapabilityEntry[] pinnedRaw = ModCompat != null ? ModCompat.GetPinnedCapabilitiesSnapshot() : Array.Empty<ModCapabilityEntry>();
            var pinnedMods = new List<object>(pinnedRaw.Length);
            for (int i = 0; i < pinnedRaw.Length; i++)
            {
                ModCapabilityEntry entry = pinnedRaw[i];
                if (entry == null || string.IsNullOrEmpty(entry.Guid)) continue;
                pinnedMods.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "guid", entry.Guid },
                    { "version", entry.Version ?? "" },
                });
            }

            return BuildPanelStatusObjectCore(
                Database,
                Config,
                Identity,
                Economy,
                Checkpoints.CurrentGeneration,
                ReplayedWalRecords,
                onlineSorted,
                Clusterer.CurrentBubbles.Count,
                PlayingCount,
                _paused,
                _draining,
                WorldBootstrapOrigin,
                resolvedState,
                actualPort,
                uptimeSeconds,
                serverVersion,
                pinnedMods,
                BuildLoadedServerPluginsStatus());
        }

        public static Dictionary<string, object> InspectWorldOfflineObject(string worldDir, ServerConfig cfg, string serverVersion, Dictionary<string, object> inspection = null)
        {
            if (string.IsNullOrWhiteSpace(worldDir) || !Directory.Exists(worldDir))
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", "World directory does not exist." },
                };
            }

            if (!CheckpointWriter.TryLoadLatestValidReadOnly(worldDir, out WorldDatabase loadedDb, out List<OperationReceiptRecord> checkpointReceipts, out GenerationManifest loadedManifest))
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", "No valid checkpoint generation found in world directory." },
                };
            }

            ServerConfig effectiveCfg = cfg ?? new ServerConfig();
            if (!string.IsNullOrEmpty(loadedDb.WorldId) && ServerConfig.IsPlaceholderOrEmptyWorldId(effectiveCfg.WorldId))
                effectiveCfg.WorldId = loadedDb.WorldId;

            var receipts = new ReceiptCache(effectiveCfg.ReceiptRetentionCount, effectiveCfg.ReceiptRetentionHours);
            for (int i = 0; i < checkpointReceipts.Count; i++)
                receipts.Add(checkpointReceipts[i]);

            var economy = new EconomyEngine(loadedDb, receipts, effectiveCfg.IsSingleCrewMode, readOnlyMode: true);
            var modApi = new ModStateStore(loadedDb, economy, null, receipts, effectiveCfg, null);
            var identity = new IdentityStore(effectiveCfg);

            List<WalRecord> replayRecords;
            try
            {
                WalJournal.ScanReadOnly(worldDir, loadedManifest.LastOperationId, out replayRecords);
                for (int i = 0; i < replayRecords.Count; i++)
                {
                    WalRecord rec = replayRecords[i];
                    if (rec.OpKind == (ushort)WalOpKind.ModStateTransaction)
                    {
                        modApi.ApplyWalReplay(rec);
                    }
                    else
                    {
                        economy.ApplyWalReplay(rec);
                        if (rec.OpKind == (ushort)WalOpKind.CrewMutation)
                            modApi.PruneOrphanedState(loadedDb);
                    }
                    if (rec.OperationId > loadedDb.LastOperationId)
                        loadedDb.LastOperationId = rec.OperationId;
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", "Failed to scan or replay WAL journal: " + ex.Message },
                };
            }

            if (inspection != null) return VesselAdmin(loadedDb, null, inspection);
            foreach (PlayerRecord pr in loadedDb.Players.Values)
            {
                if (pr != null)
                {
                    pr.IsOnline = false;
                    pr.CurrentNetId = 0;
                    pr.CurrentBubbleId = 0;
                }
            }

            foreach (VesselRecord vr in loadedDb.Vessels.Values)
            {
                if (vr != null)
                {
                    vr.AssignedBubbleId = 0u;
                    vr.SimState = VesselSimState.Parked;
                }
            }

            Dictionary<string, object> payload = BuildPanelStatusObjectCore(
                loadedDb,
                effectiveCfg,
                identity,
                economy,
                loadedManifest.Generation,
                replayRecords.Count,
                new List<WorldClientSession>(0),
                0,
                0,
                paused: false,
                draining: false,
                bootstrapOrigin: "checkpoint-gen-" + loadedManifest.Generation.ToString(CultureInfo.InvariantCulture),
                resolvedState: "stopped",
                actualPort: effectiveCfg.Port,
                uptimeSeconds: 0L,
                serverVersion: serverVersion,
                pinnedMods: new List<object>(0),
                loadedServerPlugins: new List<object>(0));
            payload["valid"] = true;
            return payload;
        }

        internal static int RunOfflineResetPlayer(
            string worldDir,
            ServerConfig cfg,
            string rawTarget,
            out string jsonResult,
            out string errorMessage)
        {
            jsonResult = "";
            errorMessage = "";
            string cleanTarget = (rawTarget ?? "").Trim();
            if (!IdentityStore.TryNormalizePersistentIdentifier(cleanTarget, out string normalizedTarget) ||
                (!Guid.TryParse(normalizedTarget, out Guid targetPid) &&
                 !IdentityStore.TryDerivePlayerIdFromHexKey(normalizedTarget, out targetPid)) ||
                targetPid == Guid.Empty)
            {
                errorMessage = "Invalid target identifier. Specify a PlayerId GUID or 64-character public key hex.";
                return 2;
            }

            if (string.IsNullOrWhiteSpace(worldDir) ||
                (!File.Exists(Path.Combine(worldDir, "current.manifest")) &&
                 !File.Exists(Path.Combine(worldDir, "previous.manifest")) &&
                 !HasExistingCheckpointArtifacts(worldDir)))
            {
                errorMessage = "World directory does not contain an existing initialized world.";
                return 2;
            }

            CheckpointWriter lockedCheckpoints = null;
            try
            {
                lockedCheckpoints = new CheckpointWriter(worldDir);
                lockedCheckpoints.AcquireWorldLock();
            }
            catch (IOException)
            {
                try { lockedCheckpoints?.Dispose(); } catch { }
                errorMessage = "World directory is currently locked by another SailwindCoop.Server process.";
                return 3;
            }

            WorldServerHost host = null;
            try
            {
                host = new WorldServerHost(worldDir, new OfflineNoOpTransport(), cfg, lockedCheckpoints, offlineMaintenanceMode: true);
                if (!host.Database.Players.TryGetValue(targetPid, out PlayerRecord existingPlayer) || existingPlayer == null)
                {
                    errorMessage = "Player record not found in world database: " + targetPid.ToString("N");
                    host.SimulateCrashDispose();
                    host = null;
                    return 2;
                }

                string targetName = SanitizeForLog(existingPlayer.Name);
                string summary = host.ExecuteAdminCommand("reset-player " + targetPid.ToString("N"));
                if (host.Database.Players.ContainsKey(targetPid))
                {
                    errorMessage = string.IsNullOrWhiteSpace(summary) ? "Reset-player failed to remove player record." : summary;
                    host.SimulateCrashDispose();
                    host = null;
                    return 2;
                }

                GenerationManifest manifest = host.WriteAndPruneCheckpoint();
                host._shutdownSaved = true;
                host.Dispose();
                host = null;

                jsonResult = SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "ok", true },
                    { "playerId", targetPid.ToString("N") },
                    { "name", targetName },
                    { "generation", manifest != null ? manifest.Generation : 0L },
                    { "summary", summary ?? "" },
                }, pretty: false);
                return 0;
            }
            catch (Exception ex)
            {
                errorMessage = "Offline reset-player failed: " + ex.Message;
                try { host?.SimulateCrashDispose(); } catch { }
                return 2;
            }
            finally
            {
                try { if (host != null) host.SimulateCrashDispose(); } catch { }
            }
        }

        private sealed class OfflineNoOpTransport : IWorldServerTransport
        {
            public void SendToPeer(uint peerSessionId, byte channel, LiteNetLib.DeliveryMethod method, INetMessage msg) { }
            public void SendRawEnvelope(uint peerSessionId, byte channel, LiteNetLib.DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload) { }
            public void SendRawDirect(uint peerSessionId, byte channel, LiteNetLib.DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload) { }
            public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail) { }
        }

        internal static Dictionary<string, object> BuildPanelStatusObjectCore(
            WorldDatabase database,
            ServerConfig config,
            IdentityStore identity,
            EconomyEngine economy,
            long generation,
            long replayedWalRecords,
            List<WorldClientSession> onlineSorted,
            int activeBubbleCount,
            int playingCount,
            bool paused,
            bool draining,
            string bootstrapOrigin,
            string resolvedState,
            int actualPort,
            long uptimeSeconds,
            string serverVersion,
            List<object> pinnedMods,
            List<object> loadedServerPlugins)
        {
            string joinLink = "";
            if (!string.IsNullOrWhiteSpace(config.PublicEndpoint) && actualPort > 0)
            {
                try { joinLink = SteamJoinLink.FormatServer(config.PublicEndpoint, actualPort); }
                catch { joinLink = ""; }
            }

            if (pinnedMods == null)
                pinnedMods = new List<object>();

            var pubKeyByPlayerId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var onlinePlayers = new List<object>(onlineSorted.Count);
            for (int i = 0; i < onlineSorted.Count; i++)
            {
                WorldClientSession s = onlineSorted[i];
                Guid effPid = s.EffectivePlayerId;
                string effPubKey = s.EffectivePubKeyHex;
                string pidHex = effPid != Guid.Empty ? effPid.ToString("N") : "";
                if (!string.IsNullOrEmpty(pidHex) && !string.IsNullOrEmpty(effPubKey))
                    pubKeyByPlayerId[pidHex] = effPubKey;

                string onlineCrewId = "";
                string onlineCrewName = "";
                bool onlineCrewLeader = false;
                if (effPid != Guid.Empty &&
                    database.Players.TryGetValue(effPid, out PlayerRecord opr) &&
                    database.Crews.TryGetValue(opr.CrewId, out CrewRecord oCrew))
                {
                    onlineCrewId = oCrew.CrewId.ToString("N");
                    onlineCrewName = SanitizeForLog(oCrew.Name);
                    onlineCrewLeader = oCrew.LeaderPlayerId == effPid;
                }

                onlinePlayers.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "netId", s.NetId },
                    { "playerId", pidHex },
                    { "name", SanitizeForLog(s.EffectivePlayerName) },
                    { "stage", s.Stage.ToString() },
                    { "bubbleId", s.Routing.BubbleId },
                    { "isBubbleLeader", s.Routing.IsBubbleLeader },
                    { "aboardBoatIndex", s.AboardBoatIndex },
                    { "pingMs", s.PingMs },
                    { "endpoint", s.Endpoint ?? "" },
                    { "crewId", onlineCrewId },
                    { "crewName", onlineCrewName },
                    { "isCrewLeader", onlineCrewLeader },
                });
            }

            var adminSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var whitelistSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var blacklistSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectNormalizedIds(config.AdminIds, adminSet);
            CollectNormalizedIds(config.WhitelistIds, whitelistSet);
            CollectNormalizedIds(config.BlacklistIds, blacklistSet);

            var knownList = new List<object>(database.Players.Count + 8);
            var seenKnownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sortedPlayers = new List<PlayerRecord>(database.Players.Values);
            sortedPlayers.Sort((a, b) => b.LastSeenUtcMs.CompareTo(a.LastSeenUtcMs));
            for (int i = 0; i < sortedPlayers.Count; i++)
            {
                PlayerRecord pr = sortedPlayers[i];
                string pidHex = pr.PlayerId != Guid.Empty ? pr.PlayerId.ToString("N") : "";
                if (!string.IsNullOrEmpty(pidHex)) seenKnownIds.Add(pidHex);
                pubKeyByPlayerId.TryGetValue(pidHex, out string pubHex);
                bool isAdmin = identity.IsAdmin(pr.PlayerId, pubHex) || adminSet.Contains(pidHex);
                bool isWhitelisted = identity.IsExplicitlyWhitelisted(pr.PlayerId, pubHex) || whitelistSet.Contains(pidHex);
                bool isBanned = identity.IsBanned(pr.PlayerId, pubHex) || blacklistSet.Contains(pidHex);
                if (!string.IsNullOrEmpty(pubHex))
                {
                    if (adminSet.Contains(pubHex)) seenKnownIds.Add(pubHex);
                    if (whitelistSet.Contains(pubHex)) seenKnownIds.Add(pubHex);
                    if (blacklistSet.Contains(pubHex)) seenKnownIds.Add(pubHex);
                }

                string knownCrewId = "";
                string knownCrewName = "";
                bool knownCrewLeader = false;
                if (pr.CrewId != Guid.Empty && database.Crews.TryGetValue(pr.CrewId, out CrewRecord kCrew))
                {
                    knownCrewId = kCrew.CrewId.ToString("N");
                    knownCrewName = SanitizeForLog(kCrew.Name);
                    knownCrewLeader = kCrew.LeaderPlayerId == pr.PlayerId;
                }

                int[] activeCur = economy != null
                    ? (economy.ResolveActiveWallet(pr, out _) ?? pr.Currencies ?? new int[4])
                    : (pr.Currencies ?? new int[4]);
                int[] curCopy = new int[4];
                Array.Copy(activeCur, curCopy, Math.Min(4, activeCur.Length));
                int[] resCopy = new int[4];
                if (pr.PersonalReserve != null)
                    Array.Copy(pr.PersonalReserve, resCopy, Math.Min(4, pr.PersonalReserve.Length));

                knownList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "playerId", pidHex },
                    { "name", SanitizeForLog(pr.Name) },
                    { "isOnline", pr.IsOnline },
                    { "lastSeenUtcMs", pr.LastSeenUtcMs },
                    { "currencies", curCopy },
                    { "personalReserve", resCopy },
                    { "hasCompletedInitialSpawn", pr.HasCompletedInitialSpawn },
                    { "crewId", knownCrewId },
                    { "crewName", knownCrewName },
                    { "isCrewLeader", knownCrewLeader },
                    { "supportBoatIndex", (int)pr.SupportBoatIndex },
                    { "supportSceneKey", pr.SupportSceneKey ?? "" },
                    { "isAdmin", isAdmin },
                    { "isWhitelisted", isWhitelisted },
                    { "isBanned", isBanned },
                });
            }

            var extraIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectExtraIds(HashSet<string> sourceSet)
            {
                foreach (string id in sourceSet)
                {
                    if (seenKnownIds.Contains(id)) continue;
                    if (id.Length == 64 && IdentityStore.TryDerivePlayerIdFromHexKey(id, out Guid derivedId) &&
                        seenKnownIds.Contains(derivedId.ToString("N")))
                    {
                        continue;
                    }
                    extraIds.Add(id);
                }
            }
            CollectExtraIds(adminSet);
            CollectExtraIds(whitelistSet);
            CollectExtraIds(blacklistSet);
            foreach (string id in extraIds)
            {
                knownList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "playerId", id },
                    { "name", "" },
                    { "isOnline", false },
                    { "lastSeenUtcMs", 0L },
                    { "currencies", new int[4] },
                    { "supportBoatIndex", 0 },
                    { "supportSceneKey", "" },
                    { "isAdmin", adminSet.Contains(id) },
                    { "isWhitelisted", whitelistSet.Contains(id) },
                    { "isBanned", blacklistSet.Contains(id) },
                });
            }

            var sortedVessels = new List<VesselRecord>(database.Vessels.Values);
            sortedVessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
            var vesselList = new List<object>(sortedVessels.Count);
            for (int i = 0; i < sortedVessels.Count; i++)
            {
                VesselRecord v = sortedVessels[i];
                int mooredCount = 0;
                if (v.Moorings != null)
                {
                    for (int mIdx = 0; mIdx < v.Moorings.Count; mIdx++)
                    {
                        if (v.Moorings[mIdx].IsActive) mooredCount++;
                    }
                }
                string vOwnerCrewId = v.OwnerCrewId != Guid.Empty ? v.OwnerCrewId.ToString("N") : "";
                string vOwnerCrewName = v.OwnerCrewId != Guid.Empty && database.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord vCrew)
                    ? SanitizeForLog(vCrew.Name)
                    : "";
                string vHullName = DescribeBoatSceneIndex(v.PrefabIndex);
                string vCustomName = SanitizeForLog(v.CustomName ?? "", VesselManifestDto.MaxCustomNameChars);
                string vDisplayName = vCustomName.Length > 0 ? vCustomName : vHullName;

                vesselList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "vesselId", v.VesselId.ToString("N") },
                    { "boatIndex", (int)v.BoatIndex },
                    { "prefabIndex", v.PrefabIndex },
                    { "hullName", vHullName },
                    { "customName", vCustomName },
                    { "displayName", vDisplayName },
                    { "ownerCrewId", vOwnerCrewId },
                    { "ownerCrewName", vOwnerCrewName },
                    { "needsInitialDockMooring", v.NeedsInitialDockMooring },
                    { "isStored", v.IsStored },
                    { "storageKind", (int)v.StorageKind },
                    { "simState", v.SimState.ToString() },
                    { "bubbleId", v.AssignedBubbleId },
                    { "x", v.RealPos.x },
                    { "y", v.RealPos.y },
                    { "z", v.RealPos.z },
                    { "hullDamage", v.HullDamage },
                    { "waterLevel", v.WaterLevel },
                    { "oakum", v.Oakum },
                    { "anchorSet", v.AnchorSet },
                    { "mooredCount", mooredCount },
                });
            }

            var sortedCrews = new List<CrewRecord>(database.Crews.Values);
            sortedCrews.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var crewList = new List<object>(sortedCrews.Count);
            for (int i = 0; i < sortedCrews.Count; i++)
            {
                CrewRecord c = sortedCrews[i];
                var memberIds = new List<string>(c.MemberPlayerIds.Count);
                for (int m = 0; m < c.MemberPlayerIds.Count; m++)
                    memberIds.Add(c.MemberPlayerIds[m].ToString("N"));
                var ownedBoatIndices = new List<int>(c.OwnedVesselIds.Count);
                for (int b = 0; b < c.OwnedVesselIds.Count; b++)
                {
                    if (database.Vessels.TryGetValue(c.OwnedVesselIds[b], out VesselRecord ov))
                        ownedBoatIndices.Add((int)ov.BoatIndex);
                }
                ownedBoatIndices.Sort();
                int activeMissions = 0;
                if (c.SavedMissions != null)
                {
                    for (int m = 0; m < c.SavedMissions.Count; m++)
                        if (c.SavedMissions[m].GoodPrefabIndex != 0 || c.SavedMissions[m].GoodCount != 0)
                            activeMissions++;
                }
                if (database.Contracts != null && database.Contracts.Count > 0)
                {
                    var activeContractIds = new HashSet<Guid>();
                    if (c.ActiveContracts != null)
                    {
                        for (int m = 0; m < c.ActiveContracts.Count; m++)
                        {
                            Guid cid = c.ActiveContracts[m];
                            if (database.Contracts.TryGetValue(cid, out ContractRecord cr) &&
                                cr != null && !cr.Completed && !cr.Abandoned)
                                activeContractIds.Add(cid);
                        }
                    }
                    foreach (ContractRecord cr in database.Contracts.Values)
                    {
                        if (cr != null && !cr.Completed && !cr.Abandoned && cr.CrewId == c.CrewId)
                            activeContractIds.Add(cr.ContractId);
                    }
                    activeMissions += activeContractIds.Count;
                }
                crewList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "crewId", c.CrewId.ToString("N") },
                    { "name", SanitizeForLog(c.Name) },
                    { "leaderPlayerId", c.LeaderPlayerId != Guid.Empty ? c.LeaderPlayerId.ToString("N") : "" },
                    { "isGlobalSingleCrew", c.IsGlobalSingleCrew },
                    { "isExplicitTeam", c.IsExplicitTeam },
                    { "isSolo", !c.IsExplicitTeam && c.MemberPlayerIds.Count <= 1 },
                    { "useSharedTreasury", c.UseSharedTreasury },
                    { "treasury", c.Treasury ?? new int[4] },
                    { "memberPlayerIds", memberIds },
                    { "ownedBoatIndices", ownedBoatIndices },
                    { "activeMissionCount", activeMissions },
                });
            }

            var requiredMods = config.RequiredModGuids != null ? new List<string>(config.RequiredModGuids) : new List<string>();
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "state", resolvedState },
                { "version", serverVersion ?? "" },
                { "protocolVersion", Protocol.Version },
                { "vesselAdminVersion", 1 },
                { "boundPort", actualPort },
                { "bindAddress", config.BindAddress ?? "0.0.0.0" },
                { "publicEndpoint", config.PublicEndpoint ?? "" },
                { "joinLink", joinLink },
                { "uptimeSeconds", Math.Max(0L, uptimeSeconds) },
                { "utcMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                { "worldId", database.WorldId ?? "" },
                { "worldName", config.WorldName ?? "" },
                { "bootstrapOrigin", bootstrapOrigin ?? "" },
                { "startRegion", ServerConfig.FormatRegionName(database.StartRegion) },
                { "serverTick", database.ServerTick },
                { "gameDay", database.GameDay },
                { "timeOfDay", database.TimeOfDay },
                { "paused", paused },
                { "draining", draining },
                { "pauseWhenEmpty", config.PauseWhenEmpty },
                { "crewMode", config.NormalizedCrewMode },
                { "spawnPolicy", config.NormalizedSpawnPolicy },
                { "allowCrewVesselTeleport", config.AllowCrewVesselTeleport },
                { "lockVesselsToCrew", config.LockVesselsToCrew },
                { "sharedWallet", config.IsSingleCrewMode },
                { "allowSteamFriendJoin", config.AllowSteamFriendJoin },
                { "hasPasscode", !string.IsNullOrEmpty(config.Passcode) },
                { "maxClients", Math.Max(1, config.MaxClients) },
                { "generation", generation },
                { "lastOperationId", database.LastOperationId },
                { "replayedWalRecords", replayedWalRecords },
                { "itemCount", database.Items.Count },
                { "vesselCount", database.Vessels.Count },
                { "activeBubbles", activeBubbleCount },
                { "onlineCount", playingCount },
                { "connectedPeers", onlineSorted.Count },
                { "requiredModGuids", requiredMods },
                { "pinFirstClientMods", config.PinFirstClientMods },
#if !THUNDERSTORE
                { "shareMods", config.ShareMods },
#endif
                { "pinnedMods", pinnedMods },
                { "enableServerPlugins", config.EnableServerPlugins },
                { "loadedServerPlugins", loadedServerPlugins ?? new List<object>(0) },
                { "onlinePlayers", onlinePlayers },
                { "knownPlayers", knownList },
                { "vessels", vesselList },
                { "crews", crewList },
            };
        }

        private List<object> BuildLoadedServerPluginsStatus()
        {
            ServerPluginRegistrationInfo[] infos = PluginHost != null
                ? PluginHost.GetPluginInfos()
                : Array.Empty<ServerPluginRegistrationInfo>();
            var list = new List<object>(infos.Length);
            for (int i = 0; i < infos.Length; i++)
            {
                ServerPluginRegistrationInfo p = infos[i];
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "guid", p.PluginGuid ?? "" },
                    { "name", p.DisplayName ?? "" },
                    { "version", p.Version ?? "" },
                    { "apiVersion", p.ApiVersion },
                    { "faulted", p.Suspended },
                    { "suspended", p.Suspended },
                    { "errorCount", p.ErrorCount },
                });
            }
            return list;
        }

        private static void CollectNormalizedIds(List<string> rawList, HashSet<string> dest)
        {
            if (rawList == null) return;
            for (int i = 0; i < rawList.Count; i++)
            {
                if (IdentityStore.TryNormalizePersistentIdentifier(rawList[i], out string norm))
                    dest.Add(norm);
            }
        }

        /// <summary>Releases locks/streams without writing a clean shutdown checkpoint (for crash recovery tests).</summary>
        public void SimulateCrashDispose()
        {
            if (_disposed) return;
            _disposed = true;
            _draining = true;
            _shutdownSaved = true;
            DetachTransportEvents();
#if !THUNDERSTORE
            try { ModSharing?.Dispose(); } catch { }
#endif
            Wal?.Dispose();
            Checkpoints?.Dispose();
            (_transport as IDisposable)?.Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_shutdownSaved)
            {
                try { DrainAndSave(); } catch { }
            }
            try { PluginHost?.ShutdownAll(); } catch { }
#if !THUNDERSTORE
            try { ModSharing?.Dispose(); } catch { }
#endif
            if (ModApi != null)
                ModApi.ServerPluginDeltaEmitted -= BroadcastServerPluginDelta;
            DetachTransportEvents();
            Wal?.Dispose();
            Checkpoints?.Dispose();
            (_transport as IDisposable)?.Dispose();
        }

        private void HandleModStateWrite(WorldClientSession session, ModStateWriteMsg msg, long logicNowMs, long wallNowMs)
        {
            if (ModApi == null || ModRouter == null || session == null || msg == null)
                return;

            int estBytes = 64 + (msg.Ops != null ? msg.Ops.Length * 128 : 0);
            if (!ModRouter.TryConsumeStateWriteQuota(session.SessionId, logicNowMs, estBytes))
            {
                if (msg.ClientRequestGuid != Guid.Empty)
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new OperationReceiptMsg
                    {
                        OperationId = 0UL,
                        ClientRequestGuid = msg.ClientRequestGuid,
                        Status = (byte)OperationReceiptStatus.Rejected,
                        DomainRevision = Database.DomainRevision,
                        ResultPayload = Encoding.UTF8.GetBytes("ModStateWrite rate limit exceeded."),
                    });
                }
                return;
            }

            Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble);
            bool ok = ModApi.ApplyClientWrite(
                session.PlayerId,
                session.NetId,
                bubble,
                session.Routing.IsBubbleLeader,
                session.Routing.BubbleEpoch,
                null,
                session.ModApis,
                msg,
                wallNowMs,
                out OperationReceiptMsg receipt,
                out List<ModStateDeltaEntry> emittedDeltas);

            if (receipt != null)
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, receipt);

            if (ok && emittedDeltas != null && emittedDeltas.Count > 0)
                BroadcastModDeltas(session.NetId, emittedDeltas);
        }

        private void BroadcastServerPluginDelta(ModStateDeltaEntry entry)
        {
            if (entry == null) return;
            BroadcastModDeltas(1u, new List<ModStateDeltaEntry>(1) { entry });
        }

        private void BroadcastModDeltas(uint sourceNetId, List<ModStateDeltaEntry> entries)
        {
            if (entries == null || entries.Count == 0) return;
            foreach (WorldClientSession target in _sessionsById.Values)
            {
                if ((target.Stage != PeerJoinStage.Playing &&
                     !(target.Stage == PeerJoinStage.WaitingCatchUpAck && target.InitialModBaselinesSent)) ||
                    target.NetId == 0u)
                    continue;

                var byMod = new Dictionary<uint, List<ModStateDeltaEntry>>();
                for (int i = 0; i < entries.Count; i++)
                {
                    ModStateDeltaEntry e = entries[i];
                    if (e == null) continue;
                    if (e.ModId != ModStateStore.SystemPeerDirectoryModId && !HasModId(target.ModApis, e.ModId))
                        continue;

                    if (e.Visibility == ModVisibility.OwnerOnly)
                    {
                        if (e.Scope != ModStateScope.Player || e.EntityGuid != target.PlayerId)
                            continue;
                    }
                    else if (e.Visibility == ModVisibility.BubbleOnly)
                    {
                        bool serverSystemDelete = sourceNetId == 1u && (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
                        if (!serverSystemDelete && !CanReceiveBubbleOnlyDelta(target, e, sourceNetId))
                            continue;
                    }

                    if (!byMod.TryGetValue(e.ModId, out List<ModStateDeltaEntry> modList))
                        byMod[e.ModId] = modList = new List<ModStateDeltaEntry>();
                    modList.Add(e);
                }

                foreach (var kv in byMod)
                {
                    int idx = 0;
                    while (idx < kv.Value.Count)
                    {
                        var batch = new List<ModStateDeltaEntry>(ModStateDeltaMsg.MaxEntries);
                        int est = 12;
                        while (idx < kv.Value.Count && batch.Count < ModStateDeltaMsg.MaxEntries)
                        {
                            int eb = kv.Value[idx].EstimateWireBytes();
                            if (batch.Count > 0 && est + eb > ModStateDeltaMsg.MaxTotalBytes - 128)
                                break;
                            batch.Add(kv.Value[idx++]);
                            est += eb;
                        }
                        byte deltaChannel = target.Stage == PeerJoinStage.WaitingCatchUpAck
                            ? PeerExt.InteractiveChannel
                            : PeerExt.BulkStateChannel;
                        _transport.SendToPeer(target.SessionId, deltaChannel, DeliveryMethod.ReliableOrdered, new ModStateDeltaMsg
                        {
                            ModId = kv.Key,
                            SourceNetId = sourceNetId,
                            Entries = batch.ToArray(),
                        });
                    }
                }
            }
        }

        private bool CanReceiveBubbleOnlyDelta(WorldClientSession target, ModStateDeltaEntry e, uint sourceNetId)
        {
            if (target == null || target.Routing.BubbleId == 0u ||
                !Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId, out ActiveBubble tb))
                return false;

            switch (e.Scope)
            {
                case ModStateScope.Vessel:
                {
                    ushort boatIdx = (ushort)Math.Min(ushort.MaxValue, e.EntityUInt);
                    if (boatIdx == 0 && e.EntityGuid != Guid.Empty && Database.Vessels.TryGetValue(e.EntityGuid, out VesselRecord vr))
                        boatIdx = vr.BoatIndex;
                    return boatIdx != 0 && tb.SimulatedBoatIndices.Contains(boatIdx);
                }

                case ModStateScope.Item:
                {
                    if (ModApi != null && ModApi.TryResolveItemContext(e.EntityUInt, out _, out ushort boatIdx, out Guid holderId))
                    {
                        if (boatIdx != 0)
                            return tb.SimulatedBoatIndices.Contains(boatIdx);
                        if (holderId != Guid.Empty && _onlineSessionByPlayerId.TryGetValue(holderId, out uint hSid) &&
                            _sessionsById.TryGetValue(hSid, out WorldClientSession holderSess))
                            return holderSess.Routing.BubbleId == tb.BubbleId;
                    }
                    return sourceNetId != 0u &&
                           _sessionsByNetId.TryGetValue(sourceNetId, out WorldClientSession srcItemSess) &&
                           srcItemSess.Routing.BubbleId == tb.BubbleId;
                }

                case ModStateScope.Player:
                {
                    if (e.EntityGuid == Guid.Empty) return false;
                    if (_onlineSessionByPlayerId.TryGetValue(e.EntityGuid, out uint pSid) &&
                        _sessionsById.TryGetValue(pSid, out WorldClientSession subjectSess))
                        return subjectSess.Routing.BubbleId == tb.BubbleId;
                    return Database.Players.TryGetValue(e.EntityGuid, out PlayerRecord spr) &&
                           spr.CurrentBubbleId == tb.BubbleId;
                }

                default:
                    return sourceNetId != 0u &&
                           _sessionsByNetId.TryGetValue(sourceNetId, out WorldClientSession srcSess) &&
                           srcSess.Routing.BubbleId == tb.BubbleId;
            }
        }

        private void SendModBaselines(WorldClientSession target, List<ModStateBaselineMsg> baselines, byte channel = PeerExt.BulkStateChannel)
        {
            if (target == null || baselines == null || baselines.Count == 0) return;
            for (int i = 0; i < baselines.Count; i++)
                _transport.SendToPeer(target.SessionId, channel, DeliveryMethod.ReliableOrdered, baselines[i]);
        }

        private List<ModStateDeltaEntry> BuildSystemPeerDirectoryEntries(uint excludeNetId)
        {
            var list = new List<ModStateDeltaEntry>();
            foreach (WorldClientSession s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.NetId == 0u || s.NetId == excludeNetId || s.PlayerId == Guid.Empty)
                    continue;
                list.Add(BuildPeerDirectoryDeltaEntry(s.NetId, s.PlayerId, s.PlayerName, s.ModApis, deleted: false));
            }
            return list;
        }

        private void BroadcastPeerDirectoryDelta(uint peerNetId, Guid playerId, string playerName, ModRegistrationRecord[] mods, bool deleted)
        {
            if (peerNetId == 0u || playerId == Guid.Empty) return;
            ModStateDeltaEntry entry = BuildPeerDirectoryDeltaEntry(peerNetId, playerId, playerName, mods, deleted);
            var delta = new ModStateDeltaMsg
            {
                ModId = ModStateStore.SystemPeerDirectoryModId,
                SourceNetId = 1u,
                Entries = new[] { entry },
            };
            foreach (WorldClientSession other in _sessionsById.Values)
            {
                if (other.NetId == peerNetId) continue;
                bool waitingAfterInitial = other.Stage == PeerJoinStage.WaitingCatchUpAck && other.InitialModBaselinesSent;
                if (other.Stage != PeerJoinStage.Playing && !waitingAfterInitial) continue;
                byte channel = waitingAfterInitial ? PeerExt.InteractiveChannel : PeerExt.BulkStateChannel;
                _transport.SendToPeer(other.SessionId, channel, DeliveryMethod.ReliableOrdered, delta);
            }
        }

        private static ModStateDeltaEntry BuildPeerDirectoryDeltaEntry(uint peerNetId, Guid playerId, string playerName, ModRegistrationRecord[] mods, bool deleted)
        {
            byte[] payload = Array.Empty<byte>();
            if (!deleted)
            {
                ModRegistrationRecord[] arr = mods ?? Array.Empty<ModRegistrationRecord>();
                int count = Math.Min(HelloExtMsg.MaxClientModApis, arr.Length);
                string cleanName = string.IsNullOrEmpty(playerName) ? "" : (playerName.Length > 64 ? playerName.Substring(0, 64) : playerName);
                using (var ms = new MemoryStream(2 + count * 6 + 68))
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write((ushort)count);
                    for (int i = 0; i < count; i++)
                    {
                        ModRegistrationRecord m = arr[i];
                        bw.Write(m != null ? m.ModId : 0u);
                        bw.Write(m != null ? m.SchemaVersion : (ushort)0);
                    }
                    bw.Write(cleanName);
                    payload = ms.ToArray();
                }
            }

            return new ModStateDeltaEntry
            {
                ModId = ModStateStore.SystemPeerDirectoryModId,
                Scope = ModStateScope.Player,
                DeltaFlags = deleted ? ModStateDeltaFlags.Deleted : ModStateDeltaFlags.FromServerPlugin,
                Visibility = ModVisibility.Public,
                WritePolicy = ModWritePolicy.ServerPluginOnly,
                KeyId = 1,
                EntityGuid = playerId,
                EntityUInt = peerNetId,
                EntitySceneKey = "",
                Revision = deleted ? 2u : 1u,
                Value = payload,
            };
        }

        private static ModRegistrationRecord[] SanitizeSessionModApis(ModRegistrationRecord[] raw)
        {
            if (raw == null || raw.Length == 0) return Array.Empty<ModRegistrationRecord>();
            int count = Math.Min(HelloExtMsg.MaxClientModApis, raw.Length);
            var list = new List<ModRegistrationRecord>(count);
            for (int i = 0; i < count; i++)
            {
                ModRegistrationRecord r = raw[i];
                if (r == null || string.IsNullOrWhiteSpace(r.ModGuid)) continue;
                string guid = ModIdHasher.NormalizeGuid(r.ModGuid);
                if (!ModIdHasher.IsValidModGuid(guid, allowReservedCoopPrefix: false)) continue;
                list.Add(new ModRegistrationRecord
                {
                    ModGuid = guid,
                    DisplayName = ModIdHasher.SanitizeToken(r.DisplayName, ModIdHasher.MaxDisplayNameChars),
                    ModVersion = ModIdHasher.SanitizeToken(r.ModVersion, ModIdHasher.MaxModVersionChars),
                    ModId = ModIdHasher.ComputeModId(guid),
                    SchemaVersion = r.SchemaVersion == 0 ? (ushort)1 : r.SchemaVersion,
                    Requirement = r.Requirement,
                    ConfigFingerprint = r.ConfigFingerprint,
                    PrefabFingerprint = r.PrefabFingerprint,
                    Flags = r.Flags,
                });
            }
            return list.ToArray();
        }

        private static bool HasModId(ModRegistrationRecord[] mods, uint modId)
        {
            if (mods == null || modId == 0u) return false;
            for (int i = 0; i < mods.Length; i++)
                if (mods[i] != null && mods[i].ModId == modId) return true;
            return false;
        }

        private PeerSessionSnapshot BuildPeerSnapshot(WorldClientSession s)
        {
            ushort aboardBoat = (s.AboardBoatIndex != 0 && s.AboardBoatIndex != ushort.MaxValue) ? s.AboardBoatIndex : (ushort)0;
            Vector3 pos = s.Routing.RealPos;
            if (pos == Vector3.zero &&
                aboardBoat != 0 &&
                Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord aboardVessel) &&
                aboardVessel != null)
            {
                pos = aboardVessel.RealPos;
            }
            return new PeerSessionSnapshot
            {
                SessionId = s.SessionId,
                NetId = s.NetId,
                PlayerId = s.PlayerId,
                PlayerName = s.PlayerName,
                BubbleId = s.Routing.BubbleId,
                IsBubbleLeader = s.Routing.IsBubbleLeader,
                AboardBoatIndex = aboardBoat,
                PingMs = s.PingMs,
                RealX = pos.x,
                RealY = pos.y,
                RealZ = pos.z,
            };
        }

        private static bool IsWindowsReservedDeviceName(string stem)
        {
            if (string.IsNullOrEmpty(stem)) return false;
            switch (stem.ToLowerInvariant())
            {
                case "con":
                case "prn":
                case "aux":
                case "nul":
                case "com1":
                case "com2":
                case "com3":
                case "com4":
                case "com5":
                case "com6":
                case "com7":
                case "com8":
                case "com9":
                case "lpt1":
                case "lpt2":
                case "lpt3":
                case "lpt4":
                case "lpt5":
                case "lpt6":
                case "lpt7":
                case "lpt8":
                case "lpt9":
                    return true;
                default:
                    return false;
            }
        }

        private static string SanitizePluginFolderName(string pluginGuid)
        {
            string normalized = ModIdHasher.NormalizeGuid(pluginGuid).ToLowerInvariant();
            if (string.IsNullOrEmpty(normalized))
                throw new InvalidOperationException("Plugin GUID must not be empty.");
            var sb = new StringBuilder(normalized.Length);
            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            string safe = sb.ToString().Trim('.');
            if (string.IsNullOrEmpty(safe) || safe == "." || safe == "..")
                throw new InvalidOperationException("Plugin GUID cannot map to a safe directory name.");
            int dot = safe.IndexOf('.');
            string stem = dot >= 0 ? safe.Substring(0, dot) : safe;
            if (IsWindowsReservedDeviceName(stem))
                safe = "_" + safe;
            return safe;
        }

        private static string TrimNonRootSep(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            return fullPath.Length > root.Length
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;
        }

        private static bool HasReparsePointInPath(string rootDir, string targetDir)
        {
            StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string rootTrimmed = TrimNonRootSep(Path.GetFullPath(rootDir));
            string walk = TrimNonRootSep(Path.GetFullPath(targetDir));
            while (!string.IsNullOrEmpty(walk))
            {
#if HEADLESS_SERVER
                if (new DirectoryInfo(walk).LinkTarget != null || new FileInfo(walk).LinkTarget != null)
                    return true;
#endif
                try
                {
                    if ((File.GetAttributes(walk) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }

                if (string.Equals(walk, rootTrimmed, pathCmp))
                    break;
                DirectoryInfo parent = Directory.GetParent(walk);
                if (parent == null) break;
                walk = TrimNonRootSep(parent.FullName);
            }
            return false;
        }

        private sealed class ScopedServerWorldView : ISailwindServerWorldView
        {
            private readonly WorldServerHost _host;
            private readonly string _immutablePluginGuid;
            private readonly object _fallbackSync = new object();

            private object DataLock => _host.Economy != null ? _host.Economy.TxSyncRoot : _fallbackSync;

            public ScopedServerWorldView(WorldServerHost host, string immutablePluginGuid)
            {
                _host = host;
                _immutablePluginGuid = immutablePluginGuid ?? "";
            }

            public bool IsPaused => _host._paused;
            public int StartRegion => _host.Database.StartRegion;
            public bool IsSingleCrewMode => _host.Economy != null && _host.Economy.IsSingleCrewMode;

            public ulong EconomyRevision => unchecked(
                (ulong)_host.Database.DomainRevision +
                (_host.ModCompat != null ? _host.ModCompat.CompatEconomyRevision : 0UL));

            public string GetPluginDataDirectory()
            {
                StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string safeFolder = SanitizePluginFolderName(_immutablePluginGuid);
                string worldRoot = TrimNonRootSep(Path.GetFullPath(_host._worldDir));
                string pluginDataRoot = TrimNonRootSep(Path.GetFullPath(Path.Combine(worldRoot, "plugin_data")));
                string resolved = Path.GetFullPath(Path.Combine(pluginDataRoot, safeFolder));
                string expectedPrefix = pluginDataRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? pluginDataRoot
                    : (pluginDataRoot + Path.DirectorySeparatorChar);
                if (!resolved.StartsWith(expectedPrefix, pathCmp))
                    throw new InvalidOperationException("Plugin data directory escaped world directory.");
                if (HasReparsePointInPath(worldRoot, resolved))
                    throw new InvalidOperationException("Symlink/reparse segment rejected inside plugin data directory.");
                Directory.CreateDirectory(resolved);
                return resolved;
            }

            public IReadOnlyList<VesselWorldSnapshot> GetVessels()
            {
                lock (DataLock)
                {
                var vessels = new List<VesselRecord>(_host.Database.Vessels.Values);
                vessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                var result = new List<VesselWorldSnapshot>(vessels.Count);
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord v = vessels[i];
                    if (v == null || v.IsStored) continue;
                    int mooredCount = 0;
                    if (v.Moorings != null)
                    {
                        for (int m = 0; m < v.Moorings.Count; m++)
                            if (v.Moorings[m].IsActive) mooredCount++;
                    }
                    Quaternion q = v.Rot;
                    double qLenSq = (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w;
                    float yawDeg = 0f;
                    if (qLenSq > 1e-10)
                    {
                        double invLen = 1.0 / Math.Sqrt(qLenSq);
                        double qx = q.x * invLen, qy = q.y * invLen, qz = q.z * invLen, qw = q.w * invLen;
                        double siny = 2.0 * (qw * qy + qx * qz);
                        double cosy = 1.0 - 2.0 * (qx * qx + qy * qy);
                        yawDeg = (float)(Math.Atan2(siny, cosy) * (180.0 / Math.PI));
                        if (float.IsNaN(yawDeg) || float.IsInfinity(yawDeg)) yawDeg = 0f;
                        else
                        {
                            if (yawDeg < 0f) yawDeg += 360f;
                            if (yawDeg >= 360f) yawDeg -= 360f;
                        }
                    }

                    float speedMps = 0f;
                    if (v.SimState == VesselSimState.Simulated)
                    {
                        speedMps = (float)Math.Sqrt((double)v.LinearVel.x * v.LinearVel.x + (double)v.LinearVel.z * v.LinearVel.z);
                        if (float.IsNaN(speedMps) || float.IsInfinity(speedMps)) speedMps = 0f;
                    }

                    string vOwnerCrewName = "";
                    if (v.OwnerCrewId != Guid.Empty && _host.Database.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord vCrew) && vCrew != null)
                        vOwnerCrewName = SanitizeForLog(vCrew.Name);

                    result.Add(new VesselWorldSnapshot
                    {
                        VesselId = v.VesselId,
                        BoatIndex = v.BoatIndex,
                        PrefabIndex = v.PrefabIndex,
                        HullName = DescribeBoatSceneIndex(v.PrefabIndex),
                        CustomName = SanitizeForLog(v.CustomName ?? "", VesselManifestDto.MaxCustomNameChars),
                        OwnerCrewId = v.OwnerCrewId,
                        OwnerCrewName = vOwnerCrewName,
                        SimState = v.SimState,
                        BubbleId = v.AssignedBubbleId,
                        X = v.RealPos.x,
                        Y = v.RealPos.y,
                        Z = v.RealPos.z,
                        HeadingDeg = yawDeg,
                        SpeedMps = speedMps,
                        AnchorSet = v.AnchorSet,
                        MooredCount = mooredCount,
                        HullDamage = v.HullDamage,
                        WaterLevel = v.WaterLevel,
                        Oakum = v.Oakum,
                    });
                }
                return result;
                }
            }

            public IReadOnlyList<PlayerWorldSnapshot> GetPlayers(bool includeOffline = true)
            {
                lock (DataLock)
                {
                var result = new List<PlayerWorldSnapshot>(_host.Database.Players.Count + 4);
                var seen = new HashSet<Guid>();
                foreach (PlayerRecord pr in _host.Database.Players.Values)
                {
                    if (pr == null || pr.PlayerId == Guid.Empty) continue;
                    seen.Add(pr.PlayerId);

                    WorldClientSession sess = null;
                    if (_host._onlineSessionByPlayerId.TryGetValue(pr.PlayerId, out uint sid))
                        _host._sessionsById.TryGetValue(sid, out sess);

                    bool isOnline = sess != null && sess.Stage == PeerJoinStage.Playing;
                    if (!includeOffline && !isOnline) continue;

                    Vector3 pos = pr.SupportPos;
                    ushort aboardBoat = 0;
                    string supportSceneKey = pr.SupportSceneKey ?? "";
                    if (isOnline)
                    {
                        aboardBoat = (sess.AboardBoatIndex != 0 && sess.AboardBoatIndex != ushort.MaxValue) ? sess.AboardBoatIndex : (ushort)0;
                        pos = sess.Routing.RealPos;
                        if (aboardBoat != 0 &&
                            _host.Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord av) && av != null)
                        {
                            if (pos == Vector3.zero)
                                pos = av.RealPos;
                        }
                    }
                    else if (pr.SupportKind == SupportAnchorKind.Vessel)
                    {
                        VesselRecord ov = null;
                        if (pr.SupportVesselId != Guid.Empty)
                            _host.Database.Vessels.TryGetValue(pr.SupportVesselId, out ov);
                        if (ov == null && pr.SupportBoatIndex != 0 && pr.SupportBoatIndex != ushort.MaxValue)
                            _host.Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out ov);
                        if (ov != null && !ov.IsStored)
                        {
                            aboardBoat = ov.BoatIndex;
                            pos = ov.RealPos + (ov.Rot * pr.SupportPos);
                        }
                        else
                        {
                            aboardBoat = 0;
                            supportSceneKey = "";
                            pos = _host.Database.DefaultSpawnPos;
                        }
                    }

                    int[] activeWallet = _host.Economy != null
                        ? (_host.Economy.ResolveActiveWallet(pr, out _) ?? pr.Currencies ?? new int[4])
                        : (pr.Currencies ?? new int[4]);
                    int[] curCopy = new int[4];
                    Array.Copy(activeWallet, curCopy, Math.Min(4, activeWallet.Length));

                    string pCrewName = "";
                    if (pr.CrewId != Guid.Empty && _host.Database.Crews.TryGetValue(pr.CrewId, out CrewRecord pCrew) && pCrew != null)
                        pCrewName = SanitizeForLog(pCrew.Name);

                    result.Add(new PlayerWorldSnapshot
                    {
                        PlayerId = pr.PlayerId,
                        Name = SanitizeForLog(pr.Name),
                        IsOnline = isOnline,
                        NetId = isOnline ? sess.NetId : 0u,
                        BubbleId = isOnline ? sess.Routing.BubbleId : 0u,
                        IsBubbleLeader = isOnline && sess.Routing.IsBubbleLeader,
                        CrewId = pr.CrewId,
                        CrewName = pCrewName,
                        AboardBoatIndex = aboardBoat,
                        SupportKind = aboardBoat != 0 ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        SupportSceneKey = supportSceneKey,
                        X = pos.x,
                        Y = pos.y,
                        Z = pos.z,
                        Currencies = curCopy,
                        IsSleeping = pr.IsSleeping,
                        LastSeenUtcMs = pr.LastSeenUtcMs,
                    });
                }

                foreach (WorldClientSession sess in _host._sessionsById.Values)
                {
                    if (sess.Stage != PeerJoinStage.Playing || sess.PlayerId == Guid.Empty || !seen.Add(sess.PlayerId))
                        continue;
                    ushort aboardBoat = (sess.AboardBoatIndex != 0 && sess.AboardBoatIndex != ushort.MaxValue) ? sess.AboardBoatIndex : (ushort)0;
                    Vector3 pos = sess.Routing.RealPos;
                    if (pos == Vector3.zero && aboardBoat != 0 &&
                        _host.Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord av) && av != null)
                    {
                        pos = av.RealPos;
                    }
                    result.Add(new PlayerWorldSnapshot
                    {
                        PlayerId = sess.PlayerId,
                        Name = SanitizeForLog(sess.PlayerName),
                        IsOnline = true,
                        NetId = sess.NetId,
                        BubbleId = sess.Routing.BubbleId,
                        IsBubbleLeader = sess.Routing.IsBubbleLeader,
                        AboardBoatIndex = aboardBoat,
                        SupportKind = aboardBoat != 0 ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        X = pos.x,
                        Y = pos.y,
                        Z = pos.z,
                    });
                }

                return result;
                }
            }

            public IReadOnlyList<BubbleWorldSnapshot> GetActiveBubbles()
            {
                if (_host._shutdownSaved || _host._sessionsById.Count == 0)
                    return Array.Empty<BubbleWorldSnapshot>();
                long nowLogicMs = _host.CurrentLogicMs();
                var list = new List<BubbleWorldSnapshot>(_host.Clusterer.CurrentBubbles.Count);
                foreach (ActiveBubble b in _host.Clusterer.CurrentBubbles.Values)
                {
                    if (b == null) continue;
                    BubbleWaveState ws = null;
                    _host._bubbleWaveStateByBubbleId.TryGetValue(b.BubbleId, out ws);
                    bool hasWind = ws != null &&
                                   ws.HasWind &&
                                   ws.WindLeaderNetId == b.LeaderNetId &&
                                   (nowLogicMs - ws.LastWindLogicMs) >= 0L &&
                                   (nowLogicMs - ws.LastWindLogicMs) <= LiveWindTtlMs;
                    list.Add(new BubbleWorldSnapshot
                    {
                        BubbleId = b.BubbleId,
                        BubbleEpoch = b.BubbleEpoch,
                        LeaderNetId = b.LeaderNetId,
                        CentroidX = b.Centroid.x,
                        CentroidZ = b.Centroid.z,
                        MemberNetIds = b.MemberNetIds != null ? b.MemberNetIds.ToArray() : Array.Empty<uint>(),
                        SimulatedBoatIndices = b.SimulatedBoatIndices != null ? b.SimulatedBoatIndices.ToArray() : Array.Empty<ushort>(),
                        HasWind = hasWind,
                        WindX = hasWind ? ws.LiveWind.x : 0f,
                        WindZ = hasWind ? ws.LiveWind.z : 0f,
                    });
                }
                return list;
            }

            private static bool IsUnmutatedSyntheticStarterMarket(PortMarketRecord p)
            {
                if (p == null || p.PortId < 1 || p.PortId > 3 || p.PortRevision != 1u)
                    return false;
                if (p.Goods == null || p.Goods.Count != 3)
                    return false;
                return p.Goods[0].GoodId == 10 && Math.Abs(p.Goods[0].Supply - 40f) < 0.01f && Math.Abs(p.Goods[0].CurrentPrice - 20f) < 0.01f &&
                       p.Goods[1].GoodId == 11 && Math.Abs(p.Goods[1].Supply - 25f) < 0.01f && Math.Abs(p.Goods[1].CurrentPrice - 45f) < 0.01f &&
                       p.Goods[2].GoodId == 12 && Math.Abs(p.Goods[2].Supply - 15f) < 0.01f && Math.Abs(p.Goods[2].CurrentPrice - 80f) < 0.01f;
            }

            public EconomyWorldSnapshot GetEconomySnapshot()
            {
                lock (DataLock)
                {
                EconomySourceFlags flags = EconomySourceFlags.None;
                int fxDay = 0;
                double[] rates = Array.Empty<double>();
                double[] closes = Array.Empty<double>();
                var portMap = new Dictionary<int, PortMarketWorldSnapshot>();
                DemandEventWorldSnapshot[] demandEvents = Array.Empty<DemandEventWorldSnapshot>();
                RegionalEventWorldSnapshot[] regionalEvents = Array.Empty<RegionalEventWorldSnapshot>();

                if (_host.ModCompat != null)
                {
                    _host.ModCompat.PopulateEconomySnapshot(
                        out flags,
                        out fxDay,
                        out rates,
                        out closes,
                        out List<PortMarketWorldSnapshot> livePorts,
                        out demandEvents,
                        out regionalEvents);
                    for (int i = 0; i < livePorts.Count; i++)
                    {
                        PortMarketWorldSnapshot p = livePorts[i];
                        portMap[p.PortIndex] = p;
                    }
                }

                if (_host.Database.Markets.Count > 0)
                {
                    bool exportedAnyDbPort = false;
                    foreach (PortMarketRecord dbPort in _host.Database.Markets.Values)
                    {
                        if (dbPort == null || IsUnmutatedSyntheticStarterMarket(dbPort)) continue;
                        exportedAnyDbPort = true;
                        var goodsCopy = new MarketGoodsDto[dbPort.Goods != null ? dbPort.Goods.Count : 0];
                        for (int g = 0; g < goodsCopy.Length; g++)
                        {
                            MarketGoodsDto src = dbPort.Goods[g];
                            goodsCopy[g] = new MarketGoodsDto
                            {
                                GoodId = src.GoodId,
                                Supply = src.Supply,
                                BasePrice = src.BasePrice,
                                CurrentPrice = src.CurrentPrice,
                            };
                        }

                        if (portMap.TryGetValue(dbPort.PortId, out PortMarketWorldSnapshot existing))
                        {
                            existing.PortRevision = dbPort.PortRevision;
                            existing.DatabaseGoods = goodsCopy;
                        }
                        else
                        {
                            portMap[dbPort.PortId] = new PortMarketWorldSnapshot
                            {
                                PortIndex = dbPort.PortId,
                                Bonus = float.NaN,
                                Supply = Array.Empty<float>(),
                                PortRevision = dbPort.PortRevision,
                                DatabaseGoods = goodsCopy,
                            };
                        }
                    }
                    if (exportedAnyDbPort)
                        flags |= EconomySourceFlags.DatabaseMarkets;
                }

                if ((rates == null || rates.Length == 0) && _host.Database.CurrencyRates != null && _host.Database.CurrencyRates.Rates != null)
                {
                    rates = (double[])_host.Database.CurrencyRates.Rates.Clone();
                    if (fxDay <= 0) fxDay = _host.Database.CurrencyRates.FxDay;
                }

                var ports = new List<PortMarketWorldSnapshot>(portMap.Values);
                ports.Sort((a, b) => a.PortIndex.CompareTo(b.PortIndex));

                var contracts = new List<ContractWorldSnapshot>();
                foreach (ContractRecord c in _host.Database.Contracts.Values)
                {
                    if (c == null || c.Completed || c.Abandoned) continue;
                    contracts.Add(new ContractWorldSnapshot
                    {
                        ContractId = c.ContractId,
                        OriginPortId = c.OriginPortId,
                        DestinationPortId = c.DestinationPortId,
                        GoodPrefabIndex = c.GoodPrefabIndex,
                        GoodCount = c.GoodCount,
                        DeliveredCount = c.DeliveredCount,
                        TotalPrice = c.TotalPrice,
                        CurrencyIndex = c.CurrencyIndex,
                        DueDay = c.DueDay,
                        CrewId = c.CrewId,
                        Completed = c.Completed,
                        CargoItemIds = (c.CargoItemIds != null && c.CargoItemIds.Count > 0)
                            ? c.CargoItemIds.ToArray()
                            : Array.Empty<uint>(),
                    });
                }

                var crews = new List<CrewWorldSnapshot>(_host.Database.Crews.Count);
                foreach (CrewRecord cr in _host.Database.Crews.Values)
                {
                    if (cr == null) continue;
                    if (cr.SavedMissions != null)
                    {
                        for (int m = 0; m < cr.SavedMissions.Count; m++)
                        {
                            MissionEntry entry = cr.SavedMissions[m];
                            if (entry.GoodPrefabIndex == 0 && entry.GoodCount == 0) continue;
                            byte[] cidBytes = cr.CrewId.ToByteArray();
                            cidBytes[15] ^= (byte)(entry.MissionIndex + 17);
                            contracts.Add(new ContractWorldSnapshot
                            {
                                ContractId = new Guid(cidBytes),
                                OriginPortId = entry.OriginPort,
                                DestinationPortId = entry.DestinationPort,
                                GoodPrefabIndex = entry.GoodPrefabIndex,
                                GoodCount = entry.GoodCount,
                                DeliveredCount = entry.DeliveredGoods,
                                TotalPrice = entry.TotalPrice,
                                CurrencyIndex = 0,
                                DueDay = entry.DueDay,
                                CrewId = cr.CrewId,
                                Completed = false,
                            });
                        }
                    }
                    int[] treasury = new int[4];
                    if (cr.Treasury != null)
                        Array.Copy(cr.Treasury, treasury, Math.Min(4, cr.Treasury.Length));
                    crews.Add(new CrewWorldSnapshot
                    {
                        CrewId = cr.CrewId,
                        Name = SanitizeForLog(cr.Name),
                        UseSharedTreasury = cr.UseSharedTreasury,
                        IsGlobalSingleCrew = cr.IsGlobalSingleCrew,
                        IsExplicitTeam = cr.IsExplicitTeam,
                        Treasury = treasury,
                        MemberCount = cr.MemberPlayerIds != null ? cr.MemberPlayerIds.Count : 0,
                        OwnedVesselIds = cr.OwnedVesselIds != null ? cr.OwnedVesselIds.ToArray() : Array.Empty<Guid>(),
                    });
                }

                return new EconomyWorldSnapshot
                {
                    EconomyRevision = EconomyRevision,
                    Sources = flags,
                    FxDay = fxDay,
                    CurrencyRates = rates ?? Array.Empty<double>(),
                    CurrencyCloses = closes ?? Array.Empty<double>(),
                    Ports = ports.ToArray(),
                    DemandEvents = demandEvents ?? Array.Empty<DemandEventWorldSnapshot>(),
                    RegionalEvents = regionalEvents ?? Array.Empty<RegionalEventWorldSnapshot>(),
                    ActiveContracts = contracts.ToArray(),
                    Crews = crews.ToArray(),
                };
                }
            }

            public IReadOnlyList<ItemWorldSnapshot> GetItems(bool includeTombstones = false)
            {
                lock (DataLock)
                {
                    var result = new List<ItemWorldSnapshot>(_host.Database.Items.Count);
                    foreach (ItemRecord ir in _host.Database.Items.Values)
                    {
                        if (ir == null || ir.ItemId == 0u || _host.Database.IsItemAnchoredToStoredVessel(ir)) continue;
                        ItemWorldSnapshot snap = BuildItemSnapshot(ir, out bool effectivelyTombstoned, out _);
                        if (!includeTombstones && effectivelyTombstoned) continue;
                        result.Add(snap);
                    }
                    return result;
                }
            }

            public bool TryGetItem(uint itemId, out ItemWorldSnapshot item)
            {
                item = null;
                if (itemId == 0u) return false;
                lock (DataLock)
                {
                    if (!_host.Database.Items.TryGetValue(itemId, out ItemRecord ir) || ir == null)
                        return false;
                    item = BuildItemSnapshot(ir, out _, out _);
                    return true;
                }
            }

            public IReadOnlyList<ItemWorldSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f)
            {
                if (playerId == Guid.Empty) return Array.Empty<ItemWorldSnapshot>();
                lock (DataLock)
                {
                    if (!TryResolvePlayerPosition(playerId, out Vector3 playerPos, out Guid aboardVesselId))
                        return Array.Empty<ItemWorldSnapshot>();

                    float clampedRadius = (float.IsNaN(radiusMeters) || float.IsInfinity(radiusMeters))
                        ? 15f
                        : Math.Max(0f, Math.Min(radiusMeters, 500f));
                    double radiusSq = (double)clampedRadius * clampedRadius;

                    var result = new List<ItemWorldSnapshot>();
                    foreach (ItemRecord ir in _host.Database.Items.Values)
                    {
                        if (ir == null || ir.ItemId == 0u || ir.Placement == ItemPlacementKind.Tombstone ||
                            _host.Database.IsItemAnchoredToStoredVessel(ir)) continue;
                        ItemWorldSnapshot snap = BuildItemSnapshot(ir, out bool effectivelyTombstoned, out bool hadInvalidCoords);
                        if (effectivelyTombstoned) continue;
                        if (snap.HolderPlayerId == playerId)
                        {
                            result.Add(snap);
                            continue;
                        }
                        if (snap.HasRealPos)
                        {
                            double dx = (double)snap.RealX - playerPos.x;
                            double dy = (double)snap.RealY - playerPos.y;
                            double dz = (double)snap.RealZ - playerPos.z;
                            if (dx * dx + dy * dy + dz * dz <= radiusSq)
                                result.Add(snap);
                        }
                        else if (!hadInvalidCoords && aboardVesselId != Guid.Empty && snap.VesselId == aboardVesselId)
                        {
                            result.Add(snap);
                        }
                    }
                    return result;
                }
            }

            private bool TryResolvePlayerPosition(Guid playerId, out Vector3 realPos, out Guid aboardVesselId)
            {
                realPos = Vector3.zero;
                aboardVesselId = Guid.Empty;

                WorldClientSession sess = null;
                if (_host._onlineSessionByPlayerId.TryGetValue(playerId, out uint sid))
                    _host._sessionsById.TryGetValue(sid, out sess);

                if (sess != null && sess.Stage == PeerJoinStage.Playing)
                {
                    ushort aboardBoat = (sess.AboardBoatIndex != 0 && sess.AboardBoatIndex != ushort.MaxValue) ? sess.AboardBoatIndex : (ushort)0;
                    realPos = sess.Routing.RealPos;
                    if (aboardBoat != 0 && _host.Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord av) && av != null)
                    {
                        aboardVesselId = av.VesselId;
                        if (realPos == Vector3.zero)
                            realPos = av.RealPos;
                    }
                    return IsFiniteVector(realPos);
                }

                if (!_host.Database.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                    return false;

                if (pr.SupportKind == SupportAnchorKind.Vessel)
                {
                    VesselRecord ov = null;
                    if (pr.SupportVesselId != Guid.Empty)
                        _host.Database.Vessels.TryGetValue(pr.SupportVesselId, out ov);
                    if (ov == null && pr.SupportBoatIndex != 0 && pr.SupportBoatIndex != ushort.MaxValue)
                        _host.Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out ov);
                    if (ov != null && !ov.IsStored)
                    {
                        aboardVesselId = ov.VesselId;
                        if (!TryTransformVesselLocal(ov, pr.SupportPos, out realPos))
                            return false;
                        return true;
                    }
                }

                realPos = pr.SupportPos;
                return IsFiniteVector(realPos);
            }

            private ItemWorldSnapshot BuildItemSnapshot(ItemRecord ir, out bool effectivelyTombstoned, out bool hadInvalidCoords)
            {
                Guid effectiveVesselId = Guid.Empty;
                ushort effectiveBoatIdx = 0;
                Guid effectiveHolderId = Guid.Empty;
                bool hasRealPos = false;
                Vector3 realPos = Vector3.zero;
                effectivelyTombstoned = ir.Placement == ItemPlacementKind.Tombstone;
                hadInvalidCoords = false;

                if (!effectivelyTombstoned)
                {
                    ItemRecord cur = ir;
                    HashSet<uint> visited = null;
                    for (int depth = 0; depth < 16 && cur != null; depth++)
                    {
                        if (cur.Placement == ItemPlacementKind.Tombstone)
                        {
                            effectivelyTombstoned = true;
                            effectiveVesselId = Guid.Empty;
                            effectiveBoatIdx = 0;
                            effectiveHolderId = Guid.Empty;
                            hasRealPos = false;
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.WorldShore)
                        {
                            effectiveVesselId = Guid.Empty;
                            effectiveBoatIdx = 0;
                            effectiveHolderId = Guid.Empty;
                            if (HasNonWorldSceneMetadata(cur.SceneKey))
                                break;
                            if (IsFiniteVector(cur.LocalPos))
                            {
                                realPos = cur.LocalPos;
                                hasRealPos = true;
                            }
                            else
                            {
                                hadInvalidCoords = true;
                            }
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.VesselDeck)
                        {
                            effectiveHolderId = Guid.Empty;
                            if (cur.VesselId != Guid.Empty &&
                                _host.Database.Vessels.TryGetValue(cur.VesselId, out VesselRecord vr) && vr != null)
                            {
                                if (vr.IsStored)
                                {
                                    effectivelyTombstoned = true;
                                    break;
                                }
                                effectiveVesselId = vr.VesselId;
                                effectiveBoatIdx = vr.BoatIndex;
                                if (TryTransformVesselLocal(vr, cur.LocalPos, out Vector3 candidate))
                                {
                                    realPos = candidate;
                                    hasRealPos = true;
                                }
                                else
                                {
                                    hadInvalidCoords = true;
                                }
                            }
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt)
                        {
                            effectiveHolderId = cur.HolderPlayerId;
                            effectiveVesselId = Guid.Empty;
                            effectiveBoatIdx = 0;
                            if (cur.HolderPlayerId != Guid.Empty &&
                                TryResolvePlayerPosition(cur.HolderPlayerId, out Vector3 hPos, out Guid hVesselId))
                            {
                                realPos = hPos;
                                hasRealPos = true;
                                if (hVesselId != Guid.Empty)
                                {
                                    effectiveVesselId = hVesselId;
                                    if (_host.Database.Vessels.TryGetValue(hVesselId, out VesselRecord hvr) && hvr != null)
                                        effectiveBoatIdx = hvr.BoatIndex;
                                }
                            }
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.Container || cur.Placement == ItemPlacementKind.Fixture)
                        {
                            if (cur.ParentItemId == 0u)
                            {
                                effectiveHolderId = Guid.Empty;
                                if (cur.VesselId != Guid.Empty &&
                                    _host.Database.Vessels.TryGetValue(cur.VesselId, out VesselRecord fvr) && fvr != null)
                                {
                                    if (fvr.IsStored)
                                    {
                                        effectivelyTombstoned = true;
                                        break;
                                    }
                                    effectiveVesselId = fvr.VesselId;
                                    effectiveBoatIdx = fvr.BoatIndex;
                                    if (TryTransformVesselLocal(fvr, cur.LocalPos, out Vector3 candidate))
                                    {
                                        realPos = candidate;
                                        hasRealPos = true;
                                    }
                                    else
                                    {
                                        hadInvalidCoords = true;
                                    }
                                }
                                else if (cur.VesselId == Guid.Empty)
                                {
                                    if (HasNonWorldSceneMetadata(cur.SceneKey))
                                        break;
                                    if (IsFiniteVector(cur.LocalPos))
                                    {
                                        realPos = cur.LocalPos;
                                        hasRealPos = true;
                                    }
                                    else
                                    {
                                        hadInvalidCoords = true;
                                    }
                                }
                                break;
                            }
                            if (visited == null) visited = new HashSet<uint> { cur.ItemId };
                            if (!visited.Add(cur.ParentItemId))
                            {
                                effectivelyTombstoned = true;
                                break;
                            }
                            if (!_host.Database.Items.TryGetValue(cur.ParentItemId, out cur) || cur == null)
                            {
                                effectivelyTombstoned = true;
                                break;
                            }
                            if (depth == 15)
                            {
                                effectivelyTombstoned = true;
                                effectiveVesselId = Guid.Empty;
                                effectiveBoatIdx = 0;
                                effectiveHolderId = Guid.Empty;
                                hasRealPos = false;
                                break;
                            }
                            continue;
                        }

                        break;
                    }
                }

                if (effectiveBoatIdx == 0 && effectiveVesselId != Guid.Empty &&
                    _host.Database.Vessels.TryGetValue(effectiveVesselId, out VesselRecord resolvedVessel) && resolvedVessel != null)
                {
                    effectiveBoatIdx = resolvedVessel.BoatIndex;
                }

                return new ItemWorldSnapshot
                {
                    ItemId = ir.ItemId,
                    PrefabIndex = ir.PrefabIndex,
                    Placement = effectivelyTombstoned ? ItemPlacementKind.Tombstone : ir.Placement,
                    VesselId = effectiveVesselId,
                    BoatIndex = effectiveBoatIdx,
                    ParentItemId = ir.ParentItemId,
                    HolderPlayerId = effectiveHolderId,
                    SlotKey = ir.SlotKey,
                    Health = ir.Health,
                    Amount = ir.Amount,
                    HasRealPos = hasRealPos,
                    RealX = hasRealPos ? realPos.x : 0f,
                    RealY = hasRealPos ? realPos.y : 0f,
                    RealZ = hasRealPos ? realPos.z : 0f,
                };
            }

            private static bool TryTransformVesselLocal(VesselRecord vessel, Vector3 localPos, out Vector3 worldPos)
            {
                worldPos = Vector3.zero;
                if (vessel == null || !IsFiniteVector(vessel.RealPos) || !IsFiniteVector(localPos))
                    return false;
                Quaternion normRot = NormalizeSafe(vessel.Rot);
                Vector3 candidate = vessel.RealPos + (normRot * localPos);
                if (!IsFiniteVector(candidate))
                    return false;
                worldPos = candidate;
                return true;
            }

            private static Quaternion NormalizeSafe(Quaternion q)
            {
                if (float.IsNaN(q.x) || float.IsInfinity(q.x) ||
                    float.IsNaN(q.y) || float.IsInfinity(q.y) ||
                    float.IsNaN(q.z) || float.IsInfinity(q.z) ||
                    float.IsNaN(q.w) || float.IsInfinity(q.w))
                {
                    return Quaternion.identity;
                }
                double lenSq = (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w;
                if (lenSq <= 1e-10 || double.IsNaN(lenSq) || double.IsInfinity(lenSq))
                    return Quaternion.identity;
                float inv = (float)(1.0 / Math.Sqrt(lenSq));
                return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
            }

            private static bool IsFiniteVector(Vector3 v)
            {
                return !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
                       !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
                       !float.IsNaN(v.z) && !float.IsInfinity(v.z);
            }
        }

        private sealed class ScopedServerPluginContext : ISailwindServerContext, ISailwindServerCrewRegistrar
        {
            private readonly WorldServerHost _host;
            private readonly ISailwindServerPlugin _plugin;
            private readonly ScopedServerWorldView _world;

            public ScopedServerPluginContext(WorldServerHost host, ISailwindServerPlugin plugin)
            {
                _host = host;
                _plugin = plugin;
                string validatedGuid = plugin?.PluginGuid ?? "";
                _world = new ScopedServerWorldView(host, validatedGuid);
            }

            public long CurrentServerTick => _host.Database.ServerTick;
            public int GameDay => _host.Database.GameDay;
            public float TimeOfDay => _host.Database.TimeOfDay;
            public string WorldId => _host.Database.WorldId ?? "";
            public IServerModStateAccessor State => _host.ModApi;
            public ISailwindServerWorldView World => _world;

            public void RegisterModEndpoint(string modGuid, ushort schemaVersion, IServerModEndpoint handler)
            {
                RegisteredServerPlugin owner = _host.PluginHost.FindOwnerByPlugin(_plugin);
                _host.PluginHost.RegisterEndpoint(owner, modGuid, schemaVersion, handler);
            }

            public void RegisterCrewObserver(ISailwindServerCrewObserver observer)
            {
                RegisteredServerPlugin owner = _host.PluginHost.FindOwnerByPlugin(_plugin);
                _host.PluginHost.RegisterCrewObserver(owner, observer);
            }

            public void SendModPacketToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true)
            {
                if (targetNetId == 0u || modId == 0u) return;
                if (!_host._sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession sess) || sess.Stage != PeerJoinStage.Playing)
                    return;
                byte[] safePayload = payload ?? Array.Empty<byte>();
                if (reliable)
                {
                    if (safePayload.Length > ModPacketReliableMsg.MaxPayloadBytes) return;
                    _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ModPacketReliableMsg
                    {
                        RoutingTarget = ModRoutingTarget.ToSpecificPlayer,
                        Flags = 0,
                        ModId = modId,
                        MessageId = messageId,
                        PeerNetId = 1u,
                        Payload = safePayload,
                    });
                }
                else
                {
                    if (safePayload.Length > ModPacketUnreliableMsg.MaxPayloadBytes) return;
                    _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new ModPacketUnreliableMsg
                    {
                        RoutingTarget = ModRoutingTarget.ToSpecificPlayer,
                        Flags = 0,
                        ModId = modId,
                        MessageId = messageId,
                        PeerNetId = 1u,
                        ServerTick = unchecked((uint)_host.Database.ServerTick),
                        Payload = safePayload,
                    });
                }
            }

            public void BroadcastModPacket(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u)
            {
                if (modId == 0u) return;
                byte[] safePayload = payload ?? Array.Empty<byte>();
                if (reliable && safePayload.Length > ModPacketReliableMsg.MaxPayloadBytes) return;
                if (!reliable && safePayload.Length > ModPacketUnreliableMsg.MaxPayloadBytes) return;

                foreach (WorldClientSession sess in _host._sessionsByNetId.Values)
                {
                    if (sess.Stage != PeerJoinStage.Playing) continue;
                    if (bubbleId != 0u && sess.Routing.BubbleId != bubbleId) continue;
                    if (!HasModId(sess.ModApis, modId)) continue;

                    if (reliable)
                    {
                        _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ModPacketReliableMsg
                        {
                            RoutingTarget = bubbleId != 0u ? ModRoutingTarget.ToBubbleMembers : ModRoutingTarget.ToAllSessionPeers,
                            Flags = ModPacketReliableMsg.FlagRequireSchemaMatch,
                            ModId = modId,
                            MessageId = messageId,
                            PeerNetId = 1u,
                            Payload = safePayload,
                        });
                    }
                    else
                    {
                        _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new ModPacketUnreliableMsg
                        {
                            RoutingTarget = bubbleId != 0u ? ModRoutingTarget.ToBubbleMembers : ModRoutingTarget.ToAllSessionPeers,
                            Flags = ModPacketUnreliableMsg.FlagRequireSchemaMatch,
                            ModId = modId,
                            MessageId = messageId,
                            PeerNetId = 1u,
                            ServerTick = unchecked((uint)_host.Database.ServerTick),
                            Payload = safePayload,
                        });
                    }
                }
            }

            public IReadOnlyList<PeerSessionSnapshot> GetOnlinePeers()
            {
                var list = new List<PeerSessionSnapshot>();
                foreach (WorldClientSession s in _host._sessionsByNetId.Values)
                {
                    if (s.Stage == PeerJoinStage.Playing)
                        list.Add(_host.BuildPeerSnapshot(s));
                }
                return list;
            }

            public bool TryGetPeerByNetId(uint netId, out PeerSessionSnapshot peer)
            {
                if (_host._sessionsByNetId.TryGetValue(netId, out WorldClientSession s) && s.Stage == PeerJoinStage.Playing)
                {
                    peer = _host.BuildPeerSnapshot(s);
                    return true;
                }
                peer = null;
                return false;
            }

            public bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId)
            {
                if (_host.Database.Vessels.TryGetValue(vesselId, out VesselRecord vr))
                {
                    crewId = vr.OwnerCrewId;
                    return true;
                }
                crewId = Guid.Empty;
                return false;
            }

            public bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId)
            {
                if (!_host.Database.Vessels.TryGetValue(vesselId, out VesselRecord vr) ||
                    !_host.Database.Players.TryGetValue(playerId, out PlayerRecord pr))
                    return false;
                return vr.OwnerCrewId != Guid.Empty && vr.OwnerCrewId == pr.CrewId;
            }

            public void KickPeer(uint netId, string reason)
            {
                if (_host._sessionsByNetId.TryGetValue(netId, out WorldClientSession sess))
                {
                    string safeReason = string.IsNullOrWhiteSpace(reason) ? "Disconnected by server plugin." : SanitizeForLog(reason, 128);
                    _host._transport.DisconnectPeer(sess.SessionId, RejectReason.SessionLocked, safeReason);
                    _host.OnPeerDisconnected(sess.SessionId, "plugin-kick");
                }
            }

            public void BanPlayer(Guid playerId, string reason)
            {
                if (playerId == Guid.Empty) return;
                string safeId = playerId.ToString("N");
                _host.Identity.Ban(safeId);
                if (!IdentityStore.ContainsMatchingIdentifier(_host.Config.BlacklistIds, safeId))
                {
                    _host.Config.BlacklistIds.Add(safeId);
                    _host.SaveConfigSafe();
                }
                var toKick = new List<uint>();
                foreach (WorldClientSession sess in _host._sessionsById.Values)
                {
                    Guid effPid = sess.EffectivePlayerId;
                    if (effPid == playerId || _host.Identity.IsBanned(effPid, sess.EffectivePubKeyHex))
                        toKick.Add(sess.SessionId);
                }
                string safeReason = string.IsNullOrWhiteSpace(reason) ? "Banned by server plugin." : SanitizeForLog(reason, 128);
                for (int i = 0; i < toKick.Count; i++)
                {
                    _host._transport.DisconnectPeer(toKick[i], RejectReason.SessionLocked, safeReason);
                    _host.OnPeerDisconnected(toKick[i], "plugin-ban");
                }
            }

            public void LogInfo(string message) => _host.EmitLog("[Plugin:" + SanitizeForLog(_plugin.PluginGuid, 48) + "] " + SanitizeForLog(message, 256));
            public void LogWarning(string message) => _host.EmitLog("[Plugin:" + SanitizeForLog(_plugin.PluginGuid, 48) + "][WARN] " + SanitizeForLog(message, 256));
        }

        private void DetachTransportEvents()
        {
            if (_transport is LiteNetLibWorldTransport liteNet)
            {
                liteNet.PeerConnected -= OnPeerConnected;
                liteNet.PeerDisconnected -= OnPeerDisconnected;
                liteNet.PacketReceived -= OnPacketReceived;
                liteNet.PeerLatencyUpdated -= OnPeerLatencyUpdated;
            }
        }
    }
}
