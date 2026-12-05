using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;

namespace SailwindCoop.Avatar
{
    /// <summary>
    /// Discovers available avatar bundles and world NPC skins, manages saved custom crew outfits
    /// (outfits.txt), persists selected_avatar.txt (defaulting to npc:auto when no avatar.bundle is present),
    /// and debounces live editor updates before sending over the network.
    /// </summary>
    public static class AvatarCatalog
    {
        public const string DefaultBundleFile = "avatar.bundle";
        private const string SelectionFile = "selected_avatar.txt";
        private const float DebounceSec = 0.25f;

        public sealed class Entry
        {
            public string FileName;    // e.g. "avatar1.bundle", "npc:auto", or "npc:..."
            public string DisplayName;
            public string FullPath;
            public bool Exists;
            public bool IsNpc;
        }

        public static IReadOnlyList<Entry> Entries => _entries;
        public static AvatarOutfitStore Outfits { get; } = new AvatarOutfitStore();
        public static string CurrentSelection { get; private set; } = NpcAppearance.AutoKey;
        public static event Action<string> OnSelectionChanged;

        private static List<Entry> _entries = new List<Entry>();
        private static string _modDir = "";
        private static string _outfitsPath = "";
        private static bool _pendingSave;
        private static bool _pendingBroadcast;
        private static float _flushAt;

        public static string OutfitsPath => _outfitsPath;
        public static bool HasDefaultBundle => HasDefaultBundleFile();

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
                _outfitsPath = Path.Combine(Paths.ConfigPath, "SailwindCoop", "outfits.txt");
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
                if (!string.IsNullOrEmpty(_modDir) && Directory.Exists(_modDir))
                {
                    foreach (string path in Directory.GetFiles(_modDir, "avatar*.bundle", SearchOption.TopDirectoryOnly))
                    {
                        var fi = new FileInfo(path);
                        found.Add(new Entry
                        {
                            FileName = fi.Name,
                            DisplayName = MakeBundleDisplayName(fi.Name),
                            FullPath = fi.FullName,
                            Exists = true,
                        });
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Folder scan error: " + e.Message);
            }

            found = found
                .OrderBy(e => e.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!found.Any(e => string.Equals(e.FileName, DefaultBundleFile, StringComparison.OrdinalIgnoreCase)))
            {
                found.Insert(0, new Entry
                {
                    FileName = DefaultBundleFile,
                    DisplayName = MakeBundleDisplayName(DefaultBundleFile),
                    FullPath = string.IsNullOrEmpty(_modDir) ? "" : Path.Combine(_modDir, DefaultBundleFile),
                    Exists = !string.IsNullOrEmpty(_modDir) && File.Exists(Path.Combine(_modDir, DefaultBundleFile)),
                });
            }

            try
            {
                NpcSkinLibrary.Scan();
                foreach (var s in NpcSkinLibrary.Skins)
                {
                    found.Add(new Entry
                    {
                        FileName = s.Key,
                        DisplayName = s.DisplayName,
                        FullPath = "",
                        Exists = NpcSkinLibrary.CanBuild,
                        IsNpc = true,
                    });
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] NPC skin scan: " + e.Message);
            }

            _entries = found;
            Plugin.Logger?.LogInfo("[AvatarCatalog] Bundles found: " + _entries.Count(e => !e.IsNpc) +
                ", NPC skins: " + _entries.Count(e => e.IsNpc) +
                ", outfits: " + Outfits.Outfits.Count);
        }

        public static string DisplayNameFor(string selection)
        {
            if (string.IsNullOrWhiteSpace(selection))
                return HasDefaultBundleFile() ? DefaultBundleFile : "Auto Sailor";

            if (NpcAppearance.IsAutoKey(selection, out _, out _))
                return "Auto Sailor";

            if (NpcAppearance.IsCustomKey(selection))
            {
                string outfitName = Outfits.FindNameForKey(selection);
                return !string.IsNullOrEmpty(outfitName) ? "Outfit: " + outfitName : "Custom Sailor";
            }

            var e = _entries.FirstOrDefault(x => string.Equals(x.FileName, selection, StringComparison.OrdinalIgnoreCase));
            if (e != null) return e.IsNpc ? e.DisplayName : e.FileName;
            return NpcAppearance.IsNpcKey(selection) ? "NPC Skin" : selection;
        }

        public static string WireSelection(string playerGuid, string playerName)
        {
            string sel = string.IsNullOrWhiteSpace(CurrentSelection)
                ? (HasDefaultBundleFile() ? DefaultBundleFile : NpcAppearance.AutoKey)
                : CurrentSelection.Trim();

            if (NpcAppearance.IsAutoKey(sel, out _, out bool hasSeed) && !hasSeed)
                return NpcAppearance.FormatAutoWireKey(playerGuid, playerName);

            return NpcAppearance.SanitizeSelection(sel);
        }

        public static string ResolvePath(string fileName)
        {
            if (string.IsNullOrEmpty(_modDir) || string.IsNullOrEmpty(fileName)) return "";
            if (NpcAppearance.IsNpcKey(fileName) || fileName.IndexOf(':') >= 0) return "";
            if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
            string path = Path.Combine(_modDir, fileName);
            return File.Exists(path) ? path : "";
        }

        public static bool IsAvailable(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (NpcAppearance.IsNpcKey(fileName)) return NpcSkinLibrary.CanBuild;
            return !string.IsNullOrEmpty(ResolvePath(fileName));
        }

        public static void SetSelection(string selection, bool immediateBroadcast = true, float unscaledNow = 0f)
        {
            string normalized = NormalizeLocalSelection(selection);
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

        private static string NormalizeLocalSelection(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return HasDefaultBundleFile() ? DefaultBundleFile : NpcAppearance.AutoKey;
            string s = NpcAppearance.SanitizeSelection(raw);
            return string.IsNullOrEmpty(s) ? (HasDefaultBundleFile() ? DefaultBundleFile : NpcAppearance.AutoKey) : s;
        }

        private static bool HasDefaultBundleFile()
            => !string.IsNullOrEmpty(_modDir) && File.Exists(Path.Combine(_modDir, DefaultBundleFile));

        private static void InvokeSelectionChanged()
        {
            try { OnSelectionChanged?.Invoke(CurrentSelection); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[AvatarCatalog] OnSelectionChanged: " + e.Message); }
        }

        private static void LoadSelection()
        {
            try
            {
                string fallback = HasDefaultBundleFile() ? DefaultBundleFile : NpcAppearance.AutoKey;
                if (string.IsNullOrEmpty(_modDir)) { CurrentSelection = fallback; return; }
                string path = Path.Combine(_modDir, SelectionFile);
                if (!File.Exists(path)) { CurrentSelection = fallback; return; }
                string raw = File.ReadAllText(path).Trim();
                string sanitized = string.IsNullOrEmpty(raw) ? "" : NpcAppearance.SanitizeSelection(raw);
                CurrentSelection = string.IsNullOrEmpty(sanitized) ? fallback : sanitized;
                Plugin.Logger?.LogInfo("[AvatarCatalog] Loaded selection: " + CurrentSelection);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Failed to read selection: " + e.Message);
                CurrentSelection = HasDefaultBundleFile() ? DefaultBundleFile : NpcAppearance.AutoKey;
            }
        }

        private static void SaveSelection()
        {
            try
            {
                if (string.IsNullOrEmpty(_modDir)) return;
                string path = Path.Combine(_modDir, SelectionFile);
                File.WriteAllText(path, CurrentSelection ?? NpcAppearance.AutoKey);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarCatalog] Failed to save selection: " + e.Message);
            }
        }

        private static string MakeBundleDisplayName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return "(unknown)";
            string core = Path.GetFileNameWithoutExtension(fileName);
            if (string.Equals(core, "avatar", StringComparison.OrdinalIgnoreCase)) return "Default (avatar.bundle)";
            if (core.StartsWith("avatar", StringComparison.OrdinalIgnoreCase) && core.Length > 6)
                return core.Substring(6).TrimStart('-', '_', ' ', '.');
            return core;
        }
    }
}
