using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed class CoopKeybindEntry
    {
        public readonly string Id;
        public readonly string Label;
        public readonly ConfigEntry<KeyCode> Config;
        public readonly KeyCode DefaultKey;
        public readonly bool AllowNone;

        public CoopKeybindEntry(string id, string label, ConfigEntry<KeyCode> config, KeyCode defaultKey, bool allowNone)
        {
            Id = id;
            Label = label;
            Config = config;
            DefaultKey = defaultKey;
            AllowNone = allowNone;
        }
    }

    internal static class CoopKeybinds
    {
        private static CoopKeybindEntry[] _entries;
        private static string[] _entryLabels;
        private static int[] _entryKeys;

        private static KeyCode[] _bindableKeyCodes;
        private static InputName[] _vanillaInputs;
        private static string[] _vanillaLabels;
        private static int[] _vanillaPrimary;
        private static int[] _vanillaSecondary;

        private static readonly KeyCaptureState _capture = new KeyCaptureState();
        private static bool _internalWrite;

        public static event Action Changed;

        public static CoopKeybindEntry[] Entries
        {
            get
            {
                EnsureInitialized();
                return _entries;
            }
        }

        public static bool IsListening => _capture.IsListening;
        public static int ActiveIndex => _capture.ActiveIndex;
        public static KeyCaptureSource ActiveSource => _capture.Source;
        internal static bool IsCaptureSuppressingAt(int frameCount) => _capture.ShouldSuppress(frameCount);
        internal static bool IsCaptureSuppressing => _capture.ShouldSuppress(Time.frameCount);
        public static bool SuppressGameplayInput => IsCaptureSuppressing || ModApi.ModApiRuntime.AnyModSuppressingGameplayInput(Time.frameCount);
        public static int LastChangedIndex { get; private set; } = -1;
        public static int Revision { get; private set; }

        public static bool SuppressFor(KeyCaptureSource source)
            => _capture.ShouldSuppressFor(Time.frameCount, source);

        private static void EnsureInitialized()
        {
            if (_entries != null) return;

            var cfg = Plugin.Cfg;
            _entries = new[]
            {
                new CoopKeybindEntry("menu", "Co-op menu", cfg.MenuKey, KeyCode.F8, allowNone: false),
                new CoopKeybindEntry("emote", "Gesture wheel", cfg.EmoteKey, KeyCode.G, allowNone: true),
                new CoopKeybindEntry("give", "Offer / take money", cfg.GiveKey, KeyCode.H, allowNone: true),
                new CoopKeybindEntry("dice_view", "Dice close-up", cfg.DiceViewKey, KeyCode.T, allowNone: true),
                new CoopKeybindEntry("sit", "Sit / stand", cfg.SitKey, KeyCode.None, allowNone: true),
                new CoopKeybindEntry("lean", "Lean / stand", cfg.LeanKey, KeyCode.None, allowNone: true),
                new CoopKeybindEntry("voice_ptt", "Push-to-talk", cfg.PushToTalkKey, KeyCode.V, allowNone: true),
                new CoopKeybindEntry("voice_shout", "Shout voice", cfg.VoiceShoutKey, KeyCode.None, allowNone: true),
            };
            _entryLabels = new string[_entries.Length];
            _entryKeys = new int[_entries.Length];
            for (int i = 0; i < _entries.Length; i++)
            {
                _entryLabels[i] = _entries[i].Label;
                _entries[i].Config.SettingChanged += OnExternalSettingChanged;
            }

            KeyCode[] allCodes = (KeyCode[])Enum.GetValues(typeof(KeyCode));
            var bindable = new List<KeyCode>(allCodes.Length);
            var seenCodes = new HashSet<int>();
            for (int i = 0; i < allCodes.Length; i++)
            {
                int raw = (int)allCodes[i];
                if (!seenCodes.Add(raw) || raw == CoopKeybindLogic.KeyEscape) continue;
                if (CoopKeybindLogic.ClassifyInput(raw, allowNone: true).Kind != KeyCaptureKind.Ignore)
                    bindable.Add(allCodes[i]);
            }
            _bindableKeyCodes = bindable.ToArray();

            _vanillaInputs = (InputName[])Enum.GetValues(typeof(InputName));
            _vanillaLabels = new string[_vanillaInputs.Length];
            _vanillaPrimary = new int[_vanillaInputs.Length];
            _vanillaSecondary = new int[_vanillaInputs.Length];
            for (int i = 0; i < _vanillaInputs.Length; i++)
                _vanillaLabels[i] = VanillaLabel(_vanillaInputs[i]);
        }

        private static string VanillaLabel(InputName input)
        {
            switch (input)
            {
                case InputName.MoveUp: return "Move up";
                case InputName.MoveDown: return "Move down";
                case InputName.MoveLeft: return "Move left";
                case InputName.MoveRight: return "Move right";
                case InputName.Jump: return "Jump";
                case InputName.Run: return "Run";
                case InputName.Walk: return "Walk";
                case InputName.Crouch: return "Crouch";
                case InputName.PickUp: return "Pick up";
                case InputName.Activate: return "Activate";
                case InputName.Throw: return "Throw";
                case InputName.RotateH: return "Rotate H";
                case InputName.RotateV: return "Rotate V";
                case InputName.ScrollUp: return "Scroll up";
                case InputName.ScrollDown: return "Scroll down";
                case InputName.Inventory: return "Inventory";
                case InputName.CameraMode: return "Camera";
                case InputName.Hint: return "Hint";
                case InputName.Custom1: return "Custom 1";
                case InputName.Custom2: return "Custom 2";
                case InputName.Custom3: return "Custom 3";
                default: return input.ToString();
            }
        }

        public static void BeginCapture(int index, KeyCaptureSource source)
        {
            EnsureInitialized();
            if (index < 0 || index >= _entries.Length) return;
            _capture.Begin(index, source, Time.frameCount);
            LastChangedIndex = index;
            Revision++;
            if (source == KeyCaptureSource.CoopWindow) PlayClick(1.25f);
            NotifyChanged();
        }

        public static bool CancelCapture(KeyCaptureSource onlySource = KeyCaptureSource.None, bool playSound = true)
        {
            if (!_capture.Cancel(Time.frameCount, onlySource)) return false;
            Revision++;
            if (playSound) PlayBack();
            NotifyChanged();
            return true;
        }

        public static void ClearKey(int index)
        {
            EnsureInitialized();
            if (index < 0 || index >= _entries.Length) return;
            var entry = _entries[index];
            if (!entry.AllowNone) return;
            _capture.Cancel(Time.frameCount);
            WriteEntry(entry, KeyCode.None);
            LastChangedIndex = index;
            Revision++;
            PlayBack();
            NotifyChanged();
        }

        public static void ResetAllToDefaults(bool playSound = true)
        {
            EnsureInitialized();
            _capture.Cancel(Time.frameCount);
            try
            {
                _internalWrite = true;
                for (int i = 0; i < _entries.Length; i++)
                    _entries[i].Config.Value = _entries[i].DefaultKey;
            }
            finally
            {
                _internalWrite = false;
            }
            LastChangedIndex = -1;
            Revision++;
            if (playSound) PlayClick(1.4f);
            NotifyChanged();
        }

        public static string FormatKey(KeyCode key)
            => CoopKeybindLogic.FormatKey((int)key, key.ToString());

        public static void FillConflicts(string[] labels, string[] conflicts)
        {
            EnsureInitialized();
            for (int i = 0; i < _entries.Length; i++)
                _entryKeys[i] = (int)_entries[i].Config.Value;
            RefreshVanillaCache();

            int count = _entries.Length;
            if (labels != null) count = Math.Min(count, labels.Length);
            if (conflicts != null) count = Math.Min(count, conflicts.Length);
            for (int i = 0; i < count; i++)
            {
                if (labels != null) labels[i] = FormatKey(_entries[i].Config.Value);
                if (conflicts != null)
                {
                    conflicts[i] = CoopKeybindLogic.FindConflict(
                        i,
                        _entryKeys[i],
                        _entryLabels,
                        _entryKeys,
                        _vanillaLabels,
                        _vanillaPrimary,
                        _vanillaSecondary);
                }
            }
        }

        public static string FindConflict(int entryIndex)
        {
            EnsureInitialized();
            if (entryIndex < 0 || entryIndex >= _entries.Length) return "";

            for (int i = 0; i < _entries.Length; i++)
                _entryKeys[i] = (int)_entries[i].Config.Value;
            RefreshVanillaCache();

            return CoopKeybindLogic.FindConflict(
                entryIndex,
                _entryKeys[entryIndex],
                _entryLabels,
                _entryKeys,
                _vanillaLabels,
                _vanillaPrimary,
                _vanillaSecondary);
        }

        private static void RefreshVanillaCache()
        {
            for (int j = 0; j < _vanillaInputs.Length; j++)
            {
                try
                {
                    _vanillaPrimary[j] = (int)GameInput.GetKeyCode(_vanillaInputs[j], input2: false, controller: false);
                    _vanillaSecondary[j] = (int)GameInput.GetKeyCode(_vanillaInputs[j], input2: true, controller: false);
                }
                catch
                {
                    _vanillaPrimary[j] = 0;
                    _vanillaSecondary[j] = 0;
                }
            }
        }

        public static void Tick()
        {
            if (!_capture.IsListening) return;
            EnsureInitialized();
            int frame = Time.frameCount;
            if (frame <= _capture.StartedFrame || !Input.anyKeyDown) return;

            int active = _capture.ActiveIndex;
            if (active < 0 || active >= _entries.Length)
            {
                _capture.Reset();
                return;
            }
            bool allowNone = _entries[active].AllowNone;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (_capture.TryProcess(frame, (int)KeyCode.Escape, allowNone, out _, out _))
                {
                    Revision++;
                    PlayBack();
                    NotifyChanged();
                }
                return;
            }

            bool altGr = Input.GetKeyDown(KeyCode.RightAlt) || Input.GetKeyDown(KeyCode.AltGr);
            for (int i = 0; i < _bindableKeyCodes.Length; i++)
            {
                KeyCode code = _bindableKeyCodes[i];
                if (CoopKeybindLogic.IsSynthesizedLeftControl((int)code, altGr)) continue;
                if (!Input.GetKeyDown(code)) continue;
                if (_capture.TryProcess(frame, (int)code, allowNone, out int index, out KeyCaptureResult res))
                {
                    WriteEntry(_entries[index], res.Kind == KeyCaptureKind.Clear ? KeyCode.None : (KeyCode)res.KeyCode);
                    LastChangedIndex = index;
                    Revision++;
                    if (res.Kind == KeyCaptureKind.Clear) PlayBack();
                    else PlayClick(1.4f);
                    NotifyChanged();
                    return;
                }
            }
        }

        private static void WriteEntry(CoopKeybindEntry entry, KeyCode value)
        {
            try
            {
                _internalWrite = true;
                entry.Config.Value = value;
            }
            finally
            {
                _internalWrite = false;
            }
        }

        private static void OnExternalSettingChanged(object sender, EventArgs e)
        {
            if (_internalWrite) return;
            Revision++;
            NotifyChanged();
        }

        private static void NotifyChanged()
        {
            var handler = Changed;
            if (handler == null) return;
            foreach (Action listener in handler.GetInvocationList())
            {
                try { listener(); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[Keybinds] Listener error: " + e.Message); }
            }
        }

        private static void PlayClick(float pitch)
        {
            try { UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, pitch); }
            catch { }
        }

        private static void PlayBack()
        {
            try { UISoundPlayer.instance?.PlayUISound(UISounds.buttonBack, 1f, 1.1f); }
            catch { }
        }
    }
}
