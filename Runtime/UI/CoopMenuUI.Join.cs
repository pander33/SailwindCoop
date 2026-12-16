using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopMenuUI
    {
        private void RefreshSteamView()
        {
            if (!Plugin.Cfg.TransportChosen.Value)
            {
                _steamModeWanted = SteamLink.EnsureReady();
                if (LocalInstanceSlot.CurrentSlot <= 0)
                {
                    Plugin.Cfg.UseSteam.Value = _steamModeWanted;
                    Plugin.Cfg.TransportChosen.Value = true;
                }
            }
            _steamMode = _steamModeWanted;
            // Snapshotted for the layout: the admission row adds controls to the hosting screen.
            _hostingOverSteam = _net.Role == Role.Host && _net.OverSteam;
            _steamFriendsOnly = Plugin.Cfg.SteamFriendsOnly.Value;
            if (!_steamMode && !PageWantsLanSearch) return;
            // Steam is started only here: on the first frame the menu is shown in Steam mode.
            if (!_steamInitTried)
            {
                _steamInitTried = true;
                SteamLink.EnsureReady();
                _friendsRefreshAt = 0f;
            }
            _steamReady = SteamLink.Ready;
            _steamError = SteamLink.Error;
            _steamFriendsOnly = Plugin.Cfg.SteamFriendsOnly.Value;
            if (!_steamReady || Time.realtimeSinceStartup < _friendsRefreshAt) return;
            _friendsRefreshAt = Time.realtimeSinceStartup + 2f;
            _steamMyId = SteamLink.MyId;
            _steamSelf = SteamLink.MyName;
            _friends = SteamLink.FriendsInGame();
        }

        /// <summary>A join started outside the menu ("Join Game" in Steam): show it as the menu's own.</summary>
        public void ShowSteamJoin(ulong hostId)
        {
            _steamModeWanted = true;
            _steamJoinId = hostId.ToString();
            _universalJoinInput = _steamJoinId;
            _status = "Joining through Steam: " + (string.IsNullOrEmpty(_net.HostLabel) ? _steamJoinId : _net.HostLabel);
            Visible = true;
        }

        // The co-op page of the game's own menu (GameMenuUI): the same session, read from the same
        // snapshot and changed by the same actions as this window.

        internal void RefreshView() => Snapshot();
        internal Mode ViewMode => _mode;
        internal bool ViewInWorld => _viewInWorld;
        internal bool ViewConfirmWorldJoin => _viewConfirmWorldJoin;
        internal bool ViewLeavesHostCopy => _viewLeavesHostCopy;
        internal bool ViewModsPrompt => _viewModsPrompt;
        internal Sync.ModSyncView ViewMods => _modView;
#if !THUNDERSTORE
        internal bool ViewRestartPending => _restartPending;
        internal string ViewRestartMods => _restartMods;
#endif
        internal string ViewJoinFailure => _viewJoinFailure;
        internal bool ViewNeedsPasscode => _viewNeedsPasscode;
        internal bool ViewPasscodeWrong => _viewPasscodeWrong;
        internal string ViewConnectingText => _viewConnectingText;
        internal bool ViewIsBubbleHosting => _viewIsBubbleHosting;
        internal bool ViewBubbleAcceptingClients => _viewBubbleAcceptingClients;
        internal bool ViewBubbleSteamRelay => _viewBubbleSteamRelay;
        internal ulong ViewBubbleSteamId => _viewBubbleSteamId;
        internal bool ViewHasStandaloneBubbleWorld => _viewHasStandaloneBubbleWorld;
        internal bool ViewBubbleHasSourceSave => _viewBubbleHasSourceSave;
        internal int ViewClientSlot => _viewClientSlot;
        internal int ViewBubbleHostPort => _viewBubbleHostPort;
        internal string ViewBubbleHostSummary => _viewBubbleHostSummary;
        internal bool ViewIsDedicated => _viewIsDedicated;
        internal bool ViewDedicatedPlaying => _viewDedicatedPlaying;
        internal string ViewDedicatedSummary => _viewDedicatedSummary;
        internal string ViewSavedTarget => _viewSavedTarget;
        internal string ViewHostAddress => _viewHostAddress;
        internal LanHost[] ViewLanHosts => _viewLanHosts;
        internal SavedHostEntry[] ViewBookmarks => _viewBookmarks;
        internal bool ViewSharedWallet => _sharedWallet;
        internal bool SteamMode => _steamMode;
        internal bool SteamReady => _steamReady;
        internal string SteamError => _steamError;
        internal bool SteamFriendsOnly => _steamFriendsOnly;
        internal SteamFriendInfo[] SteamFriends => _friends;
        /// <summary>The last line the session has for the player: an error, a notice or a status.</summary>
        internal string ViewMessage => _viewError.Length > 0 ? _viewError : _viewNotice.Length > 0 ? _viewNotice
            : _viewAdminStatus.Length > 0 ? _viewAdminStatus : _viewStatus;
        /// <summary>What the join field holds: the host's address on the LAN, its Steam ID over Steam.</summary>
        internal string JoinField
        {
            get => _steamMode ? _steamJoinId : _joinIp;
            set { if (_steamMode) _steamJoinId = value ?? ""; else _joinIp = value ?? ""; }
        }

        /// <summary>Universal single-input field for the 3D Co-op scroll (IP, domain, IP:port, SteamID, or invite link).</summary>
        internal string UniversalJoinField
        {
            get => _universalJoinInput ?? "";
            set
            {
                string v = value ?? "";
                _universalJoinInput = v;
                string clean = JoinPreferences.StripQuotesAndLineBreaks(v);
                bool isSteamSyntax = clean.StartsWith("steam:", System.StringComparison.OrdinalIgnoreCase) ||
                                     clean.StartsWith("srv:steam:", System.StringComparison.OrdinalIgnoreCase) ||
                                     clean.StartsWith("srv:[steam:", System.StringComparison.OrdinalIgnoreCase) ||
                                     JoinPreferences.TryParseSteam(clean, _playerName, out _) ||
                                     (clean.IndexOf(SteamJoinLink.Token, System.StringComparison.OrdinalIgnoreCase) >= 0 &&
                                      SteamJoinLink.TryParseTarget(clean, out JoinLinkTarget lt) &&
                                      (lt.Kind == JoinLinkTargetKind.SteamPeer ||
                                       (lt.Kind == JoinLinkTargetKind.DedicatedServer && lt.Host != null && lt.Host.StartsWith("steam:", System.StringComparison.OrdinalIgnoreCase))));
                if (JoinPreferences.TryParseSteam(clean, _playerName, out JoinTarget st))
                    _steamJoinId = st.Address;
                else if (!isSteamSyntax)
                    _joinIp = v;
            }
        }

        internal void Show() => SetVisible(true);
        internal void JoinFromField()
        {
            if (_steamMode)
                JoinSteamFromField();
            else
                JoinUniversal(_joinIp);
        }
        internal void JoinFromUniversalField(string rawInput) => JoinUniversal(rawInput);
        internal void JoinLan(LanHost host) => JoinLanHost(host);
        internal void JoinSaved() => JoinSavedTarget();
        internal void JoinBookmark(SavedHostEntry entry)
        {
            if (entry == null) return;
            ApplyPlayerName(_playerName);
            JoinTarget target = entry.ToTarget(_net.PlayerName);
            if (target.Transport == JoinTransport.Steam)
            {
                _steamJoinId = target.Address;
                _universalJoinInput = target.Address;
                _steamModeWanted = true;
                if (LocalInstanceSlot.CurrentSlot <= 0)
                {
                    Plugin.Cfg.UseSteam.Value = true;
                    Plugin.Cfg.SteamJoinId.Value = target.Address;
                }
            }
            else
            {
                bool ownPort = int.TryParse(_port, out int fieldPort) && fieldPort == target.Port;
                _joinIp = ownPort ? target.Address : JoinPreferences.FormatEndpoint(target.Address, target.Port);
                _universalJoinInput = _joinIp;
                _steamModeWanted = false;
                if (LocalInstanceSlot.CurrentSlot <= 0)
                {
                    Plugin.Cfg.UseSteam.Value = false;
                    Plugin.Cfg.JoinIp.Value = _joinIp;
                }
            }
            _coop.JoinTargetDirect(target);
            _status = "Joining " + target.Label;
        }

        internal void HostWorld() => StartHost();
        internal void StartStandaloneBubbleWorld(bool resetExistingWorld)
        {
            if (!TryApplyConnectionFields(out int port)) return;
            bool useSteam = _steamMode && _steamReady;
            _coop.StartStandaloneBubbleWorldSession(port, enableSteam: useSteam, resetExistingWorld: resetExistingWorld);
            _status = _coop.IsBubbleHosting
                ? "Standalone multi-ship world hosted"
                : (string.IsNullOrEmpty(_coop.JoinFailure) ? "Starting standalone multi-ship world..." : "");
        }
        internal void UseSteam(bool steam) => SetSteamMode(steam);
        internal void FriendsOnly(bool friendsOnly) => SetSteamFriendsOnly(friendsOnly);
        internal void SharedWallet(bool shared) => SetSharedWallet(shared);

        internal static bool CanJoinSteamFriend(SteamFriendInfo friend) => TryResolveSteamFriend(friend, out _);

        private static bool TryResolveSteamFriend(SteamFriendInfo friend, out JoinLinkTarget target) =>
            SteamJoinLink.TryResolveFriend(friend.Hosting, friend.SameVersion, friend.IsDedicated,
                friend.Id, friend.DedicatedHost, friend.DedicatedPort, out target);

        internal void JoinFriend(SteamFriendInfo friend)
        {
            if (!TryResolveSteamFriend(friend, out JoinLinkTarget target))
            {
                _status = friend.SameVersion ? "This friend is not advertising a joinable session."
                                             : "This friend is using an incompatible version or has no usable server address.";
                return;
            }
            if (target.Kind == JoinLinkTargetKind.DedicatedServer)
            {
                ApplyPlayerName(_playerName);
                _coop.StartDedicatedClientSession(target.Host, target.Port);
                _status = "Joining dedicated server " + target.Host + ":" + target.Port;
                return;
            }
            _steamJoinId = target.HostSteamId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            JoinSteamFromField();
        }

        internal void ToggleAccepting()
        {
            if (_coop.IsBubbleHosting && _coop.EmbeddedHost != null)
            {
                bool next = !_coop.EmbeddedHost.AcceptingClients;
                _coop.EmbeddedHost.SetAcceptingClients(next);
                _status = next ? "Session open" : "Session locked";
                return;
            }
            _net.SetAcceptingClients(!_net.AcceptingClients);
            _status = _net.AcceptingClients ? "Session open" : "Session locked";
        }

        internal void CycleBubbleAdmission()
        {
            if (!_coop.IsBubbleHosting || _coop.EmbeddedHost == null) return;
            if (!_viewBubbleSteamRelay)
            {
                ToggleAccepting();
                return;
            }
            // Cycle: Open (anyone) -> Friends only -> Locked -> Open (anyone)
            if (!_coop.EmbeddedHost.AcceptingClients)
            {
                SetSteamFriendsOnly(false);
                _coop.EmbeddedHost.SetAcceptingClients(true);
                _status = "Session open: anyone can join";
            }
            else if (!_coop.EmbeddedHost.SteamFriendsOnly)
            {
                SetSteamFriendsOnly(true);
                _status = "Session open: Steam friends only";
            }
            else
            {
                _coop.EmbeddedHost.SetAcceptingClients(false);
                _status = "Session locked";
            }
        }

        internal void EndSession(string status)
        {
            _coop.DisconnectSession("menu");
            _status = status;
        }

        internal void CopyHostAddress()
        {
            if (_viewIsBubbleHosting)
            {
                if (_viewBubbleSteamRelay && _viewBubbleSteamId != 0UL)
                {
                    GUIUtility.systemCopyBuffer = "steam:" + _viewBubbleSteamId;
                    _status = "Steam server address copied";
                }
                else
                {
                    GUIUtility.systemCopyBuffer = JoinPreferences.EndpointOf(_viewHostAddress);
                    _status = "Server address copied";
                }
                return;
            }
            if (_hostingOverSteam) { GUIUtility.systemCopyBuffer = _steamMyId.ToString(); _status = "Your Steam ID is in the clipboard"; }
            else { GUIUtility.systemCopyBuffer = JoinPreferences.EndpointOf(_viewHostAddress); _status = "LAN address copied"; }
        }

        internal void ConfirmJoin()
        {
            ConfirmWorldJoin = false;
            JoinConfirmationAccepted = true;
        }

        internal string PlayerNameField => _playerName;
        internal void SetPlayerName(string name)
        {
            if (_net.Role != Role.None || _coop.IsDedicatedActive || _coop.IsBubbleHosting) return;
            ApplyPlayerName(name, forcePersist: true);
        }
        internal void ClearStatus() => _status = "";

        private void SetSteamMode(bool steam)
        {
            _steamModeWanted = steam;
            if (LocalInstanceSlot.CurrentSlot <= 0)
            {
                Plugin.Cfg.UseSteam.Value = steam;
                Plugin.Cfg.TransportChosen.Value = true;
            }
            if (steam) _steamInitTried = false;
        }

        /// <summary>
        /// Who a Steam host lets in. Both choices are always visible, and the row is drawn before
        /// hosting and during it: the rule applies to a running session at once.
        /// </summary>
        private void DrawSteamAdmission()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Who can join", _muted, GUILayout.Width(CaptionWidth));
            if (GUILayout.Button("Friends only", _steamFriendsOnly ? _tabOn : _tab, GUILayout.Width(96f), GUILayout.Height(22f)))
                SetSteamFriendsOnly(true);
            if (GUILayout.Button("Anyone", _steamFriendsOnly ? _tab : _tabOn, GUILayout.Width(70f), GUILayout.Height(22f)))
                SetSteamFriendsOnly(false);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Label(_steamFriendsOnly ? "Steam friends only; joining by IP is refused."
                                              : "Anyone who knows your Steam ID, and LAN players by IP.", _muted);
        }

        private void SetSteamFriendsOnly(bool friendsOnly)
        {
            if (_steamFriendsOnly == friendsOnly && !(_coop.IsBubbleHosting && _coop.EmbeddedHost != null && _coop.EmbeddedHost.SteamFriendsOnly != friendsOnly))
                return;
            Plugin.Cfg.SteamFriendsOnly.Value = friendsOnly;
            _net.SetSteamFriendsOnly(friendsOnly);   // a running Steam session follows at once
            _coop.EmbeddedHost?.SetSteamFriendsOnly(friendsOnly);
            _status = friendsOnly ? "Hosting accepts Steam friends only; the LAN port is closed"
                                  : "Hosting accepts anyone: by Steam ID and on the LAN port";
        }

        /// <summary>
        /// Our own Steam ID with a copy button. Drawn before hosting and during it: a guest who is
        /// not a friend joins by this number.
        /// </summary>
        private void DrawSteamSelf()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("You: " + _steamSelf + " (" + _steamMyId + ")", _muted);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Copy Steam ID", _smallButton, GUILayout.Width(110f), GUILayout.Height(22f)))
            {
                GUIUtility.systemCopyBuffer = _steamMyId.ToString();
                _status = "Your Steam ID is in the clipboard";
            }
            GUILayout.EndHorizontal();
        }

        private void DrawSteam(bool canJoin)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Host ID", _muted, GUILayout.Width(CaptionWidth));
            GUI.SetNextControlName("CoopMenuField_SteamJoinId");
            string editedSteam = GUILayout.TextField(_steamJoinId, 128, _textField, GUILayout.Height(FieldHeight));
            if (!string.Equals(editedSteam, _steamJoinId, System.StringComparison.Ordinal))
            {
                _steamJoinId = editedSteam;
                _universalJoinInput = editedSteam;
            }
            GUI.enabled = canJoin;
            if (GUILayout.Button("Join", _primaryButton, GUILayout.Width(70f), GUILayout.Height(FieldHeight))) JoinSteamFromField();
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.Label(_friends.Length == 0
                ? "No Steam friends are in Sailwind right now. A friend not listed here can still be joined by Host ID."
                : "Steam friends in Sailwind:", _muted);
            int rows = Mathf.Min(_friends.Length, MaxFriendRows);
            for (int i = 0; i < rows; i++)
            {
                SteamFriendInfo friend = _friends[i];
                GUILayout.BeginHorizontal(i % 2 == 0 ? _rowAlt : _row);
                GUILayout.Label(friend.Name, _cell, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true));
                GUILayout.Label(!friend.Hosting ? "in game"
                    : friend.IsDedicated ? (friend.SameVersion ? "dedicated server" : "dedicated, other version")
                    : (friend.SameVersion ? "hosting" : "hosting, other version"),
                                friend.Hosting && friend.SameVersion ? _cellGood : _cell, GUILayout.Width(136f));
                GUI.enabled = canJoin && CanJoinSteamFriend(friend) && !_coop.HasPendingWorldJoin;
                if (GUILayout.Button("Join", _smallButton, GUILayout.Width(KickColumn - 4f), GUILayout.Height(20f)))
                    JoinFriend(friend);
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
        }

        private void JoinSteamFromField()
        {
            if (string.IsNullOrWhiteSpace(_steamJoinId))
            {
                _status = "Enter a 17-digit Steam ID, or click Join next to a friend below";
                return;
            }
            JoinUniversal(_steamJoinId);
        }

        private void Join()
        {
            if (_steamMode)
            {
                JoinSteamFromField();
                return;
            }
            JoinUniversal(_joinIp);
        }

        private void JoinUniversal(string rawField)
        {
            string cleanRaw = JoinPreferences.StripQuotesAndLineBreaks(rawField);
            if (!JoinPreferences.TryParseUniversal(cleanRaw, _port, _playerName, out JoinTarget target))
            {
                _status = "Enter a server address (IP or domain), IP:port, or 17-digit Steam ID";
                return;
            }
            ApplyPlayerName(target.PlayerName);

            if (target.Transport == JoinTransport.Steam)
            {
                _steamJoinId = target.Address;
                _universalJoinInput = cleanRaw.Length > 0 ? cleanRaw : target.Address;
                if (LocalInstanceSlot.CurrentSlot <= 0)
                    Plugin.Cfg.SteamJoinId.Value = target.Address;
                if (target.IsDedicated)
                {
                    int dedPort = target.Port > 0 ? target.Port : (int.TryParse(_port, out int fp) && fp > 0 ? fp : Plugin.Cfg.Port.Value);
                    string steamHost = "steam:" + target.Address;
                    _coop.StartDedicatedClientSession(steamHost, dedPort);
                    _status = "Joining dedicated server " + steamHost + ":" + dedPort;
                }
                else
                {
                    ulong hostId = ulong.Parse(target.Address);
                    _coop.StartSteamClientSession(hostId);
                    _status = "Joining over Steam: " + _coop.JoinDestination;
                }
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

            if (target.IsDedicated || IsDiscoveredDedicated(target.Address, target.Port))
            {
                _coop.StartDedicatedClientSession(target.Address, target.Port);
                _status = "Joining dedicated server " + JoinPreferences.FormatEndpoint(target.Address, target.Port);
                return;
            }

            // Even if not pre-discovered in LAN search (e.g. first join to a remote Internet VPS),
            // CoopNet auto-redirects instantaneously if the remote host responds with DedicatedRedirectMarker.
            _coop.StartClientSession(target.Address, target.Port);
            _status = "Joining " + target.Label;
        }

        private void JoinDedicated()
        {
            string cleanIp = JoinPreferences.StripQuotesAndLineBreaks(_joinIp);
            if (!JoinPreferences.TryParseLan(cleanIp, _port, _playerName, out JoinTarget target))
            {
                _status = "Enter an IP address or a host name, and a port from 1 to 65535";
                return;
            }
            ApplyPlayerName(target.PlayerName);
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

        private bool IsDiscoveredDedicated(string address, int port)
            => _coop.LanSearch != null && _coop.LanSearch.TryGetLiveHost(address, port, out LanHost live) && live.IsDedicated;

        private void JoinSavedTarget()
        {
            bool dedicated = Plugin.Cfg.LastJoinWasDedicated.Value;
            if (Plugin.Cfg.LastJoinWasSteam.Value)
            {
                if (!JoinPreferences.TryParseSteam(Plugin.Cfg.LastJoinSteamId.Value, _playerName, out JoinTarget target))
                {
                    _status = "The saved Steam join target is invalid";
                    return;
                }
                _steamJoinId = target.Address;
                _universalJoinInput = target.Address;
                _steamModeWanted = true;
                ApplyPlayerName(target.PlayerName);
                if (dedicated)
                {
                    int dedPort = Plugin.Cfg.LastJoinPort.Value > 0 ? Plugin.Cfg.LastJoinPort.Value : Plugin.Cfg.Port.Value;
                    string steamHost = "steam:" + target.Address;
                    _coop.StartDedicatedClientSession(steamHost, dedPort);
                    _status = "Joining dedicated server " + steamHost + ":" + dedPort;
                }
                else
                {
                    _coop.StartSteamClientSession(ulong.Parse(target.Address));
                    _status = "Joining over Steam: " + _coop.JoinDestination;
                }
                return;
            }
            string address = Plugin.Cfg.LastJoinAddress.Value;
            int port = Plugin.Cfg.LastJoinPort.Value;
            if (string.IsNullOrWhiteSpace(address) ||
                !JoinPreferences.TryParseLan(address, port.ToString(), _playerName, out JoinTarget lanTarget))
            {
                _status = "The saved LAN join target is invalid";
                return;
            }
            ApplyPlayerName(lanTarget.PlayerName);
            if (dedicated)
            {
                _coop.StartDedicatedClientSession(lanTarget.Address, lanTarget.Port);
                _status = "Joining dedicated server " + lanTarget.Label;
            }
            else
            {
                _coop.StartClientSession(lanTarget.Address, lanTarget.Port);
                _status = "Joining " + lanTarget.Label;
            }
        }

        internal void SyncPlayerName(string name)
        {
            string clean = CoopSettingsLogic.SanitizePlayerName(name);
            _playerName = clean;
            _lastSyncedPlayerName = clean;
        }

        internal void CommitEditedPlayerNameIfDirty()
        {
            string clean = CoopSettingsLogic.SanitizePlayerName(_playerName);
            if (string.Equals(clean, _lastSyncedPlayerName, System.StringComparison.Ordinal))
                return;

            string prev = _net.PlayerName;
            _coop.PersistCurrentSlotPlayerName(clean);
            _lastSyncedPlayerName = clean;
            _net.PlayerName = clean;
            _playerName = clean;
            if (!string.Equals(prev, clean, System.StringComparison.Ordinal))
                _coop.Players?.OnLocalSelectionChanged();
        }

        private void ApplyPlayerName(string name, bool forcePersist = false)
        {
            string cleanInput = CoopSettingsLogic.SanitizePlayerName(name);
            bool dirty = forcePersist || !string.Equals(cleanInput, _lastSyncedPlayerName, System.StringComparison.Ordinal);
            if (dirty)
            {
                _coop.PersistCurrentSlotPlayerName(cleanInput);
                _lastSyncedPlayerName = cleanInput;
            }

            string effective = cleanInput;
            // An untouched default name is replaced by the Steam persona name in memory when Steam is in use on primary slot.
            if (LocalInstanceSlot.CurrentSlot <= 0 &&
                string.IsNullOrWhiteSpace(LocalInstanceSlot.StartupNameOverride) &&
                _steamMode && _steamReady && effective == "Player" && !string.IsNullOrWhiteSpace(_steamSelf))
            {
                effective = CoopSettingsLogic.SanitizePlayerName(_steamSelf);
            }

            if (!dirty)
                _lastSyncedPlayerName = effective;

            string prev = _net.PlayerName;
            _net.PlayerName = effective;
            _playerName = effective;
            if (!string.Equals(prev, effective, System.StringComparison.Ordinal))
                _coop.Players?.OnLocalSelectionChanged();
        }

        private bool IsEmbeddedHostSelfResetTarget(string rawTarget)
        {
            if (!_viewIsBubbleHosting || _coop.Dedicated == null || string.IsNullOrWhiteSpace(rawTarget))
                return false;
            string clean = rawTarget.Trim();
            if (clean.Length >= 2 && clean[0] == '"' && clean[clean.Length - 1] == '"')
                clean = clean.Substring(1, clean.Length - 2).Trim();
            if (clean.Length == 0)
                return false;
            if (_coop.Dedicated.AssignedNetId != 0u &&
                uint.TryParse(clean, out uint netId) &&
                netId == _coop.Dedicated.AssignedNetId)
                return true;
            System.Guid selfPid = _coop.Dedicated.PlayerId;
            if (selfPid != System.Guid.Empty)
            {
                if (System.Guid.TryParse(clean, out System.Guid pid) && pid == selfPid)
                    return true;
                if (WorldServer.IdentityStore.TryDerivePlayerIdFromHexKey(clean, out System.Guid keyPid) && keyPid == selfPid)
                    return true;
            }
            if (!string.IsNullOrEmpty(_coop.Dedicated.LocalPlayerName) &&
                string.Equals(clean, _coop.Dedicated.LocalPlayerName, System.StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(_net.PlayerName) &&
                string.Equals(clean, _net.PlayerName, System.StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private bool TryApplyConnectionFields(out int port)
        {
            port = 0;
            string ip = string.IsNullOrWhiteSpace(_joinIp) ? "127.0.0.1" : _joinIp.Trim();
            if (!int.TryParse(_port, out port) || port < 1 || port > 65535)
            {
                _status = "Invalid port";
                return false;
            }

            ApplyPlayerName(_playerName);
            if (LocalInstanceSlot.CurrentSlot <= 0)
            {
                Plugin.Cfg.JoinIp.Value = ip;
                Plugin.Cfg.Port.Value = port;
            }
            _joinIp = ip;
            _port = port.ToString();
            return true;
        }
    }
}
