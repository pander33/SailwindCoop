using System.Collections;
using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// F5 — the single MonoBehaviour that owns the network loop. Pumps
    /// <see cref="CoopNet.PollEvents"/> on the Unity main thread, hosts the mouse
    /// driven co-op menu, and drives Stage 1+ Sync components.
    /// </summary>
    public sealed class CoopBehaviour : MonoBehaviour
    {
        public static CoopBehaviour Instance { get; private set; }
        public CoopNet Net { get; private set; }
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

        private WorldPauseReason WorldPauseReasons => Net.Role == Role.Host ? Pause.Reasons : HostPause.Reasons;
        internal bool ManualWorldPaused => (WorldPauseReasons & WorldPauseReason.Manual) != 0;
        internal bool CanUseWorldPause => GameState.playing && !GameState.currentlyLoading &&
            Net.State == LinkState.Connected && (Net.Role == Role.Host || (ClientJoined && HostPause.HasState));
        internal string WorldPauseLabel => ManualWorldPaused ? "Resume world" : "Pause world";

        internal void ToggleWorldPause()
        {
            if (!CanUseWorldPause) return;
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
        /// <summary>Where the join in question goes: the one awaiting confirmation, else the attempt in
        /// flight, else the running session, else the failed attempt.</summary>
        public string JoinDestination =>
            (_pendingJoinTarget ?? _activeJoinTarget ?? _sessionJoinTarget ?? _retryJoinTarget)?.Label ?? "";
        /// <summary>Why the last join attempt ended without a session; empty when there is nothing to
        /// answer. The menu shows it with Retry / Back until one of them is pressed.</summary>
        public string JoinFailure { get; private set; } = "";
        /// <summary>The world a pending join leaves is a host's copy: nothing of it is saved.</summary>
        public bool PendingJoinLeavesHostCopy => _inHostWorldCopy;
        /// <summary>The world a pending join leaves is the player's own and sits in the slot the join
        /// writes the host's world into.</summary>
        public bool PendingJoinReplacesOwnSave =>
            !_inHostWorldCopy && SaveSlots.currentSlot == CoopSettingsLogic.ClampSaveSlot(Plugin.Cfg.CoopSaveSlot.Value);
        public bool ClientJoined =>
            _clientCoopWorldLoaded && Net.Role == Role.Client && Net.State == LinkState.Connected && Net.IsMemberReady(Net.MyNetId);
        public bool HasPendingWorldJoin => _pendingWorldJoin != null;
        public string JoinProgress
        {
            get
            {
                if (_waitingForOwnSave || _leavingWorld) return "Saving your world and returning to the title screen";
                if (SaveTransfer.Receiving) return "Receiving world (" + Mathf.RoundToInt(SaveTransfer.Progress * 100f) + "%)";
                if (GameState.currentlyLoading && Net.Role == Role.Client) return "Loading world";
                if (_inHostWorldCopy && Net.Role == Role.Client && Net.State == LinkState.Connected) return ClientJoined ? "Joined" : "Preparing session";
                if (Mods.BuildView().Deciding) return "Checking compatibility: review the mod differences";
                if (Net.State == LinkState.Handshaking) return "Checking compatibility";
                if (Net.State == LinkState.Connecting) return "Connecting";
                if (Net.Role == Role.Client && Net.State == LinkState.Connected)
                {
                    foreach (var member in Net.RosterRaw)
                        if (member.NetId == Net.MyNetId && member.State == MemberJoinState.WaitingForResume)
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
        public bool DebugTypingText => Plugin.Cfg != null && Plugin.Cfg.EnableDebugPanel.Value && _debugPanel != null && _debugPanel.IsTypingText;
        public bool MenuTypingText => AvatarTypingText || _gameMenu?.Typing == true || (_menuUI != null && _menuUI.IsTypingText) || DebugTypingText;
        internal bool PlayingCoop => Net?.State == LinkState.Connected && GameState.playing && !GameState.currentlyLoading;
        internal bool WorldGameplayPaused => PlayingCoop && (Pause?.Active == true || HostPause?.Frozen == true);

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
            Net = new CoopNet(m => Plugin.Logger.LogInfo(m))
            {
                ModVersion = Plugin.Version,
                GameBuild = Application.version,
                PlayerName = Plugin.Cfg.PlayerName.Value,
                // Stage 1 will replace this with the host's loaded save identity.
                WorldIdProvider = () => "",
                MaxClients = Plugin.Cfg.MaxClients.Value,
                AnnounceOnLan = Plugin.Cfg.AnnounceOnLan.Value,
                DisconnectTimeoutMs = Plugin.Cfg.DisconnectTimeoutMs.Value,
                UpdateTimeMs = Plugin.Cfg.UpdateTimeMs.Value,
                PingIntervalMs = Plugin.Cfg.PingIntervalMs.Value,
                ListenIp = Plugin.Cfg.ListenIp.Value,
                ConnectAttempts = Plugin.Cfg.ConnectAttempts.Value,
                ReconnectDelayMs = Plugin.Cfg.ReconnectDelayMs.Value,
            };

            Players = new PlayerSync(Net)
            {
                InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value,
                SnapshotHz = Plugin.Cfg.SnapshotHz.Value,
            };

            Net.PlayerGuid = CoopIdentity.Load(System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "SailwindCoop")).ToString("N");
            Dice = new DiceSync(Net) { AllowStakes = Plugin.Cfg.DiceStakes.Value };
            Knockdown = new PlayerKnockdown(Net) { Enabled = Plugin.Cfg.KnockdownByItems.Value };
            ItemCatch = new ItemCatchSync(Net) { Enabled = Plugin.Cfg.CatchThrownItems.Value };
            PlayerSounds = new PlayerActionSoundSync(Net);
            Sit = new PlayerSit();
            Voice = new VoiceSync(Net, Players);
            Bookmarks = new HostBookmarks(m => Plugin.Logger?.LogWarning(m));
            Bookmarks.Load(BookmarksPath);
            Reconnect = new AutoReconnectController();
#if !THUNDERSTORE
            UpdateChecker.StartIfEnabled(Plugin.Cfg.CheckForUpdates.Value, Plugin.Version);
#endif

            Boats = new BoatSync(Net)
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

            NpcBoats = new NpcBoatSync(Net);
            Env = new EnvironmentSync(Net);
            CrestWater = new CrestWaterSync();
            Env.Crest = CrestWater;
            Controls = new ControlsSync(Net) { InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value };
            new BoatAuthority(Net);
            Anchor = new AnchorSync(Net);
            Mooring = new MooringSync(Net);
            Damage = new BoatDamageSync(Net);
            Lights = new LightSync(Net);
            Items = new ItemSync(Net) { InterpDelayMs = Plugin.Cfg.InterpDelayMs.Value };
            Charts = new ChartSync(Net);
            Dirt = new DirtSync(Net, () => _clientCoopWorldLoaded);
            Interactions = new InteractionSync(Net);
            WindTotem = new WindTotemSync(Net);
            HouseDoors = new HouseDoorSync(Net);
            Teleport = new BoatTeleport(Net, Players)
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
            Shop = new ShopSync(Net);
            Forage = new ForageSync(Net);
            Belts = new PlayerBelt(Net, Players);
            Storms = new WeatherStormSync(Net);
            Sleep = new SleepSync(Net);
            Missions = new MissionSync(Net);
            Wallet = new WalletSync(Net);
            Markets = new MarketSync(Net);
            FinancedCargo = new FinancedCargoSync(Net);
            Offices = new OfficeStateSync(Net);
            Shipyard = new ShipyardSync(Net, () => _clientCoopWorldLoaded);
            Shipyard.Dispatch = OnGameMessage;
            Shipyard.RebuildHull = id => { ShipyardSync.ReleaseControls(id); Controls.InvalidateHull(id); Anchor.InvalidateHull(id); Mooring.InvalidateHull(id); Damage.InvalidateHull(id); Interactions.InvalidateHull(id); Dice.InvalidateHull(id); SailCustomizationCompat.OnRemoteHullRebuild(); };
            SaveTransfer = new SaveTransferSync(Net) { CoopSlot = CoopSettingsLogic.ClampSaveSlot(Plugin.Cfg.CoopSaveSlot.Value) };
            Plugin.Cfg.CoopSaveSlot.SettingChanged += OnCoopSaveSlotChanged;
            SaveTransfer.OnSendCompleted += doneNetId => Net.SetMemberState(doneNetId, MemberJoinState.LoadingWorld);
            SaveTransfer.OnSendFailed += failedNetId =>
            {
                Pause.Release(failedNetId);
                Net.SetMemberState(failedNetId, MemberJoinState.Failed);
            };
            // Two facts, not one: the loaded world is a host's copy whenever the load finished, and
            // the guest is in that host's session only if the session outlived the load.
            SaveTransfer.OnSaveLoaded += current =>
            {
                _inHostWorldCopy = true;
                _clientCoopWorldLoaded = current;
                if (current) EconomyOverhaulCompat.OnGuestWorldLoaded(Net);
            };
            Mods = new ModSync(Net)
            {
                // Stream the host's world to the client once it answered the mod check, so it loads
                // into our world. The join-freeze is taken INSIDE that coroutine, after the save is on
                // disk — freezing first would mean asking the game to save while its own clock is stopped.
                HostProceed = (peer, netId) => StartCoroutine(StreamSaveToClient(peer, netId)),
                ClientLeave = reason => DisconnectSession(reason),
                NeedsAttention = () => { if (_menuUI != null) _menuUI.Visible = true; },
            };
            Pause = new JoinPause();
            HostPause = new HostPauseSync(Net);
            Pause.Changed += () => Net.Broadcast(CaptureWorldPause(), LiteNetLib.DeliveryMethod.ReliableOrdered);

            // F3 — intercept the game's interaction layer so a client's clicks reach the host.
            _harmony = new Harmony(Plugin.Guid);
            // Both are otherwise silent: an unanswered request used to freeze its object for the session,
            // and an oversized snapshot used to fail every send.
            ItemStateGate.Expired = request =>
            {
                if (Net.Role == Role.Client && Plugin.Logger.ShouldReport(ref _gateExpiries))
                    Plugin.Logger.LogWarning("[Coop] role=Client request #" + request + " got no host reply within " +
                        ItemStateGate.PendingTimeoutMs + " ms; host state is accepted again (occurrence #" + _gateExpiries + ")");
            };
            PeerExt.Oversized = (type, bytes) =>
            {
                if (Plugin.Logger.ShouldReport(ref _oversizedPackets))
                    Plugin.Logger.LogWarning("[Coop] role=" + Net.Role + " " + type + " is " + bytes +
                        " bytes, above one unreliable datagram; sent reliably (occurrence #" + _oversizedPackets + ")");
            };
            // One set per call: a game update that removes a type faults only the set that names it.
            // Domain names match the ones each set reports itself.
            System.Action<string> patchFault = text => Plugin.Logger.LogError("[Coop] role=initializing " + text);
            PatchHealth.Install("Kemy release material", KemyFurnitureProtocol.Initialize, patchFault);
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
            ClassicNativeHooks.Complete(Net);
            PatchHealth.Install("Mooring Line Fix", () => MooringLineFixCompat.Install(_harmony), patchFault);
            PatchHealth.Install("NANDCommand", () => NandCommandCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Dizzy.Clothesline", () => ClotheslineCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Better Ports", BetterPortsDockSync.Init, patchFault);
            PatchHealth.Install("Damage", () => BoatDamagePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Lights", () => LightPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Item registry", () => ShipItemRegistry.Apply(_harmony), patchFault);
            PatchHealth.Install("Items", () => ItemPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Item results", () => ItemOperationPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Item simulation", () => ItemSimulationPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Shop", () => ShopPatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Forage", () => ForagePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Save", () => SavePatches.Apply(_harmony), patchFault);
            PatchHealth.Install("Guest world load", () => SavePatches.ApplyStagedLoad(_harmony), patchFault);
            PatchHealth.Install("Save recovery", () => SavePatches.ApplyRecovery(_harmony), patchFault);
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
            PatchHealth.Install("KemySink", () => KemySinkCompat.Apply(_harmony), patchFault);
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
            PatchHealth.Install("Windicators", () => { WindicatorsCompat.Init(); WindicatorsCompat.ApplyPatches(_harmony); }, patchFault);
            PatchHealth.Install("ISA_RainCollector", () => RainCollectorCompat.Init(_harmony), patchFault);
            PatchHealth.Install("Better Storm", () => Storms.InstallPatches(_harmony), patchFault);
            PatchHealth.Install("Climate", () => Storms.InstallClimatePatches(_harmony), patchFault);
            PatchHealth.Install("Alarm Clock", () => AlarmClockCompat.Install(_harmony), patchFault);
            PatchHealth.Install("Economic Events", () => EconomicEventsCompat.Install(_harmony), patchFault);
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

            Net.OnAccepted += ack =>
                Plugin.Logger.LogInfo("[Coop] Connection accepted, NetId=" + ack.AssignedNetId);
            Net.OnClientReady += s =>
            {
                Plugin.Logger.LogInfo("[Coop] Client ready: " + s.PlayerName +
                                      ", avatar=" + (string.IsNullOrEmpty(s.SelectedAvatar) ? "(default)" : s.SelectedAvatar));
                // Remember the bundle file this client wants; used when their first PlayerState arrives.
                Players.RegisterRemoteAvatarFile(s.PlayerNetId, s.SelectedAvatar);
                s.Peer.Send(CaptureWorldPause(), LiteNetLib.DeliveryMethod.ReliableOrdered);
                // The world transfer starts when the client answers the mod list (Mods.HostProceed).
                Mods.OnClientReady(s);
            };
            Net.OnGameMessage += OnGameMessage;
            _notifications = new CoopNotifications();
            Net.OnGameplayNotice += msg => _notifications.Add(msg, Net);
            Net.OnGameplayNotice += msg => Sleep.OnNotice(msg);
            Net.OnGameplayNotice += msg => OriginCatchUp.OnNotice(msg, Net);
            Net.OnMemberGone += netId =>
            {
                Players?.ForgetRemote(netId);
                Belts?.PlayerLeft(netId);
                Wallet?.ClearRemoteActor(netId);
                CrewMusic.ClearRemoteActor(netId);
                Charts?.RemoveActor(netId);
                Voice?.OnPeerRemoved(netId);
            };
            Net.OnPlayerLeft += netId =>
            {
                SaveTransfer?.ClearRemoteActor(netId);
                Players.RemoveRemote(netId);
                Belts.PlayerLeft(netId);
                Dice.PlayerLeft(netId);
                Items.ClearRemoteActor(netId);
                Interactions.ClearForceActor(netId);
                Anchor.ClearRemoteActor(netId);
                Mooring.ClearRemoteActor(netId);
                WindTotem.ClearRemoteActor(netId);
                Sleep.ClearRemoteActor(netId);
                Wallet.ClearRemoteActor(netId);
                BoatAuthority.Instance?.ClearActor(netId);
                BetterPortsDockSync.ClearRemoteActor(netId);
                LeopardCompat.ClearRemoteActor(netId);
                Mods.ClearRemoteActor(netId);
                CrewMusic.ClearRemoteActor(netId);
                Charts?.RemoveActor(netId);
                Voice?.OnPeerRemoved(netId);
                Pause.Release(netId);
            };

            // Re-broadcast our own selection to the other side whenever it changes locally.
            AvatarCatalog.OnSelectionChanged += newFile =>
            {
                Players?.OnLocalSelectionChanged();
                if (Net.State != LinkState.Connected) return;
                Net.SendAvatarChange(newFile);
            };

            _overlay = new DebugOverlay(Net);
            // Always created (lightweight). Availability is gated live by EnableDebugPanel so it can be
            // toggled in-game (e.g. via BepInEx.ConfigurationManager) without a restart.
            _debugPanel = new DebugPanel(Net);
            _avatarUI = new AvatarSelectUI(AvatarCatalog.CurrentSelection, Players.ResolveLocalPreview, CloseAvatarMenu);
            _menuUI = new CoopMenuUI(this, Net);
            _gameMenu = new GameMenuUI(this, _menuUI);
            _menuUI.PageOpen = () => _gameMenu.Open;

            BuildSteps();
            gameObject.AddComponent<AvatarSnapshotSender>().Owner = this;
            StartCoroutine(AfterPhysicsSteps());
        }

        private CoopLog.Repeat _afterPhysicsFailures;
        private CoopLog.Repeat _forceFailures;
        private CoopLog.Repeat _throwingHookFailures;

        private void FixedUpdate()
        {
            if (Net.State == LinkState.Idle && Net.Role == Role.None) return;
            try { Interactions?.ApplyForces(Time.fixedDeltaTime); }
            catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Applying guest deck forces failed", e, ref _forceFailures); }
            try { ThrowingHooksCompat.HostFixedUpdate(); }
            catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Applying throwing hook forces failed", e, ref _throwingHookFailures); }
        }

        /// <summary>Runs after every physics step: a client's kinematic boat bodies lose the velocity
        /// <see cref="BoatSync"/> gave them in each step, and the game reads it until the next one.</summary>
        private System.Collections.IEnumerator AfterPhysicsSteps()
        {
            var wait = new WaitForFixedUpdate();
            while (true)
            {
                yield return wait;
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
        private float _rosterTimer;
        private CoopNotifications _notifications;
        private int _avatarEscapeFrame = -1;
        private CoopLog.Repeat _menuFailures;
        private CoopLog.Repeat _gameMenuFailures;
        private CoopLog.Repeat _idleCleanupFailures;
        private CoopLog.Repeat _teleportFailures;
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
        private void BuildSteps()
        {
            var steps = new System.Collections.Generic.List<SyncStep>(42)
            {
                // Touches no game object: file chunks for a joining client and the download watchdog.
                new SyncStep("SaveTransfer.TickSend", () => SaveTransfer?.TickSend()),
                new SyncStep("Mods.Tick", () => Mods.Tick()),
                new SyncStep("Pause.Tick", () => Pause.Tick()),
                new SyncStep("Shipyard.Tick", () => Shipyard.Tick(_dt)),
                // After a teleport the host's world stands still, yet the boat's new place must go out.
                new SyncStep("Boats.Tick", () => Boats.Tick(SendDt)),
                new SyncStep("Boats.ApplyRemote", () => Boats.ApplyRemote()),
                // Сразу за лодкой игрока: AI-корабли ни к кому не приаттачены, но должны встать до
                // применения поз игроков — иначе столкновение с ними читается по вчерашней позе.
                new SyncStep("NpcBoats.TickHost", () => NpcBoats.TickHost()),
                new SyncStep("NpcBoats.ApplyRemote", () => NpcBoats.ApplyRemote()),
                new SyncStep("Env.Tick", () => Env.Tick(_dt, Pause.Revision)),
            };
            if (EconomicEventsCompat.Ready) steps.Add(new SyncStep("EconomicEvents.Tick", EconomicEventsCompat.Tick));
            if (VirtualCrewCompat.IsInstalled) steps.Add(new SyncStep("VirtualCrew.Tick", VirtualCrewCompat.Tick));
            // Сразу за Env: именно он держит последний известный timeScale хоста.
            steps.Add(new SyncStep("HostPause.Tick", () => HostPause.Tick(Env, Net.Role == Role.Host && Pause.Active)));
            steps.Add(new SyncStep("CrestWater.TickHost", () => { if (Net.Role == Role.Host) CrestWater.TickHost(Net); }));
            // Замер воды нужен только для WaterDump (Debug-панель) в активной сессии.
            steps.Add(new SyncStep("CrestWater.TickProbe", () =>
            {
                if (Net.State != LinkState.Connected || !GameState.playing || !Plugin.Cfg.EnableDebugPanel.Value) return;
                var t = Players.LocalBoat ?? Players.ResolveLocalPlayerBodyNow();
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
            steps.Add(new SyncStep("Charts.TickCursors", () => Charts.TickCursors(Time.unscaledDeltaTime)));
            steps.Add(new SyncStep("Players.ApplyRemotes", () => Players.ApplyRemotes()));
            steps.Add(new SyncStep("Voice.Tick", () => Voice.Tick(AllowVoiceKeybinds())));
            steps.Add(new SyncStep("Anchor.Tick", () => Anchor.Tick(SendDt)));
            steps.Add(new SyncStep("Anchor.ApplyRemote", () => Anchor.ApplyRemote()));
            steps.Add(new SyncStep("Mooring.Tick", () => Mooring.Tick(SendDt)));
            steps.Add(new SyncStep("Damage.Tick", () => Damage.Tick(_dt)));
            steps.Add(new SyncStep("Lights.Tick", () => Lights.Tick(_dt)));
            steps.Add(new SyncStep("Items.Tick", () => Items.Tick(_dt)));
            steps.Add(new SyncStep("Items.ApplyRemote", () => Items.ApplyRemote()));
            steps.Add(new SyncStep("Items.ApplyRemoteInstruments", () => Items.ApplyRemoteInstruments()));
            if (CrewMusic.SyncEnabled) steps.Add(new SyncStep("CrewMusic.Tick", CrewMusic.Tick));
            if (HooksHangMoreCompat.SyncEnabled) steps.Add(new SyncStep("HooksHangMore.Tick", HooksHangMoreCompat.Tick));
            if (SailDamageCompat.SyncEnabled) steps.Add(new SyncStep("SailDamage.Tick", SailDamageCompat.Tick));
            if (FurstMateCompat.SyncEnabled) steps.Add(new SyncStep("FurstMate.Tick", FurstMateCompat.Tick));
            if (BetterStovesCompat.SyncEnabled) steps.Add(new SyncStep("BetterStoves.Tick", () => BetterStovesCompat.Tick(_dt)));
            if (VittlesCompat.Ready) steps.Add(new SyncStep("Vittles.Tick", () => VittlesCompat.Tick(_dt)));
            if (BetterPortsDockSync.Ready) steps.Add(new SyncStep("BetterPortsDock.Tick", BetterPortsDockSync.Tick));
            if (ClotheslineCompat.Ready) steps.Add(new SyncStep("Clothesline.Tick", ClotheslineCompat.Tick));
            if (TentandPlankCompat.SyncEnabled) steps.Add(new SyncStep("TentandPlank.Tick", TentandPlankCompat.Tick));
            if (ThrowingHooksCompat.Ready) steps.Add(new SyncStep("ThrowingHooks.Tick", ThrowingHooksCompat.Tick));
            if (SailCustomizationCompat.Ready) steps.Add(new SyncStep("SailCustomization.Tick", SailCustomizationCompat.Tick));
            if (PlayerHomeCompat.SyncEnabled) steps.Add(new SyncStep("PlayerHome.Tick", PlayerHomeCompat.Tick));
            if (BetterNpcBoatsCompat.SyncEnabled) steps.Add(new SyncStep("BetterNpcBoats.Tick", () => BetterNpcBoatsCompat.Tick(_dt)));
            if (RandomEncountersCompat.SyncEnabled) steps.Add(new SyncStep("RandomEncounters.Tick", RandomEncountersCompat.Tick));
            if (SeaLifeCompat.Enabled) steps.Add(new SyncStep("SeaLife.Tick", SeaLifeCompat.Tick));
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
                bool allowMenuKey = !CoopKeybinds.SuppressGameplayInput &&
                    (!MenuTypingText || IsFunctionKey(Plugin.Cfg.MenuKey.Value));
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

            try { TickJoinFlow(); }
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
                bool handAllowed = EmoteWheelAllowed() && !_emoteWheel.IsOpen && Players.RemoteCount > 0 && !Wallet.Shared;
                _moneyHand.Update(Plugin.Cfg.GiveKey.Value, handAllowed, Net, Wallet, Players);
                if (handAllowed && WalletSync.Ready && Plugin.Cfg.GiveKey.Value != KeyCode.None && !Plugin.Cfg.GiveHintShown.Value && _notifications != null)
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
                    try { Net.PollEvents(); }
                    finally { Items.EndReceiveBatch(); }
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Net.PollEvents failed", e, ref _pollFailures);
            }

            // The search of the local network runs only while the join screen that shows it is open.
            try
            {
                bool wanted = _menuUI != null && _menuUI.WantsLanSearch;
                LanSearch.Tick(wanted, Time.realtimeSinceStartup, wanted ? _menuUI.SearchPort : 0, Plugin.Cfg.Port.Value, DefaultPort);
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] LAN search failed", e, ref _lanSearchFailures);
            }

            // Connection lost in the host's world: save the guest profile while that world is loaded.
            if (_clientCoopWorldLoaded && Net.State != LinkState.Connected)
            {
                SaveClientProfileBeforeStop("connection lost");
                _clientCoopWorldLoaded = false;
            }

            try { EndLostSession(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Closing a lost session failed", e, ref _joinFlowFailures);
            }

            if (Net.State == LinkState.Idle && Net.Role == Role.None && !Reconnect.Active && !_clientCoopWorldLoaded)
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
                if (GameState.playing && !GameState.currentlyLoading && Teleport != null)
                {
                    try { Teleport.Tick(); }
                    catch (System.Exception e) { Plugin.Logger.ReportError("[Coop] Solo boat teleport tick failed", e, ref _teleportFailures); }
                }
                Voice?.TickIdlePreview(AllowVoiceKeybinds());
                return;
            }

            if (Net.Role == Role.Host && Net.State == LinkState.Connected)
            {
                _rosterTimer += Time.unscaledDeltaTime;
                if (_rosterTimer >= 2f)
                {
                    _rosterTimer = 0f;
                    Net.BroadcastRosterIfChanged(Players.LocalBoatIndex);
                }
            }

            bool linkActive = Net.State == LinkState.Connected &&
                              (Net.Role == Role.Client ? ClientJoined : Net.ReadyPeerCount > 0);
            bool loadingOrPaused = GameState.currentlyLoading ||
                                   SaveTransfer.Receiving ||
                                   SaveTransfer.Sending ||
                                   HostPause?.Frozen == true ||
                                   Pause?.Active == true;
            float silenceMs = Net.WorstSilenceMs(out _linkPeerLabel);
            Net.SampleTrafficStats(out long sentPkts, out long lostPkts, out int peerSetKey);
            _linkHealth.Advance(Time.realtimeSinceStartup, linkActive, Net.WorstRttMs, silenceMs,
                sentPkts, lostPkts, loadingOrPaused, _linkPeerLabel, peerSetKey);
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

            _dt = Time.timeScale == 0f ? 0f : Time.deltaTime;
            for (int i = 0; i < _steps.Length; i++)
            {
                var step = _steps[i];
                try { step.Run(); }
                catch (System.Exception e) { ReportStepFailure(step, e); }
            }
        }

        /// <summary>Ends a join attempt one way or the other, and starts a confirmed join from a
        /// loaded world. Every step forgets its trigger before acting, so a throw cannot repeat it
        /// on the next frame.</summary>
        private void TickJoinFlow()
        {
            if (Net.Role == Role.Client && Items.SharedPrefabSessionProblem is string prefabProblem)
            {
                bool joining = _activeJoinTarget != null;
                _activeJoinTarget = null;
                Reconnect.Cancel();
                TeardownSession("shared-prefab-missing", saveClientProfile: true);
                if (joining) JoinFailure = prefabProblem;
                Notice(prefabProblem + " Disconnected from co-op.");
                if (_menuUI != null) _menuUI.Visible = true;
                return;
            }
            if (_activeJoinTarget != null && ClientJoined)
            {
                JoinTarget joined = _activeJoinTarget;
                _activeJoinTarget = null;
                _retryJoinTarget = null;
                _sessionJoinTarget = joined;
                JoinFailure = "";
                Reconnect.Cancel();
                if (_menuUI != null) _menuUI.Visible = false;
                SaveSuccessfulJoin(joined);
                Bookmarks.RecordSuccess(joined, ResolveHostDisplayName(joined), System.DateTimeOffset.UtcNow.ToUnixTimeSeconds(), BookmarksPath);
            }
            if (_activeJoinTarget != null && (Net.State == LinkState.Failed || Net.State == LinkState.Rejected))
            {
                string reason = !string.IsNullOrEmpty(Net.LastError) ? Net.LastError
                    : !string.IsNullOrEmpty(Net.LastDisconnectReason) ? Net.LastDisconnectReason
                    : "The connection ended before your world was ready.";
                bool rejected = Net.State == LinkState.Rejected;
                _activeJoinTarget = null;
                TeardownSession("join-failed", saveClientProfile: false);
                if (!rejected && Reconnect.Active && Reconnect.OnAttemptFailed(Time.unscaledTime))
                {
                    JoinFailure = "";
                    Notice("Reconnect attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + " failed. Retrying...");
                }
                else
                {
                    Reconnect.Cancel();
                    JoinFailure = reason;
                    if (_menuUI != null) _menuUI.Visible = true;
                }
            }

            if (_activeJoinTarget == null && SaveTransfer.DiscardLoadedWorld && !GameState.currentlyLoading)
            {
                if (Guarded("Returning to the title screen", ReloadGameScenes))
                    SaveTransfer.DiscardLoadedWorld = false;
            }

            if (Reconnect.Active && Net.Role == Role.None && !_leavingWorld && !_waitingForOwnSave &&
                _pendingWorldJoin == null && !GameState.currentlyLoading &&
                !SaveTransfer.ProtectLocalSlot && !SaveTransfer.LoadingHostWorld)
            {
                if (GameState.playing && !_inHostWorldCopy)
                    Reconnect.Cancel();
                else if (Reconnect.Tick(Time.unscaledTime, out JoinTarget reconnectTarget))
                    StartReconnectAttempt(reconnectTarget);
            }

            // The host's world was not received or not loaded: the link is up, but this attempt has
            // nowhere to go. The host is told by a reliable message, which a stop in the same frame
            // would cut off; hence the short wait before the session is closed.
            if (_activeJoinTarget != null && SaveTransfer.Failed)
            {
                float now = Time.realtimeSinceStartup;
                if (_transferFailedAt < 0f) _transferFailedAt = now;
                else if (now - _transferFailedAt >= 0.5f)
                {
                    string reason = string.IsNullOrEmpty(LastNotice)
                        ? "The host's world could not be received or loaded." : LastNotice;
                    _activeJoinTarget = null;
                    _transferFailedAt = -1f;
                    Plugin.Logger.LogWarning("[Coop] Join stopped: the host's world was not received or loaded");
                    TeardownSession("join-failed", saveClientProfile: true);
                    if (Reconnect.Active && Reconnect.OnAttemptFailed(Time.unscaledTime))
                    {
                        JoinFailure = "";
                        Notice("Reconnect attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + " failed. Retrying...");
                    }
                    else
                    {
                        Reconnect.Cancel();
                        JoinFailure = reason;
                        if (_menuUI != null) _menuUI.Visible = true;
                    }
                }
            }
            else _transferFailedAt = -1f;

            if (_pendingWorldJoin != null && _menuUI != null && _menuUI.JoinConfirmationAccepted)
            {
                System.Action join = _pendingWorldJoin;
                _pendingWorldJoin = null;
                _pendingJoinTarget = null;
                _menuUI.JoinConfirmationAccepted = false;
                BeginWorldJoin(join);
            }
        }

        /// <summary>The host closed the session, removed this player, or the link dropped. The
        /// transport then reports Failed and keeps the Client role, and most of <c>Sync/</c> tells a
        /// guest by the role alone: left like that, every action of the player went on as a request
        /// to a host that was gone, so nothing in the world answered. The session is closed here the
        /// way the Disconnect button closes it, which hands the world back to the local game, and
        /// the player is told why. An attempt that never became a session is not this case: it ends
        /// in <see cref="TickJoinFlow"/> with its own screen.</summary>
        private void EndLostSession()
        {
            if (Net.Role != Role.Client) return;
            if (Net.State != LinkState.Failed && Net.State != LinkState.Rejected) return;
            if (_activeJoinTarget != null || JoinFailure.Length > 0) return;

            JoinTarget lostTarget = _sessionJoinTarget;
            bool rejected = Net.State == LinkState.Rejected;
            string discReason = Net.LastDisconnectReason ?? "";
            string host = lostTarget != null ? lostTarget.Label : Net.HostLabel;
            string detail = Net.LastError ?? "";
            string reason =
                !string.IsNullOrEmpty(discReason) ? discReason
                : detail.IndexOf("RemoteConnectionClose", System.StringComparison.OrdinalIgnoreCase) >= 0 ? "the host closed the session"
                : detail.IndexOf("Timeout", System.StringComparison.OrdinalIgnoreCase) >= 0 ? "the connection to the host was lost"
                : detail.Length > 0 ? detail : "the connection ended";
            Plugin.Logger.LogWarning("[Coop] Session lost (" + Net.State + "): " + detail);
            TeardownSession("session-lost", saveClientProfile: true);

            if (lostTarget != null && AutoReconnectController.ShouldAutoReconnect(
                Plugin.Cfg.AutoReconnect.Value, true, false, rejected, discReason, detail))
            {
                Reconnect.Arm(lostTarget, Plugin.Cfg.AutoReconnectAttempts.Value, Plugin.Cfg.AutoReconnectDelaySec.Value, Time.unscaledTime);
                string reconnectText = "Connection to " + host + " lost. Reconnecting automatically...";
                Notice(reconnectText);
                _notifications?.Add(reconnectText, 8f);
                if (_menuUI != null) _menuUI.Visible = true;
                return;
            }

            string text = "Session" + (string.IsNullOrEmpty(host) ? "" : " with " + host) + " ended: " + reason + ".";
            Notice(text + (_inHostWorldCopy && GameState.playing
                ? " You are still in a copy of the host's world and can go on playing alone; your character's progress is kept in your guest profile."
                : ""));
            _notifications?.Add(text, 12f);
            if (_menuUI != null) _menuUI.Visible = true;
        }

        private string ResolveHostDisplayName(JoinTarget target)
        {
            foreach (var member in Net.RosterRaw)
                if (member.IsHost && !string.IsNullOrWhiteSpace(member.Name)) return member.Name.Trim();
            if (target != null && target.Transport == JoinTransport.Steam && ulong.TryParse(target.Address, out ulong sid))
            {
                string steamName = SteamLink.NameOf(sid);
                if (!string.IsNullOrWhiteSpace(steamName)) return steamName.Trim();
            }
            return target != null ? (target.HostName ?? "") : "";
        }

        private static void SaveSuccessfulJoin(JoinTarget target)
        {
            Plugin.Cfg.LastJoinWasSteam.Value = target.Transport == JoinTransport.Steam;
            if (target.Transport == JoinTransport.Lan)
            {
                Plugin.Cfg.LastJoinAddress.Value = target.Address;
                Plugin.Cfg.LastJoinPort.Value = target.Port;
            }
            else
            {
                // Steam may not know the name yet; an older one of the same host is better than none.
                string name = target.HostName.Length > 0 ? target.HostName : SteamLink.NameOf(ulong.Parse(target.Address));
                if (!string.IsNullOrEmpty(name)) Plugin.Cfg.LastJoinPlayerName.Value = name;
                else if (Plugin.Cfg.LastJoinSteamId.Value != target.Address) Plugin.Cfg.LastJoinPlayerName.Value = "";
                Plugin.Cfg.LastJoinSteamId.Value = target.Address;
            }
        }

        /// <summary>A broken subsystem usually throws every single frame — log the first few in full,
        /// then only occasionally, so the log stays readable instead of becoming one stack trace.</summary>
        private static void ReportStepFailure(SyncStep step, System.Exception e)
        {
            Plugin.Logger.ReportError("[Coop] " + step.Name + " failed", e, ref step.Failures);
        }

        private int _gateExpiries, _oversizedPackets;

        private void OnGameMessage(MsgType type, INetMessage msg, LiteNetLib.NetPeer fromPeer)
        {
            // Pause control stays live through other subsystems' buffering windows.
            if (type == MsgType.PauseRequest)
            {
                if (Net.Role == Role.Host && CanUseWorldPause) Pause.SetManual(((PauseRequestMsg)msg).Paused);
                return;
            }
            if (type == MsgType.PauseState)
            {
                if (Net.Role == Role.Client)
                {
                    var state = (PauseStateMsg)msg;
                    HostPause.OnState(state);
                    Env.OnPauseState(state);
                }
                return;
            }
            if (type == MsgType.VoiceData)
            {
                Voice?.OnRemoteVoice((VoiceDataMsg)msg, fromPeer);
                return;
            }
            Items.BeforeReceive(type, msg);
            if (Shipyard.Defer(type, msg, fromPeer)) return;
            switch (type)
            {
                case MsgType.CrewNote:
                    CrewMusic.Receive((CrewNoteMsg)msg, fromPeer); break;
                case MsgType.HookAttachment:
                    HooksHangMoreCompat.OnRemoteAttachment((HookAttachmentMsg)msg, fromPeer); break;
                case MsgType.SailDamage:
                    SailDamageCompat.OnRemote((SailDamageMsg)msg, fromPeer); break;
                case MsgType.PetState:
                case MsgType.PetRequest:
                    FurstMateCompat.Receive((PetMessage)msg, fromPeer); break;
                case MsgType.PostalBoardRequest:
                    PostalExpansionCompat.OnBoardRequest((PostalBoardRequestMsg)msg, fromPeer); break;
                case MsgType.PostalBoard:
                    PostalExpansionCompat.OnBoard((PostalBoardMsg)msg); break;
                case MsgType.ClotheslineRequest:
                    ClotheslineCompat.OnRequest((ClotheslineRequestMsg)msg, fromPeer); break;
                case MsgType.ClotheslineState:
                    ClotheslineCompat.OnState((ClotheslineStateMsg)msg); break;
                case MsgType.BetterPortsDock:
                    BetterPortsDockSync.OnRemote((BetterPortsDockMsg)msg, fromPeer); break;
                case MsgType.OvenDoorRequest:
                    BetterStovesDoorCompat.OnRequest((OvenDoorRequestMsg)msg, fromPeer); break;
                case MsgType.VittlesAction:
                    VittlesCompat.OnAction((VittlesActionMsg)msg, fromPeer); break;
                case MsgType.VittlesPourRequest:
                    BetterStovesCompat.OnVittlesPour((VittlesPourRequestMsg)msg, fromPeer); break;
                case MsgType.SoupMugState:
                    BetterStovesCompat.OnRemote((SoupMugStateMsg)msg, fromPeer); break;
                case MsgType.BoatColorState:
                    BoatColorsCompat.OnRemote((BoatColorStateMsg)msg, fromPeer); break;
                case MsgType.TarpState:
                    TentandPlankCompat.OnRemote((TarpStateMsg)msg, fromPeer); break;
                case MsgType.KeepsakeState:
                    SailorsKeepsakesCompat.OnRemote((KeepsakeStateMsg)msg, fromPeer); break;
                case MsgType.PlayerHomeState:
                    PlayerHomeCompat.OnRemote((PlayerHomeStateMsg)msg, fromPeer); break;
                case MsgType.FishingBoatState:
                    BetterNpcBoatsCompat.OnRemote((FishingBoatStateMsg)msg); break;
                case MsgType.EncounterState:
                    RandomEncountersCompat.OnRemote((EncounterStateMsg)msg); break;
                case MsgType.SeaLife:
                    SeaLifeCompat.Receive((SeaLifeMsg)msg); break;
                case MsgType.LeopardState:
                    LeopardCompat.OnRemote((LeopardStateMsg)msg, fromPeer); break;
                case MsgType.AlarmClockState:
                    AlarmClockCompat.OnRemote((AlarmClockStateMsg)msg, fromPeer); break;
                case MsgType.EconomicEventsState:
                    EconomicEventsCompat.OnRemote((EconomicEventsStateMsg)msg, fromPeer); break;
                case MsgType.ThrowingHookPull:
                    ThrowingHooksCompat.OnPull((ThrowingHookPullMsg)msg, fromPeer); break;
                case MsgType.SailPaint:
                    SailCustomizationCompat.Receive((SailPaintMsg)msg, fromPeer); break;
                case MsgType.DiceRequest:
                case MsgType.DiceState:
                case MsgType.DiceResult:
                case MsgType.DiceBaseline:
                case MsgType.DiceJournal:
                    Dice.Receive(msg, fromPeer); break;
                case MsgType.ModManifest:
                    Mods.OnManifest((ModManifestMsg)msg); break;
                case MsgType.ModSyncResult:
                    Mods.OnResult((ModSyncResultMsg)msg, fromPeer); break;
#if !THUNDERSTORE
                case MsgType.ModFileRequest:
                    Mods.OnFileRequest((ModFileRequestMsg)msg, fromPeer); break;
                case MsgType.ModFileChunk:
                    Mods.OnFileChunk((ModFileChunkMsg)msg); break;
                case MsgType.ModFileEnd:
                    Mods.OnFileEnd((ModFileEndMsg)msg); break;
#endif
                case MsgType.PlayerState:
                    Players.OnPlayerState((PlayerStateMsg)msg, fromPeer);
                    break;
                case MsgType.SessionRoster:
                    // Handled in CoopNet.
                    break;
                case MsgType.BoatState:
                    Boats.OnBoatState((BoatStateMsg)msg, fromPeer);
                    break;
                case MsgType.EnvState:
                    Env.OnEnvState((EnvStateMsg)msg, fromPeer);
                    break;
                case MsgType.ControlState:
                    Controls.OnControlState((ControlStateMsg)msg, fromPeer);
                    break;
                case MsgType.AnchorState:
                    Anchor.OnAnchorState((AnchorStateMsg)msg, fromPeer);
                    break;
                case MsgType.AnchorRequest:
                    Anchor.OnAnchorRequest((AnchorRequestMsg)msg, fromPeer);
                    break;
                case MsgType.MooringState:
                    Mooring.OnMooringState((MooringStateMsg)msg, fromPeer);
                    break;
                case MsgType.BoatDamageState:
                    Damage.OnDamageState((BoatDamageStateMsg)msg, fromPeer);
                    break;
                case MsgType.MooringRequest:
                    Mooring.OnMooringRequest((MooringRequestMsg)msg, fromPeer);
                    break;
                case MsgType.SteerRequest:
                    Controls.OnSteerRequest((SteerRequestMsg)msg, fromPeer);
                    break;
                case MsgType.ControlRequest:
                    Controls.OnControlRequest((ControlRequestMsg)msg, fromPeer);
                    break;
                case MsgType.ControlEvent:
                    Interactions.OnControlEvent((ControlEventMsg)msg, fromPeer);
                    break;
                case MsgType.HatchSnapshot:
                    Interactions.OnHatchSnapshot((HatchSnapshotMsg)msg, fromPeer);
                    break;
                case MsgType.PumpStroke:
                    Damage.OnPumpStroke((PumpStrokeMsg)msg, fromPeer);
                    break;
                case MsgType.DamageRequest:
                    Damage.OnDamageRequest((DamageRequestMsg)msg, fromPeer);
                    break;
                case MsgType.PushRequest:
                    Interactions.OnPushRequest((PushRequestMsg)msg, fromPeer);
                    break;
                case MsgType.OarStroke:
                    Interactions.OnOarStroke((OarStrokeMsg)msg, fromPeer);
                    break;
                case MsgType.LightState:
                    Lights.OnLightState((LightStateMsg)msg, fromPeer);
                    break;
                case MsgType.LightRequest:
                    Lights.OnLightRequest((LightRequestMsg)msg, fromPeer);
                    break;
                case MsgType.ItemOperationRequest:
                    Items.OnOperationRequest((ItemOperationRequestMsg)msg, fromPeer); break;
                case MsgType.ItemOperationResult:
                    Items.OnOperationResult((ItemOperationResultMsg)msg, fromPeer); break;
                case MsgType.WheelLockRequest:
                    Controls.OnWheelLockRequest((WheelLockRequestMsg)msg, fromPeer); break;
                case MsgType.MooringCarryRequest:
                    Mooring.OnCarryRequest((MooringCarryRequestMsg)msg, fromPeer); break;
                case MsgType.MooringCarryState:
                    Mooring.OnCarryState((MooringCarryStateMsg)msg, fromPeer); break;
                case MsgType.InstrumentRequest:
                    Items.OnInstrumentRequest((InstrumentRequestMsg)msg, fromPeer); break;
                case MsgType.InstrumentState:
                    Items.OnInstrumentState((InstrumentStateMsg)msg, fromPeer); break;
                case MsgType.OrbRequest:
                    WindTotem.OnOrbRequest((OrbRequestMsg)msg, fromPeer); break;
                case MsgType.HouseDoor:
                    HouseDoors.OnHouseDoor((HouseDoorMsg)msg, fromPeer); break;
                case MsgType.OrbState:
                    WindTotem.OnOrbState((OrbStateMsg)msg, fromPeer); break;
                case MsgType.DirtRequest:
                    Dirt.OnRequest((DirtRequestMsg)msg, fromPeer); break;
                case MsgType.DirtState:
                    Dirt.OnState((DirtStateMsg)msg, fromPeer); break;
                case MsgType.ChartRequest:
                    Charts.OnRequest((ChartRequestMsg)msg, fromPeer); break;
                case MsgType.ChartState:
                    Charts.OnState((ChartStateMsg)msg, fromPeer); break;
                case MsgType.ChartCursor:
                    Charts.OnCursor((ChartCursorMsg)msg, fromPeer); break;
                case MsgType.ItemState:
                    Items.OnItemState((ItemStateMsg)msg, fromPeer);
                    break;
                case MsgType.ItemRequest:
                    Items.OnItemRequest((ItemRequestMsg)msg, fromPeer);
                    break;
                case MsgType.SpawnObject:
                    Items.OnSpawnObject((SpawnObjectMsg)msg, fromPeer);
                    break;
                case MsgType.DespawnObject:
                    Items.OnDespawnObject((DespawnObjectMsg)msg, fromPeer);
                    break;
                case MsgType.ItemExtra:
                    Items.OnItemExtraState((ItemExtraStateMsg)msg, fromPeer);
                    break;
                case MsgType.WindRequest:
                    WindTotem.OnWindRequest((WindRequestMsg)msg, fromPeer);
                    break;
                case MsgType.FishCatch:
                    Items.OnFishCatch((FishCatchMsg)msg, fromPeer);
                    break;
                case MsgType.RodState:
                    Items.OnRodState((RodStateMsg)msg, fromPeer);
                    break;
                case MsgType.WavePhases:
                    CrestWater.OnWavePhases((WavePhasesMsg)msg);
                    break;
                case MsgType.NpcBoatState:
                    NpcBoats.OnNpcBoatState((NpcBoatStateMsg)msg, fromPeer);
                    break;
                case MsgType.StormState:
                    Storms.OnStormState((StormStateMsg)msg, fromPeer);
                    break;
                case MsgType.ClimateState:
                    Storms.OnClimateState((ClimateStateMsg)msg);
                    break;
                case MsgType.SleepState:
                    Sleep.OnSleepState((SleepStateMsg)msg, fromPeer);
                    break;
                case MsgType.SleepRequest:
                    Sleep.OnSleepRequest((SleepRequestMsg)msg, fromPeer);
                    break;
                case MsgType.SleepPresence:
                    Sleep.OnSleepPresence((SleepPresenceMsg)msg, fromPeer);
                    break;
                case MsgType.MissionJournal:
                    Missions.OnMissionJournal((MissionJournalMsg)msg, fromPeer);
                    break;
                case MsgType.MissionReward:
                    Missions.OnMissionReward((MissionRewardMsg)msg, fromPeer);
                    break;
                case MsgType.MoneyTransfer:
                    Wallet.OnMoneyTransfer((MoneyTransferMsg)msg, fromPeer);
                    break;
                case MsgType.MoneyOffer:
                    Wallet.OnMoneyOffer((MoneyOfferMsg)msg, fromPeer);
                    break;
                case MsgType.WalletState:
                    Wallet.OnWalletState((WalletStateMsg)msg);
                    break;
                case MsgType.WalletDelta:
                    Wallet.OnWalletDelta((WalletDeltaMsg)msg, fromPeer);
                    break;
                case MsgType.EconomyState:
                    Markets.OnEconomyState((EconomyStateMsg)msg);
                    break;
                case MsgType.FinancedCargo:
                    FinancedCargo.Receive((FinancedCargoMsg)msg);
                    break;
                case MsgType.OfficeState:
                    Offices.Receive((OfficeStateMsg)msg);
                    break;
                case MsgType.TradeSale:
                    Items.OnTradeSale((TradeSaleMsg)msg, fromPeer);
                    break;
                case MsgType.TradePurchase:
                    Items.OnTradePurchase((TradePurchaseMsg)msg, fromPeer);
                    break;
                case MsgType.TradeSaleReceipt:
                    Items.OnTradeSaleReceipt((TradeSaleReceiptMsg)msg, fromPeer);
                    break;
                case MsgType.EconomyDelta:
                    Markets.OnEconomyDelta((EconomyDeltaMsg)msg, fromPeer);
                    break;
                case MsgType.ShopTaken:
                    Shop.OnShopTaken((ShopTakenMsg)msg, fromPeer);
                    break;
                case MsgType.ForageTaken:
                    Forage.OnForageTaken((ForageTakenMsg)msg, fromPeer);
                    break;
                case MsgType.BeltState:
                    Belts.OnBeltState((BeltStateMsg)msg, fromPeer);
                    break;
                case MsgType.MissionAccept:
                    Missions.OnMissionAccept((MissionAcceptMsg)msg, fromPeer);
                    break;
                case MsgType.MissionAbandon:
                    Missions.OnMissionAbandon((MissionAbandonMsg)msg, fromPeer);
                    break;
                case MsgType.ResyncRequest:
                    if (Net.Role == Role.Host && Net.PlayerNetIdForPeer(fromPeer) != 0)
                    {
                        var resync = (ResyncRequestMsg)msg;
                        switch (resync.Domain)
                        {
                            case ResyncDomain.Controls: Controls.Resync(resync.BoatIndex); break;
                            case ResyncDomain.Anchor: Anchor.Resync(resync.BoatIndex); break;
                            case ResyncDomain.Mooring: Mooring.Resync(resync.BoatIndex); break;
                            case ResyncDomain.Damage: Damage.Resync(resync.BoatIndex); break;
                            // Orbs are not resent here: a client asks for each orb when it binds it.
                            case ResyncDomain.World: Storms.Resync(); Items.ResyncInstruments(); EconomicEventsCompat.ResyncTo(fromPeer); break;
                        }
                    }
                    break;
                case MsgType.MissionDeliver:
                    Missions.OnMissionDeliver((MissionDeliverMsg)msg, fromPeer);
                    break;
                case MsgType.MissionDeliverResult:
                    Missions.OnMissionDeliverResult((MissionDeliverResultMsg)msg, fromPeer);
                    break;
                case MsgType.RefitRequest:
                    Shipyard.OnRefitRequest((RefitRequestMsg)msg, fromPeer); break;
                case MsgType.RefitState:
                    Shipyard.OnRefitState((RefitStateMsg)msg, fromPeer); break;
                case MsgType.BoatPurchase:
                    Shipyard.OnBoatPurchase((BoatPurchaseMsg)msg, fromPeer);
                    break;
                case MsgType.AvatarChange:
                    HandleAvatarChange((AvatarChangeMsg)msg, fromPeer);
                    break;
                case MsgType.PlayerSound:
                    PlayerSounds.OnMessage((PlayerSoundMsg)msg, fromPeer);
                    break;
                case MsgType.SaveSnapshotBegin:
                    SaveTransfer.OnBegin((SaveSnapshotBeginMsg)msg);
                    break;
                case MsgType.SaveSnapshotChunk:
                    SaveTransfer.OnChunk((SaveSnapshotChunkMsg)msg);
                    break;
                case MsgType.SaveSnapshotEnd:
                    SaveTransfer.OnEnd((SaveSnapshotEndMsg)msg);
                    break;
                case MsgType.ClientWorldLoaded:
                    if (Net.Role == Role.Host)
                    {
                        uint netId = Net.PlayerNetIdForPeer(fromPeer);
                        Plugin.Logger.LogInfo("[Coop] Client NetId=" + netId + " loaded world: " +
                                              (((ClientWorldLoadedMsg)msg).Ok ? "ok" : "with error"));
                        Net.SetMemberState(netId, ((ClientWorldLoadedMsg)msg).Ok
                            ? MemberJoinState.Ready
                            : MemberJoinState.Failed);
                        if (((ClientWorldLoadedMsg)msg).Ok && netId != 0)
                        {
                            Shipyard.SendBaseline(fromPeer);
                            FinancedCargo.SendBaseline(fromPeer);
                            Offices.SendBaseline(fromPeer);
                            Items.SendTradeSaleBaseline(fromPeer);
                            HooksHangMoreCompat.ResyncTo(fromPeer);
                            SailDamageCompat.ResyncTo(fromPeer);
                            FurstMateCompat.ResyncTo(fromPeer);
                            BetterStovesCompat.ResyncTo(fromPeer);
                            BetterPortsDockSync.ResyncTo(fromPeer);
                            ClotheslineCompat.ResyncTo(fromPeer);
                            BoatColorsCompat.ResyncTo(fromPeer);
                            TentandPlankCompat.ResyncTo(fromPeer);
                            SailorsKeepsakesCompat.ResyncTo(fromPeer);
                            PlayerHomeCompat.ResyncTo(fromPeer);
                            RandomEncountersCompat.ResyncTo(fromPeer);
                            SeaLifeCompat.ResyncTo(fromPeer);
                            LeopardCompat.ResyncTo(fromPeer);
                            AlarmClockCompat.ResyncTo(fromPeer);
                            EconomicEventsCompat.ResyncTo(fromPeer);
                            SailCustomizationCompat.ResyncTo(fromPeer);
                            Interactions.SendInitialHatches(fromPeer);
                            Sleep.SendBaseline(fromPeer);
                            Missions.SendBaseline(fromPeer);
                            HouseDoors.SendBaseline(fromPeer);
                            Dice.SendBaseline(netId);
                            Net.BroadcastNotice(GameplayNoticeKind.PlayerReady, netId);
                        }
                        Pause.Release(netId);
                        if (((ClientWorldLoadedMsg)msg).Ok && netId != 0)
                            Net.SendToPlayer(netId, CaptureWorldPause(), LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                    break;
            }
        }

        /// <summary>True while one join owns the host: from taking the queue slot until the transfer
        /// coroutine finishes. See <see cref="JoinInFlight"/> for the other half of the window.</summary>
        private bool _streamingSave;

        /// <summary>The host is writing its world for a joining client; the game cannot save with
        /// its clock stopped, so nothing else may stop it now.</summary>
        public bool SavingForJoin => _streamingSave;
        private float _streamingSaveDeadline;

        /// <summary>
        /// Ownership token for the queue slot. A coroutine may still be running long after the slot was
        /// force-released (teardown, timeout) — without this, its <c>finally</c> would land later and
        /// clear the slot belonging to a *different*, still-active join, letting two of them run the
        /// "save the world while the clock may be stopped" path at once.
        /// </summary>
        private int _streamingSaveEpoch;
        private int _sessionGen;

        /// <summary>Ceiling on how long one join may hold the queue. Generous: the inner routine can
        /// legitimately spend 15 s waiting for a save window plus 10 s for the write, then transfer.</summary>
        private const float StreamSaveTimeoutSec = 60f;

        private bool StreamQueueAborted(LiteNetLib.NetPeer peer, int sessionGen) =>
            Net == null || Net.Role != Role.Host || sessionGen != _sessionGen ||
            peer == null || peer.ConnectionState != LiteNetLib.ConnectionState.Connected;

        private bool AbortIfSaveStopped(LiteNetLib.NetPeer peer, uint netId, int sessionGen, int epoch)
        {
            if (StreamQueueAborted(peer, sessionGen)) return true;
            if (_streamingSaveEpoch == epoch) return false;
            Plugin.Logger.LogWarning("[Coop] Save transfer for NetId=" + netId +
                                     " timed out or was superseded - disconnecting client");
            Net.SetMemberState(netId, MemberJoinState.Failed);
            Net.DisconnectPlayer(netId, "World transfer timed out.", kicked: false);
            return true;
        }

        /// <summary>
        /// Is a join still occupying the host? True while the save is being produced/sent, and then
        /// while the join-freeze is up.
        ///
        /// The freeze half matters as much as the transfer half, and used to be missing: the flag was
        /// dropped the instant the bytes went out, but <see cref="Pause"/> stays held until that client
        /// reports <c>ClientWorldLoaded</c> — up to 120 s. A second joiner sailed straight through the
        /// queue and called <c>SaveGame</c> with <c>timeScale == 0</c>, which is the very deadlock this
        /// serialization exists to prevent. <see cref="JoinPause"/> already owns that window (it has its
        /// own timeout, is refcounted per client and is cleared on teardown), so asking it is both
        /// correct and free of new lifetime state.
        ///
        /// The transfer half self-expires: a coroutine killed mid-flight (scene teardown, the object
        /// going away) may never run its <c>finally</c>, and a flag stuck true used to mean every future
        /// join in the process hung forever on the wait below — silently, with logging off.
        /// </summary>
        private bool JoinInFlight()
        {
            if (_streamingSave && Time.realtimeSinceStartup >= _streamingSaveDeadline)
            {
                Plugin.Logger.LogWarning("[Coop] Save-stream slot was never released within " +
                                         StreamSaveTimeoutSec + " s - clearing it so joins keep working");
                ResetJoinStreaming();
            }
            return _streamingSave || (SaveTransfer != null && SaveTransfer.Sending) || (Pause != null && Pause.Technical);
        }

        /// <summary>Teardown: drop the queue slot so a later session does not inherit a stuck join.</summary>
        private void ResetJoinStreaming()
        {
            _streamingSave = false;
            _streamingSaveDeadline = 0f;
            _streamingSaveEpoch++;
        }

        /// <summary>
        /// Serializes joins. With MaxClients &gt; 1 two clients can hand-shake moments apart, and the two
        /// coroutines then interleave: client A takes the join-freeze (<c>timeScale = 0</c>) while
        /// client B is still waiting for a save window and asks the game to save — the exact "save while
        /// the clock is stopped" deadlock the ordering fix below was meant to remove. B would burn its
        /// 15 s + 10 s waits and then the pause's 120 s safety timeout. One at a time.
        ///
        /// <c>yield return null</c> resumes on the next frame regardless of <c>timeScale</c>, so this
        /// wait still progresses while the host is frozen for the client ahead in the queue.
        /// </summary>
        private bool RejectChangedMooringTable(LiteNetLib.NetPeer peer, uint netId)
        {
            if (Net.SnapshotMooringsMatch(peer)) return false;
            const string reason = "The registered dock table changed since joining. Reconnect before loading the world.";
            Notice(reason);
            Net.SetMemberState(netId, MemberJoinState.Failed);
            Net.DisconnectPlayer(netId, reason, kicked: false);
            return true;
        }

        private IEnumerator StreamSaveToClient(LiteNetLib.NetPeer peer, uint netId)
        {
            int sessionGen = _sessionGen;
            if (StreamQueueAborted(peer, sessionGen)) yield break;
            if (JoinInFlight())
                Plugin.Logger.LogInfo("[Coop] NetId=" + netId + " is queued behind another join");
            Net.SetMemberState(netId, MemberJoinState.Queued);
            while (JoinInFlight())
            {
                // A peer that gives up or a session that ends while queued must not keep the next one waiting.
                if (StreamQueueAborted(peer, sessionGen))
                {
                    if (Net != null && Net.Role == Role.Host && sessionGen == _sessionGen)
                        Plugin.Logger.LogWarning("[Coop] Client NetId=" + netId + " left while queued for the world transfer");
                    yield break;
                }
                yield return null;
            }
            if (StreamQueueAborted(peer, sessionGen)) yield break;

            _streamingSave = true;
            Net.SetMemberState(netId, MemberJoinState.ReceivingWorld);
            _streamingSaveDeadline = Time.realtimeSinceStartup + StreamSaveTimeoutSec;
            int epoch = ++_streamingSaveEpoch;
            try { yield return StreamSaveToClientInner(peer, netId, epoch, sessionGen); }
            finally { if (_streamingSaveEpoch == epoch) _streamingSave = false; }
        }

        /// <summary>
        /// Host side: when a client finishes the handshake, save the host's world fresh (so the client
        /// gets the up-to-date economy/objects/position), then stream the save file to that client.
        ///
        /// The join hold begins after the save is on disk, covering the window from snapshot
        /// transmission to the client entering the world. If a manual pause overlaps the save,
        /// it may finish under that pause; a blocked save waits for a player to resume.
        /// </summary>
        private IEnumerator StreamSaveToClientInner(LiteNetLib.NetPeer peer, uint netId, int epoch, int sessionGen)
        {
            // Give the handshake a frame to settle.
            yield return null;
            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;

            if (!GameState.playing)
            {
                // Without a loaded world SaveSlots.currentSlot points at an arbitrary slot —
                // never stream that to a client.
                Plugin.Logger.LogError("[Coop] Host is not in-game (save not loaded) - world was not sent to client. " +
                                       "Load a save before accepting clients.");
                Notice("Client rejected: this host has no world loaded. Load a save, then host again.");
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "Host has no world loaded.", kicked: false);
                yield break;
            }

            FurstMateCompat.PrepareHostSave(peer);
            Items.PrepareTradeSaleWorld(peer);
            while (Plugin.Cfg.ForceHostSaveOnJoin.Value && SaveLoadManager.instance != null)
            {
                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                // SaveGame silently refuses while busy / in bed / in shipyard / not ready — wait for a
                // window where it can run, then verify it really started (DoSaveGame flips its private
                // 'busy' flag synchronously inside the SaveGame call).
                bool started = false;
                for (float t = 0f; !started && t < 15f; t += Time.unscaledDeltaTime)
                {
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    if (SaveLoadManager.readyToSave && !SaveTransferSync.HostSaveBusy() &&
                        !GameState.inBed && !GameState.currentShipyard)
                    {
                        try { SaveLoadManager.instance.SaveGame(compressed: true); }
                        catch (System.Exception e)
                        {
                            Plugin.Logger.LogWarning("[Coop] Forced host save failed: " + e.Message);
                            break;
                        }
                        started = SaveTransferSync.HostSaveBusy();
                    }
                    if (!started) yield return null;
                }

                if (started)
                {
                    // Wait for DoSaveGame to finish writing the file (timeout guards a stuck save).
                    for (float t = 0f; SaveTransferSync.HostSaveBusy() && t < 10f; t += Time.unscaledDeltaTime)
                    {
                        if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                        yield return null;
                    }
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    yield return new WaitForEndOfFrame();
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    if (!SaveTransferSync.HostSaveBusy()) break;
                }

                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                if (!Pause.Manual)
                {
                    Plugin.Logger.LogWarning("[Coop] Could not finish a fresh save for the joining player - using the last save on disk");
                    break;
                }

                Notice("A player is waiting for a save. Resume the world to let them join.");
                Net.SetMemberState(netId, MemberJoinState.WaitingForResume);
                while (Pause.Manual)
                {
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    _streamingSaveDeadline = Time.realtimeSinceStartup + StreamSaveTimeoutSec;
                    yield return null;
                }
                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                Net.SetMemberState(netId, MemberJoinState.ReceivingWorld);
            }

            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
            if (SavePatches.CurrentSlotSaveFailed)
            {
                Notice("The last save failed. Save this world again before a player can join.");
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "The host's last save failed.", kicked: false);
                yield break;
            }
            byte[] bytes = SaveTransferSync.ReadHostSaveBytes();
            // Length check matters as much as null: SendSaveTo silently returns on an empty array, and
            // with the pause taken just below that would freeze the host until the 120 s safety timeout,
            // because no client would ever report ClientWorldLoaded.
            if (bytes == null || bytes.Length == 0)
            {
                Plugin.Logger.LogError("[Coop] No host save available to send to client (" +
                                       (bytes == null ? "unreadable" : "empty file") + ")");
                Notice("Could not read this host's save file - the world was not sent to the client.");
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "Host could not read its save file.", kicked: false);
                yield break;
            }
            if (peer == null || peer.ConnectionState != LiteNetLib.ConnectionState.Connected)
            {
                Plugin.Logger.LogWarning("[Coop] Client disconnected before save transfer");
                yield break;
            }
            // Commit point. Everything above is read-only; below we freeze the host and put bytes on the
            // wire. If the session was torn down or our slot was force-released while we waited for the
            // save (up to 25 s of yields), do neither — a freeze taken here would have no client left to
            // release it and would sit until the 120 s safety timeout.
            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;

            if (RejectChangedMooringTable(peer, netId)) yield break;
            if (!SaveTransfer.TryPrepareWorldCompatibility(out byte[] worldCompatibility, out string compatibilityProblem))
            {
                Notice(compatibilityProblem);
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, compatibilityProblem, kicked: false);
                yield break;
            }

            // Compress off the main thread BEFORE freezing the world for other connected players.
            _streamingSaveDeadline = Time.realtimeSinceStartup + StreamSaveTimeoutSec;
            var packTask = System.Threading.Tasks.Task.Run(() => SaveCompression.Pack(bytes));
            while (!packTask.IsCompleted)
            {
                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                yield return null;
            }
            if (packTask.IsFaulted)
            {
                var ex = packTask.Exception;
                Plugin.Logger.LogWarning("[SaveTransfer] Save compression faulted: " + (ex?.GetBaseException().Message ?? "unknown error"));
            }
            if (peer == null || peer.ConnectionState != LiteNetLib.ConnectionState.Connected)
            {
                Plugin.Logger.LogWarning("[Coop] Client disconnected while preparing save transfer");
                yield break;
            }
            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
            // Packing yielded to the game. A mod or scene reload could have changed the table;
            // do the final main-thread check immediately before pausing and putting bytes on the wire.
            if (RejectChangedMooringTable(peer, netId)) yield break;
            byte[] packed = packTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? packTask.Result : null;

            bool held = false;
            try
            {
                // The snapshot is ready and about to go out — freeze now so items/anchor/moorings/waves
                // still match it by the time the client is standing in the world.
                if (Plugin.Cfg.PauseHostOnJoin.Value && GameState.playing)
                {
                    Pause.Hold(netId);
                    held = true;
                }

                SaveTransfer.SendSaveTo(peer, netId, bytes, packed, worldCompatibility);
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogError("[SaveTransfer] Starting world transfer failed for NetId=" + netId + ": " + e);
                SaveTransfer?.ClearRemoteActor(netId);
                if (held) Pause.Release(netId);
                Notice("World transfer failed: " + e.Message);
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "Host could not start the world transfer.", kicked: false);
            }
        }

        private void HandleAvatarChange(AvatarChangeMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            Plugin.Logger.LogInfo("[Coop] AvatarChange NetId=" + msg.NetId + " -> '" + msg.BundleFile + "'");
            Players.ApplyAvatarChange(msg.NetId, msg.BundleFile);
        }

        private CoopLog.Repeat _guiFailures;
        private CoopLog.Repeat _emoteFailures;
        private readonly EmoteWheelUI _emoteWheel = new EmoteWheelUI();
        private CoopLog.Repeat _moneyHandFailures;
        private readonly MoneyHandUI _moneyHand = new MoneyHandUI();

        /// <summary>
        /// Колесо жестов доступно только в сессии, в загруженном мире и вне других меню. Уже
        /// открытое колесо само выставляет inCursorMenu, поэтому для него этот флаг не считается.
        /// </summary>
        private bool EmoteWheelAllowed()
        {
            if (CoopKeybinds.SuppressGameplayInput) return false;
            if (Net == null || Net.State != LinkState.Connected || Players == null) return false;
            if (!GameState.playing || GameState.currentlyLoading || GameState.inBed != null) return false;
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
                if (_menuUI != null) _menuUI.Draw();
                Dice?.Input.DrawHint();
                _emoteWheel.Draw();
                _moneyHand.Draw(_emoteWheel);
                if (_notifications != null) _notifications.Draw();
                if (Plugin.Cfg.ConnectionIndicator.Value && _linkHealth.Issue != LinkIssueKind.None && !CoopMenuOpen)
                    DrawLinkWarningBanner();
                if (_overlayVisible) _overlay.Draw();
                if (Plugin.Cfg.EnableDebugPanel.Value) _debugPanel.Draw();
                if (_avatarUI != null) _avatarUI.Draw();
            }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] OnGUI failed", e, ref _guiFailures);
            }
        }

        private static GUIStyle _pausedBanner;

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
            string message = ManualWorldPaused ? "World paused. Use the menu to resume."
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
            if (Plugin.Cfg?.CoopSaveSlot != null)
                Plugin.Cfg.CoopSaveSlot.SettingChanged -= OnCoopSaveSlotChanged;
            AvatarCatalog.FlushPending();
            _avatarUI?.Dispose();
            TeardownSession("destroy", saveClientProfile: true);
            Voice?.Dispose();
            GameMenuPause.Reset();
            LanSearch.Stop();
            SteamLink.Shutdown();
            FurstMateCompat.Unpatch();
            _harmony?.UnpatchSelf();
        }

        private void OnApplicationQuit()
        {
            AvatarCatalog.FlushPending();
            SaveClientProfileBeforeStop("quit");
            SaveProfileAfterSession("quit");
            Voice?.Dispose();
            LanSearch.Stop();
            Net?.Stop();
            SteamLink.Shutdown();
        }

        /// <summary>The profile was written when the session ended; what the guest did in the host's
        /// world after that is added here, before that world is left.</summary>
        private void SaveProfileAfterSession(string reason)
        {
            try
            {
                if (!_inHostWorldCopy || _clientCoopWorldLoaded || Net.Role == Role.Host) return;
                if (!GameState.playing || GameState.currentlyLoading) return;
                if (CoopProfile.SaveFromGame())
                    Plugin.Logger.LogInfo("[Coop] Client profile saved after the session: " + reason);
            }
            catch (System.Exception e) { Plugin.Logger.LogError("[Coop] Profile not saved (" + reason + "): " + e); }
        }

        private void SaveClientProfileBeforeStop(string reason)
        {
            if (_clientProfileSavedOnShutdown) return;
            try
            {
                if (!_clientCoopWorldLoaded) return;
                if (CoopProfile.SaveFromGame())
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
            if (!Plugin.Cfg.EnableDebugPanel.Value) return;
            _debugPanel.Visible = !_debugPanel.Visible;
        }

        public void CloseCompanionMenus()
        {
            CloseAvatarMenu();
            if (_debugPanel != null) _debugPanel.Visible = false;
        }

        private static bool SessionBlocked()
        {
            if (PatchHealth.Blocker == null) return false;
            Plugin.Logger.LogError("[Coop] role=None session refused: required patch set absent: " + PatchHealth.Blocker);
            Notice("Co-op is unavailable with this game version: " + PatchHealth.Blocker + ". See BepInEx/LogOutput.log.");
            return true;
        }

        /// <summary>Mods downloaded in this run are not loaded yet: a new join would only offer them
        /// again. The menu shows the restart notice; this keeps every join path behind it.</summary>
        private bool RestartPending()
        {
#if !THUNDERSTORE
            if (!Mods.RestartRequired) return false;
            Plugin.Logger.LogWarning("[Coop] role=None join refused: mods were installed, the game must be restarted first");
            if (_menuUI != null) _menuUI.Visible = true;
            return true;
#else
            return false;
#endif
        }

        private static void NoticeFaultedPatchSets()
        {
            if (PatchHealth.FaultedSets != null)
                Notice("Not synced in this session (patch failed): " + (PatchHealth.DegradedSets ?? PatchHealth.FaultedSets) + ". See BepInEx/LogOutput.log.");
            else if (PatchHealth.DegradedSets != null)
                Notice("Partial sync in this session (incomplete patches): " + PatchHealth.DegradedSets + ". See BepInEx/LogOutput.log.");
        }

        public void StartHostSession(int port, bool steam = false)
        {
            if (SessionBlocked()) return;
            Reconnect.Cancel();
            if (!GameState.playing || GameState.currentlyLoading)
            {
                Notice("Load a save or start a new game, then open a co-op session.");
                return;
            }
            if (_leavingWorld || _waitingForOwnSave) return;
            Plugin.Logger.LogInfo("[Coop] Starting host via UI" + (steam ? " (Steam + LAN)" : ""));
            ForgetJoinAttempt();
            Voice?.SetMicTest(false);
            TeardownSession("start-host", saveClientProfile: true);
            // Hosting a copy of a host's world makes it this player's own world.
            _inHostWorldCopy = false;
            // A notice describes one past attempt; carrying it into a new session tells the player to
            // fix something that is no longer true.
            ClearNotice();
            AvatarCatalog.FlushPending();
            if (steam) Net.StartSteamHost(port, Plugin.Cfg.SteamFriendsOnly.Value);
            else
            Net.StartHost(port);
            if (Net.Role == Role.Host)
            {
                _sessionGen++;
                GameMenuPause.HandOffToSession();
                Mods.BeginHost();
            }
            NoticeFaultedPatchSets();
        }

        internal JoinTarget FailedJoinTarget => _retryJoinTarget;

        public void StartClientSession(string ip, int port)
        {
            if (!JoinPreferences.TryParseLan(ip, port.ToString(), Net.PlayerName, out JoinTarget target)) { Notice("Invalid LAN address or port."); return; }
            if (SessionBlocked() || RestartPending()) return;
            Reconnect.Cancel();
            if (AlreadyJoining(target)) return;
            if (RequestWorldJoin(() => StartClientSession(ip, port), target)) return;
            BeginJoinAttempt(target);
            AvatarCatalog.FlushPending();
            Plugin.Logger.LogInfo("[Coop] Joining via UI to " + target.Label);
            // A host name is resolved by the transport, and a name that does not resolve throws.
            try { Net.StartClient(target.Address, target.Port); }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[Coop] Join not started: " + e.Message);
                FailJoinAttempt("Could not reach " + target.Label + ": " + e.Message);
                return;
            }
            NoticeFaultedPatchSets();
        }

        internal void JoinTargetDirect(JoinTarget target)
        {
            if (target == null) return;
            Reconnect.Cancel();
            if (target.Transport == JoinTransport.Steam)
            {
                if (!SteamLink.EnsureReady())
                {
                    Notice("Cannot join through Steam: " + SteamLink.Error);
                    return;
                }
                if (ulong.TryParse(target.Address, out ulong steamId))
                    StartSteamClientSession(steamId);
            }
            else
            {
                StartClientSession(target.Address, target.Port);
            }
        }

        internal void TriggerReconnectNow()
        {
            if (!Reconnect.Active) return;
            Reconnect.TriggerNow(Time.unscaledTime);
        }

        internal void CancelReconnect()
        {
            if (!Reconnect.Active && _activeJoinTarget == null) return;
            Reconnect.Cancel();
            if (_activeJoinTarget != null) DisconnectSession("reconnect-cancelled");
            else ClearNotice();
        }

        private void StartReconnectAttempt(JoinTarget target)
        {
            if (target == null || SessionBlocked() || RestartPending())
            {
                Reconnect.Cancel();
                return;
            }
            if (GameState.playing && !_inHostWorldCopy && !GameState.currentlyLoading && !_leavingWorld)
            {
                Reconnect.Cancel();
                return;
            }
            if (GameState.playing && _inHostWorldCopy)
            {
                BeginWorldJoin(() => ConnectReconnectDirect(target));
                return;
            }
            ConnectReconnectDirect(target);
        }

        private void ConnectReconnectDirect(JoinTarget target)
        {
            if (!Reconnect.Active || target == null) return;
            if (target.Transport == JoinTransport.Steam)
            {
                if (!SteamLink.EnsureReady() || !ulong.TryParse(target.Address, out ulong hostId))
                {
                    _retryJoinTarget = target;
                    FailJoinAttempt("Cannot join through Steam: " + SteamLink.Error);
                    return;
                }
                BeginJoinAttempt(target);
                Plugin.Logger.LogInfo("[Coop] Auto-reconnecting over Steam to " + hostId + " (attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + ")");
                Net.StartSteamClient(hostId);
                return;
            }
            BeginJoinAttempt(target);
            Plugin.Logger.LogInfo("[Coop] Auto-reconnecting to " + target.Label + " (attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + ")");
            try { Net.StartClient(target.Address, target.Port); }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[Coop] Reconnect attempt not started: " + e.Message);
                FailJoinAttempt("Could not reach " + target.Label + ": " + e.Message);
            }
        }

        /// <summary>A join asked for while one is running. The same host again is a repeated click or
        /// a repeated Steam callback and changes nothing; while an attempt is still on its way nothing
        /// else is started either. Only a session that is up can be left for another host.</summary>
        private bool AlreadyJoining(JoinTarget target)
        {
            if (Net.Role != Role.Client) return false;
            if (Net.State != LinkState.Connecting && Net.State != LinkState.Handshaking && Net.State != LinkState.Connected) return false;
            JoinTarget current = _activeJoinTarget ?? _sessionJoinTarget;
            if (target.SameHost(current))
            {
                if (_sessionJoinTarget != null) Notice("You are already in this session.");
                return true;
            }
            return _activeJoinTarget != null;
        }

        private void OnCoopSaveSlotChanged(object sender, System.EventArgs e)
        {
            if (SaveTransfer != null && !SaveTransfer.Receiving && !SaveTransfer.ProtectLocalSlot)
                SaveTransfer.CoopSlot = CoopSettingsLogic.ClampSaveSlot(Plugin.Cfg.CoopSaveSlot.Value);
        }

        private void BeginJoinAttempt(JoinTarget target)
        {
            Voice?.SetMicTest(false);
            TeardownSession("start-client", saveClientProfile: true);
            if (SaveTransfer != null)
                SaveTransfer.CoopSlot = CoopSettingsLogic.ClampSaveSlot(Plugin.Cfg.CoopSaveSlot.Value);
            _activeJoinTarget = target;
            _retryJoinTarget = target;
            JoinFailure = "";
            ClearNotice();
            _clientProfileSavedOnShutdown = false;
            _clientCoopWorldLoaded = false;
            Mods.BeginClient();
        }

        private void FailJoinAttempt(string reason)
        {
            _activeJoinTarget = null;
            TeardownSession("join-failed", saveClientProfile: true);
            if (Reconnect.Active && Reconnect.OnAttemptFailed(Time.unscaledTime))
            {
                JoinFailure = "";
                Notice("Reconnect attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + " failed. Retrying...");
                return;
            }
            Reconnect.Cancel();
            JoinFailure = reason;
            if (_menuUI != null) _menuUI.Visible = true;
        }

        private void ForgetJoinAttempt()
        {
            _activeJoinTarget = null;
            _retryJoinTarget = null;
            JoinFailure = "";
        }

        /// <summary>What a Steam join request needs before it becomes a join: Steam itself, the Steam
        /// mode in the menu, and the persona name in place of an untouched default one.</summary>
        private bool PrepareSteamRequest(ulong host)
        {
            if (!SteamLink.EnsureReady())
            {
                Notice("Cannot join through Steam: " + SteamLink.Error);
                return false;
            }
            Plugin.Cfg.UseSteam.Value = true;
            Plugin.Cfg.SteamJoinId.Value = host.ToString();
            // The same rule as the menu's Join: an untouched default name becomes the Steam name.
            string persona = SteamLink.MyName;
            if (Net.PlayerName == "Player" && !string.IsNullOrWhiteSpace(persona)) Net.PlayerName = persona.Trim();
            return true;
        }

        // "Join Game" in the Steam friends list, or an accepted Steam invite. Steam gives the host's id
        // to a running game through a callback, and to a game it starts as command line arguments.
        private const float SteamStartDelay = 3f;      // let the game finish its own start-up first
        private const float SteamJoinPatience = 120f;  // how long a request waits for the title screen
        private bool _steamStartChecked;
        private ulong _steamJoinHost;
        private float _steamJoinSince;
        private float _steamJoinNextTry;
        private CoopLog.Repeat _steamJoinFailures;

        private void TickSteamJoin()
        {
            float now = Time.realtimeSinceStartup;
            if (!_steamStartChecked && now >= SteamStartDelay)
            {
                _steamStartChecked = true;
                ulong launched = SteamJoinLink.Parse(System.Environment.GetCommandLineArgs());
                if (launched != 0UL)
                {
                    Plugin.Logger.LogInfo("[Coop] Started by Steam to join " + launched);
                    _steamJoinHost = launched;
                    _steamJoinSince = now;
                }
                // Steam can deliver a join request only to a game that talks to it. A player who uses
                // the Steam mode gets that from the start, not from the first opening of the menu.
                if (launched != 0UL || Plugin.Cfg.UseSteam.Value) SteamLink.EnsureReady();
            }

            ulong asked = SteamLink.TakeJoinRequest();
            if (asked != 0UL)
            {
                _steamJoinHost = asked;
                _steamJoinSince = now;
                _steamJoinNextTry = 0f;
            }
            if (_steamJoinHost == 0UL || now < _steamJoinNextTry) return;
            _steamJoinNextTry = now + 1f;

            ulong host = _steamJoinHost;
            if (Net.Role == Role.Host)
            {
                _steamJoinHost = 0UL;
                Notice("You are hosting. Stop the session (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ") before joining a friend through Steam.");
                return;
            }
            // From a loaded world the join leaves it first; the request waits for the title screen below.
            if (GameState.playing && !GameState.currentlyLoading && !_leavingWorld)
            {
                // The confirmation in the menu takes the request over; after it the join goes on by
                // itself, so everything the title screen branch below prepares is prepared here.
                _steamJoinHost = 0UL;
                if (!PrepareSteamRequest(host)) return;
                Plugin.Logger.LogInfo("[Coop] Joining " + host + " on a request from Steam, from a loaded world");
                StartSteamClientSession(host);
                return;
            }
            if (_leavingWorld || GameState.currentlyLoading) return;
            // A game started by Steam is still on its way to the title screen.
            if (UnityEngine.Object.FindObjectOfType<StartMenu>() == null)
            {
                if (now - _steamJoinSince > SteamJoinPatience)
                {
                    _steamJoinHost = 0UL;
                    Notice("The Steam join request expired before the main menu appeared. Join from the co-op menu.");
                }
                return;
            }

            _steamJoinHost = 0UL;
            if (!PrepareSteamRequest(host)) return;
            Plugin.Logger.LogInfo("[Coop] Joining " + host + " on a request from Steam");
            StartSteamClientSession(host);
            // Not started when co-op is blocked or a restart is pending; that case has its own notice.
            if (_menuUI != null && Net.Role == Role.Client) _menuUI.ShowSteamJoin(host);
        }

        public void StartSteamClientSession(ulong hostSteamId)
        {
            if (hostSteamId == 0UL) { Notice("Invalid Steam host ID."); return; }
            if (SessionBlocked() || RestartPending()) return;
            Reconnect.Cancel();
            var target = new JoinTarget(JoinTransport.Steam, hostSteamId.ToString(), 0, Net.PlayerName, SteamLink.NameOf(hostSteamId));
            if (AlreadyJoining(target)) return;
            if (RequestWorldJoin(() => StartSteamClientSession(hostSteamId), target)) return;
            BeginJoinAttempt(target);
            AvatarCatalog.FlushPending();
            Plugin.Logger.LogInfo("[Coop] Joining via UI over Steam to " + hostSteamId);
            Net.StartSteamClient(hostSteamId);
            NoticeFaultedPatchSets();
        }

        internal void PauseJoinForPackageRepair()
        {
            if (_activeJoinTarget == null) return;
            string advisory = Mods.PauseForPackageRepair();
            if (advisory == null) return;
            Reconnect.Cancel();
            // The same target remains selected for Retry. Nothing was staged for loading.
            FailJoinAttempt(advisory);
        }

        /// <summary>Repeats the attempt that failed, through the same path as the first one.</summary>
        public void RetryJoin()
        {
            var target = _retryJoinTarget;
            if (target == null) return;
            DisconnectSession("retry");
            if (target.Transport == JoinTransport.Steam) StartSteamClientSession(ulong.Parse(target.Address));
            else StartClientSession(target.Address, target.Port);
        }

        /// <summary>Back on the failure screen: the attempt is over and nothing is repeated.</summary>
        public void DismissJoinFailure()
        {
            DisconnectSession("back");
            _retryJoinTarget = null;
        }

        // The game has no way back to its title screen, and the host's world is loaded through that
        // screen. A join from a loaded world therefore starts the game's scenes over, exactly as the
        // game starts them itself, and repeats the join from the title screen.
        private bool _leavingWorld;
        public bool LeavingWorld => _leavingWorld;
        public bool SavingBeforeJoin => _waitingForOwnSave;

        /// <summary>True when the join was put off until the title screen is back.</summary>
        private bool RequestWorldJoin(System.Action join, JoinTarget target)
        {
            if (_leavingWorld || _waitingForOwnSave || _pendingWorldJoin != null) return true;
            if (!GameState.playing && !GameState.currentlyLoading) return false;
            if (GameState.currentlyLoading)
            {
                Notice("The world is still loading. Join when it has finished.");
                return true;
            }
            _pendingWorldJoin = join;
            _pendingJoinTarget = target;
            if (_menuUI != null)
            {
                _menuUI.ConfirmWorldJoin = true;
                _menuUI.Visible = true;
            }
            return true;
        }

        public void CancelWorldJoin()
        {
            _pendingWorldJoin = null;
            _pendingJoinTarget = null;
            _steamJoinHost = 0UL;
            if (_menuUI != null) _menuUI.ConfirmWorldJoin = false;
            if (_menuUI != null) _menuUI.JoinConfirmationAccepted = false;
            Notice("Join cancelled. Your world was not changed.");
        }

        private void BeginWorldJoin(System.Action join)
        {
            // A host's copy belongs to its host: nothing of it is saved, only the guest's profile.
            if (!_inHostWorldCopy)
            {
                SaveOwnWorldBeforeJoin(join);
                return;
            }
            _leavingWorld = true;
            StartCoroutine(LeaveWorld(join));
        }

        private IEnumerator LeaveWorld(System.Action join)
        {
            if (!Guarded("Leaving the world", PrepareToLeaveWorld))
            {
                Reconnect.Cancel();
                _leavingWorld = false;
                GameMenuPause.ReturnToSolo();
                yield break;
            }
            yield return null;
            for (float t = 0f; t < 10f && SaveTransferSync.HostSaveBusy(); t += Time.unscaledDeltaTime) yield return null;

            if (!Guarded("Returning to the title screen", ReloadGameScenes))
            {
                Reconnect.Cancel();
                _leavingWorld = false;
                GameMenuPause.ReturnToSolo();
                yield break;
            }

            bool title = false;
            for (float t = 0f; t < 90f && !title; t += Time.unscaledDeltaTime)
            {
                yield return null;
                title = UnityEngine.Object.FindObjectOfType<StartMenu>() != null;
            }
            _leavingWorld = false;
            if (!title)
            {
                Reconnect.Cancel();
                Notice("Could not return to the title screen. Restart the game, then join.");
                Plugin.Logger.LogError("[Coop] The title screen did not appear within 90 s after leaving the world");
                yield break;
            }
            Plugin.Logger.LogInfo("[Coop] Back on the title screen, joining");
            ClearNotice();
            if (join != null) Guarded("Join after leaving the world", join);
        }

        private void SaveOwnWorldBeforeJoin(System.Action join)
        {
            if (SaveLoadManager.instance == null || !SaveLoadManager.readyToSave || GameState.inBed != null || GameState.currentShipyard)
            {
                CancelWorldJoin();
                Notice("Cannot save this world now. Leave bed/shipyard and try again; your world is unchanged.");
                return;
            }
            string path;
            System.DateTime before;
            long oldLength;
            try
            {
                if (SaveTransferSync.HostSaveBusy())
                {
                    CancelWorldJoin();
                    Notice("A save is already in progress. Wait for it to finish, then try joining again.");
                    return;
                }
                path = SaveSlots.GetCurrentSavePath();
                before = System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path) : System.DateTime.MinValue;
                oldLength = System.IO.File.Exists(path) ? new System.IO.FileInfo(path).Length : -1;
                GameMenuPause.BeginOwnSaveHold();
                SaveLoadManager.instance.SaveGame(compressed: true);
            }
            catch (System.Exception e)
            {
                GameMenuPause.EndOwnSaveHold(restorePause: true);
                CancelWorldJoin();
                Notice("Could not start saving your world: " + e.Message + ". Your world was not left.");
                return;
            }
            _waitingForOwnSave = true;
            StartCoroutine(CompleteOwnSave(path, before, oldLength, join));
        }

        private IEnumerator CompleteOwnSave(string path, System.DateTime before, long oldLength, System.Action join)
        {
            bool written = false;
            try
            {
                bool started = false;
                for (float t = 0f; t < 10f; t += Time.unscaledDeltaTime)
                {
                    if (SaveTransferSync.HostSaveBusy()) { started = true; break; }
                    yield return null;
                }
                if (started)
                {
                    for (float t = 0f; t < 30f && SaveTransferSync.HostSaveBusy(); t += Time.unscaledDeltaTime) yield return null;
                    if (SaveTransferSync.HostSaveBusy()) started = false;
                }
                if (started && !SavePatches.CurrentSlotSaveFailed)
                {
                    try
                    {
                        var info = new System.IO.FileInfo(path);
                        written = info.Exists && info.Length > 0 &&
                                  (info.LastWriteTimeUtc > before || info.Length != oldLength) &&
                                  AtomicSaveFile.LooksLikeValidSaveFile(path);
                    }
                    catch (System.Exception e) { written = false; Plugin.Logger.LogError("[Coop] Save verification failed: " + e); }
                }
            }
            finally
            {
                _waitingForOwnSave = false;
                GameMenuPause.EndOwnSaveHold(restorePause: !written);
            }
            if (!written)
            {
                _leavingWorld = false;
                CancelWorldJoin();
                Notice("Your world could not be confirmed saved. The join stopped and the current world remains open.");
                yield break;
            }
            _leavingWorld = true;
            StartCoroutine(LeaveWorld(join));
        }

        private static bool Guarded(string what, System.Action action)
        {
            try { action(); return true; }
            catch (System.Exception e)
            {
                Plugin.Logger.LogError("[Coop] " + what + " failed: " + e);
                Notice(what + " failed: " + e.Message);
                return false;
            }
        }

        private void PrepareToLeaveWorld()
        {
            Plugin.Logger.LogInfo("[Coop] Leaving the loaded world to join a session");
            TeardownSession("leave-world", saveClientProfile: true);
            SaveProfileAfterSession("leave-world");
            Notice("Leaving this world to join...");
        }

        // The game sets these while a world runs and never clears them, because it never leaves a world.
        private void ReloadGameScenes()
        {
            Time.timeScale = 1f;
            GameMenuPause.Reset();
            GameState.playing = GameState.justStarted = GameState.currentlyLoading = GameState.loadingBoatLocalItems = false;
            GameState.changingStartRegion = GameState.recovering = false;
            GameState.loadingScenes = 0;
            GameState.inBed = null;
            GameState.sleeping = GameState.eyesFullyClosed = GameState.justWokeUp = GameState.sleepingInTavern = GameState.waitingForShift = false;
            GameState.currentBoat = GameState.lastBoat = GameState.lastOwnedBoat = null;
            GameState.indoors = GameState.onRatlines = GameState.clickedRatlines = GameState.holdingSunCompass = false;
            GameState.currentShipyard = null; GameState.shipyardUpdatingOrder = false;
            GameState.lastVisitedPort = null; GameState.currentHouse = null;
            GameState.inPortMissionList = GameState.wasInSettingsMenu = false;
            GameState.loadedCargoIntoCart = GameState.unloadedCargoFromCart = false;
            GameState.inCursorMenu = _menuUI != null && _menuUI.Visible;
            BoatCamera.on = false;
            // Left set, the autosave of the new scene would write the title screen over the current slot:
            // its timer starts at zero and only this flag holds it back when the game starts.
            SaveLoadManager.readyToSave = false;
            // Lists the game only ever adds to; the entries of the old scene are destroyed objects.
            TraderBoat.traderBoats?.Clear();
            try
            {
                var ports = AccessTools.Field(typeof(Recovery), "ports")?.GetValue(null) as System.Collections.IList;
                ports?.Clear();
            }
            catch (System.Exception e) { Plugin.Logger.LogWarning("[Coop] Recovery ports not cleared: " + e.Message); }
            ForgetCargoCarriers();
            _inHostWorldCopy = false;
            _menuUI?.WorldLeft();
            Dice.WorldChanging();
            Teleport?.Clear();
            ItemCatch?.Clear();
            Knockdown.Clear();
            Sit?.Clear();
            // With playing cleared, the old scene's island loaders would start loading their islands
            // in this frame's LateUpdate and be destroyed before counting those loads off, leaving
            // GameState.loadingScenes above zero for good. The game's recovery (passed out, the
            // Recover button) waits for it to reach zero and would wait for ever.
            foreach (var island in UnityEngine.Object.FindObjectsOfType<IslandHorizon>()) island.enabled = false;
            // Scene 0 is the game's own first scene; it loads the sea, the title screen comes with it.
            UnityEngine.SceneManagement.SceneManager.LoadScene(0);
        }

        // CargoCarrier subscribes to the day change and never unsubscribes; the game never needed to.
        private static void ForgetCargoCarriers()
        {
            try
            {
                var field = AccessTools.Field(typeof(Sun), "OnNewDay");
                var handlers = field?.GetValue(null) as System.Delegate;
                if (handlers == null) return;
                var kept = handlers;
                foreach (var handler in handlers.GetInvocationList())
                    if (handler.Target is CargoCarrier) kept = System.Delegate.Remove(kept, handler);
                field.SetValue(null, kept);
            }
            catch (System.Exception e) { Plugin.Logger.LogWarning("[Coop] Day handlers not cleared: " + e.Message); }
        }

        /// <summary>
        /// Host: send the current value of every change-only stream again, reliably, on the next
        /// tick — the controls, anchor, mooring and damage of each boat, the storms and the
        /// instruments. What a client asks for with <c>ResyncRequest</c>, for all of them at once.
        /// </summary>
        internal void ResendBoatState()
        {
            if (Net == null || Net.Role != Role.Host) return;
            foreach (var boat in BoatLocator.FindBoats())
            {
                if (boat == null) continue;
                ushort index = BoatLocator.IndexOf(boat);
                Controls.Resync(index);
                Anchor.Resync(index);
                Mooring.Resync(index);
                Damage.Resync(index);
            }
            Storms.Resync();
            Items.ResyncInstruments();
        }

        public void DisconnectSession(string reason)
        {
            if (reason != "retry") Reconnect.Cancel();
            _activeJoinTarget = null;
            JoinFailure = "";
            Plugin.Logger.LogInfo("[Coop] Disconnect via UI: " + reason);
            TeardownSession("disconnect:" + reason, saveClientProfile: true);
        }

        private void TeardownSession(string reason, bool saveClientProfile)
        {
            CoopKeybinds.CancelCapture(playSound: false);
            if (saveClientProfile)
                SaveClientProfileBeforeStop(reason);
            bool destroying = string.Equals(reason, "destroy", System.StringComparison.Ordinal);
            _sessionJoinTarget = null;
            _transferFailedAt = -1f;
            SaveTransfer?.Reset();
            Voice?.StopSession();
            _linkHealth.Reset();
            _linkPeerLabel = "";
            Mods?.Reset();
            Pause?.Clear();
            // An in-flight StreamSaveToClient is now pointless (its peer is going away) and must not
            // leave the queue slot held for the next session.
            _sessionGen++;
            ResetJoinStreaming();
            Net?.Stop();
            Teleport?.Clear();
            Dice?.Clear();
            ItemCatch?.Clear();
            Knockdown?.Clear();
            Sit?.Clear();
            PlayerSounds?.Clear();
            _notifications?.Clear();
            Shipyard?.Clear();
            Missions?.Clear();
            Wallet?.Clear();
            Markets?.Clear();
            FinancedCargo?.Clear();
            Offices?.Clear();
            CrewMusic.Clear();
            CargoTradeCapture.Reset();
            HooksHangMoreCompat.Reset();
            SailDamageCompat.Reset();
            FurstMateCompat.Reset();
            PostalExpansionCompat.Reset();
            BetterTablesCompat.Reset();
            WindicatorsCompat.Reset();
            RainCollectorCompat.Reset();
            BetterStovesCompat.Reset();
            VittlesCompat.Reset();
            BetterPortsDockSync.Reset();
            ClotheslineCompat.Reset();
            BoatColorsCompat.Reset();
            TentandPlankCompat.Reset();
            SailorsKeepsakesCompat.Reset();
            PlayerHomeCompat.Reset();
            BetterNpcBoatsCompat.Reset();
            RandomEncountersCompat.Reset();
            EconomicEventsCompat.Reset();
            VirtualCrewCompat.Reset();
            SeaLifeCompat.Reset();
            LeopardCompat.Reset();
            ThrowingHooksCompat.Reset();
            SailCustomizationCompat.Reset();
            Sleep?.Clear();
            OriginCatchUp.ForgetHostOffset();
            Shop?.Clear();
            Forage?.Clear();
            Belts?.Clear();
            WindTotem?.Clear();
            HouseDoors?.Clear();
            Interactions?.Clear();
            Items?.Clear();
            Charts?.Clear();
            Dirt?.Clear();
            Lights?.Clear();
            Damage?.Clear();
            Mooring?.Clear();
            Anchor?.Clear();
            Controls?.Clear();
            Env?.Clear();
            Storms?.Clear();
            HostPause?.Clear();
            CrestWater?.Clear();
            NpcBoats?.Clear();
            Boats?.Clear();
            BoatAuthority.Instance?.Clear();
            Players?.Clear();
            _rosterTimer = 0f;
            if (!destroying && !_leavingWorld) GameMenuPause.ReturnToSolo();
        }

    }
}
