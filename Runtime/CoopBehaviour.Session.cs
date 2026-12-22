using System.Collections;
using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        /// <summary>Ends a join attempt one way or the other, and starts a confirmed join from a
        /// loaded world. Every step forgets its trigger before acting, so a throw cannot repeat it
        /// on the next frame.</summary>
        private bool _autoOpenedSpawnMenu;

        private void TickJoinFlow()
        {
            if (OwnerReconnectActive) return;
            if (_fastReconnectFallbackPending)
            {
                if (_sessionIsDedicated || !TryGetClassicClient(out var fallbackClassic) || fallbackClassic.State == LinkState.Failed || fallbackClassic.State == LinkState.Rejected ||
                    Time.realtimeSinceStartup - _fastReconnectFallbackAt >= 0.05f)
                {
                    ExecuteFastReconnectFallback();
                }
                return;
            }
            bool waitingSpawn = _sessionIsDedicated && Dedicated != null && Dedicated.State == DedicatedClientState.WaitingSpawnSelection;
            if (waitingSpawn && !_autoOpenedSpawnMenu)
            {
                _autoOpenedSpawnMenu = true;
                _clientProfileRevision++;
                if (_menuUI != null) _menuUI.Visible = true;
            }
            else if (!waitingSpawn)
            {
                _autoOpenedSpawnMenu = false;
            }

            if (TryGetClassicClient(out var classic) && Items.SharedPrefabSessionProblem is string prefabProblem)
            {
                bool joining = _activeJoinTarget != null;
                _activeJoinTarget = null;
                InvalidateLoadedHostWorld();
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
                _loadedHostTarget = joined;
                _fastReconnectInFlight = false;
                _hasSessionLostRealtime = false;
                JoinFailure = "";
                Reconnect.Cancel();
                if (_menuUI != null) _menuUI.Visible = false;
                string hostDisplayName = ResolveHostDisplayName(joined);
                SaveSuccessfulJoin(joined, hostDisplayName);
                Bookmarks.RecordSuccess(joined, hostDisplayName, System.DateTimeOffset.UtcNow.ToUnixTimeSeconds(), BookmarksPath);
            }
            if (_activeJoinTarget != null && TryGetClassicClient(out classic) &&
                (classic.State == LinkState.Failed || classic.State == LinkState.Rejected))
            {
                if (classic.RedirectToDedicated && !_sessionIsDedicated)
                {
                    JoinTarget redirectTarget = _activeJoinTarget;
                    _activeJoinTarget = null;
                    TeardownSession("redirect-to-dedicated", saveClientProfile: false);
                    string dedHost = redirectTarget.Transport == JoinTransport.Steam
                        ? "steam:" + redirectTarget.Address
                        : redirectTarget.Address;
                    int dedPort = redirectTarget.Port > 0 ? redirectTarget.Port : Plugin.Cfg.Port.Value;
                    Plugin.Logger.LogInfo("[Coop] Auto-redirecting join to dedicated WorldServer at " + dedHost + ":" + dedPort);
                    StartDedicatedClientSession(dedHost, dedPort, _dedicatedPasscode);
                    return;
                }
                string reason = !string.IsNullOrEmpty(classic.LastError) ? classic.LastError
                    : !string.IsNullOrEmpty(classic.LastDisconnectReason) ? classic.LastDisconnectReason
                    : "The connection ended before your world was ready.";
                bool rejected = classic.State == LinkState.Rejected;
                _activeJoinTarget = null;
                TeardownSession("join-failed", saveClientProfile: false);
                if (rejected || !ReportFailedReconnectAttempt())
                {
                    Reconnect.Cancel();
                    JoinFailure = reason;
                    if (_menuUI != null) _menuUI.Visible = true;
                }
            }

            if (_activeJoinTarget == null && !HasDedicatedSceneOrTransition && SaveTransfer?.DiscardLoadedWorld == true && !GameState.currentlyLoading)
            {
                InvalidateLoadedHostWorld();
                if (Guarded("Returning to the title screen", ReloadGameScenes))
                    SaveTransfer.DiscardLoadedWorld = false;
            }
            if (_discardDedicatedWorldOnLoadEnd && _activeJoinTarget == null && !IsDedicatedActive && !GameState.currentlyLoading)
            {
                bool closedEmbedded = _discardStoppedEmbeddedScene;
                if (closedEmbedded && SaveTransferSync.HostSaveBusy()) return;
                if (closedEmbedded)
                {
                    _discardStoppedEmbeddedScene = false;
                    // Do not clear the borrowed save fence before a real scene
                    // change. A failed start already at a verified title only
                    // needs to release its staging state.
                    var prior = UnityEngine.Object.FindObjectOfType<StartMenu>();
                    bool atTitle = !_inHostWorldCopy && !_loadedDedicatedWorldCopy && GameMenuUI.IsNativeTitleReady(prior);
                    if (atTitle)
                    {
                        if (!Guarded("Finishing the stopped world", () =>
                        {
                            DynamicBoatCloneManager.ClearAllClones();
                            Dedicated?.Bootstrap?.ClearStagedLoadFile();
                            RestoreDedicatedSlotState();
                            _discardDedicatedWorldOnLoadEnd = _loadingDedicatedStagedWorld = false;
                        })) HoldFailedEmbeddedTitle();
                    }
                    else if (TryReloadStoppedEmbeddedTitle(out var expected, DynamicBoatCloneManager.ClearAllClones) &&
                        !Guarded("Waiting for the title screen", () => StartCoroutine(FinishDeferredEmbeddedTitle(prior, expected))))
                        HoldFailedEmbeddedTitle();
                    return;
                }
                _discardDedicatedWorldOnLoadEnd = false;
                _loadingDedicatedStagedWorld = false;
                Dedicated?.Bootstrap?.ClearStagedLoadFile();
                RestoreDedicatedSlotState();
                DynamicBoatCloneManager.ClearAllClones();
                if (GameState.playing)
                {
                    _inHostWorldCopy = false;
                    _loadedDedicatedWorldCopy = false;
                    _clientCoopWorldLoaded = false;
                    Guarded("Returning to the title screen", ReloadGameScenes);
                    return;
                }
            }

            if (Reconnect?.Active == true && !IsDedicatedActive && ClassicTransportIdle && !_leavingWorld && !_waitingForOwnSave &&
                !_fastReconnectFallbackPending && !_discardDedicatedWorldOnLoadEnd &&
                _pendingWorldJoin == null && !GameState.currentlyLoading &&
                !GameState.recovering && GameState.currentShipyard == null &&
                SaveTransfer?.ProtectLocalSlot != true && SaveTransfer?.LoadingHostWorld != true)
            {
                if (GameState.playing && !_inHostWorldCopy)
                    Reconnect.Cancel();
                else if (Reconnect.Tick(Time.unscaledTime, out JoinTarget reconnectTarget))
                    StartReconnectAttempt(reconnectTarget, Reconnect.AttemptTicket);
            }

            // The host's world was not received or not loaded: the link is up, but this attempt has
            // nowhere to go. The host is told by a reliable message, which a stop in the same frame
            // would cut off; hence the short wait before the session is closed.
            if (_activeJoinTarget != null && TryGetClassicClient(out _) && SaveTransfer?.Failed == true)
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
                    if (!ReportFailedReconnectAttempt())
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
                _pendingSlotReplacement = null;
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
            if (!TryGetClassicClient(out var classic)) return;
            if (classic.State != LinkState.Failed && classic.State != LinkState.Rejected) return;
            if (_activeJoinTarget != null || JoinFailure.Length > 0) return;

            JoinTarget lostTarget = _sessionJoinTarget;
            bool rejected = classic.State == LinkState.Rejected;
            string discReason = classic.LastDisconnectReason ?? "";
            string host = lostTarget != null ? lostTarget.Label : classic.HostLabel;
            string detail = classic.LastError ?? "";
            string reason =
                !string.IsNullOrEmpty(discReason) ? discReason
                : detail.IndexOf("RemoteConnectionClose", System.StringComparison.OrdinalIgnoreCase) >= 0 ? "the host closed the session"
                : detail.IndexOf("Timeout", System.StringComparison.OrdinalIgnoreCase) >= 0 ? "the connection to the host was lost"
                : detail.Length > 0 ? detail : "the connection ended";
            Plugin.Logger.LogWarning("[Coop] Session lost (" + classic.State + "): " + detail);
            MarkHostWorldDisconnected();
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

        private float _nextWatchedRefreshAt;
        public bool NeedsPasscodePrompt { get; private set; }
        public bool PasscodePromptWrongAttempt { get; private set; }

        private void RefreshWatchedServerEndpoints(float now)
        {
            if (now < _nextWatchedRefreshAt) return;
            _nextWatchedRefreshAt = now + 2.5f;

            string lastAddr = Plugin.Cfg.LastJoinAddress.Value;
            int lastPort = Plugin.Cfg.LastJoinPort.Value;
            if (!Plugin.Cfg.LastJoinWasSteam.Value &&
                HostBookmarks.IsDedicatedUdpEndpoint(JoinTransport.Lan, Plugin.Cfg.LastJoinWasDedicated.Value, lastAddr, lastPort))
                LanSearch.WatchEndpoint(lastAddr, lastPort);

            if (Bookmarks != null)
            {
                SavedHostEntry[] entries = Bookmarks.Snapshot();
                for (int i = 0; i < entries.Length; i++)
                {
                    SavedHostEntry e = entries[i];
                    if (e?.IsDedicatedUdpEndpoint == true)
                        LanSearch.WatchEndpoint(e.Address, e.Port);
                }
            }
        }

        public void SubmitPasscodeAndRetry(string passcode)
        {
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;
            _dedicatedPasscode = passcode ?? "";
            JoinFailure = "";
            ClearNotice();
            RetryJoin();
        }

        private string ResolveHostDisplayName(JoinTarget target)
        {
            var classic = target?.IsDedicated == true || HasDedicatedSceneOrTransition ? null : Net;
            if (classic != null)
                foreach (var member in classic.RosterRaw)
                    if (member.IsHost && !string.IsNullOrWhiteSpace(member.Name)) return member.Name.Trim();
            if (target != null && target.Transport == JoinTransport.Lan && LanSearch != null &&
                LanSearch.TryGetLiveHost(target.Address, target.Port, out LanHost liveHost) &&
                !string.IsNullOrWhiteSpace(liveHost.HostName))
            {
                return liveHost.HostName.Trim();
            }
            if (target != null && target.Transport == JoinTransport.Steam && ulong.TryParse(target.Address, out ulong sid))
            {
                string steamName = SteamLink.NameOf(sid);
                if (!string.IsNullOrWhiteSpace(steamName)) return steamName.Trim();
            }
            return target != null ? (target.HostName ?? "") : "";
        }

        private static void SaveSuccessfulJoin(JoinTarget target, string resolvedName = "")
        {
            if (LocalInstanceSlot.CurrentSlot > 0) return;
            try
            {
                Plugin.Cfg.LastJoinWasSteam.Value = target.Transport == JoinTransport.Steam;
                Plugin.Cfg.LastJoinWasDedicated.Value = target.IsDedicated;
                if (target.Transport == JoinTransport.Lan)
                {
                    bool changedAddr = !string.Equals(Plugin.Cfg.LastJoinAddress.Value, target.Address, System.StringComparison.OrdinalIgnoreCase) ||
                                       Plugin.Cfg.LastJoinPort.Value != target.Port;
                    Plugin.Cfg.LastJoinAddress.Value = target.Address;
                    Plugin.Cfg.LastJoinPort.Value = target.Port;
                    if (!string.IsNullOrWhiteSpace(resolvedName))
                        Plugin.Cfg.LastJoinPlayerName.Value = resolvedName.Trim();
                    else if (changedAddr)
                        Plugin.Cfg.LastJoinPlayerName.Value = "";
                }
                else
                {
                    // Steam may not know the name yet; an older one of the same host is better than none.
                    string name = target.HostName.Length > 0 ? target.HostName : SteamLink.NameOf(ulong.Parse(target.Address));
                    if (!string.IsNullOrEmpty(name)) Plugin.Cfg.LastJoinPlayerName.Value = name;
                    else if (Plugin.Cfg.LastJoinSteamId.Value != target.Address) Plugin.Cfg.LastJoinPlayerName.Value = "";
                    Plugin.Cfg.LastJoinSteamId.Value = target.Address;
                    if (target.IsDedicated && target.Port > 0)
                        Plugin.Cfg.LastJoinPort.Value = target.Port;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger?.LogWarning("[Coop] Could not save last join target: " + e.Message);
            }
        }

        private static bool SessionBlocked()
        {
            if (LocalInstanceSlot.ActiveResetRequiresRecovery)
            {
                Notice("This client profile needs reset recovery. See BepInEx/LogOutput.log.");
                return true;
            }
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

        private System.Guid EnsureHostLiveSessionGuid()
        {
            if (GameState.modData == null) GameState.modData = new System.Collections.Generic.Dictionary<string, string>();
            DiceJournal.Associate(GameState.modData);
            if (_hostLiveSessionGuid == System.Guid.Empty)
                _hostLiveSessionGuid = System.Guid.NewGuid();
            GameState.modData[SaveTransferSync.LiveHostSessionModKey] = _hostLiveSessionGuid.ToString("N");
            return _hostLiveSessionGuid;
        }

        internal void NotifyWorldChanging()
        {
            _hostLiveSessionGuid = System.Guid.Empty;
            GameState.modData?.Remove(SaveTransferSync.LiveHostSessionModKey);
        }

        private void MarkHostWorldDisconnected()
        {
            if (_inHostWorldCopy && !_hasSessionLostRealtime &&
                (!string.IsNullOrEmpty(_loadedHostWorldToken) || !string.IsNullOrEmpty(_loadedDedicatedWorldId)))
            {
                _sessionLostRealtime = Time.realtimeSinceStartup;
                _hasSessionLostRealtime = true;
            }
        }

        internal void InvalidateLoadedHostWorld()
        {
            _loadedHostWorldToken = "";
            _loadedHostTarget = null;
            _loadedDedicatedTarget = null;
            _loadedDedicatedWorldId = "";
            _loadedDedicatedWorldEpoch = 0UL;
            _loadedDedicatedTemplateSha256 = "";
            _loadedDedicatedPlayerId = System.Guid.Empty;
            _hasSessionLostRealtime = false;
            // A rejected resume invalidates network identity, not ownership of the live character.
            SaveTransfer?.ClearLoadedWorldToken();
        }

        internal string CoopConfigSubDir => System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "SailwindCoop");

        public bool CanManageClientProfile =>
            ClassicTransportIdle &&
            !IsDedicatedActive && !IsBubbleHosting && !LocalInstanceSlot.ActiveResetRequiresRecovery &&
            !_leavingWorld && !_waitingForOwnSave &&
            !GameState.currentlyLoading && !HasPendingWorldJoin &&
            !_fastReconnectFallbackPending;

        internal string ResolveCurrentSlotPlayerName()
        {
            int slot = LocalInstanceSlot.CurrentSlot;
            string slot0Base = Plugin.Cfg?.PlayerName?.Value ?? "Player";
            if (slot <= 0)
            {
                if (!_slot0NameEdited && !string.IsNullOrWhiteSpace(LocalInstanceSlot.StartupNameOverride))
                    return CoopSettingsLogic.SanitizePlayerName(LocalInstanceSlot.StartupNameOverride);
                return CoopSettingsLogic.SanitizePlayerName(slot0Base);
            }
            return CoopSettingsLogic.SanitizePlayerName(
                LocalInstanceSlot.ReadSlotPlayerName(CoopConfigSubDir, slot, slot0Base));
        }

        internal void PersistCurrentSlotPlayerName(string sanitizedName)
        {
            string clean = CoopSettingsLogic.SanitizePlayerName(sanitizedName);
            int slot = LocalInstanceSlot.CurrentSlot;
            if (slot <= 0)
            {
                _slot0NameEdited = true;
                if (Plugin.Cfg?.PlayerName != null)
                    Plugin.Cfg.PlayerName.Value = clean;
            }
            else
            {
                LocalInstanceSlot.WriteSlotPlayerName(CoopConfigSubDir, slot, clean);
            }
        }

        internal void GetClientProfileSnapshot(out int slot, out bool hasSavedStart, out string shortId)
        {
            int curSlot = LocalInstanceSlot.CurrentSlot;
            if (_cachedProfileRev != _clientProfileRevision || _cachedProfileSlot != curSlot)
            {
                _cachedProfileRev = _clientProfileRevision;
                _cachedProfileSlot = curSlot;
                _cachedProfileHasStart = LocalInstanceSlot.SlotHasSavedCharacter(
                    CoopConfigSubDir, Application.persistentDataPath, curSlot);
                _cachedProfileShortId = "";
                if (Dedicated != null && Dedicated.TryGetCurrentSlotPlayerId(out System.Guid pid) && pid != System.Guid.Empty)
                {
                    string hex = pid.ToString("N");
                    _cachedProfileShortId = hex.Length >= 8 ? hex.Substring(0, 8) : hex;
                }
            }
            slot = _cachedProfileSlot;
            hasSavedStart = _cachedProfileHasStart;
            shortId = _cachedProfileShortId;
        }

        // The current lease selects CoopProfile's on-disk path. Do not release it or invalidate
        // the scene binding until its owner's latest character has been durably written.
        private bool TryChangeClientProfile(ClassicGuestExit.SelectSlot select, string label, out string message)
        {
            if (!ClassicGuestExit.TryChangeSelection(CanManageClientProfile, TryPreserveClassicGuestProfile,
                    AvatarCatalog.FlushPending, select, out int slot, out message))
            {
                Notice(message);
                return false;
            }
            ApplyActiveClientSlotChanged();
            ClearNotice();
            message = label + (slot + 1) + " (" + LocalPlayerName + ")";
            Plugin.Logger?.LogInfo("[Coop] " + message);
            return true;
        }

        public bool TryCycleClientProfile(int delta, out string message) =>
            TryChangeClientProfile((out int slot, out string error) => LocalInstanceSlot.TryCycleSlot(delta, out slot, out error),
                "Switched to Client #", out message);

        public bool TrySwitchToNewClientProfile(out string message) =>
            TryChangeClientProfile((out int slot, out string error) => LocalInstanceSlot.TrySwitchToFreshSlot(
                CoopConfigSubDir, Application.persistentDataPath, out slot, out _, out error),
                "Switched to fresh Client #", out message);

        public bool TryResetCurrentClientProfile(out string message)
        {
            if (!CanManageClientProfile)
            {
                message = "Disconnect or finish loading before resetting client profile.";
                Notice(message);
                return false;
            }

            int slot = LocalInstanceSlot.CurrentSlot;
            AvatarCatalog.FlushPending();
            if (!LocalInstanceSlot.TryResetActiveSlotCharacterFiles(
                CoopConfigSubDir, Application.persistentDataPath, out int archived, out string resetError))
            {
                Plugin.Logger?.LogError("[Coop] Client #" + (slot + 1) + " reset failed: " + resetError);
                message = LocalInstanceSlot.ActiveResetRequiresRecovery
                    ? "Reset did not complete. This client is blocked until recovery; check the game log."
                    : "Could not reset this client. Its character was not reset; check the game log and retry.";
                Notice(message);
                return false;
            }
            ApplyActiveClientSlotChanged();
            ClearNotice();
            message = "Reset Client #" + (slot + 1) + " start data (" + archived + " file(s) archived)";
            Plugin.Logger?.LogInfo("[Coop] " + message);
            return true;
        }

        public void ReturnToTitleFromHostCopy()
        {
            if (!CanManageClientProfile || !GameState.playing || !_inHostWorldCopy)
                return;
            if (!TryReturnToMainMenu(CaptureMainMenuExitApproval(), out string error))
                Notice(error);
        }

        private void ApplyActiveClientSlotChanged()
        {
            _loadedHostWorldProfileSlot = -1;
            Reconnect.Cancel();
            InvalidateLoadedHostWorld();
            JoinFailure = "";
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;
            _retryJoinTarget = null;
            _dedicatedPasscode = "";
            if (_avatarUI != null && _avatarUI.Visible)
                _avatarUI.Close();
            Dedicated?.InvalidateIdentity();
            CoopProfile.ResetInMemoryState();
            Items?.InvalidateLanCartProfile();
            LocalProfileGuid = CoopIdentity.Load(CoopConfigSubDir).ToString("N");
            LocalPlayerName = ResolveCurrentSlotPlayerName();
            AvatarCatalog.ReloadForCurrentSlot();
            _menuUI?.SyncPlayerName(LocalPlayerName);
            _clientProfileRevision++;
            Players?.OnLocalSelectionChanged();
        }

        private bool CanFastReconnectTo(JoinTarget target)
        {
            if (target == null || _sessionIsDedicated || IsDedicatedActive || IsBubbleHosting)
                return false;
            double elapsedOfflineSec = _hasSessionLostRealtime
                ? System.Math.Max(0.0, (double)Time.realtimeSinceStartup - _sessionLostRealtime)
                : double.PositiveInfinity;
            if (target.IsDedicated)
            {
                if (_loadedDedicatedTarget == null || !target.SameHost(_loadedDedicatedTarget))
                    return false;
                if (string.IsNullOrEmpty(_loadedDedicatedWorldId) || string.IsNullOrEmpty(_loadedDedicatedTemplateSha256) ||
                    _loadedDedicatedWorldEpoch == 0UL || _loadedDedicatedPlayerId == System.Guid.Empty)
                    return false;
                if (Dedicated == null || !Dedicated.TryGetCurrentSlotPlayerId(out System.Guid currentSlotPid) ||
                    currentSlotPid != _loadedDedicatedPlayerId)
                    return false;
                if (!GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                    GameState.currentShipyard != null ||
                    _leavingWorld || _waitingForOwnSave || !_inHostWorldCopy || RestartPending())
                    return false;
                if (Items != null && Items.SharedPrefabSessionProblem != null)
                    return false;
                return FastReconnectPolicy.IsOfflineWindowOpen(elapsedOfflineSec);
            }
            if (!string.IsNullOrEmpty(_loadedDedicatedWorldId))
                return false;
            return FastReconnectPolicy.CanAttemptFastReconnect(
                target,
                _loadedHostTarget,
                _loadedHostWorldToken,
                GameState.playing,
                GameState.currentlyLoading,
                _leavingWorld,
                _waitingForOwnSave,
                _inHostWorldCopy,
                SaveTransfer != null && SaveTransfer.DiscardLoadedWorld,
                Items != null && Items.SharedPrefabSessionProblem != null,
                RestartPending(),
                elapsedOfflineSec,
                GameState.recovering,
                GameState.currentShipyard != null);
        }

        private void HandleHostProceed(LiteNetLib.NetPeer peer, uint netId)
        {
            if (TryFastResumePeer(peer, netId)) return;
            if (Net != null && Net.TryGetPeerWorldId(netId, out string clientToken) && !string.IsNullOrEmpty(clientToken))
            {
                SaveTransfer?.SendFastResumeRejectTo(peer, netId);
                return;
            }
            StartCoroutine(StreamSaveToClient(peer, netId));
        }

        private bool TryFastResumePeer(LiteNetLib.NetPeer peer, uint netId)
        {
            if (Net == null || Net.Role != Role.Host || peer == null ||
                peer.ConnectionState != LiteNetLib.ConnectionState.Connected || netId == 0)
                return false;
            if (!GameState.playing || GameState.currentlyLoading || SavePatches.CurrentSlotSaveFailed ||
                ShipyardSync.RentalRecoveryBlocked)
                return false;
            if (!Net.TryGetPeerWorldId(netId, out string clientToken) ||
                !FastReconnectPolicy.TryParseWorldToken(clientToken, out _, out _))
                return false;

            string hostToken = FastReconnectPolicy.BuildWorldToken(EnsureHostLiveSessionGuid(), SaveTransferSync.HostGameVersion());
            if (!FastReconnectPolicy.TokensMatch(clientToken, hostToken))
                return false;

            if (SaveTransfer == null || !SaveTransfer.TryPrepareWorldCompatibility(out byte[] worldCompatibility, out _))
                return false;

            Plugin.Logger.LogInfo("[Coop] Fast-resuming client NetId=" + netId + " in-place without world pause or save streaming");
            Net.SetMemberState(netId, MemberJoinState.ReceivingWorld);
            SaveTransfer.SendFastResumeTo(peer, netId, worldCompatibility);
            return true;
        }

        private void HandleFastResumeCompleted()
        {
            _inHostWorldCopy = true;
            _loadedHostWorldProfileSlot = LocalInstanceSlot.CurrentSlot;
            _clientCoopWorldLoaded = true;
            _fastReconnectInFlight = false;
            GameMenuPause.HandOffToSession();
            _hasSessionLostRealtime = false;
            if (_activeJoinTarget != null) _loadedHostTarget = _activeJoinTarget;
            Sleep?.EndSoloSleepForRejoin();
            WindTotem?.Clear();
            Charts?.Clear();
            ClearNotice();
            SailwindCoop.ModApi.ModApiRuntime.OnP2PClientJoined();
            Plugin.Logger.LogInfo("[Coop] Fast in-place reconnect ready");
        }

        private void HandleDedicatedInPlaceReconnectCompleted(DedicatedClientSession ded)
        {
            _inHostWorldCopy = true;
            _loadedDedicatedWorldCopy = !IsInOwnHostedBubbleWorld;
            _loadedHostWorldProfileSlot = -1;
            _clientCoopWorldLoaded = true;
            _fastReconnectInFlight = false;
            _hasSessionLostRealtime = false;
            if (_ownerJoin != null) _loadedDedicatedTarget = null;
            else if (_activeJoinTarget != null) _loadedDedicatedTarget = _activeJoinTarget;
            else if (_sessionJoinTarget != null) _loadedDedicatedTarget = _sessionJoinTarget;
            if (ded != null)
            {
                if (!string.IsNullOrEmpty(ded.WorldId)) _loadedDedicatedWorldId = ded.WorldId;
                _loadedDedicatedWorldEpoch = ded.WorldEpoch;
                _loadedDedicatedTemplateSha256 = ded.TemplateSha256;
                if (ded.PlayerId != System.Guid.Empty) _loadedDedicatedPlayerId = ded.PlayerId;
            }
            GameMenuPause.HandOffToSession();
            Sleep?.EndSoloSleepForRejoin();
            WindTotem?.Clear();
            Charts?.Clear();
            ClearNotice();

            SpawnGrantMsg grant = ded?.PendingSpawnGrant;
            if (grant != null && GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready)
            {
                Transform localBody = Players != null ? Players.ResolveLocalPlayerBodyNow() : null;
                if (localBody == null && Refs.charController != null)
                    localBody = Refs.charController.transform;
                Vector3 curPos = localBody != null ? CoordSpace.LocalToReal(localBody.position) : Vector3.zero;
                int localBoatIdx = Players != null ? Players.LocalBoatIndex : 0;

                if (grant.SupportKind == (byte)WorldServer.SupportAnchorKind.Vessel && grant.BoatIndex > 0)
                {
                    if (localBoatIdx != grant.BoatIndex || Vector3.Distance(curPos, grant.PosePos) > 45f)
                        Teleport?.RequestTargetBoat(grant.BoatIndex, grant.PosePos);
                }
                else if (grant.SupportKind == (byte)WorldServer.SupportAnchorKind.Shore)
                {
                    if (localBoatIdx != 0 || GameState.currentBoat != null || Vector3.Distance(curPos, grant.PosePos) > 4f)
                    {
                        DynamicBoatCloneManager.EvacuateAndDisembarkVessel(
                            0,
                            null,
                            null,
                            forceDisembarkAll: true,
                            placeLocalPos: CoordSpace.RealToLocal(grant.PosePos),
                            placeRot: grant.PoseRot);
                    }
                }
            }
            Plugin.Logger.LogInfo("[Coop] Dedicated fast in-place reconnect ready");
        }

        private void HandleFastReconnectFallbackRequired()
        {
            _fastReconnectInFlight = false;
            _fastReconnectFallbackTarget = _activeJoinTarget ?? _retryJoinTarget;
            _fastReconnectFallbackAuto = Reconnect != null && Reconnect.WaitingForResult;
            _fastReconnectFallbackAt = Time.realtimeSinceStartup;
            _fastReconnectFallbackPending = true;
        }

        private void ExecuteFastReconnectFallback()
        {
            JoinTarget target = _fastReconnectFallbackTarget ?? _activeJoinTarget ?? _retryJoinTarget;
            bool wasAuto = _fastReconnectFallbackAuto;
            _fastReconnectFallbackPending = false;
            _fastReconnectFallbackAt = -1f;
            _fastReconnectFallbackTarget = null;
            _fastReconnectFallbackAuto = false;
            _fastReconnectInFlight = false;
            _activeJoinTarget = null;
            _transferFailedAt = -1f;
            InvalidateLoadedHostWorld();
            TeardownSession("fast-reconnect-fallback", saveClientProfile: false);
            if (target == null) return;
            Plugin.Logger.LogInfo("[Coop] Executing fallback to full world join for " + target.Label);
            Notice("Host world differs or requires full sync; reloading to rejoin...");
            if (wasAuto)
            {
                if (Reconnect == null || !Reconnect.WaitingForResult) return;
                long ticket = Reconnect.AttemptTicket;
                BeginWorldJoin(() => ConnectReconnectDirect(target, ticket));
            }
            else
            {
                BeginWorldJoin(() => JoinTargetDirect(target));
            }
        }

        public void StartHostSession(int port, bool steam = false)
        {
            Notice("Run a standalone Dedicated server to host a multiplayer world.");
        }

        internal JoinTarget FailedJoinTarget => _retryJoinTarget;

        public void StartClientSession(string ip, int port)
        {
            if (!JoinPreferences.TryParseLan(ip, port.ToString(), LocalPlayerName, out JoinTarget target))
            { Notice("Invalid server address or port."); return; }
            StartDedicatedClientSession(target.Address, target.Port);
        }

        internal void JoinTargetDirect(JoinTarget target)
        {
#if EMBEDDED_HOST_PREVIEW
            if (TryStartPrivateRelay(target, preserveReconnect: false)) return;
#endif
            if (target == null || !target.IsDedicated || target.Transport != JoinTransport.Lan) return;
            string pass = _retryJoinTarget != null && target.SameHost(_retryJoinTarget) ? _dedicatedPasscode : "";
            StartDedicatedClientSession(target.Address, target.Port, pass);
        }

        internal void TriggerReconnectNow()
        {
            if (!Reconnect.Active) return;
            Reconnect.TriggerNow(Time.unscaledTime);
        }

        internal void CancelReconnect()
        {
            if (!Reconnect.Active && _activeJoinTarget == null && !_fastReconnectFallbackPending) return;
            Reconnect.Cancel();
            if (_activeJoinTarget != null || _fastReconnectFallbackPending) DisconnectSession("reconnect-cancelled");
            else ClearNotice();
        }

        private void StartReconnectAttempt(JoinTarget target, long ticket)
        {
            if (!Reconnect.IsCurrentAttempt(ticket)) return;
            bool reachable = target != null && target.IsDedicated && target.Transport == JoinTransport.Lan;
#if EMBEDDED_HOST_PREVIEW
            if (IsPrivateRelayTarget(target))
            {
                reachable = ConsentFor(target) != null;
                if (!reachable) Notice(PrivateRelayConsentLost);
            }
#endif
            if (!reachable || SessionBlocked() || RestartPending())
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
                if (CanFastReconnectTo(target))
                {
                    ConnectReconnectDirect(target, ticket);
                    return;
                }
                BeginWorldJoin(() => ConnectReconnectDirect(target, ticket));
                return;
            }
            ConnectReconnectDirect(target, ticket);
        }

        private void ConnectReconnectDirect(JoinTarget target, long ticket)
        {
            if (!Reconnect.IsCurrentAttempt(ticket) || target == null) return;
#if EMBEDDED_HOST_PREVIEW
            if (TryStartPrivateRelay(target, preserveReconnect: true)) return;
#endif
            if (!target.IsDedicated || target.Transport != JoinTransport.Lan) { Reconnect.Cancel(); return; }
            StartDedicatedClientSessionCore(target.Address, target.Port, _dedicatedPasscode, preserveReconnect: true);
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

        private bool AlreadyJoiningDedicated(JoinTarget target)
        {
            if (target == null || Dedicated == null || !Dedicated.IsActive || IsBubbleHosting)
                return false;
            JoinTarget current = _activeJoinTarget ?? _sessionJoinTarget;
            if (target.SameHost(current))
            {
                if (IsDedicatedPlaying)
                    Notice("You are already in this session.");
                return true;
            }
            return _activeJoinTarget != null;
        }

        private bool BeginJoinAttempt(JoinTarget target)
        {
            bool fastReconnect = CanFastReconnectTo(target);
            if (fastReconnect && !TryPreserveClassicGuestProfile())
            {
                Reconnect.Cancel();
                _retryJoinTarget = target;
                JoinFailure = "Could not save your character. You have not reconnected; your current world is still open.";
                Notice(JoinFailure);
                if (_menuUI != null) _menuUI.Visible = true;
                return false;
            }
            _discardDedicatedWorldOnLoadEnd = false;
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;
            if (_retryJoinTarget == null || !_retryJoinTarget.SameHost(target))
                _dedicatedPasscode = "";
            _sessionIsDedicated = false;
            Voice?.SetMicTest(false);
            TeardownSession("start-client", saveClientProfile: !fastReconnect);
            if (SaveTransfer != null)
            {
                SaveTransfer.CoopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
                SaveTransfer.FastReconnectExpected = fastReconnect;
            }
            _fastReconnectInFlight = fastReconnect;
            _activeJoinTarget = target;
            _retryJoinTarget = target;
            JoinFailure = "";
            ClearNotice();
            _clientProfileSavedOnShutdown = false;
            _clientCoopWorldLoaded = false;
            Mods.BeginClient();
            return true;
        }

        private bool ReportFailedReconnectAttempt()
        {
            if (!Reconnect.OnAttemptFailed(Time.unscaledTime)) return false;
            JoinFailure = "";
            Notice("Reconnect attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + " failed. Retrying...");
            if (_menuUI != null) _menuUI.Visible = true;
            return true;
        }

        private void FailJoinAttempt(string reason)
        {
            _activeJoinTarget = null;
            TeardownSession("join-failed", saveClientProfile: true);
            if (ReportFailedReconnectAttempt()) return;
            Reconnect.Cancel();
            JoinFailure = reason;
            if (_menuUI != null) _menuUI.Visible = true;
        }

        private void ForgetJoinAttempt()
        {
            _activeJoinTarget = null;
            _retryJoinTarget = null;
            _sessionIsDedicated = false;
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;
            _dedicatedPasscode = "";
            JoinFailure = "";
        }

        // A Steam invite carries the public UDP endpoint; Steam only supplies an optional persona.
        private void PrepareSteamRequest()
        {
            if (!SteamLink.Ready) return;
            string persona = SteamLink.MyName;
            if (LocalPlayerName == "Player" && !string.IsNullOrWhiteSpace(persona)) LocalPlayerName = persona.Trim();
        }

        // Steam hands the same endpoint to an already-running game or to a game launched with arguments.
        private const float SteamStartDelay = 3f;      // let the game finish its own start-up first
        private const float SteamJoinPatience = 120f;  // how long a request waits for the title screen
        private const float SteamInviteRegistrationInitialRetrySeconds = 15f;
        private const float SteamInviteRegistrationMaxRetrySeconds = 120f;
        private static readonly System.Func<bool> EnsureSteamInviteReceiver = SteamLink.EnsureReady;
        private float _nextSteamInviteRegistrationAt;
        private float _steamInviteRegistrationRetrySeconds;
        private bool _steamStartChecked;
        private JoinLinkTarget _steamDedicatedTarget;
        private float _steamJoinSince;
        private float _steamJoinNextTry;
        private CoopLog.Repeat _steamJoinFailures;

        private static void TickSteamInviteRegistration(float now, bool steamReady, bool terminalFailure,
            System.Func<bool> ensureReady, ref float nextAttemptAt, ref float retrySeconds)
        {
            if (steamReady || terminalFailure || now < SteamStartDelay || now < nextAttemptAt) return;
            retrySeconds = retrySeconds == 0f ? SteamInviteRegistrationInitialRetrySeconds
                : System.Math.Min(SteamInviteRegistrationMaxRetrySeconds, retrySeconds * 2f);
            nextAttemptAt = now + retrySeconds;
            ensureReady();
        }

        private bool BlocksDedicatedSteamJoinWhileHosting => _ownerJoin != null || IsBubbleHosting || Net?.Role == Role.Host;

        private void TickSteamJoin()
        {
            if (_returningToMainMenu) return;
            float now = Time.realtimeSinceStartup;
            // Warm invitations do not need a discovery tab. Allow late Steam
            // startup, but back off to one passive attempt every two minutes.
            // Broken dependencies stop passive retries; UDP and cold joins do not wait.
            TickSteamInviteRegistration(now, SteamLink.Ready, SteamLink.PassiveInitFailureIsTerminal,
                EnsureSteamInviteReceiver, ref _nextSteamInviteRegistrationAt, ref _steamInviteRegistrationRetrySeconds);
            if (!_steamStartChecked && now >= SteamStartDelay)
            {
                _steamStartChecked = true;
                if (!_steamDedicatedTarget.IsValid &&
                    SteamJoinLink.TryParseTarget(System.Environment.GetCommandLineArgs(), out JoinLinkTarget cliTarget))
                {
                    if (cliTarget.Kind == JoinLinkTargetKind.DedicatedServer)
                    {
                        Plugin.Logger.LogInfo("[Coop] Started by Steam to join dedicated server " + cliTarget.Host + ":" + cliTarget.Port);
                        _steamDedicatedTarget = cliTarget;
                        _steamJoinSince = now;
                    }
                }
            }

            if (SteamLink.TakeDedicatedJoinRequest(out JoinLinkTarget askedDedicated))
            {
                _steamDedicatedTarget = askedDedicated;
                _steamJoinSince = now;
                _steamJoinNextTry = 0f;
            }

            if (_steamStartChecked && _steamDedicatedTarget.IsValid &&
                _steamDedicatedTarget.Kind == JoinLinkTargetKind.DedicatedServer && now >= _steamJoinNextTry)
            {
                _steamJoinNextTry = now + 1f;
                JoinLinkTarget ded = _steamDedicatedTarget;
                if (BlocksDedicatedSteamJoinWhileHosting)
                {
                    _steamDedicatedTarget = default(JoinLinkTarget);
                    Notice("You are hosting. Stop the session (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ") before joining a dedicated server through Steam.");
                    return;
                }
                if ((GameState.playing && !GameState.currentlyLoading && !_leavingWorld) || UnityEngine.Object.FindObjectOfType<StartMenu>() != null)
                {
                    _steamDedicatedTarget = default(JoinLinkTarget);
                    Plugin.Logger.LogInfo("[Coop] Joining dedicated server " + ded.Host + ":" + ded.Port + " on a request from Steam");
                    PrepareSteamRequest();
                    StartDedicatedClientSession(ded.Host, ded.Port);
                    if (_menuUI != null) _menuUI.Visible = true;
                    return;
                }
                if (now - _steamJoinSince > SteamJoinPatience)
                {
                    _steamDedicatedTarget = default(JoinLinkTarget);
                    Notice("The Steam dedicated-server join request expired before the main menu appeared.");
                }
                return;
            }
        }

        public void StartSteamClientSession(ulong hostSteamId)
        {
            Notice("Steam account IDs do not identify a standalone server. Enter its address or accept a server invite.");
        }

        private static readonly System.Reflection.FieldInfo DedicatedStartMenuAnimsField =
            typeof(StartMenu).GetField("animsPlaying", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.MethodInfo DedicatedStartMenuLoadMethod =
            typeof(StartMenu).GetMethod("LoadGame", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public, null, new[] { typeof(int) }, null);

        private bool _sessionIsDedicated;
        private bool _bubbleStayInOwnWorld;
        private string _dedicatedPasscode = "";
        private bool _discardDedicatedWorldOnLoadEnd;
        private bool _dedicatedSlotSaved;
        private int _dedicatedSavedPrevSlot;
        private int _dedicatedSavedTargetSlot;
        private bool _dedicatedSavedSlotActive;
        private bool _dedicatedSavedHasSlotFlag;
        private bool _loadingDedicatedStagedWorld;

        internal string GetDedicatedStagedLoadPath() =>
            (_loadingDedicatedStagedWorld && Dedicated != null) ? Dedicated.Bootstrap.StagedLoadPath : null;

        private void RestoreDedicatedSlotState()
        {
            if (!_dedicatedSlotSaved) return;
            _dedicatedSlotSaved = false;
            SaveSlots.currentSlot = _dedicatedSavedPrevSlot;
            if (_dedicatedSavedHasSlotFlag &&
                SaveSlots.slotsActive != null &&
                _dedicatedSavedTargetSlot >= 0 &&
                _dedicatedSavedTargetSlot < SaveSlots.slotsActive.Length)
            {
                SaveSlots.slotsActive[_dedicatedSavedTargetSlot] = _dedicatedSavedSlotActive;
            }
        }

        // Bind before Connect. Even an invalid endpoint can synchronously end this
        // attempt. A later retry can reuse both the client and the same address.
        private void BindDedicatedJoinCallbacks(DedicatedClientSession client, JoinTarget target)
        {
            long ticket = client.NextJoinTicket;
            bool Joining() => OwnsDedicatedAttempt(client, target, ticket) && client.IsCurrentJoin(ticket);
            bool CheckingMods() => Joining() && client.IsConnected && client.State == DedicatedClientState.CheckingMods;
            client.OnWorldLoadRequested = (slot, grant) =>
            {
                if (Joining()) StartDedicatedWorldLoad(slot, client, target);
            };
            client.OnJoinFinished = result =>
            {
                if (result.Ticket == ticket && OwnsDedicatedAttempt(client, target, ticket))
                    HandleDedicatedJoinFinished(result);
            };
            client.OnDisconnected = reason =>
            {
                if (OwnsDedicatedSession(client, target, ticket)) HandleDedicatedDisconnected(reason);
            };
            client.OnInPlaceReconnectCompleted = source =>
            {
                if (ReferenceEquals(client, source) && OwnsDedicatedSession(client, target, ticket) &&
                    client.HasPublishedWorldSession) HandleDedicatedInPlaceReconnectCompleted(client);
            };
            client.OnModManifestReceived = manifest =>
            {
                if (!CheckingMods()) return;
                string hostLabel = !string.IsNullOrWhiteSpace(JoinDestination)
                    ? JoinDestination : client.Host + ":" + client.Port;
#if EMBEDDED_OWNER_UNITY_QA
                var peer = client.PrivateQaIncomingManifestPeer;
                var offer = EmbeddedHost?.CapturePrivateUnityQaIncomingOffer(client, ticket, peer, manifest);
#endif
                Mods.OnDedicatedManifest(manifest, hostLabel, CheckingMods,
                    result => { if (CheckingMods()) client.Send(result); }
#if !THUNDERSTORE
                    , request => { if (CheckingMods()) client.Send(request); }
#endif
                );
#if EMBEDDED_OWNER_UNITY_QA
                if (CheckingMods() && Mods.TakeCleanDedicatedQaCompare())
                    client.ObservePrivateQaCleanManifest(ticket, peer, offer);
#endif
            };
#if !THUNDERSTORE
            client.OnModFileChunkReceived = chunk => { if (CheckingMods()) Mods.OnFileChunk(chunk); };
            client.OnModFileEndReceived = end => { if (CheckingMods()) Mods.OnFileEnd(end); };
#endif
        }

        private bool OwnsDedicatedAttempt(DedicatedClientSession client, JoinTarget target, long ticket) =>
            _sessionIsDedicated && ReferenceEquals(Dedicated, client) && client.JoinTicket == ticket &&
            ReferenceEquals(_activeJoinTarget, target);

        private bool OwnsDedicatedSession(DedicatedClientSession client, JoinTarget target, long ticket) =>
            _sessionIsDedicated && ReferenceEquals(Dedicated, client) && client.JoinTicket == ticket &&
            ReferenceEquals(_sessionJoinTarget, target);

        private void HandleDedicatedJoinFinished(DedicatedJoinResult result)
        {
            if (Dedicated == null || result.Ticket != Dedicated.JoinTicket) return;
            if (OwnerReconnectActive)
            {
                FinishOwnerReconnectAttempt(result);
                return;
            }
            switch (result.Outcome)
            {
                case DedicatedJoinOutcome.Ready:
                    var owner = _ownerJoin;
                    if (owner != null)
                    {
                        bool published = false;
                        try { published = TryPublishOwnerJoin(owner); }
                        finally { if (!published) AbortOwnerSession(owner); }
                        if (!published) return;
                    }
                    CompleteDedicatedJoin();
                    break;
                case DedicatedJoinOutcome.Failed:
                case DedicatedJoinOutcome.TimedOut:
                    HandleDedicatedDisconnected(result.Detail);
                    break;
                case DedicatedJoinOutcome.ReloadRequired:
                    Notice(result.Detail);
                    HandleFastReconnectFallbackRequired();
                    break;
                // The caller of Stop/Disconnect owns cancelled-scene cleanup.
                case DedicatedJoinOutcome.Cancelled:
                    break;
            }
        }

        private void CompleteDedicatedJoin(bool recoveredOwner = false)
        {
            if (!_sessionIsDedicated || _activeJoinTarget == null || !IsDedicatedPlaying) return;

            // Scene creation is provisional: only a complete catch-up can promote
            // this world copy, persist the staged slot or reset the retry budget.
            _loadingDedicatedStagedWorld = false;
            _discardDedicatedWorldOnLoadEnd = false;
            if (!_bubbleStayInOwnWorld && !Dedicated.SkipDiskStageForLocalHost)
            {
                Dedicated.Bootstrap.CommitStagedLoadFile();
                _inHostWorldCopy = true;
                _loadedDedicatedWorldCopy = !IsInOwnHostedBubbleWorld;
                _loadedHostWorldProfileSlot = -1;
            }
            else
                Dedicated.Bootstrap.ClearStagedLoadFile();

            _clientCoopWorldLoaded = true;
            JoinTarget joinedDed = _activeJoinTarget;
            _activeJoinTarget = null;
            _retryJoinTarget = null;
            _sessionJoinTarget = joinedDed;
            _fastReconnectInFlight = false;
            if (_loadedDedicatedWorldCopy && !_bubbleStayInOwnWorld && !Dedicated.SkipDiskStageForLocalHost)
                Guarded("Reconciling Economy Overhaul after catch-up", EconomyOverhaulCompat.OnGuestWorldLoaded);
            _hasSessionLostRealtime = false;
            if (!IsBubbleHosting && !IsInOwnHostedBubbleWorld && Dedicated != null)
            {
                _loadedDedicatedTarget = joinedDed;
                if (!string.IsNullOrEmpty(Dedicated.WorldId)) _loadedDedicatedWorldId = Dedicated.WorldId;
                _loadedDedicatedWorldEpoch = Dedicated.WorldEpoch;
                _loadedDedicatedTemplateSha256 = Dedicated.TemplateSha256;
                if (Dedicated.PlayerId != System.Guid.Empty) _loadedDedicatedPlayerId = Dedicated.PlayerId;
            }
            JoinFailure = "";
            Reconnect.Cancel();
            _clientProfileRevision++;
            if (_menuUI != null) _menuUI.Visible = false;
            // The one-use port must never become a bookmark or reconnect target.
            if (IsOwnerTarget(joinedDed))
            {
                _loadedDedicatedTarget = null;
                _dedicatedPasscode = "";
                if (!recoveredOwner) PublishLocalGuestsAfterOwnerScene(_ownerJoin);
                return;
            }
#if EMBEDDED_HOST_PREVIEW
            // An approved invitation is not an address: it cannot be saved or joined again later.
            if (IsPrivateRelayTarget(joinedDed)) return;
#endif
            if (!IsBubbleHosting)
                Guarded("Recording the joined server", () =>
                {
                    string hostDisplayName = ResolveHostDisplayName(joinedDed);
                    SaveSuccessfulJoin(joinedDed, hostDisplayName);
                    Bookmarks.RecordSuccess(joinedDed, hostDisplayName, System.DateTimeOffset.UtcNow.ToUnixTimeSeconds(), BookmarksPath);
                });
        }

        private void HandleDedicatedDisconnected(string reason)
        {
            if (OwnerReconnectActive) return;
            if (Dedicated?.RetryableTransportFailure == true && TryRecoverLostOwner(_ownerJoin)) return;
            bool wasInWorld = _clientCoopWorldLoaded && _sessionJoinTarget != null;
            bool wasBubbleHost = IsBubbleHosting;
            bool preserveOwnScene = _bubbleStayInOwnWorld || Dedicated?.SkipDiskStageForLocalHost == true;
            bool incompleteColdScene = !wasInWorld && !preserveOwnScene && !_fastReconnectInFlight &&
                (_dedicatedSlotSaved || _loadingDedicatedStagedWorld);
            bool hadActiveAttempt = _activeJoinTarget != null;
            JoinTarget lostTarget = _sessionJoinTarget;
            bool localOwner = _ownerJoin != null;
            if (IsOwnerTarget(lostTarget)) lostTarget = null;
            if (wasInWorld && !wasBubbleHost && _inHostWorldCopy && Dedicated != null)
            {
                if (!string.IsNullOrEmpty(Dedicated.WorldId))
                    _loadedDedicatedWorldId = Dedicated.WorldId;
                if (Dedicated.PlayerId != System.Guid.Empty)
                    _loadedDedicatedPlayerId = Dedicated.PlayerId;
                if (lostTarget != null)
                    _loadedDedicatedTarget = lostTarget;
            }
            if (wasInWorld)
            {
                if (!IsInOwnHostedBubbleWorld)
                    SaveClientProfileBeforeStop("dedicated-disconnected");
                MarkHostWorldDisconnected();
                _clientCoopWorldLoaded = false;
            }
            _activeJoinTarget = null;
            if (incompleteColdScene) _discardDedicatedWorldOnLoadEnd = true;
            TeardownSession("dedicated-disconnected", saveClientProfile: false, preserveDedicatedFailure: !localOwner);
            if (!GameState.playing && !GameState.currentlyLoading)
                RestoreDedicatedSlotState();
            bool wasRejected = Dedicated != null && Dedicated.LastRejectReason != RejectReason.None;
            string msg = !string.IsNullOrEmpty(reason) ? reason : "Disconnected from dedicated server.";
            string disconnectReason = Dedicated?.LastDisconnectReason ?? "";
            if (wasRejected || !string.IsNullOrEmpty(disconnectReason) ||
                msg.IndexOf("RemoteConnectionClose", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                InvalidateLoadedHostWorld();
                Reconnect.Cancel();
            }
            else if (!wasBubbleHost && hadActiveAttempt && Reconnect.WaitingForResult)
            {
                if (ReportFailedReconnectAttempt()) return;
            }
            else if (wasInWorld && !wasBubbleHost && lostTarget != null &&
                     AutoReconnectController.ShouldAutoReconnect(Plugin.Cfg.AutoReconnect.Value, true, false, false, disconnectReason, msg))
            {
                Reconnect.Arm(lostTarget, Plugin.Cfg.AutoReconnectAttempts.Value, Plugin.Cfg.AutoReconnectDelaySec.Value, Time.unscaledTime);
                string reconnectText = "Connection to " + lostTarget.Label + " lost. Reconnecting automatically...";
                Notice(reconnectText);
                _notifications?.Add(reconnectText, 8f);
                if (_menuUI != null) _menuUI.Visible = true;
                return;
            }
            if (wasRejected && Dedicated != null && Dedicated.LastRejectReason == RejectReason.SessionLocked &&
                msg.IndexOf("passcode", System.StringComparison.OrdinalIgnoreCase) >= 0 && _retryJoinTarget != null)
            {
                NeedsPasscodePrompt = true;
                PasscodePromptWrongAttempt = !string.IsNullOrEmpty(_dedicatedPasscode);
                JoinFailure = "";
                ClearNotice();
                if (_menuUI != null) _menuUI.Visible = true;
                return;
            }
            if (hadActiveAttempt || !wasInWorld)
                JoinFailure = msg;
            Notice(msg);
            if (_menuUI != null) _menuUI.Visible = true;
        }

        public void StartDedicatedClientSession(string host, int port, string passcode = "")
            => StartDedicatedClientSessionCore(host, port, passcode, preserveReconnect: false);

        private void StartDedicatedClientSessionCore(string host, int port, string passcode, bool preserveReconnect,
            EmbeddedHostController.OwnerLink ownerLink = null, JoinTarget relayTarget = null)
        {
            bool recoveringOwner = ownerLink != null && EmbeddedHost?.IsPendingOwnerReconnect(ownerLink) == true;
            if (_ownerJoin != null && !recoveringOwner) return;
            void CannotStart(string detail)
            {
                if (preserveReconnect)
                {
                    if (ReportFailedReconnectAttempt()) return;
                    JoinFailure = detail;
                }
                Notice(detail);
            }

            string trimmedHost = (host ?? "").Trim();
            if (trimmedHost.StartsWith("[", System.StringComparison.Ordinal) &&
                trimmedHost.EndsWith("]", System.StringComparison.Ordinal) && trimmedHost.Length > 2)
                trimmedHost = trimmedHost.Substring(1, trimmedHost.Length - 2).Trim();
            // A Relay target names a Steam account and a virtual port, not a network address.
            if (relayTarget == null &&
                (!JoinPreferences.TryNormalizeHost(trimmedHost, out trimmedHost) || port < 1 || port > 65535))
            {
                CannotStart("Enter a valid Dedicated server address and port (1..65535), not a Steam account ID.");
                return;
            }
            if (relayTarget == null && !IsolatedUnityQa.AllowsEndpoint(trimmedHost))
            {
                CannotStart("This private QA client only connects to 127.0.0.1.");
                return;
            }
            if (SessionBlocked() || RestartPending())
            {
                Reconnect.Cancel();
                return;
            }
            Voice?.SetMicTest(false);
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;

            string knownHostName = "";
            bool plainAddress = ownerLink == null && relayTarget == null;
            if (plainAddress && LanSearch != null &&
                LanSearch.TryGetLiveHost(trimmedHost, port, out LanHost liveDedicated) &&
                !string.IsNullOrWhiteSpace(liveDedicated.HostName))
            {
                knownHostName = liveDedicated.HostName.Trim();
            }
            if (plainAddress && knownHostName.Length == 0 && Bookmarks != null)
            {
                SavedHostEntry[] entries = Bookmarks.Snapshot();
                for (int i = 0; i < entries.Length; i++)
                {
                    SavedHostEntry e = entries[i];
                    if (e == null || e.Transport != JoinTransport.Lan || string.IsNullOrWhiteSpace(e.HostName))
                        continue;
                    if (e.Port != port)
                        continue;
                    bool sameAddr = string.Equals(e.Address, trimmedHost, System.StringComparison.OrdinalIgnoreCase) ||
                        (LanHostList.IsLoopback(trimmedHost) && LanHostList.IsLoopback(e.Address));
                    if (sameAddr)
                    {
                        knownHostName = e.HostName.Trim();
                        break;
                    }
                }
            }

            if (plainAddress)
                LanSearch?.WatchEndpoint(trimmedHost, port);
            var target = relayTarget ?? new JoinTarget(JoinTransport.Lan, trimmedHost, port, LocalPlayerName, knownHostName, isDedicated: true);
            if (!recoveringOwner && !preserveReconnect && AlreadyJoiningDedicated(target)) return;
            if (!preserveReconnect) Reconnect.Cancel();
            bool fastInPlace = recoveringOwner || CanFastReconnectTo(target);
            // Never queue an ordinary retry that outlives the one-use owner link.
            if (ownerLink != null)
            {
                if (recoveringOwner ? !CanRestoreOwnerScene(ownerLink) :
                    GameState.playing || GameState.currentlyLoading || fastInPlace) return;
            }
            else if (!preserveReconnect && RequestWorldJoin(relayTarget != null
                ? (System.Action)(() => JoinTargetDirect(relayTarget))
                : () => StartDedicatedClientSession(host, port, passcode), target)) return;
            if (preserveReconnect && !fastInPlace && GameState.playing && _inHostWorldCopy)
            {
                long ticket = Reconnect.AttemptTicket;
                BeginWorldJoin(() => ConnectReconnectDirect(target, ticket));
                return;
            }

            TeardownSession(fastInPlace ? "start-dedicated-fast-reconnect" : "start-dedicated", saveClientProfile: !recoveringOwner,
                ownerLink: ownerLink);
            if (ownerLink != null)
            {
                if ((recoveringOwner ? !CanRestoreOwnerScene(ownerLink) : _ownerJoin != null) ||
                    EmbeddedHost?.CanInvokeOwnerConnect(ownerLink, Dedicated) != true) return;
                ownerLink.Target = target;
                if (!recoveringOwner) _ownerJoin = ownerLink;
            }
            Mods?.BeginClient();
            _discardDedicatedWorldOnLoadEnd = false;
            _fastReconnectInFlight = fastInPlace;
            _fastReconnectFallbackPending = false;
            if (!fastInPlace)
                InvalidateLoadedHostWorld();
            string resolvedPasscode = ownerLink != null || relayTarget != null || !string.IsNullOrEmpty(passcode) || _retryJoinTarget == null || !_retryJoinTarget.SameHost(target)
                ? (passcode ?? "")
                : _dedicatedPasscode;
            _activeJoinTarget = target;
            _retryJoinTarget = ownerLink == null ? target : null;
            _sessionIsDedicated = true;
            _dedicatedPasscode = ownerLink == null ? resolvedPasscode : "";
            JoinFailure = "";
            ClearNotice();
            _clientProfileSavedOnShutdown = false;
            _clientCoopWorldLoaded = false;

            int coopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
            string avatar = AvatarCatalog.WireSelection(LocalProfileGuid, LocalPlayerName);
            if (Dedicated != null)
            {
                Dedicated.SkipDiskStageForLocalHost = false;
                Dedicated.IsLocalEmbeddedOwner = false;
            }

            if (ownerLink != null &&
                (EmbeddedHost?.CanInvokeOwnerConnect(ownerLink, Dedicated) != true ||
                 target.Address != "127.0.0.1" || target.Port != ownerLink.Port))
                return;
            var client = Dedicated;
            if (client != null) BindDedicatedJoinCallbacks(client, target);
            bool started = client != null &&
#if EMBEDDED_HOST_PREVIEW
                (_privateRelayConsent.TryGetValue(target, out var consent)
                    ? client.StartPrivateRelayDial(consent.Target, consent.Recipient, LocalPlayerName, avatar, coopSlot, resolvedPasscode)
                    : client.Connect(target.Address, target.Port, LocalPlayerName, avatar, coopSlot, resolvedPasscode));
#else
                client.Connect(target.Address, target.Port, LocalPlayerName, avatar, coopSlot, resolvedPasscode);
#endif
            if (!ReferenceEquals(client, Dedicated) || !ReferenceEquals(target, _activeJoinTarget)) return;
            if (started && fastInPlace)
            {
                Dedicated.ArmInPlaceReconnect(_loadedDedicatedWorldId, _loadedDedicatedPlayerId,
                    _loadedDedicatedTemplateSha256, _loadedDedicatedWorldEpoch, _sessionLostRealtime);
            }
            if (!started)
            {
                // Transport startup failures already traversed the terminal
                // callback. Only an absent client has no attempt to report.
                if (Dedicated == null)
                    HandleDedicatedDisconnected("Could not start dedicated client connection.");
                return;
            }
            GameMenuPause.HandOffToSession();
            NoticeFaultedPatchSets();
        }

        public void StartEmbeddedBubbleHostSession(int port, bool enableSteam = false)
        {
            Notice("Run a standalone Dedicated server to host a multiplayer world.");
        }

        public void StartStandaloneBubbleWorldSession(int port, bool enableSteam = false, bool resetExistingWorld = false)
        {
            Notice("Run a standalone Dedicated server to host a multiplayer world.");
        }

        private System.Action _pendingSlotReplacement;
        internal bool HasHostedSlotChoice => _pendingSlotReplacement != null;
        internal const string HostedSlotChoiceText =
            "Resume saves and closes this slot, then loads the hosted world separately.\n" +
            "Replace archives that world. Guest profiles, extra ships and cargo outside this slot will no longer be active.";

        internal void ReplaceHostedSlot()
        {
            var replace = _pendingSlotReplacement;
            if (replace == null || _pendingWorldJoin == null || _menuUI == null || !_menuUI.ConfirmWorldJoin) return;
            _pendingSlotReplacement = null;
            _pendingWorldJoin = null;
            _pendingJoinTarget = null;
            _menuUI.ConfirmWorldJoin = false;
            _menuUI.JoinConfirmationAccepted = false;
            replace();
        }

        public void StopEmbeddedBubbleHostSession()
        {
            DisconnectSession("stop-bubble-host");
        }

        public string SyncEmbeddedBubbleWorldToSave()
        {
            if (EmbeddedHost == null || !EmbeddedHost.IsRunning)
            {
                string err = "Embedded bubble host is not running.";
                Notice(err);
                return err;
            }

            try
            {
                string savedPath = EmbeddedHost.SyncWorldToSave(
                    localClient: (IsInOwnHostedBubbleWorld && GameState.playing && !GameState.currentlyLoading) ? Dedicated : null);
                int extraVessels = EmbeddedHost.LastSyncClonedVesselCount + EmbeddedHost.LastSyncStoredVesselCount;
                string msg = extraVessels > 0
                    ? "Synced vanilla boats & world to save (" + extraVessels + " multi-ship/stored vessel(s) remain in hosted world)"
                    : "Synced bubble world to save: " + savedPath;
                Notice(msg);
                return msg;
            }
            catch (System.Exception e)
            {
                string msg = "Sync failed: " + e.Message;
                Plugin.Logger.LogError("[EmbeddedHost] " + msg);
                Notice(msg);
                return msg;
            }
        }

        public string SaveEmbeddedBubbleWorldCheckpoint()
        {
            if (EmbeddedHost == null || !EmbeddedHost.IsRunning || EmbeddedHost.Host == null)
            {
                string err = "Embedded bubble host is not running.";
                Notice(err);
                return err;
            }

            try
            {
                string msg = EmbeddedHost.Host.ExecuteAdminCommand("save");
                Notice(msg);
                return msg;
            }
            catch (System.Exception e)
            {
                string msg = "Save failed: " + e.Message;
                Plugin.Logger.LogError("[EmbeddedHost] " + msg);
                Notice(msg);
                return msg;
            }
        }

        public void SendDedicatedAdminCommand(WorldAdminSubType subType, string arg = "", string adminToken = "")
        {
            if (!TrySendDedicatedAdminCommand(subType, arg, adminToken))
                Notice("Could not send server admin command.");
        }

        internal bool TrySendDedicatedAdminCommand(WorldAdminSubType subType, string arg, string adminToken)
        {
            if (!IsDedicatedPlaying || !Dedicated.IsConnected) return false;

            string token = adminToken;
            if (string.IsNullOrWhiteSpace(token) && IsBubbleHosting && Dedicated.IsLocalEmbeddedOwner)
                token = EmbeddedHost.AdminToken ?? "";
            return Dedicated.SendAdminCommand(subType, arg, token);
        }

        private void StartDedicatedWorldLoad(int slot, DedicatedClientSession session, JoinTarget target)
        {
            StartCoroutine(LoadDedicatedBootstrapWorld(slot, session, target, session.JoinTicket));
        }

        private IEnumerator LoadDedicatedBootstrapWorld(int slot, DedicatedClientSession session, JoinTarget target, long ticket)
        {
            if (!OwnsDedicatedAttempt(session, target, ticket) || !session.IsCurrentJoin(ticket)) yield break;
            bool preserveOwnWorld = _bubbleStayInOwnWorld || session.SkipDiskStageForLocalHost;
            if (!GameState.playing || GameState.currentlyLoading)
            {
                slot = preserveOwnWorld ? CoopSettingsLogic.ClampSaveSlot(slot) : CoopSettingsLogic.DedicatedCoopSaveSlot;
                if (!_dedicatedSlotSaved)
                {
                    _dedicatedSlotSaved = true;
                    _dedicatedSavedPrevSlot = SaveSlots.currentSlot;
                    _dedicatedSavedTargetSlot = slot;
                    _dedicatedSavedHasSlotFlag = SaveSlots.slotsActive != null && slot >= 0 && slot < SaveSlots.slotsActive.Length;
                    _dedicatedSavedSlotActive = _dedicatedSavedHasSlotFlag && SaveSlots.slotsActive[slot];
                }
                _loadingDedicatedStagedWorld = !preserveOwnWorld && SavePatches.StagedLoadReady;
                SaveSlots.currentSlot = slot;
                if (_dedicatedSavedHasSlotFlag) SaveSlots.slotsActive[slot] = true;
            }

            // The session owns the timeout and terminal result. This coroutine
            // only reports Unity progress for this ticket and never changes
            // retry state or promotes the staged scene.
            bool requested = false;
            while (OwnsDedicatedAttempt(session, target, ticket) && session.IsCurrentJoin(ticket))
            {
                if (GameState.playing && !GameState.currentlyLoading)
                {
                    _loadingDedicatedStagedWorld = false;
                    session.NotifyWorldSceneLoaded(ticket);
                    yield break;
                }
                if (GameState.currentlyLoading)
                    session.NotifyWorldSceneStarted(ticket);
                else if (!requested)
                {
                    requested = TryStartDedicatedScene(slot);
                    if (OwnsDedicatedAttempt(session, target, ticket) && GameState.currentlyLoading)
                        session.NotifyWorldSceneStarted(ticket);
                }
                yield return null;
            }
        }

        private bool TryStartDedicatedScene(int slot)
        {
            var menu = UnityEngine.Object.FindObjectOfType<StartMenu>();
            if (menu == null) return false;
            try
            {
                if (DedicatedStartMenuAnimsField != null && (int)DedicatedStartMenuAnimsField.GetValue(menu) != 0)
                    return false;
                SaveSlots.currentSlot = slot;
                menu.selectedContinue = true;
                if (SaveSlots.slotsActive != null && slot >= 0 && slot < SaveSlots.slotsActive.Length)
                    menu.ButtonClick(slot, 0);
                else if (DedicatedStartMenuLoadMethod != null)
                    DedicatedStartMenuLoadMethod.Invoke(menu, new object[] { 0 });
                else
                    return false;
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogError("[Dedicated] Failed starting bootstrap world load: " + e);
                return true; // Let the same attempt time out; do not spam native load.
            }
        }

        /// <summary>Repeats the attempt that failed, through the same path as the first one.</summary>
        public void RetryJoin()
        {
            if (_discardDedicatedWorldOnLoadEnd || GameState.currentlyLoading)
            {
                Notice("Wait for the last world load to finish closing, then retry.");
                return;
            }
            var target = _retryJoinTarget;
#if EMBEDDED_HOST_PREVIEW
            if (IsPrivateRelayTarget(target))
            {
                // The prompt stores what the player typed for the join that has just failed: this one.
                if (_privateRelayConsent.TryGetValue(target, out var consent)) consent.Passcode = _dedicatedPasscode;
                DisconnectSession("retry");
                TryStartPrivateRelay(target, preserveReconnect: false);
                return;
            }
#endif
            if (target == null || !target.IsDedicated || target.Transport != JoinTransport.Lan) return;
            string dedPass = _dedicatedPasscode;
            DisconnectSession("retry");
            StartDedicatedClientSession(target.Address, target.Port, dedPass);
        }

        /// <summary>Back on the failure screen: the attempt is over and nothing is repeated.</summary>
        public void DismissJoinFailure()
        {
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;
            DisconnectSession("back");
            _retryJoinTarget = null;
            _dedicatedPasscode = "";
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
            if (_leavingWorld || _waitingForOwnSave || _fastReconnectFallbackPending ||
                _discardDedicatedWorldOnLoadEnd || _pendingWorldJoin != null) return true;
            if (!GameState.playing && !GameState.currentlyLoading) return false;
            if (GameState.currentlyLoading)
            {
                Notice("The world is still loading. Join when it has finished.");
                return true;
            }
            if (CanFastReconnectTo(target))
                return false;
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
            _pendingSlotReplacement = null;
            _pendingJoinTarget = null;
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

        private IEnumerator LeaveWorld(System.Action join, MainMenuExitApproval approved = null)
        {
            bool returningToMenu = join == null;
            bool stoppedEmbedded = approved?.Mode == MainMenuExitMode.EmbeddedHost;
            var stoppedClient = stoppedEmbedded ? Dedicated : null;
            long stoppedTicket = stoppedClient?.JoinTicket ?? 0L;
            void DepartureFailed(string message)
            {
                if (!stoppedEmbedded) AbortLeaveWorld(message, returningToMenu);
                else if (OwnsMainMenuExit(approved) && _mainMenuExitCommitted && EmbeddedHost?.RetainsHostedWorld == false &&
                    ReferenceEquals(Dedicated, stoppedClient) && (Dedicated?.JoinTicket ?? 0L) == stoppedTicket)
                    HoldFailedEmbeddedTitle();
            }
            StartMenu previousMenu = UnityEngine.Object.FindObjectOfType<StartMenu>();
            // Never destroy a native save iterator. A stopped Embedded world
            // may only wait for the old scene to leave, not resume it as Solo.
            for (float t = 0f; t < 10f && SaveTransferSync.HostSaveBusy(); t += Time.unscaledDeltaTime)
                yield return null;
            if (approved != null && !CanContinueApprovedMainMenuExit(approved, stoppedEmbedded)) yield break;
            if (SaveTransferSync.HostSaveBusy())
            {
                DepartureFailed("A save is still running. Your world has not been closed.");
                yield break;
            }

            if (approved != null) CommitBoundMainMenuDeparture();

            // Returning to title already confirmed its save. A join that must unload this
            // borrowed scene needs the same guarantee, before stopping the old session.
            if (!returningToMenu && !TryPreserveClassicGuestProfile())
            {
                AbortLeaveWorld("Could not save your character. The join stopped; your current world is still open.", returningToMenu);
                yield break;
            }

            if (!Guarded("Leaving the world", PrepareToLeaveWorld))
            {
                DepartureFailed("Could not safely close this world. Check the game log.");
                yield break;
            }

            object stoppedTitle = null;
            if (stoppedEmbedded)
            {
                if (!TryReloadStoppedEmbeddedTitle(out stoppedTitle)) yield break;
            }
            else if (!Guarded("Returning to the title screen", ReloadGameScenes))
            {
                DepartureFailed("Could not open the main menu. Restart the game.");
                yield break;
            }

            bool title = false;
            yield return WaitForFreshNativeTitle(previousMenu, returningToMenu, ready => title = ready);
            if (stoppedEmbedded && !IsExpectedStoppedEmbeddedTitle(stoppedTitle)) yield break;
            if (!title)
            {
                DepartureFailed("The main menu did not finish loading. Restart the game.");
                yield break;
            }
            if (stoppedEmbedded) FinishStoppedEmbeddedTitle(stoppedTitle);
            _leavingWorld = false;
            _returningToMainMenu = _mainMenuExitCommitted = false;
            _mainMenuNativeSave = null;
            _activeMainMenuExitApproval = null;
            if (approved != null) ForgetSteamJoinRequests();
            Plugin.Logger.LogInfo("[Coop] Back on the title screen");
            ClearNotice();
            if (join != null) Guarded("Join after leaving the world", join);
        }

        private void SaveOwnWorldBeforeJoin(System.Action join)
        {
            if (SaveLoadManager.instance == null || !SaveLoadManager.readyToSave || GameState.inBed != null || GameState.currentShipyard || GameState.recovering)
            {
                CancelWorldJoin();
                Notice("Cannot save this world now. Leave bed/shipyard and try again; your world is unchanged.");
                return;
            }
            string path;
            System.DateTime before;
            long oldLength;
            int prevEmbeddedSaveSeq = SavePatches.EmbeddedFallbackSaveSeq;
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
            StartCoroutine(CompleteOwnSave(path, before, oldLength, prevEmbeddedSaveSeq, join));
        }

        internal static bool ConfirmEmbeddedFallbackSave(string path, int previousSequence, int currentSequence, bool saveFailed)
        {
            // Hosted-only escrow writes and failures never advance the exporter
            // sequence. A pre-existing vanilla slot is then not a completed save.
            if (previousSequence == currentSequence || saveFailed) return false;
            return AtomicSaveFile.LooksLikeValidSaveFile(path);
        }

        private IEnumerator CompleteOwnSave(string path, System.DateTime before, long oldLength, int prevEmbeddedSaveSeq, System.Action join)
        {
            bool written = false;
            try
            {
                written = ConfirmEmbeddedFallbackSave(path, prevEmbeddedSaveSeq, SavePatches.EmbeddedFallbackSaveSeq,
                    SavePatches.CurrentSlotSaveFailed);
                if (!written)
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
            Plugin.Logger.LogInfo("[Coop] Leaving the loaded world");
            // Manual return has already confirmed the appropriate save, and an
            // Embedded host has already stopped through its save-first close.
            TeardownSession("leave-world", saveClientProfile: false);
            _loadedDedicatedWorldCopy = false;
            InvalidateLoadedHostWorld();
            RestoreDedicatedSlotState();
            Notice(_returningToMainMenu ? "Returning to the main menu..." : "Leaving this world to join...");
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
            MouseLook.ToggleMouseLookAndCursor(newState: false);
            MouseLook.ToggleMouseLook(newState: false);
            GameState.inCursorMenu = true;
            BoatCamera.on = false;
            // Left set, the autosave of the new scene would write the title screen over the current slot:
            // its timer starts at zero and only this flag holds it back when the game starts.
            SaveLoadManager.readyToSave = false;
            // SaveSlots.Awake rebuilds its array but only increments this static counter.
            SaveSlots.activeSlotsCount = 0;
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
            _loadedDedicatedWorldCopy = false;
            _loadedHostWorldProfileSlot = -1;
            _loadingDedicatedStagedWorld = false;
            _discardDedicatedWorldOnLoadEnd = _expectedStoppedEmbeddedTitle != null;
            Dedicated?.Bootstrap?.ClearStagedLoadFile();
            RestoreDedicatedSlotState();
            SaveTransfer?.RestoreGuestSlot();
            _dedicatedSlotSaved = false;
            _fastReconnectInFlight = false;
            _fastReconnectFallbackPending = false;
            _fastReconnectFallbackAt = -1f;
            _fastReconnectFallbackTarget = null;
            _fastReconnectFallbackAuto = false;
            InvalidateLoadedHostWorld();
            Items?.ResetLoadedWorldBaseline();
            HouseOwnershipSync.Clear(resetScene: true);
            DynamicBoatCloneManager.ClearStockRigs();
            _menuUI?.WorldLeft();
            NotifyWorldChanging();
            Dice.WorldChanging();
            Teleport?.Clear();
            ItemCatch?.Clear();
            Knockdown.Clear();
            Sit?.Clear();
            WorldAudioOcclusion.Clear();
            // With playing cleared, the old scene's island loaders would start loading their islands
            // in this frame's LateUpdate and be destroyed before counting those loads off, leaving
            // GameState.loadingScenes above zero for good. The game's recovery (passed out, the
            // Recover button) waits for it to reach zero and would wait for ever.
            foreach (var island in UnityEngine.Object.FindObjectsOfType<IslandHorizon>()) island.enabled = false;
            // Scene 0 is the game's own first scene; it loads the sea, the title screen comes with it.
            SceneManager.sceneLoaded -= ResetNativeBootSceneState;
            SceneManager.sceneLoaded += ResetNativeBootSceneState;
            try { SceneManager.LoadScene(0); }
            catch
            {
                SceneManager.sceneLoaded -= ResetNativeBootSceneState;
                throw;
            }
        }

        private static void ResetNativeBootTransients()
        {
            GameState.hasReadManual = GameState.droppedManual = false;
            GameState.justStarted2 = false;
            GameState.rainIntensity = 0f;
            GameState.playerGroundedDuration = 0f;
            // A cold boot starts at zero; Continue sets the native far-distance sentinel later.
            GameState.distanceToLand = 0f;

            // This flag first appears in Sailwind 1.0.4. No field reference on the 1.0.3 path.
            var wakeFlag = typeof(GameState).GetField("justGotOutOfBed",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (wakeFlag?.FieldType == typeof(bool))
                wakeFlag.SetValue(null, false);
        }

        private static void ResetNativeBootSceneState(Scene scene, LoadSceneMode mode)
        {
            if (scene.buildIndex != 0 || mode != LoadSceneMode.Single) return;
            SceneManager.sceneLoaded -= ResetNativeBootSceneState;
            // Do this after old scene behaviours have stopped, before LoadingScene.Start
            // creates the next ocean.
            // New Game skips LoadGame. Detach the old dictionary without mutating
            // any references held by the completed save or the departed session.
            GameState.day = 0;
            GameState.playerKnownPrices = null;
            GameState.modData = new System.Collections.Generic.Dictionary<string, string>();
            ResetNativeBootTransients();
            PlayerNeeds.alcohol = 0f;
            WeatherStorms.totemAttraction = 0f;
            PlayerEmbarkDisembarkTrigger.embarked = false;
            PlayerEmbarkDisembarkTrigger.timeSinceEmbark = 0f;
            CargoStorageUI.loadingCargoMode = false;
            FloatingOriginManager.rigidbodySafetyMonitors?.RemoveAll(monitor => monitor == null);

            // IslandHorizon lazily allocates this native table. Drop destroyed
            // transforms, not any live islands that a mod carries across scenes.
            var islands = Refs.islands;
            if (islands != null)
            {
                bool hasLiveIsland = false;
                for (int i = 0; i < islands.Length; i++)
                {
                    if (islands[i] != null) hasLiveIsland = true;
                    else islands[i] = null;
                }
                if (!hasLiveIsland) Refs.islands = null;
            }

            try
            {
                var currency = typeof(CurrencySwitchButton);
                AccessTools.Field(currency, "switching")?.SetValue(null, false);
                AccessTools.Field(currency, "currentAnimTime")?.SetValue(null, 0f);
                AccessTools.Field(currency, "zoomed")?.SetValue(null, false);
            }
            catch (System.Exception e) { Plugin.Logger.LogWarning("[Coop] Currency animation state not reset: " + e.Message); }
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
            if (OwnerReconnectActive)
            {
                HostActions.TryCancelOwnerReconnectForStop();
                return;
            }
            if (reason != "retry")
            {
                Reconnect.Cancel();
                NeedsPasscodePrompt = false;
                PasscodePromptWrongAttempt = false;
                _dedicatedPasscode = "";
            }
            _fastReconnectFallbackPending = false;
            _fastReconnectFallbackAt = -1f;
            _fastReconnectFallbackTarget = null;
            _fastReconnectFallbackAuto = false;
            _activeJoinTarget = null;
            JoinFailure = "";
            Plugin.Logger.LogInfo("[Coop] Disconnect via UI: " + reason);
            TeardownSession("disconnect:" + reason, saveClientProfile: true);
        }

        private void ResetClientSession()
        {
            Net?.StopTransport();
            BoatGenerationBook.Session.Clear();
            SessionRegistry.Clear();
            SessionClock.Reset();
        }

        private void TeardownSession(string reason, bool saveClientProfile, bool preserveDedicatedFailure = false,
            EmbeddedHostController.OwnerLink ownerLink = null, bool preserveLocalHost = false)
        {
            if (!preserveLocalHost && ownerLink == null && _ownerJoin != null)
                ForgetOwnerJoin(_ownerJoin);
            bool dedicatedNativeLoad = _dedicatedSlotSaved || _loadingDedicatedStagedWorld ||
                (_sessionIsDedicated && GameState.currentlyLoading);
            bool unfinishedDedicatedScene = _sessionIsDedicated && !_clientCoopWorldLoaded &&
                !_bubbleStayInOwnWorld && dedicatedNativeLoad;
            CoopKeybinds.CancelCapture(playSound: false);
            if (saveClientProfile && !IsInOwnHostedBubbleWorld)
                SaveClientProfileBeforeStop(reason);
            _bubbleStayInOwnWorld = false;
            if (_clientCoopWorldLoaded && _inHostWorldCopy)
                MarkHostWorldDisconnected();
            _clientCoopWorldLoaded = false;
            NotifyWorldChanging();
            bool destroying = string.Equals(reason, "destroy", System.StringComparison.Ordinal);
            bool preserveDedicatedLoadedWorld = !destroying && !_leavingWorld && GameState.playing && !GameState.currentlyLoading &&
                _inHostWorldCopy && !string.IsNullOrEmpty(_loadedDedicatedWorldId) &&
                (string.Equals(reason, "dedicated-disconnected", System.StringComparison.Ordinal) ||
                 string.Equals(reason, "start-dedicated-fast-reconnect", System.StringComparison.Ordinal) ||
                 (reason != null && reason.StartsWith("disconnect:", System.StringComparison.Ordinal)));
            _fastReconnectInFlight = false;
            _sessionJoinTarget = null;
            _sessionIsDedicated = false;
            if (!destroying && !preserveDedicatedLoadedWorld &&
                (unfinishedDedicatedScene || (dedicatedNativeLoad && !GameState.playing)))
                _discardDedicatedWorldOnLoadEnd = true;
            _transferFailedAt = -1f;
            SaveTransfer?.Reset();
            Voice?.StopSession();
            _linkHealth.Reset();
            _linkPeerLabel = "";
            Mods?.Reset();
            // HelloExtAck still mirrors effective features for older gameplay consumers.
            if (Net != null) Net.HostModFeatures = ModFeatures.None;
            Pause?.Clear();
            // An in-flight StreamSaveToClient is now pointless (its peer is going away) and must not
            // leave the queue slot held for the next session.
            _sessionGen++;
            ResetJoinStreaming();
            bool keepFailedState = preserveDedicatedFailure && Dedicated != null && Dedicated.State == DedicatedClientState.Failed;
#if EMBEDDED_HOST_PREVIEW
            // Only the teardown between a lost connection and its next attempt keeps the lost Relay route.
            bool reconnecting = string.Equals(reason, "dedicated-disconnected", System.StringComparison.Ordinal) ||
                reason?.StartsWith("start-dedicated", System.StringComparison.Ordinal) == true;
            if (!reconnecting || Dedicated?.StopKeepingPrivateRelayLoss(reason, keepFailedState, preserveDedicatedLoadedWorld) != true)
#endif
            Dedicated?.Stop(reason, failed: keepFailedState, preserveHouseScene: preserveDedicatedLoadedWorld);
            if (Dedicated != null)
            {
                Dedicated.SkipDiskStageForLocalHost = false;
                Dedicated.IsLocalEmbeddedOwner = false;
            }
            if (!GameState.currentlyLoading)
            {
                _loadingDedicatedStagedWorld = false;
                Dedicated?.Bootstrap?.ClearStagedLoadFile();
            }
            if (!preserveLocalHost)
            {
                if (ownerLink == null)
                    EmbeddedHost?.Stop();
                else if (EmbeddedHost?.TryHoldOwnerDuringReset(ownerLink, Dedicated) != true &&
                    !OwnerReconnectActive)
                    EmbeddedHost?.TryCancelOwnerPreparation(ownerLink.Owner);
            }
            if (!GameState.playing && !GameState.currentlyLoading)
                RestoreDedicatedSlotState();
            ResetClientSession();
            SailwindCoop.ModApi.ModApiRuntime.OnSessionTeardown(reason);
            bool wasRecovering = GameState.recovering;
            RecoveryPatches.Cancel();
            if (wasRecovering)
                RecoveryPatches.CleanupAbortedRecoveryState(!destroying && !_leavingWorld);
            Teleport?.Clear();
            _debugPanel?.ClearPendingAdminTeleport();
            Dice?.Clear();
            ItemCatch?.Clear();
            Knockdown?.Clear();
            Sit?.Clear();
            PlayerSounds?.Clear();
            _emoteWheel?.Cancel();
            _notifications?.Clear();
            Shipyard?.Clear();
            Missions?.Clear();
            Wallet?.Clear();
            Markets?.Clear();
            FinancedCargo?.Clear();
            Offices?.Clear();
            EconomyOverhaulCompat.ClearTraderVisuals();
            CrewMusic.Clear();
            CargoTradeCapture.Reset();
            HooksHangMoreCompat.Reset();
            SailDamageCompat.Reset();
            FurstMateCompat.Reset();
            PostalExpansionCompat.Reset();
            BetterTablesCompat.Reset();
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
            RadioCompat.Reset();
            CustomPaintingsCompat.Reset();
            NewBeginningsCompat.Reset();
            Sleep?.Clear();
            OriginCatchUp.ForgetHostOffset();
            Shop?.Clear();
            Forage?.Clear();
            Belts?.Clear();
            WindTotem?.Clear();
            HouseDoors?.Clear();
            WorldAudioOcclusion.Clear();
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
            Authority?.Reset();
            CrestWater?.Clear();
            NpcBoats?.Clear();
            Teleport?.Clear();
            Players?.Clear();
            Boats?.Clear();
            if (!preserveDedicatedLoadedWorld && !(_discardDedicatedWorldOnLoadEnd && GameState.currentlyLoading))
                DynamicBoatCloneManager.ClearAllClones();
            BoatAuthority.Instance?.Clear();
            _rosterTimer = 0f;
            _clientProfileRevision++;
            if (!destroying && !_leavingWorld) GameMenuPause.ReturnToSolo();
        }
    }
}
