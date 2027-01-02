using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Shared authoritative server kernel run both by Dedicated SailwindCoop.Server (.NET 10)
    /// and EmbeddedWorldServer inside the hosting game (net46). Holds 0 Unity scene/GPU dependencies.
    /// Acts as the composition root, tick loop coordinator, and lifecycle owner.
    /// </summary>
    public sealed partial class WorldServerHost : IDisposable
    {
        public const ushort BubbleRelayExcludeSenderSubType = 0x5201;

        private readonly string _worldDir;
        private readonly IWorldServerTransport _transport;
        private readonly Dictionary<uint, WorldClientSession> _sessionsById;
        private readonly Dictionary<uint, WorldClientSession> _sessionsByNetId;
        private readonly JoinAttemptLimiter _passcodeFailures = new JoinAttemptLimiter();
        private readonly JoinAttemptLimiter _adminTokenFailures = new JoinAttemptLimiter();
        private readonly Dictionary<uint, PeerEndpointInfo> _routingByNetId = new Dictionary<uint, PeerEndpointInfo>();
        private readonly Dictionary<Guid, uint> _onlineSessionByPlayerId;
        private readonly List<HardDependencyEdge> _manualHardEdges = new List<HardDependencyEdge>();
        private readonly Dictionary<uint, PeerPrewarmState> _prewarmStateByNetId = new Dictionary<uint, PeerPrewarmState>();
        private readonly Dictionary<uint, BubbleWaveState> _bubbleWaveStateByBubbleId = new Dictionary<uint, BubbleWaveState>();
        private readonly Dictionary<uint, PendingCrewInvite> _pendingCrewInvites = new Dictionary<uint, PendingCrewInvite>();
        private readonly List<RecentShopTakenEntry> _recentShopTaken = new List<RecentShopTakenEntry>();
        private readonly Dictionary<int, double> _forageRespawnHours = new Dictionary<int, double>();
        private readonly Dictionary<ushort, bool> _houseDoorStates = new Dictionary<ushort, bool>();
        private readonly HashSet<uint> _liveMissionCargoItemIds = new HashSet<uint>();
        private readonly HashSet<string> _unlockedOnsenPaths = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, AuthorizedRefitLease> _authorizedRefitLeases = new Dictionary<ulong, AuthorizedRefitLease>();
        private readonly List<ScheduledPeerDisconnect> _scheduledDisconnects;
        private readonly Dictionary<uint, double[]> _pendingJoinWakeElapsedByNetId = new Dictionary<uint, double[]>();
        private readonly HashSet<uint> _warpTavernMorningReachedPeers = new HashSet<uint>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private const string OnsenSidecarKey = "world_onsen";
        private const float StarterHarbourRadiusMeters = 250f;
        private const float ClaimStarterPortRadiusMeters = 450f;
        private const long IdleStarterSweepIntervalMs = 60000L;

        private uint _nextSubscriptionId = 1;
        private uint _nextInviteId = 1;
        private long _logicOffsetMs;
        private long _lastPluginTickMs;
        private long _lastClusterTickMs = -1000;
        private long _lastIdleStarterSweepMs;
        private long _lastCheckpointMs;
        private long _nextDiceEscrowRetryMs;
        private long _lastClockBroadcastMs = -2000L;
        private long _sleepWarpCooldownUntilLogicMs;

        private bool _serverSleepWarpActive;
        private SleepWarpMode _clockWarpMode = SleepWarpMode.None;
        private readonly SleepClockPacer _sleepClockPacer = new SleepClockPacer();
        private long _sleepWarpStartedMs;
        private float _sleepWarpLastLoggedRate = 1f;
        private bool _warpAllTimeskip;
        private bool _warpTavern;
        private double _warpTavernStartGameHours = -1.0;
        private double _warpSleptGameHours;
        // Keep fractional tick precision between float wire/save projections. A change
        // by admin commands, import or a sleep override starts a new accumulation.
        private double _clockRemainder;
        private float _clockProjection;
        private int _clockProjectionDay;
        private float _clockWarpMultiplier = 1f;
        private byte _clockSleepingCount;
        private byte _clockEligibleCount;
        private byte _clockAfkCount;
        private bool _draining;
        private enum FinalDrainPhase { NotStarted, Cleaning, CleanupFailed, NeedsCheckpoint, Writing, Saved }
        private FinalDrainPhase _finalDrainPhase;
        private Exception _finalDrainCleanupError;
        private bool _shutdownResultHandled;
        private bool _skipShutdownCheckpoint;
        private bool _pluginsStopped;
        private bool _modSharingStopped;
        private bool _paused;
        private uint _pauseRevision;
        private bool _disposed;

        public long ClockMs => _clock.ElapsedMilliseconds;
        private long CurrentLogicMs() => Math.Max(1L, ClockMs + _logicOffsetMs);
        public long TemplateChunksSentCount { get; private set; }
        public long RejectedByDirectionGateCount { get; private set; }

        public ServiceContainer Services { get; private set; }
        public ServerEventBus Events { get; private set; }
        public ServerScheduler Scheduler { get; private set; }
        public PacketDispatcher Dispatcher { get; private set; }
        public SessionRegistry Sessions { get; private set; }
        public WorldStorageService Storage { get; private set; }
        public PortCatalogService Ports { get; private set; }
        public VesselCatalogService VesselCatalog { get; private set; }
        public ItemCatalogService ItemCatalog { get; private set; }
        public SailCatalogService SailCatalog { get; private set; }
        public CatalogOverrideSummary CatalogOverrides { get; private set; }
        public WalTransactionService WalTx { get; private set; }
        public ScopedReplicationService Replication { get; private set; }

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
        internal ServerModSharing ModSharing { get; private set; }

        public int ConnectedPeerCount => Sessions.ConnectedCount;
        public int PlayingCount => Sessions.PlayingCount;
        public int ActiveBubbleCount => Clusterer.CurrentBubbles.Count;
        public bool IsPaused => _paused;
        internal bool RequiresStorageRecovery => Wal != null && Wal.RecoveryFailure != WalRecoveryFailure.None;
        public bool IsDraining => _draining || RequiresStorageRecovery;
        internal bool HasTerminalDrainFailure => RequiresStorageRecovery || _finalDrainPhase == FinalDrainPhase.CleanupFailed;
        // Keep the writer and existing links live for the final owner samples.
        // IsDraining would close them too early. Never change the operator's lock.
        internal bool PreparingStop { get; private set; }

        internal bool TryPrepareMenuStop()
        {
            if (PreparingStop || _disposed || IsDraining || _finalDrainPhase != FinalDrainPhase.NotStarted)
                return false;
            PreparingStop = true;
            return true;
        }

        internal void CancelMenuStop()
        {
            if (!_disposed && !IsDraining && _finalDrainPhase == FinalDrainPhase.NotStarted)
                PreparingStop = false;
        }
        public bool IsSessionLocked { get; private set; }
        public void SetSessionLocked(bool locked)
        {
            if (IsSessionLocked == locked) return;
            IsSessionLocked = locked;
            EmitLog(locked ? "Session locked: new remote peers will be rejected." : "Session opened: accepting new peers.");
            if (locked && !_disposed && _embeddedGuestAdmission != null)
                RetirePreviousEmbeddedGuestJoins(_embeddedGuestAdmission);
        }
        public long ReplayedWalRecords { get; private set; }
        private readonly bool _offlineMaintenanceMode;
        public string WorldBootstrapOrigin { get; private set; } = "loaded";
        /// <summary>Optional sink invoked for live player/admin activity messages.</summary>
        public Action<string> LogSink;

        private const string StagedPaidVesselLayoutRefusal =
            "This world requires staged paid vessel service support with no qualified live client. Use offline inspection.";

        public WorldServerHost(string worldDir, IWorldServerTransport transport, ServerConfig overrideConfig = null)
            : this(worldDir, transport, overrideConfig, prelockedCheckpoints: null, offlineMaintenanceMode: false)
        {
        }

        internal WorldServerHost(string worldDir, IWorldServerTransport transport, ServerConfig overrideConfig,
            CheckpointWriter prelockedCheckpoints, bool offlineMaintenanceMode = false, bool deferModSharingScan = false,
            IVerifiedSteamAccountResolver steamResolver = null, bool qualifyStagedRescueLayoutForTests = false,
            bool qualifyNativeLampLayoutForTests = false, bool standardStandaloneWorlds = false,
            Action<string> publishStartupConfig = null, bool qualifyStagedPaidVesselLayoutForTests = false,
            bool qualifyAtomicBoundMissionForTests = false, int atomicBoundMissionClaimLimitForTests = MaximumAtomicMissionClaims,
            bool qualifyPaidVesselWireForTests = false, PlayableWorldSelection selection = null, RawSaveWorldImport saveImport = null
#if HEADLESS_SERVER
            , AdminLabProvision adminLab = null
#endif
#if EMBEDDED_OWNER_UNITY_QA
            , SailwindCoop.Runtime.EmbeddedUnityQaOwnerPin privateOwner = null
#endif
            )
        {
            bool productionWorld = standardStandaloneWorlds && !offlineMaintenanceMode;
            EmbeddedOwnedWorld ownedWorld = selection?.OwnedWorld;
            bool ownedContinue = ownedWorld?.IsNew == false;
            _qualifiedAtomicBoundMissionStage = qualifyAtomicBoundMissionForTests && !standardStandaloneWorlds && !offlineMaintenanceMode;
            _atomicMissionClaimLimit = _qualifiedAtomicBoundMissionStage
                ? Math.Max(0, Math.Min(MaximumAtomicMissionClaims, atomicBoundMissionClaimLimitForTests)) : MaximumAtomicMissionClaims;
            bool allowRescueLayout = offlineMaintenanceMode || qualifyStagedRescueLayoutForTests;
            bool allowPaidVesselLayout = offlineMaintenanceMode || qualifyStagedPaidVesselLayoutForTests;
            _qualifiedPaidVesselWire = qualifyPaidVesselWireForTests && qualifyStagedPaidVesselLayoutForTests &&
                !standardStandaloneWorlds && !offlineMaintenanceMode;
            _qualifiedNativeLampRuntime = qualifyNativeLampLayoutForTests && !offlineMaintenanceMode;
            Checkpoints = prelockedCheckpoints;
            _offlineMaintenanceMode = offlineMaintenanceMode;
            _qualifyNativeRescueForTests = qualifyStagedRescueLayoutForTests && !offlineMaintenanceMode;
            try
            {
                if (qualifyPaidVesselWireForTests && qualifyAtomicBoundMissionForTests)
                    throw new InvalidDataException("Staged freight and paid vessel wire fixtures must select separate worlds.");
                _worldDir = worldDir ?? throw new ArgumentException("World directory must not be empty.", nameof(worldDir));
                if (ownedWorld != null && (!productionWorld || prelockedCheckpoints != null || overrideConfig == null ||
                    publishStartupConfig == null))
                    throw new InvalidOperationException("The selected Embedded world requires the common playable-world factory.");
                _transport = transport ?? throw new ArgumentNullException(nameof(transport));
#if HEADLESS_SERVER
                if (adminLab != null)
                {
                    if (selection != null || saveImport != null || prelockedCheckpoints != null)
                        throw new InvalidDataException("LAB cannot reuse an imported or prepared world.");
                    SetFreshAdminLabProof(adminLab, _worldDir, overrideConfig, productionWorld);
                }
                else
#endif
                    AdminLabFence.RequireOrdinary(_worldDir);
                if (qualifyPaidVesselWireForTests && (!_qualifiedPaidVesselWire || !IsPrivatePaidVesselTransport(_transport) ||
                    !string.Equals(overrideConfig?.BindAddress, "127.0.0.1", StringComparison.Ordinal) || overrideConfig.MaxClients != 2))
                    throw new InvalidDataException("Staged paid vessel evidence requires its own bound loopback test transport.");
                Sessions = new SessionRegistry(_transport);
                _sessionsById = Sessions.ById;
                _sessionsByNetId = Sessions.ByNetId;
                _onlineSessionByPlayerId = Sessions.OnlineByPlayerId;
                _scheduledDisconnects = Sessions.ScheduledDisconnects;

                if (ownedWorld != null) ownedWorld.RequireHostingFence(_worldDir);
                else CheckpointWriter.RequireUnstagedForHosting(_worldDir);
                if (prelockedCheckpoints == null)
                    CheckpointWriter.RequireNoPendingReplacement(_worldDir);
                // Reject a staged world for every live host, even if a caller
                // supplied a checkpoint lock or deferred config publication.
                // This first check runs before any default config is written.
                if (!allowPaidVesselLayout && CheckpointWriter.HasDurableCommandLayoutIn(_worldDir) &&
                    (DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(_worldDir)) &
                        DurableWorldFeatures.PaidVesselServiceV1) != 0)
                    throw new InvalidDataException(StagedPaidVesselLayoutRefusal);

                void ValidateStartupConfig(ServerConfig candidate)
                {
                    // Reject conflicting ownership modes before letting a provider persist a pin.
                    if (productionWorld)
                    {
                        DedicatedWorldProfile.Preflight(_worldDir, candidate);
                        PlayableWorldStartup.ValidateRules(_worldDir, candidate);
                        return;
                    }
                    candidate.ValidateCargoTradeModes();
                    candidate.ValidateDurableCommandSource(_worldDir, standardStandaloneWorlds: standardStandaloneWorlds);
                    if (!allowRescueLayout) RequireUnstagedRecoveryLayout(_worldDir, candidate);
                }

                string defaultConfigPath = Path.Combine(_worldDir, "server.config.json");
                if (overrideConfig != null)
                {
                    Config = overrideConfig;
                    // A publication callback cannot substitute for validating gameplay rules.
                    // For a prepared launch, the locked selection below repeats the disk checks.
                    if (productionWorld && publishStartupConfig != null)
                    {
                        DedicatedWorldProfile.RejectRawImport(Config);
                        PlayableWorldStartup.ValidateRules(_worldDir, Config);
                    }
                    else ValidateStartupConfig(Config);
                }
                else if (productionWorld)
                    Config = ServerConfig.PrepareLoadOrCreate(defaultConfigPath, out _, ".", ValidateStartupConfig,
                        out publishStartupConfig, canonicalDedicated: true);
                else
                    Config = ServerConfig.LoadOrCreateGuarded(defaultConfigPath, out _, ".", ValidateStartupConfig);
                _requireScopedAuthorityV1 = Config.RequireScopedAuthorityV1;
                string accessPath = Config.ResolveSavePath(_worldDir);
                _hasAccessConfig = !string.IsNullOrWhiteSpace(Config.ConfigFilePath)
                    || File.Exists(accessPath) || File.Exists(accessPath + ".bak");
                if (!offlineMaintenanceMode && Config.AuthoritativeCargoCarrierFees)
                    _carrierFeeCatalog = CargoCarrierFeeCatalog.Read(Path.Combine(_worldDir, CargoCarrierFeeCatalog.FileName));
                if (!offlineMaintenanceMode && Config.RequireVerifiedSteamIdentity && steamResolver == null)
                    throw new InvalidOperationException("Verified Steam identity is required but no trusted verification provider is configured.");
                string originalConfigWorldId = Config.WorldId;
                if (ServerConfig.IsPlaceholderOrEmptyWorldId(Config.WorldId))
                    Config.WorldId = Guid.NewGuid().ToString("N");

                WorldDatabase loadedDb = null;
                List<OperationReceiptRecord> checkpointReceipts = null;
                GenerationManifest loadedManifest = null;
                bool haveCheckpoint = false;
                if (productionWorld)
                {
                    // The early check protects configuration recovery. Re-select the state under
                    // the world lock before scanning the WAL. Opening it for
                    // writes remains a separate step after config publication.
                    if (ownedContinue)
                    {
                        Checkpoints = CheckpointWriter.OpenForOwnedEmbeddedContinue(_worldDir, ownedWorld);
                        Checkpoints.LoadOwnedEmbeddedCurrent(out loadedDb, out checkpointReceipts, out loadedManifest);
                        haveCheckpoint = true;
                    }
                    else
                    {
                        using (ownedWorld?.PublishNewDirectory())
                        {
                            Checkpoints = prelockedCheckpoints ?? new CheckpointWriter(_worldDir);
                            Checkpoints.AcquireWorldLock();
                        }
                        haveCheckpoint = Checkpoints.TryLoadLatestValid(out loadedDb, out checkpointReceipts, out loadedManifest);
                    }
                    if (haveCheckpoint)
                    {
                        if (saveImport != null) throw DedicatedWorldProfile.ImportOverExistingWorld();
                        Checkpoints.VerifyCommandLayoutOnOpen(loadedDb, loadedManifest);
                        DedicatedWorldProfile.RequirePlayableCheckpoint(loadedDb, loadedManifest);
                    }
                    else
                    {
                        if (DedicatedWorldProfile.IsInitializedOrIncomplete(_worldDir))
                            throw new InvalidDataException("A verified current Dedicated checkpoint is required; incomplete world data was left in place.");
                        if (saveImport == null) DedicatedWorldProfile.RejectDroppedSave(_worldDir, Config);
                    }
                    ownedWorld?.VerifyLocation(_worldDir);
                    ownedWorld?.RequireMatchingConfig(Config);
                    selection?.Verify(loadedDb, loadedManifest);
#if EMBEDDED_OWNER_UNITY_QA
                    if (privateOwner != null && haveCheckpoint)
                        EmbeddedWorldOrigin.RequireExisting(loadedDb, privateOwner.PlayerId, privateOwner.PublicKey);
#endif
                    Config.RevalidateStartupConfig?.Invoke();
#if HEADLESS_SERVER
                    if (adminLab != null && (haveCheckpoint || !adminLab.Matches(_worldDir, Config.WorldId, adminLab.Owner) ||
                        !adminLab.MatchesConfig(Config) || CheckpointWriter.HasDurableCommandLayoutIn(_worldDir)))
                        throw new InvalidDataException("LAB proof or fresh destination changed under the world lock.");
#endif
                    if (!haveCheckpoint)
                    {
                        // If a fresh config is unwritable, do not leave a
                        // marker-only world that would be refused on retry.
                        publishStartupConfig?.Invoke(Config.WorldId);
                        publishStartupConfig = null;
                    }
                }
                Storage = new WorldStorageService(_worldDir, Config, Checkpoints, EmitLog);
                Checkpoints = Storage.Checkpoints;
                Receipts = Storage.Receipts;
                Wal = Storage.Wal;
                bool DurableLayoutOpen() => Database?.IsDurableCommandWorld == true &&
                    Checkpoints.CurrentGeneration > 0 && Checkpoints.HasDurableCommandLayout && !_offlineMaintenanceMode;
                Wal.BindDurableCommandGate(() => DurableLayoutOpen() && !_disposed && !IsDraining,
                    () => Database.RequiredDurableFeatures, DurableLayoutOpen);

                Identity = new IdentityStore(Config, steamResolver
#if HEADLESS_SERVER
                    , adminLab?.AllowedPlayers
#endif
                    );
                Clusterer = new BubbleClusterer();
                Handovers = new HandoverCoordinator();
                Router = new RelayRouter(_transport);

                ulong checkpointOpId = 0UL;
                bool needsCheckpointUpgrade = false;
                GenerationManifest profileBaseline = null;
                HostedGuestCarryoverReport carried = null;
                if (productionWorld ? haveCheckpoint : Checkpoints.TryLoadLatestValid(out loadedDb, out checkpointReceipts, out loadedManifest))
                {
                    if (!productionWorld) Checkpoints.VerifyCommandLayoutOnOpen(loadedDb, loadedManifest);
                    // Recheck the actually selected checkpoint under the world lock,
                    // before initializing a replay or opening WAL for repair.
                    if (loadedDb.RequiresPaidVesselService && !offlineMaintenanceMode)
                    {
                        if (!allowPaidVesselLayout) throw new InvalidDataException(StagedPaidVesselLayoutRefusal);
                        if (Config.AtomicNativeShipyard)
                            throw new InvalidDataException("The staged paid vessel service layout cannot use the legacy shipyard pilot.");
                    }
                    if (_qualifiedPaidVesselWire && loadedDb.RequiredDurableFeatures !=
                        (DedicatedWorldProfile.RequiredFeatures | DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.PaidVesselServiceV1))
                        throw new InvalidDataException("The private paid vessel proof fixture requires the exact Dedicated staging layout.");
                    if (!standardStandaloneWorlds && !offlineMaintenanceMode && !_qualifiedPaidVesselWire &&
                        (loadedDb.RequiredDurableFeatures & DurableWorldFeatures.DeckCharts) != 0)
                        throw new InvalidDataException("A public deck chart world requires the standalone Dedicated Server.");
                    bool scopedLayout = (loadedDb.RequiredDurableFeatures & DurableWorldFeatures.ScopedAuthorityV1) != 0;
                    _requireScopedAuthorityV1 |= scopedLayout;
                    _requireAtomicNativeWater = scopedLayout ? loadedDb.RequiresNativeWater : Config.AtomicNativeWater;
                    if (_requireAtomicNativeWater && !_requireScopedAuthorityV1)
                        throw new InvalidDataException("AtomicNativeWater requires scoped authority.");
                    if (loadedDb.RequiresNativeLampSockets && !offlineMaintenanceMode &&
                        (!_qualifiedNativeLampRuntime || !RequiresScopedAuthorityV1))
                        throw new InvalidDataException("This server can inspect native lamp socket worlds, but cannot host them yet.");
                    if (!allowRescueLayout && (loadedDb.RequiredDurableFeatures & DurableWorldFeatures.RescueV1) != 0)
                        throw new InvalidDataException(StagedRescueLayoutRefusal);
                    // Standalone startup follows the verified checkpoint and marker. Old
                    // experimental config keys cannot switch an already-created world.
                    if (!standardStandaloneWorlds && Config.DurableNativeConsumptionV1.HasValue &&
                        Config.DurableNativeConsumptionV1.Value != loadedDb.RequiresNativeConsumption)
                        throw new InvalidDataException("DurableNativeConsumptionV1 cannot be changed after world creation.");
                    if (!scopedLayout && Config.DurableHandTransfersV1.HasValue && Config.DurableHandTransfersV1.Value != loadedDb.RequiresHandTransfers)
                        throw new InvalidDataException("DurableHandTransfersV1 cannot be changed after world creation.");
                    if (Config.DurableRescueV1.HasValue &&
                        Config.DurableRescueV1.Value != ((loadedDb.RequiredDurableFeatures & DurableWorldFeatures.RescueV1) != 0))
                        throw new InvalidDataException("DurableRescueV1 cannot be changed after world creation.");
                    if (!standardStandaloneWorlds && Config.DurableCommandWorld.HasValue &&
                        Config.DurableCommandWorld.Value != loadedDb.IsDurableCommandWorld)
                        throw new InvalidDataException(loadedDb.IsDurableCommandWorld
                            ? "Durable command mode cannot be disabled on this WST8 world."
                            : "Durable command mode requires a new, isolated WST8 world directory. Existing worlds are not migrated in place.");
                    needsCheckpointUpgrade = loadedManifest.VerifiedWorldStateVersion < WorldDatabase.CurrentSchemaVersion;
                    if (needsCheckpointUpgrade)
                        WorldStorageService.BackupBeforeUpgrade(_worldDir, loadedManifest);
                    if (!ownedContinue) Checkpoints.LoadCheckpointTemplate(loadedManifest);
                    profileBaseline = loadedManifest;
                    // Before anything uses the world, so every service sees the guests as if they came from disk.
                    if (ownedContinue && !offlineMaintenanceMode)
                    {
                        if (Config.EmbeddedPrefabs != null)
                            loadedDb.PrefabAuthority = new WorldPrefabAuthority(loadedDb, Config, null, null, null, null);
                        carried = CarryGuests(selection.Carryover, loadedDb);
                    }
                    Database = loadedDb;
                    Database.RestoreSpawnSidecar();
                    Database.RestoreHousesSidecar();
                    if (Database.HousesSidecarProblem.Length > 0)
                        EmitLog("[Houses] The saved house ownership list is damaged (" + Database.HousesSidecarProblem + "). Kept " + Database.OwnedHouses.Count + " readable house(s).");
                    WorldBootstrapOrigin = "checkpoint-gen-" + loadedManifest.Generation;
                    foreach (var vessel in Database.Vessels.Values)
                    {
                        vessel.LastCheckpointTick = 0L;
                        vessel.AssignedBubbleId = 0u;
                        vessel.SimState = VesselSimState.Parked;
                        vessel.AnchorHeld = false;
                    }
                    checkpointOpId = loadedManifest.LastOperationId;
                    if (Database.LastOperationId != checkpointOpId)
                        throw new InvalidDataException("Checkpoint operation watermark does not match world state.");
                    for (int i = 0; i < checkpointReceipts.Count; i++)
                        Receipts.Add(checkpointReceipts[i]);
                    if (!string.IsNullOrEmpty(Database.WorldId) && Database.WorldId != Config.WorldId)
                        Config.WorldId = Database.WorldId;
                }
                else
                {
                    if (HasExistingCheckpointArtifacts(_worldDir))
                    {
                        throw new InvalidDataException("Existing world checkpoints in '" + _worldDir + "' are corrupted or unreadable; refusing to overwrite with a blank world.");
                    }

                    string droppedSave = null;
                    string explicitSave = !string.IsNullOrWhiteSpace(Config.ImportSavePath) ? Config.ImportSavePath : Config.ImportSave;
                    if (!productionWorld && !string.IsNullOrWhiteSpace(explicitSave))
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
                    else if (!productionWorld)
                    {
                        droppedSave = VanillaSaveImporter.FindDroppedSaveFile(_worldDir, null, Config.SecondarySaveSearchDir);
                    }
                    if (droppedSave != null)
                    {
                        // Never publish raw NRBF as a guest bootstrap template. A playable
                        // import goes through RawSaveWorldImport on an explicit request.
                        throw new InvalidDataException(
                            "Raw vanilla save import is disabled for new worlds. Use Sailwind's F8 > Settings > Export World Pack on a trusted local copy, then use a new world directory. The source save was not modified.");
                    }
                    else
                    {
                        // This is reached only for a new world, after existing checkpoint
                        // artifacts and raw imports have been ruled out. Create the required
                        // marker before the template, checkpoint or any gameplay WAL exists.
                        bool durable = productionWorld || Config.DurableCommandWorld == true;
                        _requireScopedAuthorityV1 |= productionWorld;
                        _requireAtomicNativeWater = productionWorld || Config.AtomicNativeWater;
                        if (_requireAtomicNativeWater && !_requireScopedAuthorityV1)
                            throw new InvalidDataException("AtomicNativeWater requires scoped authority.");
                        DurableWorldFeatures required;
                        if (productionWorld)
                        {
                            DedicatedWorldProfile.RequireWorldId(Config.WorldId);
                            required = DedicatedWorldProfile.RequiredFeatures;
#if HEADLESS_SERVER
                            if (adminLab != null) required |= DurableWorldFeatures.AdminLabV1;
#endif
                        }
                        else
                        {
                            // Offline/isolated fixture formats never select the profile of a live standalone world.
                            required = Config.DurableRescueV1 == true ? DurableWorldFeatures.RescueV1 : DurableWorldFeatures.None;
                            if (Config.DurableNativeConsumptionV1 == true) required |= DurableWorldFeatures.NativeConsumptionV1;
                            if (Config.DurableHandTransfersV1 == true) required |= DurableWorldFeatures.HandTransfersV1;
                            if (durable && _requireAtomicNativeWater) required |= DurableWorldFeatures.NativeWaterV1;
                        }
                        if (durable)
                        {
                            if (offlineMaintenanceMode)
                                throw new InvalidDataException("Offline maintenance cannot initialize a durable command world.");
                            Checkpoints.CreateFreshDurableCommandLayout(required);
                        }
                        Checkpoints.EnsureTemplate();
                        Database = saveImport != null ? saveImport.CreateWorld(Config.WorldId)
                            : Config.UseRealStarterWorld
                            ? WorldDatabase.CreateStarterWorld(Config.WorldId, Config.StartRegion)
                            : WorldDatabase.CreateDefault(Config.WorldId);
                        if (saveImport?.FleetWarning != null) EmitLog("[SaveImport] " + saveImport.FleetWarning);
                        if (durable && saveImport == null)
                            Database.InitializeDurableCommandWorld(required);
#if EMBEDDED_OWNER_UNITY_QA
                        if (privateOwner != null && ReferenceEquals(selection, PlayableWorldSelection.New))
                            EmbeddedWorldOrigin.RecordNew(Database, privateOwner.PlayerId, privateOwner.PublicKey);
#endif
                        WorldBootstrapOrigin = "new-world";
                    }
                    if (Config.WorldId != Database.WorldId)
                        Config.WorldId = Database.WorldId;
                }

                ShipyardRigGeneration.Bind(Database, Checkpoints.TemplateBytes);
                DeckChartsEnabled = (Database.RequiredDurableFeatures & DurableWorldFeatures.DeckCharts)!=0;
                Economy = new EconomyEngine(Database, Wal, Receipts, Config.IsSingleCrewMode)
                {
                    OwnershipPolicy = Config.ItemOwnershipPolicy,
                    NativeSocketEndpointInFlight = BlocksPendingNativeLampEndpoint,
                    NativeSocketVesselInFlight = BlocksPendingNativeLampVessel,
                };
                AdminQuarantineVault.Validate(Database);
                Economy.ValidateDiceStorage(); // A newer WAL record must not hide missing checkpoint history.
                Dice = new ServerDiceEngine(Economy, deferRollAdvance: true);
                PluginHost = new ServerPluginHost(EmitLog);
                Economy.PluginHooks = PluginHost;
                ModApi = new ModStateStore(Database, Economy, Wal, Receipts, Config, PluginHost, EmitLog);
                ModApi.ServerPluginDeltaEmitted += BroadcastServerPluginDelta;
                ModApi.ScopeAuthority = ModAuthorityFor;
                ModApi.FenceVittlesItems = Checkpoints.FenceOptionalFeature;
                Economy.FenceModOperations = Checkpoints.FenceModWorldOperations;
                Economy.FenceRadKnifeWood = db => Checkpoints.FenceOptionalFeature(db, RadKnifeWoodCut.Features);
                Economy.FencePlayerHomeDeeds = db => Checkpoints.FenceOptionalFeature(db, PlayerHomeDeeds.Features);
                Economy.FenceDiceMatches = Checkpoints.FenceDiceMatches;
                Economy.FenceBulkCargoCredit = db => Checkpoints.FenceOptionalFeature(db, DurableWorldFeatures.CargoBatchCreditV1);
                Economy.FenceAdminWallet = db => Checkpoints.FenceOptionalFeature(db, DurableWorldFeatures.AdminWalletV1);
                Economy.DiceLog = EmitLog;
                ModRouter = new ModApiRouter(_transport, PluginHost)
                {
                    WorldOperationRequest = HandleModWorldOperation,
                    SealCrateRequest = HandleSealCrate,
                    ConsumableRequest = HandleConsumableRequest,
                    SwapLureRequest = HandleSwapLurePacket,
                    VirtualCrewRequest = HandleVirtualCrew,
                    MirrorRequest = HandleMirrorPacket,
                    IsWorldContentMod = modId => _worldContent != null && _worldContent.Mods.ContainsKey(modId),
                    WorldContentRequest = HandleWorldContentRequest,
                };
                foreach (VesselRecord kv in Database.Vessels.Values)
                {
                    if (kv != null && kv.ParkedAtUtcMs > 0L && !ModApi.HasParkedVessel(kv.VesselId))
                        kv.ParkedAtUtcMs = 0L;
                }

                Storage.BindLoadedState(Database, WorldBootstrapOrigin, 0L);
                InitializeCoreServices();

                // Apply the validated WAL to memory with the writer gate closed.
                // This covers every genesis of private profile state, without
                // guessing from record kinds (or staging for unrelated records).
                var walStartup = Wal.ScanForStartup(checkpointOpId, requireRegularPaths: ownedContinue,
                    requireSingleLinkHandle: ownedWorld?.IsSoloActivation == true);
                if (carried != null && walStartup.Replay.Count > 0)
                    throw new InvalidDataException("The new hosted world has operations from an earlier start, so guests cannot be added.");
                if (Receipts.Count == 0)
                    WalTx.RestoreCoveredLegacyReceipts(walStartup.AllRecords, checkpointOpId);
                ReplayedWalRecords = WalTx.ReplayAll(walStartup.Replay);
                if (ReplayedWalRecords != walStartup.Replay.Count || Database.LastOperationId != Wal.LastOperationId)
                    throw new InvalidDataException("Operation replay did not reach the expected checkpoint watermark.");
                AdminQuarantineVault.Validate(Database);
                Economy.ValidateDiceStorage();
                // A missing config may lose its publish race even after the
                // locked recheck. Do not repair WAL or create rollback/fence
                // artifacts until that non-overwriting publication succeeds.
                if (ownedContinue) Config.RevalidateStartupConfig?.Invoke();
                publishStartupConfig?.Invoke(Database.WorldId);
                if (ownedContinue) Checkpoints.VerifySoloWriterProofForStartup(Database);
                // After the replay, because the WAL can hold a clone that no checkpoint has yet.
                // The files on disk are still unchanged here.
                if (profileBaseline != null && !needsCheckpointUpgrade && !offlineMaintenanceMode && LegacyCloneSlots.CanMove(Database))
                    WorldStorageService.BackupBeforeUpgrade(_worldDir, profileBaseline, "clone-slots");
                bool fence = profileBaseline != null && (profileBaseline.VerifiedPro6 ||
                    System.Linq.Enumerable.Any(Database.Players.Values, p => p.HasPrivateMissionState));
                // Offline apply/reset use the same path. Preserve the unchanged
                // on-disk input, including a torn tail, before opening it for repair.
                using (var backup = profileBaseline == null ? null : Checkpoints.PreparePrivateProfileBackup(profileBaseline,
                    Database.WorldEpoch, accessPath, requiresExact: fence))
                    Checkpoints.PublishPrivateProfileBackup(backup, Wal.LastOperationId, fence);
                if (ownedContinue) Checkpoints.VerifySoloWriterProofForStartup(Database);
                Wal.OpenAfterStartupScan(walStartup);
                if (ownedContinue) Checkpoints.MarkVerifiedEmbeddedWriter(Database);
                if (fence) Checkpoints.FencePrivateProfileCheckpoint();
                // Legacy identity writes retain their previous recovery order.
                if (publishStartupConfig == null && !offlineMaintenanceMode && _hasAccessConfig && Config.WorldId != originalConfigWorldId)
                    SaveConfigSafe();
                Storage.BindLoadedState(Database, WorldBootstrapOrigin, ReplayedWalRecords);

                foreach (var item in Database.Items.Values)
                    if (item.MissionIndex >= 0) _liveMissionCargoItemIds.Add(item.ItemId);
                LoadUnlockedOnsenSidecar();
                // Keep the seed marker and migrated server timers in the same checkpoint,
                // before accepting gameplay, rather than extending a legacy timer every restart.
                bool forageMigrated = LoadEphemeralWorldSidecar() && !offlineMaintenanceMode;
                if (!offlineMaintenanceMode)
                {
                    // A hot backup or crash may contain hands from the previous process.
                    // Replay first; only now are all previous holders known to be offline.
                    int releasedHands = Database.ReleaseAllOfflineHands();
                    if (releasedHands > 0)
                        EmitLog("Released " + releasedHands + " offline hand item(s) during recovery.");
                    ValidateCargoCarrierFees();
                    PrepareCargoTradeCatalog();
                    PrepareCargoCarrierFees();
                    Economy.RecoverDiceEscrows(refundOpen: true, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }
                if (needsCheckpointUpgrade || forageMigrated)
                {
                    var upgraded = WriteAndPruneCheckpoint(adminBaseline: true);
                    if (forageMigrated && upgraded == null)
                        throw new IOException("Could not save migrated world forage cooldowns.");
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
                    {
                        var seed = WriteAndPruneCheckpoint();
                        // A newly created world now has its first complete baseline and has not accepted clients.
                        if (seed != null)
                        {
                            using var backup = Checkpoints.PreparePrivateProfileBackup(seed, Database.WorldEpoch, accessPath, requiresExact: false);
                            Checkpoints.PublishPrivateProfileBackup(backup, Wal.LastOperationId, requiresExact: false);
                        }
                    }
                }

                ModCompat = new ServerModCompatCoordinator(Database, Config, paintingClockSeconds: null, modApiLock: WalTx.SyncRoot)
                {
                    OptionalRouteLog = EmitLog,
                    HasModWorldRecipe = Economy.HasModWorldRecipe,
                    MatchesStateSchema = ModApi.MatchesSchema,
                    CargoPriceGridActive = _cargoTradeCatalog?.PriceGrid != null,
                    CargoCreditActive = _cargoTradeCatalog?.Credit != null,
                    PairedMarketJournal = offlineMaintenanceMode ? null : new PairedMarketWal(WalTx),
                    SharedCatalogRequires = SharedCatalogRequires,
                    IsWorldHost = id => id != Guid.Empty && id == EmbeddedOwnerPlayerId,
                };
                ModApi.MatchesActiveSchema = ModCompat.MatchesActiveSchema;
                if (Economy.ReplayedEntityPrunes.Count > 0)
                {
                    for (int i = 0; i < Economy.ReplayedEntityPrunes.Count; i++)
                    {
                        var prune = Economy.ReplayedEntityPrunes[i];
                        int vesselCount = Math.Max(prune.BoatIndices?.Count ?? 0, prune.VesselIds?.Count ?? 0);
                        if (vesselCount > 0)
                        {
                            for (int vi = 0; vi < vesselCount; vi++)
                            {
                                ushort boatIdx = prune.BoatIndices != null && vi < prune.BoatIndices.Count ? prune.BoatIndices[vi] : (ushort)0;
                                Guid vesselId = prune.VesselIds != null && vi < prune.VesselIds.Count ? prune.VesselIds[vi] : Guid.Empty;
                                ModCompat.PruneDeletedEntities(
                                    boatIdx,
                                    vi == 0 ? prune.ItemIds : null,
                                    vesselId,
                                    vi == 0 ? prune.PlayerId : Guid.Empty);
                            }
                        }
                        else
                        {
                            ModCompat.PruneDeletedEntities(0, prune.ItemIds, Guid.Empty, prune.PlayerId);
                        }
                    }
                    Economy.ReplayedEntityPrunes.Clear();
                }
                ModCompat.ReleaseHooks(Economy.ReplayedItemMoves, null, null);
                Economy.ReplayedItemMoves.Clear();
                ModCompat.ReportStableScopeWarnings();
                if (!offlineMaintenanceMode && Config.AtomicNativeShipyard &&
                    (!ModCompat.SupportsVanillaWarehouseStockFence || Config.AuthoritativeCargoTrade || Config.OwnerBoundFinancedCargo))
                    throw new InvalidDataException("AtomicNativeShipyard requires a vanilla world without alternate economy rules.");
                if (!offlineMaintenanceMode && Config.VanillaWarehouseCheckout)
                {
                    if (!ModCompat.SupportsVanillaWarehouseStockFence)
                        throw new InvalidDataException("VanillaWarehouseCheckout requires a vanilla market without Economy Overhaul.");
                    _warehouseProfile = VanillaWarehouse102.Create();
                }
                if (Config.OwnerBoundFinancedCargo) Economy.CollateralLocked = ModCompat.IsLoanLocked;
                else if (_cargoTradeCatalog?.Credit != null) Economy.CollateralLocked = Economy.IsCargoCreditCollateral;
                if (!offlineMaintenanceMode) PrepareWorldContentCatalog();
                if (!offlineMaintenanceMode && (NativeShelfCheckoutWal.IsEnabled(Database) ||
                    (Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)) ConfigureNativeShelfPilot();
                Services.Register(ModCompat);
                ModSharing = new ServerModSharing(Config, _worldDir, EmitLog)
                {
                    CatalogOverridesPinProvider = () => CatalogOverrides?.CombinedPinHex ?? "",
                };
                if (!offlineMaintenanceMode && !deferModSharingScan)
                    ModSharing.GetSnapshot(0L);
                if (!offlineMaintenanceMode && ModCompat.SyncRequiredSignalFlaresPin())
                {
                    if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                        throw new InvalidOperationException("Could not save the Signal Flares consumables world requirement.");
                    EmitLog("[Mods] Synchronized Signal Flares consumables pin with server mod requirements.");
                }

                if (!offlineMaintenanceMode)
                {
                    var movedSlots = LegacyCloneSlots.Move(Database);
                    if (movedSlots.Count > 0)
                    {
                        ModCompat.MoveBoatSlots(movedSlots);
                        if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                            throw new IOException("Could not save the new slots of the cloned ships.");
                        EmitLog("[Boats] Moved cloned ships out of the slots ship mods use: " +
                            string.Join(", ", System.Linq.Enumerable.Select(movedSlots, p => p.Key + " -> " + p.Value)));
                    }
                }

                ConfigureWorldPrefabs(!offlineMaintenanceMode && Config.EmbeddedPrefabs == null && Config.AutoRequireSharedClientMods
                    ? ModSharing.GetSnapshot(0L) : null);
                RestoreAtomicMissionOpenFences();
                RestoreStagedPaidVesselWireFences();
                if (ownedWorld?.IsNew == true)
                {
                    // Startup may have produced an ordinary baseline/backup, but that
                    // baseline must never advertise an incomplete New as owner Continue.
                    ownedWorld.RecordReadyGenesis(Database);
                    if (WriteAndPruneCheckpoint() == null)
                        throw new IOException("Could not publish the new Embedded world's owner checkpoint.");
                }
                // The guests, what they own and the mark against a second run become durable together.
                if (carried != null && WriteAndPruneCheckpoint(adminBaseline: true) == null)
                    throw new IOException("Could not save the guests of the last hosted game in the new world.");
                if (ownedContinue) ReadCarriedGuests();
                if (_transport is LiteNetLibWorldTransport liteNet)
                {
                    liteNet.PeerConnected += OnPeerConnected;
                    liteNet.PeerDisconnected += OnPeerDisconnected;
                    liteNet.PeerDepartingWithCharacter += OnPeerDepartingWithCharacter;
                    liteNet.PacketReceived += OnPacketReceived;
                    liteNet.PeerLinkSampled += OnPeerLinkSampled;
                }
            }
            catch
            {
                try { Storage?.Dispose(); } catch { }
                try { if (Storage == null) { Wal?.Dispose(); Checkpoints?.Dispose(); } } catch { }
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

        public void SetManualHardEdge(HardDependencyEdge edge) => _manualHardEdges.Add(edge);
        public void ClearManualHardEdges() => _manualHardEdges.Clear();

        public void Tick(long nowMs)
        {
            if (_disposed) return;
            long clockNow = ClockMs;
            _adminWorkbench?.TickExpiry(clockNow);
            if (RequiresStorageRecovery || _finalDrainPhase != FinalDrainPhase.NotStarted) return;
#if HEADLESS_SERVER
            // No local panel request is required to stop retaining an expired
            // transient notice body/audience, including while world time is paused.
            TickPanelWorkbenchNotices(clockNow);
            if (AdminLabFence.IsLab(Database) && !AdminLabHealth(force: false))
            {
                DrainLostAdminLab();
                return;
            }
#endif
            if (nowMs > clockNow + _logicOffsetMs)
                _logicOffsetMs = nowMs - clockNow;
            long logicNowMs = Math.Max(1L, clockNow + _logicOffsetMs);

            // A direct guest's network scope can change independently of the owner's route.
            // Revalidate already Playing peers on the normal server tick, even while paused.
            RetirePreviousEmbeddedGuestJoins(_embeddedGuestAdmission, playingOnly: true);
            PollNetwork();
            if (RequiresStorageRecovery) return;
            PumpTradePayments();
            if (RequiresStorageRecovery) return;
            TickSupportReportReplies(clockNow);
            TickAdminBodyFlights(clockNow);
            TickAdminStormDirectives(clockNow);
            TickAdminDirectTeleports(clockNow);
            TickAdminDeckTeleports(clockNow);
            TickAdminPlayerMoves(clockNow);
            TickAdminObjectEditor(clockNow);
            TickCrewRoster();
            TickHistory(clockNow);
            TickDiagnostics(clockNow);
            FlushScheduledDisconnects(logicNowMs);
            ExpireNativeLampTickets(logicNowMs);
            ExpireShelfHolds(logicNowMs);
            Scheduler?.Pump(logicNowMs);
            if (RequiresStorageRecovery) return;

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
                int tps = Math.Max(1, Math.Min(60, Config.TicksPerSecond));
                double deltaHours = timeScaleMult / (tps * (double)WorldClockStateMsg.SecondsPerGameHour);
                float prevTimeOfDay = Database.TimeOfDay;
                if (prevTimeOfDay != _clockProjection || Database.GameDay != _clockProjectionDay)
                    _clockRemainder = 0d;
                double nextHour = prevTimeOfDay + _clockRemainder + deltaHours;
                Database.TimeOfDay = _clockProjection = (float)nextHour;
                _clockRemainder = nextHour - _clockProjection;
                _clockProjectionDay = Database.GameDay;
                // Shared sleep also progresses at normal speed while a live handover holds the warp.
                // Accrue the canonical calendar delta, not the presence of acceleration.
                if (_serverSleepWarpActive)
                    _warpSleptGameHours += deltaHours;
                bool dayChanged = false;
                while (Database.TimeOfDay >= 24f)
                {
                    dayChanged = true;
                    int prevDay = Database.GameDay;
                    nextHour = Math.Max(0d, nextHour - 24d);
                    Database.TimeOfDay = _clockProjection = (float)nextHour;
                    _clockRemainder = nextHour - _clockProjection;
                    Database.GameDay++;
                    RefreshClimateCalendar(prevDay);
                    _clockProjectionDay = Database.GameDay;
                    AdvanceMissionTimers(prevDay);
                    AdvanceCargoStorageAge(prevDay);
                    if (Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.WorldDayChangedEvent>())
                    {
                        Events.Publish(new SailwindCoop.Server.Contracts.WorldDayChangedEvent
                        {
                            PreviousDay = prevDay,
                            NewDay = Database.GameDay,
                            TimeOfDay = Database.TimeOfDay,
                        });
                    }
                }
                if ((dayChanged || (int)prevTimeOfDay != (int)Database.TimeOfDay) && _forageRespawnHours.Count > 0)
                    PruneAndSyncForageRespawns(ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay), rebroadcastActive: false);
                TickVirtualCrew(logicNowMs);
                if (_serverSleepWarpActive)
                    CheckServerSleepWarpCompletion(logicNowMs, prevTimeOfDay, sleepAllRested, sleepAllMorningWindow, ref sleepStateChanged);
            }

            PumpTemplateTransfers(logicNowMs);
#if !THUNDERSTORE
            ModSharing?.PumpUploads(_sessionsById, _transport, logicNowMs, _draining);
#endif
            CheckLoadingDeadlines(logicNowMs);
            PumpScopedSceneReadiness(logicNowMs);
            PumpScopedPreBootstrap(logicNowMs);
            AdvanceDiceTables(logicNowMs);
            if (logicNowMs >= _nextDiceEscrowRetryMs)
            {
                _nextDiceEscrowRetryMs = logicNowMs + 30000L;
                Economy.RecoverDiceEscrows(refundOpen: false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            FlushDiceWalletNotices();
            FlushDiceHistoryNotices();
            ModRouter?.PumpMaintenance(logicNowMs);

            if (PluginHost != null && PluginHost.PluginCount > 0)
            {
                double dtSec = _lastPluginTickMs > 0 ? Math.Max(0.0, Math.Min(1.0, (logicNowMs - _lastPluginTickMs) / 1000.0)) : 0.0;
                _lastPluginTickMs = logicNowMs;
                PluginHost.TickAll(Database.ServerTick, dtSec);
            }
            // Plugin hooks may deliberately isolate exceptions. An ambiguous transaction is
            // nevertheless terminal for the host, including pending leases and outgoing work.
            if (RequiresStorageRecovery) return;

            if (logicNowMs - _lastClusterTickMs >= 250)
            {
                _lastClusterTickMs = logicNowMs;
                if (_pendingCrewInvites.Count > 0) RefreshPendingCrewInvites(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                StepClustering(logicNowMs, forceRun: false);
                if (_serverSleepWarpActive)
                {
                    UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out bool postClusterSleepChanged);
                    if (postClusterSleepChanged) sleepStateChanged = true;
                }
            }

            PumpMirror(logicNowMs);
            ReplayNativeWaterEchoes(logicNowMs);

            if (Config.StoreIdleStarterBoatAfterDays > 0 &&
                (_lastIdleStarterSweepMs == 0L || logicNowMs - _lastIdleStarterSweepMs >= IdleStarterSweepIntervalMs))
            {
                _lastIdleStarterSweepMs = logicNowMs;
                SweepIdleStarterBoats(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), logicNowMs);
            }

            if (RequiresScopedAuthorityV1)
                PollScopedHandovers(logicNowMs);
            else
            {
                var timeouts = Handovers.PollTimeouts(logicNowMs, Config.HandoverTimeoutMs, Database);
                DispatchHandoverSnapshots(timeouts);
            }
            FlushFormerLeaderSpawns(logicNowMs);

            long cpIntervalMs = Math.Max(5, Config.CheckpointIntervalSeconds) * 1000L;
            if (_lastCheckpointMs == 0) _lastCheckpointMs = logicNowMs;
            NotifyCheckpointWritten(Storage.TakeFinishedPeriodicCheckpoint(out bool periodicRetryDeferred));
            if (periodicRetryDeferred) _lastCheckpointMs = logicNowMs;
            if ((_checkpointRequested || logicNowMs - _lastCheckpointMs >= cpIntervalMs) && TryBeginPeriodicCheckpoint())
            {
                _checkpointRequested = false;
                _lastCheckpointMs = logicNowMs;
            }

            if (sleepStateChanged || _lastClockBroadcastMs < 0L || logicNowMs - _lastClockBroadcastMs >= 1000L)
            {
                _lastClockBroadcastMs = logicNowMs;
                BroadcastWorldClockState(logicNowMs);
            }
        }

        public void DrainAndSave()
        {
            if (_finalDrainPhase == FinalDrainPhase.Saved) return;
            Wal?.EnsureCheckpointable();
            CompletePeriodicCheckpoint();
            if (_finalDrainPhase == FinalDrainPhase.CleanupFailed)
                throw new InvalidOperationException("Final drain cleanup failed; restart from the checkpoint and journal.", _finalDrainCleanupError);
            if (_finalDrainPhase == FinalDrainPhase.Cleaning || _finalDrainPhase == FinalDrainPhase.Writing)
                throw new InvalidOperationException("Final drain is already in progress.");

            if (_finalDrainPhase == FinalDrainPhase.NotStarted)
            {
                _draining = true;
                _finalDrainPhase = FinalDrainPhase.Cleaning;
                try
                {
                    CompleteFinalDrainCleanup();
                    _finalDrainPhase = FinalDrainPhase.NeedsCheckpoint;
                }
                catch (Exception e)
                {
                    // Cleanup can include durable refunds; never replay a partly completed cleanup in-place.
                    _finalDrainCleanupError = e;
                    _finalDrainPhase = FinalDrainPhase.CleanupFailed;
                    throw;
                }
            }

            _finalDrainPhase = FinalDrainPhase.Writing;
            try
            {
                if (WriteAndPruneCheckpoint() == null)
                    throw new IOException("Final checkpoint was not written.");
                _finalDrainPhase = FinalDrainPhase.Saved;
            }
            catch
            {
                _finalDrainPhase = FinalDrainPhase.NeedsCheckpoint;
                throw;
            }
        }

        internal const string PendingDiceExportMessage =
            "Finish or cancel staked dice games and clear outstanding refunds before exporting to a vanilla save.";

        // Used only by the in-process host's Return to Main Menu action. Unlike an
        // irrevocable process shutdown, a failed write here must leave the session live.
        internal bool TrySaveAndDrainEmbeddedForMenu(Func<AtomicSaveFile.PreparedSlot> stageVanilla, out string error)
            => TrySaveAndDrainForMenu(EmbeddedOwnerPlayerId != Guid.Empty, stageVanilla, out error);

        private bool TrySaveAndDrainForMenu(bool hasOwner, Func<AtomicSaveFile.PreparedSlot> stageVanilla, out string error)
            => TrySaveRecordAndDrain(hasOwner, stageVanilla, null, out error);

        // recordStop writes into the final stop generation only; the live database never sees it.
        private bool TrySaveRecordAndDrain(bool hasOwner, Func<AtomicSaveFile.PreparedSlot> stageVanilla,
            Action<WorldDatabase> recordStop, out string error)
        {
            if (!hasOwner || _disposed || _finalDrainPhase != FinalDrainPhase.NotStarted)
            {
                error = "The embedded world is not available for a fresh checkpoint.";
                return false;
            }

            long stopUtcMs;
            long initialGeneration = Checkpoints.CurrentGeneration;
            try
            {
                // A periodic save that finishes now is not this stop's checkpoint.
                try { CompletePeriodicCheckpoint(); }
                finally { initialGeneration = Checkpoints.CurrentGeneration; }
                if (stageVanilla != null)
                {
                    if (Economy.HasUnsettledDiceEscrow())
                    {
                        error = PendingDiceExportMessage;
                        return false;
                    }
                    // Keep the continuing session's checkpoint usable even if vanilla export fails.
                    // It holds the live world, so publishing it is not the stop generation below.
                    try
                    {
                        if (WriteAndPruneCheckpoint() == null)
                            throw new IOException("The hosted world checkpoint was not written.");
                    }
                    finally { initialGeneration = Checkpoints.CurrentGeneration; }
                }

                using (var slot = stageVanilla == null ? null : stageVanilla() ??
                    throw new IOException("The vanilla save was not prepared."))
                {
                    stopUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    GenerationManifest parked = null;
                    if (slot == null || recordStop != null || HasVesselsToPark())
                    {
                        parked = WriteAndPruneCheckpoint(prepareSnapshot: db =>
                            {
                                PrepareMenuParkedSnapshot(db, stopUtcMs);
                                recordStop?.Invoke(db);
                            }, verifyEmbeddedStop: true) ??
                            throw new IOException("The hosted world stop checkpoint was not written.");
                    }

                    // All prerequisite writes have finished. Only now may the real slot or its backup change.
                    try { slot?.Publish(); }
                    catch (Exception publishError)
                    {
                        error = "Vanilla save '" + slot.TargetPath + "' was not replaced: " + publishError.Message;
                        if (parked != null)
                        {
                            // The stop generation contains only a projection. Restore the still-live database
                            // to disk if the final rename fails; never park or disconnect the live crew here.
                            try
                            {
                                if (WriteAndPruneCheckpoint() == null) throw new IOException("No continuing checkpoint.");
                            }
                            catch (Exception restoreError)
                            {
                                error += " The session is still running, but hosted stop checkpoint generation " +
                                    parked.Generation + " was already published and the continuing checkpoint could not be written: " +
                                    restoreError.Message;
                                // A known failure leaves the writer usable. An uncertain pointer does not.
                                if (RequiresStorageRecovery) LatchFailedMenuStop(restoreError);
                            }
                        }
                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                // A notification or retention hook can fail after the stop
                // generation has become current. Never resume that live world
                // or replace the published generation during disposal.
                if (RequiresStorageRecovery || Checkpoints.CurrentGeneration != initialGeneration) LatchFailedMenuStop(e);
                error = e.Message;
                return false;
            }

            // The stop snapshot has already recorded vessel parking. No mandatory write
            // follows a disconnect. Offline hands and outstanding funds retain their restart paths.
            _shutdownResultHandled = true;
            _draining = true;
            _finalDrainPhase = FinalDrainPhase.Cleaning;
            try { CompleteFinalDrainCleanup(stopUtcMs); }
            catch (Exception e)
            {
                // Parking (and any requested slot export) already succeeded. Cleanup may have
                // disconnected peers or appended refunds: neither retry it nor report a clean exit.
                _finalDrainCleanupError = e;
                _finalDrainPhase = FinalDrainPhase.CleanupFailed;
                error = "The parked checkpoint was saved, but final cleanup failed. Restart from the checkpoint and journal: " + e.Message;
                EmitLog("[Save] " + error);
                return false;
            }
            _finalDrainPhase = FinalDrainPhase.Saved;
            error = "";
            return true;
        }

        private void LatchFailedMenuStop(Exception e)
        {
            _shutdownResultHandled = _draining = true;
            _finalDrainCleanupError = e;
            _finalDrainPhase = FinalDrainPhase.CleanupFailed;
        }

        internal bool TryFinalizeShutdown(out string error)
        {
#if HEADLESS_SERVER
            if (_adminLabTerminalSaveError != null)
            {
                _shutdownResultHandled = true;
                error = _adminLabTerminalSaveError;
                return false;
            }
#endif
            // Hosted and standalone callers report the outcome before disposing. Do not retry
            // silently during Dispose after either caller has reported a terminal result.
            _shutdownResultHandled = true;
            try
            {
                DrainAndSave();
                error = "";
                return true;
            }
            catch (Exception e) when (_finalDrainPhase == FinalDrainPhase.NeedsCheckpoint &&
                !RequiresStorageRecovery && (e is IOException || e is UnauthorizedAccessException))
            {
                EmitLog("[Save] Final checkpoint write failed; retrying the checkpoint only: " + e.Message);
                try
                {
                    DrainAndSave();
                    error = "";
                    return true;
                }
                catch (Exception retryError)
                {
                    error = retryError.Message;
                    return false;
                }
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        private void CompleteFinalDrainCleanup(long? atUtcMs = null)
        {
            StopModSharingOnce();
            long nowUtcMs = atUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var ids = new List<uint>(_sessionsById.Keys);
            for (int i = 0; i < ids.Count; i++)
                _transport.DisconnectPeer(ids[i], RejectReason.None, DisconnectMsg.WorldServerDrainReason);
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

            ParkVesselsForDrain(Database, nowUtcMs, (id, hours) => ModApi?.RecordVesselParked(id, hours));

            // The final checkpoint must include refunds even for an open game whose seats
            // were already disconnected. Held stakes without capacity remain pending in WAL.
            if (!_offlineMaintenanceMode)
                Economy.RecoverDiceEscrows(refundOpen: true, nowUtcMs);
            StopPluginsOnce();
        }

        private bool HasVesselsToPark()
        {
            foreach (var vr in Database.Vessels.Values)
                if (vr != null && vr.SimState != VesselSimState.Parked) return true;
            return false;
        }

        private void PrepareMenuParkedSnapshot(WorldDatabase copy, long nowUtcMs)
        {
            var newParks = new Dictionary<Guid, double>();
            ParkVesselsForDrain(copy, nowUtcMs, (id, hours) => newParks[id] = hours);
            if (newParks.Count > 0) ModApi?.SaveToSidecar(copy, newParks);
        }

        private void ParkVesselsForDrain(WorldDatabase target, long nowUtcMs, Action<Guid, double> recordPark)
        {
            double drainGameHours = ModStateStore.TotalGameHours(target.GameDay, target.TimeOfDay);
            foreach (VesselRecord vr in target.Vessels.Values)
            {
                if (vr != null && vr.SimState != VesselSimState.Parked)
                {
                    vr.SimState = VesselSimState.Parked;
                    vr.AssignedBubbleId = 0;
                    if (vr.ParkedAtUtcMs == 0L && (ModApi == null || !ModApi.HasParkedVessel(vr.VesselId)))
                    {
                        vr.ParkedAtUtcMs = nowUtcMs;
                        recordPark(vr.VesselId, drainGameHours);
                    }
                }
            }
        }

        private void StopPluginsOnce()
        {
            if (_pluginsStopped) return;
            _pluginsStopped = true;
            try { ShutdownAllV4Plugins(); } catch { }
            try { PluginHost?.ShutdownAll(); } catch { }
        }

        private void StopModSharingOnce()
        {
            if (_modSharingStopped) return;
            _modSharingStopped = true;
#if !THUNDERSTORE
            try { ModSharing?.Dispose(); } catch { }
#endif
        }

        internal WorldDatabase CaptureVanillaExportSnapshot(bool shuttingDown)
        {
            if (shuttingDown) DrainAndSave();
            lock (WalTx.SyncRoot)
            {
                Wal?.EnsureCheckpointable();
                if (Economy.HasUnsettledDiceEscrow())
                    throw new InvalidOperationException(shuttingDown
                        ? "Dice funds still await settlement. The hosted checkpoint kept the pending funds; the vanilla save was not replaced."
                        : PendingDiceExportMessage);
                var snapshot = Database.CloneCommittedSnapshot();
                SaveEphemeralWorldSidecarTo(snapshot, requireCompleteForExport: true);
                if (ModApi != null && ModApi.EnumerateKeys(GalleyScopedItem.ModId, ModStateScope.Item).Count != 0)
                    ModApi.SaveToSidecar(snapshot); // Include the latest bound recipes, not just the previous checkpoint.
                return snapshot;
            }
        }

        internal bool HasEmbeddedOwner(Guid playerId)
            => playerId != Guid.Empty && playerId == EmbeddedOwnerPlayerId;

        internal GenerationManifest WriteEmbeddedCheckpoint()
            => WriteAndPruneCheckpoint();

        private GenerationManifest WriteAndPruneCheckpoint(bool adminBaseline = false,
            Action<WorldDatabase> prepareSnapshot = null, bool verifyEmbeddedStop = false)
        {
            CompletePeriodicCheckpoint();
            GenerationManifest manifest = Storage.WriteAndPruneCheckpoint(Config, ModApi, SaveEphemeralWorldSidecar,
                adminBaseline, prepareSnapshot, verifyEmbeddedStop);
            NotifyCheckpointWritten(manifest);
            return manifest;
        }

        // The file work runs beside the world; a later Tick reports the result.
        internal bool TryBeginPeriodicCheckpoint() =>
            Storage.TryBeginPeriodicCheckpoint(Config, ModApi, SaveEphemeralWorldSidecar);

        private void CompletePeriodicCheckpoint() => NotifyCheckpointWritten(Storage.CompletePeriodicCheckpoint());

        private void NotifyCheckpointWritten(GenerationManifest manifest)
        {
            if (manifest != null && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.CheckpointWrittenEvent>())
            {
                Events.Publish(new SailwindCoop.Server.Contracts.CheckpointWrittenEvent
                {
                    Generation = manifest.Generation,
                    LastOperationId = manifest.LastOperationId,
                });
            }
        }

        /// <summary>Releases locks/streams without writing a clean shutdown checkpoint (for crash recovery tests).</summary>
        public void SimulateCrashDispose() => ReleaseHost(crash: true);

        public void Dispose() => ReleaseHost(crash: false);

        private void ReleaseHost(bool crash)
        {
            if (_disposed) return;
            _disposed = true; // Callbacks must not acquire a second cleanup attempt.
            ClearMirrorMemory();
            Exception first = null;
            void Release(Action release)
            {
                try { release(); }
                catch (Exception e)
                {
                    if (first == null) first = e;
                    else EmitLog("[Shutdown] Additional cleanup failure: " + e.Message);
                }
            }

            if (crash) _draining = true;
            else
            {
                Release(() =>
                {
                    if (!_skipShutdownCheckpoint && !_shutdownResultHandled && _finalDrainPhase != FinalDrainPhase.Saved &&
                        !TryFinalizeShutdown(out string saveError))
                        EmitLog("[Save] Host closed without confirming a final checkpoint: " + saveError);
                });
                Release(StopPluginsOnce);
            }
            Release(StopModSharingOnce);
            if (ModApi != null) Release(() => ModApi.ServerPluginDeltaEmitted -= BroadcastServerPluginDelta);
            Release(DetachTransportEvents);
            if (!crash) Release(CloseHistory);
            if (!crash) Release(CloseDiagnostics);
            Release(() => Storage?.Dispose());
            Release(() => (_transport as IDisposable)?.Dispose());
            if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }

        private void DetachTransportEvents()
        {
            if (_transport is LiteNetLibWorldTransport liteNet)
            {
                liteNet.PeerConnected -= OnPeerConnected;
                liteNet.PeerDisconnected -= OnPeerDisconnected;
                liteNet.PeerDepartingWithCharacter -= OnPeerDepartingWithCharacter;
                liteNet.PacketReceived -= OnPacketReceived;
                liteNet.PeerLinkSampled -= OnPeerLinkSampled;
            }
        }
    }
}
