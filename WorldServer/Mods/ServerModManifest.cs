using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

        private readonly Action<string> _log;
        private bool _hasExplicitSource;
        private string _explicitPluginsRoot = "";
        private Func<List<LoadedPlugin>> _explicitPluginsProvider;
        private Func<ICollection<string>> _explicitExcludesProvider;
        private Func<List<ModSetting>> _explicitSettingsProvider;

        private ServerModCatalogSnapshot _cached = ServerModCatalogSnapshot.Empty;
        private bool _cacheDirty = true;

        public ServerModSharing(ServerConfig config, string worldDir, Action<string> log = null)
        {
#if !THUNDERSTORE
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _worldDir = worldDir ?? "";
#endif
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

        public ModSetting[] BuildManifestSettings(string serverWorldName, string blockingProblem)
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

            if (_explicitSettingsProvider != null)
            {
                try
                {
                    var settings = _explicitSettingsProvider();
                    if (settings != null)
                        for (int i = 0; i < settings.Count && list.Count < ModLimits.MaxSettings; i++)
                            list.Add(settings[i]);
                }
                catch (Exception ex) { _log?.Invoke("[Mods] Could not read embedded host simulation settings: " + ex.Message); }
            }

            return list.Count == 0 ? Array.Empty<ModSetting>() : list.ToArray();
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
