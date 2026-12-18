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
    [BepInPlugin(Guid, "Sailwind LAN Co-op", Version)]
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
    [BepInDependency(Sync.ClotheslineCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.WorldContentCompat.BetterPortsGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterTablesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.RadRefinementsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterStovesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterStovesCompat.VittlesGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BoatColorsCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.TentandPlankCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.SailorsKeepsakesCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Sync.BetterFishingCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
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
        public const string Version = "0.13.0";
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

        private static Net.ClassicLanCarrierPair _lanCartPair;
        private static int _lanCartProfileSlot = -1;
        internal static Net.ClassicLanCarrierPair LanCartPair =>
            _lanCartProfileSlot == Runtime.LocalInstanceSlot.CurrentSlot ? _lanCartPair : null;
        internal static bool LanCartPinsConfigured =>
            !string.IsNullOrEmpty(Cfg?.ClassicLanCartIdentity.Value) && Cfg.ClassicLanCartIdentity.Value != "create" &&
            !string.IsNullOrEmpty(Cfg.ClassicLanCartPeer.Value);
        internal static CoopConfig Cfg { get; private set; }

        internal static void ReloadLanCartPair(bool allowProvision = false)
        {
            _lanCartPair = null;
            _lanCartProfileSlot = -1;
            try
            {
                string own = Cfg.ClassicLanCartIdentity.Value;
                string other = Cfg.ClassicLanCartPeer.Value;
                if (string.IsNullOrEmpty(own) || (own != "create" && string.IsNullOrEmpty(other))) return;
                int slot = Runtime.LocalInstanceSlot.CurrentSlot;
                string key = Sync.CoopProfile.LanCartKeyPath;
                if (own == "create")
                {
                    if (allowProvision) Cfg.ClassicLanCartIdentity.Value = Net.ClassicLanCarrierPair.Provision(key);
                    return;
                }
                var pair = Net.ClassicLanCarrierPair.Load(key, own, other);
                if (slot != Runtime.LocalInstanceSlot.CurrentSlot) return;
                _lanCartPair = pair;
                _lanCartProfileSlot = slot;
            }
            catch (System.Exception error) { Logger.LogWarning("LAN cart pairing unavailable: " + error.Message); }
        }

        private void Awake()
        {
            Instance = this;
            Cfg = new CoopConfig(Config);
            // Off unless the user opted in: a normal session writes nothing to LogOutput.log.
            // BepInEx still records that this plugin loaded, so its presence stays visible.
            Logger = new Runtime.CoopLog(base.Logger, Cfg.EnableLogging.Value);
            Runtime.NativeSailwindBuild.Initialize();
            // Honour the setting when it is changed outside the menu — editing the .cfg while the game
            // runs (BepInEx re-reads it) or via ConfigurationManager. Without this a user could follow
            // the config description, flip it, reproduce the bug, and still get an empty log.
            Cfg.EnableLogging.SettingChanged += (_, __) => Logger.Enabled = Cfg.EnableLogging.Value;
            string coopCfgDir = Path.Combine(Paths.ConfigPath, "SailwindCoop");
            Runtime.LocalInstanceSlot.InitializeFromCommandLine(
                System.Environment.GetCommandLineArgs(),
                Runtime.LocalInstanceSlot.DefaultLockDirectory(),
                coopCfgDir,
                Application.persistentDataPath,
                msg => Logger.LogInfo(msg));
            ReloadLanCartPair(allowProvision: true);
            Avatar.AvatarCatalog.Initialize();

            Logger.LogInfo("Sailwind LAN Co-op " + Version + " (" + Edition + " edition) loading...");

            var go = new GameObject("SailwindCoop");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            // On a game version the mod was not built for the component cannot be created, and
            // nothing but Player.log would say so.
            if (!Runtime.StartupNotice.Start(go, base.Logger)) return;

            Logger.LogInfo("Sailwind LAN Co-op ready. Use the in-game Co-op menu.");
        }
    }

    /// <summary>Typed wrapper over the BepInEx config file.</summary>
    public sealed class CoopConfig
    {
        public readonly ConfigEntry<string> ListenIp;
        public readonly ConfigEntry<int> Port;
        public readonly ConfigEntry<string> JoinIp;
        public readonly ConfigEntry<string> PlayerName;
        public readonly ConfigEntry<int> SnapshotHz;
        public readonly ConfigEntry<float> InterpDelayMs;
        public readonly ConfigEntry<bool> NeedsFrameRateFix;

        // Server (host) tuning.
        public readonly ConfigEntry<int> MaxClients;
        public readonly ConfigEntry<bool> AnnounceOnLan;
        public readonly ConfigEntry<int> DisconnectTimeoutMs;
        public readonly ConfigEntry<int> UpdateTimeMs;
        public readonly ConfigEntry<int> PingIntervalMs;

        // Client connection tuning.
        public readonly ConfigEntry<int> ConnectAttempts;
        public readonly ConfigEntry<int> ReconnectDelayMs;

        // Save sharing (host streams its world to the joining client; client overlays its profile).
        public readonly ConfigEntry<int> CoopSaveSlot;
        public readonly ConfigEntry<bool> ForceHostSaveOnJoin;
        public readonly ConfigEntry<bool> PauseHostOnJoin;
        public readonly ConfigEntry<bool> AutoSyncEmbeddedWorldOnStop;
        public readonly ConfigEntry<string> HostMode;

        public const string HostModeMultiShip = "MultiShip";
        public const string HostModeClassicP2P = "ClassicP2P";

        public bool IsClassicP2PHostMode =>
            string.Equals((HostMode?.Value ?? "").Trim(), HostModeClassicP2P, System.StringComparison.OrdinalIgnoreCase);

        // Mod sharing (the host lists its mods before the world transfer; a client may download them).
        // The download entries do not exist in the Thunderstore edition: the feature is absent.
#if !THUNDERSTORE
        public readonly ConfigEntry<bool> ShareMods;
        public readonly ConfigEntry<bool> AllowModDownload;
#endif
        public readonly ConfigEntry<string> ModSyncExclude;

        // Steam transport (an alternative to typing an IP address; the LAN port keeps working).
        public readonly ConfigEntry<bool> UseSteam;
        public readonly ConfigEntry<bool> SteamFriendsOnly;
        public readonly ConfigEntry<string> SteamJoinId;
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
        public readonly ConfigEntry<bool> SharedWallet;
        public readonly ConfigEntry<bool> ClassicHostCarrierTransactions;
        public readonly ConfigEntry<string> ClassicLanCartIdentity, ClassicLanCartPeer;
        public readonly ConfigEntry<bool> ClassicHostRentals;
        public readonly ConfigEntry<KeyCode> GiveKey;
        public readonly ConfigEntry<bool> DiceStakes;
        public readonly ConfigEntry<bool> DiceLitMaterials;
        public readonly ConfigEntry<bool> DiceCloseUp;
        public readonly ConfigEntry<KeyCode> DiceViewKey;
        public readonly ConfigEntry<bool> KnockdownByItems;
        public readonly ConfigEntry<bool> CatchThrownItems;
        public readonly ConfigEntry<bool> GiveHintShown;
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
            ListenIp = c.Bind("Network", "ListenIp", "0.0.0.0", "IP/interface the host listens on (0.0.0.0 = all interfaces). Applied when starting the host: a specific address accepts connections only on that interface.");
            JoinIp = c.Bind("Network", "JoinIp", "127.0.0.1", "Host for the client to join: an IP address or a host name, optionally with :port.");
            PlayerName = c.Bind("Network", "PlayerName", "Player", "Displayed player name.");
            SnapshotHz = c.Bind("Network", "SnapshotHz", 20, "State snapshot send rate (Hz), Stage 1+.");
            InterpDelayMs = c.Bind("Network", "InterpDelayMs", 100f, "Interpolation buffer delay (ms), Stage 1+.");
            NeedsFrameRateFix = c.Bind("Coop", "NeedsFrameRateFix", true,
                "Normalize food-debt refill and running and swimming costs to 60 FPS during co-op.");

            MaxClients = c.Bind("Server", "MaxClients", 10, "Maximum number of clients connected to the host at once (1 = single guest only). Applied on incoming connections.");
            AnnounceOnLan = c.Bind("Server", "AnnounceOnLan", true, "The host answers players of the local network who look for a game, so it appears in their co-op menu. Off = the game is joined by address only. Applied when starting the host.");
            DisconnectTimeoutMs = c.Bind("Server", "DisconnectTimeoutMs", 5000, "Timeout (ms) without packets from a peer before it is considered disconnected.");
            UpdateTimeMs = c.Bind("Server", "UpdateTimeMs", 15, "Internal network manager update interval (ms). Lower = more frequent polling/sending, higher CPU load.");
            PingIntervalMs = c.Bind("Server", "PingIntervalMs", 1000, "Ping interval (ms) for latency estimation and connection keepalive.");

            ConnectAttempts = c.Bind("Client", "ConnectAttempts", 10, "How many times the client tries to reach the host before reporting a connection error.");
            ReconnectDelayMs = c.Bind("Client", "ReconnectDelayMs", 500, "Delay (ms) between client connection attempts.");

            CoopSaveSlot = c.Bind("Save", "CoopSaveSlot", Runtime.CoopSettingsLogic.DedicatedCoopSaveSlot, "Save slot (0..6) where the client writes the received host world and loads from it. 6 (default) = dedicated hidden Co-op slot (slot6.save, never overwrites single-player slots 0..5). 0..5 = vanilla save slots 1..6 (WARNING: overwrites that local save). Join from the main menu.");
            ForceHostSaveOnJoin = c.Bind("Save", "ForceHostSaveOnJoin", true, "When a client joins, the host makes a fresh save so the client receives the current world (economy/objects/position). Disable to send the latest autosave without forcing a save.");
            PauseHostOnJoin = c.Bind("Save", "PauseHostOnJoin", true, "While the client loads the host world, the host world is paused (timeScale=0, like the settings menu) so items/anchor/moorings/waves match the snapshot on the client. The pause is lifted when the client reports loaded, disconnects, or after a 120 s timeout.");
            AutoSyncEmbeddedWorldOnStop = c.Bind("Save", "AutoSyncEmbeddedWorldOnStop", true, "Automatically sync hosted multi-ship world progress back to your vanilla slot*.save when stopping the embedded server or leaving the game.");
            HostMode = c.Bind("Coop", "HostMode", HostModeMultiShip, "Default engine used when pressing 'Host this world': MultiShip (default, embedded multi-boat WorldServer) or ClassicP2P (legacy single-boat P2P host).");

#if !THUNDERSTORE
            ShareMods = c.Bind("Mods", "ShareMods", true, "Host: let joining players download the mods they lack straight from this PC. On by default; toggle it in the co-op menu (F8 -> Mods -> Sharing). When off, joining players are still told which of your mods they are missing, but must install them themselves. Share only mods whose authors allow redistribution.");
            AllowModDownload = c.Bind("Mods", "AllowModDownload", true, "Client: allow downloading missing mods from a host that offers them. Nothing is ever installed without a click in the co-op menu, and the game must be restarted afterwards. Mods run code on your PC - download only from a host you trust.");
#endif
#if THUNDERSTORE
            ModSyncExclude = c.Bind("Mods", "ModSyncExclude", "gravydevsupreme.xunity.autotranslator,gravydevsupreme.xunity.resourceredirector", "Comma-separated plugin GUIDs that are never listed or compared (personal mods such as a UI translator, or mods only the host needs). A folder containing an excluded plugin is skipped whole. Applied on both host and client.");
#else
            ModSyncExclude = c.Bind("Mods", "ModSyncExclude", "gravydevsupreme.xunity.autotranslator,gravydevsupreme.xunity.resourceredirector", "Comma-separated plugin GUIDs that are never listed, compared or shared (personal mods such as a UI translator, or mods only the host needs). A folder containing an excluded plugin is skipped whole. Applied on both host and client.");
#endif

            UseSteam = c.Bind("Steam", "UseSteam", false, "The co-op menu opens in Steam mode: host for Steam friends and join them without an IP address. Steam must be running and own Sailwind. Switch it in the co-op menu (F8 -> Connection). With Steam/FriendsOnly off a Steam host also accepts LAN clients on its UDP port.");
            TransportChosen = c.Bind("UI", "TransportChosen", hadTransport, "A transport preference has been selected. Existing Steam/UseSteam configurations are respected.");
            SteamFriendsOnly = c.Bind("Steam", "FriendsOnly", false, "Steam host: accept only players on your Steam friends list, and nobody through the LAN port. Off by default: anyone can join, by your Steam ID and on the LAN port. A host started in LAN mode is not affected. A config written by an earlier version keeps its saved value.");
            SteamJoinId = c.Bind("Steam", "JoinId", "", "SteamID64 of the host joined last (17 digits). Filled in from the co-op menu.");
            LastJoinAddress = c.Bind("Join", "LastAddress", "", "Last successfully joined LAN host (IP address or host name). Set by the mod only after the world is ready.");
            LastJoinSteamId = c.Bind("Join", "LastSteamId", "", "Steam ID of the last successfully joined host.");
            LastJoinPort = c.Bind("Join", "LastPort", 0, "Port of the last successfully joined LAN host.");
            LastJoinWasSteam = c.Bind("Join", "LastWasSteam", false, "Transport of the last successfully joined host.");
            LastJoinWasDedicated = c.Bind("Join", "LastWasDedicated", false, "Whether the last successfully joined target was a dedicated or bubble server.");
            LastJoinPlayerName = c.Bind("Join", "LastPlayerName", "", "Steam display name of the last successfully joined Steam host, shown on the Join again button.");
            EnableLogging = c.Bind("Debug", "EnableLogging", false, "Write this mod's diagnostics to BepInEx/LogOutput.log. Off by default: a normal session stays silent and costs no disk I/O. Hard errors are still written even when this is off, but only a handful of lines - just enough to show that something broke. Toggle in-game from the co-op menu (F8 -> Logging); turn it on BEFORE reproducing a problem, otherwise the log will contain nothing useful about the mod.");
            EnableDebugPanel = c.Bind("Debug", "EnableDebugPanel", false, "Opt in to the developer panel in your own world or as a dedicated server operator.");
            RenderOnlyHorizon = c.Bind("Visuals", "RenderOnlyHorizon", false, "Experimental Dedicated horizon silhouettes without gameplay hulls or physics. Requires restarting Sailwind after changing.");
            CrestExtendedPrewarm = c.Bind("Visuals", "CrestExtendedPrewarm", false, "Experimental Dedicated multiset wave prewarm. Enabled only among compatible participating crews. Reconnect after changing.");
            MenuKey = c.Bind("UI", "MenuKey", KeyCode.F8, "Show/hide the co-op menu.");
            EmoteKey = c.Bind("UI", "EmoteKey", KeyCode.G, "Hold to open the emote wheel, move the mouse to a gesture and release. Works only in a co-op session. Change it if the key is bound to something else in the game.");
            SharedWallet = c.Bind("Economy", "SharedWallet", false, "Host: the whole crew uses the host's money. Every purchase, sale and reward of any player changes the host's wallet, and everyone sees the same balance. Guests' own money stays in their profiles and comes back when they leave or when this is turned off. Off: every player has a personal wallet and mission rewards are divided equally. Toggle it in the co-op menu (F8) while hosting.");
            ClassicHostRentals = c.Bind("Economy", "ClassicHostRentals", true,
                "Classic Steam host with a shared wallet and Economy Overhaul 1.2.4: allow checkpointed enrollment and returns for the one native rental. Personal wallets and Dedicated worlds are not used.");
            ClassicLanCartIdentity = c.Bind("Economy", "ClassicLanCartIdentity", "",
                "Optional personal LAN carts. Set to create once to generate your own public key for this profile. Exchange only this public value over a trusted channel, then restart. Never share the private file.");
            ClassicLanCartPeer = c.Bind("Economy", "ClassicLanCartPeer", "",
                "Verified public key of the other player. Both players must pin each other and restart. Empty disables LAN checkout. Keep pairing to recover pending transactions.");
            ClassicHostCarrierTransactions = c.Bind("Economy", "ClassicHostCarrierTransactions", false,
                "Opt-in at join: paired LAN guests (personal only) and Steam Classic guests confirm native cart fees using the shared host wallet or their own saved profile wallet. Only ordinary sealed trade crates; accepted withdrawals are placed next to the cart. Restart hosting to renegotiate.");
            GiveKey = c.Bind("UI", "GiveKey", KeyCode.H, "Look at a crewmate standing next to you and hold this key to hold out money: the mouse wheel changes the amount, the middle mouse button changes the currency. The other player looks at you and presses the same key to take it. Change it if the key is bound to something else in the game.");
            DiceStakes = c.Bind("Dice", "AllowStakes", true, "Host: allow players at a dice table to agree on a stake in the lobby (mouse wheel on the score board). Enabled by default; turn off to disable stakes. When the party ends, every loser pays the stake to the winner from a personal wallet. Not available with the shared wallet.");
            DiceLitMaterials = c.Bind("Dice", "LitMaterials", true, "The dice table uses a material of the game that reacts to light. Turn it off if the table looks wrong: it then uses a plain material that does not react to light.");
            DiceCloseUp = c.Bind("Dice", "CloseUp", true, "Sitting down at a dice table brings the table close: it fills the screen, the cursor is free and the table is played with the mouse buttons. The other players see no difference. Turn off to open the close view only with the key (UI/DiceViewKey).");
            DiceViewKey = c.Bind("UI", "DiceViewKey", KeyCode.T, "Look at a dice table and press this key for the close view of it; press it again to step back. Change it if the key is bound to something else in the game.");
            KnockdownByItems = c.Bind("Gameplay", "KnockdownByItems", true, "An item another player throws at you knocks you over: you fall, and Space gets you up. Your own setting: it decides only whether you can be knocked over.");
            CatchThrownItems = c.Bind("Gameplay", "CatchThrownItems", true, "Click with an empty hand as a thrown item flies within reach to catch it mid-air instead of getting knocked over.");
            GiveHintShown = c.Bind("UI", "GiveHintShown", false, "The one-time on-screen hint about handing money over has been shown. Set to false to see it again.");
            EmoteHintShown = c.Bind("UI", "EmoteHintShown", false, "The one-time on-screen hint about the emote wheel has been shown. Set to false to see it again in the next session.");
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
            AutoReconnect = c.Bind("Network", "AutoReconnect", true, "Automatically try to reconnect when an active session drops unexpectedly.");
            AutoReconnectAttempts = c.Bind("Network", "AutoReconnectAttempts", 3, "Maximum automatic reconnect attempts after an unexpected disconnect.");
            AutoReconnectDelaySec = c.Bind("Network", "AutoReconnectDelaySec", 5, "Seconds to wait between automatic reconnect attempts.");
            ConnectionIndicator = c.Bind("Network", "ConnectionIndicator", true, "Show a compact warning banner when network latency, packet loss, or silence spikes.");
#if !THUNDERSTORE
            CheckForUpdates = c.Bind("Updates", "CheckForUpdates", true, "Check GitHub once on startup to see if a newer release is available.");
#endif
        }
    }
}
