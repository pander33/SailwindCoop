using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        // Presentation requests never open the legacy F8 window. The attached native page
        // consumes them once it is ready; F8 is still an explicit fallback for broken layouts.
        private void RequestNativeJoinPresentation()
        {
            if (_gameMenu != null) _gameMenu.RequestJoinPresentation();
            else ShowManualFallback();
        }

        internal void ShowManualFallback()
        {
            ShowToast("The native Co-op menu is unavailable. Use " +
                CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + " to open the fallback window.", 8f);
        }

        private void ClearNativeJoinPresentation() => _gameMenu?.ClearJoinPresentation();
        internal bool JoinPresentationSceneStable => !_discardDedicatedWorldOnLoadEnd &&
            !_loadingDedicatedStagedWorld && !BorrowedTitleHoldsSaves;

#if EMBEDDED_HOST
        internal void DismissHostThisGameFailurePresentation()
        {
            if (GameState.playing || HostThisGameStage != HostThisGameStage.Failed) return;
            CancelHostThisGameForTitleAction();
            // Never tear down a retained recovery world merely to dismiss an old message.
            if (_ownerJoin == null && !IsDedicatedActive) JoinFailure = "";
            ClearNativeJoinPresentation();
        }
#endif
        private void FinishNativeJoinPresentation()
        {
            // A presentation error cannot abort gameplay publication or owner guest admission.
            try { _gameMenu?.FinishJoinPresentation(); }
            catch (System.Exception e) { Plugin.Logger?.LogWarning("[GameMenu] Could not close join progress: " + e.Message); }
        }

        internal bool HostThisGameTransitionVisible
        {
            get
            {
#if EMBEDDED_HOST
                var stage = HostThisGameStage;
                // The question about the friends' progress is a title page, so the title stays usable for it.
                return stage != HostThisGameStage.Idle && stage != HostThisGameStage.Failed && stage != HostThisGameStage.AskingCarryover;
#else
                return false;
#endif
            }
        }

#if EMBEDDED_HOST
        private bool _hostingProgressWasVisible;
        private GUIStyle _hostingProgressLabel;
        private GUIStyle _hostingProgressCancel;
        private void TickHostThisGamePresentation()
        {
            if (HostThisGameTransitionVisible)
            {
                _hostingProgressWasVisible = true;
                // Release the manually opened fallback when a confirmed host transition starts.
                if (_menuUI != null && _menuUI.Visible) _menuUI.Visible = false;
                if (AvatarMenuOpen) CloseAvatarMenu();
            }
            else if (_hostingProgressWasVisible)
            {
                _hostingProgressWasVisible = false;
                if (HostThisGameStage == HostThisGameStage.Failed) RequestNativeJoinPresentation();
                else ClearNativeJoinPresentation();
            }
            // Until it is answered the question comes back, also after its page was closed some other way.
            if (HostThisGameStage == HostThisGameStage.AskingCarryover && _gameMenu?.Open != true && _menuUI?.Visible != true)
                RequestNativeJoinPresentation();
        }

        // Leave the actual title and the game's own loading/fade visuals visible. A small
        // caption uses the native menu typeface without taking ownership of its pages,
        // scene, cursor, clock or title-readiness predicate.
        private void DrawHostThisGameTransition()
        {
            var stage = HostThisGameStage;
            if (stage == HostThisGameStage.Idle || stage == HostThisGameStage.Failed || stage == HostThisGameStage.AskingCarryover) return;
            var color = GUI.color;
            var depth = GUI.depth;
            try
            {
                GUI.depth = -1000;
                if (_hostingProgressLabel == null)
                {
                    _hostingProgressLabel = new GUIStyle(GUI.skin.label) {
                        alignment = TextAnchor.MiddleCenter, wordWrap = true, richText = false
                    };
                    _hostingProgressLabel.normal.textColor = new Color(.97f, .94f, .85f);
                    _hostingProgressCancel = new GUIStyle(_hostingProgressLabel);
                    _hostingProgressCancel.normal.background = null;
                    _hostingProgressCancel.hover.background = null;
                    _hostingProgressCancel.active.background = null;
                    _hostingProgressCancel.focused.background = null;
                    _hostingProgressCancel.hover.textColor = Color.white;
                    _hostingProgressCancel.active.textColor = new Color(.87f, .78f, .59f);
                }
                // The native TextMesh font appears as soon as the real menu binds after the
                // reload. The stock GUI font is a safe temporary fallback during scene loading.
                Font nativeFont = _gameMenu?.HostTransitionFont;
                _hostingProgressLabel.font = nativeFont;
                _hostingProgressCancel.font = nativeFont;
                _hostingProgressLabel.fontSize = Mathf.Clamp(Mathf.RoundToInt(Screen.height * .033f), 18, 30);
                _hostingProgressCancel.fontSize = Mathf.Max(14, _hostingProgressLabel.fontSize - 4);
                string message = stage == HostThisGameStage.ReturningToTitle ? "Reloading your game..." : HostThisGameStatus;
                if (stage == HostThisGameStage.JoiningOwner) message = "Loading your hosted game...";
                float width = Mathf.Min(700f, Screen.width - 24f);
                float lineHeight = _hostingProgressLabel.fontSize * 2f;
                var caption = new Rect((Screen.width - width) / 2f, Screen.height * .79f, width, lineHeight);
                var shadow = new Rect(caption.x + 2f, caption.y + 2f, caption.width, caption.height);
                GUI.color = new Color(0f, 0f, 0f, .9f);
                GUI.Label(shadow, message, _hostingProgressLabel);
                GUI.color = Color.white;
                GUI.Label(caption, message, _hostingProgressLabel);
                // Only the pre-start import has a safe scoped cancellation. Never offer it
                // during the native save/departure or after the canonical owner starts joining.
                if (stage == HostThisGameStage.Importing || stage == HostThisGameStage.Starting)
                {
                    var cancel = new Rect((Screen.width - 160f) / 2f, caption.yMax + 2f, 160f, 30f);
                    GUI.color = new Color(0f, 0f, 0f, .9f);
                    GUI.Label(new Rect(cancel.x + 2f, cancel.y + 2f, cancel.width, cancel.height), "Cancel", _hostingProgressCancel);
                    GUI.color = Color.white;
                    if (GUI.Button(cancel, "Cancel", _hostingProgressCancel)) TryCancelHostThisGamePresentation();
                }
            }
            finally { GUI.color = color; GUI.depth = depth; }
        }
#endif
    }

    internal sealed partial class GameMenuUI
    {
        internal Font HostTransitionFont => _body != null ? _body.font : _pauseBody != null ? _pauseBody.font : null;

        private bool _joinPresentationRequested;
        private bool _presentingJoinPage;
        private bool _automaticJoinPage;

        internal void RequestJoinPresentation() => _joinPresentationRequested = true;
        internal void ClearJoinPresentation() => _joinPresentationRequested = false;

        internal void FinishJoinPresentation()
        {
            ClearJoinPresentation();
            if (!_automaticJoinPage) return;
            _automaticJoinPage = false;
            // A successful fast reconnect can stay in the same scene. Do not leave an
            // automatically opened pause page over a now-playable world.
            if (_place == Place.World && _menu != null && GameState.playing &&
                !GameState.currentlyLoading && GameMenuPause.HasOpenWorldMenu(_menu))
            {
                ClosePage();
                Invoke("SettingsToGame");
            }
        }

        private void TickJoinPresentation()
        {
            if (!_joinPresentationRequested || _coop.HostThisGameTransitionVisible) return;
            if (!_coop.JoinPresentationSceneStable || GameState.currentlyLoading || GameState.changingStartRegion || _coop.LeavingWorld ||
                _coop.SavingBeforeJoin || _coop.ReturningToMainMenu || GameState.recovering ||
                GameState.currentShipyard != null || _coop.AvatarMenuOpen) return;
            if (_broken)
            {
                ClearJoinPresentation();
                _coop.ShowManualFallback();
                return;
            }
            if (_menu == null || _page == null || IsMenuAnimating(_menu) || Time.unscaledTime < _boundAt + 1f)
                return;
            if (Open)
            {
                if (GameState.playing ? _place != Place.World : _place != Place.Title) return;
                if (_settings != null && _settings.Open) _settings.ClosePage();
                if (_window.Visible) _window.HideForNativeJoinPresentation();
                ClearJoinPresentation();
                _refreshAt = 0f;
                return;
            }
            if (!GameState.playing)
            {
                // Do not open over New/Continue/Settings or disable startUI prematurely.
                if (!IsNativeTitleReady(_menu)) return;
                if (_window.Visible) _window.HideForNativeJoinPresentation();
                OpenTitle();
                if (_place == Place.Title) ClearJoinPresentation();
                return;
            }
            if (!_showNativeSettings.Available || !_hideNativeSettings.Available)
            {
                ClearJoinPresentation();
                _coop.ShowManualFallback();
                return;
            }
            // Transfer a manually initiated F8 action into the actual native pause page.
            // Do not consume the existing save-and-join confirmation as if the player backed out.
            if (_window.ManualFallbackOverOtherWorldCursor && !_pauseOpen && !GameMenuPause.HasOpenWorldMenu(_menu))
                return; // Keep a deliberate fallback open over e.g. the market until its caller leaves it.
            _presentingJoinPage = true;
            try
            {
                if (_window.Visible) _window.HideForNativeJoinPresentation();
                if (!_pauseOpen)
                {
                    if (GameMenuPause.HasOpenWorldMenu(_menu)) OnGameOpenedMenu(_menu);
                    else if (!GameState.inCursorMenu) Invoke("GameToSettings");
                }
                if (!_pauseOpen) return; // Another native cursor UI may still be open.
                OpenWorldFromPauseMenu();
                if (_place == Place.World)
                {
                    _automaticJoinPage = true;
                    ClearJoinPresentation();
                }
            }
            finally { _presentingJoinPage = false; }
        }
    }
}
