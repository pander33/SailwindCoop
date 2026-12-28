using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using SailwindCoop.Runtime;

namespace SailwindCoop.Avatar
{
    /// <summary>
    /// Discovers captured world NPC skins, manages saved custom crew outfits (outfits.txt),
    /// persists selected_avatar.txt (defaulting to npc:auto and migrating legacy selections),
    /// and debounces live editor updates before sending over the network.
    /// </summary>
    public static class AvatarCatalog
    {
        private const string SelectionFile = "selected_avatar.txt";
        private const float DebounceSec = 0.25f;

        public sealed class Entry
        {
            public string Key;         // e.g. "npc:<Mat>|<Part1>,..."
            public string DisplayName;
        }

        public static IReadOnlyList<Entry> Entries => _entries;
        public static AvatarOutfitStore Outfits { get; } = new AvatarOutfitStore();
        public static string CurrentSelection { get; private set; } = NpcAppearance.AutoKey;
        public static event Action<string> OnSelectionChanged;

        private static List<Entry> _entries = new List<Entry>();
        private static string _modDir = "";
        private static LocalInstanceSlot.Lease _selectionLease;
        private static string _outfitsPath = "";
        private static bool _pendingSave;
        private static bool _pendingBroadcast;
        private static float _flushAt;

        public static string OutfitsPath => _outfitsPath;

        public static void Initialize()
        {
            try
            {
                _modDir = Path.GetDirectoryName(Plugin.Instance.Info.Location) ?? "";
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Failed to determine mod folder: " + e.Message);
                _modDir = "";
            }

            try
            {
                _outfitsPath = Path.Combine(Runtime.CoopPaths.ProfileRoot, "SailwindCoop", "outfits.txt");
                Outfits.Load(_outfitsPath, msg => Plugin.Logger?.LogWarning(msg));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Failed to load outfits: " + e.Message);
            }

            Scan();
            LoadSelection();
        }

        public static void Scan()
        {
            var found = new List<Entry>();
            try
            {
                NpcSkinLibrary.Scan();
                foreach (var s in NpcSkinLibrary.Skins)
                {
                    found.Add(new Entry
                    {
                        Key = s.Key,
                        DisplayName = s.DisplayName,
                    });
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] NPC skin scan: " + e.Message);
            }

            _entries = found;
            Plugin.Logger?.LogInfo("[AvatarCatalog] NPC skins: " + _entries.Count +
                ", outfits: " + Outfits.Outfits.Count);
        }

        public static string DisplayNameFor(string selection)
        {
            string key = NpcAppearance.NormalizeNpcSelection(selection);

            if (NpcAppearance.IsAutoKey(key, out _, out _))
                return "Auto Sailor";

            string outfitName = Outfits.FindNameForKey(key);
            if (!string.IsNullOrEmpty(outfitName))
                return "Outfit: " + outfitName;

            if (NpcAppearance.IsCustomKey(key))
                return "Custom Sailor";

            var e = _entries.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            if (e != null) return e.DisplayName;
            return "NPC Skin";
        }

        public static string WireSelection(string playerGuid, string playerName)
        {
            string sel = NpcAppearance.NormalizeNpcSelection(CurrentSelection);

            if (NpcAppearance.IsAutoKey(sel, out _, out bool hasSeed) && !hasSeed)
                return NpcAppearance.FormatAutoWireKey(playerGuid, playerName);

            return sel;
        }

        public static void SetSelection(string selection, bool immediateBroadcast = true, float unscaledNow = 0f)
        {
            string normalized = NpcAppearance.NormalizeNpcSelection(selection);
            if (string.Equals(CurrentSelection, normalized, StringComparison.Ordinal))
            {
                if (immediateBroadcast)
                {
                    if (!_pendingSave) SaveSelection();
                    FlushPending();
                }
                return;
            }

            CurrentSelection = normalized;
            if (immediateBroadcast)
            {
                _pendingSave = false;
                _pendingBroadcast = false;
                SaveSelection();
                Plugin.Logger?.LogInfo("[AvatarCatalog] Model selection: " + CurrentSelection);
                InvokeSelectionChanged();
            }
            else
            {
                _pendingSave = true;
                _pendingBroadcast = true;
                _flushAt = unscaledNow + DebounceSec;
            }
        }

        public static void Tick(float unscaledTime)
        {
            if (!_pendingSave && !_pendingBroadcast) return;
            if (unscaledTime < _flushAt) return;
            FlushPending();
        }

        public static void FlushPending()
        {
            bool save = _pendingSave;
            bool send = _pendingBroadcast;
            _pendingSave = false;
            _pendingBroadcast = false;

            if (save) SaveSelection();
            if (send)
            {
                Plugin.Logger?.LogInfo("[AvatarCatalog] Model selection (flushed): " + CurrentSelection);
                InvokeSelectionChanged();
            }
        }

        public static bool SaveOutfits()
        {
            return Outfits.Save(_outfitsPath, msg => Plugin.Logger?.LogWarning(msg));
        }

        public static void ReloadOutfits()
        {
            Outfits.Load(_outfitsPath, msg => Plugin.Logger?.LogWarning(msg));
        }

        public static void ReloadForCurrentSlot()
        {
            _pendingSave = false;
            _pendingBroadcast = false;
            LoadSelection();
            InvokeSelectionChanged();
        }

        private static string ResolveSelectionPath(int slot)
        {
            // The mod folder belongs to one mod pack, while the player's profile is shared by all of them.
            if (slot <= 0 && !Runtime.CoopPaths.OutsideGameFolder) return LegacySelectionPath();
            string cfgDir = !string.IsNullOrWhiteSpace(Runtime.CoopPaths.ProfileRoot) ? Runtime.CoopPaths.ProfileRoot : _modDir;
            if (string.IsNullOrEmpty(cfgDir)) return "";
            return Path.Combine(cfgDir, "SailwindCoop",
                LocalInstanceSlot.FormatSlotFileName(SelectionFile, slot));
        }

        private static string LegacySelectionPath() =>
            string.IsNullOrEmpty(_modDir) ? "" : Path.Combine(_modDir, SelectionFile);

        private static void InvokeSelectionChanged()
        {
            try { OnSelectionChanged?.Invoke(CurrentSelection); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[AvatarCatalog] OnSelectionChanged: " + e.Message); }
        }

        private static void LoadSelection()
        {
            lock (LocalInstanceSlot.Gate)
            {
                _selectionLease = LocalInstanceSlot.ReadActiveOwnerLease();
                CurrentSelection = NpcAppearance.AutoKey;
                if (_selectionLease != null) ReadSelection(_selectionLease.Slot);
            }
        }

        private static void ReadSelection(int slot)
        {
            try
            {
                string path = ResolveSelectionPath(slot);
                if (slot <= 0 && !File.Exists(path)) path = LegacySelectionPath();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) { CurrentSelection = NpcAppearance.AutoKey; return; }
                string raw = File.ReadAllText(path).Trim();
                CurrentSelection = NpcAppearance.NormalizeNpcSelection(raw);
                if (!string.IsNullOrEmpty(raw) && !string.Equals(raw, CurrentSelection, StringComparison.Ordinal))
                {
                    string preview = raw.Length > 64 ? (raw.Substring(0, 64) + "...") : raw;
                    preview = NpcAppearance.SanitizeSelection(preview);
                    Plugin.Logger?.LogInfo("[AvatarCatalog] Migrated legacy selection '" + preview + "' -> " + CurrentSelection);
                    SaveSelection();
                }
                else
                {
                    Plugin.Logger?.LogInfo("[AvatarCatalog] Loaded selection: " + CurrentSelection);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Failed to read selection: " + e.Message);
                CurrentSelection = NpcAppearance.AutoKey;
            }
        }

        private static void SaveSelection()
        {
            lock (LocalInstanceSlot.Gate)
            {
                // A delayed editor flush belongs to the lease that loaded the selection.
                if (LocalInstanceSlot.IsActiveOwnerLease(_selectionLease))
                    WriteSelection(_selectionLease.Slot);
            }
        }

        private static void WriteSelection(int slot)
        {
            try
            {
                string path = ResolveSelectionPath(slot);
                if (string.IsNullOrEmpty(path)) return;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, CurrentSelection ?? NpcAppearance.AutoKey);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Failed to save selection: " + e.Message);
            }
        }
    }
}
