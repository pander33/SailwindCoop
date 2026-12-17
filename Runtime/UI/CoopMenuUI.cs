using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Mouse-driven in-game menu for the co-op session.
    /// </summary>
    public sealed partial class CoopMenuUI
    {
        private const float WindowWidth = 460f;
        private const float ButtonWidth = 116f;
        private const float ButtonHeight = 30f;
        private const float FieldHeight = 26f;
        private const float CaptionWidth = 64f;

        private readonly CoopBehaviour _coop;
        private readonly CoopNet _net;

        private bool _visible;
        private bool _cursorCaptured;
        private bool _typingText;
        internal bool IsTypingText => _visible && _typingText;
        private bool _openedInWorld;
        private bool _openedOverWorldMenu;
        private bool _previousCursorVisible;
        private bool _previousMouseLookEnabled;
        private bool _previousInCursorMenu;
        private CursorLockMode _previousLockState;
        private string _joinIp;
        private string _universalJoinInput = "";
        private string _port;
        private string _bubblePort;
        private bool _bubbleSteamRelayWanted;
        private bool _showAdminToken;
        private bool _viewShowAdminToken;
        private string _adminTarget = "";
        private string _adminCommand = "";
        private string _playerName;
        private string _lastSyncedPlayerName = "";
        private string _status = "";
        private SessionMemberInfo[] _drawRoster = new SessionMemberInfo[0];
        private string _viewUpdate = "";   // a crewmate runs a later mod version
        private uint _kickConfirmNetId;
        private uint _viewKickConfirmNetId;
        private float _kickConfirmUntil;
        private float _resetClientConfirmUntil;
        private float _newBubbleConfirmUntil;
        private float _standaloneCheckAt;
        private bool _cachedStandaloneBubbleExists;
        private Vector2 _scroll;
        private bool _sharedWallet;
        private Sync.ModSyncView _modView;
#if !THUNDERSTORE
        private bool _modSharing;
#endif
        private bool _debugTools;
        private bool _logging;
#if !THUNDERSTORE
        private bool _restartPending;
        private string _restartMods = "";
#endif

        // Steam section. Everything the layout depends on is snapshotted once per Layout pass.
        private const int MaxFriendRows = 8;
        private SteamInvitePicker _steamInvites, _viewSteamInvites;
        private bool _steamModeWanted;
        private bool _steamMode;
        private bool _steamInitTried;
        private bool _steamReady;
        private bool _steamFriendsOnly;
        private bool _hostingOverSteam;
        private string _steamError = "";
        private string _steamSelf = "";
        private ulong _steamMyId;
        private string _steamJoinId;
        private SteamFriendInfo[] _friends = new SteamFriendInfo[0];
        private float _friendsRefreshAt;

        // What the window is made of is decided once per Layout pass and kept for the Repaint that
        // follows: a control count that differs between the two passes is Unity's "Getting control
        // N's position in a group with only M controls".
        internal enum Mode { Offline, Connecting, Hosting, Joined }
        private Mode _mode;
        private bool _settingsOpen;
        private bool _controlsOpen;
        private bool _technicalSettingsOpen;
        private bool _viewControlsOpen;
        private string[] _viewKeyLabels;
        private string[] _viewKeyConflicts;
        private int _viewKeyCaptureIndex = -1;
        private int _viewKeyRevision = -1;
        private float _viewKeyPollAt;
        private string _viewEmoteKeyLabel = "";
        private string _viewMenuKeyLabel = "F8";
        private bool _viewConfirmWorldJoin;
        internal bool ViewHostedSlotChoice { get; private set; }
        private bool _viewInWorld;
        private bool _viewAdvanced;
        private bool _viewLeavesHostCopy;
        private bool _viewReplacesOwnSave;
        private string _viewJoinFailure = "";
        private string _viewSavedTarget = "";
        // Games heard on the local network, snapshotted for the layout: each one is a row with a button.
        private LanHost[] _viewLanHosts = new LanHost[0];
        private SavedHostEntry[] _viewBookmarks = new SavedHostEntry[0];
        private bool _viewReconnectActive;
        private int _viewReconnectAttempt;
        private int _viewReconnectMax;
        private int _viewReconnectSecs;
        private string _viewReconnectLabel = "";
        private ConnectionHint _viewFailureHint;
        private float _viewCrewVolume;
        private float _viewEmoteVolume;
        private float _viewMusicVolume;
        private bool _viewSoundOcclusion;
        private bool _viewVoiceEnabled;
        private bool _viewVoiceOpenMic;
        private bool _viewVoiceRnnoise;
        private float _viewVoiceVolume;
        private float _viewVoiceMicGain;
        private float _viewVoiceVad;
        private int _viewVoiceVisualMode;
        private string _viewVoiceDevice = "";
        private string[] _viewVoiceDevices = Array.Empty<string>();
        private bool _viewMicTestActive;
        private float _viewVoiceLevel;
        private float _viewVoiceVadProb;
        private bool _viewVoiceTransmitting;
        private bool _viewVoiceCodecReady;
        private bool _viewVoiceNativeRnnoise;
        private bool _viewVoiceMicCapturing;
        private string _viewVoiceError = "";
        private string _viewPttKeyLabel = "";
        private string _viewShoutKeyLabel = "";
        private bool[] _drawVoiceSpeaking = Array.Empty<bool>();
        private bool[] _drawVoiceMuted = Array.Empty<bool>();
        private float[] _drawVoicePeerVol = Array.Empty<float>();
        private bool _viewWaitingSpawn;
        private SpawnOptionsMsg _viewSpawnOptions;
        private CrewRosterStateMsg _viewCrewRoster;
        private BoatCrewOwnerDto[] _viewOwnedBoats = Array.Empty<BoatCrewOwnerDto>();
        private bool[] _viewDedMemberSpeaking = Array.Empty<bool>();
        private bool[] _viewDedMemberMuted = Array.Empty<bool>();
        private float[] _viewDedMemberVol = Array.Empty<float>();
        private bool[] _viewDedOnlineSpeaking = Array.Empty<bool>();
        private bool[] _viewDedOnlineMuted = Array.Empty<bool>();
        private float[] _viewDedOnlineVol = Array.Empty<float>();
        private string _crewNameInput = "";
        private bool _crewSharedWanted;
        private ushort _renameBoatIndex;
        private ushort _viewRenameBoatIndex;
        private string _renameBoatInput = "";
        private ushort _transferBoatIndex;
        private ushort _viewTransferBoatIndex;
        private ushort _sellConfirmBoatIndex;
        private ushort _viewSellConfirmBoatIndex;
        private float _sellConfirmUntil;
        private int _viewSaveSlot;
        private bool _viewAutoReconnect;
        private bool _viewConnIndicator;
#if !THUNDERSTORE
        private string _viewUpdateVersion = "";
        private string _viewUpdateUrl = "";
#endif

        /// <summary>The join screen is on screen: LAN discovery and live bookmark probing run even while Steam mode is enabled.</summary>
        public bool WantsLanSearch => (_visible || PageWantsLanSearch) && _mode == Mode.Offline &&
                                      _net.Role == Role.None && !_coop.IsDedicatedActive && !_coop.IsBubbleHosting &&
                                      !_coop.LeavingWorld && !ConfirmWorldJoin;
        /// <summary>The co-op page of the game's own menu shows the join list (<see cref="GameMenuUI"/>).</summary>
        internal bool PageWantsLanSearch { get; set; }
        /// <summary>The co-op page of the game's own menu is open: it shows what this window would be
        /// opened for, so a failure or a question does not open this window over it.</summary>
        internal System.Func<bool> PageOpen { get; set; }
        /// <summary>The port of the Port field, where a host of this crew most likely listens.</summary>
        public int SearchPort => int.TryParse(_port, out int port) ? port : 0;
        // Snapshotted: finding it is a system call, far too heavy for every IMGUI event.
        private string _viewHostAddress = "";
        private int _lastHostAddrPort;
        private float _hostAddressAt;
        private bool _viewSettings;
        private bool _viewVisible;
        private bool _viewAvatarOpen;
        private bool _viewModsPrompt;
        private bool _viewDedicatedActive;
        private bool _viewDedicatedPlaying;
        private bool _viewIsDedicated;
        private bool _viewDedicatedFailed;
        private bool _viewNeedsPasscode;
        private bool _viewPasscodeWrong;
        private string _passcodeField = "";
        private bool _viewIsBubbleHosting;
        private bool _viewBubbleAcceptingClients;
        private int _viewBubbleHostPort;
        private string _viewBubbleHostSummary = "";
        private string[] _viewAdminReplies = Array.Empty<string>();
        private bool _viewHasLastAdminReply;
        private string _viewDedicatedSummary = "";
        private bool _viewBubbleSteamRelay;
        private bool _viewBubbleSteamRelayWanted;
        private ulong _viewBubbleSteamId;
        private string _viewBubbleSteamName = "";
        private int _viewCfgPort = 7777;
        private int _viewCfgMaxClients = 10;
        private string _viewCfgListenIp = "0.0.0.0";
        private bool _viewOfflineAvailable;
        private bool _viewCanJoin;
        private bool _viewSteamMode;
        private bool _viewSteamReady;
        private bool _viewSteamUsable;
        private string _viewSteamError = "";
        private bool _viewLeavingWorld;
        private bool _viewSavingBeforeJoin;
        private string _viewOfflineNotice = "";
        private LinkState _viewNetState;
        private bool _viewNetOverSteam;
        private bool _viewNetSteamFriendsOnly;
        private int _viewNetPeerCount;
        private bool _viewNetAcceptingClients;
        private string _viewNetHostLabel = "";
        private string _viewNetTransportStatus = "";
        private string _viewJoinDestination = "";
        private string _viewConnectingText = "";
        private bool _viewCanCancelConnect;
        private string _viewFailDiagLine = "";
        private bool _viewOverlayVisible;
        private bool _viewTeleportAvailable;
#if !THUNDERSTORE
        private bool _viewAllowModHosting;
#endif
        private bool _viewCanChangeSaveSlot;
        private string _viewCrewEmptyText = "";
        private bool _viewCanExportWorld;
        private uint _viewMyNetId;
        private bool _viewIsHost;
        private bool _viewCanUseWorldPause;
        private bool _viewAdminCommandPending;
        private string _viewAdminStatus = "";
        private string _viewWorldPauseLabel = "";
        private int _viewClientSlot;
        private string _viewClientProfileSummary = "";
        private bool _viewCanManageClient;
        private bool _viewClientHasSavedStart;
        private bool _viewResetClientConfirm;
        private bool _viewInHostWorldCopy;
        private bool _viewHasStandaloneBubbleWorld;
        private bool _viewNewBubbleConfirm;
        private bool _viewBubbleHasSourceSave;
        private string _viewError = "";
        private string _viewStatus = "";
        private string _viewNotice = "";
        private float _contentHeight = 420f;
        private float _contentWidth;

        private bool _stylesReady;
        private GUIStyle _title;
        private GUIStyle _caption;
        private GUIStyle _text;
        private GUIStyle _muted;
        private GUIStyle _error;
        private GUIStyle _notice;
        private GUIStyle _card;
        private GUIStyle _button;
        private GUIStyle _primaryButton;
        private GUIStyle _dangerButton;
        private GUIStyle _smallButton;
        private GUIStyle _ghostButton;
        private GUIStyle _tab;
        private GUIStyle _tabOn;
        private GUIStyle _textField;
        private GUIStyle _pillIdle;
        private GUIStyle _pillBusy;
        private GUIStyle _pillGood;
        private GUIStyle _pillBad;
        private GUIStyle _cell;
        private GUIStyle _cellHead;
        private GUIStyle _cellGood;
        private GUIStyle _cellWarn;
        private GUIStyle _cellBad;
        private GUIStyle _row;
        private GUIStyle _rowAlt;
        private GUIStyle _lanRow;
        private GUIStyle _lanName;
        private GUIStyle _lanCell;
        private GUIStyle _lanCellWarn;
#if !THUNDERSTORE
        private GUIStyle _alertBox;
        private GUIStyle _alertTitle;
        private GUIStyle _alertText;
#endif
        private Texture2D _backdropTex;
        private Texture2D _shadowTex;
        private Texture2D _windowTex;
        private Texture2D _borderTex;
        private Texture2D _lineTex;

        public CoopMenuUI(CoopBehaviour coop, CoopNet net)
        {
            _coop = coop;
            _net = net;
            _joinIp = Plugin.Cfg.JoinIp.Value;
            _port = Plugin.Cfg.Port.Value.ToString();
            _bubblePort = Plugin.Cfg.Port.Value.ToString();
            _playerName = _coop.ResolveCurrentSlotPlayerName();
            _lastSyncedPlayerName = _playerName;
            _steamModeWanted = Plugin.Cfg.UseSteam.Value;
            _steamJoinId = Plugin.Cfg.SteamJoinId.Value ?? "";
            _universalJoinInput = !string.IsNullOrWhiteSpace(_joinIp) && !string.Equals(_joinIp, "127.0.0.1", StringComparison.Ordinal)
                ? _joinIp
                : _steamJoinId;
        }

        public bool Visible
        {
            get => _visible;
            set
            {
                if (value && !_visible && PageOpen != null && PageOpen()) return;
                SetVisible(value);
            }
        }

        /// <summary>The menu's own status line. Not <see cref="CoopBehaviour.Notice"/>: that one holds
        /// a failure the player still has to act on.</summary>
        public string Status { set => _status = value; }
        public bool ConfirmWorldJoin { get; set; }
        public bool JoinConfirmationAccepted { get; set; }
        internal CrewRosterStateMsg ViewCrewRoster => _viewCrewRoster;
        internal BoatCrewOwnerDto[] ViewOwnedBoats => _viewOwnedBoats;

        /// <summary>The host joined last, as "Join again" names it; empty when there is none.</summary>
        private string SavedTargetLabel()
        {
            string dedTag = Plugin.Cfg.LastJoinWasDedicated.Value ? " (dedicated)" : "";
            if (Plugin.Cfg.LastJoinWasSteam.Value)
            {
                if (!JoinPreferences.TryParseSteam(Plugin.Cfg.LastJoinSteamId.Value, _playerName, out JoinTarget steam)) return "";
                string name = Plugin.Cfg.LastJoinPlayerName.Value;
                return string.IsNullOrWhiteSpace(name) ? steam.Label + dedTag : name.Trim() + " (Steam" + (Plugin.Cfg.LastJoinWasDedicated.Value ? ", dedicated)" : ")");
            }
            // An empty address is "never joined", not the local machine.
            if (string.IsNullOrWhiteSpace(Plugin.Cfg.LastJoinAddress.Value)) return "";
            if (!JoinPreferences.TryParseLan(Plugin.Cfg.LastJoinAddress.Value, Plugin.Cfg.LastJoinPort.Value.ToString(),
                                             _playerName, out JoinTarget lan))
                return "";
            string lanName = Plugin.Cfg.LastJoinPlayerName.Value;
            return !string.IsNullOrWhiteSpace(lanName) ? lanName.Trim() + dedTag : lan.Label + dedTag;
        }

        private void RefreshHostAddresses()
        {
            bool allowLanAddr = (_mode == Mode.Hosting && !_hostingOverSteam) || _viewIsBubbleHosting;
            if (!allowLanAddr) return;
            int port = _viewIsBubbleHosting && _viewBubbleHostPort > 0 ? _viewBubbleHostPort : Plugin.Cfg.Port.Value;
            if (_viewHostAddress.Length > 0 && _lastHostAddrPort == port && Time.realtimeSinceStartup < _hostAddressAt) return;
            _hostAddressAt = Time.realtimeSinceStartup + 3f;
            _lastHostAddrPort = port;
            // The address the system sends from: a UDP socket "connected" to an outside address is
            // given the local address of the default route, and nothing is sent. Used only when no
            // adapter below looks like a real network.
            string routed = "";
            try
            {
                using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    probe.Connect("8.8.8.8", 65530);
                    var local = probe.LocalEndPoint as IPEndPoint;
                    if (local != null && !IPAddress.IsLoopback(local.Address) && !local.Address.Equals(IPAddress.Any))
                        routed = local.Address.ToString();
                }
            }
            catch (System.Exception) { }   // no route out: a LAN without a gateway, decided below
            // A cable or Wi-Fi adapter with a gateway is a real network; tunnels and virtual switches
            // either are of another type or have no gateway.
            var network = new System.Collections.Generic.List<string>();
            var adapters = new System.Collections.Generic.List<string>();
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties properties = adapter.GetIPProperties();
                    NetworkInterfaceType type = adapter.NetworkInterfaceType;
                    bool physical = type == NetworkInterfaceType.Ethernet || type == NetworkInterfaceType.Wireless80211 ||
                                    type == NetworkInterfaceType.GigabitEthernet || type == NetworkInterfaceType.FastEthernetT ||
                                    type == NetworkInterfaceType.FastEthernetFx || type == NetworkInterfaceType.Ethernet3Megabit;
                    bool gateway = false;
                    // Not every runtime reports gateways; without them the adapter is just "another one".
                    try
                    {
                        foreach (GatewayIPAddressInformation hop in properties.GatewayAddresses)
                            if (hop.Address.AddressFamily == AddressFamily.InterNetwork && !hop.Address.Equals(IPAddress.Any)) gateway = true;
                    }
                    catch (System.Exception) { }
                    foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                    {
                        IPAddress address = unicast.Address;
                        if (IPAddress.IsLoopback(address) || address.AddressFamily != AddressFamily.InterNetwork) continue;
                        (physical && gateway ? network : adapters).Add(address.ToString());
                    }
                }
            }
            catch (System.Exception e)
            {
                // The list is a convenience; the port line above it is always shown.
                Plugin.Logger.LogWarning("[Coop] Network adapters not listed: " + e.Message);
            }
            _viewHostAddress = JoinPreferences.HostAddress(Plugin.Cfg.ListenIp.Value, network, routed, adapters, port);
        }

        public void Toggle()
        {
            SetVisible(!_visible);
        }

        public void Draw()
        {
            EnsureStyles();

            if (Event.current.type == EventType.Layout)
            {
                _viewVisible = _visible;
                _viewAvatarOpen = _coop.AvatarMenuOpen;
#if !THUNDERSTORE
                // Snapshot once per layout pass: the banner adds controls to the window.
                bool pending = _coop.Mods.RestartRequired;
                if (pending && !_restartPending) _scroll = Vector2.zero; // the banner sits at the top
                _restartPending = pending;
                _restartMods = _coop.Mods.InstalledNames ?? "";
#endif
            }

            if (_viewVisible)
            {
                ApplyCursorState();
                if (_viewAvatarOpen)
                {
                    _typingText = false;
                    GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _backdropTex, ScaleMode.StretchToFill);
                }
                else
                    DrawWindow();
            }
            else
            {
                _typingText = false;
#if !THUNDERSTORE
                if (_restartPending)
                    DrawRestartReminder();
#endif
            }
        }

#if !THUNDERSTORE
        /// <summary>Mods were downloaded: the join stopped on purpose and nothing else on screen says
        /// why. Large, coloured, and with the one action that moves the player forward.</summary>
        private void DrawRestartBanner()
        {
            GUILayout.BeginVertical(_alertBox);
            GUILayout.Label("RESTART THE GAME TO JOIN", _alertTitle);
            GUILayout.Label("The host's mods were downloaded: " + _restartMods + ".\n" +
                            "You are NOT connected yet - new mods load only when the game starts.\n\n" +
                            "1. Quit the game.\n2. Start it again.\n3. Open this menu (" + _viewMenuKeyLabel +
                            ") and press Join again.", _alertText);
            GUILayout.Space(4f);
            if (GUILayout.Button("Quit game now", _button, GUILayout.Height(ButtonHeight)))
            {
                Plugin.Logger.LogInfo("[Mods] role=Client quitting from the restart notice");
                Application.Quit();
            }
            GUILayout.EndVertical();
        }

        /// <summary>The same notice while the menu is closed, so it cannot be dismissed by accident.</summary>
        private void DrawRestartReminder()
        {
            float w = Mathf.Min(560f, Screen.width - 20f);
            var rect = new Rect((Screen.width - w) * 0.5f, 18f, w, 58f);
            GUI.Box(rect, GUIContent.none, _alertBox);
            GUI.Label(new Rect(rect.x + 10f, rect.y + 6f, rect.width - 20f, 24f), "RESTART THE GAME TO JOIN", _alertTitle);
            GUI.Label(new Rect(rect.x + 10f, rect.y + 30f, rect.width - 20f, 22f),
                      "Mods from the host are installed. Quit and start the game again (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) +
                      " for details).", _alertText);
        }

        private void DrawUpdateBanner()
        {
            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Update available: v" + _viewUpdateVersion, _notice);
            GUILayout.FlexibleSpace();
            if (_viewUpdateUrl.Length > 0 && GUILayout.Button("Open GitHub", _smallButton, GUILayout.Width(100f), GUILayout.Height(22f)))
                Application.OpenURL(_viewUpdateUrl);
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }
#endif

        private void Snapshot()
        {
            RefreshSteamView();
            _viewMyNetId = _net.MyNetId;
            _viewIsHost = _net.Role == Role.Host;
            _drawRoster = _net.RosterSnapshot;
            if (_drawVoiceSpeaking.Length != _drawRoster.Length)
            {
                _drawVoiceSpeaking = new bool[_drawRoster.Length];
                _drawVoiceMuted = new bool[_drawRoster.Length];
                _drawVoicePeerVol = new float[_drawRoster.Length];
            }
            VoiceSync voice = _coop.Voice;
            for (int i = 0; i < _drawRoster.Length; i++)
            {
                uint memberId = _drawRoster[i].NetId;
                bool isLocal = memberId != 0 && memberId == _net.MyNetId;
                _drawVoiceSpeaking[i] = voice != null && (isLocal
                    ? (voice.LocalTransmitting && !voice.MicTestActive)
                    : voice.IsPeerSpeaking(memberId));
                _drawVoiceMuted[i] = voice != null && !isLocal && voice.IsPeerMuted(memberId);
                _drawVoicePeerVol[i] = voice != null && !isLocal ? voice.GetPeerVolume(memberId) : 1f;
            }
            _viewUpdate = _net.NewerModVersion.Length == 0 ? ""
                : ModVersions.Notice(_net.NewerModVersionHolder, _net.NewerModVersion, Plugin.Version);
            _sharedWallet = _net.Role == Role.Host ? Plugin.Cfg.SharedWallet.Value : _coop.Wallet.Shared;
            _modView = _coop.Mods.BuildView();
#if !THUNDERSTORE
            _modSharing = Plugin.Cfg.ShareMods.Value;
#endif
            _debugTools = _coop.CanUseDebugTools;
            _logging = Plugin.Logger.Enabled;

            bool dedicatedActive = _coop.IsDedicatedActive || (_coop.Dedicated != null && _coop.Dedicated.IsActive);
            bool dedicatedPlaying = _coop.IsDedicatedPlaying || (_coop.Dedicated != null && _coop.Dedicated.State == DedicatedClientState.Playing);
            bool bubbleHosting = _coop.IsBubbleHosting;
            _viewDedicatedActive = dedicatedActive;
            _viewDedicatedPlaying = dedicatedPlaying;
            _viewIsDedicated = dedicatedActive || dedicatedPlaying;
            _viewDedicatedFailed = _coop.Dedicated != null && _coop.Dedicated.State == DedicatedClientState.Failed;
            _viewWaitingSpawn = _coop.Dedicated != null && _coop.Dedicated.State == DedicatedClientState.WaitingSpawnSelection;
            _viewSpawnOptions = _viewWaitingSpawn ? _coop.Dedicated.PendingSpawnOptions : null;
            _viewCrewRoster = _viewIsDedicated && _coop.Dedicated != null ? _coop.Dedicated.LatestCrewRoster : null;
            if (_viewCrewRoster != null)
            {
                CrewMemberDto[] mems = _viewCrewRoster.Members ?? Array.Empty<CrewMemberDto>();
                _viewDedMemberSpeaking = new bool[mems.Length];
                _viewDedMemberMuted = new bool[mems.Length];
                _viewDedMemberVol = new float[mems.Length];
                for (int i = 0; i < mems.Length; i++)
                {
                    uint mNetId = mems[i] != null ? mems[i].OnlineNetId : 0u;
                    bool isLocal = mNetId != 0u && _coop.Dedicated != null && mNetId == _coop.Dedicated.AssignedNetId;
                    _viewDedMemberSpeaking[i] = voice != null && mNetId != 0u && (isLocal
                        ? (voice.LocalTransmitting && !voice.MicTestActive)
                        : voice.IsPeerSpeaking(mNetId));
                    _viewDedMemberMuted[i] = voice != null && mNetId != 0u && !isLocal && voice.IsPeerMuted(mNetId);
                    _viewDedMemberVol[i] = voice != null && mNetId != 0u && !isLocal ? voice.GetPeerVolume(mNetId) : 1f;
                }

                OnlinePlayerEntryDto[] online = _viewCrewRoster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>();
                _viewDedOnlineSpeaking = new bool[online.Length];
                _viewDedOnlineMuted = new bool[online.Length];
                _viewDedOnlineVol = new float[online.Length];
                for (int i = 0; i < online.Length; i++)
                {
                    uint oNetId = online[i] != null ? online[i].NetId : 0u;
                    bool isLocal = oNetId != 0u && _coop.Dedicated != null && oNetId == _coop.Dedicated.AssignedNetId;
                    _viewDedOnlineSpeaking[i] = voice != null && oNetId != 0u && (isLocal
                        ? (voice.LocalTransmitting && !voice.MicTestActive)
                        : voice.IsPeerSpeaking(oNetId));
                    _viewDedOnlineMuted[i] = voice != null && oNetId != 0u && !isLocal && voice.IsPeerMuted(oNetId);
                    _viewDedOnlineVol[i] = voice != null && oNetId != 0u && !isLocal ? voice.GetPeerVolume(oNetId) : 1f;
                }

                var ownedList = new System.Collections.Generic.List<BoatCrewOwnerDto>();
                BoatCrewOwnerDto[] allOwners = _viewCrewRoster.BoatOwners ?? Array.Empty<BoatCrewOwnerDto>();
                for (int i = 0; i < allOwners.Length; i++)
                {
                    if (allOwners[i] != null && allOwners[i].OwnerCrewId == _viewCrewRoster.CrewId)
                        ownedList.Add(allOwners[i]);
                }
                _viewOwnedBoats = ownedList.ToArray();
            }
            else
            {
                _viewDedMemberSpeaking = Array.Empty<bool>();
                _viewDedMemberMuted = Array.Empty<bool>();
                _viewDedMemberVol = Array.Empty<float>();
                _viewDedOnlineSpeaking = Array.Empty<bool>();
                _viewDedOnlineMuted = Array.Empty<bool>();
                _viewDedOnlineVol = Array.Empty<float>();
                _viewOwnedBoats = Array.Empty<BoatCrewOwnerDto>();
            }
            _viewIsBubbleHosting = bubbleHosting;
            if (!_viewDedicatedPlaying || bubbleHosting) _showAdminToken = false;
            _viewShowAdminToken = _showAdminToken;
            _viewBubbleAcceptingClients = bubbleHosting && _coop.EmbeddedHost != null && _coop.EmbeddedHost.AcceptingClients;
            _viewBubbleHostPort = _coop.BubbleHostPort > 0 ? _coop.BubbleHostPort : Plugin.Cfg.Port.Value;
            _viewBubbleHostSummary = _coop.BubbleHostSummary ?? "";
            if (!_viewDedicatedPlaying) _adminCommand = _adminTarget = "";
            _viewAdminReplies = _viewDedicatedPlaying ? _coop.Dedicated.AdminReplies.Snapshot() : Array.Empty<string>();
            _viewHasLastAdminReply = _viewAdminReplies.Length > 0;
            _viewBubbleSteamRelayWanted = _bubbleSteamRelayWanted;
            _viewBubbleSteamRelay = bubbleHosting && _coop.EmbeddedHost?.SteamRelayActive == true;
            _viewBubbleSteamId = _viewBubbleSteamRelay && SteamLink.Ready ? SteamLink.MyId : 0UL;
            _viewBubbleSteamName = _viewBubbleSteamId != 0UL ? (SteamLink.MyName ?? "") : "";
            _viewBubbleHasSourceSave = bubbleHosting && _coop.EmbeddedHost != null && _coop.EmbeddedHost.HasSourceSave;
            _viewCfgPort = Plugin.Cfg.Port.Value;
            _viewCfgMaxClients = Plugin.Cfg.MaxClients.Value;
            _viewCfgListenIp = Plugin.Cfg.ListenIp.Value ?? "";
            _viewKickConfirmNetId = Time.realtimeSinceStartup < _kickConfirmUntil ? _kickConfirmNetId : 0u;
            if (!_viewDedicatedPlaying)
            {
                _renameBoatIndex = 0;
                _transferBoatIndex = 0;
                _sellConfirmBoatIndex = 0;
                _sellConfirmUntil = 0f;
            }
            _viewSellConfirmBoatIndex = Time.realtimeSinceStartup < _sellConfirmUntil ? _sellConfirmBoatIndex : (ushort)0;
            _viewRenameBoatIndex = _renameBoatIndex;
            _viewTransferBoatIndex = _transferBoatIndex;

            _viewCanExportWorld = GameState.playing && !GameState.currentlyLoading &&
                !_viewIsDedicated && !SessionGateway.IsGuestWorld(_net) &&
                !CoopSettingsLogic.IsDedicatedCoopSlot(SaveSlots.currentSlot);
            _viewLeavingWorld = _coop.LeavingWorld;
            _viewSavingBeforeJoin = _coop.SavingBeforeJoin;
            _viewOfflineAvailable = PatchHealth.Blocker == null && !_viewLeavingWorld;
#if !THUNDERSTORE
            _viewCanJoin = _viewOfflineAvailable && !_restartPending;
#else
            _viewCanJoin = _viewOfflineAvailable;
#endif
            _viewSteamMode = _steamMode;
            _viewSteamReady = _steamReady;
            _viewSteamUsable = !_steamMode || _steamReady;
            _viewSteamError = _steamError ?? "";
            if (_viewLeavingWorld)
                _viewOfflineNotice = "Returning to the title screen to join...";
            else if (PatchHealth.Blocker != null)
                _viewOfflineNotice = "Co-op is unavailable: " + PatchHealth.Blocker;
            else if (PatchHealth.FaultedSets != null)
                _viewOfflineNotice = "Will not sync (patch failed): " + (PatchHealth.DegradedSets ?? PatchHealth.FaultedSets);
            else if (PatchHealth.DegradedSets != null)
                _viewOfflineNotice = "Partial sync (incomplete patches): " + PatchHealth.DegradedSets;
            else
                _viewOfflineNotice = "";

            _viewNetState = _net.State;
            _viewNetOverSteam = _net.OverSteam;
            _viewNetSteamFriendsOnly = _net.SteamFriendsOnly;
            _viewNetPeerCount = _net.PeerCount;
            _viewNetAcceptingClients = _net.AcceptingClients;
            _viewNetHostLabel = _net.HostLabel ?? "";
            _viewNetTransportStatus = _net.TransportStatus ?? "";
            _viewJoinDestination = _coop.JoinDestination ?? "";

            bool busy = _viewLeavingWorld || _viewSavingBeforeJoin || _coop.FastReconnectFallbackPending ||
                        _viewNetState == LinkState.Connecting || _viewNetState == LinkState.Handshaking ||
                        (_net.Role == Role.Client && _viewNetState == LinkState.Connected && !_coop.ClientJoined) ||
                        (dedicatedActive && !dedicatedPlaying && (!bubbleHosting || !_coop.IsInOwnHostedBubbleWorld));
            _mode = busy ? Mode.Connecting
                  : (_net.Role == Role.Host || bubbleHosting) ? Mode.Hosting
                  : ((_net.Role == Role.Client && _viewNetState == LinkState.Connected) || dedicatedPlaying) ? Mode.Joined
                  : Mode.Offline;
            _steamInvites = _visible && dedicatedPlaying && _mode == Mode.Joined
                ? _steamInvites?.Sync(_coop.Dedicated) : null;
            _viewSteamInvites = _steamInvites;
            _viewSettings = _settingsOpen;
            bool dedicatedCheckingMods = dedicatedActive && !dedicatedPlaying &&
                _coop.Dedicated != null && _coop.Dedicated.State == DedicatedClientState.CheckingMods;
            // A joining player has to answer the mod question and watch the download: that part of
            // the mod section belongs to the join, not to the settings.
            _viewModsPrompt = _net.Role != Role.Host && !bubbleHosting &&
                ((!dedicatedActive && (_modView.Deciding || !string.IsNullOrEmpty(_modView.Text))) ||
                 (dedicatedCheckingMods && (_modView.Deciding || !string.IsNullOrEmpty(_modView.Text))) ||
                 (dedicatedPlaying && _modView.HasDedicatedLocalMods));
            _viewError = !string.IsNullOrEmpty(_net.LastError)
                ? _net.LastError
                : (_viewDedicatedFailed ? (_coop.Dedicated.LastError ?? "") : "");
            _viewStatus = _status ?? "";
            // Shown even with logging switched off — this is the only surface for an actionable failure.
            _viewNotice = CoopBehaviour.LastNotice ?? "";

            string joinProgress = _coop.JoinProgress ?? "";
#if !THUNDERSTORE
            if (dedicatedCheckingMods && _coop.Mods != null && _coop.Mods.IsDownloading && !string.IsNullOrEmpty(_modView.Text))
                _viewConnectingText = _modView.Text;
            else
#endif
            if (joinProgress.Length > 0)
                _viewConnectingText = joinProgress;
            else if (dedicatedCheckingMods)
                _viewConnectingText = "Checking mod compatibility with " + (_viewJoinDestination.Length > 0 ? _viewJoinDestination : "dedicated server") + "...";
            else if (dedicatedActive)
                _viewConnectingText = "Connecting to dedicated server " + (_viewJoinDestination.Length > 0 ? _viewJoinDestination : "...") +
                    (_coop.Dedicated != null ? " (" + _coop.Dedicated.State + ")" : "") + "...";
            else if (_viewNetOverSteam)
                _viewConnectingText = "Connecting to " + _viewNetHostLabel + " over Steam (" + _viewNetTransportStatus + ")...";
            else
                _viewConnectingText = "Connecting to " + _viewJoinDestination + "...";
            _viewCanCancelConnect = !_viewLeavingWorld && !_viewSavingBeforeJoin && !GameState.currentlyLoading;

            if (_viewIsDedicated)
            {
                CoopSessionContext auth = _coop.Authority;
                DedicatedClientSession ded = _coop.Dedicated;
                if (auth != null && auth.HasBubbleAssignment)
                {
                    int remoteMembers = ded != null && ded.Bubbles != null ? ded.Bubbles.OtherMemberCount : 0;
                    _viewDedicatedSummary = "Bubble #" + auth.ActiveBubbleId +
                        (auth.IsBubbleLeader ? " (Leader)" : " (Member)") +
                        ", bubble peers: " + remoteMembers;
                }
                else if (dedicatedPlaying)
                {
                    _viewDedicatedSummary = "Assigned bubble: resolving...";
                }
                else
                {
                    _viewDedicatedSummary = ded != null ? ("State: " + ded.State) : "Connecting...";
                }
            }
            else
            {
                _viewDedicatedSummary = "";
            }

            string diagState = _viewDedicatedFailed ? ("Dedicated:" + _coop.Dedicated.State) : _viewNetState.ToString();
            string diagTransport = _viewDedicatedFailed ? "Dedicated UDP/Relay" : (_viewNetOverSteam ? "Steam" : "LAN");
            string diagHost = _viewDedicatedFailed ? _viewJoinDestination : _viewNetHostLabel;
            string diagDetail = _viewDedicatedFailed ? (_coop.Dedicated.LastError ?? "") : (_net.LastDisconnectReason ?? "");
            _viewFailDiagLine = "State: " + diagState + "    Transport: " + diagTransport +
                                "    Host: " + diagHost + "    Detail: " + diagDetail;

            _viewOverlayVisible = _coop.OverlayVisible;
            _viewTeleportAvailable = _coop.Teleport.Available;
#if !THUNDERSTORE
            _viewAllowModHosting = (!dedicatedActive || bubbleHosting) && _net.Role != Role.Client;
#endif
            _viewCanChangeSaveSlot = _mode == Mode.Offline && !_viewLeavingWorld && !_viewSavingBeforeJoin;
            _viewCrewEmptyText = _mode == Mode.Offline ? "No active session."
                : bubbleHosting ? "Bubble world server running."
                : dedicatedPlaying ? "Connected to dedicated WorldServer."
                : "Waiting for crew state...";
            _viewConfirmWorldJoin = ConfirmWorldJoin;
            ViewHostedSlotChoice = ConfirmWorldJoin && _coop.HasHostedSlotChoice;
            _viewLeavesHostCopy = _coop.PendingJoinLeavesHostCopy;
            _viewReplacesOwnSave = _coop.PendingJoinReplacesOwnSave;
            _viewJoinFailure = _coop.JoinFailure ?? "";
            _viewNeedsPasscode = _coop.NeedsPasscodePrompt;
            _viewPasscodeWrong = _coop.PasscodePromptWrongAttempt;
            _viewSavedTarget = SavedTargetLabel();
            _viewLanHosts = _coop.LanSearch.Running ? _coop.LanSearch.Hosts : new LanHost[0];
            _viewBookmarks = _coop.Bookmarks != null ? _coop.Bookmarks.Snapshot() : new SavedHostEntry[0];
            _viewReconnectActive = _coop.Reconnect != null && _coop.Reconnect.Active;
            if (_viewReconnectActive)
            {
                _viewReconnectAttempt = _coop.Reconnect.Attempt;
                _viewReconnectMax = _coop.Reconnect.MaxAttempts;
                _viewReconnectSecs = _coop.Reconnect.SecondsRemaining(Time.unscaledTime);
                _viewReconnectLabel = _coop.Reconnect.Target?.Label ?? "";
            }
            else
            {
                _viewReconnectAttempt = _viewReconnectMax = _viewReconnectSecs = 0;
                _viewReconnectLabel = "";
            }
            if (_mode == Mode.Offline && _viewJoinFailure.Length > 0)
            {
                JoinTarget ft = _coop.FailedJoinTarget;
                int hintPort = ft != null ? ft.Port : (int.TryParse(_port, out int fp) ? fp : Plugin.Cfg.Port.Value);
                _viewFailureHint = ConnectionHints.Explain(
                    ft != null ? ft.Transport : (_steamMode ? JoinTransport.Steam : JoinTransport.Lan),
                    ft != null ? ft.Address : _joinIp,
                    hintPort,
                    _viewJoinFailure,
                    _net.LastDisconnectReason,
                    _steamReady || _steamMode);
            }
            else
            {
                _viewFailureHint = default(ConnectionHint);
            }
            _viewCrewVolume = Plugin.Cfg.CrewSoundsVolume.Value;
            _viewEmoteVolume = Plugin.Cfg.EmoteVoiceVolume.Value;
            _viewMusicVolume = Plugin.Cfg.CrewMusicVolume.Value;
            _viewSoundOcclusion = Plugin.Cfg.SoundOcclusion.Value;
            _viewVoiceEnabled = Plugin.Cfg.VoiceEnabled.Value;
            _viewVoiceOpenMic = Plugin.Cfg.VoiceOpenMic.Value;
            _viewVoiceRnnoise = Plugin.Cfg.VoiceNoiseSuppression.Value;
            _viewVoiceVolume = Plugin.Cfg.CrewVoiceVolume.Value;
            _viewVoiceMicGain = Plugin.Cfg.VoiceMicGain.Value;
            _viewVoiceVad = Plugin.Cfg.VoiceVadThreshold.Value;
            _viewVoiceVisualMode = CoopSettingsLogic.ClampVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value);
            _viewVoiceDevice = Plugin.Cfg.VoiceInputDevice.Value ?? "";
            _viewPttKeyLabel = CoopKeybinds.FormatKey(Plugin.Cfg.PushToTalkKey.Value);
            _viewShoutKeyLabel = CoopKeybinds.FormatKey(Plugin.Cfg.VoiceShoutKey.Value);
            VoiceSync vs = _coop.Voice;
            _viewVoiceDevices = _viewSettings && vs != null ? vs.GetInputDevices() : Array.Empty<string>();
            _viewMicTestActive = vs != null && vs.MicTestActive;
            _viewVoiceLevel = vs != null ? vs.LocalInputLevel : 0f;
            _viewVoiceVadProb = vs != null ? vs.LocalVadProb : 0f;
            _viewVoiceTransmitting = vs != null && vs.LocalTransmitting;
            _viewVoiceCodecReady = vs != null && vs.CodecReady;
            _viewVoiceNativeRnnoise = vs != null && vs.NativeRnnoiseReady;
            _viewVoiceMicCapturing = vs != null && vs.MicCapturing;
            _viewVoiceError = vs != null ? (vs.StatusError ?? "") : "";
            _viewSaveSlot = CoopSettingsLogic.ClampSaveSlot(Plugin.Cfg.CoopSaveSlot.Value);
            _viewAutoReconnect = Plugin.Cfg.AutoReconnect.Value;
            _viewConnIndicator = Plugin.Cfg.ConnectionIndicator.Value;
            _viewMenuKeyLabel = CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value);
            KeyCode emoteKey = Plugin.Cfg.EmoteKey.Value;
            _viewEmoteKeyLabel = emoteKey != KeyCode.None ? CoopKeybinds.FormatKey(emoteKey) : "";
            _viewControlsOpen = _viewSettings && _controlsOpen;
            if (_viewControlsOpen)
            {
                CoopKeybindEntry[] keyEntries = CoopKeybinds.Entries;
                if (_viewKeyLabels == null || _viewKeyLabels.Length != keyEntries.Length)
                {
                    _viewKeyLabels = new string[keyEntries.Length];
                    _viewKeyConflicts = new string[keyEntries.Length];
                    _viewKeyRevision = -1;
                }
                _viewKeyCaptureIndex = CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.CoopWindow
                    ? CoopKeybinds.ActiveIndex
                    : -1;
                float now = Time.unscaledTime;
                if (_viewKeyRevision != CoopKeybinds.Revision || now >= _viewKeyPollAt)
                {
                    CoopKeybinds.FillConflicts(_viewKeyLabels, _viewKeyConflicts);
                    _viewKeyRevision = CoopKeybinds.Revision;
                    _viewKeyPollAt = now + 0.25f;
                }
            }
            else
            {
                _viewKeyCaptureIndex = -1;
            }
#if !THUNDERSTORE
            _viewUpdateVersion = UpdateChecker.HasUpdate ? (UpdateChecker.LatestVersion ?? "") : "";
            _viewUpdateUrl = UpdateChecker.ReleaseUrl ?? "";
#endif
            RefreshHostAddresses();
            _viewInWorld = GameState.playing && !GameState.currentlyLoading;
            _viewInHostWorldCopy = _coop.PendingJoinLeavesHostCopy;
            _viewAdvanced = _technicalSettingsOpen;
            _viewCanUseWorldPause = _coop.CanUseWorldPause;
            _viewAdminCommandPending = _coop.DedicatedAdminCommandPending;
            _viewAdminStatus = _coop.DedicatedAdminStatus();
            _viewWorldPauseLabel = _viewCanUseWorldPause ? _coop.WorldPauseLabel : "";

            _coop.GetClientProfileSnapshot(out _viewClientSlot, out _viewClientHasSavedStart, out string profileShortId);
            string slotTag = "#" + (_viewClientSlot + 1) + (_viewClientSlot == 0 ? " (Main)" : "");
            _viewClientProfileSummary = !string.IsNullOrEmpty(profileShortId)
                ? (slotTag + "  id:" + profileShortId)
                : (_viewClientHasSavedStart ? (slotTag + "  saved") : (slotTag + "  new start"));
            _viewCanManageClient = _coop.CanManageClientProfile;
            float rtNow = Time.realtimeSinceStartup;
            _viewResetClientConfirm = rtNow < _resetClientConfirmUntil;
            _viewNewBubbleConfirm = rtNow < _newBubbleConfirmUntil;
            if (_mode == Mode.Offline && (!_viewInWorld || _viewInHostWorldCopy) && rtNow >= _standaloneCheckAt)
            {
                _standaloneCheckAt = rtNow + 0.5f;
                _cachedStandaloneBubbleExists = EmbeddedHostController.HasStandaloneNewWorldCheckpoint();
            }
            _viewHasStandaloneBubbleWorld = _cachedStandaloneBubbleExists;
        }

        private void DrawWindow()
        {
            if (CoopKeybinds.IsCaptureSuppressing &&
                (Event.current.type == EventType.KeyDown || Event.current.type == EventType.KeyUp))
            {
                GUIUtility.keyboardControl = 0;
                Event.current.Use();
            }
            if ((Event.current.type == EventType.MouseDown ||
                 Event.current.type == EventType.MouseUp ||
                 Event.current.type == EventType.MouseDrag) &&
                Event.current.button != 0)
            {
                Event.current.Use();
            }
            float w = Mathf.Min(WindowWidth, Screen.width - 20f);
            float maxHeight = Mathf.Max(200f, Screen.height - 80f);
            if (Event.current.type == EventType.Layout)
            {
                Snapshot();
                // The window is as tall as what it shows; the scroll bar takes its strip only when
                // the content does not fit the screen.
                bool scrolls = _contentHeight + 26f > maxHeight;
                _contentWidth = w - 28f - (scrolls ? 16f : 0f);
            }
            float h = Mathf.Min(_contentHeight + 26f, maxHeight);
            float x = Mathf.Max(10f, Screen.width - w - 18f);
            float y = 60f;
            var rect = new Rect(x, y, w, h);

            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _backdropTex, ScaleMode.StretchToFill);
            GUI.DrawTexture(new Rect(rect.x + 6f, rect.y + 6f, rect.width, rect.height), _shadowTex, ScaleMode.StretchToFill);
            GUI.DrawTexture(new Rect(rect.x - 1f, rect.y - 1f, rect.width + 2f, rect.height + 2f), _borderTex, ScaleMode.StretchToFill);
            GUI.DrawTexture(rect, _windowTex, ScaleMode.StretchToFill);
            GUILayout.BeginArea(new Rect(x + 14f, y + 12f, w - 28f, h - 24f));
            _scroll = GUILayout.BeginScrollView(_scroll);
            GUILayout.BeginVertical(GUILayout.Width(_contentWidth));

            DrawHeader();
#if !THUNDERSTORE
            if (_restartPending)
            {
                DrawRestartBanner();
                GUILayout.Space(8f);
            }
            if (_viewUpdateVersion.Length > 0)
            {
                DrawUpdateBanner();
                GUILayout.Space(6f);
            }
#endif
            DrawSession();
            if (_viewModsPrompt) DrawModsPrompt();
            DrawCrew();
            DrawTeleport();
            DrawSettings();
            DrawMessages();

            GUILayout.EndVertical();
            string focused = GUI.GetNameOfFocusedControl();
            _typingText = GUIUtility.keyboardControl != 0
                && !string.IsNullOrEmpty(focused)
                && focused.StartsWith("CoopMenuField_", StringComparison.Ordinal);
            if (Event.current.type == EventType.Repaint)
                _contentHeight = GUILayoutUtility.GetLastRect().height;
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private float CardInner => _contentWidth - _card.padding.horizontal;

        /// <summary>Width of one of <paramref name="count"/> equal buttons filling a card row.</summary>
        private float Split(int count) => (CardInner - 4f * (count + 1) - 2f) / count;

        private void DrawHeader()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(_viewClientSlot > 0 ? ("Sailwind Co-op [Client #" + (_viewClientSlot + 1) + "]") : "Sailwind Co-op", _title);
            GUILayout.FlexibleSpace();
            GUILayout.Label(HeaderStateText(), StatePill(), GUILayout.Width(112f), GUILayout.Height(22f));
            if (GUILayout.Button("X", _ghostButton, GUILayout.Width(26f), GUILayout.Height(22f)))
                SetVisible(false);
            GUILayout.EndHorizontal();
            Rect line = GUILayoutUtility.GetRect(1f, 1f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint) GUI.DrawTexture(line, _lineTex, ScaleMode.StretchToFill);
            GUILayout.Space(8f);
        }

        private void DrawSession()
        {
            GUILayout.BeginVertical(_card);
            if (_viewConfirmWorldJoin) { DrawWorldJoinConfirmation(); GUILayout.EndVertical(); return; }
            if (_mode == Mode.Offline && _viewNeedsPasscode)
            {
                DrawPasscodePrompt();
                GUILayout.EndVertical();
                return;
            }
            // A failed attempt, not any lost link: a session that ran and then dropped is no failed
            // join, and its reason is in the message lines below.
            if (_mode == Mode.Offline && _viewJoinFailure.Length > 0)
            {
                DrawConnectionFailure();
                GUILayout.EndVertical();
                return;
            }
            if (_mode == Mode.Offline && _viewReconnectActive)
            {
                DrawAutoReconnect();
                GUILayout.EndVertical();
                return;
            }
            switch (_mode)
            {
                case Mode.Offline: DrawSessionOffline(); break;
                case Mode.Connecting: DrawSessionConnecting(); break;
                case Mode.Hosting: DrawSessionHosting(); break;
                default: DrawSessionJoined(); break;
            }
            if (_viewCanUseWorldPause)
            {
                bool enabled = GUI.enabled;
                GUI.enabled = enabled && !_viewAdminCommandPending;
                if (GUILayout.Button(_viewWorldPauseLabel, _button, GUILayout.Height(ButtonHeight)))
                    _coop.ToggleWorldPause();
                GUI.enabled = enabled;
            }
            GUILayout.EndVertical();
        }

        private void DrawSessionOffline()
        {
            // One screen, no steps: every way in is one press from here. Host a game starts at once
            // with the remembered settings; what is rarely changed sits under Advanced.
            bool available = _viewOfflineAvailable;
            bool canJoin = _viewCanJoin;
            bool steamUsable = _viewSteamUsable;

            GUILayout.BeginHorizontal();
            GUILayout.Label("CO-OP", _caption);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("LAN", _viewSteamMode ? _tab : _tabOn, GUILayout.Width(70f), GUILayout.Height(22f))) SetSteamMode(false);
            if (GUILayout.Button("Steam", _viewSteamMode ? _tabOn : _tab, GUILayout.Width(70f), GUILayout.Height(22f))) SetSteamMode(true);
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Name", _muted, GUILayout.Width(CaptionWidth));
            GUI.SetNextControlName("CoopMenuField_PlayerName");
            _playerName = GUILayout.TextField(_playerName, 32, _textField, GUILayout.Height(FieldHeight));
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Client", _muted, GUILayout.Width(CaptionWidth));
            GUI.enabled = _viewCanManageClient;
            if (GUILayout.Button("<", _smallButton, GUILayout.Width(26f), GUILayout.Height(FieldHeight)))
            {
                GUIUtility.keyboardControl = 0;
                CommitEditedPlayerNameIfDirty();
                _resetClientConfirmUntil = 0f;
                if (_coop.TryCycleClientProfile(-1, out string msg))
                    _status = msg;
            }
            GUILayout.Label(_viewClientProfileSummary, _cell, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true), GUILayout.Height(FieldHeight));
            if (GUILayout.Button(">", _smallButton, GUILayout.Width(26f), GUILayout.Height(FieldHeight)))
            {
                GUIUtility.keyboardControl = 0;
                CommitEditedPlayerNameIfDirty();
                _resetClientConfirmUntil = 0f;
                if (_coop.TryCycleClientProfile(+1, out string msg))
                    _status = msg;
            }
            if (GUILayout.Button("New Client", _smallButton, GUILayout.Width(86f), GUILayout.Height(FieldHeight)))
            {
                GUIUtility.keyboardControl = 0;
                CommitEditedPlayerNameIfDirty();
                _resetClientConfirmUntil = 0f;
                if (_coop.TrySwitchToNewClientProfile(out string msg))
                    _status = msg;
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Space(CaptionWidth + 4f);
            GUI.enabled = _viewCanManageClient && (_viewClientHasSavedStart || _viewInHostWorldCopy);
            if (GUILayout.Button(
                _viewResetClientConfirm ? "Confirm Reset" : "Reset Start",
                _viewResetClientConfirm ? _dangerButton : _smallButton,
                GUILayout.Height(22f),
                GUILayout.ExpandWidth(true)))
            {
                GUIUtility.keyboardControl = 0;
                if (_viewResetClientConfirm)
                {
                    _resetClientConfirmUntil = 0f;
                    CommitEditedPlayerNameIfDirty();
                    if (_coop.TryResetCurrentClientProfile(out string msg))
                        _status = msg;
                }
                else
                {
                    _resetClientConfirmUntil = Time.realtimeSinceStartup + 5f;
                    _status = "Click again within 5s to reset Client #" + (_viewClientSlot + 1) + " start data";
                }
            }
            GUI.enabled = true;
            if (_viewInHostWorldCopy)
            {
                GUI.enabled = _viewCanManageClient;
                if (GUILayout.Button("Leave to Title", _button, GUILayout.Width(112f), GUILayout.Height(22f)))
                {
                    GUIUtility.keyboardControl = 0;
                    _resetClientConfirmUntil = 0f;
                    _coop.ReturnToTitleFromHostCopy();
                    _status = "Returning to title screen...";
                }
                GUI.enabled = true;
            }
            GUILayout.EndHorizontal();

            GUI.enabled = available && _viewInWorld && steamUsable;
            if (GUILayout.Button(_viewInWorld ? "Host a game" : "Host a game (load a save first)", _primaryButton,
                                 GUILayout.Height(ButtonHeight + 4f)))
                StartHost();
            GUI.enabled = true;

            GUILayout.Space(2f);
            bool canHostBubble = available && !_viewSavingBeforeJoin;
            if (_viewInWorld && !_viewInHostWorldCopy)
            {
                GUI.enabled = canHostBubble;
                if (GUILayout.Button("Host Bubble World (Multi-Ship)", _button, GUILayout.Height(ButtonHeight)))
                    StartBubbleHost();
                GUI.enabled = true;
            }
            else if (!_viewHasStandaloneBubbleWorld)
            {
                GUI.enabled = canHostBubble;
                if (GUILayout.Button("Host New Bubble World (Separate Starts)", _button, GUILayout.Height(ButtonHeight)))
                    StartStandaloneBubbleHost(resetExisting: false);
                GUI.enabled = true;
            }
            else
            {
                float half = Split(2);
                GUILayout.BeginHorizontal();
                GUI.enabled = canHostBubble;
                if (GUILayout.Button("Continue Bubble World", _button, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                    StartStandaloneBubbleHost(resetExisting: false);
                if (GUILayout.Button(_viewNewBubbleConfirm ? "Confirm Wipe?" : "New Bubble World",
                                     _viewNewBubbleConfirm ? _dangerButton : _button,
                                     GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                {
                    if (_viewNewBubbleConfirm)
                    {
                        _newBubbleConfirmUntil = 0f;
                        StartStandaloneBubbleHost(resetExisting: true);
                    }
                    else
                    {
                        _newBubbleConfirmUntil = Time.realtimeSinceStartup + 5f;
                        _status = "Click again within 5s to start a fresh standalone bubble world";
                    }
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Bubble port", _muted, GUILayout.Width(80f));
            GUI.SetNextControlName("CoopMenuField_BubblePort");
            _bubblePort = GUILayout.TextField(_bubblePort, 5, _textField, GUILayout.Width(72f), GUILayout.Height(FieldHeight));
            GUILayout.Space(6f);
            if (GUILayout.Button(_viewBubbleSteamRelayWanted ? "Steam relay: ON" : "Steam relay: off",
                                 _viewBubbleSteamRelayWanted ? _tabOn : _tab, GUILayout.Height(FieldHeight)))
                _bubbleSteamRelayWanted = !_bubbleSteamRelayWanted;
            GUILayout.EndHorizontal();

            if (_viewSavedTarget.Length > 0)
            {
                GUI.enabled = canJoin;
                if (GUILayout.Button("Join again: " + _viewSavedTarget, _button, GUILayout.Height(ButtonHeight))) JoinSavedTarget();
                GUI.enabled = true;
            }
            if (_viewBookmarks.Length > 0)
                DrawBookmarks(canJoin);

            if (_viewSteamMode && !_viewSteamReady)
            {
                GUILayout.Label(_viewSteamError.Length == 0 ? "Starting Steam..." : _viewSteamError, _muted);
                if (GUILayout.Button("Retry Steam", _smallButton, GUILayout.Width(ButtonWidth), GUILayout.Height(22f))) _steamInitTried = false;
            }
            else if (_viewSteamMode)
            {
                DrawSteam(canJoin);
                GUI.enabled = canJoin;
                if (GUILayout.Button("Join Dedicated / Bubble (Steam ID)", _button, GUILayout.Height(ButtonHeight)))
                    JoinDedicatedFromSteamField();
                GUI.enabled = true;
            }
            else
            {
                DrawLanHosts(canJoin);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Join", _muted, GUILayout.Width(CaptionWidth));
                GUI.SetNextControlName("CoopMenuField_JoinIp");
                string editedJoinIp = GUILayout.TextField(_joinIp, 128, _textField, GUILayout.Height(FieldHeight));
                if (!string.Equals(editedJoinIp, _joinIp, StringComparison.Ordinal))
                {
                    _joinIp = editedJoinIp;
                    _universalJoinInput = editedJoinIp;
                }
                GUI.enabled = canJoin;
                if (GUILayout.Button("Join", _primaryButton, GUILayout.Width(64f), GUILayout.Height(FieldHeight))) Join();
                if (GUILayout.Button("Dedicated", _button, GUILayout.Width(82f), GUILayout.Height(FieldHeight))) JoinDedicatedSmart();
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                GUILayout.Label("Type host IP, blank for this PC, or steam:<SteamID> for Dedicated.", _muted);
            }
            // Enter triggers join only when focused on a join field (or unfocused), never inside other settings inputs.
            string enterFocus = GUI.GetNameOfFocusedControl();
            bool enterTargetsJoin = string.IsNullOrEmpty(enterFocus) ||
                                    enterFocus == "CoopMenuField_JoinIp" ||
                                    enterFocus == "CoopMenuField_SteamJoinId";
            if (canJoin && steamUsable && enterTargetsJoin && !CoopKeybinds.IsCaptureSuppressing &&
                Event.current.type == EventType.KeyDown &&
                (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter))
            {
                if (!_viewSteamMode && (_joinIp ?? "").TrimStart().StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                    JoinDedicatedSmart();
                else
                    Join();
                Event.current.Use();
            }

            if (_viewOfflineNotice.Length > 0)
                GUILayout.Label(_viewOfflineNotice, _muted);

            DrawTechnicalSettings();
        }

        private const float LanCrewColumn = 54f, LanAddressColumn = 124f, LanJoinColumn = 86f, LanRowHeight = 30f;

        /// <summary>
        /// The games that answered on the local network, each with its own Join. The list fills and
        /// empties by itself while this screen is open; the address field below stays for a host that
        /// does not answer (another network, a firewall, a build without the search).
        /// </summary>
        private void DrawLanHosts(bool canJoin)
        {
            GUILayout.Label("GAMES ON THIS NETWORK", _caption);
            if (_viewLanHosts.Length == 0)
            {
                GUILayout.Label("Looking for games... none found yet.", _muted);
                GUILayout.Space(4f);
                return;
            }
            for (int i = 0; i < _viewLanHosts.Length; i++)
            {
                LanHost host = _viewLanHosts[i];
                int localProtocol = Protocol.VersionForHost(host.IsDedicated);
                bool sameProtocol = host.ProtocolVersion == localProtocol;
                bool full = host.Players >= host.MaxPlayers;
                GUILayout.BeginHorizontal(_lanRow);
                string displayName = string.IsNullOrEmpty(host.HostName) ? "Host" : host.HostName;
                if (host.IsDedicated) displayName += " [Server]";
                GUILayout.Label(displayName, _lanName, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true), GUILayout.Height(LanRowHeight));
                GUILayout.Label(host.Players + "/" + host.MaxPlayers, full ? _lanCellWarn : _lanCell, GUILayout.Width(LanCrewColumn), GUILayout.Height(LanRowHeight));
                GUILayout.Label(host.Address, _lanCell, GUILayout.Width(LanAddressColumn), GUILayout.Height(LanRowHeight));
                bool open = sameProtocol && host.Accepting && !full;
                GUI.enabled = canJoin && open;
                if (GUILayout.Button(!host.Accepting ? "Locked" : full ? "Full" : "Join", open ? _primaryButton : _button,
                                     GUILayout.Width(LanJoinColumn), GUILayout.Height(LanRowHeight)))
                    JoinLanHost(host);
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                if (!sameProtocol)
                    GUILayout.Label("Cannot join " + (string.IsNullOrEmpty(host.HostName) ? "this host" : host.HostName) + ": " +
                                    ModVersions.ProtocolMismatch(host.ProtocolVersion, localProtocol, host.ModVersion) + ".", _notice);
            }
            GUILayout.Space(4f);
        }

        private void JoinLanHost(LanHost host)
        {
            // Through the address field, so the join is remembered and retried like a typed one.
            bool ownPort = int.TryParse(_port, out int fieldPort) && fieldPort == host.Port;
            _joinIp = ownPort ? host.Address : JoinPreferences.FormatEndpoint(host.Address, host.Port);
            _universalJoinInput = _joinIp;
            if (host.IsDedicated)
            {
                JoinDedicated();
            }
            else
            {
                _steamModeWanted = false;
                if (LocalInstanceSlot.CurrentSlot <= 0)
                    Plugin.Cfg.UseSteam.Value = false;
                JoinUniversal(_joinIp);
            }
        }

        private void DrawTechnicalSettings()
        {
            if (GUILayout.Button(_viewAdvanced ? "Advanced settings (hide)" : "Advanced settings (show)", _ghostButton, GUILayout.Height(25f)))
                _technicalSettingsOpen = !_technicalSettingsOpen;
            if (_viewAdvanced)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Port", _muted, GUILayout.Width(CaptionWidth));
                GUI.SetNextControlName("CoopMenuField_Port");
                _port = GUILayout.TextField(_port, 5, _textField, GUILayout.Width(80f), GUILayout.Height(FieldHeight));
                GUILayout.EndHorizontal();
                if (_viewSteamMode && _viewSteamReady)
                {
                    DrawSteamSelf();
                    DrawSteamAdmission();
                }
                GUILayout.Label("Listen interface: " + _viewCfgListenIp + "    Guests: " + _viewCfgMaxClients +
                                "    Save slot: " + CoopSettingsLogic.FormatSaveSlot(_viewSaveSlot), _muted);
            }
        }

        private void StartHost()
        {
            if (!TryApplyConnectionFields(out int port)) return;
            bool useSteam = _steamMode && _steamReady;
            if (Plugin.Cfg == null || !Plugin.Cfg.IsClassicP2PHostMode)
            {
                _coop.StartEmbeddedBubbleHostSession(port, enableSteam: useSteam);
                _status = _coop.IsBubbleHosting
                    ? "Multi-ship world hosted"
                    : (!_coop.HasHostedSlotChoice && string.IsNullOrEmpty(_coop.JoinFailure) ? "Starting multi-ship world..." : "");
                return;
            }
            _coop.StartHostSession(port, useSteam);
            // A refused start explains itself in the notice line.
            _status = _net.Role == Role.Host ? "Session opened" : "";
        }

        private void StartBubbleHost()
        {
            if (!int.TryParse(_bubblePort, out int port) || port < 1 || port > 65535)
            {
                _status = "Enter a valid Bubble host port (1..65535)";
                return;
            }
            ApplyPlayerName(_playerName);
            if (_bubbleSteamRelayWanted && !SteamLink.Ready)
                SteamLink.EnsureReady();
            if (_bubbleSteamRelayWanted && !SteamLink.Ready)
            {
                _status = "Steam relay is unavailable; check Steam or turn Steam relay off";
                return;
            }
            _coop.StartEmbeddedBubbleHostSession(port, _bubbleSteamRelayWanted);
            _status = _coop.IsBubbleHosting ? "Bubble world host started on port " + port : "";
        }

        private void StartStandaloneBubbleHost(bool resetExisting)
        {
            if (!int.TryParse(_bubblePort, out int port) || port < 1 || port > 65535)
            {
                _status = "Enter a valid Bubble host port (1..65535)";
                return;
            }
            ApplyPlayerName(_playerName);
            if (_bubbleSteamRelayWanted && !SteamLink.Ready)
                SteamLink.EnsureReady();
            if (_bubbleSteamRelayWanted && !SteamLink.Ready)
            {
                _status = "Steam relay is unavailable; check Steam or turn Steam relay off";
                return;
            }
            _standaloneCheckAt = 0f;
            _coop.StartStandaloneBubbleWorldSession(port, _bubbleSteamRelayWanted, resetExistingWorld: resetExisting);
            _status = _coop.IsBubbleHosting ? "Standalone bubble world started on port " + port : "";
        }

        private void JoinDedicatedSmart()
        {
            string clean = JoinPreferences.StripQuotesAndLineBreaks(_joinIp);
            if (!JoinPreferences.TryParseUniversal(clean, _port, _playerName, out JoinTarget target))
            {
                _status = "Enter an IP, domain, IP:port, srv:<host>, or steam:<SteamID> for Dedicated";
                return;
            }
            ApplyPlayerName(target.PlayerName);
            if (target.Transport == JoinTransport.Steam)
            {
                int steamPort = target.Port > 0
                    ? target.Port
                    : (int.TryParse(_port, out int fp) && fp > 0 ? fp : Plugin.Cfg.Port.Value);
                _steamJoinId = target.Address;
                _universalJoinInput = clean;
                if (LocalInstanceSlot.CurrentSlot <= 0)
                    Plugin.Cfg.SteamJoinId.Value = target.Address;
                string steamHost = "steam:" + target.Address;
                _coop.StartDedicatedClientSession(steamHost, steamPort);
                _status = "Joining dedicated server " + steamHost + ":" + steamPort;
                return;
            }
            bool ownPort = int.TryParse(_port, out int fieldPort) && fieldPort == target.Port;
            _joinIp = ownPort ? target.Address : JoinPreferences.FormatEndpoint(target.Address, target.Port);
            _universalJoinInput = _joinIp;
            if (LocalInstanceSlot.CurrentSlot <= 0)
            {
                Plugin.Cfg.JoinIp.Value = _joinIp;
                if (ownPort) Plugin.Cfg.Port.Value = target.Port;
            }
            _coop.StartDedicatedClientSession(target.Address, target.Port);
            _status = "Joining dedicated server " + JoinPreferences.FormatEndpoint(target.Address, target.Port);
        }

        private void JoinDedicatedFromSteamField()
        {
            string raw = JoinPreferences.StripQuotesAndLineBreaks(_steamJoinId);
            if (raw.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                raw = raw.Substring(6).Trim();
            if (!TryParseSteamDedicatedEndpoint(raw, out string steamHost, out int steamPort))
            {
                _status = "Enter the 17-digit Steam ID of the dedicated / bubble host";
                return;
            }
            ApplyPlayerName(_playerName);
            _steamJoinId = steamHost.Substring(6);
            _universalJoinInput = _steamJoinId;
            if (LocalInstanceSlot.CurrentSlot <= 0)
                Plugin.Cfg.SteamJoinId.Value = _steamJoinId;
            _coop.StartDedicatedClientSession(steamHost, steamPort);
            _status = "Joining dedicated server " + steamHost + ":" + steamPort;
        }

        private bool TryParseSteamDedicatedEndpoint(string text, out string steamHost, out int port)
        {
            steamHost = "";
            port = int.TryParse(_port, out int fieldPort) && fieldPort >= 1 && fieldPort <= 65535
                ? fieldPort
                : Plugin.Cfg.Port.Value;
            string idPart = (text ?? "").Trim();
            int colon = idPart.IndexOf(':');
            if (colon >= 0)
            {
                string portPart = idPart.Substring(colon + 1).Trim();
                idPart = idPart.Substring(0, colon).Trim();
                if (!int.TryParse(portPart, out int parsedPort) || parsedPort < 1 || parsedPort > 65535)
                    return false;
                port = parsedPort;
            }
            if (!JoinPreferences.TryParseSteam(idPart, _playerName, out JoinTarget target))
                return false;
            steamHost = "steam:" + target.Address;
            return true;
        }

        private void DrawWorldJoinConfirmation()
        {
            if (ViewHostedSlotChoice)
            {
                GUILayout.Label("HOSTED WORLD FOUND", _caption);
                GUILayout.Label(CoopBehaviour.HostedSlotChoiceText, _text);
                if (GUILayout.Button("Resume hosted world", _primaryButton, GUILayout.Height(ButtonHeight))) ConfirmJoin();
                if (GUILayout.Button("Replace from current slot", _button, GUILayout.Height(ButtonHeight))) _coop.ReplaceHostedSlot();
                if (GUILayout.Button("Cancel", _button, GUILayout.Height(ButtonHeight))) _coop.CancelWorldJoin();
                return;
            }
            // Three different things are left behind, and the text says which: a host's world (not
            // saved, it is the host's), an own world (saved), or an own world sitting in the very
            // slot the join writes into (saved, then replaced).
            GUILayout.Label(_viewLeavesHostCopy ? "LEAVE AND JOIN?" : "SAVE AND JOIN?", _caption);
            GUILayout.Label("Join " + _viewJoinDestination, _text);
            GUILayout.Label(_viewLeavesHostCopy
                ? "You will leave this host's world. Your character's progress is saved to your guest profile; the world itself belongs to its host and is not saved here."
                : _viewReplacesOwnSave
                    ? "This world is in " + CoopSettingsLogic.FormatSaveSlot(_viewSaveSlot) + ", the slot co-op uses for a host's world. It will be saved and then REPLACED by the host's world. One copy is kept next to the save as a .bak file until the next join."
                    : "Your current world will be saved and closed before connecting. The host's world goes into its own save slot, not over this one.",
                _viewReplacesOwnSave ? _error : _text);
            GUILayout.Label(_viewReplacesOwnSave
                ? (CoopSettingsLogic.IsDedicatedCoopSlot(_viewSaveSlot)
                    ? "To keep this world, cancel and switch Guest save slot in Settings to another slot."
                    : "To keep this world, cancel and switch Guest save slot in Settings to Co-op (Slot 7) or a free slot.")
                : "After leaving, this world is not reopened automatically if the connection fails.", _muted);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cancel", _button, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight))) _coop.CancelWorldJoin();
            if (GUILayout.Button(_viewLeavesHostCopy ? "Leave and join" : "Save and join", _primaryButton, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                ConfirmWorldJoin = false;
                JoinConfirmationAccepted = true;
            }
            GUILayout.EndHorizontal();
        }

        private void DrawSessionConnecting()
        {
            if (_viewWaitingSpawn && _viewSpawnOptions != null)
            {
                GUILayout.Label("CHOOSE STARTING LOCATION", _caption);
                GUILayout.Label(_viewSpawnOptions.CrewMode == 1
                    ? "Mode: Single Server Crew (shared fleet & treasury)"
                    : "Mode: Solo by Default (form or join teams anytime)", _muted);
                GUILayout.Space(4f);
                SpawnOptionDto[] opts = _viewSpawnOptions.Options ?? Array.Empty<SpawnOptionDto>();
                for (int i = 0; i < opts.Length; i++)
                {
                    SpawnOptionDto opt = opts[i];
                    if (opt == null) continue;
                    GUILayout.BeginVertical(i % 2 == 0 ? _row : _rowAlt);
                    GUILayout.BeginHorizontal();
                    GUILayout.BeginVertical();
                    string header = opt.Title + (!string.IsNullOrEmpty(opt.HullName) ? "  [" + opt.HullName + "]" : "");
                    GUILayout.Label(header, _text);
                    if (!string.IsNullOrEmpty(opt.Subtitle))
                        GUILayout.Label(opt.Subtitle, _muted);
                    if (opt.StarterAmount > 0)
                        GUILayout.Label("Starter funds: " + opt.StarterAmount, _cellGood);
                    GUILayout.EndVertical();
                    GUILayout.FlexibleSpace();
                    string btnText = opt.Kind == 1 ? "Join Vessel" : "Start Here";
                    if (GUILayout.Button(btnText, _primaryButton, GUILayout.Width(104f), GUILayout.Height(30f)))
                    {
                        _coop.Dedicated?.SelectSpawnOption(opt);
                        _status = "Selected spawn: " + opt.Title;
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.EndVertical();
                    GUILayout.Space(2f);
                }
                GUILayout.Space(4f);
                GUI.enabled = _viewCanCancelConnect;
                if (GUILayout.Button("Cancel", _dangerButton, GUILayout.Width(Split(3)), GUILayout.Height(ButtonHeight)))
                {
                    _coop.DisconnectSession("menu");
                    _status = "Connection cancelled";
                }
                GUI.enabled = true;
                return;
            }

            GUILayout.Label("SESSION", _caption);
            GUILayout.Label(_viewConnectingText, _text);
            GUILayout.Space(4f);
            GUI.enabled = _viewCanCancelConnect;
            if (GUILayout.Button("Cancel", _dangerButton, GUILayout.Width(Split(3)), GUILayout.Height(ButtonHeight)))
            {
                _coop.DisconnectSession("menu");
                _status = "Connection cancelled";
            }
            GUI.enabled = true;
            GUILayout.Label("Scene loading may block input. After leaving, cancellation does not restore your previous world.", _muted);
        }

        private void DrawSessionHosting()
        {
            if (_viewIsBubbleHosting)
            {
                DrawSessionBubbleHosting();
                return;
            }
            GUILayout.Label("Your session is open", _caption);
            GUILayout.Label("Hosting on port " + _viewCfgPort + (_viewNetAcceptingClients ? "" : " - locked"), _text);
            GUILayout.Label((!_viewNetOverSteam ? "LAN"
                             : _viewNetSteamFriendsOnly ? "Steam friends only (" + _viewNetTransportStatus + ")"
                             : "LAN and Steam (" + _viewNetTransportStatus + ")") +
                            ", guests: " + _viewNetPeerCount, _muted);
            if (_hostingOverSteam)
            {
                DrawSteamSelf();
                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Steam friends", _smallButton, GUILayout.Width(110f), GUILayout.Height(22f)))
                {
                    if (!SteamLink.OpenFriendsOverlay()) _status = "Steam overlay is unavailable";
                }
                GUILayout.EndHorizontal();
                DrawSteamAdmission();
            }
            else
            {
                GUILayout.Label("Your LAN address (local network/VPN only):", _muted);
                GUILayout.BeginHorizontal();
                GUILayout.Label(_viewHostAddress, _text);
                if (GUILayout.Button("Copy address", _smallButton, GUILayout.Width(ButtonWidth), GUILayout.Height(22f)))
                {
                    GUIUtility.systemCopyBuffer = JoinPreferences.EndpointOf(_viewHostAddress);
                    _status = "LAN address copied";
                }
                GUILayout.EndHorizontal();
            }
            DrawWalletMode();
            GUILayout.Label("Guests: " + _viewNetPeerCount + " / " + _viewCfgMaxClients, _muted);
            GUILayout.Space(4f);
            float half = Split(2);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_viewNetAcceptingClients ? "Lock session" : "Open session", _button,
                                 GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
            {
                _net.SetAcceptingClients(!_net.AcceptingClients);
                _status = _net.AcceptingClients ? "Session open" : "Session locked";
            }
            if (GUILayout.Button("End session", _dangerButton, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
            {
                _coop.DisconnectSession("menu");
                _status = "Session stopped";
            }
            GUILayout.EndHorizontal();
        }

        private void DrawSessionBubbleHosting()
        {
            GUILayout.Label("BUBBLE WORLD SERVER", _caption);
            GUILayout.Label("Hosting embedded bubble world on port " + _viewBubbleHostPort, _text);
            if (_viewBubbleHostSummary.Length > 0)
                GUILayout.Label(_viewBubbleHostSummary, _muted);
            if (_viewHostAddress.Length > 0)
            {
                GUILayout.Label("LAN connect address (Dedicated / Bubble):", _muted);
                GUILayout.BeginHorizontal();
                GUILayout.Label(_viewHostAddress, _text);
                if (GUILayout.Button("Copy address", _smallButton, GUILayout.Width(ButtonWidth), GUILayout.Height(22f)))
                {
                    GUIUtility.systemCopyBuffer = JoinPreferences.EndpointOf(_viewHostAddress);
                    _status = "Bubble host address copied";
                }
                GUILayout.EndHorizontal();
            }
            if (_viewBubbleSteamId != 0UL)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Steam: steam:" + _viewBubbleSteamId + (_viewBubbleSteamName.Length > 0 ? " (" + _viewBubbleSteamName + ")" : ""), _muted);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Copy Steam", _smallButton, GUILayout.Width(110f), GUILayout.Height(22f)))
                {
                    GUIUtility.systemCopyBuffer = "steam:" + _viewBubbleSteamId;
                    _status = "Steam dedicated target copied";
                }
                GUILayout.EndHorizontal();
            }
            if (_viewDedicatedSummary.Length > 0)
                GUILayout.Label(_viewDedicatedSummary, _muted);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_viewBubbleAcceptingClients ? "Lock session" : "Open session", _smallButton, GUILayout.Width(116f), GUILayout.Height(22f)))
                ToggleAccepting();
            if (_viewBubbleSteamRelay)
            {
                if (GUILayout.Button(_steamFriendsOnly ? "Steam: Friends only" : "Steam: Anyone", _smallButton, GUILayout.Width(148f), GUILayout.Height(22f)))
                    SetSteamFriendsOnly(!_steamFriendsOnly);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            float half = Split(2);
            GUILayout.BeginHorizontal();
            if (_viewBubbleHasSourceSave)
            {
                if (GUILayout.Button("Sync World to Save", _primaryButton, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                {
                    string result = _coop.SyncEmbeddedBubbleWorldToSave();
                    _status = string.IsNullOrEmpty(result) ? "World synced to save" : result;
                }
            }
            else
            {
                if (GUILayout.Button("Save Checkpoint", _primaryButton, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                {
                    string result = _coop.SaveEmbeddedBubbleWorldCheckpoint();
                    _status = string.IsNullOrEmpty(result) ? "Checkpoint saved" : result;
                }
            }
            if (GUILayout.Button("Stop Bubble Host", _dangerButton, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
            {
                _coop.StopEmbeddedBubbleHostSession();
                _status = "Bubble host stopped";
            }
            GUILayout.EndHorizontal();
            if (_viewIsDedicated && (_viewIsBubbleHosting || (_viewCrewRoster != null && _viewCrewRoster.ViewerIsAdmin)))
            {
                GUILayout.Space(6f);
                DrawDedicatedAdminSection();
            }
        }

        /// <summary>Host: whose money the crew spends. Both choices are always visible.</summary>
        private void DrawWalletMode()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Money", _text, GUILayout.Width(92f), GUILayout.Height(22f));
            if (GUILayout.Button("Personal", _sharedWallet ? _tab : _tabOn, GUILayout.Width(96f), GUILayout.Height(22f)))
                SetSharedWallet(false);
            if (GUILayout.Button("Shared", _sharedWallet ? _tabOn : _tab, GUILayout.Width(78f), GUILayout.Height(22f)))
                SetSharedWallet(true);
            GUILayout.EndHorizontal();
            GUILayout.Label(_sharedWallet ? "Everyone spends and earns your money; all see one balance."
                                          : "Each player has a wallet; mission rewards are divided equally.", _muted);
        }

        private void SetSharedWallet(bool shared)
        {
            if (Plugin.Cfg.SharedWallet.Value == shared) return;
            Plugin.Cfg.SharedWallet.Value = shared;   // the session follows on its next tick
            _status = shared ? "The crew now uses your money" : "Every player uses a personal wallet again";
        }

        private void DrawSteamInvites()
        {
            // Use the immutable Layout snapshot until Repaint; only explicit clicks
            // update the next view. Refreshing friends never replays a pending send.
            var picker = _viewSteamInvites;
            if (picker == null)
            {
                if (GUILayout.Button("Invite via Steam", _button, GUILayout.Height(ButtonHeight)))
                    _steamInvites = SteamInvitePicker.Open(_coop.Dedicated);
                return;
            }

            GUILayout.Label(picker.Title, _caption);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(picker.Confirming ? "Cancel" : "Back", _button, GUILayout.Height(ButtonHeight)))
                _steamInvites = picker.Back();
            if (GUILayout.Button(picker.Primary, _primaryButton, GUILayout.Height(ButtonHeight)) && _steamInvites == picker)
                _steamInvites = picker.Activate(_coop.Dedicated);
            GUILayout.EndHorizontal();
            GUILayout.Label(picker.Message, _muted);
            if (!picker.Confirming)
            {
                for (int i = picker.First; i < picker.End; i++)
                    if (GUILayout.Button(picker.Label(i), _button, GUILayout.Height(ButtonHeight)))
                        _steamInvites = picker.Select(i);

                if (picker.Pages <= 1) return;
                GUILayout.BeginHorizontal();
                if (picker.Page > 0 && GUILayout.Button("< Previous page", _smallButton))
                    _steamInvites = picker.Move(-1);
                if (picker.Page + 1 < picker.Pages && GUILayout.Button("Next page >", _smallButton))
                    _steamInvites = picker.Move(1);
                GUILayout.EndHorizontal();
            }
        }

        private void DrawSessionJoined()
        {
            GUILayout.Label("SESSION", _caption);
            GUILayout.Label(_viewDedicatedPlaying ? "Connected to dedicated server " + _viewJoinDestination
                                                  : _viewNetOverSteam ? "Connected to " + _viewNetHostLabel + " over Steam"
                                                  : "Connected to " + _viewJoinDestination, _text);
            GUILayout.Label("Joined", _muted);
            GUILayout.Label(_viewDedicatedPlaying ? "Dedicated WorldServer (Bubble Authority)"
                                                  : _viewNetOverSteam ? _viewNetTransportStatus : "LAN", _muted);
            if (_viewDedicatedPlaying)
            {
                if (_viewDedicatedSummary.Length > 0)
                    GUILayout.Label(_viewDedicatedSummary, _muted);
                DrawSteamInvites();
                if (_viewSteamInvites != null) return;
            }
            else
            {
                GUILayout.Label(_sharedWallet ? "Money: the crew shares the host's wallet. Your own money is kept for you."
                                              : "Money: personal wallets; mission rewards are divided equally.", _muted);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button("Disconnect", _dangerButton, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                _coop.DisconnectSession("menu");
                _status = "Session stopped";
            }
            if (_viewDedicatedPlaying)
            {
                GUILayout.Space(6f);
                bool needsToken = !_viewIsBubbleHosting && _viewCrewRoster?.ViewerIsAdmin != true;
                if (needsToken && GUILayout.Button(_viewShowAdminToken ? "Hide admin controls" : "Admin token...",
                    _smallButton, GUILayout.Height(ButtonHeight)))
                    _showAdminToken = !_viewShowAdminToken;
                if (!needsToken || _viewShowAdminToken)
                    DrawDedicatedAdminSection();
            }
        }

        private void DrawDedicatedAdminSection()
        {
            GUILayout.Label("SERVER ADMIN", _caption);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Token", _muted, GUILayout.Width(54f));
            GUI.SetNextControlName("CoopMenuField_AdminToken");
            var session = _coop.Dedicated;
            string entered = GUILayout.PasswordField(session?.EnteredAdminToken ?? "", '*', 128, _textField, GUILayout.Height(FieldHeight));
            if (session?.State == DedicatedClientState.Playing)
                session.EnteredAdminToken = entered;
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            bool enabled = GUI.enabled;
            // A token enables an attempt, not admin status. The server verifies privileges.
            GUI.enabled = enabled && _viewCanUseWorldPause && !_viewAdminCommandPending;
            float quarter = Split(4);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Status", _smallButton, GUILayout.Width(quarter), GUILayout.Height(ButtonHeight)))
                SendAdmin(WorldAdminSubType.StatusQuery);
            if (GUILayout.Button("Save", _smallButton, GUILayout.Width(quarter), GUILayout.Height(ButtonHeight)))
                SendAdmin(WorldAdminSubType.SaveNow);
            if (GUILayout.Button(_viewWorldPauseLabel == "Resume world" ? "Resume" : "Pause",
                _smallButton, GUILayout.Width(quarter), GUILayout.Height(ButtonHeight)))
                _coop.ToggleWorldPause();
            if (GUILayout.Button("Drain", _smallButton, GUILayout.Width(quarter), GUILayout.Height(ButtonHeight)))
                SendAdmin(WorldAdminSubType.Drain);
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Target", _muted, GUILayout.Width(48f));
            GUI.SetNextControlName("CoopMenuField_AdminTarget");
            _adminTarget = GUILayout.TextField(_adminTarget, 96, _textField, GUILayout.Height(FieldHeight));
            if (GUILayout.Button("Kick", _button, GUILayout.Width(48f), GUILayout.Height(FieldHeight)))
            {
                string target = (_adminTarget ?? "").Trim();
                if (target.Length == 0)
                    _status = "Enter NetId or Name for Kick";
                else
                    SendAdmin(WorldAdminSubType.Kick, target);
            }
            if (GUILayout.Button("Reset", _smallButton, GUILayout.Width(52f), GUILayout.Height(FieldHeight)))
            {
                string target = (_adminTarget ?? "").Trim();
                if (target.Length == 0)
                    _status = "Enter NetId, Name, or PlayerId for Reset";
                else if (IsEmbeddedHostSelfResetTarget(target))
                    _status = "Stop the embedded server or use New Bubble World instead of resetting the active host player";
                else
                    SendAdmin(WorldAdminSubType.None, "reset-player " + target);
            }
            if (GUILayout.Button("Ban", _dangerButton, GUILayout.Width(46f), GUILayout.Height(FieldHeight)))
            {
                string target = (_adminTarget ?? "").Trim();
                if (target.Length == 0)
                    _status = "Enter PlayerId or PubKeyHex for Ban";
                else
                    SendAdmin(WorldAdminSubType.Ban, target);
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("Target: NetId, Name, or PlayerId (Kick / Reset / Ban). Blank token works on embedded host.", _muted);

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Command", _muted, GUILayout.Width(66f));
            GUI.SetNextControlName("CoopMenuField_AdminCommand");
            _adminCommand = GUILayout.TextField(_adminCommand, 4096, _textField, GUILayout.Height(FieldHeight));
            if (GUILayout.Button("Send", _smallButton, GUILayout.Width(54f), GUILayout.Height(FieldHeight)))
                SubmitAdminCommand();
            GUILayout.EndHorizontal();
            GUI.enabled = enabled;
            GUILayout.Label("Type help for available commands. Some commands require an operator identity.", _muted);

            if (_viewHasLastAdminReply)
            {
                GUILayout.Space(4f);
                GUILayout.Label("LAST SERVER REPLIES", _caption);
                foreach (string reply in _viewAdminReplies)
                {
                    GUILayout.BeginHorizontal(_rowAlt);
                    GUILayout.Label(AdminReplyPreview(reply), _notice, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Copy", _smallButton, GUILayout.Width(52f), GUILayout.Height(22f)))
                        GUIUtility.systemCopyBuffer = reply;
                    GUILayout.EndHorizontal();
                }
            }
        }

        private static string AdminReplyPreview(string reply)
        {
            const int MaxChars = 512, MaxLines = 4;
            int lines = 1;
            int end = 0;
            while (end < reply.Length && end < MaxChars)
            {
                if (reply[end] == '\n' && ++lines > MaxLines) break;
                end++;
            }
            return end < reply.Length ? reply.Substring(0, end) + "..." : reply;
        }

        private void SubmitAdminCommand()
        {
            string cmd = (_adminCommand ?? "").Trim();
            if (cmd.Length == 0 || cmd.IndexOf('\n') >= 0 || cmd.IndexOf('\r') >= 0)
            {
                _status = "Enter one admin command.";
                return;
            }
            if (IsEmbeddedHostSelfResetCommand(cmd))
            {
                _status = "Stop the embedded server or use New Bubble World instead of resetting the active host player";
                return;
            }
            if (SendAdmin(WorldAdminSubType.None, cmd)) _adminCommand = "";
        }

        private bool IsEmbeddedHostSelfResetCommand(string command)
        {
            int split = command.IndexOf(' ');
            if (split < 0) return false;
            string verb = command.Substring(0, split);
            return (string.Equals(verb, "reset-player", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(verb, "resetplayer", StringComparison.OrdinalIgnoreCase)) &&
                   IsEmbeddedHostSelfResetTarget(command.Substring(split + 1));
        }

        private bool SendAdmin(WorldAdminSubType subType, string arg = "")
        {
            if (_coop.DedicatedAdminCommandPending) return false;
            if (!_coop.CanUseWorldPause || !_coop.TrySendDedicatedAdminCommand(subType, arg ?? "", _coop.Dedicated?.EnteredAdminToken ?? ""))
            {
                _status = "Could not send. Check the connection and your admin credentials.";
                return false;
            }
            _status = "";
            return true;
        }

        private void DrawPasscodePrompt()
        {
            GUILayout.Label("SERVER PASSCODE REQUIRED", _caption);
            GUILayout.Label("Server: " + _viewJoinDestination, _text);
            if (_viewPasscodeWrong)
                GUILayout.Label("Incorrect passcode. Try again.", _error);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Passcode", _muted, GUILayout.Width(CaptionWidth));
            GUI.SetNextControlName("CoopMenuField_Passcode");
            _passcodeField = GUILayout.PasswordField(_passcodeField, '*', 64, _textField, GUILayout.Height(FieldHeight));
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cancel", _button, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                _passcodeField = "";
                _coop.DismissJoinFailure();
            }
            if (GUILayout.Button("Join", _primaryButton, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                string code = _passcodeField;
                _passcodeField = "";
                _coop.SubmitPasscodeAndRetry(code);
            }
            GUILayout.EndHorizontal();
            if (!CoopKeybinds.IsCaptureSuppressing && Event.current.type == EventType.KeyDown &&
                (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter))
            {
                string code = _passcodeField;
                _passcodeField = "";
                _coop.SubmitPasscodeAndRetry(code);
                Event.current.Use();
            }
        }

        private void DrawConnectionFailure()
        {
            GUILayout.Label("COULD NOT JOIN", _caption);
            GUILayout.Label(_viewJoinFailure, _error);
            GUILayout.Label("Host: " + _viewJoinDestination, _muted);
            if (!string.IsNullOrEmpty(_viewFailureHint.Text))
                GUILayout.Label(_viewFailureHint.Text, _notice);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Back", _button, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                _status = "";
                _coop.DismissJoinFailure();
            }
            if (GUILayout.Button("Retry", _primaryButton, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight))) _coop.RetryJoin();
            GUILayout.EndHorizontal();
            if (_viewFailureHint.SuggestSteam &&
                GUILayout.Button("Switch to Steam", _button, GUILayout.Height(ButtonHeight)))
            {
                _coop.DismissJoinFailure();
                SetSteamMode(true);
                _status = "Switched to Steam mode";
            }
            if (GUILayout.Button(_viewAdvanced ? "Technical details (hide)" : "Technical details (show)", _ghostButton, GUILayout.Height(24f))) _technicalSettingsOpen = !_technicalSettingsOpen;
            if (_viewAdvanced)
                GUILayout.Label(_viewFailDiagLine, _muted);
        }

        private void DrawAutoReconnect()
        {
            GUILayout.Label("RECONNECTING", _caption);
            GUILayout.Label("Connection lost. Reconnecting to " + _viewReconnectLabel + " in " +
                            _viewReconnectSecs + "s (attempt " + (_viewReconnectAttempt + 1) + "/" + _viewReconnectMax + ")...", _text);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cancel", _dangerButton, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                _coop.CancelReconnect();
                _status = "Reconnect cancelled";
            }
            if (GUILayout.Button("Reconnect now", _primaryButton, GUILayout.Width(Split(2)), GUILayout.Height(ButtonHeight)))
            {
                _coop.TriggerReconnectNow();
            }
            GUILayout.EndHorizontal();
        }

        private void DrawBookmarks(bool canJoin)
        {
            GUILayout.Space(4f);
            GUILayout.Label("RECENT & FAVORITES", _caption);
            for (int i = 0; i < _viewBookmarks.Length; i++)
            {
                SavedHostEntry entry = _viewBookmarks[i];
                GUILayout.BeginHorizontal(i % 2 == 0 ? _rowAlt : _row);
                if (GUILayout.Button(entry.Pinned ? "*" : "o", entry.Pinned ? _primaryButton : _smallButton,
                                     GUILayout.Width(24f), GUILayout.Height(22f)))
                {
                    _coop.Bookmarks.TogglePin(entry.Transport, entry.Address, entry.Port, _coop.BookmarksPath, entry.IsDedicated);
                }
                string label = entry.DisplayLabel;
                if (entry.Transport == JoinTransport.Lan && _coop.LanSearch != null && _viewLanHosts != null)
                {
                    for (int h = 0; h < _viewLanHosts.Length; h++)
                    {
                        LanHost liveBm = _viewLanHosts[h];
                        if (_coop.LanSearch.MatchesLiveHost(liveBm, entry.Address, entry.Port))
                        {
                            label += " [" + liveBm.Players + "/" + liveBm.MaxPlayers + "]";
                            break;
                        }
                    }
                }
                GUILayout.Label(label, _cell, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true), GUILayout.Height(22f));
                GUI.enabled = canJoin;
                if (GUILayout.Button("Join", _smallButton, GUILayout.Width(54f), GUILayout.Height(22f)))
                    JoinBookmark(entry);
                GUI.enabled = true;
                if (GUILayout.Button("x", _ghostButton, GUILayout.Width(24f), GUILayout.Height(22f)))
                    _coop.Bookmarks.Remove(entry.Transport, entry.Address, entry.Port, _coop.BookmarksPath, entry.IsDedicated);
                GUILayout.EndHorizontal();
            }
            GUILayout.Space(4f);
        }

        private void DrawModsPrompt()
        {
            GUILayout.BeginVertical(_card);
            GUILayout.Label("MODS", _caption);
            GUILayout.Label(_modView.Text ?? "", _muted);
            if (_modView.Deciding)
            {
#if !THUNDERSTORE
                float third = Split(3);
                GUILayout.BeginHorizontal();
                GUI.enabled = _modView.CanDownload;
                if (GUILayout.Button(_modView.DownloadLabel, _primaryButton, GUILayout.Width(third), GUILayout.Height(ButtonHeight)))
                    _coop.Mods.Download();
                GUI.enabled = true;
#else
                float third = Split(2);
                GUILayout.BeginHorizontal();
#endif
                GUI.enabled = _modView.CanJoinAnyway;
                if (GUILayout.Button("Join anyway", _button, GUILayout.Width(third), GUILayout.Height(ButtonHeight)))
                    _coop.Mods.JoinAnyway();
                GUI.enabled = true;
                if (GUILayout.Button("Cancel", _dangerButton, GUILayout.Width(third), GUILayout.Height(ButtonHeight)))
                {
                    _coop.Mods.Cancel();
                    _status = "Join cancelled";
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndVertical();
        }

        private void DrawMessages()
        {
            if (_viewError.Length > 0) GUILayout.Label(_viewError, _error);
            if (_viewNotice.Length > 0) GUILayout.Label(_viewNotice, _notice);
            if (_viewStatus.Length > 0) GUILayout.Label(_viewStatus, _muted);
            if (_viewAdminStatus.Length > 0) GUILayout.Label(_viewAdminStatus, _muted);
        }

        private string HeaderStateText()
        {
            if (_viewIsBubbleHosting) return "BUBBLE HOST";
            if (_viewDedicatedPlaying) return "DEDICATED";
            if (_viewDedicatedActive) return "CONNECTING";
            switch (_viewNetState)
            {
                case LinkState.Idle: return "OFFLINE";
                case LinkState.Connecting: return "CONNECTING";
                case LinkState.Handshaking: return "JOINING";
                case LinkState.Connected: return _viewIsHost ? "HOSTING" : "JOINED";
                case LinkState.Rejected: return "REFUSED";
                case LinkState.Failed: return "FAILED";
                default: return "OFFLINE";
            }
        }

        private GUIStyle StatePill()
        {
            if (_viewIsBubbleHosting || _viewDedicatedPlaying) return _pillGood;
            if (_viewDedicatedActive) return _pillBusy;
            if (_viewDedicatedFailed) return _pillBad;
            switch (_viewNetState)
            {
                case LinkState.Connected: return _pillGood;
                case LinkState.Connecting:
                case LinkState.Handshaking: return _pillBusy;
                case LinkState.Rejected:
                case LinkState.Failed: return _pillBad;
                default: return _pillIdle;
            }
        }

        private void SetVisible(bool visible)
        {
            if (_visible == visible) return;
            if (visible)
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
                // Transient mod cursor overlays yield back to the underlying game state before
                // we snapshot it, so closing F8 restores gameplay instead of their cursor state.
                _coop.Dice?.Input?.CloseUp?.Exit();
                EmoteWheelUI.CancelActive();
            }
            else
            {
                _steamInvites = null;
                _typingText = false;
                _coop.Voice?.SetMicTest(false);
                CoopKeybinds.CancelCapture(KeyCaptureSource.CoopWindow, playSound: false);
            }
            if (!visible && ConfirmWorldJoin) _coop.CancelWorldJoin();
            if (!visible)
                _coop.CloseCompanionMenus();
            _visible = visible;
            ApplyCursorState();
        }

        /// <summary>The world the menu was opened in is gone: what it remembered about the cursor belongs
        /// to that world. The title screen has a free cursor and no mouse look.</summary>
        public void WorldLeft()
        {
            if (!_cursorCaptured) return;
            _openedInWorld = false;
            _openedOverWorldMenu = false;
            _previousCursorVisible = true;
            _previousLockState = CursorLockMode.None;
            _previousMouseLookEnabled = false;
            _previousInCursorMenu = true;
        }

        private void ApplyCursorState()
        {
            if (_visible)
            {
                if (!_cursorCaptured)
                {
                    _openedInWorld = GameState.playing && !GameState.currentlyLoading && !GameState.justStarted;
                    _openedOverWorldMenu = _coop.GameMenu?.WorldMenuOpen == true;
                    _previousCursorVisible = Cursor.visible;
                    _previousLockState = Cursor.lockState;
                    _previousMouseLookEnabled = MouseLook.MouseLookIsEnabled();
                    _previousInCursorMenu = GameState.inCursorMenu;
                    _cursorCaptured = true;
                }
                MouseLook.ToggleMouseLookAndCursor(newState: false);
                MouseLook.ToggleMouseLook(newState: false);
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                GameState.inCursorMenu = true;
            }
            else if (_cursorCaptured)
            {
                // The game's settings can still be underneath this window and own the cursor.
                if (_coop.GameMenu?.WorldMenuOpen == true)
                {
                    _cursorCaptured = false;
                    _openedInWorld = false;
                    _openedOverWorldMenu = false;
                    return;
                }

                // Opened from the co-op page of the game's menu: that menu still holds the cursor.
                // Opened over an in-world vanilla cursor UI (Mission Board, Market, Shipyard, Crate UI):
                // restore its cursor state instead of stealing the cursor back to MouseLook.
                bool hadInWorldCursor = _openedInWorld && !_openedOverWorldMenu &&
                    (_previousInCursorMenu || (!_previousMouseLookEnabled && (_previousCursorVisible || _previousLockState == CursorLockMode.None)));
                bool restoreGameplayInput = GameState.playing && !GameState.currentlyLoading &&
                    !(PageOpen != null && PageOpen()) && !hadInWorldCursor;
                if (!GameState.playing && !GameState.currentlyLoading &&
                    !GameState.changingStartRegion && GameState.newGameRegion == PortRegion.none)
                {
                    MouseLook.ToggleMouseLookAndCursor(newState: false);
                    MouseLook.ToggleMouseLook(newState: false);
                }
                else if (restoreGameplayInput)
                {
                    MouseLook.ToggleMouseLookAndCursor(newState: true);
                    MouseLook.ToggleMouseLook(newState: true);
                    GameState.inCursorMenu = false;
                }
                else if (_previousCursorVisible || _previousLockState == CursorLockMode.None || _previousInCursorMenu)
                {
                    Cursor.visible = _previousCursorVisible;
                    Cursor.lockState = _previousLockState;
                    GameState.inCursorMenu = _previousInCursorMenu;
                    MouseLook.ToggleMouseLook(_previousMouseLookEnabled);
                }
                else
                {
                    MouseLook.ToggleMouseLookAndCursor(newState: true);
                    MouseLook.ToggleMouseLook(_previousMouseLookEnabled);
                    GameState.inCursorMenu = _previousInCursorMenu;
                }
                _cursorCaptured = false;
                _openedInWorld = false;
                _openedOverWorldMenu = false;
            }
        }

        private Texture2D MakeBg(Color c)
        {
            var t = new Texture2D(1, 1);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private void EnsureStyles()
        {
            if (_stylesReady && _backdropTex != null && _windowTex != null) return;
            _stylesReady = true;

            var cream = new Color(0.96f, 0.90f, 0.78f);
            var sand = new Color(0.74f, 0.70f, 0.62f);
            var gold = new Color(0.86f, 0.68f, 0.38f);
            var none = new RectOffset(0, 0, 0, 0);

            _backdropTex = MakeBg(new Color(0f, 0f, 0f, 0.40f));
            _shadowTex = MakeBg(new Color(0f, 0f, 0f, 0.55f));
            _windowTex = MakeBg(new Color(0.045f, 0.040f, 0.034f, 0.97f));
            _borderTex = MakeBg(new Color(0.55f, 0.43f, 0.27f, 0.95f));
            _lineTex = MakeBg(new Color(0.55f, 0.43f, 0.27f, 0.55f));
            var card = MakeBg(new Color(0.095f, 0.084f, 0.070f, 0.96f));
            var warm = MakeBg(new Color(0.24f, 0.19f, 0.14f, 0.98f));
            var warmHover = MakeBg(new Color(0.33f, 0.26f, 0.18f, 0.98f));
            var accent = MakeBg(new Color(0.62f, 0.45f, 0.20f, 0.98f));
            var accentHover = MakeBg(new Color(0.74f, 0.55f, 0.26f, 0.98f));
            var red = MakeBg(new Color(0.42f, 0.15f, 0.12f, 0.98f));
            var redHover = MakeBg(new Color(0.55f, 0.20f, 0.15f, 0.98f));
            var ghost = MakeBg(new Color(0.14f, 0.12f, 0.10f, 0.96f));
            var field = MakeBg(new Color(0.02f, 0.02f, 0.018f, 0.95f));
            var fieldFocus = MakeBg(new Color(0.07f, 0.06f, 0.045f, 0.98f));
            var rowAlt = MakeBg(new Color(1f, 1f, 1f, 0.035f));

            _title = new GUIStyle(GUI.skin.label)
            {
                fontSize = 20,
                fontStyle = FontStyle.Bold,
                normal = { textColor = cream }
            };
            _caption = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                normal = { textColor = gold }
            };
            _text = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                wordWrap = true,
                normal = { textColor = cream }
            };
            _muted = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                wordWrap = true,
                normal = { textColor = sand }
            };
            _error = new GUIStyle(_muted) { normal = { textColor = new Color(1f, 0.56f, 0.48f) } };
            _notice = new GUIStyle(_muted) { normal = { textColor = new Color(1f, 0.82f, 0.42f) } };
            _card = new GUIStyle(GUI.skin.box)
            {
                normal = { background = card },
                border = none,
                padding = new RectOffset(12, 12, 9, 11),
                margin = new RectOffset(0, 0, 0, 8)
            };

            _button = new GUIStyle(GUI.skin.button)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                border = none,
                normal = { background = warm, textColor = cream },
                hover = { background = warmHover, textColor = Color.white },
                active = { background = warmHover, textColor = Color.white }
            };
            _primaryButton = new GUIStyle(_button)
            {
                normal = { background = accent, textColor = Color.white },
                hover = { background = accentHover, textColor = Color.white },
                active = { background = accentHover, textColor = Color.white }
            };
            _dangerButton = new GUIStyle(_button)
            {
                normal = { background = red, textColor = new Color(1f, 0.88f, 0.82f) },
                hover = { background = redHover, textColor = Color.white },
                active = { background = redHover, textColor = Color.white }
            };
            _smallButton = new GUIStyle(_button) { fontSize = 12 };
            _ghostButton = new GUIStyle(_button)
            {
                fontSize = 12,
                normal = { background = ghost, textColor = sand },
                hover = { background = warm, textColor = cream },
                active = { background = warm, textColor = cream }
            };
            _tab = new GUIStyle(_ghostButton);
            _tabOn = new GUIStyle(_primaryButton) { fontSize = 12 };

            _textField = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 13,
                border = none,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(7, 7, 3, 3),
                normal = { background = field, textColor = Color.white },
                hover = { background = field, textColor = Color.white },
                focused = { background = fieldFocus, textColor = Color.white }
            };

            _pillIdle = Pill(new Color(0.20f, 0.19f, 0.17f), sand);
            _pillBusy = Pill(new Color(0.36f, 0.27f, 0.08f), new Color(1f, 0.86f, 0.45f));
            _pillGood = Pill(new Color(0.12f, 0.27f, 0.19f), new Color(0.66f, 1f, 0.78f));
            _pillBad = Pill(new Color(0.38f, 0.13f, 0.11f), new Color(1f, 0.78f, 0.72f));

            _cell = new GUIStyle(_muted)
            {
                wordWrap = false,
                clipping = TextClipping.Clip,
                alignment = TextAnchor.MiddleLeft,
                margin = none,
                padding = new RectOffset(4, 4, 3, 3),
                normal = { textColor = cream }
            };
            _cellHead = new GUIStyle(_cell) { fontSize = 11, normal = { textColor = sand } };
            _cellGood = new GUIStyle(_cell) { normal = { textColor = new Color(0.62f, 0.95f, 0.72f) } };
            _cellWarn = new GUIStyle(_cell) { normal = { textColor = new Color(1f, 0.84f, 0.42f) } };
            _cellBad = new GUIStyle(_cell) { normal = { textColor = new Color(1f, 0.58f, 0.50f) } };
            _row = new GUIStyle { padding = new RectOffset(2, 2, 1, 1) };
            _rowAlt = new GUIStyle(_row) { normal = { background = rowAlt } };
            // A found game is the thing to click on this screen: its own panel, bold text.
            _lanRow = new GUIStyle
            {
                normal = { background = MakeBg(new Color(0.20f, 0.16f, 0.11f, 0.98f)) },
                padding = new RectOffset(8, 6, 5, 5),
                margin = new RectOffset(0, 0, 0, 4)
            };
            _lanCell = new GUIStyle(_cell) { fontSize = 13, fontStyle = FontStyle.Bold };
            _lanName = new GUIStyle(_lanCell) { fontSize = 15, normal = { textColor = Color.white } };
            _lanCellWarn = new GUIStyle(_lanCell) { normal = { textColor = new Color(1f, 0.84f, 0.42f) } };

#if !THUNDERSTORE
            _alertBox = new GUIStyle(GUI.skin.box)
            {
                normal = { background = MakeBg(new Color(0.46f, 0.30f, 0.04f, 0.97f)) },
                border = none,
                padding = new RectOffset(10, 10, 8, 10)
            };
            _alertTitle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 17,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(1f, 0.90f, 0.35f) }
            };
            _alertText = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                wordWrap = true,
                normal = { textColor = Color.white }
            };
#endif
        }

        private GUIStyle Pill(Color background, Color text)
        {
            return new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = MakeBg(background), textColor = text }
            };
        }
    }
}
