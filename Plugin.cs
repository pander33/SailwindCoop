using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using System.IO;
using UnityEngine;

namespace SailwindCoop
{
    /// <summary>
    /// BepInEx entry point. Reads config, then attaches the persistent
    /// <see cref="Runtime.CoopBehaviour"/> that owns the network loop.
    /// </summary>
    [BepInPlugin(Guid, DisplayName, Version)]
    [BepInDependency(Sync.EconomyOverhaulCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.VikingHornCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.MusicModCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.HooksHangMoreCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.SailDamageCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.FurstMateCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.PostalExpansionCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.FreeCamCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.KemyFurnitureCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.MooringLineFixCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.NandCommandCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.NandFixesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ClotheslineCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.WorldContentCompat.BetterPortsGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterTablesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.RadRefinementsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterStovesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterStovesCompat.VittlesGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BoatColorsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ShipyardExpansionRig.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.TentandPlankCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.SailorsKeepsakesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterFishingCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.PowerfulOarCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.WindicatorsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.RainCollectorCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterStormCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.AlarmClockCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ClimateCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ThrowingHooksCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.SailCustomizationCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.MissionReworkCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.HangingHammocksCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.PlayerHomeCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterNpcBoatsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.RandomEncountersCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.SeaLifeCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.HelmVRCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.LeopardCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ModCatalog.ShatteredSeasGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ModCatalog.ShatteredSeasSmallGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.ModCatalog.ScrambledSeasGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.TerraIncognitaCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterTradeBookCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.EconomicEventsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.VirtualCrewCompat.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.RadioCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.CustomPaintingsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.NewBeginningsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.VoyageRecorderCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.sailwind.coop";
        public const string DisplayName = "Sailwind Open World & Co-op";
        public const string Version = "0.22.0";
        /// <summary>Which of the two builds this is; see the Edition property in SailwindCoop.csproj.</summary>
#if THUNDERSTORE
        public const string Edition = "Thunderstore";
#else
        public const string Edition = "Full";
#endif

        internal static Plugin Instance { get; private set; }

        /// <summary>Gated log sink — silent unless the user switches logging on (F8 → Logging).
        /// Same method names as <see cref="ManualLogSource"/>, so call sites are unchanged.</summary>
        internal new static Runtime.CoopLog Logger { get; private set; }

        internal static CoopConfig Cfg { get; private set; }

        private void Awake()
        {
            if (Runtime.IsolatedUnityQa.FixtureBuild &&
                !Runtime.IsolatedUnityQa.TryConfigure(Paths.GameRootPath, Application.dataPath, Paths.ConfigPath,
                    Application.persistentDataPath, Application.companyName, Application.productName))
            {
                base.Logger.LogError("[UnityQa] Refused QA client outside its validated isolated copy. Install a normal build for play.");
                return;
            }
            if (Runtime.IsolatedUnityQa.FixtureBuild)
                base.Logger.LogInfo("[UnityQa] Isolated slot root: " + Runtime.IsolatedUnityQa.RequireLockRoot() +
                    "; Steam, LAN discovery and update checks are off; Dedicated numeric loopback only.");
            Runtime.CoopPaths.SetProductName(Application.productName);
            Instance = this;
            Cfg = new CoopConfig(Config);
            // Enabled by default on develop while testing; revert to false before release.
            Logger = new Runtime.CoopLog(base.Logger, Cfg.EnableLogging.Value);
#if EMBEDDED_OWNER_UNITY_QA
            if (Runtime.EmbeddedUnityManifestQa.TryRequestObserver(out string observerPin))
            {
                StartCoroutine(Runtime.EmbeddedUnityManifestQa.ObserveLoadedCatalog(observerPin));
                return; // Isolated observer never starts Co-op gameplay, networking or slot identity.
            }
#endif
            Runtime.NativeSailwindBuild.Initialize();
            // Honour the setting when it is changed outside the menu — editing the .cfg while the game
            // runs (BepInEx re-reads it) or via ConfigurationManager. Without this a user could follow
            // the config description, flip it, reproduce the bug, and still get an empty log.
            Cfg.EnableLogging.SettingChanged += (_, __) => Logger.Enabled = Cfg.EnableLogging.Value;
            string coopCfgDir = Path.Combine(Runtime.CoopPaths.ProfileRoot, "SailwindCoop");
            Runtime.LocalInstanceSlot.InitializeFromCommandLine(
                System.Environment.GetCommandLineArgs(),
                Runtime.LocalInstanceSlot.DefaultLockDirectory(),
                coopCfgDir,
                Application.persistentDataPath,
                msg => Logger.LogInfo(msg));
            Avatar.AvatarCatalog.Initialize();

            Logger.LogInfo(DisplayName + " " + Version + " (" + Edition + " edition) loading...");

            var go = new GameObject("SailwindCoop");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            // On a game version the mod was not built for the component cannot be created, and
            // nothing but Player.log would say so.
            if (!Runtime.StartupNotice.Start(go, base.Logger)) return;

            Logger.LogInfo(DisplayName + " ready. Use the in-game Co-op menu.");
        }
    }

    /// <summary>Typed wrapper over the BepInEx config file.</summary>
    public sealed class CoopConfig
    {
        public readonly ConfigEntry<int> Port;
        public readonly ConfigEntry<string> JoinIp;
        public readonly ConfigEntry<string> PlayerName;
        public readonly ConfigEntry<int> SnapshotHz;
        public readonly ConfigEntry<float> InterpDelayMs;
        public readonly ConfigEntry<bool> NeedsFrameRateFix;
        public readonly ConfigEntry<bool> SleepRenderShedding;

        // Server (host) tuning.
        public readonly ConfigEntry<int> MaxClients;
        public readonly ConfigEntry<int> DisconnectTimeoutMs;
        public readonly ConfigEntry<int> UpdateTimeMs;
        public readonly ConfigEntry<int> PingIntervalMs;

        // Client connection tuning.
        public readonly ConfigEntry<int> ConnectAttempts;
        public readonly ConfigEntry<int> ReconnectDelayMs;

        // Save sharing (host streams its world to the joining client; client overlays its profile).
        // Mod sharing (the host lists its mods before the world transfer; a client may download them).
        // The download entries do not exist in the Thunderstore edition: the feature is absent.
#if !THUNDERSTORE
        public readonly ConfigEntry<bool> ShareMods;
        public readonly ConfigEntry<bool> AllowModDownload;
#endif
        public readonly ConfigEntry<string> ModSyncExclude;

        // Steam friend discovery and invites. Game traffic still goes directly to the Dedicated server over UDP.
        public readonly ConfigEntry<bool> UseSteam;
        public readonly ConfigEntry<string> LastJoinAddress;
        public readonly ConfigEntry<string> LastJoinSteamId;
        public readonly ConfigEntry<int> LastJoinPort;
        public readonly ConfigEntry<bool> LastJoinWasSteam;
        public readonly ConfigEntry<bool> LastJoinWasDedicated;
        public readonly ConfigEntry<string> LastJoinPlayerName;
        public readonly ConfigEntry<bool> TransportChosen;

        // Debug.
        public readonly ConfigEntry<bool> EnableLogging;
        public readonly ConfigEntry<bool> EnableDebugPanel;
        public readonly ConfigEntry<bool> RenderOnlyHorizon;
        public readonly ConfigEntry<bool> CrestExtendedPrewarm;
        public readonly ConfigEntry<KeyCode> MenuKey;
        public readonly ConfigEntry<KeyCode> EmoteKey;
        public readonly ConfigEntry<bool> EmoteHintShown;
        public readonly ConfigEntry<KeyCode> GiveKey;
        public readonly ConfigEntry<bool> DiceLitMaterials;
        public readonly ConfigEntry<bool> ReduceKnockdownCameraMotion;
        public readonly ConfigEntry<bool> DiceCloseUp;
        public readonly ConfigEntry<KeyCode> DiceViewKey;
        public readonly ConfigEntry<bool> GiveHintShown;
        public readonly ConfigEntry<string> GuideOpenedCharacters;
        public readonly ConfigEntry<float> CrewSoundsVolume;
        public readonly ConfigEntry<float> EmoteVoiceVolume;
        public readonly ConfigEntry<float> CrewMusicVolume;
        public readonly ConfigEntry<bool> SoundOcclusion;
        public readonly ConfigEntry<bool> VoiceEnabled;
        public readonly ConfigEntry<float> CrewVoiceVolume;
        public readonly ConfigEntry<bool> VoiceOpenMic;
        public readonly ConfigEntry<bool> VoiceNoiseSuppression;
        public readonly ConfigEntry<string> VoiceInputDevice;
        public readonly ConfigEntry<float> VoiceMicGain;
        public readonly ConfigEntry<float> VoiceVadThreshold;
        public readonly ConfigEntry<int> VoiceVisualMode;
        public readonly ConfigEntry<KeyCode> PushToTalkKey;
        public readonly ConfigEntry<KeyCode> VoiceShoutKey;
        public readonly ConfigEntry<KeyCode> SitKey;
        public readonly ConfigEntry<KeyCode> LeanKey;
        public readonly ConfigEntry<bool> AutoReconnect;
        public readonly ConfigEntry<int> AutoReconnectAttempts;
        public readonly ConfigEntry<int> AutoReconnectDelaySec;
        public readonly ConfigEntry<bool> ConnectionIndicator;
        public readonly ConfigEntry<bool> ShowPlayerNames;
        public readonly ConfigEntry<bool> PublicServers;
#if !THUNDERSTORE
        public readonly ConfigEntry<bool> CheckForUpdates;
#endif

        public CoopConfig(ConfigFile c)
        {
            // A config written by an earlier version already holds a transport: it is kept, and only a
            // first start picks one. Read before Bind adds the key. An unreadable file counts as
            // "chosen", the answer that changes nothing for the player.
            bool hadTransport = true;
            try
            {
                hadTransport = File.Exists(c.ConfigFilePath) && System.Text.RegularExpressions.Regex.IsMatch(
                    File.ReadAllText(c.ConfigFilePath), @"(?m)^\s*UseSteam\s*=");
            }
            catch (System.Exception) { }
            Port = c.Bind("Network", "Port", 7777, "Host UDP port.");
            JoinIp = c.Bind("Network", "JoinIp", "127.0.0.1", "Host for the client to join: an IP address or a host name, optionally with :port.");
            PlayerName = c.Bind("Network", "PlayerName", "Player", "Displayed player name.");
            SnapshotHz = c.Bind("Network", "SnapshotHz", 20, "State snapshot send rate (Hz), Stage 1+.");
            InterpDelayMs = c.Bind("Network", "InterpDelayMs", 100f, "Interpolation buffer delay (ms), Stage 1+.");
            NeedsFrameRateFix = c.Bind("Coop", "NeedsFrameRateFix", true,
                "Normalize food-debt refill and running and swimming costs to 60 FPS during co-op.");
            SleepRenderShedding = c.Bind("Coop", "SleepRenderShedding", true,
                "Suspend 3D world rendering and GPU wave readback behind the black screen during fast shared sleep at sea (automatically disabled in VR and menus).");

            MaxClients = c.Bind("Server", "MaxClients", 10, "Maximum number of clients connected to the host at once (1 = single guest only). Applied on incoming connections.");
            DisconnectTimeoutMs = c.Bind("Server", "DisconnectTimeoutMs", 5000, "Timeout (ms) without packets from a peer before it is considered disconnected.");
            UpdateTimeMs = c.Bind("Server", "UpdateTimeMs", 15, "Internal network manager update interval (ms). Lower = more frequent polling/sending, higher CPU load.");
            PingIntervalMs = c.Bind("Server", "PingIntervalMs", 1000, "Ping interval (ms) for latency estimation and connection keepalive.");

            ConnectAttempts = c.Bind("Client", "ConnectAttempts", 10, "How many times the client tries to reach the host before reporting a connection error.");
            ReconnectDelayMs = c.Bind("Client", "ReconnectDelayMs", 500, "Delay (ms) between client connection attempts.");


#if !THUNDERSTORE
            ShareMods = c.Bind("Mods", "ShareMods", true, "Host: let joining players download the mods they lack straight from this PC. On by default; toggle it in the co-op menu (F8 -> Mods -> Sharing). When off, joining players are still told which of your mods they are missing, but must install them themselves. Share only mods whose authors allow redistribution.");
            AllowModDownload = c.Bind("Mods", "AllowModDownload", true, "Client: allow downloading missing mods from a host that offers them. Nothing is ever installed without a click in the co-op menu, and the game must be restarted afterwards. Mods run code on your PC - download only from a host you trust.");
#endif
#if THUNDERSTORE
            ModSyncExclude = c.Bind("Mods", "ModSyncExclude", "gravydevsupreme.xunity.autotranslator,gravydevsupreme.xunity.resourceredirector", "Comma-separated plugin GUIDs that are never listed or compared (personal mods such as a UI translator, or mods only the host needs). A folder containing an excluded plugin is skipped whole. Applied on both host and client.");
#else
            ModSyncExclude = c.Bind("Mods", "ModSyncExclude", "gravydevsupreme.xunity.autotranslator,gravydevsupreme.xunity.resourceredirector", "Comma-separated plugin GUIDs that are never listed, compared or shared (personal mods such as a UI translator, or mods only the host needs). A folder containing an excluded plugin is skipped whole. Applied on both host and client.");
#endif

            UseSteam = c.Bind("Steam", "UseSteam", false, "Show the Steam friends list instead of LAN discovery by default. The game still connects directly to the advertised Dedicated server.");
            TransportChosen = c.Bind("UI", "TransportChosen", hadTransport, "A preferred server discovery list has been selected.");
            LastJoinAddress = c.Bind("Join", "LastAddress", "", "Last successfully joined LAN host (IP address or host name). Set by the mod only after the world is ready.");
            LastJoinSteamId = c.Bind("Join", "LastSteamId", "", "Steam ID of the last successfully joined host.");
            LastJoinPort = c.Bind("Join", "LastPort", 0, "Port of the last successfully joined LAN host.");
            LastJoinWasSteam = c.Bind("Join", "LastWasSteam", false, "Transport of the last successfully joined host.");
            LastJoinWasDedicated = c.Bind("Join", "LastWasDedicated", false, "Whether the last successfully joined target was a dedicated or bubble server.");
            LastJoinPlayerName = c.Bind("Join", "LastPlayerName", "", "Steam display name of the last successfully joined Steam host, shown on the Join again button.");
            EnableLogging = c.Bind("Debug", "EnableLogging", true, "Write this mod's diagnostics to BepInEx/LogOutput.log. Enabled by default during testing on develop. Hard errors are still written even when this is off, but only a handful of lines - just enough to show that something broke. Toggle in-game from the co-op menu (F8 -> Logging).");
            EnableDebugPanel = c.Bind("Debug", "EnableDebugPanel", false, "Opt in to the developer panel in your own world or as a dedicated server operator.");
            RenderOnlyHorizon = c.Bind("Visuals", "RenderOnlyHorizon", false, "Experimental Dedicated horizon silhouettes without gameplay hulls or physics. Requires restarting Sailwind after changing.");
            CrestExtendedPrewarm = c.Bind("Visuals", "CrestExtendedPrewarm", false, "Experimental Dedicated multiset wave prewarm for the legacy Crest fallback only. Unified replay handles live transitions without these snapshots. Reconnect after changing.");
            MenuKey = c.Bind("UI", "MenuKey", KeyCode.F8, "Show/hide the co-op menu.");
            EmoteKey = c.Bind("UI", "EmoteKey", KeyCode.G, "Hold to open the emote wheel, move the mouse to a gesture and release. Works only in a co-op session. Change it if the key is bound to something else in the game.");
            GiveKey = c.Bind("UI", "GiveKey", KeyCode.H, "Look at a crewmate standing next to you and hold this key to hold out money: the mouse wheel changes the amount, the middle mouse button changes the currency. The other player looks at you and presses the same key to take it. Change it if the key is bound to something else in the game.");
            DiceLitMaterials = c.Bind("Dice", "LitMaterials", true, "The dice table uses a material of the game that reacts to light. Turn it off if the table looks wrong: it then uses a plain material that does not react to light.");
            ReduceKnockdownCameraMotion = c.Bind("Accessibility", "ReduceKnockdownCameraMotion", false,
                "Keep the camera level when a thrown item knocks you down in Co-op. This only removes the camera tilt; it does not prevent the fall or change movement, recovery or pickup.");
            DiceCloseUp = c.Bind("Dice", "CloseUp", true, "Sitting down at a dice table brings the table close: it fills the screen, the cursor is free and the table is played with the mouse buttons. The other players see no difference. Turn off to open the close view only with the key (UI/DiceViewKey).");
            DiceViewKey = c.Bind("UI", "DiceViewKey", KeyCode.T, "Look at a dice table and press this key for the close view of it; press it again to step back. Change it if the key is bound to something else in the game.");
            GiveHintShown = c.Bind("UI", "GiveHintShown", false, "The one-time on-screen hint about handing money over has been shown. Set to false to see it again.");
            EmoteHintShown = c.Bind("UI", "EmoteHintShown", false, "The one-time on-screen hint about the emote wheel has been shown. Set to false to see it again in the next session.");
            GuideOpenedCharacters = c.Bind("UI", "GuideOpenedCharacters", "", "Characters (worldId:playerId) that have already opened the Co-op Guide scroll once. Clear to see the belt notice again.");
            CrewSoundsVolume = c.Bind("Audio", "CrewSoundsVolume", 0.7f,
                new ConfigDescription("Volume multiplier for other players' steps, splashes, and action sounds (0.0 to 1.0).",
                    new AcceptableValueRange<float>(0.0f, 1.0f)));
            EmoteVoiceVolume = c.Bind("Audio", "EmoteVoiceVolume", 1.0f,
                new ConfigDescription("Volume multiplier for gesture voice shouts such as 'Land ho!' (0.0 to 1.0).",
                    new AcceptableValueRange<float>(0.0f, 1.0f)));
            CrewMusicVolume = c.Bind("Audio", "CrewMusicVolume", 1.0f,
                new ConfigDescription("Volume multiplier for musical instruments and horns played by other players (0.0 to 1.0).",
                    new AcceptableValueRange<float>(0.0f, 1.0f)));
            SoundOcclusion = c.Bind("Audio", "SoundOcclusion", true,
                "Muffle other players' actions, footsteps, ship gear, and voice through ship decks, cabin walls, and island buildings without muting them completely.");
            VoiceEnabled = c.Bind("Voice", "VoiceEnabled", true, "Enable 3D spatial proximity voice chat.");
            CrewVoiceVolume = c.Bind("Voice", "CrewVoiceVolume", 1.0f,
                new ConfigDescription("Master volume multiplier for incoming crew voice chat (0.0 to 2.0).",
                    new AcceptableValueRange<float>(0.0f, 2.0f)));
            VoiceOpenMic = c.Bind("Voice", "VoiceOpenMic", false, "When true, speak hands-free using voice activity detection; when false, use push-to-talk.");
            VoiceNoiseSuppression = c.Bind("Voice", "VoiceNoiseSuppression", false, "Use RNNoise neural noise suppression when available.");
            VoiceInputDevice = c.Bind("Voice", "VoiceInputDevice", "", "Preferred microphone device name, or empty for the system default input.");
            VoiceMicGain = c.Bind("Voice", "VoiceMicGain", Voice.VoiceWorker.DefaultMicGain,
                new ConfigDescription("Microphone input gain before noise suppression and encoding (0.2 to 3.0).",
                    new AcceptableValueRange<float>(0.2f, 3.0f)));
            VoiceVadThreshold = c.Bind("Voice", "VoiceVadThreshold", 0.10f,
                new ConfigDescription("Speech detection sensitivity in open-mic mode (0.05 to 0.90; lower = picks up quieter speech).",
                    new AcceptableValueRange<float>(0.05f, 0.90f)));
            VoiceVisualMode = c.Bind("Voice", "VoiceVisualMode", 2,
                new ConfigDescription("Mouth sound-wave effect on speaking crewmates: 0 = Off (natural head/hand/breath motion only), 1 = Shout only, 2 = Always.",
                    new AcceptableValueRange<int>(0, 2)));
            PushToTalkKey = c.Bind("Voice", "PushToTalkKey", KeyCode.V, "Hold key to transmit voice chat when push-to-talk mode is selected.");
            VoiceShoutKey = c.Bind("Voice", "VoiceShoutKey", KeyCode.None, "Optional key to transmit at extended shouting range.");
            SitKey = c.Bind("Coop", "SitKey", KeyCode.None, "Optional shortcut key to sit down or stand up (also available in the gesture wheel).");
            LeanKey = c.Bind("Coop", "LeanKey", KeyCode.None, "Optional shortcut key to lean against a railing or wall, or stand up (also available in the gesture wheel).");
            ShowPlayerNames = c.Bind("Coop", "ShowPlayerNames", false, "Show names over other players, also through walls and decks: fully up to 40 m, fading out at 500 m. Only on this computer.");
            AutoReconnect = c.Bind("Network", "AutoReconnect", true, "Automatically try to reconnect when an active session drops unexpectedly.");
            AutoReconnectAttempts = c.Bind("Network", "AutoReconnectAttempts", 3, "Maximum automatic reconnect attempts after an unexpected disconnect.");
            AutoReconnectDelaySec = c.Bind("Network", "AutoReconnectDelaySec", 5, "Seconds to wait between automatic reconnect attempts.");
            ConnectionIndicator = c.Bind("Network", "ConnectionIndicator", true, "Show a compact warning banner when network latency, packet loss, or silence spikes.");
            PublicServers = c.Bind("Network", "PublicServers", true, "Show public servers on the Co-op page. Their addresses are read from the SailwindCoop repository on GitHub.");
#if !THUNDERSTORE
            CheckForUpdates = c.Bind("Updates", "CheckForUpdates", true, "Check GitHub once on startup to see if a newer release is available.");
#endif
        }
    }
}
