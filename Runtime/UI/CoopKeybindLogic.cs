using System;

namespace SailwindCoop.Runtime
{
    public enum KeyCaptureKind
    {
        Ignore = 0,
        Cancel = 1,
        Clear = 2,
        Bind = 3,
    }

    public enum KeyCaptureSource
    {
        None = 0,
        GameMenu = 1,
        CoopWindow = 2,
    }

    public readonly struct KeyCaptureResult
    {
        public readonly KeyCaptureKind Kind;
        public readonly int KeyCode;

        public KeyCaptureResult(KeyCaptureKind kind, int keyCode)
        {
            Kind = kind;
            KeyCode = keyCode;
        }
    }

    /// <summary>
    /// Pure keybind classification, formatting, conflict detection and capture state machine.
    /// Kept free of UnityEngine/BepInEx references so Tools/RuntimeSmoke runs it directly.
    /// </summary>
    public static class CoopKeybindLogic
    {
        public const int KeyNone = 0;
        public const int KeyBackspace = 8;
        public const int KeyTab = 9;
        public const int KeyReturn = 13;
        public const int KeyEscape = 27;
        public const int KeySpace = 32;
        public const int KeyQuote = 39;
        public const int KeyComma = 44;
        public const int KeyMinus = 45;
        public const int KeyPeriod = 46;
        public const int KeySlash = 47;
        public const int KeyAlpha0 = 48;
        public const int KeyAlpha9 = 57;
        public const int KeySemicolon = 59;
        public const int KeyEquals = 61;
        public const int KeyLeftBracket = 91;
        public const int KeyBackslash = 92;
        public const int KeyRightBracket = 93;
        public const int KeyBackQuote = 96;
        public const int KeyDelete = 127;
        public const int KeyKeypad0 = 256;
        public const int KeyKeypad9 = 265;
        public const int KeyKeypadPeriod = 266;
        public const int KeyKeypadDivide = 267;
        public const int KeyKeypadMultiply = 268;
        public const int KeyKeypadMinus = 269;
        public const int KeyKeypadPlus = 270;
        public const int KeyKeypadEnter = 271;
        public const int KeyKeypadEquals = 272;
        public const int KeyUpArrow = 273;
        public const int KeyDownArrow = 274;
        public const int KeyRightArrow = 275;
        public const int KeyLeftArrow = 276;
        public const int KeyPageUp = 280;
        public const int KeyPageDown = 281;
        public const int KeyF10 = 291;
        public const int KeyRightShift = 303;
        public const int KeyLeftShift = 304;
        public const int KeyRightControl = 305;
        public const int KeyLeftControl = 306;
        public const int KeyRightAlt = 307;
        public const int KeyLeftAlt = 308;
        public const int KeyRightCommand = 309;
        public const int KeyLeftCommand = 310;
        public const int KeyLeftWindows = 311;
        public const int KeyRightWindows = 312;
        public const int KeyAltGr = 313;
        public const int KeyMenu = 319;
        public const int KeyMouse0 = 323;
        public const int KeyMouse1 = 324;
        public const int KeyMouse2 = 325;
        public const int KeyMouse3 = 326;
        public const int KeyMouse6 = 329;
        public const int KeyJoystickFirst = 330;
        public const int KeyJoystickLast = 509;

        public static KeyCaptureResult ClassifyInput(int keyCode, bool allowNone)
        {
            if (keyCode == KeyEscape)
                return new KeyCaptureResult(KeyCaptureKind.Cancel, KeyNone);

            if (keyCode == KeyBackspace || keyCode == KeyDelete)
                return allowNone
                    ? new KeyCaptureResult(KeyCaptureKind.Clear, KeyNone)
                    : new KeyCaptureResult(KeyCaptureKind.Ignore, KeyNone);

            if (keyCode <= KeyNone ||
                keyCode == KeyMouse0 ||
                keyCode == KeyMouse1 ||
                keyCode == KeyRightCommand ||
                keyCode == KeyLeftCommand ||
                keyCode == KeyLeftWindows ||
                keyCode == KeyRightWindows ||
                keyCode == KeyMenu ||
                (keyCode >= KeyJoystickFirst && keyCode <= KeyJoystickLast))
                return new KeyCaptureResult(KeyCaptureKind.Ignore, KeyNone);

            return new KeyCaptureResult(KeyCaptureKind.Bind, keyCode);
        }

        public static string FormatKey(int keyCode, string fallbackName)
        {
            if (keyCode == KeyNone) return "---";
            if (keyCode >= KeyAlpha0 && keyCode <= KeyAlpha9)
                return ((char)('0' + (keyCode - KeyAlpha0))).ToString();
            if (keyCode >= KeyKeypad0 && keyCode <= KeyKeypad9)
                return "Num " + (keyCode - KeyKeypad0);
            if (keyCode == KeyMouse2) return "MMB";
            if (keyCode >= KeyMouse3 && keyCode <= KeyMouse6)
                return "Mouse " + (keyCode - KeyMouse0 + 1);

            switch (keyCode)
            {
                case KeyReturn: return "Enter";
                case KeySpace: return "Space";
                case KeyTab: return "Tab";
                case KeyQuote: return "'";
                case KeyComma: return ",";
                case KeyMinus: return "-";
                case KeyPeriod: return ".";
                case KeySlash: return "/";
                case KeySemicolon: return ";";
                case KeyEquals: return "=";
                case KeyLeftBracket: return "[";
                case KeyBackslash: return "\\";
                case KeyRightBracket: return "]";
                case KeyBackQuote: return "`";
                case KeyKeypadPeriod: return "Num .";
                case KeyKeypadDivide: return "Num /";
                case KeyKeypadMultiply: return "Num *";
                case KeyKeypadMinus: return "Num -";
                case KeyKeypadPlus: return "Num +";
                case KeyKeypadEnter: return "Num Enter";
                case KeyKeypadEquals: return "Num =";
                case KeyUpArrow: return "Up";
                case KeyDownArrow: return "Down";
                case KeyLeftArrow: return "Left";
                case KeyRightArrow: return "Right";
                case KeyPageUp: return "PgUp";
                case KeyPageDown: return "PgDn";
                case KeyLeftShift: return "L-Shift";
                case KeyRightShift: return "R-Shift";
                case KeyLeftControl: return "L-Ctrl";
                case KeyRightControl: return "R-Ctrl";
                case KeyLeftAlt: return "L-Alt";
                case KeyRightAlt: return "R-Alt";
                case KeyAltGr: return "AltGr";
                default:
                    return string.IsNullOrEmpty(fallbackName) ? keyCode.ToString() : fallbackName;
            }
        }

        public static string FindConflict(
            int entryIndex,
            int keyCode,
            string[] entryLabels,
            int[] entryKeys,
            string[] vanillaLabels,
            int[] vanillaPrimary,
            int[] vanillaSecondary)
        {
            if (keyCode == KeyNone) return "";

            if (entryKeys != null && entryLabels != null)
            {
                int count = Math.Min(entryKeys.Length, entryLabels.Length);
                for (int i = 0; i < count; i++)
                {
                    if (i != entryIndex && entryKeys[i] == keyCode)
                        return "Also: " + entryLabels[i];
                }
            }

            if (vanillaLabels != null)
            {
                for (int j = 0; j < vanillaLabels.Length; j++)
                {
                    int p = vanillaPrimary != null && j < vanillaPrimary.Length ? vanillaPrimary[j] : KeyNone;
                    int s = vanillaSecondary != null && j < vanillaSecondary.Length ? vanillaSecondary[j] : KeyNone;
                    if (p == keyCode || s == keyCode)
                        return "Also: " + vanillaLabels[j];
                }
            }

            if (keyCode == KeyF10)
                return "Also: Pause menu";

            return "";
        }

        public static bool IsSynthesizedLeftControl(int keyCode, bool rightAltOrAltGrDown)
            => keyCode == KeyLeftControl && rightAltOrAltGrDown;

        public const int ControlsPageSize = 8;
        public const int MaxModKeybindsPerMod = 16;
        public const int MaxModKeybindsTotal = 64;

        public static string SanitizeModKeybindLabel(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new System.Text.StringBuilder(Math.Min(raw.Length, 32));
            bool prevSpace = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsControl(c)) continue;
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length == 0 || prevSpace) continue;
                    sb.Append(' ');
                    prevSpace = true;
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
                if (sb.Length >= 32) break;
            }
            return sb.ToString().Trim();
        }

        public static int ComputeControlsPageCount(int builtInCount, int modCount)
        {
            int safeBuiltIn = Math.Max(0, builtInCount);
            int safeMod = Math.Max(0, modCount);
            int builtInPages = safeBuiltIn == 0 ? (safeMod > 0 ? 0 : 1) : (safeBuiltIn + ControlsPageSize - 1) / ControlsPageSize;
            int modPages = safeMod == 0 ? 0 : (safeMod + ControlsPageSize - 1) / ControlsPageSize;
            return Math.Max(1, builtInPages + modPages);
        }

        public static int GetControlsPageRange(
            int builtInCount,
            int modCount,
            int page,
            out int startIndex,
            out int count,
            out bool isModPage)
        {
            int safeBuiltIn = Math.Max(0, builtInCount);
            int safeMod = Math.Max(0, modCount);
            int builtInPages = safeBuiltIn == 0 ? (safeMod > 0 ? 0 : 1) : (safeBuiltIn + ControlsPageSize - 1) / ControlsPageSize;
            int totalPages = ComputeControlsPageCount(safeBuiltIn, safeMod);
            int clampedPage = page < 0 ? 0 : (page >= totalPages ? totalPages - 1 : page);

            if (clampedPage < builtInPages)
            {
                isModPage = false;
                startIndex = clampedPage * ControlsPageSize;
                count = Math.Min(ControlsPageSize, Math.Max(0, safeBuiltIn - startIndex));
            }
            else
            {
                isModPage = true;
                int modOffset = (clampedPage - builtInPages) * ControlsPageSize;
                startIndex = safeBuiltIn + modOffset;
                count = Math.Min(ControlsPageSize, Math.Max(0, safeMod - modOffset));
            }

            return clampedPage;
        }
    }

    public sealed class KeyCaptureState
    {
        public int ActiveIndex { get; private set; } = -1;
        public KeyCaptureSource Source { get; private set; } = KeyCaptureSource.None;
        public KeyCaptureSource LastSource { get; private set; } = KeyCaptureSource.None;
        public int StartedFrame { get; private set; } = -1;
        public int EndedFrame { get; private set; } = -1;

        public bool IsListening => ActiveIndex >= 0;

        public bool ShouldSuppress(int currentFrame) => ActiveIndex >= 0 || EndedFrame == currentFrame;

        public bool ShouldSuppressFor(int currentFrame, KeyCaptureSource source) =>
            (ActiveIndex >= 0 && Source == source) ||
            (EndedFrame == currentFrame && LastSource == source);

        public void Begin(int index, KeyCaptureSource source, int currentFrame)
        {
            ActiveIndex = index;
            Source = source;
            LastSource = source;
            StartedFrame = currentFrame;
        }

        public bool Cancel(int currentFrame, KeyCaptureSource onlySource = KeyCaptureSource.None)
        {
            if (ActiveIndex < 0) return false;
            if (onlySource != KeyCaptureSource.None && Source != onlySource) return false;
            ActiveIndex = -1;
            Source = KeyCaptureSource.None;
            EndedFrame = currentFrame;
            return true;
        }

        public bool TryProcess(int currentFrame, int keyCode, bool allowNone, out int entryIndex, out KeyCaptureResult result)
        {
            entryIndex = -1;
            result = default(KeyCaptureResult);
            if (ActiveIndex < 0 || currentFrame <= StartedFrame) return false;

            KeyCaptureResult classified = CoopKeybindLogic.ClassifyInput(keyCode, allowNone);
            if (classified.Kind == KeyCaptureKind.Ignore) return false;

            entryIndex = ActiveIndex;
            ActiveIndex = -1;
            Source = KeyCaptureSource.None;
            EndedFrame = currentFrame;
            result = classified;
            return true;
        }

        public void Reset()
        {
            ActiveIndex = -1;
            Source = KeyCaptureSource.None;
            LastSource = KeyCaptureSource.None;
            StartedFrame = -1;
            EndedFrame = -1;
        }
    }

    /// <summary>
    /// Pure helpers for Co-op settings values (volumes, save slots, player name sanitization).
    /// Kept free of UnityEngine/BepInEx references so Tools/RuntimeSmoke runs it directly.
    /// </summary>
    public static class CoopSettingsLogic
    {
        /// <summary>The next microphone in the list; "" is the system default and stands before the first.</summary>
        internal static string NextInputDevice(string[] devices, string current, int delta)
        {
            int total = 1 + (devices?.Length ?? 0);
            int index = string.IsNullOrEmpty(current) || devices == null ? 0 : Array.IndexOf(devices, current) + 1;
            index = ((index + delta) % total + total) % total;
            return index == 0 ? "" : devices[index - 1];
        }

        internal static string FormatLevel(float level)
        {
            const int width = 20;
            int filled = float.IsNaN(level) ? 0 : (int)Math.Round(Math.Max(0f, Math.Min(1f, level)) * width);
            return "[" + new string('|', filled) + new string('.', width - filled) + "]";
        }

        internal static string FormatNoiseFilter(bool enabled, bool nativeReady) =>
            !enabled ? "OFF" : nativeReady ? "ON (RNNoise)" : "ON (Gate)";

        /// <summary>A guest starts exactly where the host stands, and avatars have no collision: do not draw one from inside.</summary>
        internal static bool CameraInsideAvatar(bool alreadyHidden, float headDistance) =>
            headDistance < (alreadyHidden ? AvatarShowDistance : AvatarHideDistance);
        internal const float AvatarHideDistance = 0.45f, AvatarShowDistance = 0.55f;

        internal enum LocalAvatarView { Hidden, ShadowOnly, Visible }

        internal static LocalAvatarView ResolveLocalAvatarView(bool playing, bool loading, bool hasBody,
            bool boatCamOn, bool freeCamOrPhotoOn, bool cameraFarFromHead, bool shadowsEnabled)
        {
            if (!playing || loading || !hasBody) return LocalAvatarView.Hidden;
            if (boatCamOn || (freeCamOrPhotoOn && cameraFarFromHead)) return LocalAvatarView.Visible;
            return shadowsEnabled ? LocalAvatarView.ShadowOnly : LocalAvatarView.Hidden;
        }

        public static float StepVolume(float current, int deltaSteps, float maxVolume = 1f)
        {
            if (float.IsNaN(maxVolume) || float.IsInfinity(maxVolume) || maxVolume < 0.1f) maxVolume = 1f;
            if (float.IsNaN(current) || float.IsInfinity(current)) current = 1f;
            float clamped = current < 0f ? 0f : (current > maxVolume ? maxVolume : current);
            int maxSteps = Math.Max(1, (int)Math.Round(maxVolume * 10f, MidpointRounding.AwayFromZero));
            int steps = (int)Math.Round(clamped * 10f, MidpointRounding.AwayFromZero) + deltaSteps;
            if (steps < 0) steps = 0;
            else if (steps > maxSteps) steps = maxSteps;
            return steps / 10f;
        }

        public static string FormatVolume(float value, float maxVolume = 1f)
        {
            if (float.IsNaN(maxVolume) || float.IsInfinity(maxVolume) || maxVolume < 0.1f) maxVolume = 1f;
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 1f;
            float clamped = value < 0f ? 0f : (value > maxVolume ? maxVolume : value);
            if (clamped <= 0.005f) return "Muted";
            return Math.Round(clamped * 100f, MidpointRounding.AwayFromZero) + "%";
        }

        public const int MinSaveSlot = 0;
        public const int MaxVanillaSaveSlot = 5;
        public const int DedicatedCoopSaveSlot = 6;
        public const int SaveSlotCount = DedicatedCoopSaveSlot + 1;

        public static int ClampSaveSlot(int slot)
            => slot < MinSaveSlot ? MinSaveSlot : (slot > DedicatedCoopSaveSlot ? DedicatedCoopSaveSlot : slot);

        public static bool IsDedicatedCoopSlot(int slot)
            => ClampSaveSlot(slot) == DedicatedCoopSaveSlot;

        public static int CycleSaveSlot(int currentSlot, int delta = 1)
        {
            int clamped = ClampSaveSlot(currentSlot);
            int next = (clamped + delta) % SaveSlotCount;
            if (next < 0) next += SaveSlotCount;
            return next;
        }

        public static string FormatSaveSlot(int slot)
        {
            int clamped = ClampSaveSlot(slot);
            if (clamped == DedicatedCoopSaveSlot) return "Co-op (Slot 7)";
            return "Slot " + (clamped + 1);
        }

        public const int VoiceWavesOff = 0;
        public const int VoiceWavesShoutOnly = 1;
        public const int VoiceWavesAlways = 2;

        public static int ClampVoiceWavesMode(int mode)
        {
            if (mode < VoiceWavesOff) return VoiceWavesOff;
            if (mode > VoiceWavesAlways) return VoiceWavesAlways;
            return mode;
        }

        public static int CycleVoiceWavesMode(int current, int delta = 1)
        {
            int clamped = ClampVoiceWavesMode(current);
            int next = (clamped + delta) % 3;
            if (next < 0) next += 3;
            return next;
        }

        public static string FormatVoiceWavesMode(int mode)
        {
            switch (ClampVoiceWavesMode(mode))
            {
                case VoiceWavesOff: return "Off";
                case VoiceWavesShoutOnly: return "Shout only";
                default: return "Always";
            }
        }

        public static string SanitizePlayerName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "Player";
            var sb = new System.Text.StringBuilder(Math.Min(raw.Length, 32));
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsControl(c)) continue;
                if (sb.Length == 0 && char.IsWhiteSpace(c)) continue;
                sb.Append(c);
                if (sb.Length >= 32) break;
            }
            string clean = sb.ToString().Trim();
            return clean.Length == 0 ? "Player" : clean;
        }

        private static readonly string[] NauticalAdjectives =
        {
            "Salty", "Rusty", "Jolly", "Dizzy", "Lucky", "Grumpy", "Breezy", "Soggy",
            "Stormy", "Tipsy", "Wobbly", "Cranky", "Foggy", "Plucky", "Briny", "Rowdy",
            "Sleepy", "Barmy", "Crusty", "Snappy", "Grog", "Drift", "Daring", "Tangled",
            "Wandering", "Sneaky", "Clumsy", "Fierce", "Misty", "Bold", "Scurvy", "Cheeky"
        };

        private static readonly string[] NauticalNouns =
        {
            "Barnacle", "Seagull", "Pelican", "Kraken", "Anchor", "Compass", "Deckhand", "Skipper",
            "Walrus", "Albatross", "Crab", "Rudder", "Bowsprit", "Buoy", "Lantern", "Parrot",
            "Haddock", "Mackerel", "Lobster", "Narwhal", "Puffin", "Squid", "Octopus", "Otter",
            "Mariner", "Corsair", "Clam", "Keg", "Hammock", "Sextant", "Spyglass", "Galleon"
        };

        private static readonly string FallbackNauticalSeed = Guid.NewGuid().ToString("N");

        public static bool IsDefaultPlayerNamePlaceholder(string raw)
            => string.IsNullOrWhiteSpace(raw) ||
               string.Equals(SanitizePlayerName(raw), "Player", StringComparison.Ordinal);

        /// <summary>
        /// Generates a stable, fun nautical default nickname from a per-install profile seed
        /// for non-Steam players who have not set a custom name.
        /// </summary>
        public static string DefaultNauticalPlayerName(string profileSeed)
        {
            string key = string.IsNullOrWhiteSpace(profileSeed) ? FallbackNauticalSeed : profileSeed.Trim();
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < key.Length; i++)
            {
                h ^= key[i];
                h *= 1099511628211UL;
            }
            h ^= h >> 30;
            h *= 0xbf58476d1ce4e5b9UL;
            h ^= h >> 27;
            h *= 0x94d049bb133111ebUL;
            h ^= h >> 31;

            int adjIdx = (int)(h % (ulong)NauticalAdjectives.Length);
            int nounIdx = (int)((h / (ulong)NauticalAdjectives.Length) % (ulong)NauticalNouns.Length);
            return NauticalAdjectives[adjIdx] + " " + NauticalNouns[nounIdx];
        }

        /// <summary>
        /// Pure visibility predicate for the local player's third-person avatar.
        /// BoatCamera is always third-person; FreeCam/PhotoMode only show the avatar once the camera
        /// moves clear of the player's head so toggling free-cam never clips inside the head mesh.
        /// </summary>
        public static bool ShouldShowLocalThirdPersonAvatar(
            bool playing,
            bool loading,
            bool hasBody,
            bool boatCamOn,
            bool freeCamOrPhotoOn,
            bool cameraFarFromHead)
        {
            return ResolveLocalAvatarView(playing, loading, hasBody, boatCamOn, freeCamOrPhotoOn,
                cameraFarFromHead, shadowsEnabled: false) == LocalAvatarView.Visible;
        }
    }
}
