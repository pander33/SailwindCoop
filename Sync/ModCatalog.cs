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
        internal const string ShatteredSeasGuid = "com.TheOriginOfAllEvil.ShatteredSeas";
        internal const string ShatteredSeasSmallGuid = "com.TheOriginOfAllEvil.riverSloop";
        internal const string BetterPortsGuid = "com.winter.betterports";
        internal const string GaffPackGuid = "com.TheOriginOfAllEvil.S_Topsail1";
        internal const string VittlesGuid = "com.dixiecapt.sailwind.vittles";
        internal const string ClotheslineGuid = "com.dizzy.sailwind.clothesline";
        internal const string BetterFishingGuid = "com.raddude.betterfishing";
        internal const string RegionsSection = "Shared world";
        internal const string RegionsKey = "regions.json";


        // Optional package evidence in the existing settings envelope. Not a simulation
        // requirement, a download entry, or a new wire capability.
        internal const string KemyFurnitureGuid = "com.kemy.kemyfurniture";
        internal const string KemyBundleName = "kemyfurnitureassets";
        private const string KemyPackageSection = "Content package";
        private const string KemyBundleKey = "Furniture bundle v1";
        private const string BundleMissing = "missing";
        private const string BundleUnknown = "unknown";

        internal static ModSetting KemyBundleEvidence(IEnumerable<ModEntry> listedMods, LoadedPlugin plugin)
        {
            // Respect the host's normal mod exclusions/share scope.
            if (plugin == null || !ListsKemy(listedMods)) return null;
            return new ModSetting
            {
                Guid = KemyFurnitureGuid, Section = KemyPackageSection, Key = KemyBundleKey,
                Value = ReadKemyBundle(plugin),
            };
        }

        internal static string KemyPackageAdvisory(IEnumerable<ModEntry> listedMods,
            IEnumerable<ModSetting> hostSettings, LoadedPlugin localPlugin, out bool needsChoice)
        {
            needsChoice = false;
            if (!ListsKemy(listedMods)) return null;
            string hostEvidence = null;
            int matches = 0;
            if (hostSettings != null)
                foreach (ModSetting row in hostSettings)
                    if (row != null && Same(row.Guid, KemyFurnitureGuid) && Same(row.Section, KemyPackageSection) &&
                        Same(row.Key, KemyBundleKey))
                    {
                        matches++;
                        hostEvidence = row.Value;
                    }

            string local = ReadKemyBundle(localPlugin);
            const string install = "Put the official kemyfurnitureassets file next to KemyFurniture.dll, restart Sailwind, then rejoin the same host from Co-op.";
            const string prefix = "Kemy's Furniture: ";
            if (matches == 1 && hostEvidence == BundleMissing)
            {
                needsChoice = true;
                return prefix + "the host is missing its furniture asset file. The host should reinstall the matching package, restart Sailwind, and reopen the same world.";
            }
            if (matches != 1 || !ValidKemyBundleEvidence(hostEvidence))
            {
                // Older hosts send no proof. Do not insert a new wait into the
                // original join even when local on-disk files look incomplete.
                const string unreported = "the host did not provide verifiable furniture asset information.";
                return prefix + unreported + (local == BundleMissing
                    ? " Your furniture asset file is missing. " + install
                    : " Use the same official package on both games. Older Co-op hosts do not report this check.");
            }
            if (local == BundleMissing)
            {
                needsChoice = true;
                return prefix + "your furniture asset file is missing. " + install;
            }
            if (local == BundleUnknown)
                return prefix + "your furniture asset file could not be verified. " + install;
            if (!string.Equals(hostEvidence, local, StringComparison.Ordinal))
            {
                needsChoice = true;
                return prefix + "your furniture asset file differs from the host's. Use the same official package on both games. " + install;
            }
            return null;
        }

        internal static string KemyShelfRepairHint(int slot, string hostName, string localName, bool localKemyLoaded)
        {
            const string shelf = "451 shelf M scroll";
            if (!localKemyLoaded || slot != 451 || hostName != shelf || localName != shelf) return null;
            // Keep this conditional: the world manifest does not prove which
            // Co-op version the host is running or why the shelf differs.
            return "If the host is on Sailwind Co-op 0.14.1, update the host to 0.14.2 and fully restart Sailwind. " +
                "Make sure both games use the same Kemy's Furniture package, then select Retry";
        }

        private static bool ListsKemy(IEnumerable<ModEntry> listedMods)
        {
            if (listedMods == null) return false;
            foreach (ModEntry entry in listedMods)
                if (entry?.Plugins != null)
                    foreach (ModPlugin plugin in entry.Plugins)
                        if (plugin != null && Same(plugin.Guid, KemyFurnitureGuid)) return true;
            return false;
        }

        private static string ReadKemyBundle(LoadedPlugin plugin)
        {
            if (plugin == null || !Same(plugin.Guid, KemyFurnitureGuid)) return BundleMissing;
            if (plugin.Version != "1.8.0") return BundleUnknown;
            try
            {
                if (string.IsNullOrEmpty(plugin.Location) || !Path.IsPathRooted(plugin.Location)) return BundleUnknown;
                // Kemy 1.8.0 resolves from Assembly.Location, not from a fixed
                // BepInEx folder. No host-provided path participates in this read.
                // This describes on-disk bytes; repair requires restarting Unity.
                string bundle = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(plugin.Location)), KemyBundleName);
                using (var stream = new FileStream(bundle, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long size = stream.Length;
                    if (size <= 0 || size > ModLimits.MaxFileBytes) return BundleUnknown;
                    using (var sha = SHA256.Create())
                        return size.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
                            BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                }
            }
            catch (FileNotFoundException) { return BundleMissing; }
            catch (DirectoryNotFoundException) { return BundleMissing; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                                      e is ArgumentException || e is NotSupportedException)
            { return BundleUnknown; }
        }

        private static bool ValidKemyBundleEvidence(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > ModLimits.MaxTextChars) return false;
            int colon = value.IndexOf(':');
            if (colon <= 0 || value.Length - colon - 1 != 64 ||
                !int.TryParse(value.Substring(0, colon), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int size) ||
                size <= 0 || size > ModLimits.MaxFileBytes ||
                value.Substring(0, colon) != size.ToString(System.Globalization.CultureInfo.InvariantCulture)) return false;
            for (int i = colon + 1; i < value.Length; ++i)
                if ((value[i] < '0' || value[i] > '9') && (value[i] < 'A' || value[i] > 'F')) return false;
            return true;
        }

        /// <summary>Files this mod writes into another mod's folder start with this; never listed.</summary>
        public const string MarkerPrefix = ".coop-";
#if !THUNDERSTORE
        public const string MarkerFile = MarkerPrefix + "installed.json";
#endif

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
        /// name the receiver would refuse) is still listed, with its DLLs only, so a client can at
        /// least compare versions.
        /// </summary>
        public static List<ModEntry> Build(string pluginsRoot, IEnumerable<LoadedPlugin> plugins,
                                           ICollection<string> excludedGuids, Action<string> log)
        {
            var units = new SortedDictionary<string, List<LoadedPlugin>>(StringComparer.OrdinalIgnoreCase);
            var excludedUnits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LoadedPlugin plugin in plugins)
            {
                if (!TryUnit(pluginsRoot, plugin.Location, out string folder, out string relative)) continue;
                string key = folder.Length > 0 ? folder + "/" : relative;
                if (Contains(excludedGuids, plugin.Guid)) excludedUnits.Add(key);
                if (!units.TryGetValue(key, out var list)) units[key] = list = new List<LoadedPlugin>();
                list.Add(plugin);
            }

            var result = new List<ModEntry>();
            foreach (var unit in units)
            {
                if (excludedUnits.Contains(unit.Key)) continue;
                if (result.Count >= ModLimits.MaxMods)
                {
                    log?.Invoke("mod list is full (" + ModLimits.MaxMods + "); '" + unit.Key + "' is not listed");
                    continue;
                }
                try
                {
                    bool isFolder = unit.Key.EndsWith("/");
                    ModEntry entry = isFolder
                        ? BuildFolder(pluginsRoot, unit.Key.TrimEnd('/'), unit.Value.Exists(p => Same(p.Guid, ScrambledSeasGuid)), log)
                        : BuildSingle(pluginsRoot, unit.Key);
                    if (entry == null) continue;
                    unit.Value.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
                    int count = Math.Min(unit.Value.Count, ModLimits.MaxPluginsPerMod);
                    entry.Plugins = new ModPlugin[count];
                    for (int i = 0; i < count; i++)
                        entry.Plugins[i] = new ModPlugin { Guid = unit.Value[i].Guid, Name = unit.Value[i].Name, Version = unit.Value[i].Version };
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

        private static ModEntry BuildSingle(string pluginsRoot, string fileName)
        {
            if (!ModPathRules.IsSafeName(fileName)) return null;
            var info = new FileInfo(Path.Combine(pluginsRoot, fileName));
            if (!info.Exists || info.Length > ModLimits.MaxFileBytes) return null;
            return new ModEntry
            {
                Folder = "",
                Complete = true,
                Files = new[] { new ModListFile { Path = fileName, Size = (int)info.Length, Hash = HashFile(info.FullName) } },
            };
        }

        private static ModEntry BuildFolder(string pluginsRoot, string folder, bool scrambledSeas, Action<string> log)
        {
            if (!ModPathRules.IsSafeName(folder)) return null;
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
                // Comparison-only entries keep just the DLLs: that is all the diff reads.
                if (reason != null && (!IsDll(order[i]) || !ModPathRules.IsSafeRelativePath(order[i]) ||
                                       orderSizes[i] > ModLimits.MaxFileBytes)) continue;
                files.Add(new ModListFile
                {
                    Path = order[i],
                    Size = (int)orderSizes[i],
                    Hash = HashFile(Path.Combine(root, order[i].Replace('/', Path.DirectorySeparatorChar))),
                });
            }
            entry.Files = files.ToArray();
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
                    if (!string.Equals(mine.Version, plugin.Version, StringComparison.Ordinal) && diff.Detail.Length == 0)
                        diff.Detail = "host " + plugin.Version + ", you " + mine.Version;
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
                    diff.Detail = FixedFolderDifference(entry, pluginsRoot) ??
                        (SameDlls(entry, pluginsRoot, anchor) ? "" : "same version, different build");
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

        private static bool SameDlls(ModEntry entry, string pluginsRoot, LoadedPlugin anchor)
        {
            if (anchor == null || !TryUnit(pluginsRoot, anchor.Location, out string folder, out string relative)) return true;
            string anchorName = Path.GetFileName(anchor.Location);
            foreach (ModListFile file in entry.Files)
            {
                if (!IsDll(file.Path)) continue;
                try
                {
                    // The same mod may be laid out differently here (another folder name, a lone DLL
                    // in the root, a renamed file), so the loaded plugin DLL is the fallback.
                    string path = null;
                    if (folder.Length > 0 && !string.IsNullOrEmpty(entry.Folder))
                    {
                        path = ModPathRules.Resolve(Path.Combine(pluginsRoot, folder), file.Path);
                        if (!File.Exists(path)) path = null;
                    }
                    if (path == null && (string.IsNullOrEmpty(entry.Folder) ||
                        string.Equals(Path.GetFileName(file.Path.Replace('/', Path.DirectorySeparatorChar)), anchorName,
                                      StringComparison.OrdinalIgnoreCase)))
                        path = anchor.Location;
                    if (path == null || !File.Exists(path) || new FileInfo(path).Length != file.Size) return false;
                    if (!Equal(HashFile(path), file.Hash)) return false;
                }
                catch { return false; }
            }
            return true;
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
                if (!Same(entry.Folder, folder))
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
                        if (local.Length != host.Size || !Equal(HashFile(path), host.Hash)) return "different " + kind + ": " + bundle;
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

        private static bool IsScrambledSeasExport(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            return (Same(extension, ".json") || Same(extension, ".xml")) &&
                (name.StartsWith("scramble_", StringComparison.OrdinalIgnoreCase) ||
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
            // On: hides every game NPC boat (the ones the host streams) and sails its own traders.
            new ModSettingRule("Economy Overhaul", "DogEggz.EconomyOverhaul", "Traders", "Visible traders", "takes effect at once"),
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
            // Hull repair amounts, cargo condition, and tarp wear affect shared boat, cargo, and tarp state.
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Hammering time", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Planks needed", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Wood plank", "Hull repaired per plank", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Canvas", "Tarp wearing", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Enable water damage", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Water damage speed", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Drying speed", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Lantern drying as % covered", "takes effect at once"),
            new ModSettingRule("Tent and Plank", "DogEggz.TentandPlank", "Cargo", "Enable fragile cargo", "takes effect at once"),
            // PlayerHome claiming, clearing radii and excluded/priced taverns change shared world state.
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Setup", "EnableTavernClaim", "needs a reload"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Setup", "DumpPrefabs", "needs a reload"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Persistence", "PersistTavernItems", "takes effect at once"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Radii", "ClearRadius", "needs a restart"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Radii", "ClearRadiusOverrides", "needs a restart"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Radii", "FurnishRadius", "needs a reload"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Claiming", "ExcludedTaverns", "needs a restart"),
            new ModSettingRule("Player Home", "com.yourname.playerhome", "Claiming", "PriceOverrides", "needs a restart"),
            // Controls whether SeaLifeMod's autonomous whale spawner is disabled in favor of RandomEncounters.
            new ModSettingRule("RandomEncounters", "com.raddude.randomencounters", "Encounter Types", "Control SeaLifeMod spawns", "needs a restart"),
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
                if (own == null || Same(own.Value, theirs.Value)) continue;
                result.Add(new ModSettingDiff { Rule = rule, Host = theirs.Value ?? "", Local = own.Value ?? "" });
            }
            return result;
        }

        /// <summary>One line per difference, for the menu and the log.</summary>
        public static string DescribeSetting(ModSettingDiff diff) =>
            diff.Rule.Mod + ": \"" + diff.Rule.Key + "\" host " + diff.Host + ", you " + diff.Local +
            " [" + diff.Rule.Section + "], " + diff.Rule.Note;

        public static ModSettingRule FindRule(string guid, string section, string key)
        {
            foreach (ModSettingRule rule in SimulationSettings)
                if (Same(rule.Guid, guid) && Same(rule.Section, section) && Same(rule.Key, key)) return rule;
            return null;
        }

        internal static string SettingValue(IEnumerable<ModSetting> settings, string guid, string section, string key)
        {
            foreach (var setting in settings)
                if (setting != null && Same(setting.Guid, guid) && Same(setting.Section, section) && Same(setting.Key, key))
                    return setting.Value;
            return null;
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
