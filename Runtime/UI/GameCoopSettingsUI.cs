using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>Keybind button placed inside the native 3D Co-op Settings Controls tab.</summary>
    internal sealed class CoopKeybindButton : GoPointerButton
    {
        internal Action Pressed;
        internal Action Disabled;

        public override void OnActivate()
        {
            if (CoopBehaviour.Instance?.ModalOverlayOpen == true) return;
            Action pressed = Pressed;
            if (pressed != null) PatchGuard.Run(pressed, e => Plugin.Logger?.LogWarning("[GameSettings] " + e));
        }

        private void OnDisable()
        {
            Disabled?.Invoke();
        }
    }

    /// <summary>
    /// Native 3D Co-op Settings page opened from the Co-op scroll in both the title screen and
    /// in-game Escape menu. Organized into three tabs (General, Audio, Controls) with large,
    /// upright labels and buttons cloned from the game's own UI templates.
    /// </summary>
    internal sealed class GameCoopSettingsUI
    {
        private const int MaxFailures = 3;
        private const int TabGeneral = 0;
        private const int TabAudio = 1;
        private const int TabControls = 2;
        private const int TabCount = 3;

        private const float FrontZ = -0.10f;
        private const float LabelZ = -0.06f;
        private const float TabY = 1.20f;
        private const float HintY = -0.17f;
        private const float PrimaryY = -0.54f;
        private const float BackY = -0.83f;

        private const float LabelX = -0.84f;
        private const float GeneralTopY = 0.92f;
        private const float GeneralStepY = 0.186f;
        private const float AudioTopY = 0.96f;
        private const float AudioStepY = 0.163f;

        private static readonly FieldInfo ToggleOnMat = AccessTools.Field(typeof(GPButtonControlToggle), "onMaterial");
        private static readonly FieldInfo ToggleOffMat = AccessTools.Field(typeof(GPButtonControlToggle), "offMaterial");

        private static readonly Color ListenColor = new Color(0.003f, 0.035f, 0.22f, 1f);
        private static readonly Color WarnColor = new Color(0.18f, 0.010f, 0.0f, 1f);

        private sealed class AudioRowView
        {
            internal ConfigEntry<float> Entry;
            internal float MaxVolume = 1f;
            internal CoopMenuButton MinusBtn;
            internal TextMesh MinusText;
            internal TextMesh ValueText;
            internal CoopMenuButton PlusBtn;
            internal TextMesh PlusText;
        }

        private readonly CoopBehaviour _coop;
        private readonly CoopMenuUI _window;
        private readonly Action _onBackToCoop;
        private readonly Action _onTeleport;
        private readonly Action<GameObject> _registerScrollBg;

        private StartMenu _menu;
        private GameObject _panel;
        private readonly GameObject[] _tabContainers = new GameObject[TabCount];
        private readonly CoopMenuButton[] _tabButtons = new CoopMenuButton[TabCount];
        private readonly TextMesh[] _tabTexts = new TextMesh[TabCount];
        private readonly Renderer[] _tabRenderers = new Renderer[TabCount];
        private Material _tabOnMat;
        private Material _tabOffMat;

        private CoopMenuButton _primaryBtn;
        private TextMesh _primaryText;
        private TextMesh _hintText;
        private Color _baseButtonColor = Color.black;
        private Color _basePrimaryColor = Color.black;
        private Color _baseHintColor = Color.black;

        // General tab rows
        private CoopMenuButton _nameBtn;
        private TextMesh _nameText;
        private CoopMenuButton _avatarBtn;
        private TextMesh _avatarText;
        private CoopMenuButton _walletBtn;
        private TextMesh _walletText;
        private CoopMenuButton _slotBtn;
        private TextMesh _slotText;
        private CoopMenuButton _reconnectBtn;
        private TextMesh _reconnectText;
        private CoopMenuButton _warningsBtn;
        private TextMesh _warningsText;

        // Audio tab rows
        private AudioRowView[] _audioRows;
        private CoopMenuButton _soundOcclusionBtn;
        private TextMesh _soundOcclusionText;
        private CoopMenuButton _voiceModeBtn;
        private TextMesh _voiceModeText;
        private CoopMenuButton _voiceWavesBtn;
        private TextMesh _voiceWavesText;

        // Controls tab rows
        private TextMesh[] _keyButtonTexts;
        private string[] _labelsBuf;
        private string[] _conflictsBuf;

        private int _activeTab = TabGeneral;
        private bool _open;
        private bool _typingName;
        private string _nameDraft = "";
        private int _typingEndedFrame = -1;
        private float _refreshAt;
        private bool _broken;
        private bool _layoutWarned;
        private int _failures;

        internal GameCoopSettingsUI(CoopBehaviour coop, CoopMenuUI window, Action onBackToCoop, Action onTeleport,
            Action<GameObject> registerScrollBg = null)
        {
            _coop = coop;
            _window = window;
            _onBackToCoop = onBackToCoop;
            _onTeleport = onTeleport;
            _registerScrollBg = registerScrollBg;
        }

        internal bool Open => _open && _panel != null && _panel.activeSelf;
        internal bool TypingName => Open && _activeTab == TabGeneral && _typingName;

        internal void Bind(StartMenu menu, GameObject kit, GameObject settingsUI, GameObject recoveryUI, GameObject rowSource)
        {
            if (_broken || menu == null || kit == null || settingsUI == null || recoveryUI == null || rowSource == null) return;

            try
            {
                _menu = menu;
                if (recoveryUI.transform.Find("button recover") == null ||
                    recoveryUI.transform.Find("button back") == null ||
                    recoveryUI.transform.Find("text") == null ||
                    recoveryUI.transform.Find("bg (1)") == null)
                {
                    if (!_layoutWarned)
                    {
                        _layoutWarned = true;
                        Plugin.Logger?.LogWarning("[GameSettings] Recovery panel layout differs from expected; use " +
                            CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + " -> Settings");
                    }
                    return;
                }

                ResolveTabMaterials(settingsUI);
                BuildPanel(menu.transform, kit.transform, recoveryUI, rowSource);
                CoopKeybinds.Changed -= OnKeybindsChanged;
                CoopKeybinds.Changed += OnKeybindsChanged;
                Plugin.Logger?.LogInfo("[GameSettings] Native Co-op Settings page attached");
            }
            catch (Exception e)
            {
                FailBuild(e);
            }
        }

        private void ResolveTabMaterials(GameObject settingsUI)
        {
            _tabOnMat = null;
            _tabOffMat = null;
            GPButtonControlToggle toggle = settingsUI.GetComponentInChildren<GPButtonControlToggle>(true);
            if (toggle == null) return;
            _tabOnMat = ToggleOnMat?.GetValue(toggle) as Material;
            _tabOffMat = ToggleOffMat?.GetValue(toggle) as Material;
        }

        private void BuildPanel(Transform menuRoot, Transform kit, GameObject recoveryUI, GameObject rowSource)
        {
            GameObject page = UnityEngine.Object.Instantiate(recoveryUI, kit);
            page.name = "coop settings UI";
            Transform pageT = page.transform;

            TextMesh title = pageT.Find("bg (1)").GetComponentInChildren<TextMesh>(true);
            if (title != null)
            {
                title.text = "Co-op Settings";
                title.transform.localScale *= 0.88f;
            }

            GameObject backObj = pageT.Find("button back").gameObject;
            SwapToButton<CoopMenuButton>(backObj, b => b.Pressed = Back);
            backObj.transform.localPosition = new Vector3(0f, BackY, FrontZ);

            GameObject primaryObj = pageT.Find("button recover").gameObject;
            SwapToButton<CoopMenuButton>(primaryObj, b => b.Pressed = OnPrimaryPressed);
            _primaryBtn = primaryObj.GetComponentInChildren<CoopMenuButton>(true);
            _primaryText = primaryObj.GetComponentInChildren<TextMesh>(true);
            _basePrimaryColor = _primaryText != null ? _primaryText.color : Color.black;
            ArrangeButton<CoopMenuButton>(primaryObj.transform, 0f, PrimaryY, 1.18f, 0.22f, 0.0135f);

            _hintText = pageT.Find("text").GetComponent<TextMesh>();
            GameMenuUI.StyleParchmentText(_hintText, title);
            _baseHintColor = GameMenuUI.HintInkColor;
            _hintText.color = _baseHintColor;
            _hintText.anchor = TextAnchor.UpperCenter;
            _hintText.alignment = TextAlignment.Center;
            _hintText.transform.localPosition = new Vector3(0f, HintY, LabelZ);
            _hintText.transform.localScale = Vector3.one * 0.0108f;

            TextMesh templateTm = rowSource.GetComponentInChildren<TextMesh>(true);
            _baseButtonColor = templateTm != null ? templateTm.color : Color.black;
            string[] tabTitles = { "General", "Audio", "Controls" };
            float[] tabXs = { -0.58f, 0f, 0.58f };
            for (int t = 0; t < TabCount; t++)
            {
                int tabIndex = t;
                CreateButton<CoopMenuButton>(kit, pageT, rowSource, "tab button " + tabTitles[t],
                    tabXs[t], TabY, 0.54f, 0.20f, 0.0135f,
                    btn => btn.Pressed = () => SelectTab(tabIndex),
                    out CoopMenuButton tabBtn, out TextMesh tabTm);
                if (tabTm != null)
                {
                    tabTm.text = tabTitles[t];
                    tabTm.color = _baseButtonColor;
                }
                _tabButtons[t] = tabBtn;
                _tabTexts[t] = tabTm;
                _tabRenderers[t] = tabBtn != null ? tabBtn.GetComponent<Renderer>() : null;

                var container = new GameObject("tab " + tabTitles[t]);
                container.transform.SetParent(pageT, false);
                container.transform.localPosition = Vector3.zero;
                container.transform.localRotation = Quaternion.identity;
                container.transform.localScale = Vector3.one;
                container.SetActive(false);
                _tabContainers[t] = container;
            }

            BuildGeneralTab(kit, _tabContainers[TabGeneral].transform, rowSource);
            BuildAudioTab(kit, _tabContainers[TabAudio].transform, rowSource);
            BuildControlsTab(kit, _tabContainers[TabControls].transform, rowSource);

            _registerScrollBg?.Invoke(page);
            pageT.SetParent(menuRoot, false);
            page.SetActive(false);
            _panel = page;
        }

        private void BuildGeneralTab(Transform kit, Transform parent, GameObject rowSource)
        {
            CreateSettingRow(kit, parent, rowSource, "name", "Player name",
                GeneralTopY - GeneralStepY * 0, 0.0138f, 0.38f, 0.92f, 0.175f, 0.0130f,
                OnPlayerNamePressed, out _nameBtn, out _nameText);

            CreateSettingRow(kit, parent, rowSource, "avatar", "Avatar",
                GeneralTopY - GeneralStepY * 1, 0.0138f, 0.38f, 0.92f, 0.175f, 0.0130f,
                OnAvatarPressed, out _avatarBtn, out _avatarText);

            CreateSettingRow(kit, parent, rowSource, "wallet", "Host money",
                GeneralTopY - GeneralStepY * 2, 0.0138f, 0.38f, 0.92f, 0.175f, 0.0130f,
                OnWalletPressed, out _walletBtn, out _walletText);

            CreateSettingRow(kit, parent, rowSource, "slot", "Guest save slot",
                GeneralTopY - GeneralStepY * 3, 0.0138f, 0.38f, 0.92f, 0.175f, 0.0130f,
                OnSaveSlotPressed, out _slotBtn, out _slotText);

            CreateSettingRow(kit, parent, rowSource, "reconnect", "Auto-reconnect",
                GeneralTopY - GeneralStepY * 4, 0.0138f, 0.38f, 0.92f, 0.175f, 0.0130f,
                OnReconnectPressed, out _reconnectBtn, out _reconnectText);

            CreateSettingRow(kit, parent, rowSource, "warnings", "Link warnings",
                GeneralTopY - GeneralStepY * 5, 0.0138f, 0.38f, 0.92f, 0.175f, 0.0130f,
                OnWarningsPressed, out _warningsBtn, out _warningsText);
        }

        private void BuildAudioTab(Transform kit, Transform parent, GameObject rowSource)
        {
            var entries = new[]
            {
                new { Id = "crew_steps", Label = "Crew steps & work", Entry = Plugin.Cfg.CrewSoundsVolume, Max = 1f },
                new { Id = "emote_voice", Label = "Emote shouts", Entry = Plugin.Cfg.EmoteVoiceVolume, Max = 1f },
                new { Id = "crew_music", Label = "Crew instruments", Entry = Plugin.Cfg.CrewMusicVolume, Max = 1f },
                new { Id = "crew_voice", Label = "Crew voice", Entry = Plugin.Cfg.CrewVoiceVolume, Max = 2f },
            };

            _audioRows = new AudioRowView[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                float y = AudioTopY - AudioStepY * i;
                ConfigEntry<float> cfgEntry = entries[i].Entry;
                float maxVol = entries[i].Max;

                CreateLabel(parent, "label " + entries[i].Id, LabelX, y, 0.0130f,
                    TextAnchor.MiddleLeft, TextAlignment.Left, entries[i].Label);

                CreateButton<CoopMenuButton>(kit, parent, rowSource, "minus " + entries[i].Id,
                    0.10f, y, 0.22f, 0.145f, 0.0148f,
                    btn => btn.Pressed = () => StepAudio(cfgEntry, -1, maxVol),
                    out CoopMenuButton minusBtn, out TextMesh minusText);
                if (minusText != null) minusText.text = "-";

                TextMesh valueText = CreateLabel(parent, "value " + entries[i].Id, 0.41f, y, 0.0134f,
                    TextAnchor.MiddleCenter, TextAlignment.Center, CoopSettingsLogic.FormatVolume(cfgEntry.Value, maxVol));

                CreateButton<CoopMenuButton>(kit, parent, rowSource, "plus " + entries[i].Id,
                    0.72f, y, 0.22f, 0.145f, 0.0148f,
                    btn => btn.Pressed = () => StepAudio(cfgEntry, +1, maxVol),
                    out CoopMenuButton plusBtn, out TextMesh plusText);
                if (plusText != null) plusText.text = "+";

                _audioRows[i] = new AudioRowView
                {
                    Entry = cfgEntry,
                    MaxVolume = maxVol,
                    MinusBtn = minusBtn,
                    MinusText = minusText,
                    ValueText = valueText,
                    PlusBtn = plusBtn,
                    PlusText = plusText,
                };
            }

            CreateSettingRow(kit, parent, rowSource, "sound_occlusion", "Sound occlusion",
                AudioTopY - AudioStepY * 4, 0.0130f, 0.41f, 0.86f, 0.145f, 0.0126f,
                OnSoundOcclusionPressed, out _soundOcclusionBtn, out _soundOcclusionText);

            CreateSettingRow(kit, parent, rowSource, "voice_mode", "Mic mode",
                AudioTopY - AudioStepY * 5, 0.0130f, 0.41f, 0.86f, 0.145f, 0.0126f,
                OnVoiceModePressed, out _voiceModeBtn, out _voiceModeText);

            CreateSettingRow(kit, parent, rowSource, "voice_waves", "Avatar waves",
                AudioTopY - AudioStepY * 6, 0.0130f, 0.41f, 0.86f, 0.145f, 0.0126f,
                OnVoiceWavesPressed, out _voiceWavesBtn, out _voiceWavesText);
        }

        private void BuildControlsTab(Transform kit, Transform parent, GameObject rowSource)
        {
            CoopKeybindEntry[] entries = CoopKeybinds.Entries;
            _keyButtonTexts = new TextMesh[entries.Length];
            bool dense = entries.Length > 6;
            float topY = dense ? 0.96f : GeneralTopY;
            float stepY = dense ? 0.98f / Mathf.Max(1, entries.Length - 1) : GeneralStepY;
            float btnH = Mathf.Min(0.175f, stepY - 0.018f);
            float labelScale = dense ? 0.0128f : 0.0138f;
            float btnTextScale = dense ? 0.0122f : 0.0132f;

            for (int i = 0; i < entries.Length; i++)
            {
                int index = i;
                float y = topY - stepY * i;

                CreateLabel(parent, "label " + entries[i].Id, LabelX, y, labelScale,
                    TextAnchor.MiddleLeft, TextAlignment.Left, entries[i].Label);

                CreateButton<CoopKeybindButton>(kit, parent, rowSource, "key " + entries[i].Id,
                    0.40f, y, 0.88f, btnH, btnTextScale,
                    btn =>
                    {
                        btn.Pressed = () =>
                        {
                            if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu &&
                                CoopKeybinds.ActiveIndex == index)
                            {
                                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
                                Refresh();
                                return;
                            }
                            CoopKeybinds.BeginCapture(index, KeyCaptureSource.GameMenu);
                        };
                        btn.Disabled = OnKeyButtonDisabled;
                    },
                    out _, out TextMesh btnTm);

                _keyButtonTexts[i] = btnTm;
            }
        }

        private void CreateSettingRow(Transform kit, Transform parent, GameObject rowSource, string id, string label,
            float y, float labelScale, float btnX, float btnWidth, float btnHeight, float btnTextScale,
            Action pressed, out CoopMenuButton button, out TextMesh buttonText)
        {
            CreateLabel(parent, "label " + id, LabelX, y, labelScale,
                TextAnchor.MiddleLeft, TextAlignment.Left, label);
            CreateButton<CoopMenuButton>(kit, parent, rowSource, "btn " + id,
                btnX, y, btnWidth, btnHeight, btnTextScale,
                btn => btn.Pressed = pressed,
                out button, out buttonText);
        }

        private TextMesh CreateLabel(Transform parent, string name, float x, float y, float scale,
            TextAnchor anchor, TextAlignment alignment, string initialText)
        {
            GameObject obj = UnityEngine.Object.Instantiate(_hintText.gameObject, parent);
            obj.name = name;
            obj.SetActive(true);
            obj.transform.localPosition = new Vector3(x, y, LabelZ);
            // Preserve _hintText's native localRotation so TextMesh never renders mirrored.
            obj.transform.localScale = Vector3.one * scale;
            TextMesh tm = obj.GetComponent<TextMesh>();
            tm.anchor = anchor;
            tm.alignment = alignment;
            tm.color = GameMenuUI.InkColor;
            tm.text = initialText;
            return tm;
        }

        private GameObject CreateButton<T>(Transform kit, Transform parent, GameObject rowSource, string name,
            float x, float y, float width, float height, float textScale, Action<T> configure,
            out T button, out TextMesh text) where T : GoPointerButton
        {
            GameObject obj = UnityEngine.Object.Instantiate(rowSource, kit);
            obj.name = name;
            obj.SetActive(true);
            SwapToButton<T>(obj, configure);
            button = obj.GetComponentInChildren<T>(true);
            text = obj.GetComponentInChildren<TextMesh>(true);
            if (text != null)
            {
                text.anchor = TextAnchor.MiddleCenter;
                text.alignment = TextAlignment.Center;
            }
            obj.transform.SetParent(parent, false);
            // Preserve rowSource's native localRotation so its child TextMesh stays upright.
            obj.transform.localScale = Vector3.one;
            ArrangeButton<T>(obj.transform, x, y, width, height, textScale);
            return obj;
        }

        private static void SwapToButton<T>(GameObject button, Action<T> configure) where T : GoPointerButton
        {
            int swapped = 0;
            foreach (StartMenuButton old in button.GetComponentsInChildren<StartMenuButton>(true))
            {
                GameObject host = old.gameObject;
                UnityEngine.Object.DestroyImmediate(old);
                foreach (Component part in host.GetComponents<Component>())
                    if (part != null && part.GetType().Name == "Outline") UnityEngine.Object.DestroyImmediate(part);
                T added = host.AddComponent<T>();
                if (added == null)
                    throw new InvalidOperationException("Failed to attach " + typeof(T).Name + " to " + host.name);
                configure(added);
                swapped++;
            }
            if (swapped == 0)
                throw new InvalidOperationException("No StartMenuButton host found on " + button.name);
        }

        private static void ArrangeButton<T>(Transform root, float x, float y, float width, float height, float textScale)
            where T : GoPointerButton
        {
            root.localPosition = new Vector3(x, y, FrontZ);
            Transform face = root.GetComponentInChildren<T>(true)?.transform;
            if (face != null) face.localScale = new Vector3(width, height, face.localScale.z);
            TextMesh tm = root.GetComponentInChildren<TextMesh>(true);
            if (tm != null) tm.transform.localScale = Vector3.one * textScale;
        }

        // -----------------------------------------------------------------
        // Open / Close / Navigation
        // -----------------------------------------------------------------

        internal void OpenPage()
        {
            if (_broken || _panel == null) return;
            try
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.CoopWindow, playSound: false);
                _typingName = false;
                _open = true;
                _panel.SetActive(true);
                ApplyTabVisibility();
                Refresh();
                if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
            }
            catch (Exception e)
            {
                FailRuntime(e);
            }
        }

        internal void ClosePage()
        {
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            _typingName = false;
            _open = false;
            if (_panel != null) _panel.SetActive(false);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        internal void Back()
        {
            if (_typingName)
            {
                _typingName = false;
                _typingEndedFrame = Time.frameCount;
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
                Refresh();
                return;
            }
            if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu)
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: true);
                Refresh();
                return;
            }
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
            ClosePage();
            _onBackToCoop?.Invoke();
        }

        internal bool ConsumeEscape()
        {
            if (_typingName)
            {
                _typingName = false;
                _typingEndedFrame = Time.frameCount;
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
                Refresh();
                return true;
            }
            if (_typingEndedFrame == Time.frameCount)
                return true;
            if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu)
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: true);
                Refresh();
                return true;
            }
            if (CoopKeybinds.SuppressFor(KeyCaptureSource.GameMenu))
                return true;
            return false;
        }

        internal void Tick()
        {
            if (_broken || !Open) return;
            try
            {
                bool inWorld = GameState.playing && !GameState.currentlyLoading;
                if (!inWorld && !_coop.ModalOverlayOpen && !_coop.AvatarConsumedEscapeThisFrame &&
                    !CoopKeybinds.SuppressGameplayInput && Input.GetKeyDown(KeyCode.Escape))
                {
                    Back();
                    return;
                }

                if (_typingName && !_coop.ModalOverlayOpen && !CoopKeybinds.SuppressGameplayInput)
                    ReadNameTyping();

                if (Open && Time.unscaledTime >= _refreshAt)
                    Refresh();
            }
            catch (Exception e)
            {
                FailRuntime(e);
            }
        }

        private void SelectTab(int tabIndex)
        {
            if (tabIndex < 0 || tabIndex >= TabCount) return;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            if (_typingName) _typingName = false;
            if (_activeTab != tabIndex)
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            _activeTab = tabIndex;
            ApplyTabVisibility();
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void ApplyTabVisibility()
        {
            for (int t = 0; t < TabCount; t++)
            {
                bool active = t == _activeTab;
                if (_tabContainers[t] != null && _tabContainers[t].activeSelf != active)
                    _tabContainers[t].SetActive(active);
                if (_tabRenderers[t] != null)
                {
                    Material mat = active ? _tabOnMat : _tabOffMat;
                    if (mat != null) _tabRenderers[t].sharedMaterial = mat;
                }
                if (_tabTexts[t] != null)
                    _tabTexts[t].color = _baseButtonColor;
            }
        }

        // -----------------------------------------------------------------
        // Actions
        // -----------------------------------------------------------------

        private void OnPlayerNamePressed()
        {
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            if (_coop.Net.Role != Role.None || _coop.IsDedicatedActive || _coop.IsBubbleHosting)
            {
                _typingName = false;
                return;
            }
            if (_typingName)
            {
                CommitNameDraft();
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
                Refresh();
                return;
            }
            _nameDraft = _window.PlayerNameField ?? Plugin.Cfg.PlayerName.Value ?? "Player";
            _typingName = true;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.25f);
            Refresh();
        }

        private void OnAvatarPressed()
        {
            CommitNameDraftIfTyping();
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            _coop.ToggleAvatarMenu();
        }

        private void OnWalletPressed()
        {
            _typingName = false;
            if ((_coop.Net.Role == Role.Client && _coop.Net.State == LinkState.Connected) || _coop.IsDedicatedActive) return;
            _window.SharedWallet(!Plugin.Cfg.SharedWallet.Value);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnSaveSlotPressed()
        {
            _typingName = false;
            if (_coop.Net.Role != Role.None || _coop.IsDedicatedActive || _coop.LeavingWorld || _coop.SavingBeforeJoin) return;
            Plugin.Cfg.CoopSaveSlot.Value = CoopSettingsLogic.CycleSaveSlot(Plugin.Cfg.CoopSaveSlot.Value, +1);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnReconnectPressed()
        {
            _typingName = false;
            Plugin.Cfg.AutoReconnect.Value = !Plugin.Cfg.AutoReconnect.Value;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnWarningsPressed()
        {
            _typingName = false;
            Plugin.Cfg.ConnectionIndicator.Value = !Plugin.Cfg.ConnectionIndicator.Value;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnSoundOcclusionPressed()
        {
            _typingName = false;
            Plugin.Cfg.SoundOcclusion.Value = !Plugin.Cfg.SoundOcclusion.Value;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnVoiceModePressed()
        {
            _typingName = false;
            if (!Plugin.Cfg.VoiceEnabled.Value)
            {
                Plugin.Cfg.VoiceEnabled.Value = true;
                Plugin.Cfg.VoiceOpenMic.Value = false;
            }
            else if (!Plugin.Cfg.VoiceOpenMic.Value)
            {
                Plugin.Cfg.VoiceOpenMic.Value = true;
            }
            else
            {
                Plugin.Cfg.VoiceEnabled.Value = false;
            }
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnVoiceWavesPressed()
        {
            Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.CycleVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value, 1);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void StepAudio(ConfigEntry<float> entry, int delta, float maxVolume = 1f)
        {
            if (entry == null) return;
            entry.Value = CoopSettingsLogic.StepVolume(entry.Value, delta, maxVolume);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, delta < 0 ? 0.95f : 1.15f);
            Refresh();
        }

        private void OnPrimaryPressed()
        {
            if (_activeTab == TabGeneral)
            {
                if (!_coop.Teleport.Available || GameState.inBed) return;
                CommitNameDraftIfTyping();
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
                _onTeleport?.Invoke();
            }
            else if (_activeTab == TabAudio)
            {
                Plugin.Cfg.CrewSoundsVolume.Value = 0.7f;
                Plugin.Cfg.EmoteVoiceVolume.Value = 1.0f;
                Plugin.Cfg.CrewMusicVolume.Value = 1.0f;
                Plugin.Cfg.SoundOcclusion.Value = true;
                Plugin.Cfg.CrewVoiceVolume.Value = 1.0f;
                Plugin.Cfg.VoiceEnabled.Value = true;
                Plugin.Cfg.VoiceOpenMic.Value = false;
                Plugin.Cfg.VoiceNoiseSuppression.Value = true;
                Plugin.Cfg.VoiceInputDevice.Value = "";
                Plugin.Cfg.VoiceMicGain.Value = 1.0f;
                Plugin.Cfg.VoiceVadThreshold.Value = 0.45f;
                Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.VoiceWavesAlways;
                _coop.Voice?.SetMicTest(false);
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.4f);
                Refresh();
            }
            else if (_activeTab == TabControls)
            {
                CoopKeybinds.ResetAllToDefaults(playSound: true);
                Refresh();
            }
        }

        private void CommitNameDraftIfTyping()
        {
            if (!_typingName) return;
            CommitNameDraft();
        }

        private void CommitNameDraft()
        {
            _typingName = false;
            if (_coop.Net.Role != Role.None || _coop.IsDedicatedActive || _coop.IsBubbleHosting) return;
            _window.SetPlayerName(_nameDraft);
        }

        private void ReadNameTyping()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _typingName = false;
                _typingEndedFrame = Time.frameCount;
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
                Refresh();
                return;
            }
            string before = _nameDraft ?? "";
            string field = before;
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (control && Input.GetKeyDown(KeyCode.V))
                field += (GUIUtility.systemCopyBuffer ?? "").Trim();
            foreach (char c in Input.inputString)
            {
                if (c == '\b')
                {
                    if (field.Length > 0) field = field.Substring(0, field.Length - 1);
                }
                else if (c == '\n' || c == '\r')
                {
                    _nameDraft = field;
                    CommitNameDraft();
                    UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
                    Refresh();
                    return;
                }
                else if (!char.IsControl(c))
                {
                    field += c;
                }
            }
            if (field.Length > 32) field = field.Substring(0, 32);
            if (field == before) return;
            _nameDraft = field;
            _refreshAt = 0f;
            Refresh();
        }

        // -----------------------------------------------------------------
        // Refresh
        // -----------------------------------------------------------------

        internal void Refresh()
        {
            if (_panel == null) return;
            _refreshAt = Time.unscaledTime + 0.2f;
            _window.RefreshView();

            if (_activeTab == TabGeneral) RefreshGeneral();
            else if (_activeTab == TabAudio) RefreshAudio();
            else RefreshControls();
        }

        private void RefreshGeneral()
        {
            bool canEditName = _coop.Net.Role == Role.None && !_coop.IsDedicatedActive && !_coop.IsBubbleHosting;
            if (!canEditName && _typingName)
                _typingName = false;

            string playerName = _window.PlayerNameField ?? Plugin.Cfg.PlayerName.Value ?? "Player";
            if (_typingName)
            {
                string caret = (int)(Time.unscaledTime * 2f) % 2 == 0 ? "_" : " ";
                SetButton(_nameBtn, _nameText, Tail(_nameDraft ?? "", 18) + caret, _baseButtonColor, true, ListenColor);
            }
            else
            {
                SetButton(_nameBtn, _nameText, Clip(playerName, 20), _baseButtonColor, canEditName);
            }

            SetButton(_avatarBtn, _avatarText, Clip(AvatarCatalog.DisplayNameFor(AvatarCatalog.CurrentSelection), 20), _baseButtonColor, true);

            bool isClient = (_coop.Net.Role == Role.Client && _coop.Net.State == LinkState.Connected) || _coop.IsDedicatedActive;
            string walletLabel = isClient
                ? (_window.ViewSharedWallet ? "Shared (host)" : "Personal (host)")
                : (Plugin.Cfg.SharedWallet.Value ? "Shared wallet" : "Personal (split)");
            SetButton(_walletBtn, _walletText, walletLabel, _baseButtonColor, !isClient);

            bool canSlot = _coop.Net.Role == Role.None && !_coop.IsDedicatedActive && !_coop.LeavingWorld && !_coop.SavingBeforeJoin;
            SetButton(_slotBtn, _slotText, CoopSettingsLogic.FormatSaveSlot(Plugin.Cfg.CoopSaveSlot.Value), _baseButtonColor, canSlot);

            SetButton(_reconnectBtn, _reconnectText, Plugin.Cfg.AutoReconnect.Value ? "ON" : "OFF", _baseButtonColor, true);
            SetButton(_warningsBtn, _warningsText, Plugin.Cfg.ConnectionIndicator.Value ? "ON" : "OFF", _baseButtonColor, true);

            bool canTeleport = _coop.Teleport.Available && !GameState.inBed;
            SetButton(_primaryBtn, _primaryText, "Teleport to boat", _basePrimaryColor, canTeleport);

            if (_hintText != null)
            {
                if (_typingName)
                {
                    _hintText.color = ListenColor;
                    _hintText.text = "Type your player name\nEnter: save   |   Esc: cancel";
                }
                else
                {
                    _hintText.color = _baseHintColor;
                    _hintText.text = isClient
                        ? "Host money is controlled by the host\nSave slot is used when joining a host"
                        : "Click a setting to edit or toggle\nSave slot is used when joining a host";
                }
            }
        }

        private void RefreshAudio()
        {
            if (_audioRows != null)
            {
                for (int i = 0; i < _audioRows.Length; i++)
                {
                    AudioRowView row = _audioRows[i];
                    float maxVol = row.MaxVolume > 0.1f ? row.MaxVolume : 1f;
                    float val = Mathf.Clamp(row.Entry.Value, 0f, maxVol);
                    if (row.ValueText != null) row.ValueText.text = CoopSettingsLogic.FormatVolume(val, maxVol);
                    SetButton(row.MinusBtn, row.MinusText, "-", _baseButtonColor, val > 0.005f);
                    SetButton(row.PlusBtn, row.PlusText, "+", _baseButtonColor, val < maxVol - 0.005f);
                }
            }

            SetButton(_soundOcclusionBtn, _soundOcclusionText, Plugin.Cfg.SoundOcclusion.Value ? "ON" : "OFF", _baseButtonColor, true);
            string voiceModeLabel = !Plugin.Cfg.VoiceEnabled.Value ? "Mic off"
                : Plugin.Cfg.VoiceOpenMic.Value ? "Open mic"
                : "Push-to-Talk";
            SetButton(_voiceModeBtn, _voiceModeText, voiceModeLabel, _baseButtonColor, true);
            SetButton(_voiceWavesBtn, _voiceWavesText, CoopSettingsLogic.FormatVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value), _baseButtonColor, true);

            SetButton(_primaryBtn, _primaryText, "Reset Audio Defaults", _basePrimaryColor, true);
            if (_hintText != null)
            {
                _hintText.color = _baseHintColor;
                _hintText.text = "Volume for crew sounds, voice chat & music\nChanges apply immediately";
            }
        }

        private void RefreshControls()
        {
            if (_keyButtonTexts == null) return;
            CoopKeybindEntry[] entries = CoopKeybinds.Entries;
            if (_labelsBuf == null || _labelsBuf.Length != entries.Length)
            {
                _labelsBuf = new string[entries.Length];
                _conflictsBuf = new string[entries.Length];
            }
            CoopKeybinds.FillConflicts(_labelsBuf, _conflictsBuf);

            bool listening = CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu;
            int active = listening ? CoopKeybinds.ActiveIndex : -1;

            int conflictIdx = -1;
            string conflictMsg = "";

            for (int i = 0; i < entries.Length && i < _keyButtonTexts.Length; i++)
            {
                TextMesh tm = _keyButtonTexts[i];
                if (tm == null) continue;
                if (active == i)
                {
                    tm.text = "(press key)";
                    tm.color = ListenColor;
                    continue;
                }

                string conflict = _conflictsBuf[i] ?? "";
                tm.text = _labelsBuf[i];
                tm.color = conflict.Length > 0 ? WarnColor : _baseButtonColor;
                if (conflict.Length > 0 && (conflictIdx < 0 || i == CoopKeybinds.LastChangedIndex))
                {
                    conflictIdx = i;
                    conflictMsg = conflict;
                }
            }

            SetButton(_primaryBtn, _primaryText, "Reset Co-op Keys", _basePrimaryColor, true);

            if (_hintText != null)
            {
                if (active >= 0 && active < entries.Length)
                {
                    _hintText.color = ListenColor;
                    _hintText.text = "Press a key for " + entries[active].Label +
                        (entries[active].AllowNone ? "\nBackspace/Del: clear   |   Esc: cancel" : "\nEsc: cancel");
                }
                else if (conflictIdx >= 0)
                {
                    _hintText.color = WarnColor;
                    _hintText.text = entries[conflictIdx].Label + " (" +
                        _labelsBuf[conflictIdx] + "): " + conflictMsg +
                        (entries[conflictIdx].AllowNone ? "\nClick a key to rebind   |   Backspace/Del: clear" : "\nClick a key to rebind");
                }
                else
                {
                    _hintText.color = _baseHintColor;
                    _hintText.text = "Click a key to rebind\nBackspace/Del: clear   |   Esc: cancel";
                }
            }
        }

        private static void SetButton(GoPointerButton btn, TextMesh tm, string text, Color baseColor, bool enabled, Color? overrideColor = null)
        {
            if (tm != null)
            {
                tm.text = text;
                Color c = overrideColor ?? baseColor;
                if (!enabled) c.a *= 0.4f;
                tm.color = c;
            }
            if (btn != null) btn.unclickable = !enabled;
        }

        private static string Clip(string text, int width)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= width ? text : text.Substring(0, width - 3) + "...";
        }

        private static string Tail(string text, int width)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= width ? text : "..." + text.Substring(text.Length - width + 3);
        }

        private void OnKeybindsChanged()
        {
            if (_panel != null && Open) Refresh();
        }

        private void OnKeyButtonDisabled()
        {
            if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu)
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
        }

        private void FailBuild(Exception error)
        {
            Plugin.Logger?.LogError("[GameSettings] " + error);
            _failures++;
            Destroy();
            if (_failures >= MaxFailures)
            {
                _broken = true;
                Plugin.Logger?.LogWarning("[GameSettings] Native Co-op Settings disabled after " + _failures +
                    " failures; use " + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + " -> Settings");
            }
        }

        private void FailRuntime(Exception error)
        {
            Plugin.Logger?.LogError("[GameSettings] " + error);
            _failures++;
            if (_failures >= MaxFailures)
            {
                _broken = true;
                Destroy();
                Plugin.Logger?.LogWarning("[GameSettings] Native Co-op Settings disabled after " + _failures +
                    " failures; use " + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + " -> Settings");
                return;
            }
            try { Back(); }
            catch
            {
                _broken = true;
                Destroy();
            }
        }

        internal void Destroy()
        {
            CoopKeybinds.Changed -= OnKeybindsChanged;
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            _typingName = false;
            _open = false;
            try
            {
                if (_panel != null) UnityEngine.Object.Destroy(_panel);
            }
            catch { }
            _panel = null;
            for (int t = 0; t < TabCount; t++)
            {
                _tabContainers[t] = null;
                _tabButtons[t] = null;
                _tabTexts[t] = null;
                _tabRenderers[t] = null;
            }
            _tabOnMat = null;
            _tabOffMat = null;
            _primaryBtn = null;
            _primaryText = null;
            _hintText = null;
            _nameBtn = _avatarBtn = _walletBtn = _slotBtn = _reconnectBtn = _warningsBtn = null;
            _nameText = _avatarText = _walletText = _slotText = _reconnectText = _warningsText = null;
            _audioRows = null;
            _soundOcclusionBtn = null;
            _soundOcclusionText = null;
            _voiceModeBtn = null;
            _voiceModeText = null;
            _voiceWavesBtn = null;
            _voiceWavesText = null;
            _keyButtonTexts = null;
            _labelsBuf = null;
            _conflictsBuf = null;
            _menu = null;
        }
    }
}
