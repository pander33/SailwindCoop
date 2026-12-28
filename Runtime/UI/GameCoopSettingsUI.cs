using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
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
    /// in-game Escape menu. Organized into four tabs (General, Audio, Voice, Controls) with large,
    /// upright labels and buttons cloned from the game's own UI templates.
    /// </summary>
    internal sealed class GameCoopSettingsUI
    {
        private const int MaxFailures = 3;
        private const int TabGeneral = 0;
        private const int TabAudio = 1;
        private const int TabVoice = 2;
        private const int TabControls = 3;
        private const int TabCount = 4;

        private const float FrontZ = -0.10f;
        private const float LabelZ = -0.06f;
        private const float TabY = 1.20f;
        private const float HintY = -0.17f;
        private const float PrimaryY = -0.54f;
        private const float BackY = -0.83f;

        private const float LabelX = -0.84f;
        private const float GeneralTopY = 0.96f;
        private const float GeneralStepY = 0.160f;
        private const float AudioTopY = 0.99f;
        private const float AudioStepY = 0.144f;
        private const float AudioBtnH = 0.130f;

        private static readonly FieldInfo ToggleOnMat = AccessTools.Field(typeof(GPButtonControlToggle), "onMaterial");
        private static readonly FieldInfo ToggleOffMat = AccessTools.Field(typeof(GPButtonControlToggle), "offMaterial");

        private static readonly Color ListenColor = new Color(0.003f, 0.035f, 0.22f, 1f);
        private static readonly Color WarnColor = new Color(0.18f, 0.010f, 0.0f, 1f);

        private sealed class AudioRowView
        {
            internal ConfigEntry<float> Entry;
            internal float MinVolume, MaxVolume = 1f;
            internal CoopMenuButton MinusBtn;
            internal TextMesh MinusText;
            internal TextMesh ValueText;
            internal CoopMenuButton PlusBtn;
            internal TextMesh PlusText;
        }

        private sealed class ControlsRowView
        {
            internal GameObject LabelObj;
            internal TextMesh LabelText;
            internal GameObject ButtonObj;
            internal CoopKeybindButton Button;
            internal TextMesh ButtonText;
            internal int EntryIndex = -1;
        }

        private readonly CoopBehaviour _coop;
        private readonly CoopMenuUI _window;
        private readonly Action _onBackToCoop;
        private readonly Action<GameObject> _registerScrollBg;

        private StartMenu _menu;
        private GameObject _panel;
        private readonly GameObject[] _tabContainers = new GameObject[TabCount];
        private readonly CoopMenuButton[] _tabButtons = new CoopMenuButton[TabCount];
        private readonly TextMesh[] _tabTexts = new TextMesh[TabCount];
        private readonly Renderer[] _tabRenderers = new Renderer[TabCount];
        private Material _tabOnMat;
        private Material _tabOffMat;

        private Transform _primaryRoot;
        private CoopMenuButton _primaryBtn;
        private TextMesh _primaryText;
        private bool _primaryNarrow;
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
        private CoopMenuButton _reconnectBtn;
        private TextMesh _reconnectText;
        private CoopMenuButton _warningsBtn;
        private TextMesh _warningsText;
        private CoopMenuButton _namesBtn;
        private TextMesh _namesText;

        // Audio tab rows
        private AudioRowView[] _audioRows;
        private CoopMenuButton _soundOcclusionBtn;
        private TextMesh _soundOcclusionText;

        // Voice tab rows
        private CoopMenuButton _voiceDeviceBtn;
        private TextMesh _voiceDeviceText;
        private AudioRowView[] _voiceRows;
        private CoopMenuButton _voiceModeBtn;
        private TextMesh _voiceModeText;
        private CoopMenuButton _voiceNoiseBtn;
        private TextMesh _voiceNoiseText;
        private CoopMenuButton _voiceWavesBtn;
        private TextMesh _voiceWavesText;

        // Controls tab rows (paginated: page 0 = built-in Co-op keys, page 1+ = mod-registered keys)
        private ControlsRowView[] _controlsRows;
        private GameObject _controlsPrevObj;
        private CoopMenuButton _controlsPrevBtn;
        private TextMesh _controlsPrevText;
        private GameObject _controlsNextObj;
        private CoopMenuButton _controlsNextBtn;
        private TextMesh _controlsNextText;
        private int _controlsPage;
        private string[] _labelsBuf;
        private string[] _conflictsBuf;

        private int _activeTab = TabGeneral;
        private bool _open;
        private bool _typingName;
        private string _nameDraft = "";
        private int _nameDraftProfileRevision;
        private int _typingEndedFrame = -1;
        private float _refreshAt;
        private bool _broken;
        private bool _layoutWarned;
        private int _failures;

        internal GameCoopSettingsUI(CoopBehaviour coop, CoopMenuUI window, Action onBackToCoop,
            Action<GameObject> registerScrollBg = null)
        {
            _coop = coop;
            _window = window;
            _onBackToCoop = onBackToCoop;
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
            _primaryRoot = primaryObj.transform;
            _primaryBtn = primaryObj.GetComponentInChildren<CoopMenuButton>(true);
            _primaryText = primaryObj.GetComponentInChildren<TextMesh>(true);
            _basePrimaryColor = _primaryText != null ? _primaryText.color : Color.black;
            _primaryNarrow = false;
            ArrangeButton<CoopMenuButton>(_primaryRoot, 0f, PrimaryY, 1.18f, 0.22f, 0.0135f);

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
            string[] tabTitles = { "General", "Audio", "Voice", "Controls" };
            float[] tabXs = { -0.645f, -0.215f, 0.215f, 0.645f };
            for (int t = 0; t < TabCount; t++)
            {
                int tabIndex = t;
                CreateButton<CoopMenuButton>(kit, pageT, rowSource, "tab button " + tabTitles[t],
                    tabXs[t], TabY, 0.41f, 0.20f, 0.0122f,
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
            BuildVoiceTab(kit, _tabContainers[TabVoice].transform, rowSource);
            BuildControlsTab(kit, _tabContainers[TabControls].transform, rowSource);

            _registerScrollBg?.Invoke(page);
            pageT.SetParent(menuRoot, false);
            page.SetActive(false);
            _panel = page;
        }

        private void BuildGeneralTab(Transform kit, Transform parent, GameObject rowSource)
        {
            CreateSettingRow(kit, parent, rowSource, "name", "Player name",
                GeneralTopY - GeneralStepY * 0, 0.0132f, 0.38f, 0.92f, 0.145f, 0.0126f,
                OnPlayerNamePressed, out _nameBtn, out _nameText);

            CreateSettingRow(kit, parent, rowSource, "avatar", "Avatar",
                GeneralTopY - GeneralStepY * 1, 0.0132f, 0.38f, 0.92f, 0.145f, 0.0126f,
                OnAvatarPressed, out _avatarBtn, out _avatarText);

            CreateSettingRow(kit, parent, rowSource, "wallet", "Crew money",
                GeneralTopY - GeneralStepY * 2, 0.0132f, 0.38f, 0.92f, 0.145f, 0.0126f,
                () => { }, out _walletBtn, out _walletText);

            CreateSettingRow(kit, parent, rowSource, "reconnect", "Auto-reconnect",
                GeneralTopY - GeneralStepY * 3, 0.0132f, 0.38f, 0.92f, 0.145f, 0.0126f,
                OnReconnectPressed, out _reconnectBtn, out _reconnectText);

            CreateSettingRow(kit, parent, rowSource, "warnings", "Link warnings",
                GeneralTopY - GeneralStepY * 4, 0.0132f, 0.38f, 0.92f, 0.145f, 0.0126f,
                OnWarningsPressed, out _warningsBtn, out _warningsText);

            CreateSettingRow(kit, parent, rowSource, "names", "Player names",
                GeneralTopY - GeneralStepY * 5, 0.0132f, 0.38f, 0.92f, 0.145f, 0.0126f,
                OnNamesPressed, out _namesBtn, out _namesText);
        }

        private void BuildAudioTab(Transform kit, Transform parent, GameObject rowSource)
        {
            _audioRows = new[]
            {
                CreateStepRow(kit, parent, rowSource, "crew_steps", "Crew steps & work", 0, Plugin.Cfg.CrewSoundsVolume, 0f, 1f),
                CreateStepRow(kit, parent, rowSource, "emote_voice", "Emote shouts", 1, Plugin.Cfg.EmoteVoiceVolume, 0f, 1f),
                CreateStepRow(kit, parent, rowSource, "crew_music", "Crew instruments", 2, Plugin.Cfg.CrewMusicVolume, 0f, 1f),
                CreateStepRow(kit, parent, rowSource, "crew_voice", "Crew voice", 3, Plugin.Cfg.CrewVoiceVolume, 0f, 2f),
            };

            CreateSettingRow(kit, parent, rowSource, "sound_occlusion", "Sound occlusion",
                AudioTopY - AudioStepY * 4, 0.0126f, 0.41f, 0.86f, AudioBtnH, 0.0122f,
                OnSoundOcclusionPressed, out _soundOcclusionBtn, out _soundOcclusionText);

        }

        private AudioRowView CreateStepRow(Transform kit, Transform parent, GameObject rowSource, string id, string label,
            int slot, ConfigEntry<float> entry, float min, float max)
        {
            float y = AudioTopY - AudioStepY * slot;
            var row = new AudioRowView { Entry = entry, MinVolume = min, MaxVolume = max };
            CreateLabel(parent, "label " + id, LabelX, y, 0.0126f, TextAnchor.MiddleLeft, TextAlignment.Left, label);
            CreateButton<CoopMenuButton>(kit, parent, rowSource, "minus " + id,
                0.10f, y, 0.22f, AudioBtnH, 0.0144f, btn => btn.Pressed = () => StepAudio(row, -1),
                out row.MinusBtn, out row.MinusText);
            row.ValueText = CreateLabel(parent, "value " + id, 0.41f, y, 0.0130f,
                TextAnchor.MiddleCenter, TextAlignment.Center, "");
            CreateButton<CoopMenuButton>(kit, parent, rowSource, "plus " + id,
                0.72f, y, 0.22f, AudioBtnH, 0.0144f, btn => btn.Pressed = () => StepAudio(row, +1),
                out row.PlusBtn, out row.PlusText);
            return row;
        }

        private void BuildVoiceTab(Transform kit, Transform parent, GameObject rowSource)
        {
            void Setting(string id, string label, int slot, Action pressed, out CoopMenuButton button, out TextMesh text) =>
                CreateSettingRow(kit, parent, rowSource, id, label, AudioTopY - AudioStepY * slot,
                    0.0126f, 0.41f, 0.86f, AudioBtnH, 0.0122f, pressed, out button, out text);

            Setting("voice_mode", "Mic mode", 0, OnVoiceModePressed, out _voiceModeBtn, out _voiceModeText);
            Setting("voice_device", "Microphone", 1, OnVoiceDevicePressed, out _voiceDeviceBtn, out _voiceDeviceText);
            _voiceRows = new[]
            {
                CreateStepRow(kit, parent, rowSource, "mic_gain", "Mic gain", 2, Plugin.Cfg.VoiceMicGain, 0.2f, 3f),
                CreateStepRow(kit, parent, rowSource, "mic_gate", "Open-mic gate", 3, Plugin.Cfg.VoiceVadThreshold, 0.1f, 0.9f),
            };
            Setting("voice_noise", "Noise filter", 4, OnVoiceNoiseFilterPressed, out _voiceNoiseBtn, out _voiceNoiseText);
            Setting("voice_waves", "Avatar waves", 5, OnVoiceWavesPressed, out _voiceWavesBtn, out _voiceWavesText);
        }

        private void BuildControlsTab(Transform kit, Transform parent, GameObject rowSource)
        {
            const int pageSize = CoopKeybindLogic.ControlsPageSize;
            _controlsRows = new ControlsRowView[pageSize];
            float topY = 0.96f;
            float stepY = 0.98f / Mathf.Max(1, pageSize - 1);
            float btnH = Mathf.Min(0.175f, stepY - 0.018f);
            float labelScale = 0.0128f;
            float btnTextScale = 0.0122f;

            for (int slot = 0; slot < pageSize; slot++)
            {
                int slotIndex = slot;
                float y = topY - stepY * slot;

                TextMesh labelTm = CreateLabel(parent, "label key_" + slot, LabelX, y, labelScale,
                    TextAnchor.MiddleLeft, TextAlignment.Left, "");

                GameObject btnObj = CreateButton<CoopKeybindButton>(kit, parent, rowSource, "key slot_" + slot,
                    0.40f, y, 0.88f, btnH, btnTextScale,
                    btn =>
                    {
                        btn.Pressed = () =>
                        {
                            if (_controlsRows == null || slotIndex >= _controlsRows.Length) return;
                            int index = _controlsRows[slotIndex].EntryIndex;
                            if (index < 0) return;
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
                    out CoopKeybindButton keyBtn, out TextMesh btnTm);

                _controlsRows[slot] = new ControlsRowView
                {
                    LabelObj = labelTm != null ? labelTm.gameObject : null,
                    LabelText = labelTm,
                    ButtonObj = btnObj,
                    Button = keyBtn,
                    ButtonText = btnTm,
                    EntryIndex = -1,
                };
            }

            _controlsPrevObj = CreateButton<CoopMenuButton>(kit, parent, rowSource, "controls prev page",
                -0.65f, PrimaryY, 0.40f, 0.22f, 0.0115f,
                btn => btn.Pressed = () => StepControlsPage(-1),
                out _controlsPrevBtn, out _controlsPrevText);
            _controlsPrevObj.SetActive(false);

            _controlsNextObj = CreateButton<CoopMenuButton>(kit, parent, rowSource, "controls next page",
                0.65f, PrimaryY, 0.40f, 0.22f, 0.0115f,
                btn => btn.Pressed = () => StepControlsPage(+1),
                out _controlsNextBtn, out _controlsNextText);
            _controlsNextObj.SetActive(false);
        }

        private void StepControlsPage(int delta)
        {
            int pageCount = CoopKeybindLogic.ComputeControlsPageCount(CoopKeybinds.BuiltInCount, CoopKeybinds.ModCount);
            int target = Mathf.Clamp(_controlsPage + delta, 0, Math.Max(0, pageCount - 1));
            if (target == _controlsPage) return;
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            _controlsPage = target;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        private void SetPrimaryLayout(bool narrow)
        {
            if (_primaryRoot == null || _primaryNarrow == narrow) return;
            _primaryNarrow = narrow;
            if (narrow)
                ArrangeButton<CoopMenuButton>(_primaryRoot, 0f, PrimaryY, 0.78f, 0.22f, 0.0124f);
            else
                ArrangeButton<CoopMenuButton>(_primaryRoot, 0f, PrimaryY, 1.18f, 0.22f, 0.0135f);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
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

        // Open / Close / Navigation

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
            if (_open) _coop.Voice?.SetMicTest(false);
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
                    !CoopKeybinds.IsCaptureSuppressing && Input.GetKeyDown(KeyCode.Escape))
                {
                    Back();
                    return;
                }

                if (_typingName && !_coop.ModalOverlayOpen && !CoopKeybinds.IsCaptureSuppressing)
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
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
                _coop.Voice?.SetMicTest(false);
            }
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

        // Actions

        private void OnPlayerNamePressed()
        {
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            if (!_coop.CanManageClientProfile)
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
            _nameDraftProfileRevision = _coop.ClientProfileRevision;
            _nameDraft = _window.PlayerNameField ?? _coop.LocalPlayerName ?? _coop.DefaultNauticalPlayerName;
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

        private void OnNamesPressed()
        {
            _typingName = false;
            Plugin.Cfg.ShowPlayerNames.Value = !Plugin.Cfg.ShowPlayerNames.Value;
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

        private void OnVoiceNoiseFilterPressed()
        {
            _typingName = false;
            Plugin.Cfg.VoiceNoiseSuppression.Value = !Plugin.Cfg.VoiceNoiseSuppression.Value;
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnVoiceWavesPressed()
        {
            Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.CycleVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value, 1);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void OnVoiceDevicePressed()
        {
            string[] devices = _coop.Voice?.GetInputDevices(forceRefresh: true);
            Plugin.Cfg.VoiceInputDevice.Value = CoopSettingsLogic.NextInputDevice(devices, Plugin.Cfg.VoiceInputDevice.Value, 1);
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
            Refresh();
        }

        private void StepAudio(AudioRowView row, int delta)
        {
            if (row?.Entry == null) return;
            row.Entry.Value = Mathf.Max(row.MinVolume, CoopSettingsLogic.StepVolume(row.Entry.Value, delta, row.MaxVolume));
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, delta < 0 ? 0.95f : 1.15f);
            Refresh();
        }

        private void OnPrimaryPressed()
        {
            if (_activeTab == TabVoice)
            {
                VoiceSync voice = _coop.Voice;
                if (voice == null) return;
                voice.SetMicTest(!voice.MicTestActive);
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.1f);
                Refresh();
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
                Plugin.Cfg.VoiceNoiseSuppression.Value = false;
                Plugin.Cfg.VoiceInputDevice.Value = "";
                Plugin.Cfg.VoiceMicGain.Value = Voice.VoiceWorker.DefaultMicGain;
                Plugin.Cfg.VoiceVadThreshold.Value = 0.10f;
                Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.VoiceWavesAlways;
                _coop.Voice?.SetMicTest(false);
                UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1.4f);
                Refresh();
            }
            else if (_activeTab == TabControls)
            {
                CoopKeybindLogic.GetControlsPageRange(
                    CoopKeybinds.BuiltInCount, CoopKeybinds.ModCount, _controlsPage,
                    out _, out _, out bool isModPage);
                if (isModPage)
                    CoopKeybinds.ResetModToDefaults(playSound: true);
                else
                    CoopKeybinds.ResetBuiltInToDefaults(playSound: true);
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
            if (!CanCommitNameDraft()) return;
            _window.SetPlayerName(_nameDraft);
        }

        private bool CanCommitNameDraft() =>
            _coop.CanManageClientProfile && _nameDraftProfileRevision == _coop.ClientProfileRevision;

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

        // Refresh

        internal void Refresh()
        {
            if (_panel == null) return;
            _refreshAt = Time.unscaledTime + 0.2f;
            _window.RefreshView();
            // General has no action of its own; its settings apply at once.
            bool hasPrimary = _activeTab != TabGeneral;
            if (_primaryRoot != null && _primaryRoot.gameObject.activeSelf != hasPrimary)
            {
                _primaryRoot.gameObject.SetActive(hasPrimary);
                if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
            }

            if (_activeTab == TabGeneral) RefreshGeneral();
            else if (_activeTab == TabAudio) RefreshAudio();
            else if (_activeTab == TabVoice) RefreshVoice();
            else RefreshControls();
        }

        internal static string DedicatedWalletLabel(CrewRosterStateMsg roster)
        {
            if (roster == null) return "Waiting for crew";
            bool shared = roster.UseSharedTreasury &&
                (roster.CrewMode == 1 || !roster.IsSoloCrew || (roster.Members?.Length ?? 0) > 1);
            return shared ? "Crew treasury" : "Personal wallet";
        }

        private void RefreshGeneral()
        {
            SetPrimaryLayout(narrow: false);
            bool canEditName = _coop.CanManageClientProfile;
            if (_typingName && !CanCommitNameDraft())
                _typingName = false;

            string playerName = _window.PlayerNameField ?? _coop.LocalPlayerName ?? _coop.DefaultNauticalPlayerName;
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

            bool dedicated = _coop.IsDedicatedActive;
            string walletLabel = dedicated ? DedicatedWalletLabel(_coop.Dedicated.LatestCrewRoster) : "Server managed";
            SetButton(_walletBtn, _walletText, walletLabel, _baseButtonColor, false);

            SetButton(_reconnectBtn, _reconnectText, Plugin.Cfg.AutoReconnect.Value ? "ON" : "OFF", _baseButtonColor, true);
            SetButton(_warningsBtn, _warningsText, Plugin.Cfg.ConnectionIndicator.Value ? "ON" : "OFF", _baseButtonColor, true);
            SetButton(_namesBtn, _namesText, Plugin.Cfg.ShowPlayerNames.Value ? "ON" : "OFF", _baseButtonColor, true);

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
                    _hintText.text = dedicated ? "Money follows crew settings" : "Click a setting to edit or toggle";
                }
            }
        }

        private void RefreshAudio()
        {
            SetPrimaryLayout(narrow: false);
            RefreshStepRows(_audioRows);
            SetButton(_soundOcclusionBtn, _soundOcclusionText, Plugin.Cfg.SoundOcclusion.Value ? "ON" : "OFF", _baseButtonColor, true);
            SetButton(_primaryBtn, _primaryText, "Reset Audio Defaults", _basePrimaryColor, true);
            if (_hintText != null)
            {
                _hintText.color = _baseHintColor;
                _hintText.text = "Volume for crew sounds, voice chat & music\nReset also restores the Voice tab";
            }
        }

        private void RefreshStepRows(AudioRowView[] rows)
        {
            foreach (AudioRowView row in rows ?? Array.Empty<AudioRowView>())
            {
                float value = Mathf.Clamp(row.Entry.Value, row.MinVolume, row.MaxVolume);
                if (row.ValueText != null) row.ValueText.text = CoopSettingsLogic.FormatVolume(value, row.MaxVolume);
                SetButton(row.MinusBtn, row.MinusText, "-", _baseButtonColor, value > row.MinVolume + 0.005f);
                SetButton(row.PlusBtn, row.PlusText, "+", _baseButtonColor, value < row.MaxVolume - 0.005f);
            }
        }

        private void RefreshVoice()
        {
            SetPrimaryLayout(narrow: false);
            VoiceSync voice = _coop.Voice;
            RefreshStepRows(_voiceRows);
            string device = Plugin.Cfg.VoiceInputDevice.Value;
            SetButton(_voiceDeviceBtn, _voiceDeviceText, string.IsNullOrEmpty(device) ? "Default" : Clip(device, 18), _baseButtonColor, voice != null);
            bool codecErr = _coop.Voice != null && !_coop.Voice.CodecReady;
            string voiceModeLabel = codecErr ? "Codec error"
                : !Plugin.Cfg.VoiceEnabled.Value ? "Mic off"
                : Plugin.Cfg.VoiceOpenMic.Value ? "Open mic"
                : "Push-to-Talk";
            SetButton(_voiceModeBtn, _voiceModeText, voiceModeLabel, _baseButtonColor, true);
            string noiseLabel = CoopSettingsLogic.FormatNoiseFilter(Plugin.Cfg.VoiceNoiseSuppression.Value,
                _coop.Voice != null && _coop.Voice.NativeRnnoiseReady);
            SetButton(_voiceNoiseBtn, _voiceNoiseText, noiseLabel, _baseButtonColor, true);
            SetButton(_voiceWavesBtn, _voiceWavesText, CoopSettingsLogic.FormatVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value), _baseButtonColor, true);


            bool testing = voice != null && voice.MicTestActive;
            SetButton(_primaryBtn, _primaryText, testing ? "Stop test" : "Test microphone", _basePrimaryColor, testing || (voice != null && voice.CodecReady));
            if (_hintText == null) return;
            string error = voice?.StatusError ?? "";
            _hintText.color = error.Length > 0 ? WarnColor : testing ? ListenColor : _baseHintColor;
            _hintText.text = error.Length > 0 ? "Voice: " + Clip(error, 44)
                : testing ? "Speak: you should hear yourself\nLevel " + CoopSettingsLogic.FormatLevel(voice.LocalInputLevel)
                : "Talk: " + CoopKeybinds.FormatKey(Plugin.Cfg.PushToTalkKey.Value) + "   |   Shout: " +
                    CoopKeybinds.FormatKey(Plugin.Cfg.VoiceShoutKey.Value) + "\nTest the microphone before you sail";
            if (testing) _refreshAt = Time.unscaledTime + 0.05f;
        }

        private void RefreshControls()
        {
            if (_controlsRows == null) return;
            CoopKeybindEntry[] entries = CoopKeybinds.Entries;
            if (_labelsBuf == null || _labelsBuf.Length != entries.Length)
            {
                _labelsBuf = new string[entries.Length];
                _conflictsBuf = new string[entries.Length];
            }
            CoopKeybinds.FillConflicts(_labelsBuf, _conflictsBuf);

            int builtInCount = CoopKeybinds.BuiltInCount;
            int modCount = CoopKeybinds.ModCount;
            int pageCount = CoopKeybindLogic.ComputeControlsPageCount(builtInCount, modCount);
            _controlsPage = CoopKeybindLogic.GetControlsPageRange(
                builtInCount, modCount, _controlsPage,
                out int pageStart, out int pageRowCount, out bool isModPage);

            bool listening = CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu;
            int active = listening ? CoopKeybinds.ActiveIndex : -1;

            int conflictIdx = -1;
            string conflictMsg = "";
            bool visibilityChanged = false;

            for (int slot = 0; slot < _controlsRows.Length; slot++)
            {
                ControlsRowView row = _controlsRows[slot];
                bool show = slot < pageRowCount && (pageStart + slot) < entries.Length;
                if (row.LabelObj != null && row.LabelObj.activeSelf != show)
                {
                    row.LabelObj.SetActive(show);
                    visibilityChanged = true;
                }
                if (row.ButtonObj != null && row.ButtonObj.activeSelf != show)
                {
                    row.ButtonObj.SetActive(show);
                    visibilityChanged = true;
                }
                if (!show)
                {
                    row.EntryIndex = -1;
                    continue;
                }

                int entryIdx = pageStart + slot;
                row.EntryIndex = entryIdx;

                if (row.LabelText != null)
                    row.LabelText.text = Clip(entries[entryIdx].Label, 24);

                TextMesh tm = row.ButtonText;
                if (tm == null) continue;
                if (active == entryIdx)
                {
                    tm.text = "(press key)";
                    tm.color = ListenColor;
                    continue;
                }

                string conflict = _conflictsBuf[entryIdx] ?? "";
                tm.text = _labelsBuf[entryIdx];
                tm.color = conflict.Length > 0 ? WarnColor : _baseButtonColor;
                if (conflict.Length > 0 && (conflictIdx < 0 || entryIdx == CoopKeybinds.LastChangedIndex))
                {
                    conflictIdx = entryIdx;
                    conflictMsg = conflict;
                }
            }

            bool showPager = pageCount > 1;
            SetPrimaryLayout(narrow: showPager);
            if (_controlsPrevObj != null && _controlsPrevObj.activeSelf != showPager)
            {
                _controlsPrevObj.SetActive(showPager);
                visibilityChanged = true;
            }
            if (_controlsNextObj != null && _controlsNextObj.activeSelf != showPager)
            {
                _controlsNextObj.SetActive(showPager);
                visibilityChanged = true;
            }

            if (showPager)
            {
                string prevLabel = _controlsPage == 1 ? "< Co-op" : "< Prev";
                string nextLabel = _controlsPage == 0 ? "Mods >" : "Next >";
                SetButton(_controlsPrevBtn, _controlsPrevText, prevLabel, _baseButtonColor, _controlsPage > 0);
                SetButton(_controlsNextBtn, _controlsNextText, nextLabel, _baseButtonColor, _controlsPage < pageCount - 1);
                SetButton(_primaryBtn, _primaryText, isModPage ? "Reset Mods" : "Reset Co-op", _basePrimaryColor, true);
            }
            else
            {
                SetButton(_primaryBtn, _primaryText, "Reset Co-op Keys", _basePrimaryColor, true);
            }

            if (visibilityChanged && !Physics.autoSyncTransforms)
                Physics.SyncTransforms();

            if (_hintText != null)
            {
                if (active >= 0 && active < entries.Length)
                {
                    _hintText.color = ListenColor;
                    string prefix = entries[active].IsModEntry ? "[" + Clip(entries[active].ModDisplayName, 18) + "] " : "";
                    _hintText.text = "Press a key for " + prefix + entries[active].Label +
                        (entries[active].AllowNone ? "\nBackspace/Del: clear   |   Esc: cancel" : "\nEsc: cancel");
                }
                else if (conflictIdx >= 0)
                {
                    _hintText.color = WarnColor;
                    _hintText.text = entries[conflictIdx].Label + " (" +
                        _labelsBuf[conflictIdx] + "): " + conflictMsg +
                        (entries[conflictIdx].AllowNone ? "\nClick a key to rebind   |   Backspace/Del: clear" : "\nClick a key to rebind");
                }
                else if (showPager)
                {
                    _hintText.color = _baseHintColor;
                    string header = isModPage
                        ? "Mod keys (" + (_controlsPage + 1) + "/" + pageCount + ")   |   Click a key to rebind"
                        : "Co-op keys (1/" + pageCount + ")   |   Click Mods > for mod keys";
                    _hintText.text = header + "\nBackspace/Del: clear   |   Esc: cancel";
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
            if (_open) _coop.Voice?.SetMicTest(false);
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
            _primaryRoot = null;
            _primaryBtn = null;
            _primaryText = null;
            _primaryNarrow = false;
            _hintText = null;
            _nameBtn = _avatarBtn = _walletBtn = _reconnectBtn = _warningsBtn = _namesBtn = null;
            _nameText = _avatarText = _walletText = _reconnectText = _warningsText = _namesText = null;
            _audioRows = null;
            _soundOcclusionBtn = null;
            _soundOcclusionText = null;
            _voiceDeviceBtn = null;
            _voiceDeviceText = null;
            _voiceRows = null;
            _voiceModeBtn = null;
            _voiceModeText = null;
            _voiceNoiseBtn = null;
            _voiceNoiseText = null;
            _voiceWavesBtn = null;
            _voiceWavesText = null;
            _controlsRows = null;
            _controlsPrevObj = null;
            _controlsPrevBtn = null;
            _controlsPrevText = null;
            _controlsNextObj = null;
            _controlsNextBtn = null;
            _controlsNextText = null;
            _controlsPage = 0;
            _labelsBuf = null;
            _conflictsBuf = null;
            _menu = null;
        }
    }
}
