using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed class CoopKeybindEntry
    {
        public readonly string Id;
        public readonly string Label;
        public readonly string ModGuid;
        public readonly string ModDisplayName;
        public readonly ConfigEntry<KeyCode> Config;
        public readonly KeyCode DefaultKey;
        public readonly bool AllowNone;

        private readonly Func<KeyCode> _getter;
        private readonly Action<KeyCode> _setter;

        public bool IsModEntry => !string.IsNullOrEmpty(ModGuid);

        public CoopKeybindEntry(string id, string label, ConfigEntry<KeyCode> config, KeyCode defaultKey, bool allowNone)
        {
            Id = id;
            Label = label;
            ModGuid = null;
            ModDisplayName = "";
            Config = config;
            DefaultKey = defaultKey;
            AllowNone = allowNone;
        }

        public CoopKeybindEntry(
            string modGuid,
            string modDisplayName,
            string id,
            string label,
            KeyCode defaultKey,
            bool allowNone,
            Func<KeyCode> getter,
            Action<KeyCode> setter)
        {
            Id = id;
            Label = label;
            ModGuid = modGuid;
            ModDisplayName = modDisplayName ?? "";
            Config = null;
            DefaultKey = defaultKey;
            AllowNone = allowNone;
            _getter = getter;
            _setter = setter;
        }

        public KeyCode GetValue()
        {
            if (Config != null)
                return Config.Value;
            if (_getter == null)
                return KeyCode.None;
            try
            {
                return _getter();
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Keybinds] Mod getter failed for " + ModGuid + "/" + Id + ": " + e.Message);
                return KeyCode.None;
            }
        }

        public void SetValue(KeyCode value)
        {
            if (Config != null)
            {
                Config.Value = value;
                return;
            }
            if (_setter == null)
                return;
            try
            {
                _setter(value);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Keybinds] Mod setter failed for " + ModGuid + "/" + Id + ": " + e.Message);
            }
        }
    }

    internal static class CoopKeybinds
    {
        private static readonly object ModSync = new object();
        private static readonly List<CoopKeybindEntry> ModEntries = new List<CoopKeybindEntry>();

        private static CoopKeybindEntry[] _builtInEntries;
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

        public static int BuiltInCount
        {
            get
            {
                EnsureInitialized();
                return _builtInEntries != null ? _builtInEntries.Length : 0;
            }
        }

        public static int ModCount
        {
            get
            {
                EnsureInitialized();
                int total = _entries != null ? _entries.Length : 0;
                int builtIn = _builtInEntries != null ? _builtInEntries.Length : 0;
                return Math.Max(0, total - builtIn);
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
            if (_bindableKeyCodes == null)
            {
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

            bool builtInAdded = false;
            if (_builtInEntries == null && Plugin.Cfg != null)
            {
                var cfg = Plugin.Cfg;
                _builtInEntries = new[]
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
                for (int i = 0; i < _builtInEntries.Length; i++)
                    _builtInEntries[i].Config.SettingChanged += OnExternalSettingChanged;
                builtInAdded = true;
            }

            if (_entries == null || builtInAdded)
                RebuildEntriesSnapshot();
        }

        private static void RebuildEntriesSnapshot()
        {
            lock (ModSync)
            {
                int builtInLen = _builtInEntries != null ? _builtInEntries.Length : 0;
                int modLen = ModEntries.Count;
                int total = builtInLen + modLen;

                var merged = new CoopKeybindEntry[total];
                var labels = new string[total];
                var keys = new int[total];

                for (int i = 0; i < builtInLen; i++)
                {
                    merged[i] = _builtInEntries[i];
                    labels[i] = _builtInEntries[i].Label;
                }
                for (int i = 0; i < modLen; i++)
                {
                    int idx = builtInLen + i;
                    merged[idx] = ModEntries[i];
                    labels[idx] = ModEntries[i].Label;
                }

                _entries = merged;
                _entryLabels = labels;
                _entryKeys = keys;
            }
        }

        internal static bool RegisterModKeybind(
            string modGuid,
            string modDisplayName,
            string keybindId,
            string label,
            KeyCode defaultKey,
            bool allowNone,
            Func<KeyCode> getter,
            Action<KeyCode> setter)
        {
            if (string.IsNullOrWhiteSpace(modGuid) || getter == null || setter == null)
                return false;

            string normGuid = modGuid.Trim();
            string normId = (keybindId ?? "").Trim();
            if (normId.Length == 0 || normId.Length > 48)
                return false;

            string cleanLabel = CoopKeybindLogic.SanitizeModKeybindLabel(label);
            if (cleanLabel.Length == 0)
                return false;

            string cleanModName = CoopKeybindLogic.SanitizeModKeybindLabel(string.IsNullOrWhiteSpace(modDisplayName) ? normGuid : modDisplayName);
            if (cleanModName.Length == 0)
                cleanModName = normGuid;

            var entry = new CoopKeybindEntry(normGuid, cleanModName, normId, cleanLabel, defaultKey, allowNone, getter, setter);

            EnsureInitialized();
            lock (ModSync)
            {
                int existingIdx = -1;
                int countForMod = 0;
                for (int i = 0; i < ModEntries.Count; i++)
                {
                    if (string.Equals(ModEntries[i].ModGuid, normGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        countForMod++;
                        if (string.Equals(ModEntries[i].Id, normId, StringComparison.OrdinalIgnoreCase))
                            existingIdx = i;
                    }
                }

                if (existingIdx >= 0)
                {
                    ModEntries[existingIdx] = entry;
                }
                else
                {
                    if (countForMod >= CoopKeybindLogic.MaxModKeybindsPerMod ||
                        ModEntries.Count >= CoopKeybindLogic.MaxModKeybindsTotal)
                        return false;
                    ModEntries.Add(entry);
                }
            }

            RebuildEntriesSnapshot();
            Revision++;
            NotifyChanged();
            return true;
        }

        internal static bool UnregisterModKeybind(string modGuid, string keybindId)
        {
            if (string.IsNullOrWhiteSpace(modGuid) || string.IsNullOrWhiteSpace(keybindId))
                return false;

            string normGuid = modGuid.Trim();
            string normId = keybindId.Trim();
            bool removed = false;

            lock (ModSync)
            {
                for (int i = ModEntries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(ModEntries[i].ModGuid, normGuid, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(ModEntries[i].Id, normId, StringComparison.OrdinalIgnoreCase))
                    {
                        ModEntries.RemoveAt(i);
                        removed = true;
                        break;
                    }
                }
            }

            if (!removed)
                return false;

            if (_capture.IsListening)
                _capture.Reset();
            LastChangedIndex = -1;
            RebuildEntriesSnapshot();
            Revision++;
            NotifyChanged();
            return true;
        }

        internal static int UnregisterAllModKeybinds(string modGuid)
        {
            if (string.IsNullOrWhiteSpace(modGuid))
                return 0;

            string normGuid = modGuid.Trim();
            int removed = 0;
            lock (ModSync)
            {
                for (int i = ModEntries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(ModEntries[i].ModGuid, normGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        ModEntries.RemoveAt(i);
                        removed++;
                    }
                }
            }

            if (removed == 0)
                return 0;

            if (_capture.IsListening)
                _capture.Reset();
            LastChangedIndex = -1;
            RebuildEntriesSnapshot();
            Revision++;
            NotifyChanged();
            return removed;
        }

        internal static void NotifyExternalChanged()
        {
            if (_internalWrite) return;
            Revision++;
            NotifyChanged();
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
            if (!_capture.Cancel(SafeFrameCount(), onlySource)) return false;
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
            _capture.Cancel(SafeFrameCount());
            WriteEntry(entry, KeyCode.None);
            LastChangedIndex = index;
            Revision++;
            PlayBack();
            NotifyChanged();
        }

        public static void ResetBuiltInToDefaults(bool playSound = true)
        {
            ResetRangeToDefaults(0, BuiltInCount, playSound);
        }

        public static void ResetModToDefaults(bool playSound = true)
        {
            int start = BuiltInCount;
            int total = Entries.Length;
            ResetRangeToDefaults(start, Math.Max(0, total - start), playSound);
        }

        public static void ResetAllToDefaults(bool playSound = true)
        {
            ResetRangeToDefaults(0, Entries.Length, playSound);
        }

        private static void ResetRangeToDefaults(int start, int count, bool playSound)
        {
            EnsureInitialized();
            if (count <= 0 || start < 0 || start >= _entries.Length) return;
            int end = Math.Min(_entries.Length, start + count);
            _capture.Cancel(SafeFrameCount());
            try
            {
                _internalWrite = true;
                for (int i = start; i < end; i++)
                    _entries[i].SetValue(_entries[i].DefaultKey);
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
            CoopKeybindEntry[] snapshot = _entries;
            string[] entryLabels = _entryLabels;
            int[] entryKeys = _entryKeys;

            for (int i = 0; i < snapshot.Length; i++)
                entryKeys[i] = (int)snapshot[i].GetValue();
            RefreshVanillaCache();

            int count = snapshot.Length;
            if (labels != null) count = Math.Min(count, labels.Length);
            if (conflicts != null) count = Math.Min(count, conflicts.Length);
            for (int i = 0; i < count; i++)
            {
                if (labels != null) labels[i] = FormatKey((KeyCode)entryKeys[i]);
                if (conflicts != null)
                {
                    conflicts[i] = CoopKeybindLogic.FindConflict(
                        i,
                        entryKeys[i],
                        entryLabels,
                        entryKeys,
                        _vanillaLabels,
                        _vanillaPrimary,
                        _vanillaSecondary);
                }
            }
        }

        public static string FindConflict(int entryIndex)
        {
            EnsureInitialized();
            CoopKeybindEntry[] snapshot = _entries;
            if (entryIndex < 0 || entryIndex >= snapshot.Length) return "";

            for (int i = 0; i < snapshot.Length; i++)
                _entryKeys[i] = (int)snapshot[i].GetValue();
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
                entry.SetValue(value);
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

        private static int SafeFrameCount()
        {
            try { return ReadUnityFrameCount(); }
            catch { return 0; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadUnityFrameCount() => Time.frameCount;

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
