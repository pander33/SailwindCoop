using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>A button of the co-op page: a copy of a game button whose script was swapped for this one.</summary>
    internal sealed class CoopMenuButton : GoPointerButton
    {
        internal Action Pressed;

        // MouseButtonPointer calls this for the cursor of the game's menus.
        public override void OnActivate()
        {
            var coop = CoopBehaviour.Instance;
            if (coop != null && (coop.ModalOverlayOpen || coop.ReturningToMainMenu || coop.HostThisGameTransitionVisible)) return;
            Action pressed = Pressed;
            if (pressed != null) PatchGuard.Run(pressed, e => Plugin.Logger.LogWarning("[GameMenu] " + e));
        }
    }

    /// <summary>
    /// The co-op session in the game's own menu, built from copies of its buttons and texts: a
    /// <b>Co-op</b> button on the title screen opens a page to join a crew, and one in the Escape
    /// menu of a loaded world opens the same page to host that world and to see and end a session.
    /// The page reads and changes the session through <see cref="CoopMenuUI"/>, so it does what the
    /// F8 window does and shows what that window would be opened for; the window stays for the
    /// rarely changed settings. What is shown is worked out from the session every refresh.
    /// </summary>
    internal sealed partial class GameMenuUI
    {
        private enum Place { Closed, Title, World }

        private struct Entry
        {
            internal string Label;
            internal Action Action;
            internal bool Enabled, AdminRecord;
            internal string AdminSubtitle, AdminGroup;
            internal Entry(string label, Action action, bool enabled = true) { Label = label; Action = action; Enabled = enabled; AdminRecord = false; AdminSubtitle = AdminGroup = null; }
        }

        private sealed class Row
        {
            internal GameObject Root;
            internal CoopMenuButton Button;
            internal TextMesh Text;
            internal Color Color;
            internal Action Action;
        }

        private const int Rows = 5, PauseRows = 6;
        private const int BodyLines = 4, BodyWidth = 48, RowWidth = 37, FieldLength = 64, AddressFieldLength = 128;
        private const int MaxFailures = 3;
        // The page is a copy of the game's recovery page; these places on it were tried in game 0.39.
        private const float BodyY = 1.25f, FirstRowY = 0.82f, RowStep = 0.255f, PrimaryY = -0.48f, BackY = -0.82f, FrontZ = -0.10f;
        private const float LabelZ = -0.06f, VersionX = -0.84f, VersionY = -0.88f, VersionScale = 0.0095f;
        // A compact pair on the right of native Back keeps the version out
        // of the middle of the footer. Text is anchored by its right edge,
        // so a wider version string grows away from the teleport button.
        private const float TeleportFooterX = 0.69f, TeleportFooterWidth = 0.42f, VersionFooterGap = 0.04f;
        private const float VersionFooterRightX = TeleportFooterX - TeleportFooterWidth * 0.5f - VersionFooterGap;
        private const float VersionFooterScale = 0.0085f;
        private const float BodyScale = 0.013f;
        private const float PauseBodyY = 1.40f, PauseBodyScale = 0.013f;
        // Host setup always has five rows. Its compact, top-anchored caption must fit above row zero.
        private const int HostSetupBodyLines = 3;
        private const float HostSetupBodyY = 1.30f, HostSetupBodyScale = 0.0115f;
        // Legacy 0.14.x character prompt has 1-2 bottom-aligned rows; compact top-anchored layout fits
        // the question, 4 currencies, belt count, up to 5 unknown prefabs, or a full unreadable reason.
        private const int LegacyPromptBodyLines = 8, LegacyPromptBodyWidth = 54;
        private const float LegacyPromptBodyY = 1.30f, LegacyPromptBodyScale = 0.0112f;

        internal static readonly Color InkColor = Color.black;
        internal static readonly Color HintInkColor = Color.black;
        internal static readonly Color VersionInkColor = new Color(0f, 0f, 0f, 0.72f);

        private struct ScrollMatEntry
        {
            internal Material Copy;
            internal Color BaseColor;
        }

        private static readonly FieldInfo AnimsPlaying = AccessTools.Field(typeof(StartMenu), "animsPlaying");
        private static readonly MethodInfo MoveToPlayer = AccessTools.Method(typeof(StartMenu), "MoveMenuToPlayer");
#if EMBEDDED_HOST
        private static readonly MethodInfo LoadNativeSlot = AccessTools.Method(typeof(StartMenu), "LoadGame", new[] { typeof(int) });
#endif
        private static FieldInfo NightLightField;
        private static bool _nightLightPatched;
        private NativeSettingsPageToggle _showNativeSettings, _hideNativeSettings;
        private bool _nativeSettingsFailureReported;

        private readonly CoopBehaviour _coop;
        private readonly CoopMenuUI _window;
        private readonly Action _togglePause;
        private readonly Dictionary<Material, ScrollMatEntry> _scrollBgMats = new Dictionary<Material, ScrollMatEntry>();
        private float _lastScrollNight = -1f;
        private GameCoopSettingsUI _settings;

        private StartMenu _menu;
        private GameObject _kit, _startUI, _settingsUI, _recoveryUI, _confirmQuitUI, _page, _pausePage, _pauseBack, _titleEntry;
        private TextMesh _body, _pauseTitle, _pauseBody;
        private TextAnchor _bodyAnchor;
        private bool _hostSetupLayout;
        private bool _legacyPromptLayout;
        private readonly Row[] _rows = new Row[Rows];
        private readonly Row[] _pauseRows = new Row[PauseRows];
        private Row _primary;
#if EMBEDDED_HOST
        private Row _hostPrimary;
        private Entry _hostPrimaryEntry;
        private float _singlePrimaryWidth;
#endif

        private Row _teleportFooter;
        private Row _exitFooter;
        private Entry _footerExit;
        private bool _titleActions;
        private int _titleRowCount;
        private Entry _footerTeleport;
        private Transform _versionLabel;

        private Place _place = Place.Closed;
        private bool _pauseOpen;
        private MainMenuExitApproval _confirmMainMenuExit;
        private string _mainMenuPromptError = "";
        private bool _quitOpenedFromPause;
        private int _lastPauseRowCount = -1;
        private float _pauseRefreshAt;
        private bool _typing;
        private string _typedText = "";
        private string _passcodeText = "";
        private int _typingEndedFrame = -1;
        private bool _confirmEndSession;
        private WorldServer.WorldServerHost _confirmEndServer;
        private DedicatedClientSession _confirmEndClient;
        private long _confirmEndJoinTicket;
        private ulong _confirmEndSessionId;
        private sealed class VersionMismatchPrompt
        {
            internal string ServerName = "";
            internal string Reason = "";
            internal string TargetVersion = "";
        }

        private bool _serversSubPageOpen;
        private int _serversPageIndex;
        private VersionMismatchPrompt _versionMismatchPrompt;
        private SteamInvitePicker _steamInvites;
        private int _spawnPageIndex;
        private SpawnOptionsMsg _activeSpawnOptions;
        // A join confirmed in a world goes on from the title screen; the page is opened there again.
        private bool _reopenTitle;
        private float _bindAt, _boundAt, _refreshAt;
        private bool _broken, _layoutWarned;
        private bool _poseSyncedWhilePaused;
        private bool _worldOpenedViaMenuPause;
        private int _failures;

        public GameMenuUI(CoopBehaviour coop, CoopMenuUI window)
        {
            _coop = coop;
            _window = window;
            _togglePause = coop.ToggleWorldPause;
            _crew = new CrewMenu(new CrewHost(this), roster =>
                _coop.EmbeddedHost?.UsesHostCrewWallet(_coop.Dedicated, roster.CrewId, roster.LocalPlayerId) == true);
            _settings = new GameCoopSettingsUI(coop, window, ReturnFromSettingsToCoopPage, RegisterScrollBackground);
        }

        public bool Open => _place != Place.Closed;

        internal bool WorldMenuOpen => GameState.playing && (_pauseOpen || _place == Place.World || (_settings != null && _settings.Open) ||
            (_settingsUI != null && _settingsUI.activeInHierarchy) ||
            (_recoveryUI != null && _recoveryUI.activeInHierarchy) ||
            (_confirmQuitUI != null && _confirmQuitUI.activeInHierarchy));

        // Patch: Escape on the page

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(StartMenu), "LateUpdate", Type.EmptyTypes, method => harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(GameMenuUI), nameof(MenuKeyPrefix)),
                postfix: new HarmonyMethod(typeof(GameMenuUI), nameof(KeepWorldMenuInView))));
            hooks.Install(typeof(StartMenu), "GameToSettings", Type.EmptyTypes, method => harmony.Patch(method,
                postfix: new HarmonyMethod(typeof(GameMenuUI), nameof(AfterGameToSettings))));
            hooks.Install(typeof(StartMenu), "SettingsToGame", Type.EmptyTypes, method => harmony.Patch(method,
                postfix: new HarmonyMethod(typeof(GameMenuUI), nameof(AfterSettingsToGame))));
            hooks.Install(typeof(StartMenu), "ButtonClick", new[] { typeof(StartMenuButtonType) }, method => harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(GameMenuUI), nameof(BeforeMenuButtonClick))));
#if EMBEDDED_HOST
            // Bind the methods that actually begin a native title transition, not the
            // earlier menu/slot/region-selection clicks which the player may back out of.
            hooks.Install(typeof(StartMenu), "LoadGame", new[] { typeof(int) }, method => harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(GameMenuUI), nameof(BeforeNativeContinue)),
                postfix: new HarmonyMethod(typeof(GameMenuUI), nameof(AfterNativeTitleLoad))));
            hooks.Install(typeof(StartMenu), "StartNewGame", Type.EmptyTypes, method => harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(GameMenuUI), nameof(BeforeNativeNew)),
                postfix: new HarmonyMethod(typeof(GameMenuUI), nameof(AfterNativeNew))));
#endif
            PatchHealth.Report("Game menu", hooks);

            // Keep Sailwind's native UINightLight white while any 3D co-op page is open at night,
            // matching vanilla StartMenu.settingsUI instead of dimming buttons and text.
            try
            {
                Type nightLightType = AccessTools.TypeByName("UINightLight");
                MethodInfo nightUpdate = nightLightType != null ? AccessTools.Method(nightLightType, "Update", Type.EmptyTypes) : null;
                NightLightField = nightLightType != null ? AccessTools.Field(nightLightType, "light") : null;
                if (nightUpdate != null && NightLightField != null)
                {
                    harmony.Patch(nightUpdate, postfix: new HarmonyMethod(typeof(GameMenuUI), nameof(AfterUINightLightUpdate)));
                    _nightLightPatched = true;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[GameMenu] UINightLight.Update not hooked: " + e.Message);
            }

            // The game's key bindings (GameInput, in Oculus.VR) do not look
            // at its menus: F presses the button under the cursor, C switches the camera. While an
            // address is typed on the page they read nothing.
            Type keys = AccessTools.TypeByName("GameInput");
            foreach (string name in new[] { "GetKeyDown", "GetKey", "GetKeyUp" })
                InstallInputPrefix(name, nameof(KeyPrefix), new[] { typeof(InputName) });
            // Swimming also reads the primary stick directly. The menu pointer uses the secondary stick.
            InstallInputPrefix("GetPrimaryVertical", nameof(PrimaryVerticalPrefix), Type.EmptyTypes);

            void InstallInputPrefix(string name, string prefix, Type[] args)
            {
                try
                {
                    MethodInfo method = keys != null ? AccessTools.Method(keys, name, args) : null;
                    if (method == null) throw new MissingMethodException("GameInput", name);
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(GameMenuUI), prefix));
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[GameMenu] GameInput." + name + " not hooked: " + e.Message);
                }
            }
        }

        private static bool KeyPrefix(InputName __0, ref bool __result)
        {
            // Called many times a frame: a plain try instead of a guard that allocates.
            try
            {
                var coop = CoopBehaviour.Instance;
                bool modalOpen = coop != null && (coop.ModalOverlayOpen || coop.HostThisGameTransitionVisible);
                bool gameMenuTyping = coop != null && coop.GameMenu != null && coop.GameMenu.Typing;
                if (!CoopKeybinds.SuppressGameplayInput &&
                    !(coop?.ReturningToMainMenu ?? false) &&
                    !modalOpen &&
                    !gameMenuTyping &&
                    !(IsMovementKey(__0) && GameMenuPause.HoldsMovement)) return true;
            }
            catch { return true; }
            __result = false;
            return false;
        }

        private static bool PrimaryVerticalPrefix(ref float __result)
        {
            try
            {
                if (!GameMenuPause.HoldsMovement && CoopBehaviour.Instance?.HostThisGameTransitionVisible != true) return true;
            }
            catch { return true; }
            __result = 0f;
            return false;
        }

        private static bool IsMovementKey(InputName key)
        {
            switch (key)
            {
                case InputName.MoveUp:
                case InputName.MoveDown:
                case InputName.MoveLeft:
                case InputName.MoveRight:
                case InputName.Run:
                case InputName.Walk:
                case InputName.Jump:
                case InputName.Crouch:
                    return true;
                default:
                    return false;
            }
        }

        internal bool Typing => _place != Place.Closed && (_typing || HelpRequestTypingActive || _adminTypingSubmit != null || (_adminScope != null && _typingEndedFrame == Time.frameCount) || _crew.Editing || _window.ViewNeedsPasscode || _coop.NeedsPasscodePrompt || (_settings != null && _settings.TypingName));

        // The game reads Escape here and, with none of its own pages open, would open its menu again
        // over the page. Escape closes the page and the menu together, as on the game's other pages.
        private static bool MenuKeyPrefix()
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                return coop == null || coop.GameMenu == null || !coop.GameMenu.TakeMenuKey();
            }
            catch (Exception e) { Report(e); return true; }
        }

        private static void KeepWorldMenuInView()
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null && coop.GameMenu != null) coop.GameMenu.RefreshWorldMenu();
            }
            catch (Exception error) { Report(error); }
        }

        private static void AfterUINightLightUpdate(object __instance)
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop?.GameMenu?.WorldMenuOpen != true || __instance == null) return;
                if (NightLightField?.GetValue(__instance) is Light uiLight && uiLight != null)
                    uiLight.color = Color.white;
            }
            catch { }
        }

        private static void AfterGameToSettings(StartMenu __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null && coop.GameMenu != null) coop.GameMenu.OnGameOpenedMenu(__instance);
            }
            catch (Exception error) { Report(error); }
        }

        private static void AfterSettingsToGame(StartMenu __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null && coop.GameMenu != null) coop.GameMenu.OnGameClosedMenu(__instance);
            }
            catch (Exception error) { Report(error); }
        }

#if EMBEDDED_HOST
        private static bool BeforeNativeContinue(int __0)
        {
            var coop = CoopBehaviour.Instance;
            try { if (coop != null && !coop.AllowHostThisGameNativeLoad(true, __0)) return false; }
            catch (Exception error) { Report(error); return coop?.HostThisGameTransitionVisible != true; }
            try { return coop?.GameMenu?.AskBeforeNativeLoad(__0) != true; }
            catch (Exception error) { Report(error); return true; }
        }

        private static bool BeforeNativeNew()
        {
            var coop = CoopBehaviour.Instance;
            try { return coop == null || coop.AllowHostThisGameNativeLoad(false, 0); }
            catch (Exception error) { Report(error); return coop?.HostThisGameTransitionVisible != true; }
        }

        private static void AfterNativeNew(bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { CoopBehaviour.Instance?.CloseHostedSlotForNewGame(); }
            catch (Exception error) { Report(error); }
            AfterNativeTitleLoad(__runOriginal);
        }

        // Both native methods return void after scheduling the accepted transition.
        // Leave the native operation in charge; a suppressed call is not a decision to load.
        private static void AfterNativeTitleLoad(bool __runOriginal)
        {
            if (!__runOriginal) return;
            try
            {
                var coop = CoopBehaviour.Instance;
                coop?.CancelHostThisGameForNativeLoad();
                if (coop != null && !coop.ClientAwaitingWorldSync) coop.GameMenu?.ClearJoinPresentation();
            }
            catch (Exception error) { Report(error); }
        }
#endif

        private static bool BeforeMenuButtonClick(StartMenu __instance, StartMenuButtonType __0)
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                return coop == null || coop.GameMenu == null || coop.GameMenu.HandleMenuButtonClick(__instance, __0);
            }
            catch (Exception error) { Report(error); return true; }
        }

        private static void PlayUiSound(UISounds sound)
        {
            if (UISoundPlayer.instance != null)
                UISoundPlayer.instance.PlayUISound(sound, 1f, 1.1f);
        }

        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[GameMenu] " + error); } catch { }
        }

        private bool TakeMenuKey()
        {
            if (!Input.GetKeyDown("escape") && !Input.GetKeyDown("f10") && !Input.GetKeyDown(KeyCode.JoystickButton6)) return false;
            if (HandleAdminWindowEscape()) return true;
            if (CoopKeybinds.SuppressGameplayInput || _coop.ModalOverlayOpen || _coop.AvatarConsumedEscapeThisFrame ||
                _coop.ReturningToMainMenu || _coop.HostThisGameTransitionVisible) return true;
            if (_pauseOpen && GameState.playing)
            {
                if (_confirmMainMenuExit != null)
                {
                    CancelMainMenuExit();
                    return true;
                }
                ClosePausePage();
                Invoke("SettingsToGame");
                return true;
            }
            if (_settings != null && _settings.Open && GameState.playing)
            {
                if (_settings.ConsumeEscape()) return true;
                _settings.ClosePage();
                ClosePage();
                Invoke("SettingsToGame");
                return true;
            }
            if (_place != Place.World || _page == null || !_page.activeSelf) return false;
            // This Escape only ended the typing (read earlier in the frame, in Update).
            if (_typingEndedFrame == Time.frameCount) return true;
            if (BackAdminTools()) return true;
            ClosePage();
            Invoke("SettingsToGame");
            return true;
        }

        private void OnGameOpenedMenu(StartMenu menu)
        {
            if (_broken || menu == null || !GameState.playing || GameState.currentlyLoading || !GameState.inCursorMenu) return;
            if (_menu == null && !BindMenu(menu)) return;
            if (_menu != menu || _pausePage == null) return;
            if (!_showNativeSettings.Available || !_hideNativeSettings.Available)
            {
                // Leave the stock menu open when its private page-boundary shape is unsupported.
                ReportNativeSettingsFault(new MissingMethodException("StartMenu", "settings page toggles"));
                return;
            }
            _quitOpenedFromPause = false;
            if (_settingsUI != null) _settingsUI.SetActive(false);
            OpenPausePage();
        }

        private void OnGameClosedMenu(StartMenu menu)
        {
            if (menu == null || menu != _menu) return;
            _quitOpenedFromPause = false;
            ClosePausePage();
            if (_settings != null && _settings.Open) _settings.ClosePage();
            if (_place == Place.World) ClosePage();
            if (!_coop.CoopMenuOpen && _coop.AvatarMenuOpen) _coop.CloseAvatarMenu();
        }

        private bool HandleMenuButtonClick(StartMenu menu, StartMenuButtonType button)
        {
            if (_coop.ReturningToMainMenu || _coop.HostThisGameTransitionVisible) return false;
            if (_broken || _menu == null || menu != _menu || !GameState.playing || GameState.currentlyLoading || _pausePage == null)
                return true;
            if (IsMenuAnimating(menu) || !_showNativeSettings.Available || !_hideNativeSettings.Available) return true;

            if (button == StartMenuButtonType.QuitMenu)
            {
                if (_settingsUI != null && _settingsUI.activeInHierarchy) _quitOpenedFromPause = false;
                return true;
            }
            if (button == StartMenuButtonType.Back)
            {
                if (_confirmQuitUI != null && _confirmQuitUI.activeInHierarchy && _quitOpenedFromPause)
                {
                    _quitOpenedFromPause = false;
                    PlayUiSound(UISounds.buttonBack);
                    _confirmQuitUI.SetActive(false);
                    OpenPausePage();
                    return false;
                }
                if (_recoveryUI != null && _recoveryUI.activeInHierarchy)
                {
                    PlayUiSound(UISounds.buttonBack);
                    // Consume this Back even on a partial failure: vanilla can see the newly
                    // activated settings page and resume the game during the same click.
                    SwapNativeSettingsPage(visible: true, () => Invoke("DisableRecoveryMenu"));
                    return false;
                }
                if (_settingsUI != null && _settingsUI.activeInHierarchy)
                {
                    PlayUiSound(UISounds.buttonBack);
                    SwapNativeSettingsPage(visible: false, OpenPausePage);
                    return false;
                }
            }
            return true;
        }

        // Tick

        public void Tick()
        {
            if (_broken) { TickJoinPresentation(); return; }
            try
            {
                TickDetachedSupportTeleport();
                TickDetachedRosterMove();
                Bind();
                if (_menu == null) { Forget(); TickJoinPresentation(); return; }
                if (!_coop.HostThisGameTransitionVisible) _settings?.Tick();
                // Joined, or the confirmed join never left the world (its save failed): nothing to reopen for.
                if (_coop.ClientJoined || (GameState.playing && !_coop.LeavingWorld && !_coop.SavingBeforeJoin &&
                                           !_coop.HasPendingWorldJoin && !_window.JoinConfirmationAccepted))
                    _reopenTitle = false;
                // Main menu relies on GameState.inCursorMenu and MouseLook.cursorEnabled for 3D UI clicks,
                // except while StartMenu animations or New Game camera transitions are active.
                if (!GameState.playing && !GameState.currentlyLoading && !GameState.changingStartRegion &&
                    GameState.newGameRegion == PortRegion.none &&
                    !IsMenuAnimating(_menu) && !_coop.ModalOverlayOpen &&
                    (_settings == null || !_settings.Open) &&
                    (!GameState.inCursorMenu || Cursor.lockState != CursorLockMode.None || !Cursor.visible || MouseLook.MouseLookIsEnabled()))
                {
                    MouseLook.ToggleMouseLookAndCursor(newState: false);
                    MouseLook.ToggleMouseLook(newState: false);
                }
                TickJoinPresentation();
                // Not in the frame the title scene came: StartMenu.Start has to measure its logo first.
                if (_coop.ReturningToMainMenu) _reopenTitle = false;
                if (_reopenTitle && !_coop.HostThisGameTransitionVisible && _coop.JoinPresentationSceneStable &&
                    !_coop.LeavingWorld && !_coop.SavingBeforeJoin && _place == Place.Closed &&
                    (_settings == null || !_settings.Open) && IsNativeTitleReady(_menu) && Time.unscaledTime >= _boundAt + 1f)
                {
                    OpenTitle();
                    if (_place == Place.Title) _reopenTitle = false;
                }
                bool inWorld = GameState.playing && !GameState.currentlyLoading;
                CheckAdminScope();
                if (_pauseOpen && (!inWorld || !GameState.inCursorMenu ||
                    (_worldOpenedViaMenuPause && !GameMenuPause.HasOpenWorldMenu(_menu))))
                    ClosePausePage();
                // A world that starts loading takes the title page with it; a world that goes takes the Escape page.
                if (_place == Place.Title && (GameState.playing || GameState.currentlyLoading))
                {
                    if (_settings != null && _settings.Open) _settings.ClosePage();
                    if (!_coop.CoopMenuOpen && _coop.AvatarMenuOpen) _coop.CloseAvatarMenu();
                    ClosePage();
                }
                // The Escape menu closed some other way than through the page: the cursor went with it.
                if (_place == Place.World && (!inWorld || !GameState.inCursorMenu ||
                    (_worldOpenedViaMenuPause && !GameMenuPause.HasOpenWorldMenu(_menu))))
                {
                    if (_settings != null && _settings.Open) _settings.ClosePage();
                    if (!_coop.CoopMenuOpen && _coop.AvatarMenuOpen) _coop.CloseAvatarMenu();
                    ClosePage();
                }
                if (_pauseOpen || _place != Place.Closed || (_settings != null && _settings.Open))
                    UpdateScrollLighting();
                if (_pauseOpen && Time.unscaledTime >= _pauseRefreshAt) RefreshPausePage();
                // Native page upkeep above may run, but no raw Escape, typing or scroll input
                // may affect the hidden page while the confirmed host transition owns the screen.
                if (_coop.HostThisGameTransitionVisible) return;
                if (_place == Place.Closed) return;
#if EMBEDDED_HOST
                TickHostedSlotPrompt();
                if (_place == Place.Closed) return;
#endif
                if (_settings != null && _settings.Open) return;
                if (_adminWindowOpen) { TickAdminWindow(); return; }

                if (_adminTypingSubmit != null && !_coop.ModalOverlayOpen && !CoopKeybinds.SuppressGameplayInput)
                    ReadAdminTyping();
                else if (_helpRequestOpen && !_coop.ModalOverlayOpen && !CoopKeybinds.IsCaptureSuppressing)
                    ReadHelpRequestTyping();
                else if ((_window.ViewNeedsPasscode || _coop.NeedsPasscodePrompt) && !_coop.ModalOverlayOpen && !CoopKeybinds.IsCaptureSuppressing)
                    ReadPasscodeTyping();
                else if (_place == Place.Title && !_typing && !_crew.Editing && !_coop.ModalOverlayOpen && !_coop.AvatarConsumedEscapeThisFrame &&
                    !CoopKeybinds.IsCaptureSuppressing && Input.GetKeyDown(KeyCode.Escape)) Back();
                else if ((_typing || _crew.Editing) && !_coop.ModalOverlayOpen && !CoopKeybinds.IsCaptureSuppressing) ReadTyping();
                else if (!_coop.ModalOverlayOpen) ReadPageWheel();
                if (_place != Place.Closed && Time.unscaledTime >= _refreshAt) Refresh();
            }
            catch (Exception e) { Fail(e); }
        }

        private void Forget()
        {
            ResetPageState();
            DisposeAdminWindowStyles();
            _pauseOpen = false;
            _confirmMainMenuExit = null;
            _mainMenuPromptError = "";
            _pauseBack = null;
            _quitOpenedFromPause = false;
            _lastPauseRowCount = -1;
            _settings?.Destroy();
            _teleportFooter = null;
            _exitFooter = null;
            _titleRowCount = 0;
#if EMBEDDED_HOST
            _hostPrimary = null;
            _hostPrimaryEntry = default;
#endif
            _versionLabel = null;
            _pageTitle = null;
            _prevRow = _nextRow = null;
            _pagerShown = false;
            _pauseTitle = null;
            _pauseBody = null;
            _settingsUI = null;
            _showNativeSettings = _hideNativeSettings = default;
            _recoveryUI = null;
            _confirmQuitUI = null;
            ReleaseScrollBgMats();
        }

        private void ReleaseScrollBgMats()
        {
            foreach (ScrollMatEntry entry in _scrollBgMats.Values)
            {
                if (entry.Copy != null) UnityEngine.Object.Destroy(entry.Copy);
            }
            _scrollBgMats.Clear();
            _lastScrollNight = -1f;
        }

        internal static void StyleParchmentText(TextMesh target, TextMesh titleSource)
        {
            if (target == null) return;
            if (titleSource != null)
            {
                target.gameObject.layer = titleSource.gameObject.layer;
                MeshRenderer srcMr = titleSource.GetComponent<MeshRenderer>();
                MeshRenderer dstMr = target.GetComponent<MeshRenderer>();
                if (srcMr != null && dstMr != null && srcMr.sharedMaterials != null && srcMr.sharedMaterials.Length > 0)
                {
                    dstMr.sharedMaterials = srcMr.sharedMaterials;
                    dstMr.shadowCastingMode = srcMr.shadowCastingMode;
                    dstMr.receiveShadows = srcMr.receiveShadows;
                    dstMr.lightProbeUsage = srcMr.lightProbeUsage;
                    dstMr.reflectionProbeUsage = srcMr.reflectionProbeUsage;
                }
                if (titleSource.font != null && target.font != titleSource.font)
                {
                    float origSize = (target.fontSize > 0 ? target.fontSize : (target.font != null ? target.font.fontSize : 16)) * target.characterSize;
                    target.font = titleSource.font;
                    target.fontSize = titleSource.fontSize;
                    float newFontPx = target.fontSize > 0 ? target.fontSize : titleSource.font.fontSize;
                    if (newFontPx > 0f && origSize > 0f)
                        target.characterSize = origSize / newFontPx;
                }
            }
            target.color = InkColor;
        }

        internal void RegisterScrollBackground(GameObject pageRoot)
        {
            if (pageRoot == null) return;
            MeshRenderer rootMr = pageRoot.GetComponent<MeshRenderer>();
            if (rootMr != null && rootMr.GetComponent<TextMesh>() == null &&
                pageRoot.GetComponent<GoPointerButton>() == null)
                AttachScrollMat(rootMr);

            foreach (Transform child in pageRoot.transform)
            {
                if (child == null) continue;
                if (child.GetComponentsInChildren<GoPointerButton>(true).Length > 0)
                    continue;
                foreach (MeshRenderer mr in child.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (mr == null || mr.GetComponent<TextMesh>() != null)
                        continue;
                    AttachScrollMat(mr);
                }
            }
            UpdateScrollLighting(force: true);
        }

        private void AttachScrollMat(MeshRenderer mr)
        {
            Material src = mr.sharedMaterial;
            if (src == null) return;
            // Borrow the game's scroll texture. Never modify or destroy the shared asset.
            if (_window.NativePaper == null && src.HasProperty("_MainTex") &&
                src.mainTexture is Texture2D paper && paper.name == "mission ui paint Diffuse Color")
                _window.NativePaper = paper;
            if (!_scrollBgMats.TryGetValue(src, out ScrollMatEntry entry) || entry.Copy == null)
            {
                Material copy = new Material(src) { name = src.name + " (CoopScroll)" };
                copy.hideFlags = HideFlags.HideAndDontSave;
                Color baseColor = copy.HasProperty("_Color") ? copy.color : Color.white;
                entry = new ScrollMatEntry { Copy = copy, BaseColor = baseColor };
                _scrollBgMats[src] = entry;
                _lastScrollNight = -1f;
            }
            mr.sharedMaterial = entry.Copy;
        }

        private void UpdateScrollLighting(bool force = false)
        {
            if (_scrollBgMats.Count == 0) return;
            float night = 0f;
            if (GameState.playing && Sun.sun != null)
            {
                try { night = Mathf.Clamp01(Sun.sun.GetNightLerp()); } catch { night = 0f; }
            }
            if (!force && Mathf.Abs(night - _lastScrollNight) < 0.01f) return;
            _lastScrollNight = night;
            float effectiveNight = _nightLightPatched ? night * 0.25f : night;
            foreach (ScrollMatEntry entry in _scrollBgMats.Values)
            {
                Material copy = entry.Copy;
                if (copy == null || !copy.HasProperty("_Color")) continue;
                Color c = entry.BaseColor;
                Color dayColor = new Color(
                    Mathf.Max(c.r * 1.28f, 0.82f),
                    Mathf.Max(c.g * 1.28f, 0.70f),
                    Mathf.Max(c.b * 1.26f, 0.59f),
                    c.a);
                Color nightColor = new Color(
                    Mathf.Max(c.r * 1.65f, 1.08f),
                    Mathf.Max(c.g * 1.65f, 0.92f),
                    Mathf.Max(c.b * 1.62f, 0.78f),
                    c.a);
                copy.color = Color.Lerp(dayColor, nightColor, effectiveNight);
            }
        }

        private void ResetPageState()
        {
            _automaticJoinPage = false;
#if EMBEDDED_HOST
            DropHostedSlotPrompt();
            CloseRelayJoinPreview();
            EndHostField();
            _lanOptions = null;
            _window?.CloseHostSetup();
            _hostControlsPageScope = null;
            _hostControlsPage = 0;
            _hostControlsOpen = false;
#endif
            _place = Place.Closed;
            _typing = false;
            CloseSubPages();
            ClearEndSessionConfirm();
            _worldOpenedViaMenuPause = false;
            _window.PageWantsLanSearch = false;
        }

        private void RefreshWorldMenu()
        {
            if ((!GameMenuPause.InSession && !GameMenuPause.SavingOwnWorld) || !WorldMenuOpen || !GameMenuPause.HasOpenWorldMenu(_menu))
            {
                _poseSyncedWhilePaused = false;
                return;
            }
            Vector3 before = _menu.transform.position;
            Quaternion facing = _menu.transform.rotation;
            MoveToPlayer?.Invoke(_menu, null);
            bool needsSync = !Physics.autoSyncTransforms;
            if (needsSync && (!_poseSyncedWhilePaused || _menu.transform.position != before ||
                              _menu.transform.rotation != facing))
                Physics.SyncTransforms();
            _poseSyncedWhilePaused = needsSync;
        }

        // One failure takes the page down to be built anew; a page that keeps failing is given up.
        private void Fail(Exception error)
        {
            Plugin.Logger.LogError("[GameMenu] " + error);
            _failures++;
            try { Destroy(); } catch { }
            if (_failures < MaxFailures) return;
            _broken = true;
            Plugin.Logger.LogWarning("[GameMenu] The co-op page of the game menu is switched off after " + _failures +
                                     " failures; the co-op window (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ") still hosts and joins");
        }

        private void Destroy()
        {
            // The game's page that the co-op page stood in for comes back, or the player is left with no menu.
            Place was = _place;
            bool wasInWorldMenu = _pauseOpen || was == Place.World || (_settings != null && _settings.Open);
            try
            {
#if EMBEDDED_HOST
                DropHostedSlotPrompt();
#endif
                if (_menu != null && was == Place.Title) Invoke("EnableStartMenu");
                if (_menu != null && wasInWorldMenu && _settingsUI != null)
                {
                    if (!TrySetVanillaSettings(visible: true))
                        _settingsUI.SetActive(true);
                    if (GameState.playing && !GameState.currentlyLoading && GameState.inCursorMenu)
                        KeepPauseMenuCursor();
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[GameMenu] The game's menu page was not given back: " + e.Message); }
            _settings?.Destroy();
            foreach (GameObject made in new[] { _titleEntry, _pausePage, _page, _kit })
                if (made != null) UnityEngine.Object.Destroy(made);
            _titleEntry = _pausePage = _page = _kit = null;
            _menu = null;
            Forget();
        }

        // Building from the game's menu

        // The menu is looked for, not waited for: twice a second until the scene's one is found. It
        // goes with its scene (a join from a loaded world starts the scenes over), and so does the page.
        private void Bind()
        {
            if (_menu != null || Time.unscaledTime < _bindAt) return;
            _bindAt = Time.unscaledTime + 0.5f;
            StartMenu menu = UnityEngine.Object.FindObjectOfType<StartMenu>();
            if (menu == null) return;
            BindMenu(menu);
        }

        private bool BindMenu(StartMenu menu)
        {
            if (menu == null) return false;
            Forget();
            if (!Build(menu))
            {
                Destroy();
                _broken = true;
                return false;
            }
            _menu = menu;
            _showNativeSettings = NativeSettingsPageToggle.Resolve(typeof(StartMenu), visible: true);
            _hideNativeSettings = NativeSettingsPageToggle.Resolve(typeof(StartMenu), visible: false);
            _boundAt = Time.unscaledTime;
            Plugin.Logger.LogInfo("[GameMenu] Pause menu and Co-op pages attached to StartMenu");
            return true;
        }

        private bool Build(StartMenu menu)
        {
            _startUI = Field(menu, "startUI");
            _settingsUI = Field(menu, "settingsUI");
            _recoveryUI = Field(menu, "recoveryUI");
            _confirmQuitUI = Field(menu, "confirmQuitUI");
            GameObject recovery = _recoveryUI;
            Transform settingsButton = Child(_startUI, "button settings");
            GameObject quitButton = ResolveSettingsQuitTemplate(menu);
            string missing = settingsButton == null ? "startUI/button settings" :
                quitButton == null ? "settingsUI Quit Game button template" :
                recovery == null ? "recoveryUI" :
                Child(recovery, "button recover") == null ? "recoveryUI/button recover" :
                Child(recovery, "button back") == null ? "recoveryUI/button back" :
                Child(recovery, "text") == null ? "recoveryUI/text" :
                Child(recovery, "bg (1)") == null ? "recoveryUI/bg (1)" : null;
            if (missing != null)
            {
                if (!_layoutWarned) Plugin.Logger.LogWarning("[GameMenu] The game's menu is not built as expected (missing " +
                    missing + "); host and join from the co-op window (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ")");
                _layoutWarned = true;
                return false;
            }

            // Copies are made under an inactive parent, so none of the game's scripts in them wakes up.
            _kit = new GameObject("Coop menu kit");
            _kit.SetActive(false);
            _kit.transform.SetParent(menu.transform, false);

            _titleEntry = Copy(settingsButton.gameObject, _startUI.transform, OpenTitle).Root;
            _titleEntry.name = "button coop";
            SetLabel(_titleEntry, "Co-op");
            PlaceTitleEntry(_titleEntry.transform, settingsButton);

            BuildPausePage(menu, recovery, quitButton);
            BuildPage(menu, recovery, quitButton);
            _settings?.Bind(menu, _kit, _settingsUI, recovery, quitButton);
            return true;
        }

        private void BuildPausePage(StartMenu menu, GameObject recovery, GameObject rowSource)
        {
            _pausePage = UnityEngine.Object.Instantiate(recovery, _kit.transform);
            _pausePage.name = "coop pause UI";
            Transform page = _pausePage.transform;

            _pauseTitle = page.Find("bg (1)").GetComponentInChildren<TextMesh>(true);
            if (_pauseTitle != null)
                _pauseTitle.text = "Paused";

            _pauseBody = page.Find("text").GetComponent<TextMesh>();
            StyleParchmentText(_pauseBody, _pauseTitle);
            _pauseBody.anchor = TextAnchor.UpperCenter;
            _pauseBody.alignment = TextAlignment.Center;
            _pauseBody.transform.localPosition = new Vector3(0f, PauseBodyY, LabelZ);
            _pauseBody.transform.localScale = Vector3.one * PauseBodyScale;

            page.Find("button recover").gameObject.SetActive(false);

            _pauseBack = page.Find("button back").gameObject;
            Swap(_pauseBack, BackFromPauseMenu);
            _pauseBack.transform.localPosition = new Vector3(0f, BackY, FrontZ);

            for (int i = 0; i < PauseRows; i++)
            {
                int index = i;
                Row row = Copy(rowSource, page, () => PressPauseRow(index));
                row.Root.name = "pause row " + i;
                row.Root.transform.localScale = Vector3.one;
                SetWidth(row.Root.transform, 1.38f);
                row.Root.SetActive(false);
                _pauseRows[i] = row;
            }

            RegisterScrollBackground(_pausePage);
            page.SetParent(menu.transform, false);
            _pausePage.SetActive(false);
        }

        private void BuildPage(StartMenu menu, GameObject recovery, GameObject rowSource)
        {
            _page = UnityEngine.Object.Instantiate(recovery, _kit.transform);
            _page.name = "coop UI";
            Transform page = _page.transform;
            Swap(page.Find("button recover").gameObject, () => Press(_primary));
            GameObject backObj = page.Find("button back").gameObject;
            Swap(backObj, Back);
            TextMesh pageTitle = page.Find("bg (1)").GetComponentInChildren<TextMesh>(true);
            _pageTitle = pageTitle;
            if (pageTitle != null)
                pageTitle.text = "Co-op";

            _body = page.Find("text").GetComponent<TextMesh>();
            StyleParchmentText(_body, pageTitle);
            Transform body = _body.transform;
            body.localPosition = new Vector3(body.localPosition.x, BodyY, LabelZ);
            body.localScale = Vector3.one * BodyScale;
            _bodyAnchor = _body.anchor;

            GameObject versionObj = UnityEngine.Object.Instantiate(_body.gameObject, page);
            versionObj.name = "version label";
            versionObj.SetActive(true);
            _versionLabel = versionObj.transform;
            _versionLabel.localPosition = new Vector3(VersionX, VersionY, LabelZ);
            // Preserve _body's native localRotation so TextMesh never renders mirrored.
            versionObj.transform.localScale = Vector3.one * VersionScale;
            TextMesh versionText = versionObj.GetComponent<TextMesh>();
            if (versionText != null)
            {
                versionText.anchor = TextAnchor.LowerLeft;
                versionText.alignment = TextAlignment.Left;
                versionText.color = VersionInkColor;
                versionText.text = FormatVersionLabel();
            }

            _primary = RowOf(page.Find("button recover").gameObject);
            Arrange(_primary.Root.transform, PrimaryY, 0.26f, 0.014f);
#if EMBEDDED_HOST
            // Match Join's blue native button, rather than the ordinary parchment row.
            _singlePrimaryWidth = _primary.Button != null ? _primary.Button.transform.localScale.x : 1.7f;
            _hostPrimary = Copy(recovery.transform.Find("button recover").gameObject, page, () => Press(_hostPrimary));
            _hostPrimary.Root.name = "button host this game";
            Arrange(_hostPrimary.Root.transform, PrimaryY, 0.26f, 0.012f);
            _hostPrimary.Root.transform.localPosition = new Vector3(0.43f, PrimaryY, FrontZ);
            SetWidth(_hostPrimary.Root.transform, 0.80f);
            _hostPrimary.Root.SetActive(false);
#endif
            backObj.transform.localPosition = new Vector3(0f, BackY, FrontZ);

            _teleportFooter = Copy(rowSource, page, () => Press(_teleportFooter));
            _teleportFooter.Root.name = "button teleport footer";
            _teleportFooter.Root.transform.localScale = Vector3.one;
            Arrange(_teleportFooter.Root.transform, BackY, 0.18f, 0.0076f);
            _teleportFooter.Root.transform.localPosition = new Vector3(TeleportFooterX, BackY, FrontZ);
            SetWidth(_teleportFooter.Root.transform, TeleportFooterWidth);
            _teleportFooter.Root.SetActive(false);

            _exitFooter = Copy(rowSource, page, () => Press(_exitFooter));
            _exitFooter.Root.name = "button leave session";
            _exitFooter.Root.transform.localScale = Vector3.one;
            Arrange(_exitFooter.Root.transform, BackY, 0.18f, 0.0095f);
            _exitFooter.Root.transform.localPosition = new Vector3(-0.61f, BackY, FrontZ);
            SetWidth(_exitFooter.Root.transform, 0.58f);
            _exitFooter.Root.SetActive(false);

            BuildPager(rowSource, page);

            for (int i = 0; i < Rows; i++)
            {
                int index = i;
                Row row = Copy(rowSource, page, () => Press(_rows[index]));
                row.Root.name = "row " + i;
                row.Root.transform.localScale = Vector3.one;
                Arrange(row.Root.transform, FirstRowY - RowStep * i, 0.24f, 0.0125f);
                SetWidth(row.Root.transform, 1.7f);
                _rows[i] = row;
            }

            RegisterScrollBackground(_page);
            page.SetParent(menu.transform, false);
            _page.SetActive(false);
        }

        internal static string FormatVersionLabel() => "v" + Plugin.Version;

        private GameObject ResolveSettingsQuitTemplate(StartMenu menu)
        {
            if (_settingsUI == null) return null;
            Transform settingsRoot = _settingsUI.transform;
            // Bind the same serialized Quit Game root as StartMenu, not a similarly named
            // control in the title or confirmation page. The panel parent itself is never copied.
            return NativeMenuTemplate.ResolveSettingsQuit(Field(menu, "quitButtonInSettings"),
                path =>
                {
                    Transform child = settingsRoot.Find(path);
                    return child != null ? child.gameObject : null;
                },
                button => button != null && button != _settingsUI && button.transform.IsChildOf(settingsRoot) &&
                    button.GetComponentsInChildren<StartMenuButton>(true).Length == 1 &&
                    button.GetComponentInChildren<TextMesh>(true) != null);
        }

        private static GameObject Field(StartMenu menu, string name)
            => AccessTools.Field(typeof(StartMenu), name)?.GetValue(menu) as GameObject;

        private static Transform Child(GameObject parent, string name) => parent != null ? parent.transform.Find(name) : null;

        private Row Copy(GameObject source, Transform parent, Action pressed)
        {
            GameObject copy = UnityEngine.Object.Instantiate(source, _kit.transform);
            copy.SetActive(true);
            Swap(copy, pressed);
            copy.transform.SetParent(parent, false);
            return RowOf(copy);
        }

        // The game's button script goes, with the outline it added; the page's takes its place.
        private static void Swap(GameObject button, Action pressed)
        {
            foreach (StartMenuButton old in button.GetComponentsInChildren<StartMenuButton>(true))
            {
                GameObject host = old.gameObject;
                UnityEngine.Object.DestroyImmediate(old);
                foreach (Component part in host.GetComponents<Component>())
                    if (part != null && part.GetType().Name == "Outline") UnityEngine.Object.DestroyImmediate(part);
                host.AddComponent<CoopMenuButton>().Pressed = pressed;
            }
        }

        private static Row RowOf(GameObject root)
        {
            var row = new Row { Root = root, Button = root.GetComponentInChildren<CoopMenuButton>(true), Text = root.GetComponentInChildren<TextMesh>(true) };
            if (row.Text != null) row.Color = row.Text.color;
            return row;
        }

        private static void SetLabel(GameObject button, string text)
        {
            TextMesh label = button.GetComponentInChildren<TextMesh>(true);
            if (label != null) label.text = text;
        }

        private static void Arrange(Transform button, float y, float height, float textScale)
        {
            button.localPosition = new Vector3(0f, y, FrontZ);
            Transform face = button.GetComponentInChildren<CoopMenuButton>(true)?.transform;
            if (face != null) face.localScale = new Vector3(face.localScale.x, height, face.localScale.z);
            TextMesh text = button.GetComponentInChildren<TextMesh>(true);
            if (text != null) text.transform.localScale = Vector3.one * textScale;
        }

        private static void SetWidth(Transform button, float width)
        {
            Transform face = button.GetComponentInChildren<CoopMenuButton>(true)?.transform;
            if (face != null) face.localScale = new Vector3(width, face.localScale.y, face.localScale.z);
        }

        // The title's buttons stand one step apart. Co-op takes the place under Settings, and moves
        // what stands there one step down.
        private static void PlaceTitleEntry(Transform entry, Transform settings)
        {
            float y = settings.localPosition.y;
            float step = 0f;
            var buttons = new List<Transform>();
            foreach (Transform sibling in settings.parent)
            {
                if (sibling == entry || sibling == settings || sibling.GetComponentInChildren<StartMenuButton>(true) == null) continue;
                buttons.Add(sibling);
                float gap = sibling.localPosition.y - y;
                if (gap > 0.01f && (step == 0f || gap < step)) step = gap;
            }
            if (step == 0f) step = 0.3f;
            float target = y - step;
            bool taken = false;
            foreach (Transform button in buttons)
                if (Mathf.Abs(button.localPosition.y - target) < step * 0.5f) taken = true;
            if (taken)
                foreach (Transform button in buttons)
                    if (button.localPosition.y < y - 0.01f) button.localPosition -= new Vector3(0f, step, 0f);
            entry.localPosition = new Vector3(settings.localPosition.x, target, settings.localPosition.z);
        }

        // Opening and closing

        internal static bool IsMenuAnimating(StartMenu menu)
            => menu != null && AnimsPlaying != null && (int)AnimsPlaying.GetValue(menu) > 0;

        internal static bool IsNativeTitleReady(StartMenu menu)
        {
            if (menu == null || !StartMenu.menuEnabled || GameState.playing || GameState.currentlyLoading ||
                GameState.changingStartRegion || IsMenuAnimating(menu)) return false;
            GameObject title = Field(menu, "startUI");
            return title != null && title.activeInHierarchy;
        }

        private void OpenTitle()
        {
            // The game ignores its own buttons while its menus slide; so does this one.
            if (IsMenuAnimating(_menu)) return;
            if (_window.Visible) _window.Visible = false;
            Invoke("DisableStartMenu");
            ShowPage(Place.Title);
        }

        private void OpenPausePage()
        {
            if (_pausePage == null) return;
            ClosePage();
            if (_settings != null && _settings.Open) _settings.ClosePage();
            // ClosePage resets the previous page's owner. Bind after that
            // reset, including on Back, so a lost native menu cannot leave
            // an orphaned pause page consuming the next Escape.
            _worldOpenedViaMenuPause = GameMenuPause.HasOpenWorldMenu(_menu);
            _confirmMainMenuExit = null;
            _mainMenuPromptError = "";
            _coop.ClearMainMenuExitError();
            _pauseOpen = true;
            _pausePage.SetActive(true);
            UpdateScrollLighting();
            RefreshPausePage();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ClosePausePage()
        {
            _pauseOpen = false;
            if (_pausePage != null && _pausePage.activeSelf) _pausePage.SetActive(false);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void RefreshPausePage()
        {
            if (_pausePage == null) return;
            _pauseRefreshAt = Time.unscaledTime + 0.2f;
            if (_coop.ReturningToMainMenu || _confirmMainMenuExit != null)
            {
                RefreshMainMenuExitPrompt();
                return;
            }
            if (_pauseBack != null && !_pauseBack.activeSelf) _pauseBack.SetActive(true);

            bool canWorldPause = _coop.CanUseWorldPause;
#if EMBEDDED_HOST
            bool owner = _coop.HasCanonicalOwnerSession && _coop.EmbeddedOwnerPlaying;
            var hostState = owner ? _coop.HostActions.ReadStatus() : default;
#endif
            bool worldPaused = !_coop.PlayingCoop || _coop.WorldGameplayPaused || Time.timeScale == 0f;
            if (_pauseTitle != null)
                _pauseTitle.text = worldPaused ? "Paused" : "Menu";

            if (_pauseBody != null)
            {
#if EMBEDDED_HOST
                if (owner) _pauseBody.text = hostState.SummaryText;
                else
#endif
                if (_coop.IsBubbleHosting)
                {
                    int bubblePort = _coop.BubbleHostPort > 0 ? _coop.BubbleHostPort : Plugin.Cfg.Port.Value;
                    _pauseBody.text = "Hosting Bubble World (port " + bubblePort + ")" +
                                      (_coop.WorldGameplayPaused ? "\nWorld paused" : "");
                }
                else if (_coop.IsDedicatedPlaying)
                {
                    _pauseBody.text = "Sailing with " + HostName() +
                                      (_coop.WorldGameplayPaused ? "\nWorld paused" : "");
                }
                else
                {
                    _pauseBody.text = "Game paused";
                }

                string admin = _coop.DedicatedAdminStatus(pauseMenu: true);
                if (admin.Length > 0) _pauseBody.text += "\n" + admin;
            }

            var entries = new List<Entry>(PauseRows)
            {
                new Entry("Resume", ResumeFromPauseMenu),
            };
#if EMBEDDED_HOST
            if (owner)
            {
                var scope = _coop.CaptureMainMenuExitApproval();
                entries.Add(new Entry(hostState.Paused ? "Resume world" : "Pause world", () =>
                {
                    _window.HostCommand(HostPreviewCommand.Pause, scope, hostState);
                    RefreshPausePage();
                }, hostState.Stage == EmbeddedHostStage.Running));
            }
            else
#endif
            if (canWorldPause)
                entries.Add(new Entry(_coop.WorldPauseLabel, ToggleWorldPauseFromMenu, !_coop.DedicatedAdminCommandPending));
            entries.Add(new Entry("Co-op", OpenWorldFromPauseMenu));
            entries.Add(new Entry("Settings", OpenVanillaSettingsFromPauseMenu));
            if (SailwindCoop.Api.ReturnToTitleIntegration.Enabled)
                entries.Add(new Entry("Return to Main Menu", OpenMainMenuExitPrompt));
            entries.Add(new Entry("Quit Game", OpenQuitConfirmFromPauseMenu));
            FillPauseRows(entries, confirmingExit: false);
        }

        private void FillPauseRows(List<Entry> entries, bool confirmingExit)
        {
            bool six = entries.Count == PauseRows;
            bool five = entries.Count >= 5;
            float topY = confirmingExit ? 0.16f : five ? 0.80f : 0.74f;
            float step = confirmingExit ? 0.33f : five ? 0.29f : 0.33f;
            float height = six ? 0.205f : five ? 0.235f : 0.25f;
            float textScale = six ? 0.014f : five ? 0.0150f : 0.0155f;

            for (int i = 0; i < PauseRows; i++)
            {
                Row row = _pauseRows[i];
                if (i < entries.Count)
                {
                    // Keep Resume and the world-pause toggle at their normal heights.
                    float y = six && i >= 2 ? topY - step - 0.235f * (i - 1) : topY - step * i;
                    Arrange(row.Root.transform, y, height, textScale);
                    Fill(row, entries[i]);
                }
                else
                {
                    Fill(row, default(Entry));
                }
            }

            if (_lastPauseRowCount != entries.Count)
            {
                _lastPauseRowCount = entries.Count;
                if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
            }
        }

        private void PressPauseRow(int index)
        {
            if (_coop.ReturningToMainMenu || index < 0 || index >= PauseRows) return;
            _pauseRows[index]?.Action?.Invoke();
            _pauseRefreshAt = 0f;
        }

        private void OpenMainMenuExitPrompt()
        {
            if (_coop.ReturningToMainMenu || _confirmMainMenuExit != null) return;
            PlayUiSound(UISounds.buttonClick);
            _coop.ClearMainMenuExitError();
            _mainMenuPromptError = "";
            _confirmMainMenuExit = _coop.CaptureMainMenuExitApproval();
#if EMBEDDED_HOST
            _mainMenuHostedSlotNotice = _confirmMainMenuExit?.Mode == MainMenuExitMode.EmbeddedHost
                ? _window.CaptureHostedSlotNotice() : "";
#endif
            RefreshPausePage();
        }

        private void RefreshMainMenuExitPrompt()
        {
            if (_pauseTitle != null) _pauseTitle.text = "Main Menu";
            bool busy = _coop.ReturningToMainMenu;
            if (_pauseBack != null && _pauseBack.activeSelf == busy) _pauseBack.SetActive(!busy);
            var entries = new List<Entry>(2);
            if (busy)
            {
                if (_pauseBody != null) _pauseBody.text = _confirmMainMenuExit?.Mode == MainMenuExitMode.DedicatedGuest
                    ? "Leaving the server..." : "Saving and leaving this world...";
            }
            else
            {
                var mode = _confirmMainMenuExit.Mode;
                string detail, label;
                switch (mode)
                {
                    case MainMenuExitMode.EmbeddedHost:
                        detail = "Save this world and return to the main menu?\nThis will disconnect everyone.";
#if EMBEDDED_HOST
                        if (_mainMenuHostedSlotNotice.Length != 0) detail += "\n" + _mainMenuHostedSlotNotice;
#endif
                        label = "Save and End Session";
                        break;
                    case MainMenuExitMode.DedicatedGuest:
                        detail = "Leave this server and return to the main menu?\nThe server stays online.";
                        label = "Leave Server";
                        break;
                    default:
                        detail = "Save your game and return to the main menu?";
                        label = "Save and Return";
                        break;
                }
                string error = _mainMenuPromptError.Length != 0 ? _mainMenuPromptError : _coop.MainMenuExitError;
                if (_pauseBody != null) _pauseBody.text = Wrap(error.Length == 0 ? detail : detail + "\n" + error, BodyWidth, 6);
                entries.Add(new Entry(label, ConfirmMainMenuExit));
                entries.Add(new Entry("Cancel", CancelMainMenuExit));
            }
            FillPauseRows(entries, confirmingExit: true);
        }

        private void ConfirmMainMenuExit()
        {
            if (_confirmMainMenuExit == null || _coop.ReturningToMainMenu) return;
            PlayUiSound(UISounds.buttonClick);
            _coop.ClearMainMenuExitError();
            _mainMenuPromptError = "";
            if (!_coop.TryReturnToMainMenu(_confirmMainMenuExit, out string error))
            {
                var current = _coop.CaptureMainMenuExitApproval();
#if EMBEDDED_HOST
                if (!_confirmMainMenuExit.Matches(current)) _mainMenuHostedSlotNotice = "";
#endif
                _confirmMainMenuExit = current;
                _mainMenuPromptError = error;
            }
            RefreshPausePage();
        }

        private void CancelMainMenuExit()
        {
            if (_coop.ReturningToMainMenu) return;
            PlayUiSound(UISounds.buttonBack);
            _confirmMainMenuExit = null;
            _mainMenuPromptError = "";
            _coop.ClearMainMenuExitError();
            RefreshPausePage();
        }

        private void BackFromPauseMenu()
        {
            if (_coop.ReturningToMainMenu) return;
            if (_confirmMainMenuExit != null) CancelMainMenuExit();
            else ResumeFromPauseMenu();
        }

        private void ResumeFromPauseMenu()
        {
            PlayUiSound(UISounds.buttonBack);
            ClosePausePage();
            if (GameState.playing) Invoke("SettingsToGame");
        }

        private void ToggleWorldPauseFromMenu()
        {
            PlayUiSound(UISounds.buttonClick);
            _togglePause();
            RefreshPausePage();
        }

        private void OpenWorldFromPauseMenu()
        {
            PlayUiSound(UISounds.buttonClick);
            ClosePausePage();
            _worldOpenedViaMenuPause = _menu != null && GameMenuPause.HasOpenWorldMenu(_menu);
            ShowPage(Place.World);
        }

        private void OpenVanillaSettingsFromPauseMenu()
        {
            PlayUiSound(UISounds.buttonClick);
            SwapNativeSettingsPage(visible: true, () =>
            {
                ClosePausePage();
                _quitOpenedFromPause = false;
            });
        }

        private void OpenQuitConfirmFromPauseMenu()
        {
            PlayUiSound(UISounds.buttonClick);
            ClosePausePage();
            _quitOpenedFromPause = true;
            Invoke("EnableQuitConfirmMenu");
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ShowPage(Place place)
        {
#if EMBEDDED_HOST
            CloseRelayJoinPreview();
            _window?.CloseHostSetup();
#endif
            if (_settings != null && _settings.Open) _settings.ClosePage();
            _place = place;
            _typing = false;
            _versionMismatchPrompt = null;
            CloseSubPages();
            ClearEndSessionConfirm();
            _window.ClearStatus();
            _page.SetActive(true);
            UpdateScrollLighting();
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void Back()
        {
#if EMBEDDED_HOST
            if (BackFromHostedSlotPrompt() || BackFromCarryoverQuestion()) return;
            if (_place == Place.Title && _coop.HostThisGameStage == HostThisGameStage.Failed)
                _coop.DismissHostThisGameFailurePresentation();
#endif
            if (BackAdminTools()) return;
            if (_helpRequestOpen) { CloseHelpRequestComposer(); return; }
            if (BackHelpHistoryView()) return;
            if (_helpOpen) { CloseHelpSubPage(); return; }
            if (_steamInvites != null) { ShowSteamInvites(_steamInvites.Back()); return; }
            if (_crew.Open)
            {
                _crew.Back();
                PlayUiSound(UISounds.buttonBack);
                Refresh();
                return;
            }
#if EMBEDDED_HOST
            if (CloseRelayJoinPreview()) { Refresh(); return; }
            if (_editingHost != null) { EndHostField(); Refresh(); return; }
            if (_lanOptions != null) { _lanOptions = null; Refresh(); return; }
            if (_window.CloseHostSetup()) { Refresh(); return; }
            if (_hostControlsOpen) { _hostControlsOpen = false; PlayUiSound(UISounds.buttonBack); Refresh(); return; }
#endif
            if (_typing) { _typing = false; Refresh(); return; }
            if (_versionMismatchPrompt != null) { _versionMismatchPrompt = null; PlayUiSound(UISounds.buttonBack); Refresh(); return; }
            if (_window.ViewMode == CoopMenuUI.Mode.Offline && _window.ViewJoinFailure.Length > 0 &&
                !_window.ViewNeedsPasscode && !_coop.NeedsPasscodePrompt && !_window.ViewConfirmWorldJoin
#if !THUNDERSTORE
                && !_window.ViewRestartPending
#endif
                )
            {
                _coop.DismissJoinFailure();
                PlayUiSound(UISounds.buttonBack);
                Refresh();
                return;
            }
            if (_serversSubPageOpen) { _serversSubPageOpen = false; _serversPageIndex = 0; PlayUiSound(UISounds.buttonBack); Refresh(); return; }
            if (_window.ViewNeedsPasscode || _coop.NeedsPasscodePrompt) { CancelPasscodeTyped(); Refresh(); return; }
            if (_window.ViewConfirmWorldJoin) { _coop.CancelWorldJoin(); Refresh(); return; }
            if (_confirmEndSession) { CancelEndSessionConfirm(); return; }
            Place was = _place;
            ClosePage();
            PlayUiSound(UISounds.buttonBack);
            if (was == Place.Title) Invoke("EnableStartMenu");
            else if (was == Place.World) OpenPausePage();
        }

        private void ClosePage()
        {
            _passcodeText = "";
            _versionMismatchPrompt = null;
            if ((_window.ViewNeedsPasscode || _coop.NeedsPasscodePrompt) && !_coop.IsDedicatedActive)
                _coop.DismissJoinFailure();
            if (!_presentingJoinPage && (_window.ViewConfirmWorldJoin || _coop.HasPendingWorldJoin) && !_reopenTitle &&
                !_coop.SavingBeforeJoin && !_coop.LeavingWorld && !_window.JoinConfirmationAccepted)
                _coop.CancelWorldJoin();
            ResetPageState();
            if (_page != null) _page.SetActive(false);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void OpenSettings()
        {
            if (_place == Place.Closed) return;
#if EMBEDDED_HOST
            CloseRelayJoinPreview();
            _window.CloseHostSetup();
#endif
            _typing = false;
            CloseSubPages();
            ClearEndSessionConfirm();
            _window.PageWantsLanSearch = false;
            if (_page != null) _page.SetActive(false);
            PlayUiSound(UISounds.buttonClick);
            UpdateScrollLighting();
            _settings?.OpenPage();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ReturnFromSettingsToCoopPage()
        {
            if (_place == Place.Closed) return;
            if (_page != null) _page.SetActive(true);
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ResumeSession()
        {
            if (_place != Place.World || !GameState.playing) return;
            ClosePage();
            PlayUiSound(UISounds.buttonBack);
            Invoke("SettingsToGame");
        }

        private void TeleportToBoat()
        {
            if (!_coop.Teleport.Available || GameState.inBed) return;
            ClosePage();
            if (GameState.playing) Invoke("SettingsToGame");
            _coop.Teleport.Request();
        }

        private bool TrySetVanillaSettings(bool visible)
        {
            var toggle = visible ? _showNativeSettings : _hideNativeSettings;
            if (!toggle.TryInvoke(_menu, visible, out Exception fault))
            {
                ReportNativeSettingsFault(fault);
                return false;
            }
            if (_settingsUI != null && _settingsUI.activeSelf == visible)
                return true;
            ReportNativeSettingsFault(new InvalidOperationException("The native settings page did not change."));
            return false;
        }

        private void SwapNativeSettingsPage(bool visible, Action afterSwap)
        {
            try
            {
                // Do not hide the source page before the destination is known to work.
                if (TrySetVanillaSettings(visible))
                {
                    afterSwap();
                    if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
                    return;
                }
            }
            catch (Exception fault) { ReportNativeSettingsFault(fault); }
            RestorePauseAfterSettingsFault();
        }

        private void RestorePauseAfterSettingsFault()
        {
            if (_menu == null || !GameState.playing || GameState.currentlyLoading) return;

            _quitOpenedFromPause = false;
            try { OpenPausePage(); }
            catch (Exception fault) { ReportNativeSettingsFault(fault); }

            try
            {
                // If the co-op page itself is unavailable, give the player the stock page
                // directly. Do not call SettingsToGame or change the world's clock.
                bool pauseReady = _pausePage != null && _pausePage.activeInHierarchy;
                if (_settingsUI != null) _settingsUI.SetActive(!pauseReady);
                if (_recoveryUI != null && (pauseReady || (_settingsUI != null && _settingsUI.activeInHierarchy)))
                    _recoveryUI.SetActive(false);
            }
            catch (Exception fault) { ReportNativeSettingsFault(fault); }
            try { KeepPauseMenuCursor(); }
            catch (Exception fault) { ReportNativeSettingsFault(fault); }
        }

        private static void KeepPauseMenuCursor()
        {
            MouseLook.ToggleMouseLookAndCursor(newState: false);
            MouseLook.ToggleMouseLook(newState: false);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ReportNativeSettingsFault(Exception error)
        {
            if (_nativeSettingsFailureReported) return;
            _nativeSettingsFailureReported = true;
            Report(NativeSettingsPageToggle.RootCause(error));
        }

        private void Invoke(string method)
        {
            MethodInfo call = AccessTools.Method(typeof(StartMenu), method);
            if (call == null) throw new MissingMethodException("StartMenu", method);
            call.Invoke(_menu, null);
        }

        // Pressing and typing

        private void Press(Row row)
        {
            Action action = row?.Action;
            if (action == null) return;
            if (action != StartTyping && action != JoinTyped) _typing = false;
            action();
            _refreshAt = 0f;
        }

        private void StartTyping()
        {
            _typing = true;
            _typedText = _window.UniversalJoinField ?? "";
            if (string.Equals(_typedText, "127.0.0.1", StringComparison.Ordinal))
                _typedText = "";
            _refreshAt = 0f;
        }

        private void ConfirmWorldJoin()
        {
            _reopenTitle = true;
            _window.ConfirmJoin();
        }

        private void RequestEndSessionConfirm(bool embedded)
        {
            ClearEndSessionConfirm();
            if (embedded)
            {
                if (_coop.IsBubbleHosting) _confirmEndServer = _coop.EmbeddedHost?.Host;
            }
            else
            {
                var session = _coop.Dedicated;
                if (!_coop.IsBubbleHosting && session?.State == DedicatedClientState.Playing &&
                    session.IsConnected && session.SessionId != 0UL)
                {
                    _confirmEndClient = session;
                    _confirmEndJoinTicket = session.JoinTicket;
                    _confirmEndSessionId = session.SessionId;
                }
            }

            _confirmEndSession = _confirmEndServer != null || _confirmEndClient != null;
            if (!_confirmEndSession) return;
            PlayUiSound(UISounds.buttonClick);
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private bool HasCurrentEndSessionTarget()
        {
            if (!_confirmEndSession) return false;
            if (_confirmEndServer != null)
                return _coop.IsBubbleHosting && ReferenceEquals(_confirmEndServer, _coop.EmbeddedHost?.Host);

            var session = _coop.Dedicated;
            return !_coop.IsBubbleHosting && session != null && ReferenceEquals(_confirmEndClient, session) &&
                session.State == DedicatedClientState.Playing && session.IsConnected &&
                session.JoinTicket == _confirmEndJoinTicket && session.SessionId == _confirmEndSessionId;
        }

        private void ClearEndSessionConfirm()
        {
            _confirmEndSession = false;
            _confirmEndServer = null;
            _confirmEndClient = null;
            _confirmEndJoinTicket = 0L;
            _confirmEndSessionId = 0UL;
        }

        private void CancelEndSessionConfirm()
        {
            PlayUiSound(UISounds.buttonBack);
            ClearEndSessionConfirm();
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ConfirmEndSession()
        {
            PlayUiSound(UISounds.buttonClick);
            bool current = HasCurrentEndSessionTarget();
            ClearEndSessionConfirm();
            if (!current)
            {
                _window.Status = "The session changed. Open the confirmation again.";
                Refresh();
                return;
            }

            _window.EndSession("Session stopped");
        }
        private void JoinTyped()
        {
#if !THUNDERSTORE
            // Return can submit the text field even when the visible Join button is disabled.
            if (SelfUpdater.IsBusy || SelfUpdater.IsReadyToRestart || _coop.Mods.RestartRequired) return;
#endif
            _typing = false;
            string submitted = _typedText;
            _window.UniversalJoinField = string.IsNullOrWhiteSpace(submitted) ? "127.0.0.1" : submitted.Trim();
            _window.JoinFromUniversalField(submitted);
        }

        private void SubmitPasscodeTyped()
        {
            string code = _passcodeText;
            _passcodeText = "";
            _coop.SubmitPasscodeAndRetry(code);
        }

        private void CancelPasscodeTyped()
        {
            _passcodeText = "";
            _coop.DismissJoinFailure();
        }

        private void ReadPasscodeTyping()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _typingEndedFrame = Time.frameCount;
                CancelPasscodeTyped();
                _refreshAt = 0f;
                return;
            }
            string before = _passcodeText;
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (control && Input.GetKeyDown(KeyCode.V)) _passcodeText += (GUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", "").Trim();
            foreach (char c in Input.inputString)
            {
                if (c == '\b') { if (_passcodeText.Length > 0) _passcodeText = _passcodeText.Substring(0, _passcodeText.Length - 1); }
                else if (c == '\n' || c == '\r')
                {
                    SubmitPasscodeTyped();
                    _refreshAt = 0f;
                    return;
                }
                else if (!char.IsControl(c)) _passcodeText += c;
            }
            if (_passcodeText.Length > FieldLength) _passcodeText = _passcodeText.Substring(0, FieldLength);
            if (_passcodeText != before) _refreshAt = 0f;
        }

        private void ReadTyping()
        {
#if EMBEDDED_HOST
            if (_editingHost != null) { ReadHostField(); return; }
#endif
            if (_crew.Editing) { ReadCrewTyping(); return; }
            if (Input.GetKeyDown(KeyCode.Escape)) { _typing = false; _typingEndedFrame = Time.frameCount; _refreshAt = 0f; return; }
            string field = _typedText ?? "";
            string before = field;
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (control && Input.GetKeyDown(KeyCode.V)) field += (GUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", "").Trim();
            foreach (char c in Input.inputString)
            {
                if (c == '\b') { if (field.Length > 0) field = field.Substring(0, field.Length - 1); }
                else if (c == '\n' || c == '\r')
                {
                    _typedText = field;
                    JoinTyped();
                    _refreshAt = 0f;
                    return;
                }
                else if (!char.IsControl(c)) field += c;
            }
            if (field.Length > AddressFieldLength) field = field.Substring(0, AddressFieldLength);
            if (field == before) return;
            _typedText = field;
            _window.UniversalJoinField = field;
            _refreshAt = 0f;
        }

        // What is shown

        private void Refresh()
        {
            if (_adminWindowOpen) { _adminWindowDirty = true; return; }
            _refreshAt = Time.unscaledTime + 0.2f;
            _window.RefreshView();
            RefreshAdminCapabilities();
            CheckAdminScope();
#if EMBEDDED_HOST
            RefreshRelayJoinPreview();
            if (_editingHost != null && !ReferenceEquals(_editingHost, CurrentHostOptions)) EndHostField();
            if (!ReferenceEquals(_lanOptions, CurrentHostOptions)) _lanOptions = null;
#endif
            // The list of games is wanted wherever it is offered: on the title page, and in a world
            // without a session (a guest whose session ended stays in the host's copy and may join again).
            _window.PageWantsLanSearch = true;

            BeginPage();
            var rows = new List<Entry>();
            SpawnOptionsMsg spawnOptions = CurrentSpawnOptions();
            if (!ReferenceEquals(_activeSpawnOptions, spawnOptions))
            {
                _activeSpawnOptions = spawnOptions;
                _spawnPageIndex = 0;
            }
            Entry primary = default(Entry);
#if EMBEDDED_HOST
            _hostPrimaryEntry = default;
#endif
            string body;
            bool renderedAdmin = false;
            CoopMenuUI.Mode mode = _window.ViewMode;
            if (_confirmEndSession && (!HasCurrentEndSessionTarget() || (mode != CoopMenuUI.Mode.Hosting && mode != CoopMenuUI.Mode.Joined)))
                ClearEndSessionConfirm();
            if (mode != CoopMenuUI.Mode.Offline || _window.ViewJoinFailure.Length > 0 ||
                _window.ViewConfirmWorldJoin || _window.ViewNeedsPasscode || _coop.NeedsServerKeyPrompt ||
                _coop.Reconnect.Active || (_window.ViewModsPrompt && _window.ViewMods.Deciding)
#if !THUNDERSTORE
                || _window.ViewRestartPending
#endif
                )
            {
                _serversSubPageOpen = false;
                _serversPageIndex = 0;
                _versionMismatchPrompt = null;
                _typing = false;
            }
            if (mode != CoopMenuUI.Mode.Joined && mode != CoopMenuUI.Mode.Hosting)
            {
                _helpOpen = false;
                _helpPageIndex = 0;
                ResetHelpRequestComposer();
                ResetHelpHistoryView();
            }
            SyncHelpRequestSubPage();
            SyncHelpHistorySubPage();
            if (mode != CoopMenuUI.Mode.Joined)
            {
                _joinedPageIndex = 0;
            }
            _steamInvites = _window.ViewDedicatedPlaying && mode == CoopMenuUI.Mode.Joined
                ? _steamInvites?.Sync(_coop.Dedicated) : null;
            bool canOpenCrewPage = _window.ViewDedicatedPlaying &&
                (mode == CoopMenuUI.Mode.Joined || (mode == CoopMenuUI.Mode.Hosting && _window.ViewIsBubbleHosting));
            if (!canOpenCrewPage)
            {
                _crew.Close();
            }

#if !THUNDERSTORE
            if (_window.ViewRestartPending)
            {
                body = _window.RestartSummaryShort + "\n";
                if (!_window.ViewCanRestart)
                {
                    body += "Wait for updates to finish. Save and return\nto the title screen before restarting.";
                    primary = new Entry("Back", Back);
                }
                else
                {
                    body += _window.ViewCanAutoRelaunch
                        ? "Use Restart game now or Quit game below."
                        : "Quit and reopen via Synchronizer or Steam.";
                    var quit = new Entry("Quit game", () => _window.QuitForModChanges(false));
                    if (_window.ViewCanAutoRelaunch)
                    {
                        rows.Add(quit);
                        primary = new Entry("Restart game now", () => _window.QuitForModChanges(true));
                    }
                    else primary = quit;
                }
            }
            else
#endif
#if EMBEDDED_HOST
            if (_hostedSlot != null)
            {
                body = HostedSlotPage(rows, out primary);
            }
            else if (AskingCarryover)
            {
                body = CarryoverPage(rows, out primary);
            }
            else if (_window.ViewHostThisGameConfirmation != null)
            {
                body = HostThisGameConfirmation(rows, out primary);
            }
            else if (_window.ViewHostThisGameBusy && mode == CoopMenuUI.Mode.Connecting)
            {
                body = _window.ViewHostThisGameStatus;
            }
            else if (_coop.HostThisGameStage == HostThisGameStage.Failed && _place == Place.Title && mode == CoopMenuUI.Mode.Offline)
            {
                body = _window.ViewHostThisGameStatus;
                primary = new Entry("Back", Back);
            }
            else if (_window.RecoveryScope != null)
            {
                var scope = _window.RecoveryScope;
                body = _window.RecoveryText;
                rows.Add(new Entry(_window.RecoveryAction, () => _window.StopOwnerRecovery(scope)));
                primary = new Entry("Keep reconnecting", _window.KeepReconnecting);
            }
            else
#endif
            if (_window.ViewHostedSlotChoice)
            {
                body = CoopBehaviour.HostedSlotChoiceText;
                rows.Add(new Entry("Replace from current slot", _coop.ReplaceHostedSlot));
                rows.Add(new Entry("Cancel", _coop.CancelWorldJoin));
                primary = new Entry("Resume hosted world", ConfirmWorldJoin);
            }
            else if (_window.ViewConfirmWorldJoin)
            {
                body = (_window.ViewLeavesHostCopy ? "Leave this host's world and join " : "Save this world and join ") +
                       _coop.JoinDestination + "?" +
                       (_window.ViewLeavesHostCopy ? "\nYour progress stays with that server." : "\nThe server world uses its own co-op slot.");
                rows.Add(new Entry("Cancel", _coop.CancelWorldJoin));
                primary = new Entry(_window.ViewLeavesHostCopy ? "Leave and join" : "Save and join", ConfirmWorldJoin);
            }
            else if (_window.ViewModsPrompt && _window.ViewMods.Deciding)
            {
                body = !string.IsNullOrEmpty(_window.ViewMods.ScrollText)
                    ? _window.ViewMods.ScrollText
                    : (_window.ViewMods.Text ?? "");
#if !THUNDERSTORE
                if (!string.IsNullOrEmpty(_window.ViewMods.CoopTarget))
                    rows.Add(new Entry("Switch to v" + _window.ViewMods.CoopTarget + " (GitHub)", _window.SwitchOnJoin, _window.CanSwitchOnJoin));
                if (_window.ViewMods.CanMatchServerMods && !string.IsNullOrEmpty(_window.ViewMods.MatchServerModsLabel))
                    rows.Add(new Entry(_window.ViewMods.MatchServerModsLabel, _coop.Mods.MatchServerMods, true));
                if (_window.ViewMods.CanDownload || string.IsNullOrEmpty(_window.ViewMods.CoopTarget))
                    rows.Add(new Entry(_window.ViewMods.DownloadLabel, _coop.Mods.Download, _window.ViewMods.CanDownload));
#endif
                rows.Add(new Entry("Join anyway", _coop.Mods.JoinAnyway, _window.ViewMods.CanJoinAnyway));
                primary = new Entry("Cancel", _coop.Mods.Cancel);
            }
            else if (_confirmEndSession)
            {
                if (mode == CoopMenuUI.Mode.Hosting)
                {
                    body = "Stop this Bubble World Server?\nConnected players will be disconnected and world state will be saved.";
                    rows.Add(new Entry("Yes, stop server", ConfirmEndSession));
                }
                else
                {
                    body = "Disconnect from " + HostName() + "?\nYour progress is saved.";
                    rows.Add(new Entry("Yes, disconnect", ConfirmEndSession));
                }
                primary = new Entry("Cancel", CancelEndSessionConfirm);
            }
            else if (mode == CoopMenuUI.Mode.Offline && _coop.NeedsServerKeyPrompt)
            {
                body = "The key of " + _coop.JoinDestination + " has changed.\n" + CoopMenuUI.ServerKeyChangedText;
                rows.Add(new Entry("Trust new key", _coop.TrustServerKeyAndRetry));
                primary = new Entry("Cancel", _coop.DismissJoinFailure);
            }
            else if (mode == CoopMenuUI.Mode.Offline && (_window.ViewNeedsPasscode || _coop.NeedsPasscodePrompt))
            {
                string caret = (int)(Time.unscaledTime * 2f) % 2 == 0 ? "_" : " ";
                string masked = new string('*', Math.Min(20, _passcodeText.Length));
                body = (_window.ViewPasscodeWrong ? "Incorrect passcode for " : "Passcode required for ") +
                       _coop.JoinDestination + ".\nType the server passcode and press Enter.";
                rows.Add(new Entry("Passcode: " + masked + caret, () => { }));
                rows.Add(new Entry("Cancel", CancelPasscodeTyped));
                primary = new Entry("Join", SubmitPasscodeTyped);
            }
            else if (mode == CoopMenuUI.Mode.Offline && _window.ViewJoinFailure.Length > 0)
            {
                if (_window.ViewJoinFailureIsProtocolMismatch)
                {
                    body = BuildVersionMismatchPage(new VersionMismatchPrompt
                    {
                        ServerName = _coop.JoinDestination,
                        Reason = _window.ViewJoinFailure,
                        TargetVersion = _window.ViewServerMismatchVersion,
                    }, rows, out primary, failedJoin: true);
                }
                else
                {
                    body = "Could not join " + _coop.JoinDestination + ".\n" + _window.ViewJoinFailure;
                    rows.Add(new Entry("Back to the list", _coop.DismissJoinFailure));
                    primary = new Entry("Retry", RetryFailedJoin, _window.ViewCanJoin);
                }
            }
            else if (mode == CoopMenuUI.Mode.Offline && _versionMismatchPrompt != null)
            {
                body = BuildVersionMismatchPage(_versionMismatchPrompt, rows, out primary);
            }
            else if (mode == CoopMenuUI.Mode.Offline && _coop.Reconnect.Active)
            {
                int secs = _coop.Reconnect.SecondsRemaining(Time.unscaledTime);
                body = _coop.Reconnect.Lead + (_coop.Reconnect.Target?.Label ?? "host") +
                       "\nin " + secs + "s (attempt " + (_coop.Reconnect.Attempt + 1) + "/" + _coop.Reconnect.MaxAttempts + ")...";
                rows.Add(new Entry("Cancel reconnect", _coop.CancelReconnect));
                primary = new Entry("Reconnect now", _coop.TriggerReconnectNow);
            }
            else if (mode == CoopMenuUI.Mode.Connecting)
            {
                if (spawnOptions != null)
                {
                    body = BuildSpawnSelection(spawnOptions, rows);
                    primary = new Entry("Cancel", () => _window.EndSession("Connection cancelled"),
                                        !_coop.LeavingWorld && !_coop.SavingBeforeJoin && !_coop.FastReconnectFallbackPending && !GameState.currentlyLoading);
                }
                else
                {
                    body = _window.ViewConnectingText.Length > 0 ? _window.ViewConnectingText
                         : (_coop.JoinProgress.Length > 0 ? _coop.JoinProgress + "..."
                         : "Connecting to " + _coop.JoinDestination + "...");
                    primary = new Entry("Cancel", () => _window.EndSession("Connection cancelled"),
                                        !_coop.LeavingWorld && !_coop.SavingBeforeJoin && !_coop.FastReconnectFallbackPending && !GameState.currentlyLoading);
                }
            }
            else if (_adminScope != null && (mode == CoopMenuUI.Mode.Hosting || mode == CoopMenuUI.Mode.Joined))
            {
                body = BuildAdminTools(rows, out primary);
                renderedAdmin = true;
            }
            else if (mode == CoopMenuUI.Mode.Hosting) body = Hosting(rows, out primary);
            else if (mode == CoopMenuUI.Mode.Joined)
            {
                if (_helpRequestOpen)
                {
                    body = BuildHelpRequestSubPage(rows, out primary);
                }
                else if (_helpHistoryOpen)
                {
                    body = BuildHelpHistorySubPage(rows, out primary);
                }
                else if (_helpOpen)
                {
                    body = BuildHelpSubPage(rows, out primary);
                }
                else if (_steamInvites != null)
                {
                    body = BuildSteamInvites(rows, out primary);
                }
                else if (_window.ViewDedicatedPlaying && _crew.Open)
                {
                    body = BuildCrewSubPage(rows, out primary);
                }
                else
                {
                    body = PlayerSupportCaption("Connected to " + HostName() + CrewSummary() + (_window.ViewSharedWallet ? "\nShared crew wallet." : ""));
                    var actions = new List<Entry>(6);
                    AddPlayerSupportEntries(actions);
                    AddAdminToolsEntry(actions);
                    AddCrewEntries(actions);
                    AddHeraldScrollEntry(actions);
                    actions.Add(new Entry("Invite via Steam", () => ShowSteamInvites(SteamInvitePicker.Open(_coop.Dedicated))));
                    actions.Add(SettingsEntry());
                    actions.Add(HelpEntry());
                    _footerTeleport = TeleportEntry();
                    PaginateEntries(actions, rows, ref _joinedPageIndex, delta => { _joinedPageIndex += delta; Refresh(); });
                    _footerExit = new Entry("Disconnect...", () => RequestEndSessionConfirm(embedded: false));
                    primary = new Entry("Resume", ResumeSession);
                }
            }
            else body = JoinList(rows, out primary, _place == Place.World);

            if (!renderedAdmin) CloseAdminTools();
            string message = renderedAdmin || _versionMismatchPrompt != null || _window.ViewJoinFailureIsProtocolMismatch ||
                body.StartsWith("Admin teleport invitation\n",StringComparison.Ordinal) ? "" : _window.ViewMessage;
#if EMBEDDED_HOST
            if (_hostedSlot != null || _window.ViewHostThisGameConfirmation != null || _window.ViewHostThisGameBusy) message = "";
#endif
            if (message.Length > 0 && body.IndexOf(message, StringComparison.Ordinal) < 0) body += "\n" + message;
            Show(body, rows, primary);
        }

        private void AddHeraldScrollEntry(List<Entry> actions)
        {
            var session = _coop.Dedicated;
            if (session?.State != DedicatedClientState.Playing || !ModApiRuntime.CanRecoverHeraldScroll(out _)) return;
            long ticket = session.JoinTicket;
            bool Current() => ReferenceEquals(session, _coop.Dedicated) && ticket == session.JoinTicket &&
                session.State == DedicatedClientState.Playing;
            void Notify(string message)
            {
                if (!Current()) return;
                _window.Status = message;
                _coop.ShowToast(message);
            }
            actions.Add(new Entry("Recover Herald Scroll", () =>
            {
                if (!Current()) return;
                if (_coop.WorldGameplayPaused) Notify("Resume the world first.");
                else if (!ModApiRuntime.TryRecoverHeraldScroll(Notify)) Notify("Please wait and try again.");
            }));
        }

        private SpawnOptionsMsg CurrentSpawnOptions()
        {
            var session = _coop.Dedicated;
            return session != null && session.State == DedicatedClientState.WaitingSpawnSelection
                ? session.PendingSpawnOptions
                : null;
        }

        private string BuildSpawnSelection(SpawnOptionsMsg options, List<Entry> rows)
        {
            var ded = _coop.Dedicated;
            if (ded != null && ded.NeedsLegacyProfileDecision && ded.PendingLegacyProfile != null)
            {
                _legacyPromptLayout = true;
                LegacyGuestReadResult legacy = ded.PendingLegacyProfile;
                if (legacy.Status == LegacyGuestProfileStatus.Readable && legacy.Payload != null)
                {
                    rows.Add(new Entry(LegacyGuestCharacter.AnswerBringIt, () =>
                    {
                        if (ReferenceEquals(options, CurrentSpawnOptions()))
                        {
                            ded.ChooseBringLegacyCharacter();
                            _spawnPageIndex = 0;
                            Refresh();
                        }
                    }));
                    rows.Add(new Entry(LegacyGuestCharacter.AnswerStartNew, () =>
                    {
                        if (ReferenceEquals(options, CurrentSpawnOptions()))
                        {
                            ded.ChooseStartNewCharacter();
                            _spawnPageIndex = 0;
                            Refresh();
                        }
                    }));
                    string summary = LegacyGuestCharacter.PromptQuestion + "\n" +
                        "Money: " + LegacyGuestCharacter.FormatMoneySummary(legacy.Payload.Currencies) + "\n" +
                        "Belt items: " + LegacyGuestCharacter.FormatBeltSummary(legacy) +
                        (legacy.UsedBackup ? " (from backup)" : "");
                    string unknownWarning = LegacyGuestCharacter.FormatUnknownItemsWarning(legacy);
                    if (!string.IsNullOrEmpty(unknownWarning))
                        summary += "\n" + unknownWarning;
                    return summary;
                }

                rows.Add(new Entry(LegacyGuestCharacter.AnswerStartNew, () =>
                {
                    if (ReferenceEquals(options, CurrentSpawnOptions()))
                    {
                        ded.ChooseStartNewCharacter();
                        _spawnPageIndex = 0;
                        Refresh();
                    }
                }));
                return LegacyGuestCharacter.FormatUnreadableMessage(legacy.Error);
            }

            bool bringingOldCharacter = ded != null && ded.PendingLegacyDecision == LegacyProfileDecision.BringIt;
            var all = new List<Entry>();
            foreach (SpawnOptionDto option in options.Options ?? Array.Empty<SpawnOptionDto>())
            {
                if (option == null) continue;
                string label;
                if (option.StarterAmount > 0 && !bringingOldCharacter)
                {
                    string currency = FormatCompactCurrencyLabel(option.CurrencyRegion);
                    string funds = "+" + option.StarterAmount + (string.IsNullOrEmpty(currency) ? "" : " " + currency);
                    label = string.IsNullOrEmpty(option.HullName)
                        ? option.Title + " (" + funds + ")"
                        : option.Title + " (" + option.HullName + ", " + funds + ")";
                }
                else
                {
                    label = string.IsNullOrEmpty(option.HullName) ? option.Title : option.Title + " (" + option.HullName + ")";
                }
                all.Add(new Entry(label, () =>
                {
                    // A stale native button must not submit an option against the next offer.
                    if (ReferenceEquals(options, CurrentSpawnOptions()))
                        _coop.Dedicated.SelectSpawnOption(option);
                }));
            }
            PaginateEntries(all, rows, ref _spawnPageIndex, delta => { _spawnPageIndex += delta; Refresh(); });
            return "Choose your starting location\n" +
                   (bringingOldCharacter
                       ? "Bringing your earlier co-op character"
                       : (options.CrewMode == 1 ? "One crew for the whole server" : "Sail alone or form teams"));
        }

        private void ShowSteamInvites(SteamInvitePicker picker)
        {
            _steamInvites = picker;
            Refresh();
        }

        private string BuildSteamInvites(List<Entry> rows, out Entry primary)
        {
            var picker = _steamInvites;
            if (picker.Confirming)
                rows.Add(new Entry("Cancel", Back));
            else
            {
                for (int i = picker.First; i < picker.End; i++)
                {
                    int slot = i;
                    rows.Add(new Entry(picker.Label(slot), () => ShowSteamInvites(picker.Select(slot))));
                }
                SetPager(picker.Page, picker.Pages, delta => ShowSteamInvites(picker.Move(delta)));
                _rowsFromTop = true;
            }
            primary = new Entry(picker.Primary, () =>
            {
                if (_steamInvites == picker)
                    ShowSteamInvites(picker.Activate(_coop.Dedicated));
            });
            _heading = "Invite";
            return picker.Message;
        }

        private void OpenServersSubPage()
        {
            PlayUiSound(UISounds.buttonClick);
            _serversSubPageOpen = true;
            _serverRows.Clear();
            _serversPageIndex = 0;
            _typing = false;
            Refresh();
        }

        private void StartTypingFromServers()
        {
            _serversSubPageOpen = false;
            _serversPageIndex = 0;
            StartTyping();
        }

        private static string FormatCompactCurrencyLabel(int index)
        {
            try { return PlayerGold.GetCurrencySymbol(index); }
            catch { return new[] { "AL", "EM", "AE", "FF" }[Math.Max(0, Math.Min(3, index))]; }
        }

        private string JoinList(List<Entry> rows, out Entry primary, bool world)
        {
#if EMBEDDED_HOST
            if (!world && _relayJoinWindow != null) return RelayJoinPreview(rows, out primary);
#endif
            bool canJoin = _window.ViewCanJoin;
            primary = _typing
                ? new Entry("Join", JoinTyped, canJoin)
                : new Entry("Join by address", StartTyping, canJoin);
            if (PatchHealth.Blocker != null)
            {
                _serversSubPageOpen = false;
                rows.Add(Network());
                if (!_typing) rows.Add(SettingsEntry());
                return "Co-op is unavailable: " + PatchHealth.Blocker;
            }

            if (_typing)
            {
                string caret = (int)(Time.unscaledTime * 2f) % 2 == 0 ? "_" : " ";
                rows.Add(new Entry("Address: " + Tail(_typedText ?? "", RowWidth - 10) + caret, JoinTyped, canJoin));
                return "Enter a server address (IP or domain, with optional port) or paste a Steam server invite. Leave blank for this PC.";
            }

            var keys = new List<string>();
            List<Entry> available = CollectAvailableServers(canJoin, keys, out int unverifiedSavedCount);
            if (_serversSubPageOpen)
            {
                _heading = "Servers";
                _rowsFromTop = true;
                List<Entry> shown = _serverRows.Arrange(keys, available, gone => new Entry(
                    gone.Label.EndsWith(" (gone)", StringComparison.Ordinal) ? gone.Label : Clip(gone.Label, RowWidth - 7) + " (gone)", null, false));
                PaginateEntries(shown, rows, ref _serversPageIndex, delta => { _serversPageIndex += delta; Refresh(); });
                primary = new Entry("Join by address", StartTypingFromServers, canJoin);
#if !THUNDERSTORE
                if (_window.ViewSelfUpdateBusy) return _window.ViewSelfUpdateStatus;
#endif
                return available.Count > 0 ? ServerListHeading(available.Count, unverifiedSavedCount)
                    : "Looking for servers and friends... Use 'Join by address' to connect to a remote server.";
            }

            // Fixed places: an entry that appears later must not move the others under the pointer.
            string last = _window.ViewSavedTarget.Replace(" (dedicated)", "");
            var servers = new Entry("Find a server (" + available.Count + ")", OpenServersSubPage);
            if (world)
            {
                rows.Add(last.Length > 0 ? new Entry("Join again: " + last, _window.JoinSaved, canJoin) : default(Entry));
                rows.Add(servers);
                rows.Add(SettingsEntry());
                _footerTeleport = TeleportEntry();
            }
#if EMBEDDED_HOST
            else
            {
#if !THUNDERSTORE
                if (_window.ViewActiveSuppressedCount > 0)
                    rows.Add(new Entry(_window.ViewCanAutoRelaunch ? "Restore all mods & restart" : "Quit to restore all mods",
                        () => _window.QuitForModChanges(_window.ViewCanAutoRelaunch, restore: true), _window.ViewCanRestart));
#endif
                if (last.Length > 0) rows.Add(servers);
                rows.Add(new Entry("Receive Steam invite...", OpenRelayJoinPreview, canJoin && CanUseRelayJoinPreview()));
            }
#else
            else if (last.Length > 0) rows.Add(servers);
#endif
            string body = "Choose a server to join.";
            if (!world)
            {
                rows.Add(primary);
                _titleActions = true;
                // Keep the destination above the short native blue button, including long LAN names.
                body = last.Length > 0 ? "Last server\n" + Clip(last, BodyWidth) : "Join a server, or load a solo save to host.";
                primary = last.Length > 0 ? new Entry("Join again", _window.JoinSaved, canJoin) : servers;
            }
#if EMBEDDED_HOST
            if (world && _window.ViewHostThisGameVisible)
            {
                _hostPrimaryEntry = new Entry(CoopMenuUI.HostThisGameLabel, () => { _window.OpenHostThisGameConfirmation(); Refresh(); },
                    _window.ViewCanHostThisGame);
                if (!_window.ViewCanHostThisGame && _window.ViewHostThisGameReason.Length != 0)
                    body = _window.ViewHostThisGameReason;
            }
            if (_window.ViewHostThisGameStatus.Length != 0)
                body = _window.ViewHostThisGameStatus + "\n" + body;
#endif
#if !THUNDERSTORE
            if (_window.ViewSelfUpdateBusy) return _window.ViewSelfUpdateStatus;
            if (_window.ViewActiveSuppressedCount > 0)
                body = "Server mod mode: " + _window.ViewActiveSuppressedCount + " disabled for " +
                    Clip(_window.ViewActiveSuppressedServer, 15) + "\nFull pack returns on next launch.\n" + body;
#endif
            return _window.ViewClientSlot > 0
                ? "[Client #" + (_window.ViewClientSlot + 1) + ": " + _coop.LocalPlayerName + "] " + body : body;
        }

        private static string ServerListHeading(int total, int unverifiedSavedCount)
            => (unverifiedSavedCount == 0 ? "Available servers" :
                unverifiedSavedCount == total ? "Saved servers" : "Servers and friends") + " (" + total + ")";

        private List<Entry> CollectAvailableServers(bool canJoin, List<string> keys, out int unverifiedSavedCount)
        {
            var list = new List<Entry>();
            unverifiedSavedCount = 0;
            LanHost[] hosts = _window.ViewLanHosts ?? Array.Empty<LanHost>();
            SteamFriendInfo[] liveFriends = _window.SteamReady ? _window.SteamFriends : null;

            // 1. Live discovered LAN & bookmarked remote Dedicated servers
            for (int i = 0; i < hosts.Length; i++)
            {
                LanHost host = hosts[i];
                bool sameProtocol = Protocol.CanJoinAdvertised(host.ProtocolVersion, host.IsDedicated);
                bool full = host.Players >= host.MaxPlayers;
                keys.Add(LiveHostKey(host));
                if (!sameProtocol)
                {
                    LanHost mismatchHost = host;
                    list.Add(new Entry(FormatLanHostRow(mismatchHost),
                                       () => OpenVersionMismatchPrompt(mismatchHost), canJoin));
                }
                else
                {
                    list.Add(new Entry(FormatLanHostRow(host),
                                       () => _window.JoinLan(host), canJoin && host.Accepting && !full));
                }
            }

            // 2. Active Steam friends on a Dedicated server
            if (liveFriends != null)
            {
                var seenDedicatedFriends = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (SteamFriendInfo friend in liveFriends)
                {
                    if (!friend.Hosting) continue;
                    string rowKey = "steam:" + friend.Id;
                    if (friend.IsDedicated && !string.IsNullOrEmpty(friend.DedicatedHost) && friend.DedicatedPort > 0)
                    {
                        if (IsEndpointLive(friend.DedicatedHost, friend.DedicatedPort, hosts, _coop.LanSearch))
                            continue;
                        string key = friend.DedicatedHost.Trim() + ":" + friend.DedicatedPort;
                        if (!seenDedicatedFriends.Add(key))
                            continue;
                        rowKey = key;
                    }
                    SteamFriendInfo chosen = friend;
                    keys.Add(rowKey);
                    if (!chosen.SameVersion)
                    {
                        list.Add(new Entry(FormatSteamFriendRow(chosen),
                                           () => OpenSteamVersionMismatchPrompt(chosen), canJoin));
                    }
                    else
                    {
                        list.Add(new Entry(FormatSteamFriendRow(chosen),
                                           () => _window.JoinFriend(chosen), canJoin && CoopMenuUI.CanJoinSteamFriend(chosen)));
                    }
                }
            }

            // 3. Keep remembered Dedicated VPS rows visible before a unicast status response.
            // A live LAN/beacon or Steam-friend row for the same endpoint takes precedence.
            foreach (SavedHostEntry entry in HostBookmarks.DedicatedWithoutLiveStatus(_window.ViewBookmarks, saved =>
            {
                if (IsEndpointLive(saved.Address, saved.Port, hosts, _coop.LanSearch)) return true;
                if (liveFriends == null) return false;
                foreach (SteamFriendInfo friend in liveFriends)
                    if (friend.Hosting && friend.IsDedicated &&
                        friend.DedicatedPort == saved.Port &&
                        string.Equals(friend.DedicatedHost, saved.Address, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }))
            {
                const string prefix = "[Server] ", suffix = " (saved)";
                string name = string.IsNullOrWhiteSpace(entry.HostName) ? entry.ShortEndpoint : entry.HostName.Trim();
                if (name.Length > RowWidth - prefix.Length - suffix.Length)
                    name = name.Substring(0, RowWidth - prefix.Length - suffix.Length - 1) + ".";
                SavedHostEntry selected = entry;
                keys.Add(EndpointKey(entry.Address, entry.Port));
                list.Add(new Entry(prefix + name + suffix, () => _window.JoinBookmark(selected), canJoin));
                unverifiedSavedCount++;
            }

            return list;
        }

        private void OpenVersionMismatchPrompt(LanHost host)
        {
            PlayUiSound(UISounds.buttonClick);
            string serverName = !string.IsNullOrWhiteSpace(host.HostName) ? host.HostName.Trim() : host.Address;
            _versionMismatchPrompt = new VersionMismatchPrompt
            {
                ServerName = string.IsNullOrWhiteSpace(serverName) ? "Server" : serverName,
                Reason = "Server protocol " + host.ProtocolVersion + ", yours " + Protocol.Version + ".",
                TargetVersion = CoopMenuUI.ResolveAdvertisedSwitchVersion(host.ModVersion, Plugin.Version),
            };
            Refresh();
        }

        private void OpenSteamVersionMismatchPrompt(SteamFriendInfo friend)
        {
            PlayUiSound(UISounds.buttonClick);
            _versionMismatchPrompt = new VersionMismatchPrompt
            {
                ServerName = string.IsNullOrWhiteSpace(friend.Name) ? "Steam friend" : friend.Name.Trim(),
                Reason = "This session uses a different SailwindCoop protocol version.",
                TargetVersion = "",
            };
            Refresh();
        }

        private void RetryFailedJoin()
        {
#if !THUNDERSTORE
            if (SelfUpdater.IsBusy || SelfUpdater.IsReadyToRestart || _coop.Mods.RestartRequired) return;
#endif
            if (!_coop.IsDedicatedActive && !_coop.LeavingWorld && !_coop.SavingBeforeJoin) _coop.RetryJoin();
        }

        private string BuildVersionMismatchPage(VersionMismatchPrompt prompt, List<Entry> rows, out Entry primary,
            bool failedJoin = false)
        {
            _heading = "Version";
            // The standard four lines truncate the recovery instructions or updater error.
            // This layout reserves eight lines and still leaves room for two action rows.
            _legacyPromptLayout = true;
            string target = prompt.TargetVersion;
            string server = ModVersions.SanitizeWireToken(AdminAuditText.Clean(prompt.ServerName), LegacyPromptBodyWidth);
            string reason = ModVersions.SanitizeWireToken(AdminAuditText.Clean(prompt.Reason), 92);
            string body = server + "\n" + Wrap(reason, LegacyPromptBodyWidth, 2);
            var back = failedJoin ? new Entry("Back to the list", Back) : new Entry("Back", Back);
            primary = back;
            if (!string.IsNullOrEmpty(target))
                body += "\nServer runs v" + target + " (you have v" + Plugin.Version + ").";
#if !THUNDERSTORE
            if (_window.ViewSelfUpdateBusy)
                return body + "\nUpdating to v" + _window.ViewSelfUpdateActiveVersion + ":\n" + _window.ViewSelfUpdateStatus;
#endif
            if (failedJoin) rows.Add(new Entry("Retry join", RetryFailedJoin, _window.ViewCanJoin));
            if (string.IsNullOrEmpty(target))
            {
#if !THUNDERSTORE
                return body + "\nAsk the host for the matching SailwindCoop build and install it manually.";
#else
                return body + "\nInstall the matching SailwindCoop version in your mod manager, then restart.";
#endif
            }
#if !THUNDERSTORE
            if (_window.ViewSelfUpdateFailed && _window.ViewSelfUpdateActiveVersion == target)
                body += "\nUpdate failed: " + AdminAuditText.Clean(_window.ViewSelfUpdateError);
            rows.Add(back);
            string label = "Switch to v" + target + " (GitHub)";
            primary = new Entry(label.Length <= RowWidth ? label : "Switch version (GitHub)", () =>
            {
                _window.StartVersionSwitch(target);
                Refresh();
            });
            return body;
#else
            return body + "\nSwitch to v" + target + " in your mod manager (r2modman / Gale), then restart.";
#endif
        }

        private static string EndpointKey(string address, int port) => (address ?? "").Trim() + ":" + port;

        // A saved server that starts to answer stays in its row, also when it was saved by name.
        private string LiveHostKey(LanHost host)
        {
            foreach (SavedHostEntry saved in _window.ViewBookmarks ?? Array.Empty<SavedHostEntry>())
                if (saved != null && _coop.LanSearch != null && _coop.LanSearch.TryGetLiveHost(saved.Address, saved.Port, out LanHost live) &&
                    live.SessionId == host.SessionId)
                    return EndpointKey(saved.Address, saved.Port);
            return EndpointKey(host.Address, host.Port);
        }

        private static bool IsEndpointLive(string address, int port, LanHost[] liveHosts, LanSearch lanSearch)
        {
            if (string.IsNullOrWhiteSpace(address) || port <= 0) return false;
            if (lanSearch != null && lanSearch.TryGetLiveHost(address, port, out LanHost live) && live.IsDedicated)
                return true;
            if (liveHosts == null) return false;
            for (int i = 0; i < liveHosts.Length; i++)
            {
                LanHost h = liveHosts[i];
                if (h.Port != port) continue;
                if (string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (LanHostList.IsLoopback(address) && LanHostList.IsLoopback(h.Address))
                    return true;
            }
            return false;
        }

        private static string FormatLanHostRow(LanHost host)
        {
            bool sameProtocol = Protocol.CanJoinAdvertised(host.ProtocolVersion, host.IsDedicated);
            bool full = host.Players >= host.MaxPlayers;
            string suffix = !sameProtocol ? " (ver)"
                          : !host.Accepting ? " (lock)"
                          : full ? " (full)"
                          : " " + host.Players + "/" + host.MaxPlayers;
            string prefix = host.IsDedicated ? "[Server] " : "Join ";
            string rawName = string.IsNullOrWhiteSpace(host.HostName) ? "Host" : host.HostName.Trim();
            int maxName = Math.Max(6, RowWidth - prefix.Length - suffix.Length);
            string clipped = rawName.Length > maxName ? rawName.Substring(0, maxName - 1) + "." : rawName;
            return prefix + clipped + suffix;
        }

        private static string FormatSteamFriendRow(SteamFriendInfo friend)
        {
            string suffix = !friend.SameVersion ? " (ver)" : "";
            string prefix = friend.IsDedicated ? "[Server] " : "Friend: ";
            string rawName = string.IsNullOrWhiteSpace(friend.Name) ? "Friend" : friend.Name.Trim();
            int maxName = Math.Max(6, RowWidth - prefix.Length - suffix.Length);
            string clipped = rawName.Length > maxName ? rawName.Substring(0, maxName - 1) + "." : rawName;
            return prefix + clipped + suffix;
        }

        private string Hosting(List<Entry> rows, out Entry primary)
        {
            if (_helpRequestOpen)
                return BuildHelpRequestSubPage(rows, out primary);
            if (_helpHistoryOpen)
                return BuildHelpHistorySubPage(rows, out primary);
            if (_helpOpen)
                return BuildHelpSubPage(rows, out primary);
#if EMBEDDED_HOST
            if (_window.PreviewHosting && !_crew.Open) return HostControls(rows, out primary);
#endif
            if (!_window.ViewIsBubbleHosting)
            {
                primary = default;
                return "No local WorldServer is running.";
            }
            if (_crew.Open)
                return BuildCrewSubPage(rows, out primary);
            var actions = new List<Entry>();
            AddPlayerSupportEntries(actions);
            AddAdminToolsEntry(actions);
            AddCrewEntries(actions);
            AddHeraldScrollEntry(actions);
            bool canCopy = (_window.ViewBubbleSteamRelay && _window.ViewBubbleSteamId != 0UL) || _window.ViewHostAddress.Length > 0;
            actions.Add(new Entry(_window.ViewBubbleSteamRelay ? "Copy Steam address" : "Copy address", _window.CopyHostAddress, canCopy));
            actions.Add(new Entry(_window.ViewBubbleAcceptingClients ? "Access: Open" : "Access: Locked", _window.ToggleAccepting));
            actions.Add(_window.ViewBubbleHasSourceSave
                ? new Entry("Sync world to save", () => _coop.SyncEmbeddedBubbleWorldToSave())
                : new Entry("Save checkpoint", () => _coop.SaveEmbeddedBubbleWorldCheckpoint()));
            actions.Add(SettingsEntry());
            actions.Add(HelpEntry());
            _footerTeleport = TeleportEntry();
            PaginateEntries(actions, rows, ref _hostControlsPage, delta => { _hostControlsPage += delta; Refresh(); });
            _footerExit = new Entry("Stop server...", () => RequestEndSessionConfirm(embedded: true));
            primary = new Entry("Resume", ResumeSession);
            string addrLine = _window.ViewBubbleSteamRelay && _window.ViewBubbleSteamId != 0UL
                ? ("Steam: steam:" + _window.ViewBubbleSteamId)
                : (_window.ViewHostAddress.Length > 0 ? "Address: " + _window.ViewHostAddress : _window.ViewBubbleHostSummary);
            return PlayerSupportCaption("Multi-Ship Server on port " + _window.ViewBubbleHostPort +
                   (_window.ViewBubbleAcceptingClients ? "." : " (locked).") + "\n" + addrLine);
        }

        private string HostName()
        {
            if (LocalInstanceSlot.CurrentSlot <= 0)
            {
                string savedName = Plugin.Cfg.LastJoinPlayerName.Value;
                if (!string.IsNullOrWhiteSpace(savedName)) return savedName.Trim();
            }
            return _coop.JoinDestination;
        }

        private Entry Network()
            => new Entry("Network: " + (_window.SteamMode ? "Steam" : "LAN"), () => _window.UseSteam(!_window.SteamMode),
                         !_coop.IsDedicatedActive && !_coop.IsBubbleHosting);

        private Entry SettingsEntry() => new Entry("Settings", OpenSettings);

        private void Show(string body, List<Entry> rows, Entry primary)
        {
            // Render server/player supplied details as plain text in the native admin page;
            // keep the underlying reason, query and IDs unchanged for typed requests.
            SetAdminPlainTextMode(_adminScope != null);
            if (_adminScope != null) body = AdminAuditText.Plain(body);
            GuardAdminEntries(rows, ref primary);
            if (_pageTitle != null) _pageTitle.text = _heading;
            // Explicitly restore the copied native layout when leaving Host setup, Help, or Legacy prompt.
            bool crowded = rows.Count >= Rows && !_hostSetupLayout && !_helpLayout && !_legacyPromptLayout;
            bool topAnchor = _hostSetupLayout || _helpLayout || _legacyPromptLayout || crowded;
            _body.anchor = topAnchor ? TextAnchor.UpperCenter : _bodyAnchor;
            Transform bodyTransform = _body.transform;
            float bodyY = _helpLayout ? HelpBodyY : _legacyPromptLayout ? LegacyPromptBodyY : _hostSetupLayout ? HostSetupBodyY : BodyY;
            float bodyScale = _helpLayout ? HelpBodyScale : _legacyPromptLayout ? LegacyPromptBodyScale : _hostSetupLayout ? HostSetupBodyScale : BodyScale;
            int bodyLines = _helpLayout ? HelpBodyLines : _legacyPromptLayout ? LegacyPromptBodyLines : _hostSetupLayout ? HostSetupBodyLines : BodyLines;
            int bodyWidth = _legacyPromptLayout ? LegacyPromptBodyWidth : BodyWidth;
            if (crowded)
            {
                // Four native lines below the ribbon must end above the first button.
                bodyY = 1.43f;
                bodyScale = HostSetupBodyScale;
            }
            bodyTransform.localPosition = new Vector3(bodyTransform.localPosition.x, bodyY, LabelZ);
            bodyTransform.localScale = Vector3.one * bodyScale;
            _body.text = Wrap(WithPageNumber(body), bodyWidth, bodyLines);
            _layoutChanged = false;
            // Keep Teleport to boat outside PaginateEntries so it stays visible across pages
            // without pushing a 5-action session menu onto a second page.
            Entry teleport = _footerTeleport;
            int teleportIndex = rows.FindIndex(entry => entry.Action == (Action)TeleportToBoat);
            if (teleportIndex >= 0)
            {
                if (teleport.Label == null) teleport = rows[teleportIndex];
                rows.RemoveAt(teleportIndex);
            }
            int titleCount = _titleActions ? rows.Count : 0;
            if (_titleRowCount != titleCount)
            {
                _titleRowCount = titleCount;
                _layoutChanged = true;
                bool title = titleCount > 0;
                // Distribute the title actions between the caption and native blue button.
                for (int i = 0; i < Rows; i++)
                {
                    float y = title ? PrimaryY + (Rows - i) * (titleCount == 3 ? 0.334f : 0.278f)
                        : FirstRowY - RowStep * i;
                    Arrange(_rows[i].Root.transform, y, title ? 0.26f : 0.24f, title ? 0.015f : 0.0125f);
                }
                Arrange(_teleportFooter.Root.transform, BackY, title ? 0.22f : 0.18f, title ? 0.0125f : 0.0076f);
                _teleportFooter.Root.transform.localPosition = new Vector3(title ? 0.59f : TeleportFooterX, BackY, FrontZ);
                SetWidth(_teleportFooter.Root.transform, title ? 0.56f : TeleportFooterWidth);
            }
            Fill(_teleportFooter, _titleActions ? SettingsEntry() : teleport);
            Fill(_exitFooter, _footerExit);
            LayoutVersionFooter(teleport.Label != null || _footerExit.Label != null);

            // What is always offered stays at the bottom; an open list grows downwards instead.
            int first = _rowsFromTop ? 0 : Rows - Mathf.Min(rows.Count, Rows);
            for (int i = 0; i < Rows; i++)
            {
                int index = i - first;
                Fill(_rows[i], index >= 0 && index < rows.Count ? rows[index] : default(Entry));
            }
#if EMBEDDED_HOST
            bool paired = _hostPrimaryEntry.Label != null;
            if (_hostPrimary.Root.activeSelf != paired)
            {
                // Both buttons share the same horizontal line and blue template.
                // Restore the original single-button layout on every other page.
                Arrange(_primary.Root.transform, PrimaryY, 0.26f, paired ? 0.012f : 0.014f);
                _primary.Root.transform.localPosition = new Vector3(paired ? -0.43f : 0f, PrimaryY, FrontZ);
                SetWidth(_primary.Root.transform, paired ? 0.80f : _singlePrimaryWidth);
                _layoutChanged = true;
            }
            Fill(_hostPrimary, _hostPrimaryEntry);
#endif
            Fill(_primary, primary);
            ShowPager();
            // Colliders of a paused world do not follow by themselves.
            if (_layoutChanged && !Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void LayoutVersionFooter(bool hasTeleport)
        {
            var label = _versionLabel.GetComponent<TextMesh>();
            if (label != null)
            {
                label.anchor = hasTeleport ? TextAnchor.MiddleRight : TextAnchor.LowerLeft;
                label.alignment = hasTeleport ? TextAlignment.Right : TextAlignment.Left;
            }
            _versionLabel.localPosition = new Vector3(hasTeleport ? VersionFooterRightX : VersionX,
                hasTeleport ? BackY : VersionY, LabelZ);
            _versionLabel.localScale = Vector3.one * (hasTeleport ? VersionFooterScale : VersionScale);
        }

        private void Fill(Row row, Entry entry)
        {
            bool shown = entry.Label != null;
            if (row.Root.activeSelf != shown) { row.Root.SetActive(shown); _layoutChanged = true; }
            row.Action = entry.Enabled ? entry.Action : null;
            if (!shown) return;
            row.Text.text = Clip(entry.Label, RowWidth);
            Color color = row.Color;
            if (!entry.Enabled) color.a *= 0.4f;
            row.Text.color = color;
            if (row.Button != null) row.Button.unclickable = !entry.Enabled;
        }

        private static string Clip(string text, int width)
            => text.Length <= width ? text : text.Substring(0, width - 3) + "...";

        private static string Tail(string text, int width)
            => text.Length <= width ? text : "..." + text.Substring(text.Length - width + 3);

        // TextMesh does not wrap; lines are broken at spaces and cut at the page's height.
        private static string Wrap(string text, int width, int maxLines)
        {
            var lines = new List<string>();
            foreach (string paragraph in (text ?? "").Split('\n'))
            {
                var line = new StringBuilder();
                foreach (string word in paragraph.Split(' '))
                {
                    if (line.Length > 0 && line.Length + 1 + word.Length > width)
                    {
                        lines.Add(line.ToString());
                        line.Length = 0;
                    }
                    if (line.Length > 0) line.Append(' ');
                    line.Append(word.Length > width ? word.Substring(0, width) : word);
                }
                lines.Add(line.ToString());
            }
            if (lines.Count > maxLines)
            {
                lines.RemoveRange(maxLines, lines.Count - maxLines);
                lines[maxLines - 1] = Clip(lines[maxLines - 1] + "...", width);
            }
            return string.Join("\n", lines.ToArray());
        }
    }
}
