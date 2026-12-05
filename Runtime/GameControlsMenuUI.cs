using System;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>Keybind button placed inside the native 3D Co-op Controls settings sub-page.</summary>
    internal sealed class CoopKeybindButton : GoPointerButton
    {
        internal Action Pressed;
        internal Action Disabled;

        public override void OnActivate()
        {
            if (CoopBehaviour.Instance?.CoopMenuOpen == true) return;
            Action pressed = Pressed;
            if (pressed != null) PatchGuard.Run(pressed, e => Plugin.Logger?.LogWarning("[GameControls] " + e));
        }

        private void OnDisable()
        {
            Disabled?.Invoke();
        }
    }

    /// <summary>
    /// Native 3D sub-page under Sailwind's Settings -> Controls panel for rebinding co-op keys.
    /// Isolated with its own failure limit so future UI layout changes never break the main Co-op page.
    /// </summary>
    internal sealed class GameControlsMenuUI
    {
        private const int MaxFailures = 3;
        private const float FrontZ = -0.10f;

        private StartMenu _menu;
        private GameObject _settingsUI;
        private GameObject _entryButton;
        private GameObject _panel;
        private TextMesh _hintText;
        private TextMesh[] _buttonTexts;
        private string[] _labelsBuf;
        private string[] _conflictsBuf;
        private Color _baseButtonColor = Color.white;
        private Color _baseHintColor = Color.black;

        private bool _open;
        private bool _openedInWorld;
        private bool _openedViaMenuPause;
        private bool _broken;
        private bool _layoutWarned;
        private int _failures;

        internal bool Open => _open && _panel != null && _panel.activeSelf;

        internal void Bind(StartMenu menu, GameObject kit, GameObject settingsUI, GameObject recoveryUI, GameObject rowSource)
        {
            if (_broken || menu == null || kit == null || settingsUI == null || recoveryUI == null || rowSource == null) return;

            try
            {
                _menu = menu;
                _settingsUI = settingsUI;
                Transform controlsRoot = FindControlsRoot(settingsUI, out GameObject controlsSet);
                GPButtonResetKeybindings resetButton = controlsSet != null
                    ? controlsSet.GetComponentInChildren<GPButtonResetKeybindings>(true)
                    : null;
                if (controlsRoot == null || controlsSet == null || resetButton == null ||
                    recoveryUI.transform.Find("button recover") == null ||
                    recoveryUI.transform.Find("button back") == null ||
                    recoveryUI.transform.Find("text") == null ||
                    recoveryUI.transform.Find("bg (1)") == null)
                {
                    if (!_layoutWarned)
                    {
                        _layoutWarned = true;
                        Plugin.Logger?.LogWarning("[GameControls] Controls panel layout differs from expected; use " +
                            CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) + " -> Settings -> Controls to rebind keys");
                    }
                    return;
                }

                BuildEntryButton(kit.transform, controlsRoot, resetButton.gameObject);
                BuildPanel(menu.transform, kit.transform, recoveryUI, rowSource);
                CoopKeybinds.Changed -= OnKeybindsChanged;
                CoopKeybinds.Changed += OnKeybindsChanged;
                RefreshLabels();
                Plugin.Logger?.LogInfo("[GameControls] Co-op Controls sub-page attached to Settings -> Controls");
            }
            catch (Exception e)
            {
                FailBuild(e);
            }
        }

        private static Transform FindControlsRoot(GameObject settingsUI, out GameObject controlsSet)
        {
            controlsSet = null;
            foreach (GPButtonControlToggle toggle in settingsUI.GetComponentsInChildren<GPButtonControlToggle>(true))
            {
                if (toggle == null || toggle.type != ControlToggleType.controlsMenu || toggle.controlsMenuToEnable == null)
                    continue;
                if (toggle.controlsMenuToEnable.GetComponentInChildren<GPButtonKeybinding>(true) == null)
                    continue;
                controlsSet = toggle.controlsMenuToEnable;
                return controlsSet.transform.parent;
            }
            return null;
        }

        private void BuildEntryButton(Transform kit, Transform controlsRoot, GameObject resetSource)
        {
            GameObject copy = UnityEngine.Object.Instantiate(resetSource, kit);
            copy.name = "button coop controls";
            copy.SetActive(true);
            StripVanillaButtonComponents(copy);
            CoopMenuButton entryBtn = copy.AddComponent<CoopMenuButton>();
            if (entryBtn == null)
                throw new InvalidOperationException("Failed to attach CoopMenuButton to " + copy.name);
            entryBtn.Pressed = OpenPage;

            TextMesh text = copy.GetComponentInChildren<TextMesh>(true);
            if (text != null)
            {
                text.text = "Co-op Controls";
                text.anchor = TextAnchor.MiddleCenter;
                text.alignment = TextAlignment.Center;
                text.transform.localScale = new Vector3(0.0122f, 0.080f, 0.02f);
            }

            copy.transform.SetParent(controlsRoot, false);
            copy.transform.localPosition = new Vector3(-0.048f, -0.345f, 0.04f);
            copy.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            copy.transform.localScale = new Vector3(0.181f, 0.020f, 0.125f);
            _entryButton = copy;
        }

        private void BuildPanel(Transform menuRoot, Transform kit, GameObject recoveryUI, GameObject rowSource)
        {
            GameObject page = UnityEngine.Object.Instantiate(recoveryUI, kit);
            page.name = "coop controls UI";
            Transform pageT = page.transform;

            GameObject resetObj = pageT.Find("button recover").gameObject;
            SwapToButton<CoopMenuButton>(resetObj, b => b.Pressed = () => CoopKeybinds.ResetAllToDefaults(playSound: false));
            SetButtonText(resetObj, "Reset Co-op Keys");
            ArrangeButton<CoopMenuButton>(resetObj.transform, 0f, -0.53f, 1.05f, 0.21f, 0.0115f);

            GameObject backObj = pageT.Find("button back").gameObject;
            SwapToButton<CoopMenuButton>(backObj, b => b.Pressed = Back);
            backObj.transform.localPosition = new Vector3(-0.005f, -0.82f, FrontZ);

            TextMesh title = pageT.Find("bg (1)").GetComponentInChildren<TextMesh>(true);
            if (title != null) title.text = "Co-op Controls";

            _hintText = pageT.Find("text").GetComponent<TextMesh>();
            _baseHintColor = _hintText.color;
            _hintText.anchor = TextAnchor.UpperCenter;
            _hintText.alignment = TextAlignment.Center;
            _hintText.transform.localPosition = new Vector3(0f, -0.22f, -0.02f);
            _hintText.transform.localScale = Vector3.one * 0.0092f;

            CoopKeybindEntry[] entries = CoopKeybinds.Entries;
            _buttonTexts = new TextMesh[entries.Length];
            float topY = 1.18f;
            float stepY = entries.Length > 6 ? 1.24f / Mathf.Max(1, entries.Length - 1) : 0.21f;

            for (int i = 0; i < entries.Length; i++)
            {
                int index = i;
                float y = topY - stepY * i;

                GameObject labelObj = UnityEngine.Object.Instantiate(_hintText.gameObject, pageT);
                labelObj.name = "label " + entries[i].Id;
                labelObj.transform.localPosition = new Vector3(-0.04f, y, -0.02f);
                labelObj.transform.localRotation = Quaternion.identity;
                labelObj.transform.localScale = Vector3.one * 0.0108f;
                TextMesh labelTm = labelObj.GetComponent<TextMesh>();
                labelTm.anchor = TextAnchor.MiddleRight;
                labelTm.alignment = TextAlignment.Right;
                labelTm.color = _baseHintColor;
                labelTm.text = entries[i].Label;

                GameObject keyBtn = UnityEngine.Object.Instantiate(rowSource, kit);
                keyBtn.name = "key " + entries[i].Id;
                keyBtn.SetActive(true);
                SwapToButton<CoopKeybindButton>(keyBtn, btn =>
                {
                    btn.Pressed = () =>
                    {
                        if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu &&
                            CoopKeybinds.ActiveIndex == index)
                        {
                            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
                            RefreshLabels();
                            return;
                        }
                        CoopKeybinds.BeginCapture(index, KeyCaptureSource.GameMenu);
                    };
                    btn.Disabled = OnButtonDisabled;
                });

                TextMesh btnTm = keyBtn.GetComponentInChildren<TextMesh>(true);
                if (btnTm != null)
                {
                    if (i == 0) _baseButtonColor = btnTm.color;
                    btnTm.anchor = TextAnchor.MiddleCenter;
                    btnTm.alignment = TextAlignment.Center;
                }
                _buttonTexts[i] = btnTm;

                keyBtn.transform.SetParent(pageT, false);
                keyBtn.transform.localRotation = Quaternion.identity;
                keyBtn.transform.localScale = Vector3.one;
                ArrangeButton<CoopKeybindButton>(keyBtn.transform, 0.38f, y, 0.70f, 0.165f, 0.0095f);
            }

            pageT.SetParent(menuRoot, false);
            page.SetActive(false);
            _panel = page;
        }

        private static void StripVanillaButtonComponents(GameObject root)
        {
            foreach (MonoBehaviour mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string typeName = mb.GetType().Name;
                if (mb is GoPointerButton || typeName == "Outline")
                    UnityEngine.Object.DestroyImmediate(mb);
            }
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

        private static void SetButtonText(GameObject button, string label)
        {
            TextMesh tm = button.GetComponentInChildren<TextMesh>(true);
            if (tm != null) tm.text = label;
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

        internal void OpenPage()
        {
            if (_broken || _panel == null) return;
            if (!GameState.playing && GameMenuUI.IsMenuAnimating(_menu)) return;
            try
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.CoopWindow, playSound: false);
                _openedInWorld = GameState.playing && !GameState.currentlyLoading;
                _openedViaMenuPause = _openedInWorld && _menu != null && GameMenuPause.HasOpenWorldMenu(_menu);
                if (_settingsUI != null) _settingsUI.SetActive(false);
                _panel.SetActive(true);
                _open = true;
                RefreshLabels();
                if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
            }
            catch (Exception e)
            {
                FailRuntime(e);
            }
        }

        internal void ClosePage(bool returnToSettings)
        {
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            _open = false;
            _openedViaMenuPause = false;
            if (_panel != null) _panel.SetActive(false);
            if (returnToSettings && _settingsUI != null) _settingsUI.SetActive(true);
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        internal void Back()
        {
            if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu)
            {
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: true);
                RefreshLabels();
                return;
            }
            UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f);
            ClosePage(returnToSettings: true);
        }

        internal void Tick()
        {
            if (_broken || !_open) return;
            try
            {
                bool inWorld = GameState.playing && !GameState.currentlyLoading;
                if (_openedInWorld && (!inWorld || !GameState.inCursorMenu ||
                    (_openedViaMenuPause && !GameMenuPause.HasOpenWorldMenu(_menu))))
                {
                    ClosePage(returnToSettings: false);
                    return;
                }
                if (!_openedInWorld && (inWorld || GameState.currentlyLoading))
                {
                    ClosePage(returnToSettings: false);
                    return;
                }
                if (!_openedInWorld && CoopBehaviour.Instance?.CoopMenuOpen != true &&
                    !CoopKeybinds.SuppressGameplayInput && Input.GetKeyDown(KeyCode.Escape))
                    Back();
            }
            catch (Exception e)
            {
                FailRuntime(e);
            }
        }

        internal void RefreshLabels()
        {
            if (_panel == null || _buttonTexts == null) return;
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
            Color listenColor = new Color(0.12f, 0.42f, 0.85f);
            Color warnColor = new Color(0.72f, 0.36f, 0f);

            for (int i = 0; i < entries.Length && i < _buttonTexts.Length; i++)
            {
                TextMesh tm = _buttonTexts[i];
                if (tm == null) continue;
                if (active == i)
                {
                    tm.text = "(press key)";
                    tm.color = listenColor;
                    continue;
                }

                string conflict = _conflictsBuf[i] ?? "";
                tm.text = _labelsBuf[i];
                tm.color = conflict.Length > 0 ? warnColor : _baseButtonColor;
                if (conflict.Length > 0 && (conflictIdx < 0 || i == CoopKeybinds.LastChangedIndex))
                {
                    conflictIdx = i;
                    conflictMsg = conflict;
                }
            }

            if (_hintText != null)
            {
                if (active >= 0 && active < entries.Length)
                {
                    _hintText.color = listenColor;
                    _hintText.text = "Press a key for " + entries[active].Label +
                        (entries[active].AllowNone ? "\nBackspace/Del: clear   |   Esc: cancel" : "\nEsc: cancel");
                }
                else if (conflictIdx >= 0)
                {
                    _hintText.color = warnColor;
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

        private void OnKeybindsChanged()
        {
            if (_panel != null) RefreshLabels();
        }

        private void OnButtonDisabled()
        {
            if (CoopKeybinds.IsListening && CoopKeybinds.ActiveSource == KeyCaptureSource.GameMenu)
                CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
        }

        private void FailBuild(Exception error)
        {
            Plugin.Logger?.LogError("[GameControls] " + error);
            _failures++;
            Destroy();
            if (_failures >= MaxFailures)
            {
                _broken = true;
                Plugin.Logger?.LogWarning("[GameControls] Native Co-op Controls page disabled after " + _failures +
                    " failures; keybinds can still be changed in " + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) +
                    " -> Settings -> Controls");
            }
        }

        private void FailRuntime(Exception error)
        {
            Plugin.Logger?.LogError("[GameControls] " + error);
            _failures++;
            if (_failures >= MaxFailures)
            {
                _broken = true;
                Destroy();
                Plugin.Logger?.LogWarning("[GameControls] Native Co-op Controls page disabled after " + _failures +
                    " failures; keybinds can still be changed in " + CoopKeybinds.FormatKey(Plugin.Cfg.MenuKey.Value) +
                    " -> Settings -> Controls");
                return;
            }
            try { ClosePage(returnToSettings: true); }
            catch
            {
                _broken = true;
                Destroy();
            }
        }

        internal void Destroy()
        {
            bool wasOpen = _open;
            GameObject settings = _settingsUI;
            CoopKeybinds.Changed -= OnKeybindsChanged;
            CoopKeybinds.CancelCapture(KeyCaptureSource.GameMenu, playSound: false);
            _open = false;
            _openedInWorld = false;
            _openedViaMenuPause = false;
            if (wasOpen && settings != null)
            {
                try
                {
                    settings.SetActive(true);
                    if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
                }
                catch { }
            }
            try
            {
                if (_entryButton != null) UnityEngine.Object.Destroy(_entryButton);
                if (_panel != null) UnityEngine.Object.Destroy(_panel);
            }
            catch { }
            _entryButton = null;
            _panel = null;
            _hintText = null;
            _buttonTexts = null;
            _labelsBuf = null;
            _conflictsBuf = null;
            _settingsUI = null;
            _menu = null;
        }
    }
}
