using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SailwindCoop.Net;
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
            if (CoopBehaviour.Instance?.ModalOverlayOpen == true) return;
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
    internal sealed class GameMenuUI
    {
        private enum Place { Closed, Title, World }

        private struct Entry
        {
            internal string Label;
            internal Action Action;
            internal bool Enabled;
            internal Entry(string label, Action action, bool enabled = true) { Label = label; Action = action; Enabled = enabled; }
        }

        private sealed class Row
        {
            internal GameObject Root;
            internal CoopMenuButton Button;
            internal TextMesh Text;
            internal Color Color;
            internal Action Action;
        }

        private const int Rows = 5, PauseRows = 5;
        private const int BodyLines = 4, BodyWidth = 48, RowWidth = 37, FieldLength = 64;
        private const int MaxFailures = 3;
        // The page is a copy of the game's recovery page; these places on it were tried in game 0.39.
        private const float BodyY = 1.25f, FirstRowY = 0.82f, RowStep = 0.255f, PrimaryY = -0.48f, BackY = -0.82f, FrontZ = -0.10f;

        internal static readonly Color InkColor = Color.black;
        internal static readonly Color HintInkColor = Color.black;

        private struct ScrollMatEntry
        {
            internal Material Copy;
            internal Color BaseColor;
        }

        private static readonly FieldInfo AnimsPlaying = AccessTools.Field(typeof(StartMenu), "animsPlaying");
        private static readonly MethodInfo MoveToPlayer = AccessTools.Method(typeof(StartMenu), "MoveMenuToPlayer");
        private NativeSettingsPageToggle _showNativeSettings, _hideNativeSettings;
        private bool _nativeSettingsFailureReported;

        private readonly CoopBehaviour _coop;
        private readonly CoopMenuUI _window;
        private readonly Action _togglePause;
        private readonly Dictionary<Material, ScrollMatEntry> _scrollBgMats = new Dictionary<Material, ScrollMatEntry>();
        private float _lastScrollNight = -1f;
        private GameCoopSettingsUI _settings;

        private StartMenu _menu;
        private GameObject _kit, _startUI, _settingsUI, _recoveryUI, _confirmQuitUI, _page, _pausePage, _titleEntry;
        private TextMesh _body, _pauseTitle, _pauseBody;
        private readonly Row[] _rows = new Row[Rows];
        private readonly Row[] _pauseRows = new Row[PauseRows];
        private Row _primary;
        private Row _windowEntry;

        private Place _place = Place.Closed;
        private bool _pauseOpen;
        private bool _quitOpenedFromPause;
        private int _lastPauseRowCount = -1;
        private float _pauseRefreshAt;
        private bool _typing;
        private int _typingEndedFrame = -1;
        private bool _confirmEndSession;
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
            _settings = new GameCoopSettingsUI(coop, window, ReturnFromSettingsToCoopPage, TeleportFromSettings, RegisterScrollBackground);
        }

        public bool Open => _place != Place.Closed;

        internal bool WorldMenuOpen => GameState.playing && (_pauseOpen || _place == Place.World || (_settings != null && _settings.Open) ||
            (_settingsUI != null && _settingsUI.activeInHierarchy) ||
            (_recoveryUI != null && _recoveryUI.activeInHierarchy) ||
            (_confirmQuitUI != null && _confirmQuitUI.activeInHierarchy));

        // -----------------------------------------------------------------
        // Patch: Escape on the page
        // -----------------------------------------------------------------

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
            PatchHealth.Report("Game menu", hooks);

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
                if (!CoopKeybinds.SuppressGameplayInput &&
                    CoopBehaviour.Instance?.ModalOverlayOpen != true &&
                    CoopBehaviour.Instance?.GameMenu?.Typing != true &&
                    !(IsMovementKey(__0) && GameMenuPause.HoldsMovement)) return true;
            }
            catch { return true; }
            __result = false;
            return false;
        }

        private static bool PrimaryVerticalPrefix(ref float __result)
        {
            if (!GameMenuPause.HoldsMovement) return true;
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

        internal bool Typing => _place != Place.Closed && (_typing || (_settings != null && _settings.TypingName));

        // The game reads Escape here and, with none of its own pages open, would open its menu again
        // over the page. Escape closes the page and the menu together, as on the game's other pages.
        private static bool MenuKeyPrefix()
        {
            try { return CoopBehaviour.Instance?.GameMenu?.TakeMenuKey() != true; }
            catch (Exception e) { Report(e); return true; }
        }

        private static void KeepWorldMenuInView()
        {
            try { CoopBehaviour.Instance?.GameMenu?.RefreshWorldMenu(); }
            catch (Exception error) { Report(error); }
        }

        private static void AfterGameToSettings(StartMenu __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { CoopBehaviour.Instance?.GameMenu?.OnGameOpenedMenu(__instance); }
            catch (Exception error) { Report(error); }
        }

        private static void AfterSettingsToGame(StartMenu __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { CoopBehaviour.Instance?.GameMenu?.OnGameClosedMenu(__instance); }
            catch (Exception error) { Report(error); }
        }

        private static bool BeforeMenuButtonClick(StartMenu __instance, StartMenuButtonType __0)
        {
            try { return CoopBehaviour.Instance?.GameMenu?.HandleMenuButtonClick(__instance, __0) != false; }
            catch (Exception error) { Report(error); return true; }
        }

        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[GameMenu] " + error); } catch { }
        }

        private bool TakeMenuKey()
        {
            if (!Input.GetKeyDown("escape") && !Input.GetKeyDown("f10") && !Input.GetKeyDown(KeyCode.JoystickButton6)) return false;
            if (CoopKeybinds.SuppressGameplayInput || _coop.ModalOverlayOpen || _coop.AvatarConsumedEscapeThisFrame) return true;
            if (_pauseOpen && GameState.playing)
            {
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
            _worldOpenedViaMenuPause = GameMenuPause.HasOpenWorldMenu(_menu);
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
                    UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
                    _confirmQuitUI.SetActive(false);
                    OpenPausePage();
                    return false;
                }
                if (_recoveryUI != null && _recoveryUI.activeInHierarchy)
                {
                    UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
                    // Consume this Back even on a partial failure: vanilla can see the newly
                    // activated settings page and resume the game during the same click.
                    SwapNativeSettingsPage(visible: true, () => Invoke("DisableRecoveryMenu"));
                    return false;
                }
                if (_settingsUI != null && _settingsUI.activeInHierarchy)
                {
                    UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
                    SwapNativeSettingsPage(visible: false, OpenPausePage);
                    return false;
                }
            }
            return true;
        }

        // -----------------------------------------------------------------
        // Tick
        // -----------------------------------------------------------------

        public void Tick()
        {
            if (_broken) return;
            try
            {
                Bind();
                if (_menu == null) { Forget(); return; }
                _settings?.Tick();
                // Joined, or the confirmed join never left the world (its save failed): nothing to reopen for.
                if (_coop.ClientJoined || (GameState.playing && !_coop.LeavingWorld && !_coop.SavingBeforeJoin &&
                                           !_coop.HasPendingWorldJoin && !_window.JoinConfirmationAccepted))
                    _reopenTitle = false;
                // Not in the frame the title scene came: StartMenu.Start has to measure its logo first.
                if (_reopenTitle && _place == Place.Closed && (_settings == null || !_settings.Open) &&
                    !GameState.playing && !GameState.currentlyLoading && Time.unscaledTime >= _boundAt + 1f)
                {
                    OpenTitle();
                    if (_place == Place.Title) _reopenTitle = false;
                }
                bool inWorld = GameState.playing && !GameState.currentlyLoading;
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
                if (_place == Place.Closed) return;
                if (_settings != null && _settings.Open) return;

                if (_place == Place.Title && !_typing && !_coop.ModalOverlayOpen && !_coop.AvatarConsumedEscapeThisFrame &&
                    !CoopKeybinds.SuppressGameplayInput && Input.GetKeyDown(KeyCode.Escape)) Back();
                else if (_typing && !_coop.ModalOverlayOpen && !CoopKeybinds.SuppressGameplayInput) ReadTyping();
                if (_place != Place.Closed && Time.unscaledTime >= _refreshAt) Refresh();
            }
            catch (Exception e) { Fail(e); }
        }

        private void Forget()
        {
            ResetPageState();
            _pauseOpen = false;
            _quitOpenedFromPause = false;
            _lastPauseRowCount = -1;
            _settings?.Destroy();
            _windowEntry = null;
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
                copy.color = Color.Lerp(dayColor, nightColor, night);
            }
        }

        private void ResetPageState()
        {
            _place = Place.Closed;
            _typing = false;
            _confirmEndSession = false;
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

        // -----------------------------------------------------------------
        // Building from the game's menu
        // -----------------------------------------------------------------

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
            GameObject nativeQuit = Field(menu, "quitButtonInSettings");
            Transform quitButton = NativeGameMenuLayout.FindSettingsQuitButton(
                nativeQuit != null ? nativeQuit.transform : null,
                path => Child(_settingsUI, path), row => IsNativeButtonTemplate(row, _settingsUI));
            bool titleButtonValid = IsNativeButtonTemplate(settingsButton, _startUI);
            if (!titleButtonValid || quitButton == null || recovery == null ||
                Child(recovery, "button recover") == null || Child(recovery, "button back") == null ||
                Child(recovery, "text") == null || Child(recovery, "bg (1)") == null)
            {
                string missing = !titleButtonValid ? "title Settings button" :
                    quitButton == null ? "Settings Quit Game template" : "Recovery page template";
                if (!_layoutWarned)
                    Plugin.Logger.LogWarning("[GameMenu] The game's menu is not built as expected (" + missing +
                        "); host and join from the co-op window (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ")");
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

            BuildPausePage(menu, recovery, quitButton.gameObject);
            BuildPage(menu, recovery, quitButton.gameObject);
            _settings?.Bind(menu, _kit, _settingsUI, recovery, quitButton.gameObject);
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
            _pauseBody.transform.localPosition = new Vector3(0f, 1.16f, -0.06f);
            _pauseBody.transform.localScale = Vector3.one * 0.0135f;

            page.Find("button recover").gameObject.SetActive(false);

            GameObject backObj = page.Find("button back").gameObject;
            Swap(backObj, ResumeFromPauseMenu);
            backObj.transform.localPosition = new Vector3(0f, BackY, FrontZ);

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
            if (pageTitle != null)
                pageTitle.text = "Co-op";

            _body = page.Find("text").GetComponent<TextMesh>();
            StyleParchmentText(_body, pageTitle);
            Transform body = _body.transform;
            body.localPosition = new Vector3(body.localPosition.x, BodyY, -0.06f);
            body.localScale = Vector3.one * 0.013f;

            _primary = RowOf(page.Find("button recover").gameObject);
            Arrange(_primary.Root.transform, PrimaryY, 0.26f, 0.014f);
            backObj.transform.localPosition = new Vector3(0f, BackY, FrontZ);

            _windowEntry = Copy(rowSource, page, _window.Show);
            _windowEntry.Root.name = "button coop window";
            _windowEntry.Root.transform.localScale = Vector3.one;
            Arrange(_windowEntry.Root.transform, BackY, 0.22f, 0.0135f);
            _windowEntry.Root.transform.localPosition = new Vector3(0.55f, BackY, FrontZ);
            SetWidth(_windowEntry.Root.transform, 0.56f);
            SetLabel(_windowEntry.Root, "More (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ")");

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

        private static GameObject Field(StartMenu menu, string name)
            => AccessTools.Field(typeof(StartMenu), name)?.GetValue(menu) as GameObject;

        private static Transform Child(GameObject parent, string name) => parent != null ? parent.transform.Find(name) : null;

        private static bool IsNativeButtonTemplate(Transform row, GameObject panel)
            => row != null && panel != null && row != panel.transform && row.IsChildOf(panel.transform) &&
                NativeGameMenuLayout.IsSingleButtonTemplate(row.GetComponentsInChildren<StartMenuButton>(true).Length,
                    row.GetComponentInChildren<TextMesh>(true) != null);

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

        // -----------------------------------------------------------------
        // Opening and closing
        // -----------------------------------------------------------------

        internal static bool IsMenuAnimating(StartMenu menu)
            => menu != null && AnimsPlaying != null && (int)AnimsPlaying.GetValue(menu) > 0;

        private void OpenTitle()
        {
            // The game ignores its own buttons while its menus slide; so does this one.
            if (IsMenuAnimating(_menu)) return;
            Invoke("DisableStartMenu");
            ShowPage(Place.Title);
        }

        private void OpenPausePage()
        {
            if (_pausePage == null) return;
            ClosePage();
            if (_settings != null && _settings.Open) _settings.ClosePage();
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

            bool canWorldPause = _coop.CanUseWorldPause;
            bool worldPaused = !_coop.PlayingCoop || _coop.WorldGameplayPaused || Time.timeScale == 0f;
            if (_pauseTitle != null)
                _pauseTitle.text = worldPaused ? "Paused" : "Menu";

            if (_pauseBody != null)
            {
                if (_coop.Net.Role == Role.Host && _coop.Net.State == LinkState.Connected)
                {
                    _pauseBody.text = "Hosting co-op (" + _coop.Net.PeerCount + "/" + Plugin.Cfg.MaxClients.Value + " guests)" +
                                      (_coop.WorldGameplayPaused ? "\nWorld paused" : "");
                }
                else if (_coop.Net.Role == Role.Client && _coop.Net.State == LinkState.Connected)
                {
                    _pauseBody.text = "Sailing with " + HostName(_coop.Net) +
                                      (_coop.WorldGameplayPaused ? "\nWorld paused" : "");
                }
                else
                {
                    _pauseBody.text = "Game paused";
                }
            }

            var entries = new List<Entry>(5)
            {
                new Entry("Resume", ResumeFromPauseMenu),
            };
            if (canWorldPause)
                entries.Add(new Entry(_coop.WorldPauseLabel, ToggleWorldPauseFromMenu));
            entries.Add(new Entry("Co-op", OpenWorldFromPauseMenu));
            entries.Add(new Entry("Settings", OpenVanillaSettingsFromPauseMenu));
            entries.Add(new Entry("Quit Game", OpenQuitConfirmFromPauseMenu));

            bool five = entries.Count >= 5;
            float topY = five ? 0.80f : 0.74f;
            float step = five ? 0.29f : 0.33f;
            float height = five ? 0.235f : 0.25f;
            float textScale = five ? 0.0150f : 0.0155f;

            for (int i = 0; i < PauseRows; i++)
            {
                Row row = _pauseRows[i];
                if (i < entries.Count)
                {
                    Arrange(row.Root.transform, topY - step * i, height, textScale);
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
            if (index < 0 || index >= PauseRows) return;
            _pauseRows[index]?.Action?.Invoke();
            _pauseRefreshAt = 0f;
        }

        private void ResumeFromPauseMenu()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
            ClosePausePage();
            if (GameState.playing) Invoke("SettingsToGame");
        }

        private void ToggleWorldPauseFromMenu()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            _togglePause();
            RefreshPausePage();
        }

        private void OpenWorldFromPauseMenu()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            ClosePausePage();
            _worldOpenedViaMenuPause = _menu != null && GameMenuPause.HasOpenWorldMenu(_menu);
            ShowPage(Place.World);
        }

        private void OpenVanillaSettingsFromPauseMenu()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            SwapNativeSettingsPage(visible: true, () =>
            {
                ClosePausePage();
                _quitOpenedFromPause = false;
            });
        }

        private void OpenQuitConfirmFromPauseMenu()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            ClosePausePage();
            _quitOpenedFromPause = true;
            Invoke("EnableQuitConfirmMenu");
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ShowPage(Place place)
        {
            if (_settings != null && _settings.Open) _settings.ClosePage();
            _place = place;
            _typing = false;
            _confirmEndSession = false;
            _window.ClearStatus();
            _page.SetActive(true);
            UpdateScrollLighting();
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void Back()
        {
            if (_typing) { _typing = false; Refresh(); return; }
            if (_confirmEndSession) { CancelEndSessionConfirm(); return; }
            Place was = _place;
            ClosePage();
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
            if (was == Place.Title) Invoke("EnableStartMenu");
            else if (was == Place.World) OpenPausePage();
        }

        private void ClosePage()
        {
            ResetPageState();
            if (_page != null) _page.SetActive(false);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void OpenSettings()
        {
            if (_place == Place.Closed) return;
            _typing = false;
            _confirmEndSession = false;
            _window.PageWantsLanSearch = false;
            if (_page != null) _page.SetActive(false);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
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

        private void TeleportFromSettings()
        {
            _settings?.ClosePage();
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

        // -----------------------------------------------------------------
        // Pressing and typing
        // -----------------------------------------------------------------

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
            _refreshAt = 0f;
        }

        private void ConfirmWorldJoin()
        {
            _reopenTitle = true;
            _window.ConfirmJoin();
        }

        private void RequestEndSessionConfirm()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            _confirmEndSession = true;
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void CancelEndSessionConfirm()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
            _confirmEndSession = false;
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ConfirmEndSession()
        {
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            _confirmEndSession = false;
            _window.EndSession("Session stopped");
        }

        private void JoinTyped()
        {
            _typing = false;
            _window.JoinFromField();
        }

        private void ReadTyping()
        {
            if (Input.GetKeyDown(KeyCode.Escape)) { _typing = false; _typingEndedFrame = Time.frameCount; _refreshAt = 0f; return; }
            string field = _window.JoinField ?? "";
            string before = field;
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (control && Input.GetKeyDown(KeyCode.V)) field += (GUIUtility.systemCopyBuffer ?? "").Trim();
            foreach (char c in Input.inputString)
            {
                if (c == '\b') { if (field.Length > 0) field = field.Substring(0, field.Length - 1); }
                else if (c == '\n' || c == '\r')
                {
                    _window.JoinField = field;
                    JoinTyped();
                    _refreshAt = 0f;
                    return;
                }
                else if (!char.IsControl(c)) field += c;
            }
            if (field.Length > FieldLength) field = field.Substring(0, FieldLength);
            if (field == before) return;
            _window.JoinField = field;
            _refreshAt = 0f;
        }

        // -----------------------------------------------------------------
        // What is shown
        // -----------------------------------------------------------------

        private void Refresh()
        {
            _refreshAt = Time.unscaledTime + 0.2f;
            _window.RefreshView();
            // The list of games is wanted wherever it is offered: on the title page, and in a world
            // without a session (a guest whose session ended stays in the host's copy and may join again).
            _window.PageWantsLanSearch = true;

            var rows = new List<Entry>();
            Entry primary = default(Entry);
            string body;
            CoopNet net = _coop.Net;
            CoopMenuUI.Mode mode = _window.ViewMode;
            if (_confirmEndSession && mode != CoopMenuUI.Mode.Hosting && mode != CoopMenuUI.Mode.Joined)
                _confirmEndSession = false;

#if !THUNDERSTORE
            if (_window.ViewRestartPending)
            {
                body = "The host's mods are installed but load only when the game starts. Quit, start the game again and join.";
                primary = new Entry("Quit game", Application.Quit);
            }
            else
#endif
            if (_window.ViewConfirmWorldJoin)
            {
                body = (_window.ViewLeavesHostCopy ? "Leave this host's world and join " : "Save this world and join ") +
                       _coop.JoinDestination + "?" +
                       (_coop.PendingJoinReplacesOwnSave
                           ? "\nThis world is in " + CoopSettingsLogic.FormatSaveSlot(Plugin.Cfg.CoopSaveSlot.Value) + ": the host's world will REPLACE it."
                           : _window.ViewLeavesHostCopy ? "\nYour character's progress is kept in your guest profile." : "\nThe host's world goes into its own save slot.");
                rows.Add(new Entry("Cancel", _coop.CancelWorldJoin));
                primary = new Entry(_window.ViewLeavesHostCopy ? "Leave and join" : "Save and join", ConfirmWorldJoin);
            }
            else if (_window.ViewModsPrompt && _window.ViewMods.Deciding)
            {
                body = _window.ViewMods.Text ?? "";
#if !THUNDERSTORE
                rows.Add(new Entry(_window.ViewMods.DownloadLabel, _coop.Mods.Download, _window.ViewMods.CanDownload));
#endif
                rows.Add(new Entry("Join anyway", _coop.Mods.JoinAnyway, _window.ViewMods.CanJoinAnyway));
                if (_window.ViewMods.CanPauseForPackageRepair)
                    rows.Add(new Entry("Pause to repair", _coop.PauseJoinForPackageRepair));
                primary = new Entry("Cancel", _coop.Mods.Cancel);
            }
            else if (_confirmEndSession)
            {
                if (mode == CoopMenuUI.Mode.Hosting)
                {
                    body = "End this co-op session?\n" +
                           (net.PeerCount > 0
                               ? net.PeerCount + (net.PeerCount == 1 ? " guest" : " guests") + " will be disconnected. Your world stays loaded."
                               : "You will stop hosting. Your world stays loaded.");
                    rows.Add(new Entry("Yes, end session", ConfirmEndSession));
                }
                else
                {
                    body = "Disconnect from " + HostName(net) + "'s session?\nYour guest profile will be saved.";
                    rows.Add(new Entry("Yes, disconnect", ConfirmEndSession));
                }
                primary = new Entry("Cancel", CancelEndSessionConfirm);
            }
            else if (mode == CoopMenuUI.Mode.Offline && _window.ViewJoinFailure.Length > 0)
            {
                body = "Could not join " + _coop.JoinDestination + ".\n" + _window.ViewJoinFailure;
                rows.Add(new Entry("Back to the list", _coop.DismissJoinFailure));
                primary = new Entry("Retry", _coop.RetryJoin);
            }
            else if (mode == CoopMenuUI.Mode.Offline && _coop.Reconnect.Active)
            {
                int secs = _coop.Reconnect.SecondsRemaining(Time.unscaledTime);
                body = "Connection lost. Reconnecting to " + (_coop.Reconnect.Target?.Label ?? "host") +
                       "\nin " + secs + "s (attempt " + (_coop.Reconnect.Attempt + 1) + "/" + _coop.Reconnect.MaxAttempts + ")...";
                rows.Add(new Entry("Cancel reconnect", _coop.CancelReconnect));
                primary = new Entry("Reconnect now", _coop.TriggerReconnectNow);
            }
            else if (mode == CoopMenuUI.Mode.Connecting)
            {
                body = _coop.JoinProgress.Length > 0 ? _coop.JoinProgress + "..."
                     : "Connecting to " + (net.OverSteam ? net.HostLabel : _coop.JoinDestination) + "...";
                primary = new Entry("Cancel", () => _window.EndSession("Connection cancelled"),
                                    !_coop.LeavingWorld && !_coop.SavingBeforeJoin && !GameState.currentlyLoading);
            }
            else if (mode == CoopMenuUI.Mode.Hosting) body = Hosting(net, rows, out primary);
            else if (mode == CoopMenuUI.Mode.Joined)
            {
                body = "You sail in " + HostName(net) + "'s world." +
                       (_window.ViewSharedWallet ? "\nThe crew spends the host's money." : "\nWallets are personal; rewards are divided.");
                rows.Add(SettingsEntry());
                primary = new Entry("Disconnect", RequestEndSessionConfirm);
            }
            else body = JoinList(rows, out primary, _place == Place.World);

            if (_windowEntry != null && _windowEntry.Text != null)
                _windowEntry.Text.text = Clip("More (" + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + ")", 18);

            string message = _window.ViewMessage;
            if (message.Length > 0 && body.IndexOf(message, StringComparison.Ordinal) < 0) body += "\n" + message;
            Show(body, rows, primary);
        }

        // In a world the page also hosts it: the primary button is Host this world.
        private string JoinList(List<Entry> rows, out Entry primary, bool world)
        {
            bool steam = _window.SteamMode;
#if !THUNDERSTORE
            bool canJoin = PatchHealth.Blocker == null && !_coop.LeavingWorld && !_window.ViewRestartPending;
#else
            bool canJoin = PatchHealth.Blocker == null && !_coop.LeavingWorld;
#endif
            primary = _typing ? new Entry("Join", JoinTyped, canJoin) : world ? HostThisWorld() : default(Entry);
            if (PatchHealth.Blocker != null)
            {
                rows.Add(Network());
                if (!_typing) rows.Add(SettingsEntry());
                return "Co-op is unavailable: " + PatchHealth.Blocker;
            }

            var fixedRows = new List<Entry>();
            if (_window.ViewSavedTarget.Length > 0) fixedRows.Add(new Entry("Join again: " + _window.ViewSavedTarget, _window.JoinSaved, canJoin));
            string field = _window.JoinField ?? "";
            string caret = (int)(Time.unscaledTime * 2f) % 2 == 0 ? "_" : " ";
            if (!steam || _window.SteamReady)
                fixedRows.Add(_typing
                    ? new Entry((steam ? "Steam ID: " : "Address: ") + Tail(field, RowWidth - 14) + caret, JoinTyped, canJoin)
                    : new Entry(steam ? "Join by Steam ID" + (field.Length > 0 ? ": " + field : "")
                                      : "Join by address: " + (field.Length > 0 ? field : "this PC"), StartTyping, canJoin));
            fixedRows.Add(Network());
            if (!_typing) fixedRows.Add(SettingsEntry());

            string body;
            int room = Rows - fixedRows.Count;
            if (steam && !_window.SteamReady)
                body = string.IsNullOrEmpty(_window.SteamError) ? "Starting Steam..." : _window.SteamError;
            else if (steam)
            {
                int shown = 0;
                foreach (SteamFriendInfo friend in _window.SteamFriends)
                {
                    if (!friend.Hosting || shown >= room) continue;
                    SteamFriendInfo chosen = friend;
                    rows.Add(new Entry("Join " + friend.Name + (friend.SameVersion ? "" : " (other version)"),
                                       () => _window.JoinFriend(chosen), canJoin && friend.SameVersion));
                    shown++;
                }
                body = shown == 0 ? "No Steam friend hosts a game right now.\nA host who is not your friend is joined by Steam ID."
                                  : "Steam friends who host a game:";
            }
            else
            {
                LanHost[] hosts = _window.ViewLanHosts;
                for (int i = 0; i < hosts.Length && i < room; i++)
                {
                    LanHost host = hosts[i];
                    bool sameProtocol = host.ProtocolVersion == Protocol.Version;
                    bool full = host.Players >= host.MaxPlayers;
                    string name = string.IsNullOrEmpty(host.HostName) ? "Host" : host.HostName;
                    string state = !sameProtocol ? " (other version)" : !host.Accepting ? " (locked)" : full ? " (full)" : "";
                    rows.Add(new Entry("Join " + name + "  " + host.Players + "/" + host.MaxPlayers + state,
                                       () => _window.JoinLan(host), canJoin && sameProtocol && host.Accepting && !full));
                }
                body = hosts.Length == 0 ? "Looking for games on this network..." : "Games on this network:";
            }
            if (_typing) body = (steam ? "Type the host's Steam ID" : "Type the host's address, as the host's Co-op page shows it") +
                                ", then press Enter.";
            else if (world) body = "Host this world, or join a game. " + body;
            SavedHostEntry[] bookmarks = _window.ViewBookmarks;
            if (!_typing && bookmarks != null && rows.Count < room)
            {
                int added = 0;
                for (int i = 0; i < bookmarks.Length && rows.Count < room && added < 2; i++)
                {
                    SavedHostEntry entry = bookmarks[i];
                    if (!string.IsNullOrEmpty(_window.ViewSavedTarget) &&
                        (string.Equals(entry.DisplayLabel, _window.ViewSavedTarget, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(entry.ShortEndpoint, _window.ViewSavedTarget, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    SavedHostEntry chosen = entry;
                    rows.Add(new Entry("Recent: " + chosen.DisplayLabel, () => _window.JoinBookmark(chosen), canJoin));
                    added++;
                }
            }
            rows.AddRange(fixedRows);
            return body;
        }

        private Entry HostThisWorld()
        {
            bool available = PatchHealth.Blocker == null && !_coop.LeavingWorld;
            return new Entry("Host this world", _window.HostWorld, available && (!_window.SteamMode || _window.SteamReady));
        }

        private string Hosting(CoopNet net, List<Entry> rows, out Entry primary)
        {
            rows.Add(new Entry(net.OverSteam ? "Copy my Steam ID" : "Copy address", _window.CopyHostAddress,
                               net.OverSteam || _window.ViewHostAddress.Length > 0));
            rows.Add(new Entry(net.AcceptingClients ? "Lock session" : "Open session", _window.ToggleAccepting));
            rows.Add(new Entry(_window.ViewSharedWallet ? "Money: shared" : "Money: personal",
                               () => _window.SharedWallet(!_window.ViewSharedWallet)));
            if (net.OverSteam) rows.Add(WhoCanJoin());
            rows.Add(SettingsEntry());
            primary = new Entry("End session", RequestEndSessionConfirm);
            string where = !net.OverSteam ? "Address: " + _window.ViewHostAddress
                         : net.SteamFriendsOnly ? "Over Steam, friends only." : "Over Steam, and on this network.";
            return "You are hosting: " + net.PeerCount + " of " + Plugin.Cfg.MaxClients.Value + " guests" +
                   (net.AcceptingClients ? "." : ", locked.") + "\n" + where;
        }

        // The host by the name it plays under; its address only while the crew list has not come.
        private string HostName(CoopNet net)
        {
            foreach (SessionMemberInfo member in net.RosterSnapshot)
                if (member.IsHost && !string.IsNullOrEmpty(member.Name)) return member.Name;
            return net.OverSteam ? net.HostLabel : _coop.JoinDestination;
        }

        private Entry Network()
            => new Entry("Network: " + (_window.SteamMode ? "Steam" : "LAN"), () => _window.UseSteam(!_window.SteamMode),
                         _coop.Net.Role == Role.None);

        private Entry WhoCanJoin()
            => new Entry("Who can join: " + (_window.SteamFriendsOnly ? "friends" : "anyone"),
                         () => _window.FriendsOnly(!_window.SteamFriendsOnly));

        private Entry SettingsEntry() => new Entry("Settings", OpenSettings);

        private void Show(string body, List<Entry> rows, Entry primary)
        {
            _body.text = Wrap(body, BodyWidth, BodyLines);
            // The list is anchored at the bottom: what is always offered stays in one place.
            int first = Rows - Mathf.Min(rows.Count, Rows);
            for (int i = 0; i < Rows; i++)
            {
                int index = i - first;
                Fill(_rows[i], index >= 0 && index < rows.Count ? rows[index] : default(Entry));
            }
            Fill(_primary, primary);
        }

        private static void Fill(Row row, Entry entry)
        {
            bool shown = entry.Label != null;
            if (row.Root.activeSelf != shown) row.Root.SetActive(shown);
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
