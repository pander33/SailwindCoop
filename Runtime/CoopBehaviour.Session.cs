using System.Collections;
using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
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
            if (TickFailedNativeBootstrapLoad()) return;
            if (_fastReconnectFallbackPending)
            {
                ExecuteFastReconnectFallback();
                return;
            }
            bool waitingSpawn = _sessionIsDedicated && Dedicated != null && Dedicated.State == DedicatedClientState.WaitingSpawnSelection;
            if (waitingSpawn && !_autoOpenedSpawnMenu)
            {
                _autoOpenedSpawnMenu = true;
                _clientProfileRevision++;
                RequestNativeJoinPresentation();
            }
            else if (!waitingSpawn)
            {
                _autoOpenedSpawnMenu = false;
            }

            if (_discardDedicatedWorldOnLoadEnd && _activeJoinTarget == null && !IsDedicatedActive && !GameState.currentlyLoading)
            {
                if (_expectedBorrowedTitle != null || _mainMenuExitCommitted || LocalSaveState.HostSaveBusy()) return;
                var prior = UnityEngine.Object.FindObjectOfType<StartMenu>();
                bool atTitle = !_inHostWorldCopy && !_loadedDedicatedWorldCopy && GameMenuUI.IsNativeTitleReady(prior);
                object expected = BeginBorrowedTitleReturn();
                if (atTitle)
                {
                    if (TryRunBorrowedTitleReload(expected, () =>
                    {
                        DynamicBoatCloneManager.ClearAllClones();
                        Dedicated?.Bootstrap?.ClearStagedLoadFile();
                        RestoreDedicatedSlotState();
                        _loadingDedicatedStagedWorld = false;
                    })) FinishBorrowedTitle(expected);
                }
                else if (TryRunBorrowedTitleReload(expected, ReloadDiscardedBorrowedScene) &&
                    !Guarded("Waiting for the title screen", () => StartCoroutine(FinishDeferredBorrowedTitle(prior, expected))) &&
                    IsExpectedBorrowedTitle(expected))
                    HoldFailedBorrowedTitle();
                return;
            }

            if (Reconnect?.Active == true && !IsDedicatedActive && !_leavingWorld && !_waitingForOwnSave &&
                !_fastReconnectFallbackPending && !_discardDedicatedWorldOnLoadEnd &&
                _pendingWorldJoin == null && !GameState.currentlyLoading &&
                !GameState.recovering && GameState.currentShipyard == null)
            {
                if (GameState.playing && !_inHostWorldCopy)
                    Reconnect.Cancel();
                else if (Reconnect.Tick(Time.unscaledTime, out JoinTarget reconnectTarget))
                    StartReconnectAttempt(reconnectTarget, Reconnect.AttemptTicket);
            }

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

        private void ReloadDiscardedBorrowedScene()
        {
            DynamicBoatCloneManager.ClearAllClones();
            ReloadGameScenes();
        }

        private float _nextWatchedRefreshAt;
        public bool NeedsPasscodePrompt { get; private set; }
        public bool PasscodePromptWrongAttempt { get; private set; }

        // The key a known server presented instead of the remembered one, until the player decides.
        private byte[] _changedServerKey;
        public bool NeedsServerKeyPrompt => _changedServerKey != null;

        private void ClearJoinPrompts()
        {
            NeedsPasscodePrompt = false;
            PasscodePromptWrongAttempt = false;
            _changedServerKey = null;
        }

        private static KnownServerStore KnownServers => new KnownServerStore(System.IO.Path.Combine(
            CoopPaths.ProfileRoot, "SailwindCoop",
            LocalInstanceSlot.FormatSlotFileName(KnownServerStore.FileName, LocalInstanceSlot.CurrentSlot)));

        private bool CheckServerKey(byte[] key)
        {
            var known = KnownServerResult.NotTracked;
            // An unreadable list cannot tell a known server from an impostor: stop before the passcode is sent.
            if (!Guarded("Reading the known server keys", () => known = KnownServers.Check(KnownServerStore.TargetFor(_activeJoinTarget), key))) return false;
            if (known != KnownServerResult.Changed) return true;
            _changedServerKey = key;
            return false;
        }

        private void RememberServerKey(JoinTarget joined) => Guarded("Recording the server key", () =>
        {
            string target = KnownServerStore.TargetFor(joined);
            byte[] key = Dedicated.ServerPublicKey;
            if (key != null && KnownServers.Check(target, key) == KnownServerResult.New) KnownServers.Trust(target, key);
        });

        public void TrustServerKeyAndRetry()
        {
            byte[] key = _changedServerKey;
            if (key == null) return;
            ClearJoinPrompts();
            // Without the saved key a retry would only ask the same question again.
            if (!Guarded("Recording the server key", () => KnownServers.Trust(KnownServerStore.TargetFor(_retryJoinTarget), key)))
            {
                JoinFailure = "Could not save the new server key to known_servers.txt. Check that the file can be written.";
                return;
            }
            JoinFailure = "";
            ClearNotice();
            RetryJoin();
        }

        private void RefreshWatchedServerEndpoints(float now)
        {
            if (now < _nextWatchedRefreshAt) return;
            _nextWatchedRefreshAt = now + 2.5f;

            PublicServerList.StartIfEnabled(Plugin.Cfg.PublicServers.Value, text => Plugin.Logger.LogInfo(text));
            if (Plugin.Cfg.PublicServers.Value)
            {
                foreach (JoinTarget server in PublicServerList.Servers)
                    LanSearch.WatchEndpoint(server.Address, server.Port);
            }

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
            ClearJoinPrompts();
            _dedicatedPasscode = passcode ?? "";
            JoinFailure = "";
            ClearNotice();
            RetryJoin();
        }

        private string ResolveHostDisplayName(JoinTarget target)
        {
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
            if (LocalInstanceSlot.ReadActiveOwnerLease()?.Slot != 0) return;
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
            if (LocalInstanceSlot.ReadActiveOwnerLease() == null)
            {
                Notice(LocalInstanceSlot.ProfileUnavailable);
                return true;
            }
            if (!BetterFishingCompat.TryPrepareCoop(out string betterFishingError))
            { Notice(betterFishingError); return true; }
            if (!RadRefinementsCompat.TryPrepareCoop(out string radError))
            { Notice(radError); return true; }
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
            RequestNativeJoinPresentation();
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

        internal void NotifyWorldChanging()
        {
            GameState.modData?.Remove(LocalSaveState.LiveHostSessionModKey);
        }

        private void MarkHostWorldDisconnected()
        {
            if (_inHostWorldCopy && !_hasSessionLostRealtime &&
                !string.IsNullOrEmpty(_loadedDedicatedWorldId))
            {
                _sessionLostRealtime = Time.realtimeSinceStartup;
                _hasSessionLostRealtime = true;
            }
        }

        internal void InvalidateLoadedHostWorld()
        {
            // A rejected resume invalidates network identity, not ownership of the live character.
            _loadedDedicatedTarget = null;
            _loadedDedicatedWorldId = "";
            _loadedDedicatedWorldEpoch = 0UL;
            _loadedDedicatedTemplateSha256 = "";
            _loadedDedicatedPlayerId = System.Guid.Empty;
            _hasSessionLostRealtime = false;
        }

        internal string CoopConfigSubDir => System.IO.Path.Combine(CoopPaths.ProfileRoot, "SailwindCoop");

        public bool CanManageClientProfile =>
            !IsDedicatedActive && !IsBubbleHosting && !LocalInstanceSlot.ActiveResetRequiresRecovery &&
            !_leavingWorld && !_waitingForOwnSave &&
            !GameState.currentlyLoading && !HasPendingWorldJoin &&
            !_fastReconnectFallbackPending;

        internal string DefaultNauticalPlayerName
            => CoopSettingsLogic.DefaultNauticalPlayerName(LocalProfileGuid);

        internal bool IsConfigPlayerNameUntouched()
            => LocalInstanceSlot.CurrentSlot <= 0 &&
               (_slot0NameEdited || string.IsNullOrWhiteSpace(LocalInstanceSlot.StartupNameOverride)) &&
               CoopSettingsLogic.IsDefaultPlayerNamePlaceholder(Plugin.Cfg?.PlayerName?.Value);

        internal bool IsUntouchedDefaultPlayerName(string name)
            => IsConfigPlayerNameUntouched() &&
               (CoopSettingsLogic.IsDefaultPlayerNamePlaceholder(name) ||
                string.Equals(name, DefaultNauticalPlayerName, System.StringComparison.Ordinal));

        internal string ResolveCurrentSlotPlayerName()
        {
            int slot = LocalInstanceSlot.CurrentSlot;
            string slot0Base = Plugin.Cfg?.PlayerName?.Value ?? "Player";
            if (slot <= 0)
            {
                if (!_slot0NameEdited && !string.IsNullOrWhiteSpace(LocalInstanceSlot.StartupNameOverride))
                    return CoopSettingsLogic.SanitizePlayerName(LocalInstanceSlot.StartupNameOverride);
                string sanitized = CoopSettingsLogic.SanitizePlayerName(slot0Base);
                if (string.Equals(sanitized, "Player", System.StringComparison.Ordinal))
                    return DefaultNauticalPlayerName;
                return sanitized;
            }
            return CoopSettingsLogic.SanitizePlayerName(
                LocalInstanceSlot.ReadSlotPlayerName(CoopConfigSubDir, slot, slot0Base));
        }

        internal void PersistCurrentSlotPlayerName(string sanitizedName)
        {
            string clean = CoopSettingsLogic.SanitizePlayerName(sanitizedName);
            LocalInstanceSlot.WithActiveLease(slot =>
            {
                if (slot == 0)
                {
                    _slot0NameEdited = true;
                    if (Plugin.Cfg?.PlayerName != null)
                        Plugin.Cfg.PlayerName.Value = clean;
                }
                else LocalInstanceSlot.WriteSlotPlayerName(CoopConfigSubDir, slot, clean);
                return true;
            });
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

        // A profile selects a local identity, not ownership of a departed WorldServer character.
        // Flush the old slot's avatar preferences before its lease changes.
        private bool TryChangeClientProfile(ClientProfileSelection.SelectSlot select, string label, out string message)
        {
            if (!ClientProfileSelection.TryChangeSelection(CanManageClientProfile,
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
            Reconnect.Cancel();
            InvalidateLoadedHostWorld();
            JoinFailure = "";
            ClearJoinPrompts();
            _retryJoinTarget = null;
            _dedicatedPasscode = "";
            if (_avatarUI != null && _avatarUI.Visible)
                _avatarUI.Close();
            Dedicated?.InvalidateIdentity();
            CoopProfile.ResetInMemoryState();
            LocalProfileGuid = CoopIdentity.Load(CoopConfigSubDir).ToString("N");
            LocalPlayerName = ResolveCurrentSlotPlayerName();
            AvatarCatalog.ReloadForCurrentSlot();
            _menuUI?.SyncPlayerName(LocalPlayerName);
            _clientProfileRevision++;
            Players?.OnLocalSelectionChanged();
        }

        private bool CanFastReconnectTo(JoinTarget target)
        {
            if (AdminFreeBodyNeedsColdScene || target == null || _sessionIsDedicated || IsDedicatedActive || IsBubbleHosting)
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
                return FastReconnectPolicy.IsOfflineWindowOpen(elapsedOfflineSec);
            }
            return false;
        }

        private void HandleDedicatedInPlaceReconnectCompleted(DedicatedClientSession ded)
        {
            _inHostWorldCopy = true;
            _loadedDedicatedWorldCopy = !IsInOwnHostedBubbleWorld;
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
            FinishNativeJoinPresentation();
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
                            placeRot: WorldPortCatalog.NormalizeOrIdentity(grant.PoseRot),
                            notifyNetwork: false);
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
            _fastReconnectFallbackPending = true;
        }

        private void ExecuteFastReconnectFallback()
        {
            JoinTarget target = _fastReconnectFallbackTarget ?? _activeJoinTarget ?? _retryJoinTarget;
            bool wasAuto = _fastReconnectFallbackAuto;
            _fastReconnectFallbackPending = false;
            _fastReconnectFallbackTarget = null;
            _fastReconnectFallbackAuto = false;
            _fastReconnectInFlight = false;
            _activeJoinTarget = null;
            InvalidateLoadedHostWorld();
            TeardownSession("fast-reconnect-fallback");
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
            Notice("Run a standalone Dedicated server to host an Open World.");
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
#if EMBEDDED_HOST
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
            ClearNativeJoinPresentation();
            if (!Reconnect.Active && _activeJoinTarget == null && !_fastReconnectFallbackPending) return;
            Reconnect.Cancel();
            if (_activeJoinTarget != null || _fastReconnectFallbackPending) DisconnectSession("reconnect-cancelled");
            else ClearNotice();
        }

        private void StartReconnectAttempt(JoinTarget target, long ticket)
        {
            if (!Reconnect.IsCurrentAttempt(ticket)) return;
            bool reachable = target != null && target.IsDedicated && target.Transport == JoinTransport.Lan;
#if EMBEDDED_HOST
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
#if EMBEDDED_HOST
            if (TryStartPrivateRelay(target, preserveReconnect: true)) return;
#endif
            if (!target.IsDedicated || target.Transport != JoinTransport.Lan) { Reconnect.Cancel(); return; }
            StartDedicatedClientSessionCore(target.Address, target.Port, _dedicatedPasscode, preserveReconnect: true);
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

        private bool ReportFailedReconnectAttempt()
        {
            if (!Reconnect.OnAttemptFailed(Time.unscaledTime)) return false;
            JoinFailure = "";
            Notice("Reconnect attempt " + Reconnect.Attempt + "/" + Reconnect.MaxAttempts + " failed. Retrying...");
            RequestNativeJoinPresentation();
            return true;
        }

        private void FailJoinAttempt(string reason)
        {
            _activeJoinTarget = null;
            TeardownSession("join-failed");
            if (ReportFailedReconnectAttempt()) return;
            Reconnect.Cancel();
            JoinFailure = reason;
            RequestNativeJoinPresentation();
        }

        private void ForgetJoinAttempt()
        {
            _activeJoinTarget = null;
            _retryJoinTarget = null;
            _sessionIsDedicated = false;
            ClearJoinPrompts();
            _dedicatedPasscode = "";
            JoinFailure = "";
        }

        // A Steam invite carries the public UDP endpoint; Steam only supplies an optional persona.
        private void PrepareSteamRequest()
        {
            if (!SteamLink.Ready) return;
            string persona = SteamLink.MyName;
            if (IsUntouchedDefaultPlayerName(LocalPlayerName) && !string.IsNullOrWhiteSpace(persona))
            {
                LocalPlayerName = CoopSettingsLogic.SanitizePlayerName(persona);
                _menuUI?.SyncPlayerName(LocalPlayerName);
            }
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

        private bool BlocksDedicatedSteamJoinWhileHosting => _ownerJoin != null || IsBubbleHosting;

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
                    Notice("You are hosting. Stop the session in Co-op before joining a dedicated server through Steam.");
                    return;
                }
                if ((GameState.playing && !GameState.currentlyLoading && !_leavingWorld) || UnityEngine.Object.FindObjectOfType<StartMenu>() != null)
                {
                    _steamDedicatedTarget = default(JoinLinkTarget);
                    Plugin.Logger.LogInfo("[Coop] Joining dedicated server " + ded.Host + ":" + ded.Port + " on a request from Steam");
                    PrepareSteamRequest();
                    StartDedicatedClientSession(ded.Host, ded.Port);
                    RequestNativeJoinPresentation();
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
                if (!Dedicated.Bootstrap.CommitStagedLoadFile())
                {
                    HandleDedicatedDisconnected("Could not save the co-op world. Check the client profile and disk access.");
                    return;
                }
                _inHostWorldCopy = true;
                _loadedDedicatedWorldCopy = !IsInOwnHostedBubbleWorld;
            }
            else
                Dedicated.Bootstrap.ClearStagedLoadFile();

            _clientCoopWorldLoaded = true;
            JoinTarget joinedDed = _activeJoinTarget;
            _activeJoinTarget = null;
            _retryJoinTarget = null;
            _sessionJoinTarget = joinedDed;
            RememberServerKey(joinedDed);
            _fastReconnectInFlight = false;
            if (_loadedDedicatedWorldCopy && !_bubbleStayInOwnWorld && !Dedicated.SkipDiskStageForLocalHost)
                Guarded("Reconciling Economy Overhaul after catch-up", EconomyOverhaulCompat.OnGuestWorldLoaded);
            Guarded("Holding unowned boats after catch-up", () => ShowroomBoatGuard.HoldAfterJoin(this));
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
            FinishNativeJoinPresentation();
            if (_menuUI != null) _menuUI.Visible = false;
            // The one-use port must never become a bookmark or reconnect target.
            if (IsOwnerTarget(joinedDed))
            {
                _loadedDedicatedTarget = null;
                _dedicatedPasscode = "";
                if (!recoveredOwner) PublishLocalGuestsAfterOwnerScene(_ownerJoin);
                return;
            }
#if EMBEDDED_HOST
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
                MarkHostWorldDisconnected();
                _clientCoopWorldLoaded = false;
            }
            _activeJoinTarget = null;
            if (incompleteColdScene) _discardDedicatedWorldOnLoadEnd = true;
            TeardownSession("dedicated-disconnected", preserveDedicatedFailure: !localOwner);
            if (!GameState.playing && !GameState.currentlyLoading)
                RestoreDedicatedSlotState();
            bool wasRejected = Dedicated != null && Dedicated.LastRejectReason != RejectReason.None;
            string msg = !string.IsNullOrEmpty(reason) ? reason : "Disconnected from dedicated server.";
            string disconnectReason = Dedicated?.LastDisconnectReason ?? "";
            // A retry would meet the same key or the same open server.
            if (wasRejected || Dedicated?.SecureLoginFailed == true || !string.IsNullOrEmpty(disconnectReason) ||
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
                RequestNativeJoinPresentation();
                return;
            }
            else if (_retryJoinTarget != null &&
                     AutoReconnectController.ShouldJoinAgain(Dedicated?.WorldChangedDuringJoin == true, hadActiveAttempt, localOwner))
            {
                Reconnect.Arm(_retryJoinTarget, AutoReconnectController.FreshJoinAttempts, 1f, Time.unscaledTime, AutoReconnectController.WorldChanged);
                JoinFailure = "";
                Notice(AutoReconnectController.WorldChanged + _retryJoinTarget.Label);
                RequestNativeJoinPresentation();
                return;
            }
            if (NeedsServerKeyPrompt)
            {
                JoinFailure = "";
                ClearNotice();
                RequestNativeJoinPresentation();
                return;
            }
            if (wasRejected && Dedicated != null && Dedicated.LastRejectReason == RejectReason.SessionLocked &&
                msg.IndexOf("passcode", System.StringComparison.OrdinalIgnoreCase) >= 0 && _retryJoinTarget != null)
            {
                NeedsPasscodePrompt = true;
                PasscodePromptWrongAttempt = !string.IsNullOrEmpty(_dedicatedPasscode);
                JoinFailure = "";
                ClearNotice();
                RequestNativeJoinPresentation();
                return;
            }
            if (hadActiveAttempt || !wasInWorld)
                JoinFailure = msg;
            Notice(msg);
            RequestNativeJoinPresentation();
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
                RequestNativeJoinPresentation();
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
            ClearJoinPrompts();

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

            TeardownSession(fastInPlace ? "start-dedicated-fast-reconnect" : "start-dedicated",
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
#if EMBEDDED_HOST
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
            RequestNativeJoinPresentation();
            GameMenuPause.HandOffToSession();
            NoticeFaultedPatchSets();
        }

        public void StartEmbeddedBubbleHostSession(int port, bool enableSteam = false)
        {
            Notice("Run a standalone Dedicated server to host an Open World.");
        }

        public void StartStandaloneBubbleWorldSession(int port, bool enableSteam = false, bool resetExistingWorld = false)
        {
            Notice("Run a standalone Dedicated server to host an Open World.");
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

            if (WorldPauseCommand.TryGetArgument(subType, arg, out string pauseArg))
                return TryRunWorldPause(pauseArg, adminToken);

            string token = adminToken;
            if (string.IsNullOrWhiteSpace(token) && IsBubbleHosting && Dedicated.IsLocalEmbeddedOwner)
                token = EmbeddedHost.AdminToken ?? "";
            return Dedicated.SendAdminCommand(subType, arg, token);
        }

        private bool TryRunWorldPause(string arg, string operatorToken)
        {
            var session = Dedicated;
            if (!HasLivePauseWorld || !GameState.playing || GameState.currentlyLoading || session.AdminReplies.CommandPending)
                return false;
            if (IsCanonicalPauseOwner)
            {
                long ticket = session.JoinTicket;
                string result = WorldPauseCommand.Usage;
                if (WorldPauseCommand.TryGetIntent(arg, out bool? paused))
                {
                    if (!HostActions.TrySetWorldPaused(paused, out bool actual)) return false;
                    result = "Paused=" + actual;
                }
                // Owner control can synchronously publish world events. Do not attach this
                // result to a new join, or retry it against a different server.
                if (ReferenceEquals(Dedicated, session) && session.JoinTicket == ticket && IsCanonicalPauseOwner)
                    session.RecordCanonicalPauseReply(result);
                return true;
            }

            // In particular a raw local-owner flag cannot forward a co-resident host credential.
            // The server verifies both its own roster and any explicitly supplied operator token.
            if (session.LatestCrewRoster?.ViewerIsAdmin != true && string.IsNullOrWhiteSpace(operatorToken))
                return false;
            return session.SendAdminCommand(WorldAdminSubType.PauseToggle, arg, operatorToken);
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
            float prefabDeadline = Time.realtimeSinceStartup + PrefabWaitSeconds;
            int? waitingFor = null;
            while (OwnsDedicatedAttempt(session, target, ticket) && session.IsCurrentJoin(ticket))
            {
                if (HasNativeBootstrapFailure(session, ticket)) yield break;
                if (GameState.playing && !GameState.currentlyLoading)
                {
                    _observedNativeBootstrapLoad = null;
                    _loadingDedicatedStagedWorld = false;
                    session.NotifyWorldSceneLoaded(ticket);
                    yield break;
                }
                if (GameState.currentlyLoading)
                    session.NotifyWorldSceneStarted(ticket);
                else if (!requested)
                {
                    // Viking Horn and MusicMod register asynchronously. An empty
                    // directory slot aborts the native LoadGame coroutine permanently.
                    if (!preserveOwnWorld && MissingStagedPrefab(session.Bootstrap) is int missing)
                    {
                        if (waitingFor != missing)
                            Plugin.Logger.LogInfo("[Dedicated] Waiting for item prefab #" + missing);
                        waitingFor = missing;
                        if (Time.realtimeSinceStartup >= prefabDeadline)
                        {
                            session.MissingScenePrefab(ticket, missing);
                            yield break;
                        }
                        yield return null;
                        continue;
                    }
                    requested = TryStartDedicatedScene(slot);
                    if (OwnsDedicatedAttempt(session, target, ticket) && GameState.currentlyLoading)
                        session.NotifyWorldSceneStarted(ticket);
                }
                yield return null;
            }
        }

        // The session ends an unstarted load after SceneStartSeconds with a general message.
        // Stop earlier, so the player learns which item is missing.
        private const float PrefabWaitSeconds = (float)ScopedJoinTiming.SceneStartSeconds - 3f;

        private static int? MissingStagedPrefab(ClientBootstrapSynthesizer bootstrap)
        {
            if (bootstrap == null || bootstrap.StagedPrefabIndices.Count == 0) return null;
            var directory = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            foreach (int slot in bootstrap.StagedPrefabIndices)
                if (directory == null || (uint)slot >= (uint)directory.Length || directory[slot] == null)
                    return slot;
            return null;
        }

        private sealed class NativeBootstrapLoadAttempt
        {
            internal StartMenu Menu;
            internal DedicatedClientSession Session;
            internal JoinTarget Target;
            internal long Ticket;
            internal System.Exception Failure;
        }

        private NativeBootstrapLoadAttempt _armedNativeBootstrapLoad, _observedNativeBootstrapLoad;

        internal IEnumerator ObserveDedicatedNativeLoad(StartMenu menu, IEnumerator native)
        {
            var pending = _armedNativeBootstrapLoad;
            if (pending == null || !ReferenceEquals(menu, pending.Menu) ||
                !_loadingDedicatedStagedWorld ||
                !OwnsDedicatedAttempt(pending.Session, pending.Target, pending.Ticket) ||
                !pending.Session.IsCurrentJoin(pending.Ticket))
                return native;
            _armedNativeBootstrapLoad = null;
            _observedNativeBootstrapLoad = pending;
            return new NativeBootstrapLoadObserver(native, failure =>
            {
                // The native iterator is now terminal. Queue evidence only; never reload
                // the scene from inside the failing coroutine's MoveNext stack.
                if (ReferenceEquals(_observedNativeBootstrapLoad, pending)) pending.Failure = failure;
            });
        }

        private bool HasNativeBootstrapFailure(DedicatedClientSession session, long ticket) =>
            _observedNativeBootstrapLoad?.Failure != null &&
            ReferenceEquals(_observedNativeBootstrapLoad.Session, session) &&
            _observedNativeBootstrapLoad.Ticket == ticket;

        private bool TickFailedNativeBootstrapLoad()
        {
            var pending = _observedNativeBootstrapLoad;
            if (pending?.Failure == null) return false;
            _observedNativeBootstrapLoad = null;
            bool active = OwnsDedicatedAttempt(pending.Session, pending.Target, pending.Ticket) &&
                pending.Session.IsCurrentJoin(pending.Ticket);
            bool alreadyEnded = _discardDedicatedWorldOnLoadEnd && _activeJoinTarget == null &&
                _sessionJoinTarget == null && !IsDedicatedActive;
            if (!_loadingDedicatedStagedWorld || !ReferenceEquals(Dedicated, pending.Session) ||
                pending.Session.JoinTicket != pending.Ticket || _expectedBorrowedTitle != null ||
                _mainMenuExitCommitted || (!active && !alreadyEnded)) return false;

            const string detail = "The game could not load the server world. Check the required mods and their compatibility, then retry.";
            Plugin.Logger.LogError("[Dedicated] Native staged world loading stopped: " + pending.Failure);
            // Hold the save and title-transition fences before ending the link.
            // Unlike a timeout, the observed native iterator cannot resume.
            var prior = UnityEngine.Object.FindObjectOfType<StartMenu>();
            var expected = BeginBorrowedTitleReturn();
            SaveLoadManager.readyToSave = false;
            Reconnect?.Cancel();
            if (active && !Guarded("Ending the interrupted world load",
                    () => pending.Session.NativeBootstrapLoadFailed(pending.Ticket, detail)))
            {
                HoldFailedBorrowedTitle();
                return true;
            }

            JoinFailure = detail;
            Notice(detail);
            if (LocalSaveState.HostSaveBusy())
            {
                HoldFailedBorrowedTitle();
                return true;
            }
            if (TryRunBorrowedTitleReload(expected, ReloadDiscardedBorrowedScene) &&
                !Guarded("Waiting for the title screen", () => StartCoroutine(FinishFailedNativeBootstrapTitle(prior, expected))) &&
                IsExpectedBorrowedTitle(expected))
                HoldFailedBorrowedTitle();
            return true;
        }

        private IEnumerator FinishFailedNativeBootstrapTitle(StartMenu prior, object expected)
        {
            bool title = false;
            yield return WaitForFreshNativeTitle(prior, requireReady: true, completed: found => title = found);
            if (!IsExpectedBorrowedTitle(expected)) yield break;
            if (title)
            {
                FinishBorrowedTitle(expected);
                RequestNativeJoinPresentation();
            }
            else HoldFailedBorrowedTitle();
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
                var session = Dedicated;
                var target = _activeJoinTarget;
                if (_loadingDedicatedStagedWorld && slot == CoopSettingsLogic.DedicatedCoopSaveSlot &&
                    GetDedicatedStagedLoadPath() != null && target != null && session != null &&
                    _ownerJoin == null && !_bubbleStayInOwnWorld && !session.SkipDiskStageForLocalHost &&
                    !_fastReconnectInFlight && OwnsDedicatedAttempt(session, target, session.JoinTicket) &&
                    session.IsCurrentJoin(session.JoinTicket))
                    _armedNativeBootstrapLoad = new NativeBootstrapLoadAttempt
                    { Menu = menu, Session = session, Target = target, Ticket = session.JoinTicket };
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
            finally { _armedNativeBootstrapLoad = null; }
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
#if EMBEDDED_HOST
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
            ClearNativeJoinPresentation();
            ClearJoinPrompts();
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
                RequestNativeJoinPresentation();
            }
            return true;
        }

        public void CancelWorldJoin()
        {
            ClearNativeJoinPresentation();
            _pendingWorldJoin = null;
            _pendingSlotReplacement = null;
            _pendingJoinTarget = null;
            if (_menuUI != null) _menuUI.ConfirmWorldJoin = false;
            if (_menuUI != null) _menuUI.JoinConfirmationAccepted = false;
            Notice("Join cancelled. Your world was not changed.");
        }

        private void BeginWorldJoin(System.Action join)
        {
            var mode = CurrentMainMenuExitMode;
            if (mode == MainMenuExitMode.EmbeddedHost)
            {
                Notice("End your hosted session before joining another world.");
                return;
            }
            // Only Solo may write the native slot. A staged or disconnected guest still borrows its scene.
            if (mode == MainMenuExitMode.Solo)
            {
                SaveOwnWorldBeforeJoin(join);
                return;
            }
            _leavingWorld = true;
            StartCoroutine(LeaveWorld(join));
        }

        private IEnumerator LeaveWorld(System.Action join, MainMenuExitApproval approved = null, SoloHostDeparture hosting = null)
        {
            bool returningToMenu = join == null && hosting == null;
            bool stoppedEmbedded = approved?.Mode == MainMenuExitMode.EmbeddedHost;
            bool borrowedScene = stoppedEmbedded || (approved?.Mode ?? CurrentMainMenuExitMode) == MainMenuExitMode.DedicatedGuest;
            object borrowedTitle = null;
            var stoppedClient = stoppedEmbedded ? Dedicated : null;
            long stoppedTicket = stoppedClient?.JoinTicket ?? 0L;
            void DepartureFailed(string message)
            {
                hosting?.Fail(message);
                if (borrowedTitle != null)
                {
                    if (IsExpectedBorrowedTitle(borrowedTitle)) HoldFailedBorrowedTitle();
                }
                else if (!stoppedEmbedded) AbortLeaveWorld(message, returningToMenu);
                else if (OwnsMainMenuExit(approved) && _mainMenuExitCommitted && EmbeddedHost?.RetainsHostedWorld == false &&
                    ReferenceEquals(Dedicated, stoppedClient) && (Dedicated?.JoinTicket ?? 0L) == stoppedTicket)
                    HoldFailedBorrowedTitle();
            }
            if (hosting != null && (!GameState.playing || GameState.currentlyLoading || CurrentMainMenuExitMode != MainMenuExitMode.Solo))
            {
                // The old consent no longer owns this scene. Report only T08's result;
                // do not abort an unrelated native load, session or reconnect.
                hosting.Fail("The single-player game is no longer open. Hosting stopped.");
                yield break;
            }
            // LiteNetLib.Stop closes the peer immediately. Give queued paint a network update
            // before the final departure checks, while the originating session still owns the world.
            if (PaintDelivery.FlushPendingOutgoing()) yield return new WaitForSecondsRealtime(0.05f);
            StartMenu previousMenu = UnityEngine.Object.FindObjectOfType<StartMenu>();
            // Never destroy a native save iterator. A stopped Embedded world
            // may only wait for the old scene to leave, not resume it as Solo.
            for (float t = 0f; t < 10f && LocalSaveState.HostSaveBusy(); t += Time.unscaledDeltaTime)
                yield return null;
            if (approved != null && !CanContinueApprovedMainMenuExit(approved, stoppedEmbedded)) yield break;
            if (LocalSaveState.HostSaveBusy())
            {
                DepartureFailed("A save is still running. Your world has not been closed.");
                yield break;
            }

            // The save may have finished several frames ago. Never unload a replacement
            // scene, slot or profile just because the previously selected game was saved.
            if (hosting != null && !hosting.CanUnload()) yield break;
            if (approved != null) CommitBoundMainMenuDeparture();
            if (borrowedScene) borrowedTitle = BeginBorrowedTitleReturn();

            if (!Guarded("Leaving the world", PrepareToLeaveWorld))
            {
                DepartureFailed("Could not safely close this world. Check the game log.");
                yield break;
            }

            Notice(hosting != null ? "Returning to the title..." :
                _returningToMainMenu ? "Returning to the main menu..." : "Leaving this world to join...");
            if (borrowedScene)
            {
                if (!TryRunBorrowedTitleReload(borrowedTitle, ReloadGameScenes)) yield break;
            }
            else if (!Guarded("Returning to the title screen", ReloadGameScenes))
            {
                DepartureFailed("Could not open the main menu. Restart the game.");
                yield break;
            }

            bool title = false;
            var wait = WaitForFreshNativeTitle(previousMenu, returningToMenu || borrowedScene || hosting != null, ready => title = ready);
            if (hosting == null) yield return wait;
            else
            {
                using (wait as System.IDisposable)
                {
                    while (true)
                    {
                        if (AnotherActionAtFreshTitle(previousMenu))
                        {
                            hosting.Fail("Another game or server was selected. Hosting stopped.");
                            yield break; // Do not cancel or alter the player's incoming game.
                        }
                        if (!wait.MoveNext()) break;
                        yield return wait.Current;
                    }
                }
            }
            if (borrowedScene && !IsExpectedBorrowedTitle(borrowedTitle)) yield break;
            if (!title)
            {
                DepartureFailed("The main menu did not finish loading. Restart the game.");
                yield break;
            }
            if (borrowedScene) FinishBorrowedTitle(borrowedTitle);
            _leavingWorld = false;
            _returningToMainMenu = _mainMenuExitCommitted = false;
            _mainMenuNativeSave = null;
            _activeMainMenuExitApproval = null;
            if (approved != null) ForgetSteamJoinRequests();
            Plugin.Logger.LogInfo("[Coop] Back on the title screen");
            ClearNotice();
            if (hosting != null) hosting.Arrive();
            else if (join != null) Guarded("Join after leaving the world", join);
        }

        private bool AnotherActionAtFreshTitle(StartMenu previousMenu)
        {
            if (!GameState.currentlyLoading && !GameState.playing && _pendingWorldJoin == null &&
                _activeJoinTarget == null && _sessionJoinTarget == null && _ownerJoin == null &&
                !IsDedicatedActive && EmbeddedHost?.RetainsHostedWorld != true) return false;
            // Do not mistake the outgoing scene's remaining flags for a title action.
            var current = UnityEngine.Object.FindObjectOfType<StartMenu>();
            return current != null && !ReferenceEquals(current, previousMenu);
        }

        // A confirmed solo departure has two handoffs: after the native save and on a fresh,
        // ready title. Cancelling or unwinding a coroutine must also resolve this request.
        private sealed class SoloHostDeparture
        {
            private readonly System.Func<bool> _afterSaved, _beforeUnload;
            private readonly System.Action _atTitle;
            private readonly System.Action<string> _failed;
            private bool _ended, _saved, _unloadChecked;

            internal SoloHostDeparture(System.Func<bool> afterSaved, System.Func<bool> beforeUnload, System.Action atTitle, System.Action<string> failed)
            {
                _afterSaved = afterSaved;
                _beforeUnload = beforeUnload;
                _atTitle = atTitle;
                _failed = failed;
            }

            internal bool AcceptSave()
            {
                if (_ended || _saved) return false;
                if (_afterSaved()) return _saved = true;
                _ended = true; // The operation has already refused this slot/profile.
                return false;
            }

            internal bool CanUnload()
            {
                if (_ended || _unloadChecked) return false;
                _unloadChecked = true;
                if (_saved && _beforeUnload()) return true;
                Fail("The loaded slot or local profile changed before leaving. Hosting stopped.");
                return false;
            }

            internal void Arrive()
            {
                if (_ended) return;
                _atTitle();
                _ended = true;
            }

            internal void Fail(string reason)
            {
                if (_ended) return;
                _ended = true;
                _failed(reason);
            }

            // Unity schedules nested enumerators separately. Observe each one so a native
            // title check that throws cannot strand the outer request waiting for its callback.
            internal IEnumerator Observe(IEnumerator steps, bool outermost = true)
            {
                try
                {
                    while (!_ended)
                    {
                        object current;
                        try
                        {
                            if (!steps.MoveNext()) break;
                            current = steps.Current;
                        }
                        catch (System.Exception e) { Fail("Could not finish hosting this game: " + e.Message); break; }
                        yield return current is IEnumerator inner ? Observe(inner, false) : current;
                    }
                }
                finally
                {
                    try { (steps as System.IDisposable)?.Dispose(); }
                    finally { if (outermost) Fail("Hosting stopped before the title screen was ready."); }
                }
            }
        }

        private void SaveOwnWorldForHosting(System.Func<bool> afterSaved, System.Func<bool> beforeUnload,
            System.Action atFreshTitle, System.Action<string> failed)
        {
            var hosting = new SoloHostDeparture(afterSaved, beforeUnload, atFreshTitle, failed);
            try { SaveOwnWorldBeforeJoin(null, hosting); }
            catch (System.Exception e) { hosting.Fail("Could not start hosting this game: " + e.Message); }
        }

        private void SaveOwnWorldBeforeJoin(System.Action join, SoloHostDeparture hosting = null)
        {
            if (SaveLoadManager.instance == null || !SaveLoadManager.readyToSave || GameState.inBed != null || GameState.currentShipyard || GameState.recovering)
            {
                if (hosting != null) { hosting.Fail("Cannot save this world now. Your game has not been closed."); return; }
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
                if (LocalSaveState.HostSaveBusy())
                {
                    if (hosting != null) { hosting.Fail("A save is in progress. Wait for it to finish before hosting."); return; }
                    CancelWorldJoin();
                    Notice("A save is already in progress. Wait for it to finish, then try joining again.");
                    return;
                }
                path = SaveSlots.GetCurrentSavePath();
                before = System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path) : System.DateTime.MinValue;
                oldLength = System.IO.File.Exists(path) ? new System.IO.FileInfo(path).Length : -1;
                if (!GameMenuPause.BeginOwnSaveHold(hosting) && hosting != null)
                {
                    hosting.Fail("A save is in progress. Wait for it to finish before hosting.");
                    return;
                }
                SaveLoadManager.instance.SaveGame(compressed: true);
            }
            catch (System.Exception e)
            {
                GameMenuPause.EndOwnSaveHold(restorePause: true, owner: hosting);
                if (hosting != null) { hosting.Fail("Could not start saving your game: " + e.Message); return; }
                CancelWorldJoin();
                Notice("Could not start saving your world: " + e.Message + ". Your world was not left.");
                return;
            }
            _waitingForOwnSave = true;
            var steps = CompleteOwnSave(path, before, oldLength, prevEmbeddedSaveSeq, join, hosting);
            if (hosting == null) { StartCoroutine(steps); return; }
            try
            {
                if (StartCoroutine(hosting.Observe(steps)) != null) return;
            }
            catch (System.Exception e) { hosting.Fail("Could not wait for your save: " + e.Message); }
            _waitingForOwnSave = false;
            GameMenuPause.EndOwnSaveHold(restorePause: true, owner: hosting);
            hosting.Fail("Could not wait for your save. Hosting stopped.");
        }

        internal static bool ConfirmEmbeddedFallbackSave(string path, int previousSequence, int currentSequence, bool saveFailed)
        {
            // Hosted-only escrow writes and failures never advance the exporter
            // sequence. A pre-existing vanilla slot is then not a completed save.
            if (previousSequence == currentSequence || saveFailed) return false;
            return AtomicSaveFile.LooksLikeValidSaveFile(path);
        }

        private IEnumerator CompleteOwnSave(string path, System.DateTime before, long oldLength, int prevEmbeddedSaveSeq,
            System.Action join, SoloHostDeparture hosting = null)
        {
            bool written = false, mayLeave = false;
            try
            {
                written = ConfirmEmbeddedFallbackSave(path, prevEmbeddedSaveSeq, SavePatches.EmbeddedFallbackSaveSeq,
                    SavePatches.CurrentSlotSaveFailed);
                if (!written)
                {
                    bool started = false;
                    for (float t = 0f; t < 10f; t += Time.unscaledDeltaTime)
                    {
                        if (LocalSaveState.HostSaveBusy()) { started = true; break; }
                        yield return null;
                    }
                    if (started)
                    {
                        for (float t = 0f; t < 30f && LocalSaveState.HostSaveBusy(); t += Time.unscaledDeltaTime) yield return null;
                        if (LocalSaveState.HostSaveBusy()) started = false;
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
                mayLeave = written && (hosting == null || hosting.AcceptSave());
            }
            finally
            {
                _waitingForOwnSave = false;
                GameMenuPause.EndOwnSaveHold(restorePause: !mayLeave, owner: hosting);
            }
            if (!mayLeave)
            {
                _leavingWorld = false;
                if (hosting != null)
                {
                    hosting.Fail("Your game could not be confirmed saved. Hosting stopped and your game remains open.");
                    yield break;
                }
                CancelWorldJoin();
                Notice("Your world could not be confirmed saved. The join stopped and the current world remains open.");
                yield break;
            }
            _leavingWorld = true;
            if (hosting == null) StartCoroutine(LeaveWorld(join));
            else
            {
                // Keep both operations under the same observed coroutine. Release only this
                // departure's fence if Unity interrupts it before the title handoff.
                try { yield return LeaveWorld(null, hosting: hosting); }
                finally { _leavingWorld = false; }
            }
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
            TeardownSession("leave-world");
            _loadedDedicatedWorldCopy = false;
            InvalidateLoadedHostWorld();
            RestoreDedicatedSlotState();
        }

        // The game sets these while a world runs and never clears them, because it never leaves a world.
        private void ReloadGameScenes()
        {
            _observedNativeBootstrapLoad = _armedNativeBootstrapLoad = null;
            Time.timeScale = 1f;
            GameMenuPause.Reset();
            GameState.playing = GameState.justStarted = GameState.currentlyLoading = GameState.loadingBoatLocalItems = false;
            GameState.changingStartRegion = GameState.recovering = false;
            GameState.loadingScenes = 0;
            GameState.inBed = null;
            GameState.sleeping = GameState.eyesFullyClosed = GameState.justWokeUp = GameState.sleepingInTavern = GameState.waitingForShift = false;
            GameState.currentBoat = GameState.lastBoat = GameState.lastOwnedBoat = null;
            GameState.indoors = GameState.onRatlines = GameState.clickedRatlines = GameState.holdingSunCompass = false;
            WindSoundPatches.ResetAudioMixersIfIdle();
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
            _loadingDedicatedStagedWorld = false;
            _discardDedicatedWorldOnLoadEnd = _expectedBorrowedTitle != null;
            Dedicated?.Bootstrap?.ClearStagedLoadFile();
            RestoreDedicatedSlotState();
            _dedicatedSlotSaved = false;
            _fastReconnectInFlight = false;
            _fastReconnectFallbackPending = false;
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
            // Snapshot third-party mod prefabs before LoadScene(0) destroys PrefabsDirectory so
            // mods that guard registration with a one-shot flag keep their slots on the new scene.
            try { PrefabsDirectoryPatches.CaptureThirdPartyPrefabsBeforeSceneReload(PrefabsDirectory.instance); }
            catch (System.Exception ex) { Plugin.Logger?.LogWarning("[Prefabs] Snapshot failed: " + ex.Message); }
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
            RandomEncountersCompat.OnBootSceneReloaded();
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
        /// Bubble leader: send the current value of every change-only stream again, reliably, on the next
        /// tick — the controls, anchor, mooring and damage of each boat, the storms and the
        /// instruments. What a client asks for with <c>ResyncRequest</c>, for all of them at once.
        /// </summary>
        internal void ResendBoatState()
        {
            if (!SessionGateway.IsHostOrBubbleLeader()) return;
            foreach (var boat in BoatLocator.FindBoats())
            {
                if (boat == null) continue;
                ushort index = BoatLocator.IndexOf(boat);
                if (index == BoatLocator.NoBoat || !SessionGateway.SimulatesBoat(index)) continue;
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
            ClearNativeJoinPresentation();
            if (OwnerReconnectActive)
            {
                HostActions.TryCancelOwnerReconnectForStop();
                return;
            }
            if (reason != "retry")
            {
                Reconnect.Cancel();
                ClearJoinPrompts();
                _dedicatedPasscode = "";
            }
            _fastReconnectFallbackPending = false;
            _fastReconnectFallbackTarget = null;
            _fastReconnectFallbackAuto = false;
            _activeJoinTarget = null;
            JoinFailure = "";
            Plugin.Logger.LogInfo("[Coop] Disconnect via UI: " + reason);
            TeardownSession("disconnect:" + reason);
        }

        private void ResetClientSession()
        {
            BoatGenerationBook.Session.Clear();
            SessionRegistry.Clear();
            SessionClock.Reset();
        }

        // Paint waits 250 ms for the last slider step, and Stop closes the socket before LiteNetLib's
        // thread takes a message queued in the same frame. Call this before the session or its owner
        // link is released.
        private void DeliverPendingPaint()
        {
            try
            {
                if (!PaintDelivery.FlushPendingOutgoing()) return;
                Dedicated?.WaitForQueuedSends();
                // The in-process server reads its socket only when polled, and its final save does not poll.
                var link = _ownerJoin;
                if (link == null) EmbeddedHost?.TickRealtime();
                else if (link.GuestAdmissionReadyToPoll) link.Poll(EmbeddedHost);
            }
            catch (System.Exception e) { Plugin.Logger?.LogWarning("[Coop] Final paint update: " + e.Message); }
        }

        private void TeardownSession(string reason, bool preserveDedicatedFailure = false,
            EmbeddedHostController.OwnerLink ownerLink = null, bool preserveLocalHost = false)
        {
            DeliverPendingPaint();
            _adminFreeBody?.Teardown();
            _adminBody?.Teardown();
            _adminObservation?.Stop(releaseInput:false,notify:false);
            if (!preserveLocalHost && ownerLink == null && _ownerJoin != null)
                ForgetOwnerJoin(_ownerJoin);
            bool dedicatedNativeLoad = _dedicatedSlotSaved || _loadingDedicatedStagedWorld ||
                (_sessionIsDedicated && GameState.currentlyLoading);
            bool unfinishedDedicatedScene = _sessionIsDedicated && !_clientCoopWorldLoaded &&
                !_bubbleStayInOwnWorld && dedicatedNativeLoad;
            CoopKeybinds.CancelCapture(playSound: false);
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
            if (!GameState.currentlyLoading) TerraIncognitaCompat.EndGuestLoad();
            Voice?.StopSession();
            _linkHealth.Reset();
            _linkPeerLabel = "";
            Mods?.Reset();
            SleepPhysics.Clear();
            Pause?.Clear();
            _sessionGen++;
            bool keepFailedState = preserveDedicatedFailure && Dedicated != null && Dedicated.State == DedicatedClientState.Failed;
#if EMBEDDED_HOST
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
            bool wasRecovering = GameState.recovering || RecoveryPatches.PassingOutInPlace || VesselRelocationRunner.IsRelocating;
            RecoveryPatches.Cancel();
            VesselRelocationRunner.Cancel();
            if (wasRecovering)
                RecoveryPatches.CleanupAbortedRecoveryState(!destroying && !_leavingWorld);
            Teleport?.Clear();
            _debugPanel?.ClearPendingAdminTeleport();
            Dice?.Clear();
            ItemCatch?.Clear();
            Knockdown?.Clear();
            Sit?.Clear();
            PlayerEmbarkGuard.Reset();
            PlayerSounds?.Clear();
            _emoteWheel?.Cancel();
            _guideNotice?.Reset();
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
            WindicatorsCompat.Reset();
            RainCollectorCompat.Reset();
            FurstMateCompat.Reset();
            PostalExpansionCompat.Reset();
            BetterTablesCompat.Reset();
            BetterStovesCompat.Reset();
            VittlesCompat.Reset();
            BetterPortsDockSync.Reset();
            ClotheslineCompat.Reset();
            PaintDelivery.Reset();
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
            WaterDump.StopTrace();
            CrestWater?.Clear();
            NpcBoats?.Clear();
            Teleport?.Clear();
            _nameTags?.Reset();
            Players?.Clear();
            Boats?.Clear();
            if (!preserveDedicatedLoadedWorld && !(_discardDedicatedWorldOnLoadEnd && GameState.currentlyLoading))
                DynamicBoatCloneManager.ClearAllClones();
            BoatAuthority.Instance?.Clear();
            _clientProfileRevision++;
            if (!destroying && !_leavingWorld) GameMenuPause.ReturnToSolo();
        }
    }
}
