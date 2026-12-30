using System;
using System.Collections;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SailwindCoop.Runtime
{
    internal enum MainMenuExitMode { Solo = 0, EmbeddedHost = 3, DedicatedGuest = 4 }

    public sealed partial class CoopBehaviour
    {
        private bool _returningToMainMenu, _mainMenuExitCommitted;
        private object _expectedBorrowedTitle;
        private SavePatches.MenuWorldSave _mainMenuNativeSave;
        private MainMenuExitApproval _activeMainMenuExitApproval;
        internal bool ReturningToMainMenu => _returningToMainMenu;
        internal bool BorrowedTitleHoldsSaves => _expectedBorrowedTitle != null ||
            _mainMenuExitCommitted && _discardDedicatedWorldOnLoadEnd;
        private bool MainMenuNativeSaveCommitted => _returningToMainMenu && _mainMenuNativeSave != null &&
            _mainMenuNativeSave.Finished && _mainMenuNativeSave.Written && _mainMenuNativeSave.Failure.Length == 0 &&
            _mainMenuNativeSave.Slot == SaveSlots.currentSlot && !SavePatches.WorldSaveBusy;
        internal string MainMenuExitError { get; private set; } = "";

        internal MainMenuExitMode CurrentMainMenuExitMode
        {
            get
            {
                // A Dedicated admin or bubble physics leader is not a server host.
                if (_ownerJoin != null) return MainMenuExitMode.EmbeddedHost;
                if (IsBubbleHosting) return MainMenuExitMode.EmbeddedHost;
                // Retained and partially staged guest scenes are borrowed, even after the connection is gone.
                return HasDedicatedSceneOrTransition || _inHostWorldCopy
                    ? MainMenuExitMode.DedicatedGuest : MainMenuExitMode.Solo;
            }
        }

        internal void ClearMainMenuExitError() => MainMenuExitError = "";

        private bool MainMenuExitBlocked() =>
            HasPendingWorldJoin || ClientAwaitingWorldSync || _discardDedicatedWorldOnLoadEnd ||
            _loadingDedicatedStagedWorld || !GameState.playing || GameState.currentlyLoading ||
            GameState.changingStartRegion || GameState.recovering || GameState.inBed != null || GameState.sleeping ||
            GameState.currentShipyard != null || GameState.waitingForShift || LocalSaveState.HostSaveBusy();

        internal MainMenuExitApproval CaptureMainMenuExitApproval() =>
            CaptureMainMenuExitScope(CurrentMainMenuExitMode);

        private MainMenuExitApproval CaptureMainMenuExitScope(MainMenuExitMode mode)
        {
            var client = mode == MainMenuExitMode.DedicatedGuest || mode == MainMenuExitMode.EmbeddedHost
                ? Dedicated : null;
            var embedded = mode == MainMenuExitMode.EmbeddedHost ? EmbeddedHost : null;
            object hostIdentity = embedded?.Host;
            if (embedded != null && _ownerJoin != null) hostIdentity = _ownerJoin;
            return new MainMenuExitApproval(mode, SceneManager.GetActiveScene().handle, SaveSlots.currentSlot,
                LocalInstanceSlot.CurrentSlot, ClientProfileRevision, LocalProfileGuid, _sessionGen,
                client, client?.JoinTicket ?? 0L, client?.SessionId ?? 0UL, client?.AssignedNetId ?? 0u,
                client?.State ?? DedicatedClientState.Idle, embedded, hostIdentity);
        }

        private bool IsCurrentMainMenuExitApproval(MainMenuExitApproval approved, bool stoppedEmbedded = false)
        {
            if (approved == null) return false;
            if (!stoppedEmbedded) return approved.Matches(CaptureMainMenuExitApproval());
            if (approved.Mode != MainMenuExitMode.EmbeddedHost || EmbeddedHost?.RetainsHostedWorld != false)
                return false;
            var current = CaptureMainMenuExitScope(approved.Mode);
            // The common owner link is intentionally still here. The exact
            // same scene, profile, client route and link may now leave because
            // the controller has no writer/bind or replacement candidate.
            return _ownerJoin != null ? approved.MatchesReleasedOwner(current, _ownerJoin) :
                approved.Matches(current, stoppedEmbedded: true);
        }

        private bool OwnsMainMenuExit(MainMenuExitApproval approved) =>
            approved != null && ReferenceEquals(Instance, this) && _returningToMainMenu &&
            ReferenceEquals(_activeMainMenuExitApproval, approved);

        private bool CanWriteMainMenuNativeSave(MainMenuExitApproval approved) =>
            OwnsMainMenuExit(approved) && _waitingForOwnSave && IsCurrentMainMenuExitApproval(approved);

        internal bool TryReturnToMainMenu(MainMenuExitApproval approved, out string error)
        {
            error = "";
            if (_leavingWorld || _waitingForOwnSave || MainMenuExitBlocked())
            {
                error = "Wait for loading, recovery or saving to finish. Leave bed or shipyard and try again.";
                return false;
            }
            if (!IsCurrentMainMenuExitApproval(approved))
            {
                error = "The world or session changed. Check who will leave before confirming again.";
                return false;
            }

            ClearMainMenuExitError();
            _activeMainMenuExitApproval = approved;
            _returningToMainMenu = true;
            _leavingWorld = true;
            StartCoroutine(ReturnToMainMenu(approved));
            return true;
        }

        private bool CanContinueApprovedMainMenuExit(MainMenuExitApproval approved, bool stoppedEmbedded = false)
        {
            if (OwnsMainMenuExit(approved) && IsCurrentMainMenuExitApproval(approved, stoppedEmbedded))
            {
                if (!MainMenuExitBlocked()) return true;
                if (stoppedEmbedded && _mainMenuExitCommitted)
                {
                    // After a confirmed drain, a busy borrowed scene must
                    // unload when it is safe, not resume with a closed host.
                    LeaveFailedEmbeddedWorld("The hosted world was saved and stopped. Returning to the main menu.");
                    return false;
                }
            }
            RejectMainMenuExitApproval(approved);
            return false;
        }

        private void RejectMainMenuExitApproval(MainMenuExitApproval approved)
        {
            // Do not call generic leave teardown: the replacement session,
            // its reconnect attempt and its movement/clock state are not ours.
            if (!OwnsMainMenuExit(approved)) return;
            _leavingWorld = _returningToMainMenu = _mainMenuExitCommitted = false;
            _activeMainMenuExitApproval = null;
            _mainMenuNativeSave = null;
            MainMenuExitError = "The world is busy or the session changed. Check who will leave and confirm again.";
            Notice(MainMenuExitError);
        }

        private IEnumerator ReturnToMainMenu(MainMenuExitApproval approved)
        {
            // Let the confirmation page become a non-interactive progress page before saving.
            yield return null;
            if (!CanContinueApprovedMainMenuExit(approved)) yield break;
            var mode = approved.Mode;

            if (mode == MainMenuExitMode.Solo)
            {
                // The native atomic write to the Solo slot must
                // finish before anyone disconnects. Never accept a previous save as proof.
                yield return SaveLocalWorldForMainMenu(approved);
                if (!CanContinueApprovedMainMenuExit(approved)) yield break;
            }
            else if (mode == MainMenuExitMode.EmbeddedHost)
            {
                // The hosted world is saved and stopped below, before LeaveWorld can flush anything.
                if (BoatColorsCompat.FlushPendingOutgoing())
                {
                    yield return new WaitForSecondsRealtime(0.05f);
                    if (!CanContinueApprovedMainMenuExit(approved)) yield break;
                }
                // Menu exit only saves the hosted world. Export is a separate operation.
                string saveError;
                if (_ownerJoin != null)
                {
                    if (!TrySaveOwnerForMenu(approved, out saveError))
                    {
                        HandleEmbeddedMenuFailure(approved, saveError);
                        yield break;
                    }
                }
                else if (!EmbeddedHost.TrySaveAndStopForMainMenu(
                        Dedicated, false, useLiveVanillaScene: false, out saveError))
                {
                    Plugin.Logger.LogError("[Coop] Return to main menu could not save the embedded world: " + saveError);
                    string message = !EmbeddedHost.IsRunning ? "The hosted server stopped: " + saveError :
                        saveError == WorldServer.WorldServerHost.PendingDiceExportMessage
                        ? "Finish or cancel the staked dice game and wait for any refunds, then return to the main menu. You have not left."
                        : saveError?.IndexOf(AtomicSaveFile.PreparedSlot.StaleSlotMessage, StringComparison.Ordinal) >= 0
                        ? "The vanilla save slot changed and was not overwritten. Your hosted session is still open."
                        : "Could not save the hosted world. Check the game log and try again.";
                    HandleEmbeddedMenuFailure(approved, message);
                    yield break;
                }
            }
            // A Dedicated guest sends the normal departure character snapshot.
            // Do not save its borrowed world into the local single-player slot.

            _mainMenuExitCommitted = true;
            yield return LeaveWorld(null, approved);
        }

        private void HandleEmbeddedMenuFailure(MainMenuExitApproval approved, string error)
        {
            if (!OwnsMainMenuExit(approved) || (!IsCurrentMainMenuExitApproval(approved) &&
                !IsCurrentMainMenuExitApproval(approved, stoppedEmbedded: true)))
            {
                RejectMainMenuExitApproval(approved);
                return;
            }
            if (EmbeddedHost.RecoveryRequired) LeaveFailedEmbeddedWorld(EmbeddedHost.RecoveryMessage);
            else if (!EmbeddedHost.RetainsHostedWorld) LeaveFailedEmbeddedWorld(error);
            else AbortLeaveWorld(error, returningToMenu: true);
        }

        // The owner link is already gone, so there is no menu approval to capture.
        internal bool TryEndStoppedOwnerReconnect(out string error)
        {
            error = "Wait for loading, recovery or saving to finish, then try again.";
            if (_leavingWorld || _waitingForOwnSave) return false;
            if (EmbeddedHost.TryFinishOwnerReconnectStop(out error))
            {
                LeaveFailedEmbeddedWorld("The hosted world was saved and stopped. Returning to the main menu.");
                return true;
            }
            if (EmbeddedHost.RecoveryRequired) LeaveFailedEmbeddedWorld(EmbeddedHost.RecoveryMessage);
            return false;
        }

        // A terminal storage failure can also occur between frames, without
        // a menu approval. The borrowed scene must never resume as Solo.
        private void LeaveFailedEmbeddedWorld(string message)
            => LeaveTerminatedBorrowedWorld("embedded-recovery", message, reportError: true);

        private void LeaveTerminatedBorrowedWorld(string reason, string message, bool reportError,
            bool preserveLocalHost = false)
        {
            _leavingWorld = true;
            _discardDedicatedWorldOnLoadEnd = true;
            CommitBoundMainMenuDeparture();
            _activeMainMenuExitApproval = null;
            _mainMenuNativeSave = null;
            _returningToMainMenu = _mainMenuExitCommitted = false;
            try
            {
                // A Dedicated character belongs to the server's committed state.
                // Neither world nor character is written to the local vanilla slot.
                try { TeardownSession(reason, preserveLocalHost: preserveLocalHost); }
                finally { InvalidateLoadedHostWorld(); }
            }
            finally
            {
                // TickJoinFlow restores the slot and unloads the scene once
                // Unity has finished any native load already in progress.
                _leavingWorld = false;
                MainMenuExitError = reportError ? message : "";
                Notice(message);
            }
        }

        // A request to change scenes is not proof that the old world was unloaded.
        // Set the token before touching slots, managed scene flags or native loading.
        private object BeginBorrowedTitleReturn()
        {
            _discardDedicatedWorldOnLoadEnd = _leavingWorld = _mainMenuExitCommitted = true;
            return _expectedBorrowedTitle = new object();
        }

        private bool TryRunBorrowedTitleReload(object expected, Action reload)
        {
            if (!IsExpectedBorrowedTitle(expected)) return false;
            if (Guarded("Returning to the title screen", reload))
                return IsExpectedBorrowedTitle(expected);
            if (IsExpectedBorrowedTitle(expected)) HoldFailedBorrowedTitle();
            return false;
        }

        private bool IsExpectedBorrowedTitle(object expected) =>
            expected != null && ReferenceEquals(_expectedBorrowedTitle, expected);

        private void FinishBorrowedTitle(object expected)
        {
            if (!IsExpectedBorrowedTitle(expected)) return;
            _expectedBorrowedTitle = null;
            _discardDedicatedWorldOnLoadEnd = _leavingWorld = _mainMenuExitCommitted = false;
        }

        private IEnumerator WaitForFreshNativeTitle(StartMenu prior, bool requireReady, Action<bool> completed)
        {
            for (float t = 0f; t < 90f; t += Time.unscaledDeltaTime)
            {
                yield return null;
                StartMenu current = UnityEngine.Object.FindObjectOfType<StartMenu>();
                if (current != null && !ReferenceEquals(current, prior) &&
                    (!requireReady || GameMenuUI.IsNativeTitleReady(current)))
                {
                    completed(true);
                    yield break;
                }
            }
            completed(false);
        }

        private IEnumerator FinishDeferredBorrowedTitle(StartMenu prior, object expected)
        {
            bool title = false;
            yield return WaitForFreshNativeTitle(prior, requireReady: true, completed: found => title = found);
            if (!IsExpectedBorrowedTitle(expected)) yield break;
            if (title) FinishBorrowedTitle(expected);
            else HoldFailedBorrowedTitle();
        }

        private void HoldFailedBorrowedTitle()
        {
            // A partial teardown or a failed reload proves nothing about the old scene.
            // Retire this attempt while keeping polling and local saves fenced until restart.
            _expectedBorrowedTitle = null;
            _discardDedicatedWorldOnLoadEnd = _leavingWorld = _mainMenuExitCommitted = true;
            CommitBoundMainMenuDeparture();
            MainMenuExitError = "The main menu did not finish loading. Restart Sailwind before resuming.";
            Notice(MainMenuExitError);
        }

        private void CommitBoundMainMenuDeparture()
        {
            Reconnect?.Cancel();
            _activeJoinTarget = _retryJoinTarget = null;
            _dedicatedPasscode = "";
            ClearJoinPrompts();
            JoinFailure = "";
            ForgetSteamJoinRequests();
            if (_menuUI != null) _menuUI.Visible = false;
        }

        private void ForgetSteamJoinRequests()
        {
            _steamDedicatedTarget = default(JoinLinkTarget);
            SteamLink.TakeDedicatedJoinRequest(out _);
        }

        private IEnumerator SaveLocalWorldForMainMenu(MainMenuExitApproval approved)
        {
            if (!CanContinueApprovedMainMenuExit(approved)) yield break;
            if (!GameMenuPause.BeginOwnSaveHold(approved))
            {
                RejectMainMenuExitApproval(approved);
                yield break;
            }
            bool saved = false;
            bool sameApproval = false;
            _waitingForOwnSave = true;
            try
            {
                try { _mainMenuNativeSave = SavePatches.StartMenuWorldSave(() => CanWriteMainMenuNativeSave(approved)); }
                catch (Exception e) { Plugin.Logger.LogError("[Coop] Could not start the main-menu world save: " + e); }
                for (float t = 0f; t < 30f && CanWriteMainMenuNativeSave(approved) && _mainMenuNativeSave != null &&
                     (!_mainMenuNativeSave.Finished || SavePatches.WorldSaveBusy); t += Time.unscaledDeltaTime)
                    yield return null;

                saved = CanWriteMainMenuNativeSave(approved) && MainMenuNativeSaveCommitted;
                if (!saved && !string.IsNullOrEmpty(_mainMenuNativeSave?.Failure))
                    Plugin.Logger.LogError("[Coop] Return to main menu save failed: " + _mainMenuNativeSave.Failure);
            }
            finally
            {
                try { sameApproval = CanWriteMainMenuNativeSave(approved); }
                finally
                {
                    if (ReferenceEquals(_activeMainMenuExitApproval, approved)) _waitingForOwnSave = false;
                    GameMenuPause.EndOwnSaveHold(restorePause: sameApproval && !saved, owner: approved);
                }
            }
            if (!sameApproval)
                RejectMainMenuExitApproval(approved);
            else if (!saved)
                AbortLeaveWorld("Could not confirm the world was saved. You have not left.", returningToMenu: true);
        }

        private void AbortLeaveWorld(string error, bool returningToMenu)
        {
            _leavingWorld = false;
            _returningToMainMenu = _mainMenuExitCommitted = false;
            _activeMainMenuExitApproval = null;
            _mainMenuNativeSave = null;
            if (returningToMenu) MainMenuExitError = error;
            Reconnect?.Cancel();
            if (!PlayingCoop) GameMenuPause.ReturnToSolo();
            Notice(error);
            Plugin.Logger.LogWarning("[Coop] " + error);
        }
    }
}
