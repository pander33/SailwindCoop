using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Pumps Steam invitations, the WorldServer session and synchronization on the Unity main thread.
    /// Also owns the in-game co-op menu.
    /// </summary>
    public sealed partial class CoopBehaviour : MonoBehaviour
    {
        public static CoopBehaviour Instance { get; private set; }
        // Legacy adapter identity remains available to explicitly composed compatibility paths until M7.
        // A normal client always composes its WorldServer session without this carrier.
        public CoopNet Net { get; private set; }
        internal NetClock SessionClock { get; } = new NetClock();
        internal NetRegistry SessionRegistry { get; } = new NetRegistry();
        internal string LocalPlayerName { get; set; }
        // Avatar seed for this local slot. The server assigns a separate character ID.
        internal string LocalProfileGuid { get; private set; }
        public PlayerSync Players { get; private set; }
        public BoatSync Boats { get; private set; }

        /// <summary>AI-корабли: у хоста считаются, у клиента ведутся снапшотами.</summary>
        public NpcBoatSync NpcBoats { get; private set; }
        public EnvironmentSync Env { get; private set; }
        public CrestWaterSync CrestWater { get; private set; }
        public ControlsSync Controls { get; private set; }
        public AnchorSync Anchor { get; private set; }
        public MooringSync Mooring { get; private set; }
        public BoatDamageSync Damage { get; private set; }
        public LightSync Lights { get; private set; }
        public ItemSync Items { get; private set; }
        public ChartSync Charts { get; private set; }
        public DirtSync Dirt { get; private set; }
        public InteractionSync Interactions { get; private set; }
        public WindTotemSync WindTotem { get; private set; }
        public HouseDoorSync HouseDoors { get; private set; }
        public BoatTeleport Teleport { get; private set; }
        public ShopSync Shop { get; private set; }
        public ForageSync Forage { get; private set; }
        public PlayerBelt Belts { get; private set; }
        public WeatherStormSync Storms { get; private set; }
        public SleepSync Sleep { get; private set; }
        public MissionSync Missions { get; private set; }
        public WalletSync Wallet { get; private set; }
        public MarketSync Markets { get; private set; }
        public FinancedCargoSync FinancedCargo { get; private set; }
        public OfficeStateSync Offices { get; private set; }
        public DiceSync Dice { get; private set; }
        public PlayerKnockdown Knockdown { get; private set; }
        public ItemCatchSync ItemCatch { get; private set; }
        public PlayerActionSoundSync PlayerSounds { get; private set; }
        public PlayerSit Sit { get; private set; }
        internal VoiceSync Voice { get; private set; }
        internal HostBookmarks Bookmarks { get; private set; }
        internal AutoReconnectController Reconnect { get; private set; }
        internal string BookmarksPath => System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "SailwindCoop.hosts.txt");
        public ShipyardSync Shipyard { get; private set; }
        public SaveTransferSync SaveTransfer { get; private set; }
        public ModSync Mods { get; private set; }
        public JoinPause Pause { get; private set; }

        /// <summary>Applies the local movement lock while co-op holds the world.</summary>
        public HostPauseSync HostPause { get; private set; }

        /// <summary>Distinguishes world ownership from active bubble physics authority.</summary>
        public CoopSessionContext Authority { get; private set; }

        /// <summary>Dedicated WorldServer client session (Protocol 200+).</summary>
        public DedicatedClientSession Dedicated { get; private set; }

        /// <summary>In-process multi-ship bubble WorldServer host.</summary>
        public EmbeddedHostController EmbeddedHost { get; private set; }

        private WorldPauseReason WorldPauseReasons
        {
            get
            {
                var remote = HostPause?.Reasons ?? WorldPauseReason.None;
                var local = Pause?.Reasons ?? WorldPauseReason.None;
                if (IsDedicatedPlaying) return remote | (local & WorldPauseReason.Settling);
                if (HasDedicatedSceneOrTransition) return WorldPauseReason.None;
                return Net?.Role == Role.Host ? local : remote;
            }
        }
        internal bool ManualWorldPaused =>
            IsBubbleHosting
                ? (EmbeddedHost?.Host?.IsPaused == true || ((HostPause?.Reasons ?? WorldPauseReason.None) & WorldPauseReason.Manual) != 0)
                : ((WorldPauseReasons & WorldPauseReason.Manual) != 0);
        internal bool CanUseWorldPause => GameState.playing && !GameState.currentlyLoading &&
            (IsDedicatedActive
                ? IsDedicatedPlaying && Dedicated.IsConnected &&
                  (IsBubbleHosting || Dedicated.LatestCrewRoster?.ViewerIsAdmin == true ||
                   !string.IsNullOrWhiteSpace(Dedicated.EnteredAdminToken))
                : !HasDedicatedSceneOrTransition && Net?.State == LinkState.Connected &&
                  (Net.Role == Role.Host || (ClientJoined && HostPause?.HasState == true)));
        internal string WorldPauseLabel => ManualWorldPaused ? "Resume world" : "Pause world";
        internal bool DedicatedAdminCommandPending => IsDedicatedPlaying && Dedicated.AdminReplies.CommandPending;
        internal string DedicatedAdminStatus(bool pauseMenu = false) => IsDedicatedPlaying
            ? Dedicated.AdminReplies.CommandStatus(Time.unscaledTime, pauseMenu)
            : "";

        internal void ToggleWorldPause()
        {
            if (!CanUseWorldPause || DedicatedAdminCommandPending) return;
            if (IsBubbleHosting || IsDedicatedPlaying)
            {
                bool nextPaused = !ManualWorldPaused;
                SendDedicatedAdminCommand(WorldAdminSubType.PauseToggle, nextPaused ? "on" : "off",
                    IsBubbleHosting ? (EmbeddedHost?.AdminToken ?? "") : Dedicated.EnteredAdminToken);
                return;
            }
            if (Net.Role == Role.Host) Pause.SetManual(!ManualWorldPaused);
            else Net.Broadcast(new PauseRequestMsg { Paused = !ManualWorldPaused }, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private PauseStateMsg CaptureWorldPause() => new PauseStateMsg
        {
            Revision = Pause.Revision,
            Reasons = Pause.Reasons,
            HostTimeScale = Time.timeScale,
        };

        private DebugOverlay _overlay;
        private bool _overlayVisible = false;
        private readonly LinkHealthMonitor _linkHealth = new LinkHealthMonitor();
        private string _linkPeerLabel = "";
        internal bool LinkWarningsSuspended => GameState.currentlyLoading ||
            SaveTransfer?.Receiving == true || SaveTransfer?.Sending == true ||
            HostPause?.Frozen == true || Pause?.Active == true;
        private DebugPanel _debugPanel;
        private AvatarSelectUI _avatarUI;
        private CoopLog.Repeat _avatarFailures;
        private CoopMenuUI _menuUI;
        private GameMenuUI _gameMenu;
        internal GameMenuUI GameMenu => _gameMenu;
        /// <summary>Games found on the local network, for the join screen of the F8 menu.</summary>
        public readonly LanSearch LanSearch = new LanSearch(text => Plugin.Logger.LogInfo(text));
        private const int DefaultPort = 7777;
        private CoopLog.Repeat _lanSearchFailures;
        private Harmony _harmony;
        private bool _clientProfileSavedOnShutdown;
        private bool _clientCoopWorldLoaded;
        // The loaded world is the copy of a host's world, connected or not. A guest who lost the session
        // goes on playing in it, and its character still belongs to the profile.
        private bool _inHostWorldCopy;
        // True while the loaded scene is a dedicated server's world (not this player's own world),
        // even after the server identity was cleared by a kick or rejection.
        private bool _loadedDedicatedWorldCopy;
        // Ownership of the loaded Classic guest character survives transport/token invalidation.
        // Clear it only on an explicit slot change/reset or when actually replacing the scene.
        private int _loadedHostWorldProfileSlot = -1;
        private int _clientProfileRevision;
        private int _cachedProfileRev = -1;
        private int _cachedProfileSlot = -1;
        private bool _cachedProfileHasStart;
        private string _cachedProfileShortId = "";
        private bool _slot0NameEdited;
        private System.Action _pendingWorldJoin;
        private JoinTarget _pendingJoinTarget;
        private bool _waitingForOwnSave;
        // One join attempt, from the connect to Ready or to its failure; then the host of the running
        // session; and what Retry repeats after a failed attempt.
        private JoinTarget _activeJoinTarget;
        private JoinTarget _sessionJoinTarget;
        private JoinTarget _retryJoinTarget;
        private float _transferFailedAt = -1f;
        private CoopLog.Repeat _joinFlowFailures;
        private string _loadedHostWorldToken = "";
        private System.Guid _hostLiveSessionGuid;
        private JoinTarget _loadedHostTarget;
        private JoinTarget _loadedDedicatedTarget;
        private string _loadedDedicatedWorldId = "";
        private ulong _loadedDedicatedWorldEpoch;
        private string _loadedDedicatedTemplateSha256 = "";
        private System.Guid _loadedDedicatedPlayerId;
        private double _sessionLostRealtime;
        private bool _hasSessionLostRealtime;
        private bool _fastReconnectInFlight;
        private bool _fastReconnectFallbackPending;
        private float _fastReconnectFallbackAt = -1f;
        private JoinTarget _fastReconnectFallbackTarget;
        private bool _fastReconnectFallbackAuto;
        public bool FastReconnectFallbackPending => _fastReconnectFallbackPending;
        /// <summary>Where the join in question goes: the one awaiting confirmation, else the attempt in
        /// flight, else the running session, else the failed attempt.</summary>
        public string JoinDestination =>
            (_pendingJoinTarget ?? _activeJoinTarget ?? _sessionJoinTarget ?? _retryJoinTarget)?.Label ?? "";
        /// <summary>Why the last join attempt ended without a session; empty when there is nothing to
        /// answer. The menu shows it with Retry / Back until one of them is pressed.</summary>
        public string JoinFailure { get; private set; } = "";
        /// <summary>The world a pending join leaves is a host's copy: nothing of it is saved.</summary>
        public bool PendingJoinLeavesHostCopy => _inHostWorldCopy || (_discardDedicatedWorldOnLoadEnd && GameState.playing);
        internal bool IsDedicatedWorldContext => IsDedicatedActive || !string.IsNullOrEmpty(_loadedDedicatedWorldId) ||
            (_discardDedicatedWorldOnLoadEnd && GameState.playing);

        /// <summary>True while saving the currently active local client character profile belongs to the loaded world.</summary>
        internal bool CanSaveActiveClientProfile
        {
            get
            {
                return !IsDedicatedWorldContext && !_loadedDedicatedWorldCopy && _inHostWorldCopy &&
                    _loadedHostWorldProfileSlot == LocalInstanceSlot.CurrentSlot;
            }
        }

        /// <summary>The world a pending join leaves is the player's own and sits in the slot the join
        /// writes the host's world into.</summary>
        public bool PendingJoinReplacesOwnSave =>
            !_inHostWorldCopy && SaveSlots.currentSlot == CoopSettingsLogic.DedicatedCoopSaveSlot;
        public bool ClientJoined =>
            _clientCoopWorldLoaded && TryGetClassicClient(out var classic) &&
            classic.State == LinkState.Connected && classic.IsMemberReady(classic.MyNetId);

        private bool TryGetClassicClient(out CoopNet classic)
        {
            classic = HasDedicatedSceneOrTransition ? null : Net;
            return classic?.Role == Role.Client;
        }

        // A disconnected or cancelled Dedicated load can still own the staged scene.
        // Idle recovery may restore controls there, but it does not make the scene Solo.
        internal bool HasDedicatedSceneOrTransition =>
            _sessionIsDedicated || IsDedicatedWorldContext || _loadedDedicatedWorldCopy || _loadingDedicatedStagedWorld ||
            _dedicatedSlotSaved || _discardDedicatedWorldOnLoadEnd;

        // Mod permissions also cover uncommitted and retained copies, not just Playing.
        internal bool HasModMultiplayerWorldContext => HasDedicatedSceneOrTransition ||
            PendingJoinLeavesHostCopy || ClientAwaitingWorldSync || IsBubbleHosting || HasPendingWorldJoin ||
            Reconnect?.Active == true || !ClassicTransportIdle;

        private bool CanTickSoloScene =>
            GameState.playing && !GameState.currentlyLoading && !HasDedicatedSceneOrTransition &&
            !_leavingWorld && !_returningToMainMenu && !_waitingForOwnSave &&
            !_fastReconnectInFlight && !_fastReconnectFallbackPending && Reconnect?.Active != true &&
            _pendingWorldJoin == null && _activeJoinTarget == null;

        internal int ClientProfileRevision => _clientProfileRevision;

        internal bool CanUseSoloWorldFiles => CanTickSoloScene && ClassicTransportIdle &&
            !_inHostWorldCopy && !IsBubbleHosting;

        internal string PacketDiagnosticRole =>
            IsBubbleHosting ? "EmbeddedHost" :
            (IsDedicatedActive || _sessionIsDedicated) ? "WorldServerClient" :
            (Net?.Role ?? Role.None).ToString();

        private bool ClassicTransportIdle =>
            Net == null || (Net.State == LinkState.Idle && Net.Role == Role.None);
        public bool HasPendingWorldJoin => _pendingWorldJoin != null;
        public string JoinProgress
        {
            get
            {
                if (_fastReconnectFallbackPending) return "Switching to full world join";
                if (_waitingForOwnSave || _leavingWorld) return "Saving your world and returning to the title screen";
                if (Dedicated != null && Dedicated.IsActive)
                {
                    switch (Dedicated.State)
                    {
                        case DedicatedClientState.Connecting: return "Connecting to dedicated server";
                        case DedicatedClientState.Handshaking: return "Handshaking with dedicated server";
                        case DedicatedClientState.CheckingMods: return "Checking compatibility: review the mod differences";
                        case DedicatedClientState.FetchingTemplate: return "Caching dedicated world template";
                        case DedicatedClientState.WaitingSpawnSelection: return "Choose starting location";
                        case DedicatedClientState.LoadingBootstrap: return "Synthesizing dedicated world";
                        case DedicatedClientState.WaitingCatchUp: return "Synchronizing bubble catch-up";
                        case DedicatedClientState.WaitingLiveGrant: return "Waiting for the server to activate this world";
                        case DedicatedClientState.Playing: return "Joined dedicated server";
                    }
                }
                if (!TryGetClassicClient(out var classic)) return "";
                if (SaveTransfer?.Receiving == true) return "Receiving world (" + Mathf.RoundToInt(SaveTransfer.Progress * 100f) + "%)";
                if (GameState.currentlyLoading) return "Loading world";
                if (_inHostWorldCopy && classic.State == LinkState.Connected) return ClientJoined ? "Joined" : "Preparing session";
                if (Mods?.BuildView().Deciding == true) return "Checking compatibility: review the mod differences";
                if (classic.State == LinkState.Handshaking) return "Checking compatibility";
                if (classic.State == LinkState.Connecting) return "Connecting";
                if (classic.State == LinkState.Connected)
                {
                    foreach (var member in classic.RosterRaw)
                        if (member.NetId == classic.MyNetId && member.State == MemberJoinState.WaitingForResume)
                            return "Waiting for the crew to resume the world";
                    return "Checking compatibility / waiting for the host world";
                }
                return "";
            }
        }

        /// <summary>Is the F8 co-op window holding the cursor?</summary>
        public bool CoopMenuOpen => _menuUI != null && _menuUI.Visible;
        public bool AvatarMenuOpen => _avatarUI != null && _avatarUI.Visible;
        public bool ModalOverlayOpen => CoopMenuOpen || AvatarMenuOpen;
        internal bool AvatarConsumedEscapeThisFrame => _avatarEscapeFrame == Time.frameCount;
        public bool AvatarTypingText => _avatarUI != null && _avatarUI.IsTypingText;
        public bool DebugTypingText => CanUseDebugTools && _debugPanel != null && _debugPanel.IsTypingText;
        internal bool CanUseDebugTools
        {
            get
            {
                if (Plugin.Cfg?.EnableDebugPanel.Value != true) return false;
                if (IsDedicatedActive)
                    return IsDedicatedPlaying && Dedicated.IsConnected &&
                           ((IsBubbleHosting && Dedicated.IsLocalEmbeddedOwner) ||
                            Dedicated.LatestCrewRoster?.ViewerIsAdmin == true);
                return !HasDedicatedSceneOrTransition && !_inHostWorldCopy && !TryGetClassicClient(out _);
            }
        }
        internal bool InternalMenuTypingText => AvatarTypingText || _gameMenu?.Typing == true || (_menuUI != null && _menuUI.IsTypingText) || DebugTypingText;
        public bool MenuTypingText => InternalMenuTypingText || ModApi.ModApiRuntime.AnyModTypingText;
        internal bool IsMoneyHandOffering => _moneyHand != null && _moneyHand.IsOffering;
        internal bool IsDedicatedActive => Dedicated != null && Dedicated.IsActive;
        internal bool IsDedicatedPlaying => Dedicated != null && Dedicated.State == DedicatedClientState.Playing;
        internal bool IsBubbleHosting => EmbeddedHost != null && EmbeddedHost.IsRunning;
        internal bool IsInOwnHostedBubbleWorld => IsBubbleHosting && _bubbleStayInOwnWorld;
        internal int BubbleHostPort => EmbeddedHost != null ? EmbeddedHost.BoundPort : 0;
        internal string BubbleHostSummary => EmbeddedHost != null ? EmbeddedHost.SummaryText : "";
        internal string LastDedicatedAdminReply => Dedicated != null ? (Dedicated.LastAdminCommandResult ?? "") : "";
        internal bool IsMultiplayerConnected => (Net != null && Net.State == LinkState.Connected) || IsDedicatedPlaying;
        internal bool ClientAwaitingWorldSync =>
            (IsDedicatedActive && !IsDedicatedPlaying) ||
            _fastReconnectInFlight ||
            _fastReconnectFallbackPending ||
            (Net != null && Net.Role == Role.Client && GameState.playing && !_clientCoopWorldLoaded);
        internal bool PlayingCoop =>
            ((Net?.State == LinkState.Connected && !ClientAwaitingWorldSync) || IsDedicatedPlaying) &&
            GameState.playing &&
            !GameState.currentlyLoading;
        internal bool WorldGameplayPaused => PlayingCoop && (Pause?.Active == true || HostPause?.Frozen == true);
        /// <summary>A dedicated server's world is loaded, but this client is not playing in it
        /// (disconnected, kicked, rejected or reconnecting). The server keeps the character's
        /// needs until the next bootstrap, so they must stay frozen in the detached copy.</summary>
        internal bool DetachedFromDedicatedWorld =>
            GameState.playing && !IsDedicatedPlaying && (_loadedDedicatedWorldCopy || IsDedicatedWorldContext);

        public bool OverlayVisible
        {
            get => _overlayVisible;
            set => _overlayVisible = value;
        }

        /// <summary>
        /// Last user-facing problem, shown in the co-op menu. Deliberately independent of the logging
        /// switch: logging is off by default, so a join that fails for an actionable reason ("the host
        /// never loaded a save") would otherwise produce no trace anywhere — not in the log, not in the
        /// menu, not in the overlay — and the host would simply unfreeze after the 120 s timeout with
        /// the user none the wiser. Log lines explain; this tells the player what to do.
        /// </summary>
        public static string LastNotice { get; private set; } = "";
        internal void ShowToast(string text, float lifetimeSec = 5f) => _notifications?.Add(text, lifetimeSec);

        /// <summary>Record a problem worth showing the player even with logging switched off.</summary>
        public static void Notice(string text)
        {
            LastNotice = text ?? "";
        }

        /// <summary>
        /// Drop a stale notice. Called when a session is started or torn down: the text describes one
        /// join attempt ("this host has no world loaded"), so without this it stayed pinned in the menu
        /// through every later — successful — session, telling the player to fix a problem that is gone.
        /// </summary>
        public static void ClearNotice()
        {
            LastNotice = "";
        }

        // Patch sets that name another mod's types. Awake may run while the loader is still starting
        // plugins, so a mod loaded after this one is not there yet; Start runs once every plugin has.
        private void Start()
        {
            if (_harmony == null) return;
            System.Action<string> patchFault = text => Plugin.Logger.LogError("[Coop] role=initializing " + text);
            if (EconomyOverhaulCompat.Present)
                PatchHealth.Install("Economy Overhaul", () => EconomyOverhaulCompat.Apply(_harmony), patchFault);
            PatchHealth.Install("Carrier fee reference", () => EconomyOverhaulCompat.InstallCarrierFeeReference(_harmony), patchFault);
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(NpcBoatPatches.TowableBoatsGuid, out var towable) &&
                towable?.Instance != null)
                PatchHealth.Install("Towable Boats", () => NpcBoatPatches.ApplyTowableBoats(_harmony), patchFault);
            PatchHealth.Install("Shattered Seas", () => ShatteredSeasCompat.Apply(_harmony, "Shattered Seas",
                ModCatalog.ShatteredSeasGuid, "ShatteredSeasExpansion.Patches+FloatingOriginManagerPatches"), patchFault);
            PatchHealth.Install("Shattered Seas Small", () => ShatteredSeasCompat.Apply(_harmony, "Shattered Seas Small",
                ModCatalog.ShatteredSeasSmallGuid, "ShroudSmallPatcher.Patches+FloatingOriginManagerPatches"), patchFault);
            PatchHealth.Install("Scrambled Seas", () => ScrambledSeasCompat.Apply(_harmony), patchFault);
            PatchHealth.Install("Terra Incognita", () => TerraIncognitaCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Ship Shuffle", () => ShipShuffleCompat.Apply(_harmony), patchFault);
        }

        private void Awake()
        {
            Instance = this;
            LocalPlayerName = ResolveCurrentSlotPlayerName();
            LocalProfileGuid = CoopIdentity.Load(CoopConfigSubDir).ToString("N");

            Players = new PlayerSync(SessionClock)
            {
                InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value,
                SnapshotHz = Plugin.Cfg.SnapshotHz.Value,
            };

            Authority = new CoopSessionContext();
            Dice = new DiceSync(SessionClock, SessionRegistry);
            Knockdown = new PlayerKnockdown();
            ItemCatch = new ItemCatchSync();
            PlayerSounds = new PlayerActionSoundSync();
            Sit = new PlayerSit();
            Voice = new VoiceSync(Players);
            Bookmarks = new HostBookmarks(m => Plugin.Logger?.LogWarning(m));
            Bookmarks.Load(BookmarksPath);
            Reconnect = new AutoReconnectController();
#if !THUNDERSTORE
            UpdateChecker.StartIfEnabled(Plugin.Cfg.CheckForUpdates.Value, Plugin.Version);
#endif

            Boats = new BoatSync(SessionClock, SessionRegistry)
            {
                InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value,
                SnapshotHz = Plugin.Cfg.SnapshotHz.Value,
                // Lets the first (potentially huge) boat correction carry us instead of dropping us
                // through the deck. Sync layers stay decoupled: BoatSync asks, it doesn't reach in.
                //
                // The RESOLVING variant, not the plain LocalPlayerBody property: BoatSync asks on the
                // very first engage frame, which on a fresh join happens before the pose sender
                // has ever run, so the property would still be reading a null embarker and the carry
                // would no-op on exactly the one frame it exists for. Body, not LocalPlayer — the
                // latter can be the camera transform.
                LocalPlayerProvider = () => Players.ResolveLocalPlayerBodyNow(),
                LocalBoatProvider = () => Players.LocalBoat,
                ResolveLocalBoatProvider = () => Players.ResolveLocalBoatNow(),
            };

            NpcBoats = new NpcBoatSync(SessionClock);
            Env = new EnvironmentSync(SessionClock);
            CrestWater = new CrestWaterSync(SessionClock);
            Env.Crest = CrestWater;
            Controls = new ControlsSync(SessionClock) { InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value };
            new BoatAuthority();
            Anchor = new AnchorSync(SessionClock);
            Mooring = new MooringSync(SessionClock);
            Damage = new BoatDamageSync(SessionClock);
            Lights = new LightSync(SessionClock);
            Items = new ItemSync(SessionClock, SessionRegistry) { InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value };
            Charts = new ChartSync(SessionClock);
            Dirt = new DirtSync();
            Interactions = new InteractionSync(SessionClock);
            WindTotem = new WindTotemSync(SessionClock);
            HouseDoors = new HouseDoorSync();
            Teleport = new BoatTeleport(Players)
            {
                Done = (ok, text) =>
                {
                    if (_menuUI != null)
                    {
                        _menuUI.Status = text;
                        if (ok) _menuUI.Visible = false;
                    }
                    if (!ok && !CoopMenuOpen && !string.IsNullOrEmpty(text))
                        ShowToast(text, 4f);
                },
            };
            Shop = new ShopSync();
            Forage = new ForageSync();
            Belts = new PlayerBelt(Players);
            Storms = new WeatherStormSync(SessionClock);
            Sleep = new SleepSync();
            Missions = new MissionSync();
            Wallet = new WalletSync();
            Markets = new MarketSync();
            FinancedCargo = new FinancedCargoSync();
            Offices = new OfficeStateSync();
            Shipyard = new ShipyardSync();
            Shipyard.Dispatch = OnGameMessage;
            Shipyard.RebuildHull = id => { ShipyardSync.ReleaseControls(id); Controls.InvalidateHull(id); Anchor.InvalidateHull(id); Mooring.InvalidateHull(id); Damage.InvalidateHull(id); Interactions.InvalidateHull(id); Dice.InvalidateHull(id); SailCustomizationCompat.OnRemoteHullRebuild(); WorldAudioOcclusion.Clear(); };
            SaveTransfer = new SaveTransferSync() { CoopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot };
            SaveTransfer.OnSendCompleted += doneNetId => Net?.SetMemberState(doneNetId, MemberJoinState.LoadingWorld);
            SaveTransfer.OnSendFailed += failedNetId =>
            {
                Pause.Release(failedNetId);
                Net?.SetMemberState(failedNetId, MemberJoinState.Failed);
            };
            // Two facts, not one: the loaded world is a host's copy whenever the load finished, and
            // the guest is in that host's session only if the session outlived the load.
            SaveTransfer.OnSaveLoaded += current =>
            {
                _loadedHostWorldToken = SaveTransfer.LastLoadedWorldToken ?? "";
                _loadedHostTarget = _activeJoinTarget ?? _sessionJoinTarget ?? _loadedHostTarget;
                _inHostWorldCopy = true;
                _loadedHostWorldProfileSlot = LocalInstanceSlot.CurrentSlot;
                _clientCoopWorldLoaded = current;
                if (current)
                {
                    _hasSessionLostRealtime = false;
                    SailwindCoop.ModApi.ModApiRuntime.OnP2PClientJoined();
                }
                else
                {
                    MarkHostWorldDisconnected();
                }
            };
            SaveTransfer.OnFastResumeCompleted = HandleFastResumeCompleted;
            SaveTransfer.OnFastReconnectFallbackRequired = HandleFastReconnectFallbackRequired;
            SaveTransfer.CanCompleteFastResume = () => _fastReconnectInFlight && _activeJoinTarget != null && CanFastReconnectTo(_activeJoinTarget);
            Mods = new ModSync()
            {
                // Stream the host's world (or issue an instant in-place resume token match) once the
                // client answered the mod check.
                HostProceed = (peer, netId) => HandleHostProceed(peer, netId),
                ClientLeave = reason => DisconnectSession(reason),
                NeedsAttention = () =>
                {
                    Reconnect?.Cancel();
                    if (_menuUI != null) _menuUI.Visible = true;
                },
            };
            Pause = new JoinPause();
            HostPause = new HostPauseSync();
            Pause.Changed += () =>
            {
                // Dedicated leaders can settle their own bubble, not pause the entire server.
                if (CoopNet.IsP2PHost(Net))
                    Net.Broadcast(CaptureWorldPause(), LiteNetLib.DeliveryMethod.ReliableOrdered);
            };
            EmbeddedHost = new EmbeddedHostController();
            Dedicated = new DedicatedClientSession(Authority, Boats, CrestWater, SessionClock)
            {
                OnGameMessage = DispatchDedicatedMessage,
                OnWorldLoadRequested = StartDedicatedWorldLoad,
                OnInPlaceReconnectCompleted = HandleDedicatedInPlaceReconnectCompleted,
                OnDisconnected = HandleDedicatedDisconnected,
                OnJoinFinished = HandleDedicatedJoinFinished,
                OnModManifestReceived = manifest =>
                {
                    string hostLabel = !string.IsNullOrWhiteSpace(JoinDestination)
                        ? JoinDestination
                        : (Dedicated != null ? (Dedicated.Host + ":" + Dedicated.Port) : "dedicated server");
#if EMBEDDED_OWNER_UNITY_QA
                    var qaClient = Dedicated;
                    long qaTicket = qaClient?.JoinTicket ?? 0L;
                    var qaIncomingPeer = qaClient?.PrivateQaIncomingManifestPeer;
                    var qaIncomingOffer = EmbeddedHost?.CapturePrivateUnityQaIncomingOffer(
                        qaClient, qaTicket, qaIncomingPeer, manifest);
#endif
                    Mods.OnDedicatedManifest(
                        manifest,
                        hostLabel,
                        () => Dedicated != null && Dedicated.IsConnected && Dedicated.State == DedicatedClientState.CheckingMods,
                        res => Dedicated?.Send(res, LiteNetLib.DeliveryMethod.ReliableOrdered)
#if !THUNDERSTORE
                        , req => Dedicated?.Send(req, LiteNetLib.DeliveryMethod.ReliableOrdered)
#endif
                    );
#if EMBEDDED_OWNER_UNITY_QA
                    if (Mods.TakeCleanDedicatedQaCompare() && ReferenceEquals(Dedicated, qaClient))
                        qaClient?.ObservePrivateQaCleanManifest(qaTicket, qaIncomingPeer, qaIncomingOffer);
#endif
                },
#if !THUNDERSTORE
                OnModFileChunkReceived = chunk => Mods.OnFileChunk(chunk),
                OnModFileEndReceived = end => Mods.OnFileEnd(end),
#endif
            };
            Dedicated.Bubbles.OnMemberDeparted = netId =>
            {
                Players?.RemoveRemote(netId);
                Belts?.PlayerLeft(netId);
                Voice?.OnPeerRemoved(netId);
                Items?.ClearRemoteActor(netId);
                Interactions?.ClearForceActor(netId);
                Anchor?.ClearRemoteActor(netId);
                Mooring?.ClearRemoteActor(netId);
                WindTotem?.ClearRemoteActor(netId);
                Wallet?.ClearRemoteActor(netId);
                BoatAuthority.Instance?.ClearActor(netId);
                CrewMusic.ClearRemoteActor(netId);
                ThrowingHooksCompat.ClearRemoteActor(netId);
                CustomPaintingsCompat.ClearRemoteActor(netId);
                LeopardCompat.ClearRemoteActor(netId);
                Charts?.RemoveActor(netId);
            };
            Dedicated.Bubbles.OnLeaderChanged = isLeader =>
            {
                Items?.OnBubbleAuthorityChanged(isLeader);
                if (!Dedicated.SupportsScopedItemStreams) WindTotem?.OnBubbleAuthorityChanged(isLeader);
                ThrowingHooksCompat.OnAuthorityChanged();
                ClimateCompat.OnAuthorityChanged();
                Storms?.ResetClientResync();
                BetterStovesCompat.OnAuthorityChanged();
                PostalExpansionCompat.OnAuthorityChanged();
                SailDamageCompat.OnAuthorityChanged();
                RandomEncountersCompat.OnAuthorityChanged();
                SeaLifeCompat.OnAuthorityChanged();
                RadioCompat.OnAuthorityChanged();
                FurstMateCompat.OnAuthorityChanged();
                ClotheslineCompat.OnAuthorityChanged();
                LeopardCompat.OnAuthorityChanged();
                VirtualCrewCompat.OnAuthorityChanged();
            };
            Dedicated.Bubbles.OnFollowerProducersLost = lost =>
            {
                if ((lost & ModFeatures.SeaLife) != 0) SeaLifeCompat.Reset();
                if ((lost & ModFeatures.RandomEncounters) != 0) RandomEncountersCompat.Reset();
                // BetterNpcBoats releases its bodies in OnLeaderNetIdChanged below.
            };
            Dedicated.Bubbles.OnLeaderNetIdChanged = _ =>
            {
                OriginCatchUp.ForgetHostOffset();
                Boats?.ResetRemotePoseReadiness();
                NpcBoats?.OnDedicatedAuthorityRouteChanged();
                BetterNpcBoatsCompat.Reset();
                if (!Authority.IsBubbleLeader)
                {
                    Storms?.ResetClientResync();
                    Controls?.ResetClientResync();
                    Anchor?.ResetClientResync();
                    Mooring?.ResetClientResync();
                    Damage?.ResetClientResync();
                }
            };
            Dedicated.OnCrewRosterUpdated += _ => Voice?.OnRosterChanged();
            Dedicated.OnEconomyAuthorityChanged += isAuthority =>
            {
                if (!isAuthority) EconomyOverhaulCompat.RevokeTraderFleetGrant();
                Markets?.OnEconomyAuthorityChanged(isAuthority);
                FinancedCargo?.OnEconomyAuthorityChanged(isAuthority);
                Offices?.OnEconomyAuthorityChanged(isAuthority);
                EconomicEventsCompat.OnAuthorityChanged(isAuthority);
            };

            // F3 — intercept the game's interaction layer so a client's clicks reach the host.
            _harmony = new Harmony(Plugin.Guid);
            // Both are otherwise silent: an unanswered request used to freeze its object for the session,
            // and an oversized snapshot used to fail every send.
            ItemStateGate.Expired = request =>
            {
                if (SessionGateway.IsBubbleMember() && Plugin.Logger.ShouldReport(ref _gateExpiries))
                    Plugin.Logger.LogWarning("[Coop] role=Client request #" + request + " got no host reply within " +
                        ItemStateGate.PendingTimeoutMs + " ms; host state is accepted again (occurrence #" + _gateExpiries + ")");
            };
            PeerExt.Oversized = (type, bytes) =>
            {
                if (Plugin.Logger.ShouldReport(ref _oversizedPackets))
                    Plugin.Logger.LogWarning("[Coop] role=" + PacketDiagnosticRole + " " + type + " is " + bytes +
                        " bytes, above one unreliable datagram; sent reliably (occurrence #" + _oversizedPackets + ")");
            };
            // One set per call: a game update that removes a type faults only the set that names it.
            // Domain names match the ones each set reports itself.
            System.Action<string> patchFault = text => Plugin.Logger.LogError("[Coop] role=initializing " + text);
            PatchHealth.Install("Input origin", () => InputScopePatches.Apply(_harmony), patchFault, required: true);
            PatchHealth.Install("Special item visuals", () => ItemInstrumentPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Charts", () => ChartPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Dirt textures", () => DirtPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Shipyard refit", () => ShipyardRefitPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Wind orb carry", () => OrbCarryPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("House doors", () => HouseDoorPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Instrument poses", () => InstrumentPosePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Anchor", () => AnchorPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Interactions", () => InteractionPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Mooring", () => MooringPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Mooring Line Fix", () => MooringLineFixCompat.Install(_harmony), patchFault);
            PatchHealth.Install("NANDCommand", () => NandCommandCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Dizzy.Clothesline", () => ClotheslineCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Better Ports", BetterPortsDockSync.Init, patchFault);
            PatchHealth.Install("Damage", () => BoatDamagePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Lights", () => LightPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Item registry", () => ShipItemRegistry.Apply(_harmony), patchFault);
            PatchHealth.Install("Items", () => ItemPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Item results", () => ItemOperationPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Native consumption", () => NativeConsumptionPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Item simulation", () => ItemSimulationPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Shop", () => ShopPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Markets", () => MarketPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Forage", () => ForagePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Save", () => SavePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Guest world load", () => SavePatches.ApplyStagedLoad(_harmony), patchFault);
            PatchHealth.Install("Save recovery", () => SavePatches.ApplyRecovery(_harmony), patchFault);
            PatchHealth.Install("Starter sets", () => StarterSetCatalog.Apply(_harmony), patchFault);
            PatchHealth.Install("Dice save lifecycle", () => DiceSavePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Sleep", () => SleepPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Needs FPS", () => NeedsFrameRatePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Player sounds", () => PlayerSoundPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Player sit", () => PlayerSitPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Crew music", () => CrewMusic.Apply(_harmony), patchFault);
            PatchHealth.Install("HooksHangMore", () => { HooksHangMoreCompat.Init(); HooksHangMoreCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("Sail Damage", () => { SailDamageCompat.Init(); SailDamageCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("FurstMate", () => { FurstMateCompat.Init(); FurstMateCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("Postal Expansion", () => { PostalExpansionCompat.Init(); PostalExpansionCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("FreeCam", () => { FreeCamCompat.Init(); }, patchFault);
            PatchHealth.Install("KemyFurniture", () => { KemyFurnitureCompat.Init(); KemyFurnitureCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("BetterTables", () => { BetterTablesCompat.Init(); BetterTablesCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("RadRefinements", () => { RadRefinementsCompat.Init(); RadRefinementsCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("Vittles", () => VittlesCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Better Stoves oven doors", () => BetterStovesDoorCompat.Install(_harmony), patchFault);
            PatchHealth.Install("BetterStoves", () => { BetterStovesCompat.Init(); BetterStovesCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("BoatColors", () => { BoatColorsCompat.Init(); BoatColorsCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("TentandPlank", () => { TentandPlankCompat.Init(); TentandPlankCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("SailorsKeepsakes", () => { SailorsKeepsakesCompat.Init(); SailorsKeepsakesCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("Better Fishing", () => BetterFishingCompat.Init(_harmony), patchFault);
            PatchHealth.Install("PowerfulOar", () => PowerfulOarCompat.Init(_harmony), patchFault);
            PatchHealth.Install("Better Storm", () => Storms.InstallPatches(_harmony), patchFault);
            PatchHealth.Install("Climate", () => Storms.InstallClimatePatches(_harmony), patchFault);
            PatchHealth.Install("Alarm Clock", () => AlarmClockCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Economic Events", () => EconomicEventsCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Dedicated cargo trade book", () => AuthoritativeCargoTradePatches.Install(_harmony), patchFault);
            PatchHealth.Install("Better Trade Book", () => BetterTradeBookCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Virtual Crew", () => VirtualCrewCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Throwing Hooks", () => ThrowingHooksCompat.Init(_harmony), patchFault);
            PatchHealth.Install("Sail Customization", SailCustomizationCompat.Init, patchFault);
            PatchHealth.Install("Hanging Hammocks", () => HangingHammocksCompat.Install(_harmony), patchFault);
            PatchHealth.Install("PlayerHome", () => { PlayerHomeCompat.Init(); PlayerHomeCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("BetterNpcBoats", () => { BetterNpcBoatsCompat.Init(); BetterNpcBoatsCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("RandomEncounters", () => { RandomEncountersCompat.Init(); RandomEncountersCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("Sea Life", () => SeaLifeCompat.Install(_harmony), patchFault);
            PatchHealth.Install("HelmVR", () => HelmVRCompat.Install(_harmony), patchFault);
            PatchHealth.Install("HMS Leopard", () => { LeopardCompat.Init(); LeopardCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("Sailwind Radio", () => RadioCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Custom Paintings", () => CustomPaintingsCompat.Install(_harmony), patchFault);
            PatchHealth.Install("New Beginnings", NewBeginningsCompat.Install, patchFault);
            PatchHealth.Install("Voyage Recorder", () => VoyageRecorderCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Recovery", () => RecoveryPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Missions", () => MissionPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Mission Rework", () => MissionReworkCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Shipyard", () => ShipyardPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("NpcBoat", () => NpcBoatPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("BoatActivity", () => BoatActivityPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Wind sound", () => WindSoundPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Origin catch-up", () => OriginCatchUp.Apply(_harmony), patchFault);
            PatchHealth.Install("Crest wave inputs", () => CrestWaterSync.Apply(_harmony), patchFault);
            PatchHealth.Install("Game menu", () => GameMenuUI.Apply(_harmony), patchFault);
            PatchHealth.Install("Escape menu clock", () => GameMenuPause.Apply(_harmony), patchFault, required: true);
            PatchHealth.Install("Pause sun clock", () => EnvironmentSync.PatchSun(_harmony), patchFault);

            PatchGuard.Run(() => {
                var signatures = InteractionActionCatalog.Inspect(typeof(GoPointerButton).Assembly);
                var actions = ItemActionCatalog.Inspect(typeof(ShipItem).Assembly);
                PatchHealth.Report("Input signatures", signatures);
                PatchHealth.Report("Item actions", actions);
                Plugin.Logger.LogInfo("[Coop] Input signatures: " + signatures.Detail);
                Plugin.Logger.LogInfo("[Coop] Item action coverage: " + actions.Detail);
            }, e => {
                PatchHealth.Set("Input signatures", PatchHealthState.Failed, e.Message);
                PatchHealth.Set("Item actions", PatchHealthState.Failed, "catalog inspection failed");
                Plugin.Logger.LogWarning("[Coop] role=initializing action catalog: " + e);
            });

            _notifications = new CoopNotifications();

            // Re-broadcast our own selection to the other side whenever it changes locally.
            AvatarCatalog.OnSelectionChanged += _ =>
            {
                Players?.OnLocalSelectionChanged();
                if (IsDedicatedPlaying)
                {
                    string wire = AvatarCatalog.WireSelection(LocalProfileGuid, LocalPlayerName) ?? "";
                    Dedicated.Send(new AvatarChangeMsg { NetId = Dedicated.AssignedNetId, BundleFile = wire }, LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
            };

            _overlay = new DebugOverlay(SessionClock, SessionRegistry);
            // Always created (lightweight). Availability is gated live by EnableDebugPanel so it can be
            // toggled in-game (e.g. via BepInEx.ConfigurationManager) without a restart.
            _debugPanel = new DebugPanel(SessionClock);
            _avatarUI = new AvatarSelectUI(AvatarCatalog.CurrentSelection, Players.ResolveLocalPreview, CloseAvatarMenu);
            _menuUI = new CoopMenuUI(this);
            _gameMenu = new GameMenuUI(this, _menuUI);
            _menuUI.PageOpen = () => _gameMenu.Open;

            BuildSteps(includeOptionalMods: true);
            gameObject.AddComponent<LocalAvatarUpdater>().Owner = this;
            gameObject.AddComponent<AvatarSnapshotSender>().Owner = this;
            StartCoroutine(AfterPhysicsSteps());
        }

        private CoopLog.Repeat _afterPhysicsFailures;
        private CoopLog.Repeat _forceFailures;
        private CoopLog.Repeat _throwingHookFailures;
        private CoopLog.Repeat _heldProbeFailures;

        private void FixedUpdate()
        {
            if (!IsMultiplayerConnected || ClientAwaitingWorldSync) return;
            try { Items?.TickHeldProbeFixed(); }
            catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Syncing held item probe failed", e, ref _heldProbeFailures); }
            try { Interactions?.ApplyForces(Time.fixedDeltaTime); }
            catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Applying guest deck forces failed", e, ref _forceFailures); }
            try { ThrowingHooksCompat.HostFixedUpdate(); }
            catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Applying throwing hook forces failed", e, ref _throwingHookFailures); }
            if (IsDedicatedPlaying)
                Dedicated?.TickFixed(Time.fixedDeltaTime);
        }

        /// <summary>Runs after every physics step: a client's kinematic boat bodies lose the velocity
        /// <see cref="BoatSync"/> gave them in each step, and the game reads it until the next one.</summary>
        private System.Collections.IEnumerator AfterPhysicsSteps()
        {
            var wait = new WaitForFixedUpdate();
            while (true)
            {
                yield return wait;
                if (ClientAwaitingWorldSync) continue;
                try { Boats?.AfterPhysicsStep(); }
                catch (System.Exception e)
                {
                    Plugin.Logger.ReportError("[Coop] Boat motion after the physics step failed", e,
                                              ref _afterPhysicsFailures);
                }
            }
        }

        /// <summary>One isolated step of the per-frame sync pipeline. Delegates are built once in
        /// <see cref="BuildSteps"/>, so running them allocates nothing.</summary>
        private sealed class SyncStep
        {
            public readonly string Name;
            public readonly System.Action Run;
            public CoopLog.Repeat Failures;

            public SyncStep(string name, System.Action run) { Name = name; Run = run; }
        }

        private SyncStep[] _steps;
        private float _dt;
        // While the host's world stands still after a teleport or a recovery, the streams whose
        // host tick only counts time to the next send keep counting, so their state goes out
        // inside the hold. Damage is not one of them: its tick also animates the pumps.
        private float SendDt => Pause.Settling ? Time.unscaledDeltaTime : _dt;

        private void TickHostPause()
        {
            bool leader = IsDedicatedPlaying && Authority?.HasBubbleAssignment == true && Authority.IsBubbleLeader;
            if (IsDedicatedPlaying)
            {
                // A control lock alone does not stop Unity advancing a leader's rigidbodies.
                // Reuse the same clock as recovery so overlapping holds restore the scale once.
                bool manual = leader && (HostPause.Reasons & WorldPauseReason.Manual) != 0;
                if (Pause.Manual != manual) Pause.SetManual(manual);
            }
            HostPause.Tick(leader && Pause.Active);
        }

        private float _rosterTimer;
        private CoopNotifications _notifications;
        private int _avatarEscapeFrame = -1;
        private CoopLog.Repeat _menuFailures;
        private CoopLog.Repeat _gameMenuFailures;
        private CoopLog.Repeat _idleCleanupFailures;
        private CoopLog.Repeat _teleportFailures;
        private CoopLog.Repeat _paintingsIdleFailures;
        private CoopLog.Repeat _pollFailures;

        /// <summary>
        /// The per-frame pipeline, in the one order that works: boat/environment/control state settles
        /// before player application, since players are children of the boat and must land on an
        /// already-updated deck. Adding a subsystem in the wrong position makes it read a stale
        /// boat/player pose for one frame.
        ///
        /// Each step is invoked behind its own try/catch. The mod patches and drives a live game, so a
        /// single subsystem hitting a destroyed object must degrade to "that subsystem is broken" and
        /// not "every subsystem after it stopped running this frame" — which is what a bare list of
        /// calls did, with remote avatars failing most visibly.
        /// </summary>
        private void BuildSteps(bool includeOptionalMods)
        {
            var steps = new System.Collections.Generic.List<SyncStep>(42)
            {
                // Touches no game object: file chunks for a joining client and the download watchdog.
                new SyncStep("SaveTransfer.TickSend", () => SaveTransfer?.TickSend()),
                new SyncStep("Mods.Tick", () => Mods.Tick()),
                new SyncStep("Pause.Tick", () => Pause.Tick()),
                // PollEvents has already applied the latest pause and environment packets.
                // Update the lock before boats consume the pause edge, even on a zero-dt frame.
                new SyncStep("HostPause.Tick", TickHostPause),
                new SyncStep("Shipyard.Tick", () => Shipyard.Tick(_dt)),
                // After a teleport the host's world stands still, yet the boat's new place must go out.
                new SyncStep("Boats.Tick", () => Boats.Tick(SendDt)),
                new SyncStep("Boats.ApplyRemote", () => Boats.ApplyRemote()),
                // Сразу за лодкой игрока: AI-корабли ни к кому не приаттачены, но должны встать до
                // применения поз игроков — иначе столкновение с ними читается по вчерашней позе.
                new SyncStep("NpcBoats.TickHost", () => NpcBoats.TickHost()),
                new SyncStep("NpcBoats.ApplyRemote", () => NpcBoats.ApplyRemote()),
                // Local settle revisions are not comparable to the server's pause sequence.
                new SyncStep("Env.Tick", () => Env.Tick(_dt, IsDedicatedPlaying ? HostPause.Revision : Pause.Revision)),
            };
            if (includeOptionalMods && EconomicEventsCompat.Ready) steps.Add(new SyncStep("EconomicEvents.Tick", EconomicEventsCompat.Tick));
            if (includeOptionalMods && VirtualCrewCompat.IsInstalled) steps.Add(new SyncStep("VirtualCrew.Tick", VirtualCrewCompat.Tick));
            steps.Add(new SyncStep("CrestWater.TickHost", () =>
            {
                if (IsDedicatedWorldContext)
                {
                    if (IsDedicatedPlaying && Authority?.HasBubbleAssignment == true && Authority.IsBubbleLeader)
                        CrestWater.TickHost((msg, m) => Dedicated?.Send(msg, m));
                }
                else if (Net?.Role == Role.Host)
                    CrestWater.TickHost(Net.State == LinkState.Connected ? Net.Broadcast : null);
            }));
            // Замер воды нужен только для WaterDump (Debug-панель) в активной сессии.
            steps.Add(new SyncStep("CrestWater.TickProbe", () =>
            {
                if (!IsMultiplayerConnected || !GameState.playing || !Plugin.Cfg.EnableDebugPanel.Value) return;
                Transform t = Players.LocalBoat != null ? Players.LocalBoat : Players.ResolveLocalPlayerBodyNow();
                if (t != null) CrestWater.TickProbe(t.position);
            }));
            // Straight after Env.Tick: that is what advances WaveClock, and Crest reads the
            // provider in LateUpdate, so the value it sees is always this frame's.
            steps.Add(new SyncStep("Storms.Tick", () => Storms.Tick(_dt)));
            steps.Add(new SyncStep("Sleep.Tick", () => Sleep.Tick(Time.unscaledDeltaTime)));
            steps.Add(new SyncStep("Missions.Tick", () => Missions.Tick(_dt)));
            steps.Add(new SyncStep("Wallet.Tick", () => Wallet.Tick()));
            steps.Add(new SyncStep("Markets.Tick", () => Markets.Tick()));
            steps.Add(new SyncStep("FinancedCargo.Tick", () => FinancedCargo.Tick()));
            steps.Add(new SyncStep("Offices.Tick", () => Offices.Tick()));
            steps.Add(new SyncStep("Controls.Tick", () => Controls.Tick(SendDt)));
            steps.Add(new SyncStep("Controls.ApplyClient", () => Controls.ApplyClient(_dt)));
            // Held items, anchors, lines and orbs read the carrier's correction for this frame.
            steps.Add(new SyncStep("Players.ApplyRemotes", () => Players.ApplyRemotes()));
            steps.Add(new SyncStep("Charts.TickCursors", () => Charts.TickCursors(Time.unscaledDeltaTime)));
            steps.Add(new SyncStep("Voice.Tick", () => Voice.Tick(AllowVoiceKeybinds())));
            steps.Add(new SyncStep("Anchor.Tick", () => Anchor.Tick(SendDt)));
            steps.Add(new SyncStep("Anchor.ApplyRemote", () => Anchor.ApplyRemote()));
            steps.Add(new SyncStep("Mooring.Tick", () => Mooring.Tick(SendDt)));
            steps.Add(new SyncStep("Damage.Tick", () => Damage.Tick(_dt)));
            steps.Add(new SyncStep("Lights.Tick", () => Lights.Tick(_dt)));
            steps.Add(new SyncStep("Items.Tick", () => Items.Tick(_dt)));
            steps.Add(new SyncStep("Items.ApplyRemote", () => Items.ApplyRemote()));
            steps.Add(new SyncStep("Items.ApplyRemoteInstruments", () => Items.ApplyRemoteInstruments()));
            if (includeOptionalMods && CrewMusic.SyncEnabled) steps.Add(new SyncStep("CrewMusic.Tick", CrewMusic.Tick));
            if (includeOptionalMods && HooksHangMoreCompat.SyncEnabled) steps.Add(new SyncStep("HooksHangMore.Tick", HooksHangMoreCompat.Tick));
            if (includeOptionalMods && SailDamageCompat.SyncEnabled) steps.Add(new SyncStep("SailDamage.Tick", SailDamageCompat.Tick));
            if (includeOptionalMods && FurstMateCompat.SyncEnabled) steps.Add(new SyncStep("FurstMate.Tick", FurstMateCompat.Tick));
            if (includeOptionalMods && BetterStovesCompat.SyncEnabled) steps.Add(new SyncStep("BetterStoves.Tick", () => BetterStovesCompat.Tick(_dt)));
            if (includeOptionalMods && VittlesCompat.Ready) steps.Add(new SyncStep("Vittles.Tick", () => VittlesCompat.Tick(_dt)));
            if (includeOptionalMods && BetterPortsDockSync.Ready) steps.Add(new SyncStep("BetterPortsDock.Tick", BetterPortsDockSync.Tick));
            if (includeOptionalMods && ClotheslineCompat.Ready) steps.Add(new SyncStep("Clothesline.Tick", ClotheslineCompat.Tick));
            if (includeOptionalMods && TentandPlankCompat.SyncEnabled) steps.Add(new SyncStep("TentandPlank.Tick", TentandPlankCompat.Tick));
            if (includeOptionalMods && ThrowingHooksCompat.Ready) steps.Add(new SyncStep("ThrowingHooks.Tick", ThrowingHooksCompat.Tick));
            if (includeOptionalMods && SailCustomizationCompat.Ready) steps.Add(new SyncStep("SailCustomization.Tick", SailCustomizationCompat.Tick));
            if (includeOptionalMods && BoatColorsCompat.SyncEnabled) steps.Add(new SyncStep("BoatColors.Tick", BoatColorsCompat.Tick));
            if (includeOptionalMods && SailorsKeepsakesCompat.SyncEnabled) steps.Add(new SyncStep("SailorsKeepsakes.Tick", SailorsKeepsakesCompat.Tick));
            if (includeOptionalMods && RadioCompat.Ready) steps.Add(new SyncStep("Radio.Tick", () => RadioCompat.Tick(_dt)));
            if (includeOptionalMods && CustomPaintingsCompat.Ready) steps.Add(new SyncStep("CustomPaintings.Tick", CustomPaintingsCompat.Tick));
            if (includeOptionalMods && NewBeginningsCompat.Ready) steps.Add(new SyncStep("NewBeginnings.Tick", NewBeginningsCompat.Tick));
            if (includeOptionalMods && PlayerHomeCompat.SyncEnabled) steps.Add(new SyncStep("PlayerHome.Tick", PlayerHomeCompat.Tick));
            if (includeOptionalMods && BetterNpcBoatsCompat.SyncEnabled) steps.Add(new SyncStep("BetterNpcBoats.Tick", () => BetterNpcBoatsCompat.Tick(_dt)));
            if (includeOptionalMods && RandomEncountersCompat.SyncEnabled) steps.Add(new SyncStep("RandomEncounters.Tick", RandomEncountersCompat.Tick));
            if (includeOptionalMods && SeaLifeCompat.Enabled) steps.Add(new SyncStep("SeaLife.Tick", SeaLifeCompat.Tick));
            steps.Add(new SyncStep("ModApi.Tick", () => SailwindCoop.ModApi.ModApiRuntime.Tick(_dt)));
            steps.Add(new SyncStep("Charts.Tick", () => Charts.Tick(_dt)));
            steps.Add(new SyncStep("Dirt.Tick", () => Dirt.Tick(_dt)));
            steps.Add(new SyncStep("WindTotem.Tick", () => WindTotem.Tick(_dt)));
            steps.Add(new SyncStep("HouseDoors.Tick", () => HouseDoors.Tick(_dt)));
            steps.Add(new SyncStep("Interactions.Tick", () => Interactions.Tick(_dt)));
            // Teleport and knockdown settle before the local pose is sent in LateUpdate.
            steps.Add(new SyncStep("Teleport.Tick", () => Teleport.Tick()));
            steps.Add(new SyncStep("ItemCatch.Tick", () => ItemCatch.Tick()));
            steps.Add(new SyncStep("Knockdown.Tick", () => Knockdown.Tick()));
            steps.Add(new SyncStep("Sit.Tick", () => Sit.Tick()));
            steps.Add(new SyncStep("PlayerSounds.Tick", () => PlayerSounds.Tick()));
            // After the avatars are placed: the belt copies hang at their hips.
            steps.Add(new SyncStep("Belts.Tick", () => Belts.Tick(_dt)));
            steps.Add(new SyncStep("Dice.Tick", () => Dice.Tick()));
            _steps = steps.ToArray();
        }

        private void Update()
        {
            // Both of these can fail every single frame (a null _menuUI or Net after a failed Awake), so
            // they are throttled like every other repeating site — an unthrottled per-frame stack trace
            // is the sustained disk I/O this containment exists to avoid.
            try
            {
                CoopKeybinds.Tick();
                bool allowMenuKey = !_returningToMainMenu && !CoopKeybinds.IsCaptureSuppressing &&
                    ((!CoopKeybinds.SuppressGameplayInput && !MenuTypingText) ||
                     IsFunctionKey(Plugin.Cfg.MenuKey.Value) ||
                     CoopMenuOpen);
                if (AvatarMenuOpen && Input.GetKeyDown(KeyCode.Escape))
                {
                    _avatarEscapeFrame = Time.frameCount;
                    _avatarUI.HandleEscapeKey();
                }
                else if (allowMenuKey && Input.GetKeyDown(Plugin.Cfg.MenuKey.Value))
                    _menuUI.Toggle();
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Menu toggle failed", e, ref _menuFailures);
            }

            try { AvatarCatalog.Tick(Time.unscaledTime); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Avatar catalog tick failed", e, ref _avatarFailures);
            }

            try { _gameMenu?.Tick(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Game menu failed", e, ref _gameMenuFailures);
            }

            // Do not accept new Classic mutations between end-of-frame save commit
            // and teardown, or process a loopback disconnect as connection loss
            // after the Embedded close. Still poll normally if the save fails.
            if (_mainMenuExitCommitted || MainMenuNativeSaveCommitted) return;

            if (!GameState.playing && !GameState.currentlyLoading && SaveLoadManager.instance != null)
            {
                try { DynamicBoatCloneManager.CaptureAllVanillaStockRigsIfNeeded(); } catch { }
            }

            EconomyOverhaulCompat.TickTraderFleet();

            try
            {
                TickJoinFlow();
                if (Mods?.HasDedicatedLocalModToast == true && IsDedicatedPlaying && Dedicated.IsConnected && PlayingCoop && _notifications != null)
                {
                    var key = Plugin.Cfg.MenuKey.Value;
                    string menu = key == KeyCode.None ? "Open Co-op" : "Press " + CoopKeybinds.FormatKey(key);
                    string toast = Mods?.TakeDedicatedLocalModToast(true, menu);
                    if (!string.IsNullOrEmpty(toast)) ShowToast(toast, 8f);
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Join flow failed", e, ref _joinFlowFailures);
            }

            try
            {
                bool emotesAllowed = EmoteWheelAllowed();
                EmoteId picked = _emoteWheel.Update(Plugin.Cfg.EmoteKey.Value, emotesAllowed);
                if (picked == EmoteId.DiceTable) Dice.Input.BeginPlacement();
                else if (picked == EmoteId.Sit) Sit.Toggle();
                else if (picked == EmoteId.Lean) Sit.ToggleLean();
                else if (picked != EmoteId.None) Players.StartEmote(picked);

                // Подсказка о колесе — один раз за всё время, в первой сессии, где колесо доступно.
                if (emotesAllowed && Plugin.Cfg.EmoteKey.Value != KeyCode.None && !Plugin.Cfg.EmoteHintShown.Value && _notifications != null)
                {
                    _notifications.Add("Hold " + CoopKeybinds.FormatKey(Plugin.Cfg.EmoteKey.Value) + " to open the gesture wheel", 10f);
                    Plugin.Cfg.EmoteHintShown.Value = true;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Emote wheel failed", e, ref _emoteFailures);
            }

            try
            {
                bool handAllowed = EmoteWheelAllowed() && !_emoteWheel.IsOpen && Players.RemoteCount > 0 &&
                                   (!Wallet.Shared || (IsDedicatedPlaying && Dedicated?.LatestCrewRoster?.CrewMode == 0));
                _moneyHand.Update(Plugin.Cfg.GiveKey.Value, handAllowed, Wallet, Players);
                if (handAllowed && !Wallet.Shared && WalletSync.Ready && Plugin.Cfg.GiveKey.Value != KeyCode.None && !Plugin.Cfg.GiveHintShown.Value && _notifications != null)
                {
                    _notifications.Add("Look at a crewmate next to you and hold " + CoopKeybinds.FormatKey(Plugin.Cfg.GiveKey.Value) + " to hand them money", 10f);
                    Plugin.Cfg.GiveHintShown.Value = true;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Money hand failed", e, ref _moneyHandFailures);
            }

            try { TickSteamJoin(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Steam join request failed", e, ref _steamJoinFailures);
            }

            Sync.AvatarBodyEffects.RestoreAllEyePoses();

            try
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    Items.BeginReceiveBatch();
                    try
                    {
                        SteamLink.Tick();
                        EmbeddedHost?.TickRealtime();
                        Dedicated?.PollAndTick(Time.unscaledDeltaTime);
                    }
                    finally { Items.EndReceiveBatch(); }
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Session poll failed", e, ref _pollFailures);
            }

            // The search of the local network (and unicast ping of bookmarked remote servers) runs while the join screen is open.
            try
            {
                bool wanted = _menuUI != null && _menuUI.WantsLanSearch;
                if (wanted)
                    RefreshWatchedServerEndpoints(Time.realtimeSinceStartup);
                LanSearch.Tick(wanted, Time.realtimeSinceStartup, wanted ? _menuUI.SearchPort : 0, Plugin.Cfg.Port.Value, DefaultPort, Plugin.Cfg.LastJoinPort.Value);
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] LAN search failed", e, ref _lanSearchFailures);
            }

            // Connection lost in the host's world: save the guest profile while that world is loaded.
            bool dedicatedActive = Dedicated != null && Dedicated.IsActive;
            if (_clientCoopWorldLoaded && TryGetClassicClient(out var lostClassic) && lostClassic.State != LinkState.Connected)
            {
                MarkHostWorldDisconnected();
                SaveClientProfileBeforeStop("connection lost");
                _clientCoopWorldLoaded = false;
            }

            try { EndLostSession(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Closing a lost session failed", e, ref _joinFlowFailures);
            }

            if (!dedicatedActive && ClassicTransportIdle && Reconnect?.Active != true && !_clientCoopWorldLoaded)
            {
                if (_linkHealth.Issue != LinkIssueKind.None) _linkHealth.Reset();
                if (HostPause != null && HostPause.HasPendingRestore)
                {
                    try { HostPause.TickPendingRestore(); }
                    catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Restoring idle player control failed", e, ref _idleCleanupFailures); }
                }
                if (Sleep != null && Sleep.HasPendingCleanup)
                {
                    try { Sleep.TickPendingCleanup(); }
                    catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Cleaning up idle sleep state failed", e, ref _idleCleanupFailures); }
                }
                if (CanTickSoloScene)
                {
                    if (Teleport != null)
                    {
                        try { Teleport.Tick(); }
                        catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Solo boat teleport tick failed", e, ref _teleportFailures); }
                    }
                    if (PlayerSounds != null)
                    {
                        try { PlayerSounds.Tick(); }
                        catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Solo player action visual tick failed", e, ref _idleCleanupFailures); }
                    }
                    try { SailwindCoop.ModApi.ModApiRuntime.Tick(Time.unscaledDeltaTime); }
                    catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Solo ModApi tick failed", e, ref _idleCleanupFailures); }
                }
                if (CustomPaintingsCompat.Ready && CanTickSoloScene)
                {
                    try { CustomPaintingsCompat.TickIdle(); }
                    catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Idle custom paintings tick failed", e, ref _paintingsIdleFailures); }
                }
                Voice?.TickIdlePreview(AllowVoiceKeybinds());
                return;
            }

            if (!HasDedicatedSceneOrTransition && CoopNet.IsP2PHost(Net))
            {
                _rosterTimer += Time.unscaledDeltaTime;
                if (_rosterTimer >= 2f)
                {
                    _rosterTimer = 0f;
                    Net.BroadcastRosterIfChanged(Players.LocalBoatIndex);
                }
            }

            bool dedicatedLinkActive = SessionGateway.IsDedicatedPlaying && Dedicated != null && Dedicated.IsConnected;
            bool loadingOrPaused = LinkWarningsSuspended;
            if (dedicatedLinkActive)
            {
                _linkPeerLabel = "server";
                double rttMs = SessionClock.HasSample ? SessionClock.RttMs : -1.0;
                _linkHealth.AdvanceDedicated(Time.realtimeSinceStartup, true, rttMs, Dedicated.SilenceMs,
                    loadingOrPaused, _linkPeerLabel, Dedicated.LinkProbeStatus);
            }
            else if (!HasDedicatedSceneOrTransition && Net is CoopNet classic && classic.Role != Role.None)
            {
                bool linkActive = classic.State == LinkState.Connected &&
                    (classic.Role == Role.Client ? ClientJoined : classic.ReadyPeerCount > 0);
                double rttMs = classic.WorstRttMs;
                float silenceMs = classic.WorstSilenceMs(out _linkPeerLabel);
                classic.SampleTrafficStats(out long sentPkts, out long lostPkts, out int peerSetKey);
                _linkHealth.Advance(Time.realtimeSinceStartup, linkActive, rttMs, silenceMs,
                    sentPkts, lostPkts, loadingOrPaused, _linkPeerLabel, peerSetKey);
            }
            else
            {
                _linkPeerLabel = "";
                // Suspend evidence while no route can be sampled, preserving the per-session toast cooldown.
                _linkHealth.AdvanceDedicated(Time.realtimeSinceStartup, false, 0, 0, loadingOrPaused,
                    _linkPeerLabel, default);
            }
            if (_linkHealth.TryTakeToast(out string linkToast) && Plugin.Cfg.ConnectionIndicator.Value)
                _notifications?.Add(linkToast, 4f);

            // BuildSteps runs at the end of Awake; if anything before it threw, the pipeline was never
            // built. Bail instead of throwing an uncaught NullReferenceException every single frame —
            // that would be the exact failure mode this per-step containment exists to remove.
            if (_steps == null)
            {
                Voice?.TickIdlePreview(AllowVoiceKeybinds());
                return;
            }

            if (ClientAwaitingWorldSync)
            {
                SaveTransfer?.TickSend();
                Mods?.Tick();
                Pause?.Tick();
                try { Voice?.TickIdlePreview(AllowVoiceKeybinds()); }
                catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Idle voice preview failed", e, ref _idleCleanupFailures); }
                return;
            }

            _dt = Time.timeScale == 0f ? 0f : Time.deltaTime;
            for (int i = 0; i < _steps.Length; i++)
            {
                var step = _steps[i];
                try { step.Run(); }
                catch (System.Exception e) { ReportStepFailure(step, e); }
            }
        }

        /// <summary>A broken subsystem usually throws every single frame — log the first few in full,
        /// then only occasionally, so the log stays readable instead of becoming one stack trace.</summary>
        private static void ReportStepFailure(SyncStep step, System.Exception e)
        {
            Plugin.Logger.ReportError("[Coop] " + step.Name + " failed", e, ref step.Failures);
        }

        private CoopLog.Repeat _guiFailures;
        private CoopLog.Repeat _emoteFailures;
        private readonly EmoteWheelUI _emoteWheel = new EmoteWheelUI();
        private CoopLog.Repeat _moneyHandFailures;
        internal static string ResolveMoneyHandPlayerName(uint netId)
        {
            var coop = Instance;
            var classic = coop?.Net;
            if (classic != null && !coop.HasDedicatedSceneOrTransition && classic.Role != Role.None)
                return classic.GetPlayerName(netId);
            return SessionGateway.GetPlayerName(netId);
        }

        private readonly MoneyHandUI _moneyHand = new MoneyHandUI();

        /// <summary>
        /// Колесо жестов доступно только в сессии, в загруженном мире и вне других меню. Уже
        /// открытое колесо само выставляет inCursorMenu, поэтому для него этот флаг не считается.
        /// </summary>
        private bool EmoteWheelAllowed()
        {
            if (CoopKeybinds.SuppressGameplayInput || MenuTypingText) return false;
            if (!PlayingCoop || Players == null || GameState.inBed != null) return false;
            if (_menuUI != null && _menuUI.Visible) return false;
            return _emoteWheel.IsOpen || !GameState.inCursorMenu;
        }

        private void OnGUI()
        {
            // IMGUI runs this several times per frame; an escaping exception leaves Unity's GUI layout
            // stack unbalanced and cascades into unrelated "GUI Error" spam, so contain it here too.
            try
            {
                if (HostPause?.Frozen == true) DrawWorldPausedBanner();
                if (IsDedicatedPlaying && Env != null && Env.DedicatedSleepingCount > 0) DrawDedicatedSleepBanner();
                if (_menuUI != null) _menuUI.Draw();
                Dice?.Input.DrawHint();
                _emoteWheel.Draw();
                _moneyHand.Draw(_emoteWheel);
                if (_notifications != null) _notifications.Draw();
                if (Plugin.Cfg.ConnectionIndicator.Value && _linkHealth.Issue != LinkIssueKind.None && !CoopMenuOpen)
                    DrawLinkWarningBanner();
                if (_overlayVisible) _overlay.Draw();
                _debugPanel.Draw();
                if (_avatarUI != null) _avatarUI.Draw();
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] OnGUI failed", e, ref _guiFailures);
            }
        }

        private static GUIStyle _pausedBanner;
        private static GUIStyle _sleepBanner;

        private void DrawDedicatedSleepBanner()
        {
            if (_sleepBanner == null)
                _sleepBanner = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 14,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = false,
                };
            string msg = "Sleeping: " + Env.DedicatedSleepingCount + "/" + Env.DedicatedEligibleCount +
                (Env.DedicatedAfkCount > 0 ? " (" + Env.DedicatedAfkCount + " AFK)" : "") +
                (Env.DedicatedWarpActive ? " — Fast-forward" : "");
            const float w = 320f, h = 28f;
            GUI.Label(new Rect((Screen.width - w) * 0.5f, 64f, w, h), msg, _sleepBanner);
        }

        private void DrawWorldPausedBanner()
        {
            if (_pausedBanner == null)
                _pausedBanner = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 16,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = false,
                };
            const float w = 360f, h = 34f;
            var reasons = WorldPauseReasons;
            string message = ManualWorldPaused ? (CanUseWorldPause ? "World paused. Use the menu to resume." : "World paused by the server.")
                : (reasons & WorldPauseReason.Loading) != 0 ? "Waiting for a player to load"
                : (reasons & WorldPauseReason.Settling) != 0 ? "Waiting for the world to settle"
                : "World paused";
            GUI.Label(new Rect((Screen.width - w) * 0.5f, 24f, w, h),
                      message, _pausedBanner);
        }

        private static GUIStyle _linkWarnBanner;

        private void DrawLinkWarningBanner()
        {
            if (_linkWarnBanner == null)
                _linkWarnBanner = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 12,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = false,
                };
            string text = _linkHealth.FormatBadge(_linkPeerLabel);
            if (string.IsNullOrEmpty(text)) return;
            const float w = 250f, h = 28f;
            Color prev = GUI.contentColor;
            GUI.contentColor = _linkHealth.Issue == LinkIssueKind.HighPing
                ? new Color(1f, 0.85f, 0.35f)
                : new Color(1f, 0.45f, 0.40f);
            GUI.Label(new Rect(Screen.width - w - 12f, 140f, w, h), text, _linkWarnBanner);
            GUI.contentColor = prev;
        }

        private void LateUpdate()
        {
            try { _avatarUI?.TickLate(Time.unscaledTime); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Avatar preview tick failed", e, ref _avatarFailures);
            }
        }

        private static bool IsFunctionKey(KeyCode k) => k >= KeyCode.F1 && k <= KeyCode.F15;

        private bool AllowVoiceKeybinds()
            => Application.isFocused && !CoopKeybinds.SuppressGameplayInput && !MenuTypingText;

        private void OnDestroy()
        {
            AvatarCatalog.FlushPending();
            _avatarUI?.Dispose();
            TeardownSession("destroy", saveClientProfile: true);
            RadioCompat.Shutdown();
            EmbeddedHost?.Dispose();
            Voice?.Dispose();
            GameMenuPause.Reset();
            LanSearch.Stop();
            SteamLink.Shutdown();
            FurstMateCompat.Unpatch();
            _harmony?.UnpatchSelf();
#if !THUNDERSTORE
            ModSync.FlushPendingUpdatesOnExit();
#endif
        }

        private void OnApplicationQuit()
        {
            AvatarCatalog.FlushPending();
            TryAutoSyncEmbeddedWorldBeforeStop("quit", notifyOnError: false);
            if (!IsInOwnHostedBubbleWorld)
                SaveClientProfileBeforeStop("quit");
            SaveProfileAfterSession("quit");
            RadioCompat.Shutdown();
            Voice?.Dispose();
            LanSearch.Stop();
            Dedicated?.Stop("quit", failed: false);
            EmbeddedHost?.Dispose();
            ResetClientSession();
            SteamLink.Shutdown();
#if !THUNDERSTORE
            ModSync.FlushPendingUpdatesOnExit();
#endif
        }

        // A stale disconnected scene may be discarded after an explicit reset or a successful
        // switch. It must never be captured into another slot. Dedicated characters are server-owned.
        private bool TryPreserveClassicGuestProfile()
        {
            if (CurrentMainMenuExitMode != MainMenuExitMode.ClassicGuest) return true;
            if (LocalInstanceSlot.ActiveResetRequiresRecovery) return false;
            try
            {
                return ClassicGuestExit.TryPreserveProfile(CanSaveActiveClientProfile, Net?.Role == Role.Client,
                    () => GameState.playing && !GameState.currentlyLoading && CoopProfile.SaveCompleteFromGame());
            }
            catch (System.Exception e)
            {
                Plugin.Logger?.LogError("[Coop] Could not preserve the Classic guest profile: " + e);
                return false;
            }
        }

        // A retired host copy is never a Solo or another slot's character source.
        private bool CanSaveDetachedClassicProfile =>
            !HasDedicatedSceneOrTransition && !_clientCoopWorldLoaded &&
            Net is CoopNet classic && classic.Role != Role.Host && CanSaveActiveClientProfile;

        /// <summary>The profile was written when the session ended; what the guest did in the host's
        /// world after that is added here, before that world is left.</summary>
        private void SaveProfileAfterSession(string reason)
        {
            try
            {
                if (!CanSaveDetachedClassicProfile) return;
                if (!GameState.playing || GameState.currentlyLoading) return;
                if (CoopProfile.SaveCompleteFromGame())
                    Plugin.Logger.LogInfo("[Coop] Client profile saved after the session: " + reason);
            }
            catch (System.Exception e) { Plugin.Logger.LogError("[Coop] Profile not saved (" + reason + "): " + e); }
        }

        private void SaveClientProfileBeforeStop(string reason)
        {
            if (_clientProfileSavedOnShutdown) return;
            try
            {
                if (!_clientCoopWorldLoaded || !CanSaveActiveClientProfile) return;
                if (CoopProfile.SaveCompleteFromGame())
                {
                    _clientProfileSavedOnShutdown = true;
                    Plugin.Logger.LogInfo("[Coop] Client profile saved before session stop: " + reason);
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[Coop] Failed to save client profile before stop: " + e.Message);
            }
        }

        public void ToggleAvatarMenu()
        {
            if (_avatarUI == null)
                _avatarUI = new AvatarSelectUI(AvatarCatalog.CurrentSelection, Players.ResolveLocalPreview, CloseAvatarMenu);
            if (_avatarUI.Visible) _avatarUI.Close();
            else
            {
                Voice?.SetMicTest(false);
                _avatarUI.Open();
            }
        }

        public void CloseAvatarMenu()
        {
            if (_avatarUI != null) _avatarUI.Close();
        }

        public void ToggleDebugPanel()
        {
            if (!CanUseDebugTools) return;
            _debugPanel.Visible = !_debugPanel.Visible;
        }

        public void CloseCompanionMenus()
        {
            CloseAvatarMenu();
            if (_debugPanel != null) _debugPanel.Visible = false;
        }
    }
}
