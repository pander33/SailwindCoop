using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>A plugin the loader reports as loaded on this machine.</summary>
    public sealed class LoadedPlugin
    {
        public string Guid = "";
        public string Name = "";
        public string Version = "";
        /// <summary>Full path of the plugin DLL.</summary>
        public string Location = "";
        // Unity Behaviour.enabled is a runtime hint, not proof the plugin is absent.
        internal bool BehaviourEnabled = true;
    }

    public enum ModDiffKind : byte
    {
        Same,
        /// <summary>None of the mod's plugins is loaded here.</summary>
        Missing,
        /// <summary>Loaded here, but another version or another build.</summary>
        Different,
    }

    /// <summary>A config entry of another mod that host and client should share; see
    /// <see cref="ModCatalog.SimulationSettings"/>.</summary>
    public sealed class ModSettingRule
    {
        public readonly string Mod, Guid, Section, Key, Note;
        public ModSettingRule(string mod, string guid, string section, string key, string note)
        { Mod = mod; Guid = guid; Section = section; Key = key; Note = note; }
    }

    public sealed class ModSettingDiff
    {
        public ModSettingRule Rule;
        public string Host = "";
        public string Local = "";
    }

    public sealed class ModDiff
    {
        public int Index;
        public ModEntry Entry;
        public ModDiffKind Kind;
        /// <summary>For <see cref="ModDiffKind.Different"/>: what differs, for the player.</summary>
        public string Detail = "";
    }

    /// <summary>
    /// File-system side of mod sharing: lists the loaded mods as manifest entries and compares a
    /// host's manifest with this machine. No Unity or loader types, so the smoke tool runs it.
    /// </summary>
    public static class ModCatalog
    {
        internal const string ShipShuffleGuid = "com.skeptic043.sailwind.shipshuffle";
        internal const string ScrambledSeasGuid = "com.nandbrew.scrambledseas";
        internal const string ClimateGuid = "com.raddude.climate";
        internal const string NandFixesGuid = "com.nandbrew.nandfixes";
        internal const string ShatteredSeasGuid = "com.TheOriginOfAllEvil.ShatteredSeas";
        internal const string ShatteredSeasSmallGuid = "com.TheOriginOfAllEvil.riverSloop";
        internal const string BetterPortsGuid = "com.winter.betterports";
        internal const string GaffPackGuid = "com.TheOriginOfAllEvil.S_Topsail1";
        internal const string VittlesGuid = "com.dixiecapt.sailwind.vittles";
        internal const string ClotheslineGuid = "com.dizzy.sailwind.clothesline";
        internal const string BetterFishingGuid = "com.raddude.betterfishing";
        internal const string EncounterGuid = DedicatedManifestMeta.EncounterGuid;
        internal const string SeaLifeGuid = "com.yourname.sailwind.sealifeplugin";
        internal const string HooksGuid = DedicatedManifestMeta.HooksGuid;
        internal const string RegionsSection = "Shared world";
        internal const string RegionsKey = "regions.json";
        internal const string EconomyOverhaulGuid = "DogEggz.EconomyOverhaul";
        internal const string EconomyOverhaul124Version = "1.2.4";
        internal const string EconomyOverhaul133Version = "1.3.3";
        internal const string EconomyOverhaul133Digest = "428aaf5168c69e8097678ecf25442588d716d767a96a65bcfa7bc127f1a69ec2";
        /// <summary>Files this mod writes into another mod's folder start with this; never listed.</summary>
        public const string MarkerPrefix = ".coop-";
#if !THUNDERSTORE
        public const string MarkerFile = MarkerPrefix + "installed.json";
#endif

        private static string PluginLocation(string root, LoadedPlugin plugin)
        {
            string path = plugin.Location;
            if (!Same(plugin.Guid, SeaLifeGuid) || string.IsNullOrEmpty(path) || Path.IsPathRooted(path)) return path;
            return TryUnit(root, path, out _, out _) ? Path.GetFullPath(path) : Path.Combine(root, path);
        }

        /// <summary>Where a plugin's mod starts: its top-level folder under <paramref name="pluginsRoot"/>
        /// (<paramref name="folder"/> set), or the DLL itself when it sits directly in the root
        /// (<paramref name="folder"/> empty). False for a plugin outside the root.</summary>
        public static bool TryUnit(string pluginsRoot, string location, out string folder, out string relative)
        {
            folder = ""; relative = "";
            if (string.IsNullOrEmpty(pluginsRoot) || string.IsNullOrEmpty(location)) return false;
            string root = Path.GetFullPath(pluginsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                          Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(location);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            string rest = full.Substring(root.Length).Replace(Path.DirectorySeparatorChar, '/');
            int slash = rest.IndexOf('/');
            if (slash < 0) { relative = rest; return true; }
            folder = rest.Substring(0, slash);
            relative = rest.Substring(slash + 1);
            return true;
        }

        /// <summary>
        /// Builds the manifest entries for the loaded plugins. A folder holding any excluded plugin is
        /// left out whole. A mod that cannot be shared as files (too large, too many files, a file
        /// name the receiver would refuse) is still listed with DLL and required playable asset witnesses.
        /// </summary>
        public static List<ModEntry> Build(string pluginsRoot, IEnumerable<LoadedPlugin> plugins,
                                           ICollection<string> excludedGuids, Action<string> log)
        {
#if !THUNDERSTORE && !HEADLESS_SERVER
            return Build(pluginsRoot, plugins, excludedGuids, log, ReadActiveSuppressedPluginPaths());
        }

        private static IEnumerable<string> ReadActiveSuppressedPluginPaths()
        {
            foreach (var item in ReadActiveSuppressedEntries())
                yield return item.Value;
        }

        private static IEnumerable<KeyValuePair<string, string>> ReadActiveSuppressedEntries()
        {
            string[] raw = AppDomain.CurrentDomain.GetData("SailwindCoop.Patcher.SuppressedPluginPaths") as string[];
            if (raw == null || raw.Length == 0) yield break;
            for (int i = 0; i < raw.Length; i++)
            {
                string row = raw[i];
                if (string.IsNullOrEmpty(row)) continue;
                int tab = row.IndexOf('\t');
                if (tab > 0 && tab < row.Length - 1)
                    yield return new KeyValuePair<string, string>(row.Substring(0, tab), row.Substring(tab + 1));
            }
        }

        internal static List<ModEntry> Build(string pluginsRoot, IEnumerable<LoadedPlugin> plugins,
                                             ICollection<string> excludedGuids, Action<string> log,
                                             IEnumerable<string> suppressedPluginPaths)
        {
#endif
            var units = new SortedDictionary<string, List<LoadedPlugin>>(StringComparer.OrdinalIgnoreCase);
            var excludedUnits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LoadedPlugin plugin in plugins)
            {
                if (!TryUnit(pluginsRoot, PluginLocation(pluginsRoot, plugin), out string folder, out string relative)) continue;
                string key = folder.Length > 0 ? folder + "/" : relative;
                if (Contains(excludedGuids, plugin.Guid)) excludedUnits.Add(key);
                if (!units.TryGetValue(key, out var list)) units[key] = list = new List<LoadedPlugin>();
                list.Add(plugin);
            }
#if !THUNDERSTORE && !HEADLESS_SERVER
            if (suppressedPluginPaths != null)
            {
                foreach (string fullPath in suppressedPluginPaths)
                {
                    if (string.IsNullOrEmpty(fullPath)) continue;
                    if (!TryUnit(pluginsRoot, fullPath, out string folder, out string relative)) continue;
                    string key = folder.Length > 0 ? folder + "/" : relative;
                    excludedUnits.Add(key);
                }
            }
#endif

            var result = new List<ModEntry>();
            foreach (var unit in units)
            {
                if (excludedUnits.Contains(unit.Key)) continue;
                try
                {
                    bool isFolder = unit.Key.EndsWith("/");
                    ModEntry entry = isFolder
                        ? BuildFolder(pluginsRoot, unit.Key.TrimEnd('/'), unit.Value, log)
                        : BuildSingle(pluginsRoot, unit.Key, unit.Value);
                    if (entry == null) continue;
                    unit.Value.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
                    int count = Math.Min(unit.Value.Count, ModLimits.MaxPluginsPerMod);
                    entry.Plugins = new ModPlugin[count];
                    for (int i = 0; i < count; i++)
                    {
                        var loaded = unit.Value[i];
                        var plug = new ModPlugin { Guid = loaded.Guid, Name = loaded.Name, Version = loaded.Version };
                        if (ModPlayableAssets.PathFor(loaded.Guid) != null)
                            plug.PlayableOwnerWitness = TryUnit(pluginsRoot, loaded.Location, out _, out string dll) &&
                                ModPathRules.IsSafeRelativePath(dll) ? OwnerWitnessOf(loaded.Guid, entry.Folder, dll) : ModPlayableAssets.UnreadableOwner;
                        entry.Plugins[i] = plug;
                    }
                    if (Array.Exists(entry.Plugins, p => Same(p.Guid, SeaLifeGuid)))
                        IncludeSeaLifeBundle(entry, pluginsRoot);
                    if (entry.Complete && FixedFolderProblem(entry, null) is string problem)
                    {
                        entry.Complete = false;
                        log?.Invoke("mod '" + entry.DisplayName + "' is listed for comparison only (" + problem + ")");
                    }
                    result.Add(entry);
                }
                catch (Exception e)
                {
                    log?.Invoke("mod '" + unit.Key + "' could not be read and is not listed: " + e.Message);
                }
            }
            return result;
        }

        // Sea Life reads Paths.PluginPath/SeaLifeMod/assets even when its DLL lives elsewhere.
        // A split installation can be compared but cannot be installed as one package. The
        // comparison-only assets row must describe the fixed file, never a DLL sibling.
        private static void IncludeSeaLifeBundle(ModEntry entry, string pluginsRoot)
        {
            if (Same(entry.Folder, "SeaLifeMod")) return;
            entry.Complete = false;
            var files = new List<ModListFile>(entry.Files);
            files.RemoveAll(file => Same(file.Path, "assets"));
            var asset = new FileInfo(Path.Combine(pluginsRoot, "SeaLifeMod", "assets"));
            long total = 0;
            foreach (var file in files) total += file.Size;
            if (asset.Exists && asset.Length > 0 && asset.Length <= ModLimits.MaxFileBytes &&
                files.Count < ModLimits.MaxFilesPerMod && total + asset.Length <= ModLimits.MaxModBytes)
                files.Add(new ModListFile { Path = "assets", Size = (int)asset.Length, Hash = HashFile(asset.FullName) });
            entry.Files = files.ToArray();
        }

        private static ModEntry BuildSingle(string pluginsRoot, string fileName, List<LoadedPlugin> plugins)
        {
            if (!ModPathRules.IsSafeName(fileName)) return null;
            var info = new FileInfo(Path.Combine(pluginsRoot, fileName));
            if (!info.Exists || info.Length > ModLimits.MaxFileBytes) return null;
            var files = new List<ModListFile> { new ModListFile { Path = fileName, Size = (int)info.Length, Hash = HashFile(info.FullName) } };
            var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var plugin in plugins)
            {
                string bundle = ModPlayableAssets.PathFor(plugin.Guid);
                if (bundle == null || !required.Add(bundle)) continue;
                var asset = new FileInfo(ModPathRules.Resolve(pluginsRoot, bundle));
                if (asset.Exists && asset.Length > 0 && asset.Length <= ModLimits.MaxFileBytes)
                    files.Add(new ModListFile { Path = bundle, Size = (int)asset.Length, Hash = HashFile(asset.FullName) });
            }
            // Never distribute files into a shared plugins-root Assets folder. The extra rows are
            // verification-only; the existing standalone single-file installation contract is unchanged.
            return new ModEntry { Folder = "", Complete = required.Count == 0, Files = files.ToArray() };
        }

        private static ModEntry BuildFolder(string pluginsRoot, string folder, List<LoadedPlugin> plugins, Action<string> log)
        {
            if (!ModPathRules.IsSafeName(folder)) return null;
            bool scrambledSeas = plugins.Exists(p => Same(p.Guid, ScrambledSeasGuid));
            var requiredAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Same(folder, "SeaLifeMod") && plugins.Exists(p => Same(p.Guid, SeaLifeGuid)))
                requiredAssets.Add("assets");
            foreach (var plugin in plugins)
                if (ModPlayableAssets.PathFor(plugin.Guid) is string bundle && TryUnit(pluginsRoot, plugin.Location, out _, out string dll))
                    requiredAssets.Add(SiblingPath(dll, bundle));
            string root = Path.Combine(pluginsRoot, folder);
            string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                            Path.DirectorySeparatorChar;
            var paths = new List<string>();
            var sizes = new List<long>();
            string reason = null;
            long total = 0;
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetFullPath(file).Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/');
                if (Skipped(relative) || (scrambledSeas && IsScrambledSeasExport(file))) continue;
                long length = new FileInfo(file).Length;
                if (!ModPathRules.IsSafeRelativePath(relative)) reason = reason ?? "file name '" + relative + "'";
                else if (length > ModLimits.MaxFileBytes) reason = reason ?? "file '" + relative + "' is too large";
                paths.Add(relative); sizes.Add(length); total += length;
            }
            if (paths.Count > ModLimits.MaxFilesPerMod) reason = reason ?? paths.Count + " files";
            if (total > ModLimits.MaxModBytes) reason = reason ?? "total size";

            var entry = new ModEntry { Folder = folder, Complete = reason == null };
            if (reason != null)
                log?.Invoke("mod '" + folder + "' is listed for comparison only (" + reason + ")");
            var files = new List<ModListFile>();
            string[] order = paths.ToArray();
            long[] orderSizes = sizes.ToArray();
            Array.Sort(order, orderSizes, StringComparer.Ordinal);
            for (int i = 0; i < order.Length && files.Count < ModLimits.MaxFilesPerMod; i++)
            {
                // Comparison-only manifests still need actual playable content witnesses.
                if (reason != null && ((!IsDll(order[i]) && !requiredAssets.Contains(order[i])) || !ModPathRules.IsSafeRelativePath(order[i]) ||
                                       orderSizes[i] > ModLimits.MaxFileBytes)) continue;
                files.Add(new ModListFile
                {
                    Path = order[i],
                    Size = (int)orderSizes[i],
                    Hash = HashFile(Path.Combine(root, order[i].Replace('/', Path.DirectorySeparatorChar))),
                });
            }
            entry.Files = files.ToArray();
            foreach (string required in requiredAssets)
                if (!files.Exists(f => Same(f.Path, required) && f.Size > 0)) { entry.Complete = false; break; }
            return entry;
        }

        /// <summary>Compares a host manifest with the plugins loaded here.</summary>
        public static List<ModDiff> Compare(IList<ModEntry> hostMods, string pluginsRoot, IEnumerable<LoadedPlugin> localPlugins)
        {
            var local = new Dictionary<string, LoadedPlugin>(StringComparer.OrdinalIgnoreCase);
            foreach (LoadedPlugin plugin in localPlugins)
                if (!string.IsNullOrEmpty(plugin.Guid)) local[plugin.Guid] = plugin;

            var result = new List<ModDiff>();
            for (int i = 0; i < hostMods.Count; i++)
            {
                ModEntry entry = hostMods[i];
                var diff = new ModDiff { Index = i, Entry = entry, Kind = ModDiffKind.Same };
                LoadedPlugin anchor = null;
                int present = 0;
                foreach (ModPlugin plugin in entry.Plugins)
                {
                    if (!local.TryGetValue(plugin.Guid, out LoadedPlugin mine)) continue;
                    present++;
                    anchor = anchor ?? mine;
                    if (!string.Equals(mine.Version, plugin.Version, StringComparison.Ordinal))
                    {
                        if (diff.Detail.Length > 0) diff.Detail += "; ";
                        if (entry.Plugins.Length > 1) diff.Detail += (string.IsNullOrEmpty(plugin.Name) ? plugin.Guid : plugin.Name) + ": ";
                        if (Version.TryParse(mine.Version, out var from) && Version.TryParse(plugin.Version, out var to))
                            diff.Detail += from > to ? "downgrade: " : "update: ";
                        diff.Detail += "host " + plugin.Version + ", you " + mine.Version;
                    }
                }
                if (present == 0) diff.Kind = ModDiffKind.Missing;
                else if (diff.Detail.Length > 0) diff.Kind = ModDiffKind.Different;
                else if (present < entry.Plugins.Length)
                {
                    diff.Kind = ModDiffKind.Different;
                    diff.Detail = "some of its plugins are not loaded here";
                }
                else
                {
                    var actualOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    diff.Detail = PlayableAssetDifference(entry, pluginsRoot, local, actualOwners) ?? FixedFolderDifference(entry, pluginsRoot) ??
                        (HasRequiredDlls(entry, pluginsRoot, anchor, actualOwners) ? "" : "missing required DLL");
                    if (diff.Detail.Length > 0) diff.Kind = ModDiffKind.Different;
                }
                result.Add(diff);
            }
            return result;
        }

        /// <summary>Loaded plugins the host did not list, by name. Excluded GUIDs are skipped.</summary>
        public static List<string> LocalOnly(IList<ModEntry> hostMods, IEnumerable<LoadedPlugin> localPlugins,
                                             ICollection<string> excludedGuids)
        {
            var host = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModEntry entry in hostMods)
                foreach (ModPlugin plugin in entry.Plugins) host.Add(plugin.Guid);
            var result = new List<string>();
            foreach (LoadedPlugin plugin in localPlugins)
                if (!host.Contains(plugin.Guid) && !Contains(excludedGuids, plugin.Guid))
                    result.Add(string.IsNullOrEmpty(plugin.Name) ? plugin.Guid : plugin.Name);
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        /// <summary>Names the mods that the server reported as unknown, leaving out the player's personal exclusions.</summary>
        internal static List<string> UnknownNames(IEnumerable<string> guids, IList<LoadedPlugin> localPlugins, ICollection<string> excludedGuids)
        {
            var result = new List<string>();
            foreach (string guid in guids)
            {
                if (Contains(excludedGuids, guid)) continue;
                LoadedPlugin plugin = null;
                foreach (LoadedPlugin candidate in localPlugins)
                    if (Same(candidate.Guid, guid)) { plugin = candidate; break; }
                result.Add(string.IsNullOrEmpty(plugin?.Name) ? guid : (plugin.Name + " " + plugin.Version).Trim());
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        /// <summary>
        /// True when a completed mod comparison found zero simulation problems, zero guest-only
        /// non-excluded plugins, and every host mod entry matched (<see cref="ModDiffKind.Same"/>).
        /// </summary>
        public static bool AreModListsIdentical(bool simulationChecked, string simulationProblem,
                                                IList<ModDiff> diffs, IList<string> localOnly)
        {
            if (!simulationChecked || !string.IsNullOrEmpty(simulationProblem)) return false;
            if (localOnly != null && localOnly.Count > 0) return false;
            if (diffs != null)
            {
                for (int i = 0; i < diffs.Count; i++)
                    if (diffs[i] == null || diffs[i].Kind != ModDiffKind.Same) return false;
            }
            return true;
        }

        private static bool HasRequiredDlls(ModEntry entry, string pluginsRoot, LoadedPlugin anchor, Dictionary<string, string> actualOwners)
        {
            if (anchor == null) return true;
            string location = PluginLocation(pluginsRoot, anchor);
            bool seaLife = Same(anchor.Guid, SeaLifeGuid);
            if (!TryUnit(pluginsRoot, location, out string folder, out string relative)) return !seaLife;
            string anchorName = Path.GetFileName(location);
            if (seaLife && entry.Plugins.Length == 1 && Array.FindAll(entry.Files, f => IsDll(f.Path)).Length == 1)
                return File.Exists(location) && new FileInfo(location).Length > 0;
            foreach (ModListFile file in entry.Files)
            {
                if (!IsDll(file.Path)) continue;
                try
                {
                    // The same mod may be laid out differently here (another folder name, a lone DLL
                    // in the root, a renamed file), so the loaded plugin DLL is the fallback.
                    actualOwners.TryGetValue(file.Path, out string path);
                    if (path == null && folder.Length > 0 && !string.IsNullOrEmpty(entry.Folder))
                    {
                        path = ModPathRules.Resolve(Path.Combine(pluginsRoot, folder), file.Path);
                        if (!File.Exists(path)) path = null;
                    }
                    if (path == null && (string.IsNullOrEmpty(entry.Folder) ||
                        string.Equals(Path.GetFileName(file.Path.Replace('/', Path.DirectorySeparatorChar)), anchorName,
                                      StringComparison.OrdinalIgnoreCase)))
                        path = location;
                    if (path == null || !File.Exists(path) || new FileInfo(path).Length == 0) return false;
                }
                catch { return false; }
            }
            return true;
        }

        // All four vendors load relative to the owning DLL, not necessarily the package root.
        private static string SiblingPath(string dllPath, string name)
        {
            int slash = dllPath.LastIndexOf('/');
            return slash < 0 ? name : dllPath.Substring(0, slash + 1) + name;
        }

        private static string OwnerWitnessOf(string guid, string folder, string dll)
        {
            // Path digest stays bounded even for a 200-character relative path. Include the
            // GUID and host package identity, and resolve it only against actual manifest DLL rows.
            string identity = (guid + "\0" + folder + "\0" + dll).ToUpperInvariant();
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "");
        }

        internal static ModSetting[] BuildPlayableOwnerSettings(IEnumerable<ModEntry> entries)
        {
            var witnesses = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries ?? Array.Empty<ModEntry>())
            foreach (var plugin in entry.Plugins)
            {
                if (ModPlayableAssets.PathFor(plugin.Guid) == null) continue;
                // Only four recognized GUIDs. Duplicate loaded declarations are not an owner proof.
                witnesses[plugin.Guid] = witnesses.ContainsKey(plugin.Guid) ? ModPlayableAssets.UnreadableOwner :
                    plugin.PlayableOwnerWitness ?? ModPlayableAssets.UnreadableOwner;
            }
            var result = new List<ModSetting>(witnesses.Count);
            foreach (var w in witnesses)
                result.Add(new ModSetting { Guid = DedicatedManifestMeta.MetaGuid, Section = ModPlayableAssets.OwnerSection,
                    Key = w.Key, Value = w.Value });
            return result.ToArray();
        }

        private static string PlayableAssetDifference(ModEntry entry, string pluginsRoot, Dictionary<string, LoadedPlugin> loaded, Dictionary<string, string> actualOwners)
        {
            foreach (var plugin in entry.Plugins)
            {
                string bundle = ModPlayableAssets.PathFor(plugin.Guid);
                if (bundle == null) continue;
                try
                {
                    if (!loaded.TryGetValue(plugin.Guid, out var own) ||
                        !TryUnit(pluginsRoot, own.Location, out _, out string ownDll))
                        return "cannot locate the loaded plugin for " + bundle;
                    var dlls = Array.FindAll(entry.Files, f => f != null && IsDll(f.Path));
                    ModListFile[] candidates;
                    if (plugin.PlayableOwnerWitness != null)
                    {
                        // Modern 107 offers bind the actual host's loaded DLL, independent of the
                        // guest DLL name or stale package copies. Invalid proof never falls back.
                        candidates = DedicatedManifestMeta.IsRuleDigest(plugin.PlayableOwnerWitness)
                            ? Array.FindAll(dlls, f => ModPathRules.IsSafeRelativePath(f.Path) &&
                                OwnerWitnessOf(plugin.Guid, entry.Folder, f.Path) == plugin.PlayableOwnerWitness)
                            : Array.Empty<ModListFile>();
                    }
                    else
                    {
                        // Legacy manifests lack an owner path. Only an unambiguous DLL+bundle
                        // pair can be verified; do not guess by guest name in an ambiguous package.
                        candidates = Array.FindAll(dlls, f => Array.Exists(entry.Files, b =>
                            b != null && Same(b.Path, SiblingPath(f.Path, bundle))));
                    }
                    if (candidates.Length != 1) return "missing or ambiguous playable package owner on host: " + bundle;
                    var dll = candidates[0];
                    if (!File.Exists(own.Location) || new FileInfo(own.Location).Length == 0) return "missing loaded DLL: " + plugin.Guid;
                    if (actualOwners.TryGetValue(dll.Path, out string other) && !Same(other, own.Location))
                        return "ambiguous loaded plugin build: " + plugin.Guid;
                    actualOwners[dll.Path] = own.Location;
                    string required = SiblingPath(dll.Path, bundle);
                    var files = Array.FindAll(entry.Files, f => f != null && Same(f.Path, required));
                    if (files.Length != 1 || files[0].Size <= 0)
                        return "missing or ambiguous asset bundle on host: " + required;
                    string path = ModPathRules.Resolve(Path.GetDirectoryName(own.Location), bundle);
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length == 0) return "missing asset bundle here: " + bundle;
                }
                catch (Exception) { return "cannot verify asset bundle: " + bundle; }
            }
            return null;
        }

        private static string FixedFolderDifference(ModEntry entry, string pluginsRoot)
        {
            foreach (ModPlugin plugin in entry.Plugins)
            {
                if (!TryFixedFolderPackage(plugin.Guid, out string folder, out string[] bundles)) continue;
                bool boat = TryBoatPackage(plugin.Guid, out _, out _);
                string kind = boat ? "boat bundle" : "asset bundle";
                if (Same(plugin.Guid, ShatteredSeasGuid) && File.Exists(Path.Combine(pluginsRoot, "ClipperSaveCleaner.dll")))
                    return "ClipperSaveCleaner.dll prevents the Veil Piercer from spawning here";
                if (!Same(entry.Folder, folder) && (!Same(plugin.Guid, SeaLifeGuid) || entry.Complete))
                    return "the host " + (boat ? "boat " : "") + "package requires folder " + folder;

                // These loaders use fixed paths under BepInEx/plugins, independent of DLL location.
                foreach (string bundle in bundles)
                {
                    string path = Path.Combine(pluginsRoot, folder, bundle);
                    try
                    {
                        var local = new FileInfo(path);
                        if (!local.Exists || local.Length == 0) return "missing " + kind + " here: " + folder + "/" + bundle;
                        var host = Array.Find(entry.Files, file => Same(file.Path, bundle));
                        if (host == null || host.Size == 0) return "missing " + kind + " on host: " + folder + "/" + bundle;
                    }
                    catch (Exception) { return "cannot read " + kind + " here: " + folder + "/" + bundle; }
                }
            }
            return null;
        }

        internal static bool TryBoatPackage(string guid, out string folder, out string bundle)
        {
            if (Same(guid, ShatteredSeasGuid)) { folder = "ShatteredSeasExpansion"; bundle = "Veil Piercer"; return true; }
            if (Same(guid, ShatteredSeasSmallGuid)) { folder = "Shattered Seas Small"; bundle = "shroud small"; return true; }
            folder = bundle = null;
            return false;
        }

        internal static bool TryFixedFolderPackage(string guid, out string folder, out string[] bundles)
        {
            if (TryBoatPackage(guid, out folder, out string boatBundle))
            {
                bundles = new[] { boatBundle };
                return true;
            }
            if (Same(guid, BetterPortsGuid))
            {
                folder = "Better Ports";
                bundles = new[] { "betterports", "betterportsscenery" };
                return true;
            }
            if (Same(guid, GaffPackGuid))
            {
                folder = "Crystal Isles Sail Pack";
                bundles = new[] { "s_topsail_gaff_135" };
                return true;
            }
            if (Same(guid, SeaLifeGuid))
            {
                folder = "SeaLifeMod";
                bundles = new[] { "assets" };
                return true;
            }
            folder = null;
            bundles = null;
            return false;
        }

        internal static string FixedFolderProblem(ModEntry entry, string pluginsRoot)
        {
            foreach (var plugin in entry.Plugins)
            {
                if (!TryFixedFolderPackage(plugin.Guid, out string folder, out string[] bundles)) continue;
                bool boat = TryBoatPackage(plugin.Guid, out _, out _);
                if (!Same(entry.Folder, folder) ||
                    !Array.TrueForAll(bundles, bundle => Array.Exists(entry.Files, f => Same(f.Path, bundle) && f.Size > 0)))
                    return "the " + (boat ? "boat " : "") + "package must include " + folder + "/" + string.Join(", ", bundles);
                if (pluginsRoot == null) continue;
                string path = Path.Combine(pluginsRoot, folder);
                if (Directory.Exists(path) || File.Exists(path))
                    return "the required folder '" + folder + "' is occupied; install this " + (boat ? "boat mod" : "package") + " manually";
            }
            return null;
        }

        internal static bool IsScrambledSeasExport(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            return (Same(extension, ".json") || Same(extension, ".xml")) &&
                (name.StartsWith("scramble_", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("scrambled-seas-", StringComparison.OrdinalIgnoreCase) ||
                 Same(name, "islandCoords") || Same(name, "islandCoords_prev"));
        }

        public static byte[] HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return sha.ComputeHash(stream);
        }

        public static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public static string ShortHash(byte[] hash)
        {
            if (hash == null || hash.Length < 4) return "";
            var text = new StringBuilder(8);
            for (int i = 0; i < 4; i++) text.Append(hash[i].ToString("x2"));
            return text.ToString();
        }

        public static bool IsDll(string path) => path != null && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Config entries of other mods that change the shared simulation, so host and client should
        /// have the same value. Only what changes the boats, prefabs or physics both machines run is
        /// here; local input, interface and personal settings may differ freely. The reasons are in
        /// <c>MOD_COMPAT_PLAN.md</c>. Adding a mod means adding rows.
        /// </summary>
        public static readonly ModSettingRule[] SimulationSettings =
        {
            // Controls whether the saved positions of unsold boats are restored on load.
            new ModSettingRule("Ship Shuffle", ShipShuffleGuid, "General", "Enabled", "takes effect on world load"),
            // Changes the Eastwind market's physical position on a scrambled map.
            new ModSettingRule("Scrambled Seas", ScrambledSeasGuid, "World", "Eastwind Fix", "takes effect on world load"),
            new ModSettingRule("Climate", ClimateGuid, "Settings", "Days In A Year", "takes effect at once"),
            new ModSettingRule("Climate", ClimateGuid, "Settings", "Enable Custom Winds", "takes effect at once"),
            new ModSettingRule("Climate", ClimateGuid, "Wind Settings", "Maximum Trade Wind Speed", "takes effect at midnight or on reload"),
            new ModSettingRule("Climate", ClimateGuid, "Wind Settings", "Pressure Cell Max Wind Contribution", "takes effect at once"),
            new ModSettingRule("Climate", ClimateGuid, "Wind Settings", "Wind Stability", "takes effect at once"),
            // Creates sail prefabs 156-158; a refit naming them fails where they do not exist.
            new ModSettingRule("Shipyard Expansion", "com.nandbrew.shipyardexpansion", "Settings", "Add lug sails", "needs a restart"),
            // Adds a script that drives a topsail's hinge from the sail below.
            new ModSettingRule("Shipyard Expansion", "com.nandbrew.shipyardexpansion", "Settings", "Link topmasts", "needs a restart"),
            // Adds towing cleats (buttons and mooring points) to cog, dhow and kakam.
            new ModSettingRule("Towable Boats", "com.nandbrew.towableboats", "Settings", "Small boats can tow", "needs a restart"),
            // Scales the brig's anchor windlass.
            new ModSettingRule("Anchor Improvements", "com.nandbrew.anchorimprovements", "Options", "Resize brig anchor", "needs a reload"),
            // NANDFixes binds its settings to BepInEx's empty section ([]). Only the
            // prefab, collider, saved state and economy changes still active in co-op.
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Boat Collider Fix", "takes effect on embark"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Crane Fix", "needs a reload"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Mast item fix", "needs a restart"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Mushroom Fix", "needs a restart"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Item placement height fixes", "needs a restart"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Map Fix", "needs a reload"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Recovery Fix", "needs a reload"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Trade Fix", "needs a reload"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Anchor patches", "takes effect at once"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Mooring Rope Fix", "takes effect at once"),
            new ModSettingRule("NANDFixes", NandFixesGuid, "", "Rotten albacore fix", "needs a restart"),
            // On: hides every game NPC boat (the ones the host streams) and sails its own traders.
            EconomySetting("Traders", "Visible traders"),
            // The bubble leader wets, dries and breaks the cargo, repairs hulls and wears tarps for everyone,
            // and any player may become the leader.
            EconomySetting("Cargo", "Enable water damage"),
            EconomySetting("Cargo", "Water damage speed"),
            EconomySetting("Cargo", "Drying speed"),
            EconomySetting("Cargo", "Lantern drying as % covered"),
            EconomySetting("Cargo", "Enable fragile cargo"),
            EconomySetting("Wood plank", "Hammering time"),
            EconomySetting("Wood plank", "Planks needed"),
            EconomySetting("Wood plank", "Hull repaired per plank"),
            EconomySetting("Wood plank", "Plank weight"),
            EconomySetting("Wood pole", "Pole weight"),
            EconomySetting("Wood plank", EconomyJoinPlanksKey),
            EconomySetting("Wood pallet", "Pallet must be nailed to snap cargo"),
            EconomySetting("Wood pallet", "Cargo must be nailed to move with pallet"),
            EconomySetting("Canvas", "Tarp wearing"),
            // Appends custom sail colors (indices 24-25) to Shipyard.availableSailColors.
            new ModSettingRule("Boat Colors", "com.nandbrew.boatcolors", "Sails", "Use Custom Sail Colors", "needs a restart"),
            new ModSettingRule("Boat Colors", "com.nandbrew.boatcolors", "Sails", "Custom Sail Color 1", "takes effect at once"),
            new ModSettingRule("Boat Colors", "com.nandbrew.boatcolors", "Sails", "Custom Sail Color 2", "takes effect at once"),
            // Changes whether sails use cloned fallback winches, altering RopeController order on the boat.
            new ModSettingRule("MoreSailwindSails", "com.august.moresailwindsails", "Diagnostics", "ForceSheetFallbacks", "needs a restart"),
            // Deterministic ocean sea-level offset; mismatched tide settings float or sink boats on clients.
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Options", "Solar tides", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Options", "Antipodal tides", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional tides", "Al Ankh", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional tides", "Aestrin", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional tides", "Emerald", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional tides", "Fire Fish", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional tides", "Chronos", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional offsets", "Al Ankh", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional offsets", "Aestrin", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional offsets", "Emerald", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional offsets", "Fire Fish", "takes effect at once"),
            new ModSettingRule("SimpleTides", "com.nandbrew.simpletides", "Regional offsets", "Chronos", "takes effect at once"),
            // Stove sizing and fuel burn parameters affect shared stove physics and fuel consumption.
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Cabin Stove", "Stove size", "needs a restart"),
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Cabin Stove", "Firewood it holds", "needs a restart"),
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Cabin Stove", "Hours a full load burns", "takes effect at once"),
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Cabin Stove", "Logs burning at once", "takes effect at once"),
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Galley Range", "Boiler capacity (units of water)", "needs a restart"),
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Galley Range", "Firewood it holds", "needs a restart"),
            new ModSettingRule("BetterStoves", "com.dixiecapt.sailwind.betterstoves", "Galley Range", "Logs burning at once", "takes effect at once"),
            // Hull repair amounts, plank/pole/pallet physics, cargo condition, and tarp wear affect shared boat, cargo, and tarp state.
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Hammering time", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Planks needed", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Hull repaired per plank", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Plank weight", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood pole", "Pole weight", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood pallet", "Pallet must be nailed to snap cargo", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood pallet", "Cargo must be nailed to move with pallet", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Canvas", "Tarp wearing", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Enable water damage", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Water damage speed", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Drying speed", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Lantern drying as % covered", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Enable fragile cargo", "takes effect at once"),
            // Mismatched prefab index breaks shared hammock spawning and lookup across clients.
            new ModSettingRule("Hanging Hammocks", "fluffyjesus.sailwind.hanginghammock", "3 General", "PrefabIndex", "needs a restart"),
            // PlayerHome claiming, clearing radii and excluded/priced taverns change shared world state.
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Setup", "EnableTavernClaim", "needs a reload"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Setup", "DumpPrefabs", "needs a reload"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Persistence", "PersistTavernItems", "takes effect at once"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Radii", "ClearRadius", "needs a restart"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Radii", "ClearRadiusOverrides", "needs a restart"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Radii", "FurnishRadius", "needs a reload"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Claiming", "ExcludedTaverns", "needs a restart"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Claiming", "PriceOverrides", "needs a restart"),
            // The producer may change on every bubble handoff. Its generation, durations and switches must agree.
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Generation Settings", "Chance an encounter occurs", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Generation Settings", "Minimum encounter chance time", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Generation Settings", "Variation in encounter chance time", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Settings", "Fog encounter duration", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Settings", "Fishing bonanza duration", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Settings", "Intense storm duration", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Types", "Enable flotsam encounters", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Types", "Control SeaLifeMod spawns", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Types", "Enable dense fog encounters", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Types", "Enable fishing bonanza encounters", "restart and rejoin"),
            new ModSettingRule("RandomEncounters", EncounterGuid, "Encounter Types", "Enable intense storm encounters", "restart and rejoin"),
            new ModSettingRule("HooksHangMore", HooksGuid, "Settings", "Knife hangs down", "needs a restart"),
            // Vittles dish capacity, portion energy, preservation and vendor spawns alter shared items and shops.
            new ModSettingRule("Vittles", VittlesGuid, "Skillet and bowls", "Stir-fry holds", "takes effect at once"),
            new ModSettingRule("Vittles", VittlesGuid, "Skillet and bowls", "Energy a bite", "takes effect at once"),
            new ModSettingRule("Vittles", VittlesGuid, "Skillet and bowls", "Sell skillets beside pots", "takes effect on shop load"),
            new ModSettingRule("Vittles", VittlesGuid, "Skillet and bowls", "Sell bowls beside mugs", "takes effect on shop load"),
            new ModSettingRule("Vittles", VittlesGuid, "New foods for sale", "Sell peas and cabbage beside carrots", "takes effect on shop load"),
            new ModSettingRule("Vittles", VittlesGuid, "New foods for sale", "Sell limes beside oranges", "takes effect on shop load"),
            new ModSettingRule("Vittles", VittlesGuid, "New foods for sale", "Sell sea biscuits beside bread", "takes effect on shop load"),
            new ModSettingRule("Vittles", VittlesGuid, "New foods for sale", "Sell the baking sheet, beef, casks, jars and coops", "takes effect on shop load"),
            new ModSettingRule("Vittles", VittlesGuid, "Keeping", "Fruit crates open dried", "takes effect on crate unseal"),
            new ModSettingRule("Vittles", VittlesGuid, "Shop spots (for building the mod)", "Marked shop spots", "takes effect on shop load"),
            // Dizzy.Clothesline dimensions and vendor options alter shared line placement and shop stock.
            new ModSettingRule("Dizzy.Clothesline", ClotheslineGuid, "Line", "Max Length", "takes effect at once"),
            new ModSettingRule("Dizzy.Clothesline", ClotheslineGuid, "Hanging", "Item Spacing", "takes effect at once"),
            new ModSettingRule("Dizzy.Clothesline", ClotheslineGuid, "Hanging", "Hangers", "needs a reload"),
            new ModSettingRule("Dizzy.Clothesline", ClotheslineGuid, "Hanging", "Plants", "needs a reload"),
            // Better Fishing shop stock, salt/stove adjustments and fish price multipliers affect shared stores and economy.
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Settings", "Remove crateable whole fish from stores", "needs a reload"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Settings", "Adjust salt price", "needs a reload"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Settings", "Adjust stove efficiency", "needs a reload"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "templefish", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "sunspot fish", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "tuna", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "blue shimmertail", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "salmon", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "eel", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "blackfin hunter", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "trout", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "north fish", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "swamp snapper", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "blue bubbler", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "fire fish", "needs a restart"),
            new ModSettingRule("Better Fishing", BetterFishingGuid, "Fish Price Multipliers", "gold albacore", "needs a restart"),
        };

        /// <summary>Settings whose host and local values both exist and differ. A setting present on
        /// one side only is not reported: its mod is then missing on the other side (shown with the
        /// mod list), or its value could not be read there (logged by the reader).</summary>
        public static List<ModSettingDiff> CompareSettings(IEnumerable<ModSetting> host, IEnumerable<ModSetting> local)
        {
            var result = new List<ModSettingDiff>();
            if (host == null || local == null) return result;
            var mine = new List<ModSetting>(local);
            foreach (ModSetting theirs in host)
            {
                if (theirs == null) continue;
                ModSettingRule rule = FindRule(theirs.Guid, theirs.Section, theirs.Key);
                if (rule == null) continue; // a row a newer host knows: nothing to compare it with
                ModSetting own = mine.Find(s => s != null && Same(s.Guid, theirs.Guid) && Same(s.Section, theirs.Section) && Same(s.Key, theirs.Key));
                if (own == null || Same(own.Value, theirs.Value) ||
                    (CanonicalRuleValue(rule, own.Value) is string left && left == CanonicalRuleValue(rule, theirs.Value))) continue;
                result.Add(new ModSettingDiff { Rule = rule, Host = theirs.Value ?? "", Local = own.Value ?? "" });
            }
            return result;
        }

        /// <summary>One line per difference, for the menu and the log.</summary>
        public static string DescribeSetting(ModSettingDiff diff) =>
            diff.Rule.Mod + ": \"" + diff.Rule.Key + "\" host " + diff.Host + ", you " + diff.Local +
            " [" + diff.Rule.Section + "], " + diff.Rule.Note;

        private const string EconomyJoinPlanksKey = "Join side by side";

        /// <summary>Skip entries that do not exist in this release of a plugin.</summary>
        internal static bool RemovedSetting(ModSettingRule rule, Version installed) =>
            rule.Guid == EconomyOverhaulGuid && rule.Key == EconomyJoinPlanksKey && installed >= new Version(1, 3) ||
            rule.Guid == NandFixesGuid && (rule.Key == "Rotten albacore fix" && installed >= new Version(1, 5) ||
                rule.Key == "Mooring Rope Fix" && installed < new Version(1, 5));

        private static ModSettingRule EconomySetting(string section, string key) =>
            new ModSettingRule("Economy Overhaul", EconomyOverhaulGuid, section, key, "takes effect at once");

        internal static bool IsEconomyOverhaul124(string version) =>
            version == EconomyOverhaul124Version || version == EconomyOverhaul124Version + ".0";

        internal static bool IsEconomyOverhaul133(string version) =>
            version == EconomyOverhaul133Version || version == EconomyOverhaul133Version + ".0";

        internal static bool IsEconomyOverhaul13OrNewer(string version) =>
            Version.TryParse(version?.Trim(), out var v) && v >= new Version(1, 3);

        internal static bool SupportsEconomyAdapter(string version) =>
            !string.IsNullOrWhiteSpace(version);

        public static ModSettingRule FindRule(string guid, string section, string key)
        {
            foreach (ModSettingRule rule in SimulationSettings)
                if (Same(rule.Guid, guid) && Same(rule.Section, section) && Same(rule.Key, key)) return rule;
            return null;
        }

        internal static string SettingValue(IEnumerable<ModSetting> settings, string guid, string section, string key)
        {
            if (settings == null) return null;
            foreach (var setting in settings)
                if (setting != null && Same(setting.Guid, guid) && Same(setting.Section, section) && Same(setting.Key, key))
                    return setting.Value;
            return null;
        }

        /// <summary>
        /// Pure preview of server settings before computing setting diffs and rule digests.
        /// RandomEncounters takes ownership of an installed Sea Life at plugin startup; that
        /// ownership cannot be safely changed by joining a server.
        /// </summary>
        internal static string PreviewRuntimeServerSettings(
            ModSetting[] remoteSettings,
            List<ModSetting> localSettings,
            bool seaLifeInstalled)
        {
            if (remoteSettings == null || localSettings == null) return null;
            string remoteControl = SettingValue(
                remoteSettings, EncounterGuid, "Encounter Types", "Control SeaLifeMod spawns");
            if (string.IsNullOrEmpty(remoteControl) || !bool.TryParse(remoteControl.Trim(), out bool control))
                return null;

            ModSetting localControl = null;
            for (int i = 0; i < localSettings.Count; i++)
            {
                ModSetting s = localSettings[i];
                if (s != null &&
                    Same(s.Guid, EncounterGuid) &&
                    Same(s.Section, "Encounter Types") &&
                    Same(s.Key, "Control SeaLifeMod spawns"))
                {
                    localControl = s;
                    break;
                }
            }
            if (localControl == null || !bool.TryParse((localControl.Value ?? "").Trim(), out bool localVal) || localVal == control)
                return null;

            // Without the optional Sea Life plugin, encounter control has no effect in either
            // direction: RandomEncounters' startup takeover and whale encounters require that plugin.
            // Match only the comparison snapshot, leaving the actual configuration untouched.
            if (!seaLifeInstalled)
            {
                localControl.Value = control ? "true" : "false";
                return null;
            }

            // Do not change another mod's Harmony patches, coroutines or objects, even if the player
            // proceeds with joining. The failed join or subsequent Solo session must see the original state.
            // The native mod-check scroll reserves two 47-character lines for this reason.
            return "Required: Control SeaLifeMod spawns = " + (control ? "true" : "false") +
                ". Edit RandomEncounters config; restart game.";
        }

        private static string CanonicalRuleValue(ModSettingRule rule, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > ModLimits.MaxTextChars) return null;
            if (Same(rule.Guid, HooksGuid) || Same(rule.Guid, EncounterGuid) && Same(rule.Section, "Encounter Types"))
                return bool.TryParse(value.Trim(), out bool enabled) ? (enabled ? "true" : "false") : null;
            if (Same(rule.Guid, EncounterGuid))
                return int.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return null;
        }

        // Only allowlisted gameplay values enter this digest, in schema order. Equal serialized
        // BepInEx values on different cultures compare identically (as in CompareSettings).
        internal static string RuleDigest(string guid, IEnumerable<ModSetting> rows)
        {
            if (rows == null || !Array.Exists(DedicatedManifestMeta.RuleProfileGuids, g => Same(g, guid))) return null;
            var input = new List<ModSetting>(rows);
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            using (var sha = SHA256.Create())
            {
                writer.Write("Sailwind co-op simulation rules v1");
                foreach (var rule in SimulationSettings)
                {
                    if (!Same(guid, rule.Guid)) continue;
                    ModSetting row = null;
                    foreach (var candidate in input)
                    {
                        if (candidate == null || !Same(candidate.Guid, guid) || !Same(candidate.Section, rule.Section) ||
                            !Same(candidate.Key, rule.Key)) continue;
                        if (row != null) return null;
                        row = candidate;
                    }
                    string value = CanonicalRuleValue(rule, row?.Value);
                    if (value == null) return null;
                    writer.Write(rule.Guid); writer.Write(rule.Section); writer.Write(rule.Key); writer.Write(value);
                }
                writer.Flush();
                return BitConverter.ToString(sha.ComputeHash(stream.ToArray())).Replace("-", "");
            }
        }

        internal static string ClimateSettingsProblem(IEnumerable<ModSetting> host, IEnumerable<ModSetting> local)
        {
            foreach (var rule in SimulationSettings)
            {
                if (!Same(rule.Guid, ClimateGuid)) continue;
                string hostValue = SettingValue(host, rule.Guid, rule.Section, rule.Key);
                string localValue = SettingValue(local, rule.Guid, rule.Section, rule.Key);
                string label = "Climate [" + rule.Section + "] " + rule.Key;
                if (hostValue == null || localValue == null)
                    return "Could not read " + label + " on both machines. Check the installed Climate version.";
                if (!Same(hostValue, localValue))
                    return label + " must match the host (" + hostValue + "). Update your Climate config and restart.";
            }
            return null;
        }

#if !THUNDERSTORE
        internal static string UnloadedDiskCollisionProblem(ModEntry entry, string pluginsRoot)
        {
            if (entry == null || string.IsNullOrEmpty(pluginsRoot) || !Directory.Exists(pluginsRoot))
                return null;
#if !HEADLESS_SERVER
            foreach (var hidden in ReadActiveSuppressedEntries())
                foreach (var plugin in entry.Plugins ?? Array.Empty<ModPlugin>())
                    if (Same(hidden.Key, plugin?.Guid))
                        return "restore temporarily disabled plugin '" + hidden.Key + "' before updating it";
#endif

            try
            {
                if (string.IsNullOrEmpty(entry.Folder))
                {
                    if (entry.Files == null || entry.Files.Length == 0)
                        return null;
                    string name = entry.Files[0].Path;
                    string target = ModPathRules.Resolve(pluginsRoot, name);
                    if (File.Exists(target) || Directory.Exists(target))
                        return "'" + name + "' already exists in the plugins folder";
                    return null;
                }

                string primary = ModPathRules.Resolve(pluginsRoot, entry.Folder);
                string fallback = ModPathRules.Resolve(pluginsRoot, entry.Folder + " (coop)");
                if ((File.Exists(primary) || Directory.Exists(primary)) &&
                    (File.Exists(fallback) || Directory.Exists(fallback)))
                {
                    return "folder '" + entry.Folder + "' already exists in the plugins folder";
                }
            }
            catch
            {
                return "target path could not be verified";
            }

            return null;
        }
#endif

        private static bool Same(string a, string b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

        /// <summary>Files that are never listed: debug symbols and this mod's own marker files.</summary>
        private static bool Skipped(string relative)
        {
            string name = relative.Substring(relative.LastIndexOfAny(new[] { '/', '\\' }) + 1);
            return relative.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(MarkerPrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool Contains(ICollection<string> guids, string guid)
        {
            if (guids == null || guid == null) return false;
            foreach (string item in guids)
                if (string.Equals(item, guid, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
