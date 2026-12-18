using System;
using System.Collections;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal enum MainMenuExitMode { Solo, ClassicHost, ClassicGuest, EmbeddedHost, DedicatedGuest }

    public sealed partial class CoopBehaviour
    {
        private bool _returningToMainMenu, _mainMenuExitCommitted;
        private SavePatches.MenuWorldSave _mainMenuNativeSave;
        internal bool ReturningToMainMenu => _returningToMainMenu;
        private bool MainMenuNativeSaveCommitted => _returningToMainMenu && _mainMenuNativeSave != null &&
            _mainMenuNativeSave.Finished && _mainMenuNativeSave.Written && _mainMenuNativeSave.Failure.Length == 0 &&
            _mainMenuNativeSave.Slot == SaveSlots.currentSlot && !SavePatches.WorldSaveBusy;
        internal string MainMenuExitError { get; private set; } = "";

        internal MainMenuExitMode CurrentMainMenuExitMode
        {
            get
            {
                // A Dedicated admin or bubble physics leader is not a server host.
                if (IsBubbleHosting) return MainMenuExitMode.EmbeddedHost;
                if (IsDedicatedWorldContext || _loadedDedicatedWorldCopy) return MainMenuExitMode.DedicatedGuest;
                if (Net?.Role == Role.Host) return MainMenuExitMode.ClassicHost;
                return _inHostWorldCopy || Net?.Role == Role.Client
                    ? MainMenuExitMode.ClassicGuest : MainMenuExitMode.Solo;
            }
        }

        internal void ClearMainMenuExitError() => MainMenuExitError = "";

        private bool MainMenuExitBlocked() =>
            HasPendingWorldJoin || ClientAwaitingWorldSync || _discardDedicatedWorldOnLoadEnd ||
            _loadingDedicatedStagedWorld || !GameState.playing || GameState.currentlyLoading ||
            GameState.changingStartRegion || GameState.recovering || GameState.inBed != null || GameState.sleeping ||
            GameState.currentShipyard != null || GameState.waitingForShift || SaveTransferSync.HostSaveBusy();

        internal bool TryReturnToMainMenu(MainMenuExitMode confirmedMode, out string error)
        {
            error = "";
            if (_leavingWorld || _waitingForOwnSave || MainMenuExitBlocked())
            {
                error = "Wait for loading, recovery or saving to finish. Leave bed or shipyard and try again.";
                return false;
            }
            if (CurrentMainMenuExitMode != confirmedMode)
            {
                error = "The session changed. Check who will leave before confirming again.";
                return false;
            }

            ClearMainMenuExitError();
            _returningToMainMenu = true;
            _leavingWorld = true;
            StartCoroutine(ReturnToMainMenu(confirmedMode));
            return true;
        }

        private IEnumerator ReturnToMainMenu(MainMenuExitMode mode)
        {
            // Let the confirmation page become a non-interactive progress page before saving.
            yield return null;
            if (mode != CurrentMainMenuExitMode || MainMenuExitBlocked())
            {
                AbortLeaveWorld("The world is busy or the session changed. Try again.", returningToMenu: true);
                yield break;
            }

            if (mode == MainMenuExitMode.Solo || mode == MainMenuExitMode.ClassicHost)
            {
                // The native atomic write, including the Classic/solo save slot, must
                // finish before anyone disconnects. Never accept a previous save as proof.
                yield return SaveLocalWorldForMainMenu();
                if (!_returningToMainMenu) yield break;
            }
            else if (mode == MainMenuExitMode.EmbeddedHost)
            {
                bool syncVanilla = Plugin.Cfg?.AutoSyncEmbeddedWorldOnStop?.Value ?? true;
                // The in-process server flushes the owner's live state in either
                // kind of Embedded world. Its optional vanilla export uses the scene
                // overlay only when the owner still occupies their original slot scene.
                if (!EmbeddedHost.TrySaveAndStopForMainMenu(
                        Dedicated, syncVanilla, useLiveVanillaScene: IsInOwnHostedBubbleWorld, out string saveError))
                {
                    Plugin.Logger.LogError("[Coop] Return to main menu could not save the embedded world: " + saveError);
                    string message = saveError == WorldServer.WorldServerHost.PendingDiceExportMessage
                        ? "Finish or cancel the staked dice game and wait for any refunds, then return to the main menu. You have not left."
                        : saveError?.IndexOf(AtomicSaveFile.PreparedSlot.StaleSlotMessage, StringComparison.Ordinal) >= 0
                        ? "The vanilla save slot changed and was not overwritten. Your hosted session is still open."
                        : "Could not save the hosted world. Check the game log and try again.";
                    AbortLeaveWorld(message, returningToMenu: true);
                    yield break;
                }
            }
            else if (mode == MainMenuExitMode.ClassicGuest)
            {
                // After a disconnected guest changes slots, this borrowed scene no longer owns
                // the selected profile. Leave without writing it; a connected guest still fails closed.
                if (!TryPreserveClassicGuestProfile())
                {
                    AbortLeaveWorld("Could not save your character profile. You have not left.", returningToMenu: true);
                    yield break;
                }
            }
            // A Dedicated guest sends the normal departure character snapshot.
            // Do not save its borrowed world into the local single-player slot.

            _mainMenuExitCommitted = true;
            Reconnect?.Cancel();
            _activeJoinTarget = _retryJoinTarget = null;
            _retryJoinIsDedicated = false;
            _dedicatedPasscode = "";
            NeedsPasscodePrompt = PasscodePromptWrongAttempt = false;
            JoinFailure = "";
            ForgetSteamJoinRequests();
            if (_menuUI != null) _menuUI.Visible = false;
            yield return LeaveWorld(null);
            ForgetSteamJoinRequests();
        }

        private void ForgetSteamJoinRequests()
        {
            _steamJoinHost = 0UL;
            _steamDedicatedTarget = default(JoinLinkTarget);
            SteamLink.TakeJoinRequest();
            SteamLink.TakeDedicatedJoinRequest(out _);
        }

        private IEnumerator SaveLocalWorldForMainMenu()
        {
            bool saved = false;
            GameMenuPause.BeginOwnSaveHold();
            _waitingForOwnSave = true;
            try
            {
                try { _mainMenuNativeSave = SavePatches.StartMenuWorldSave(); }
                catch (Exception e) { Plugin.Logger.LogError("[Coop] Could not start the main-menu world save: " + e); }
                for (float t = 0f; t < 30f && _mainMenuNativeSave != null &&
                     (!_mainMenuNativeSave.Finished || SavePatches.WorldSaveBusy); t += Time.unscaledDeltaTime)
                    yield return null;

                saved = MainMenuNativeSaveCommitted;
                if (!saved && !string.IsNullOrEmpty(_mainMenuNativeSave?.Failure))
                    Plugin.Logger.LogError("[Coop] Return to main menu save failed: " + _mainMenuNativeSave.Failure);
            }
            finally
            {
                _waitingForOwnSave = false;
                GameMenuPause.EndOwnSaveHold(restorePause: !saved);
            }
            if (!saved)
                AbortLeaveWorld("Could not confirm the world was saved. You have not left.", returningToMenu: true);
        }

        private void AbortLeaveWorld(string error, bool returningToMenu)
        {
            _leavingWorld = false;
            _returningToMainMenu = _mainMenuExitCommitted = false;
            _mainMenuNativeSave = null;
            if (returningToMenu) MainMenuExitError = error;
            Reconnect?.Cancel();
            if (!PlayingCoop) GameMenuPause.ReturnToSolo();
            Notice(error);
            Plugin.Logger.LogWarning("[Coop] " + error);
        }
    }
}
