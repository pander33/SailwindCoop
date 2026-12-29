using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopMenuUI
    {
        private const float KickColumn = 56f;

        private void RefreshSteamView()
        {
            if (!Plugin.Cfg.TransportChosen.Value)
            {
                _steamModeWanted = SteamLink.EnsureReady();
                if (LocalInstanceSlot.ReadActiveOwnerLease()?.Slot == 0)
                {
                    Plugin.Cfg.UseSteam.Value = _steamModeWanted;
                    Plugin.Cfg.TransportChosen.Value = true;
                }
            }
            _steamMode = _steamModeWanted;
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
            if (!_steamReady || Time.realtimeSinceStartup < _friendsRefreshAt) return;
            _friendsRefreshAt = Time.realtimeSinceStartup + 2f;
            _steamSelf = SteamLink.MyName;
            if (!_coop.IsDedicatedActive && !_coop.IsBubbleHosting &&
                !(_visible && _typingText) &&
                string.Equals(_playerName, _lastSyncedPlayerName, System.StringComparison.Ordinal) &&
                _steamMode && _steamReady && !string.IsNullOrWhiteSpace(_steamSelf) &&
                _coop.IsUntouchedDefaultPlayerName(_playerName))
            {
                string steamName = CoopSettingsLogic.SanitizePlayerName(_steamSelf);
                _playerName = steamName;
                _lastSyncedPlayerName = steamName;
                if (!string.Equals(_coop.LocalPlayerName, steamName, System.StringComparison.Ordinal))
                {
                    _coop.LocalPlayerName = steamName;
                    _coop.Players?.OnLocalSelectionChanged();
                }
            }
            _friends = System.Array.FindAll(SteamLink.FriendsInGame(), friend => friend.Hosting && friend.IsDedicated);
        }

        // The co-op page of the game's own menu (GameMenuUI): the same session, read from the same
        // snapshot and changed by the same actions as this window.

        internal void RefreshView()
        {
#if !THUNDERSTORE
            SnapshotRestart();
#endif
            Snapshot();
        }
        internal Mode ViewMode => _mode;
        internal bool ViewCanJoin => _viewCanJoin;
        internal bool ViewInWorld => _viewInWorld;
        internal bool ViewConfirmWorldJoin => _viewConfirmWorldJoin;
        internal bool ViewLeavesHostCopy => _viewLeavesHostCopy;
        internal bool ViewModsPrompt => _viewModsPrompt;
        internal Sync.ModSyncView ViewMods => _modView;
#if !THUNDERSTORE
        internal bool ViewRestartPending => _restartPending;
        internal bool ViewCanRestart => _viewCanRestart;
        internal bool ViewCanAutoRelaunch => _canAutoRelaunch;
        internal int ViewActiveSuppressedCount => _activeSuppressedCount;
        internal string ViewActiveSuppressedServer => _activeSuppressedServer;
        internal bool ViewSelfUpdateBusy => _viewSelfUpdate.IsBusy;
        internal bool ViewSelfUpdateFailed => _viewSelfUpdate.State == SelfUpdateState.Failed;
        internal string ViewSelfUpdateActiveVersion => _viewSelfUpdate.ActiveVersion ?? "";
        internal string ViewSelfUpdateStatus => _viewSelfUpdate.StatusText ?? "";
        internal string ViewSelfUpdateError => _viewSelfUpdate.ErrorText ?? "";
#endif
        internal string ViewJoinFailure => _viewJoinFailure;
        internal string ViewServerMismatchVersion => _viewServerMismatchVersion;
        internal bool ViewJoinFailureIsProtocolMismatch => _viewJoinFailureIsProtocolMismatch;
        internal bool ViewNeedsPasscode => _viewNeedsPasscode;
        internal bool ViewPasscodeWrong => _viewPasscodeWrong;
        internal string ViewConnectingText => _viewConnectingText;
        internal bool ViewIsBubbleHosting => _viewIsBubbleHosting;
        internal bool ViewBubbleAcceptingClients => _viewBubbleAcceptingClients;
        internal bool ViewBubbleSteamRelay => _viewBubbleSteamRelay;
        internal ulong ViewBubbleSteamId => _viewBubbleSteamId;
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
        internal SteamFriendInfo[] SteamFriends => _friends;
        /// <summary>The last line the session has for the player: an error, a notice or a status.</summary>
        internal string ViewMessage => _viewError.Length > 0 ? _viewError : _viewNotice.Length > 0 ? _viewNotice
            : _viewAdminStatus.Length > 0 ? _viewAdminStatus : _viewStatus;
        /// <summary>The Dedicated server address or an invite link pasted into the 3D Co-op menu.</summary>
        internal string UniversalJoinField
        {
            get => _universalJoinInput ?? "";
            set => _joinIp = _universalJoinInput = value ?? "";
        }

        internal void Show() => SetVisible(true);
        internal void JoinFromField() => JoinUniversal(_joinIp);
        internal void JoinFromUniversalField(string rawInput) => JoinUniversal(rawInput);
        internal void JoinLan(LanHost host) => JoinLanHost(host);
        internal void JoinSaved() => JoinSavedTarget();
        internal void JoinBookmark(SavedHostEntry entry)
        {
            if (entry == null || !entry.IsDedicated || entry.Transport != JoinTransport.Lan) return;
            JoinUniversal(JoinPreferences.FormatEndpoint(entry.Address, entry.Port));
        }

        internal void UseSteam(bool steam) => SetSteamMode(steam);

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
            ApplyPlayerName(_playerName);
            _coop.StartDedicatedClientSession(target.Host, target.Port);
            _status = "Joining dedicated server " + target.Host + ":" + target.Port;
        }

        internal void ToggleAccepting()
        {
            if (!_coop.IsBubbleHosting || _coop.EmbeddedHost == null) return;
            bool next = !_coop.EmbeddedHost.AcceptingClients;
            _coop.EmbeddedHost.SetAcceptingClients(next);
            _status = next ? "Session open" : "Session locked";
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
        }

        internal void ConfirmJoin()
        {
            ConfirmWorldJoin = false;
            JoinConfirmationAccepted = true;
        }

        internal string PlayerNameField => _playerName;
        internal void SetPlayerName(string name)
        {
            if (_coop.IsDedicatedActive || _coop.IsBubbleHosting) return;
            ApplyPlayerName(name, forcePersist: true);
        }
        internal void ClearStatus() => _status = "";

        private void SetSteamMode(bool steam)
        {
            _steamModeWanted = steam;
            if (LocalInstanceSlot.ReadActiveOwnerLease()?.Slot == 0)
            {
                Plugin.Cfg.UseSteam.Value = steam;
                Plugin.Cfg.TransportChosen.Value = true;
            }
            if (steam)
            {
                _steamInitTried = false;
            }
            else if (!_coop.IsDedicatedActive && !_coop.IsBubbleHosting &&
                     _coop.IsConfigPlayerNameUntouched() &&
                     !string.IsNullOrWhiteSpace(_steamSelf) &&
                     string.Equals(_playerName, CoopSettingsLogic.SanitizePlayerName(_steamSelf), System.StringComparison.Ordinal))
            {
                string nautical = _coop.DefaultNauticalPlayerName;
                _playerName = nautical;
                _lastSyncedPlayerName = nautical;
                if (!string.Equals(_coop.LocalPlayerName, nautical, System.StringComparison.Ordinal))
                {
                    _coop.LocalPlayerName = nautical;
                    _coop.Players?.OnLocalSelectionChanged();
                }
            }
        }

        private void DrawSteam(bool canJoin)
        {
            GUILayout.Label(_friends.Length == 0
                ? "No Steam friends are advertising a Dedicated server right now."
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
                if (friend.Hosting && !friend.SameVersion)
                    GUILayout.Label(MissingVersionHint, _muted);
            }
        }

        private void JoinUniversal(string rawField)
        {
            string cleanRaw = JoinPreferences.StripQuotesAndLineBreaks(rawField);
            if (!JoinPreferences.TryParseUniversal(cleanRaw, _port, _playerName, out JoinTarget target))
            {
                _status = "Enter a server address (IP or domain, with optional port) or a Steam server invite";
                return;
            }
            ApplyPlayerName(target.PlayerName);

            bool ownPort = int.TryParse(_port, out int fieldPort) && fieldPort == target.Port;
            _joinIp = ownPort ? target.Address : JoinPreferences.FormatEndpoint(target.Address, target.Port);
            _universalJoinInput = _joinIp;
            if (LocalInstanceSlot.ReadActiveOwnerLease()?.Slot == 0)
            {
                Plugin.Cfg.JoinIp.Value = _joinIp;
                if (ownPort) Plugin.Cfg.Port.Value = target.Port;
            }

            _coop.StartDedicatedClientSession(target.Address, target.Port);
            _status = "Joining dedicated server " + JoinPreferences.FormatEndpoint(target.Address, target.Port);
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
            if (LocalInstanceSlot.ReadActiveOwnerLease()?.Slot == 0)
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
            if (!Plugin.Cfg.LastJoinWasDedicated.Value || Plugin.Cfg.LastJoinWasSteam.Value) return;
            string address = Plugin.Cfg.LastJoinAddress.Value;
            int port = Plugin.Cfg.LastJoinPort.Value;
            if (string.IsNullOrWhiteSpace(address) ||
                !JoinPreferences.TryParseLan(address, port.ToString(), _playerName, out JoinTarget lanTarget))
            {
                _status = "The saved LAN join target is invalid";
                return;
            }
            ApplyPlayerName(lanTarget.PlayerName);
            _coop.StartDedicatedClientSession(lanTarget.Address, lanTarget.Port);
            _status = "Joining dedicated server " + lanTarget.Label;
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

            ApplyPlayerName(clean, forcePersist: true);
        }

        private void ApplyPlayerName(string name, bool forcePersist = false)
        {
            string cleanInput = CoopSettingsLogic.SanitizePlayerName(name);
            bool dirty = forcePersist || !string.Equals(cleanInput, _lastSyncedPlayerName, System.StringComparison.Ordinal);
            if (dirty)
                _coop.PersistCurrentSlotPlayerName(cleanInput);

            string effective = cleanInput;
            // An untouched default name uses the Steam persona name when Steam is in use on primary slot,
            // or a generated nautical nickname otherwise.
            if (_coop.IsUntouchedDefaultPlayerName(effective))
            {
                if (_steamMode && _steamReady && !string.IsNullOrWhiteSpace(_steamSelf))
                    effective = CoopSettingsLogic.SanitizePlayerName(_steamSelf);
                else
                    effective = _coop.DefaultNauticalPlayerName;
            }

            _lastSyncedPlayerName = effective;

            string prev = _coop.LocalPlayerName;
            _coop.LocalPlayerName = effective;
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
            if (!string.IsNullOrEmpty(_coop.LocalPlayerName) &&
                string.Equals(clean, _coop.LocalPlayerName, System.StringComparison.OrdinalIgnoreCase))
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
            if (LocalInstanceSlot.ReadActiveOwnerLease()?.Slot == 0)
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
