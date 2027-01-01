using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class ServerModCatalogSnapshot
    {
        public static readonly ServerModCatalogSnapshot Empty = new ServerModCatalogSnapshot();

        public ModEntry[] Entries = Array.Empty<ModEntry>();

        public string EnrichProblemText(string rawDetail)
        {
            if (string.IsNullOrEmpty(rawDetail) || Entries == null || Entries.Length == 0)
                return rawDetail ?? "";

            string enriched = rawDetail;
            for (int i = 0; i < Entries.Length; i++)
            {
                ModPlugin[] plugins = Entries[i]?.Plugins;
                if (plugins == null) continue;
                for (int p = 0; p < plugins.Length; p++)
                {
                    ModPlugin plug = plugins[p];
                    if (plug == null || string.IsNullOrWhiteSpace(plug.Guid)) continue;
                    string guid = plug.Guid.Trim();
                    string name = (plug.Name ?? "").Trim();
                    if (name.Length == 0 || string.Equals(name, guid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    int searchFrom = 0;
                    while (searchFrom < enriched.Length)
                    {
                        int idx = IndexOfGuidToken(enriched, guid, searchFrom);
                        if (idx < 0)
                            break;
                        if (idx > 0 && enriched[idx - 1] == '(')
                        {
                            searchFrom = idx + guid.Length;
                            continue;
                        }

                        int after = idx + guid.Length;
                        while (after < enriched.Length && enriched[after] == ' ')
                            after++;
                        bool hasExplicitVersion = after < enriched.Length && enriched[after] == '(';

                        string friendly = (!hasExplicitVersion && !string.IsNullOrWhiteSpace(plug.Version))
                            ? (name + " v" + plug.Version.Trim() + " (" + guid + ")")
                            : (name + " (" + guid + ")");
                        enriched = enriched.Substring(0, idx) + friendly + enriched.Substring(idx + guid.Length);
                        searchFrom = idx + friendly.Length;
                    }
                }
            }
            return enriched;
        }

        private static int IndexOfGuidToken(string text, string guid, int startIndex)
        {
            int pos = startIndex;
            while (pos >= 0 && pos <= text.Length - guid.Length)
            {
                int idx = text.IndexOf(guid, pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    return -1;

                bool startOk = idx == 0 || !IsGuidTokenChar(text[idx - 1]);
                int end = idx + guid.Length;
                bool endOk = end == text.Length || !IsGuidTokenChar(text[end]) ||
                    (text[end] == '.' && (end + 1 == text.Length || char.IsWhiteSpace(text[end + 1])));
                if (startOk && endOk)
                    return idx;

                pos = idx + 1;
            }
            return -1;
        }

        private static bool IsGuidTokenChar(char c)
            => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-';
    }

    /// <summary>Shared 107/108 metadata. Embedded hosts inspect only the explicitly supplied
    /// loaded plugins. A missing provider never causes this edition to search a game folder.</summary>
    internal sealed partial class ServerModSharing
    {
        private static readonly string[] CoreExcludedGuids =
        {
            "com.sailwind.coop",
            "com.sailwind.coop.devconsole",
        };

        private readonly ServerConfig _config;
        private readonly string _worldDir;
        private readonly Action<string> _log;
        internal Func<string> CatalogOverridesPinProvider;
        private bool _hasExplicitSource;
        private string _explicitPluginsRoot = "";
        private Func<List<LoadedPlugin>> _explicitPluginsProvider;
        private Func<ICollection<string>> _explicitExcludesProvider;
        private Func<List<ModSetting>> _explicitSettingsProvider;

        private ServerModCatalogSnapshot _cached = ServerModCatalogSnapshot.Empty;
        private bool _cacheDirty = true;

        public ServerModSharing(ServerConfig config, string worldDir, Action<string> log = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _worldDir = worldDir ?? "";
            _log = log;
        }

        public void ConfigureExplicitHostPlugins(
            string pluginsRoot,
            Func<List<LoadedPlugin>> pluginsProvider,
            Func<ICollection<string>> excludesProvider,
#if !THUNDERSTORE
            Func<bool> shareEnabledProvider,
#endif
            Func<List<ModSetting>> settingsProvider = null)
        {
            _hasExplicitSource = true;
            _explicitPluginsRoot = pluginsRoot ?? "";
            _explicitPluginsProvider = pluginsProvider;
            _explicitExcludesProvider = excludesProvider;
#if !THUNDERSTORE
            _explicitShareEnabledProvider = shareEnabledProvider;
#endif
            _explicitSettingsProvider = settingsProvider;
            _cacheDirty = true;
        }

        public ServerModCatalogSnapshot GetSnapshot(long nowMs)
        {
            if (_hasExplicitSource)
            {
                if (_cacheDirty)
                {
                    _cached = BuildExplicitSnapshot();
                    _cacheDirty = false;
                }
                return _cached;
            }

#if !THUNDERSTORE
            return GetDirectorySnapshot(nowMs);
#else
            return ServerModCatalogSnapshot.Empty;
#endif
        }

        public ModSetting[] BuildManifestSettings(string serverWorldName, string blockingProblem, ModSetting[] ruleOffers = null, List<ModSetting> sourceSettings = null,
            ServerModCatalogSnapshot catalog = null, List<ModCapabilityEntry> unknownMods = null, bool askUnknownMods = false,
            List<string> prohibitedMods = null, string prohibitedPolicy = DedicatedManifestMeta.ProhibitedPolicyRefuse,
            ModCapabilityEntry[] pinnedMods = null)
        {
            var list = new List<ModSetting>(4);
            string cleanName = (serverWorldName ?? "").Trim();
            if (cleanName.Length > 0)
            {
                list.Add(new ModSetting
                {
                    Guid = DedicatedManifestMeta.MetaGuid,
                    Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.ServerNameKey,
                    Value = ClipText(cleanName),
                });
            }

            string prob = (blockingProblem ?? "").Trim();
            if (prob.Length > 0)
            {
                int offset = 0;
                int part = 0;
                while (offset < prob.Length && part < DedicatedManifestMeta.MaxProblemParts)
                {
                    int len = Math.Min(ModLimits.MaxTextChars, prob.Length - offset);
                    if (offset + len < prob.Length && len > 1 && char.IsHighSurrogate(prob[offset + len - 1]))
                        len--;
                    list.Add(new ModSetting
                    {
                        Guid = DedicatedManifestMeta.MetaGuid,
                        Section = DedicatedManifestMeta.Section,
                        Key = DedicatedManifestMeta.BlockingProblemKeyPrefix + part.ToString(CultureInfo.InvariantCulture),
                        Value = prob.Substring(offset, len),
                    });
                    offset += len;
                    part++;
                }
            }

            if (_config != null && _config.EnforceSimulationConfigs && list.Count < ModLimits.MaxSettings)
            {
                list.Add(new ModSetting
                {
                    Guid = DedicatedManifestMeta.MetaGuid,
                    Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.EnforceSettingsKey,
                    Value = "true",
                });
            }

            string catalogPin = (CatalogOverridesPinProvider?.Invoke() ?? "").Trim();
            if (catalogPin.Length > 0 && list.Count < ModLimits.MaxSettings)
            {
                list.Add(new ModSetting
                {
                    Guid = DedicatedManifestMeta.MetaGuid,
                    Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.CatalogOverridesPinKey,
                    Value = ClipText(catalogPin),
                });
            }

            if (askUnknownMods && unknownMods?.Count > 0)
                list.Add(new ModSetting { Guid = DedicatedManifestMeta.MetaGuid, Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.AskUnknownModsKey, Value = "true" });
            if (ruleOffers != null) list.AddRange(ruleOffers); // reserve bounded v1 offer rows before generic config
            if (catalog != null) list.AddRange(ModCatalog.BuildPlayableOwnerSettings(catalog.Entries));
            var shared = sourceSettings ?? ReadSimulationSettings();
            for (int i = 0; i < shared.Count && list.Count < ModLimits.MaxSettings; ++i) list.Add(shared[i]);
            // Ask is an admission prompt even on older protocol-156 clients. Those clients
            // will silently proceed if an optional filter crowds out all UnknownMods rows.
            if (askUnknownMods && unknownMods != null)
                foreach (var row in DedicatedManifestMeta.PackUnknownMods(unknownMods.ConvertAll(m => ClipText(m.Guid))))
                    if (list.Count < ModLimits.MaxSettings) list.Add(row);
            if (prohibitedMods?.Count > 0)
                AppendProhibitedMods(list, catalog, prohibitedMods, prohibitedPolicy, pinnedMods);
            // An optional release suggestion must never displace a simulation setting.
            if (ModVersions.IsPlainReleaseVersion(_config.ServerModVersion) && list.Count < ModLimits.MaxSettings)
                list.Add(new ModSetting { Guid = DedicatedManifestMeta.MetaGuid, Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.CoopVersionKey, Value = _config.ServerModVersion });
            // Last: a long list of unknown mods must not push out the settings that are compared.
            if (!askUnknownMods && unknownMods != null)
                foreach (ModSetting row in DedicatedManifestMeta.PackUnknownMods(unknownMods.ConvertAll(m => ClipText(m.Guid))))
                    if (list.Count < ModLimits.MaxSettings) list.Add(row);
            return list.Count == 0 ? Array.Empty<ModSetting>() : list.ToArray();
        }

        private void AppendProhibitedMods(List<ModSetting> list, ServerModCatalogSnapshot catalog,
            List<string> prohibitedMods, string policy, ModCapabilityEntry[] pinnedMods)
        {
            var keep = new HashSet<string>(CoreExcludedGuids, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in catalog?.Entries ?? Array.Empty<ModEntry>())
                foreach (var plugin in entry?.Plugins ?? Array.Empty<ModPlugin>())
                    if (plugin?.Guid != null) keep.Add(plugin.Guid.Trim());
            // These requirements can be absent from the shared catalog. A local
            // hard-dependency cascade must not turn them into suppression candidates.
            var protectedExtras = new List<string>();
            foreach (var pin in pinnedMods ?? Array.Empty<ModCapabilityEntry>())
                if (!string.IsNullOrWhiteSpace(pin?.Guid) && keep.Add(pin.Guid.Trim())) protectedExtras.Add(pin.Guid.Trim());
            if (_config.OwnerBoundFinancedCargo && keep.Add(ModCatalog.EconomyOverhaulGuid))
                protectedExtras.Add(ModCatalog.EconomyOverhaulGuid);
            foreach (string spec in _config.RequiredModGuids ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ServerModCompatCoordinator.ParseRequiredSpec(spec, out string guid, out _);
                if (keep.Add(guid)) protectedExtras.Add(guid);
            }
            var extras = prohibitedMods.FindAll(g => !string.IsNullOrWhiteSpace(g) && !keep.Contains(g.Trim()));
            if (extras.Count == 0 || list.Count >= ModLimits.MaxSettings) return;

            var protectedRows = DedicatedManifestMeta.PackProhibitedMods(protectedExtras,
                Math.Max(0, ModLimits.MaxSettings - list.Count - 3), out _, out bool keepComplete,
                DedicatedManifestMeta.ProtectedModsKeyPrefix);
            list.AddRange(protectedRows);

            // Reserve headers before packing. With fewer than three free slots the reader
            // sees only an incomplete declaration. Never evict a simulation or proof row.
            ModSetting Header(string key, string value) => new ModSetting
                { Guid = DedicatedManifestMeta.MetaGuid, Section = DedicatedManifestMeta.Section, Key = key, Value = value };
            var totalRow = Header(DedicatedManifestMeta.ProhibitedModsTotalKey, "");
            var completeRow = Header(DedicatedManifestMeta.ProhibitedModsCompleteKey, "false");
            list.Add(totalRow);
            if (list.Count < ModLimits.MaxSettings) list.Add(completeRow);
            if (list.Count < ModLimits.MaxSettings) list.Add(Header(DedicatedManifestMeta.ProhibitedModsPolicyKey, policy));
            int maxRows = Math.Max(0, ModLimits.MaxSettings - list.Count);
            var rows = DedicatedManifestMeta.PackProhibitedMods(extras, maxRows, out int total, out bool complete);
            totalRow.Value = total.ToString(CultureInfo.InvariantCulture);
            completeRow.Value = complete && keepComplete ? "true" : "false";
            list.AddRange(rows);
        }

        private List<ModSetting> ReadSimulationSettings()
        {
            var list = new List<ModSetting>();
            if (_explicitSettingsProvider != null)
            {
                try
                {
                    var settings = _explicitSettingsProvider();
                    if (settings != null)
                        for (int i = 0; i < settings.Count && list.Count < ModLimits.MaxSettings; ++i) list.Add(settings[i]);
                }
                catch (Exception ex) { _log?.Invoke("[Mods] Could not read embedded host simulation settings: " + ex.Message); }
            }
            else AppendStandaloneSimulationSettings(list);
            return list;
        }

        private void AppendStandaloneSimulationSettings(List<ModSetting> dest)
        {
            if (dest == null || dest.Count >= ModLimits.MaxSettings || _config == null)
                return;

            string configDir = ResolveClientConfigsDirectory();
            if (string.IsNullOrEmpty(configDir) || !Directory.Exists(configDir))
                return;

            var parsedFiles = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (ModSettingRule rule in ModCatalog.SimulationSettings)
            {
                if (dest.Count >= ModLimits.MaxSettings)
                    break;
                if (rule == null || string.IsNullOrEmpty(rule.Guid) || rule.Section == null || string.IsNullOrEmpty(rule.Key))
                    continue;
                if (string.Equals(rule.Section, ModCatalog.RegionsSection, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(rule.Key, ModCatalog.RegionsKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!parsedFiles.TryGetValue(rule.Guid, out Dictionary<string, string> kv))
                {
                    kv = ReadBepInExCfg(configDir, rule.Guid);
                    parsedFiles[rule.Guid] = kv;
                }
                if (kv == null)
                    continue;

                string lookupKey = rule.Section + "\0" + rule.Key;
                if (!kv.TryGetValue(lookupKey, out string val))
                    continue;

                // Both supported NANDFixes releases bind every shared key as bool, default true.
                // At startup BepInEx binds the last exact entry and keeps the default on parse failure.
                if (rule.Guid == ModCatalog.NandFixesGuid && !bool.TryParse(val, out _))
                {
                    _log?.Invoke("[Mods] Invalid NANDFixes boolean for " + rule.Key + ", using default true.");
                    val = "true";
                }

                dest.Add(new ModSetting
                {
                    Guid = ClipText(rule.Guid),
                    Section = ClipText(rule.Section),
                    Key = ClipText(rule.Key),
                    Value = ClipText(val),
                });
            }
        }

        internal string ResolveClientConfigsDirectory()
        {
            if (_config == null)
                return "";

            string baseDir = ResolveManifestBaseDirectory();
            string configured = (_config.ClientConfigsDirectory ?? "").Trim();
            if (configured.Length > 0)
            {
                if (!TryConfineConfigDirectory(baseDir, configured, out string validated, out string reason))
                {
                    _log?.Invoke("[Mods] Rejected ClientConfigsDirectory '" + configured + "': " + reason);
                    return "";
                }
                return validated;
            }

            string localBase = Path.Combine(baseDir, "client_configs");
            if (Directory.Exists(localBase) && TryConfineConfigDirectory(baseDir, localBase, out string validatedBase, out _))
                return validatedBase;

            if (!string.IsNullOrWhiteSpace(_worldDir))
            {
                string worldFull = Path.GetFullPath(_worldDir);
                string localWorld = Path.Combine(worldFull, "client_configs");
                if (Directory.Exists(localWorld) && TryConfineConfigDirectory(worldFull, localWorld, out string validatedWorld, out _))
                    return validatedWorld;
            }

            return "";
        }

        private string ResolveManifestBaseDirectory()
        {
            if (!string.IsNullOrWhiteSpace(_config.ConfigFilePath))
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(_config.ConfigFilePath));
                if (!string.IsNullOrEmpty(dir))
                    return dir;
            }
            if (!string.IsNullOrWhiteSpace(_config.SecondarySaveSearchDir))
                return Path.GetFullPath(_config.SecondarySaveSearchDir);
            if (!string.IsNullOrWhiteSpace(_worldDir))
                return Path.GetFullPath(_worldDir);
            return Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory ?? ".");
        }

        private static bool TryConfineConfigDirectory(string rootDir, string candidateRaw, out string resolved, out string reason)
        {
            resolved = "";
            reason = "";
            if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(candidateRaw))
            {
                reason = "empty path";
                return false;
            }

            string raw = candidateRaw.Trim();
            if (raw.StartsWith("\\\\", StringComparison.Ordinal) ||
                raw.StartsWith("//", StringComparison.Ordinal) ||
                raw.StartsWith("/\\", StringComparison.Ordinal) ||
                raw.StartsWith("\\/", StringComparison.Ordinal))
            {
                reason = "network path is not permitted";
                return false;
            }

            try
            {
                string rootFull = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string full = Path.IsPathRooted(raw)
                    ? Path.GetFullPath(raw)
                    : Path.GetFullPath(Path.Combine(rootFull, raw));
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                StringComparison cmp = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                string rootWithSep = rootFull + Path.DirectorySeparatorChar;
                if (!string.Equals(full, rootFull, cmp) && !full.StartsWith(rootWithSep, cmp))
                {
                    reason = "path escapes server root";
                    return false;
                }

                if (Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    reason = "symlink/reparse point is not permitted";
                    return false;
                }

                resolved = full;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        private Dictionary<string, string> ReadBepInExCfg(string configDir, string guid)
        {
            if (string.IsNullOrEmpty(configDir) || string.IsNullOrEmpty(guid))
                return null;
            string fileName = guid.Trim() + ".cfg";
            if (!ModPathRules.IsSafeName(fileName))
                return null;

            string path = Path.Combine(configDir, fileName);
            if (!File.Exists(path))
                return null;

            try
            {
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 1024 * 1024)
                    return null;

                // BepInEx ConfigDefinition is case-sensitive. Preserve the legacy lookup for other mods.
                bool nandFixes = guid == ModCatalog.NandFixesGuid;
                var map = new Dictionary<string, string>(nandFixes ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                // As in BepInEx ConfigFile.Reload: lines before the first header belong to the
                // empty section, which it writes as []. The client reads the same file that way.
                string currentSection = "";
                foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(rawLine))
                        continue;
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                        continue;
                    if (line[0] == '[' && line[line.Length - 1] == ']')
                    {
                        currentSection = line.Substring(1, line.Length - 2);
                        if (!nandFixes) currentSection = currentSection.Trim();
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (key.Length > 0)
                        map[currentSection + "\0" + key] = val;
                }
                return map;
            }
            catch (Exception ex)
            {
                _log?.Invoke("[Mods] Could not read client config '" + fileName + "': " + ex.Message);
                return null;
            }
        }

        private ServerModCatalogSnapshot BuildExplicitSnapshot()
        {
            if (string.IsNullOrWhiteSpace(_explicitPluginsRoot) || !Directory.Exists(_explicitPluginsRoot) || _explicitPluginsProvider == null)
                return ServerModCatalogSnapshot.Empty;

            try
            {
                List<LoadedPlugin> loaded = _explicitPluginsProvider() ?? new List<LoadedPlugin>();
                ICollection<string> excludes = _explicitExcludesProvider != null
                    ? _explicitExcludesProvider()
                    : CoreExcludedGuids;

                List<ModEntry> entries = ModCatalog.Build(
                    _explicitPluginsRoot,
                    loaded,
                    excludes,
                    msg => _log?.Invoke("[ModSharing] " + msg));

                var snapshot = new ServerModCatalogSnapshot { Entries = entries.ToArray() };
                AttachExplicitSource(snapshot, _explicitPluginsRoot);
                return snapshot;
            }
            catch (Exception ex)
            {
                _log?.Invoke("[ModSharing] Failed to build explicit mod catalog: " + ex.Message);
                return ServerModCatalogSnapshot.Empty;
            }
        }

        partial void AttachExplicitSource(ServerModCatalogSnapshot snapshot, string pluginsRoot);

        private static string ClipText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= ModLimits.MaxTextChars) return s;
            int len = ModLimits.MaxTextChars;
            if (len > 1 && char.IsHighSurrogate(s[len - 1]))
                len--;
            return s.Substring(0, len);
        }
    }
}
