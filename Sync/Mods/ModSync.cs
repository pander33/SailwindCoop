using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>What the co-op menu shows about mods. Built once per GUI layout pass.</summary>
    public struct ModSyncView
    {
        public string Text;
        public string ScrollText;
        public string CoopTarget;
        public bool HasDedicatedLocalMods;
        /// <summary>The join is waiting for the player's answer: show the decision buttons.</summary>
        public bool Deciding;
        public bool CanJoinAnyway;
#if !THUNDERSTORE
        public bool CanDownload;
        public string DownloadLabel;
        public bool CanMatchServerMods;
        public string MatchServerModsLabel;
        public string SessionFilterProblem;
#endif
    }

    /// <summary>
    /// The guest's side of the mod check. The step sits between the handshake and the admission to the
    /// world: the WorldServer sends its mod list and admits the client only after
    /// the client answers. A client with the same mods answers by itself; one that lacks some is asked
    /// in the co-op menu and may download them, which ends the session — the loader reads plugins
    /// once at start-up, so the new mods need a game restart.
    ///
    /// <para>Downloaded DLLs run with the player's full rights, so nothing is installed without an
    /// explicit click, and updates replace differing mods in place only when their folder or file holds
    /// no unrelated or excluded plugins. Only adapters that change both sides' shared simulation
    /// require the matching packages. Other differences can be accepted by the guest.</para>
    ///
    /// <para>The file transfer lives in <c>ModSync.Download.cs</c> and is not part of the Thunderstore
    /// edition: every call into it here sits under <c>#if !THUNDERSTORE</c>, and that edition only
    /// compares the lists and tells the player what is missing.</para>
    /// </summary>
    public sealed partial class ModSync
    {
#if !THUNDERSTORE
        private enum Phase { Idle, Deciding, Downloading, Failed, RestartRequired }
#else
        private enum Phase { Idle, Deciding }
#endif

        private static readonly string[] BuiltInExcludes =
        {
            Plugin.Guid,
            "com.sailwind.coop.devconsole",
            HelmVRCompat.Guid,
            "raicuparta.uuvr-legacy",
            "com.skeptic043.sailwind.dropsafety",
            "com.skeptic043.sailwind.easysweeper",
            "skeptic043.sailwind.receiptalert",
            VoyageRecorderCompat.Guid,
            NewBeginningsCompat.Guid,
        };

        /// <summary>Client: leave the session (the argument is the log reason).</summary>
        public Action<string> ClientLeave;
        /// <summary>Client: a decision is waiting in the co-op menu.</summary>
        public Action NeedsAttention;

        private ModRegistrationRecord[] _ruleProof;
        private ModSetting[] _remoteSettings = new ModSetting[0];
        private string _coopTarget = "";
        /// <summary>Dedicated: SHA-256 combined pin of the server's active catalog overrides (empty if none).</summary>
        public string RemoteCatalogOverridesPin { get; private set; } = "";

        // Client.
        private Phase _phase;
#if !THUNDERSTORE
        private bool _downloadAllowed;
        private string _installedNames = "";
        private DedicatedManifestMeta.ProhibitedModsManifest _prohibitedMods;
        private List<string> _serverCatalogGuids = new List<string>();
#endif
        private bool _dedicatedClientActive;
        private string _dedicatedHostLabel = "";
        private Func<bool> _dedicatedIsConnected;
        private Action<ModSyncResultMsg> _dedicatedSendResult;
#if !THUNDERSTORE
        private Action<ModFileRequestMsg> _dedicatedSendFileRequest;
#endif
        private List<ModDiff> _diffs = new List<ModDiff>();
        private List<ModSettingDiff> _settingDiffs = new List<ModSettingDiff>();
        private List<string> _localOnly = new List<string>();
        // Mods that the server reported as unknown, and the rest of _localOnly.
        private List<string> _unknownMods = new List<string>(), _otherLocalOnly = new List<string>();
        private List<string> _unknownGuids = new List<string>();
        private readonly UnknownModConsent _unknownConsent = new UnknownModConsent();
        // The version differences the player last accepted with "Join anyway".
        private string _acceptedDifferences = "";
        /// <summary>The join is an automatic reconnect: nobody may be there to answer the same question again.</summary>
        internal Func<bool> IsAutomaticJoin;
        private readonly DedicatedLocalModNotice _dedicatedLocalMods = new DedicatedLocalModNotice();

        internal bool HasDedicatedLocalModToast => _dedicatedLocalMods.HasPendingToast;
        internal string TakeDedicatedLocalModToast(bool ready, string menu) => _dedicatedLocalMods.TakeToast(ready, menu);
        private string _message = "";
        private string _clientSimulationProblem;
        private bool _simulationChecked;
        private bool _pendingReleaseSeaLifeFromRE;

        /// <summary>Client: true when the mod check finished with identical non-excluded mod assemblies on host and guest.</summary>
        internal bool VerifiedIdenticalMods =>
            ModCatalog.AreModListsIdentical(_simulationChecked, _clientSimulationProblem, _diffs, _localOnly);

#if !THUNDERSTORE
        /// <summary>Client: mods were installed in this run of the game. Joining is pointless until the
        /// game is restarted — the loader has not read them, so the host would offer them again.</summary>
        public bool RestartRequired => _phase == Phase.RestartRequired;
        public bool IsDownloading => _phase == Phase.Downloading;
        /// <summary>The mods installed in this run, for the restart notice.</summary>
        public string InstalledNames => _installedNames;
        /// <summary>A finished install keeps its "restart the game" text across sessions.</summary>
        private bool KeepsPhase => _phase == Phase.RestartRequired;
        private bool AwaitingAnswer => _phase == Phase.Deciding || _phase == Phase.Downloading || _phase == Phase.Failed;
        private bool CanAnswer => _phase == Phase.Deciding || _phase == Phase.Failed;
#else
        private bool KeepsPhase => false;
        private bool AwaitingAnswer => _phase == Phase.Deciding;
        private bool CanAnswer => _phase == Phase.Deciding;
#endif
        private string ActiveHostLabel => _dedicatedClientActive ? _dedicatedHostLabel : "";

        internal ModSync() { }

        private static string PluginsRoot => BepInEx.Paths.PluginPath;

        // Session lifecycle

        public void BeginClient()
        {
            Reset();
            if (!KeepsPhase) { _phase = Phase.Idle; _message = ""; }
        }

        /// <summary>Session teardown. A finished install keeps its "restart the game" text.</summary>
        public void Reset()
        {
#if !THUNDERSTORE
            DropDownload();
            InvalidateDownloadPlanCache();
            InvalidateSessionFilterPlanCache();
            ClearPendingFilterArm();
            _prohibitedMods = null;
            _serverCatalogGuids = new List<string>();
#endif
            ClearDedicatedContext();
            _dedicatedLocalMods.Clear();
            _ruleProof = null;
            _remoteSettings = new ModSetting[0];
            _coopTarget = "";
            _clientSimulationProblem = null;
            RemoteCatalogOverridesPin = "";
            _simulationChecked = false;
            _diffs = new List<ModDiff>();
            _settingDiffs = new List<ModSettingDiff>();
            _localOnly = new List<string>();
            _unknownMods = new List<string>();
            _otherLocalOnly = new List<string>();
            _unknownGuids = new List<string>();
            if (!KeepsPhase) { _phase = Phase.Idle; _message = ""; }
        }

        // Per-frame

        public void Tick()
        {
#if !THUNDERSTORE
            TickTransfers();
            if (TickPendingCheck()) CheckStall();
#else
            TickPendingCheck();
#endif
        }

        private bool TickPendingCheck()
        {
            if (!AwaitingAnswer) return false;
            if (_dedicatedClientActive && _dedicatedIsConnected != null && _dedicatedIsConnected()) return true;
#if !THUNDERSTORE
            DropDownload();
            ClearPendingFilterArm();
#endif
            ClearDedicatedContext();
            _phase = Phase.Idle;
            _message = "The connection ended before the mod check finished.";
            return false;
        }

        // Client

        private void ClearDedicatedContext()
        {
            _dedicatedClientActive = false;
            _dedicatedHostLabel = "";
            _dedicatedIsConnected = null;
            _dedicatedSendResult = null;
            _pendingReleaseSeaLifeFromRE = false;
#if !THUNDERSTORE
            _dedicatedSendFileRequest = null;
#endif
        }

        /// <summary>
        /// Dedicated and embedded clients compare metadata before the final admission check.
        /// Required mismatches reported by the server never offer the optional join action.
        /// </summary>
#if EMBEDDED_OWNER_UNITY_QA
        private bool _cleanDedicatedQaManifest;
        internal bool TakeCleanDedicatedQaCompare()
        {
            bool compared = _cleanDedicatedQaManifest;
            _cleanDedicatedQaManifest = false;
            return compared;
        }
#endif

        public void OnDedicatedManifest(
            ModManifestMsg msg,
            string fallbackHostLabel,
            Func<bool> isConnected,
            Action<ModSyncResultMsg> sendResult
#if !THUNDERSTORE
            , Action<ModFileRequestMsg> sendFileRequest
#endif
        )
        {
#if EMBEDDED_OWNER_UNITY_QA
            _cleanDedicatedQaManifest = false;
#endif
            if (msg == null || KeepsPhase) return;
            _dedicatedLocalMods.Clear();
            _dedicatedClientActive = true;
            _dedicatedIsConnected = isConnected;
            _dedicatedSendResult = sendResult;
#if !THUNDERSTORE
            _dedicatedSendFileRequest = sendFileRequest;
#endif

            string serverName = ModCatalog.SettingValue(
                msg.Settings,
                DedicatedManifestMeta.MetaGuid,
                DedicatedManifestMeta.Section,
                DedicatedManifestMeta.ServerNameKey);
            _dedicatedHostLabel = !string.IsNullOrWhiteSpace(serverName)
                ? serverName.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackHostLabel) ? fallbackHostLabel.Trim() : "dedicated server");

            var problemBuilder = new StringBuilder();
            for (int i = 0; i < DedicatedManifestMeta.MaxProblemParts; i++)
            {
                string part = ModCatalog.SettingValue(
                    msg.Settings,
                    DedicatedManifestMeta.MetaGuid,
                    DedicatedManifestMeta.Section,
                    DedicatedManifestMeta.BlockingProblemKeyPrefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(part))
                    problemBuilder.Append(part);
            }
            string serverProblem = problemBuilder.ToString().Trim();

            _simulationChecked = false;
            _clientSimulationProblem = serverProblem.Length > 0 ? serverProblem : null;
            _remoteSettings = msg.Settings ?? new ModSetting[0];
            _coopTarget = ModVersions.SuggestedRelease(ModCatalog.SettingValue(_remoteSettings,
                DedicatedManifestMeta.MetaGuid, DedicatedManifestMeta.Section, DedicatedManifestMeta.CoopVersionKey), Plugin.Version);
            _ruleProof = null;

            try
            {
                var rawMods = msg.Mods ?? new ModEntry[0];
#if !THUNDERSTORE
                _prohibitedMods = DedicatedManifestMeta.ReadProhibitedMods(_remoteSettings);
                _serverCatalogGuids = new List<string>();
                foreach (var api in msg.HostModApis ?? Array.Empty<ModRegistrationRecord>())
                    if (!string.IsNullOrWhiteSpace(api?.ModGuid)) _serverCatalogGuids.Add(api.ModGuid.Trim());
                _serverCatalogGuids.AddRange(_prohibitedMods.KeepGuids);
                for (int i = 0; i < rawMods.Length; i++)
                {
                    ModPlugin[] rawPlugins = rawMods[i]?.Plugins;
                    if (rawPlugins == null) continue;
                    for (int p = 0; p < rawPlugins.Length; p++)
                    {
                        string g = rawPlugins[p]?.Guid?.Trim();
                        if (!string.IsNullOrEmpty(g)) _serverCatalogGuids.Add(g);
                    }
                }
                InvalidateSessionFilterPlanCache();
#endif
                var excludedSet = new HashSet<string>(Excluded(), StringComparer.OrdinalIgnoreCase);
                var mods = new List<ModEntry>(rawMods.Length);
                var rawIndices = new List<int>(rawMods.Length);
                for (int i = 0; i < rawMods.Length; i++)
                {
                    ModEntry entry = rawMods[i];
                    if (entry == null) continue;
                    if (IsOptionalExcludedEntry(entry, excludedSet, serverProblem))
                        continue;
                    mods.Add(entry);
                    rawIndices.Add(i);
                }
#if !THUNDERSTORE
                DropDownload();
                _downloadAllowed = msg.FilesOffered;
                foreach (ModEntry entry in mods)
                {
                    string problem = ModPathRules.Validate(entry);
                    if (problem == null) continue;
                    Plugin.Logger.LogWarning("[Mods] role=DedicatedClient server mod '" + entry.DisplayName +
                                             "' has an invalid " + problem + "; it cannot be downloaded");
                    entry.Complete = false;
                }
#endif

                List<LoadedPlugin> local = LoadedPlugins();
                _diffs = ModCatalog.Compare(mods, PluginsRoot, local);
                for (int i = 0; i < _diffs.Count; i++)
                    _diffs[i].Index = rawIndices[_diffs[i].Index];
#if !THUNDERSTORE
                InvalidateDownloadPlanCache();
#endif
                _localOnly = ModCatalog.LocalOnly(mods, local, excludedSet);
                var unknownGuids = DedicatedManifestMeta.ReadUnknownMods(msg.Settings);
                _unknownMods = ModCatalog.UnknownNames(unknownGuids, local, excludedSet);
                _unknownGuids = unknownGuids;
                var named = new HashSet<string>(excludedSet, StringComparer.OrdinalIgnoreCase);
                named.UnionWith(unknownGuids);
                // A server without a mod list of its own says nothing about the other mods.
                _otherLocalOnly = rawMods.Length == 0 ? new List<string>() : ModCatalog.LocalOnly(mods, local, named);
                var localSettings = ReadSettings("Client");
                bool seaLifeInstalled = BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(SeaLifeCompat.Guid);
                ModCatalog.PreviewRuntimeServerSettings(
                    _remoteSettings,
                    localSettings,
                    seaLifeInstalled,
                    SeaLifeCompat.CanReleaseFromRandomEncounters(),
                    out _pendingReleaseSeaLifeFromRE);
                _settingDiffs = ModCatalog.CompareSettings(_remoteSettings, localSettings);
#if !THUNDERSTORE
                foreach (var diff in _settingDiffs) _serverCatalogGuids.Add(diff.Rule.Guid);
#endif
                _ruleProof = ModSyncResultMsg.BuildRuleProof(_remoteSettings, guid => ModCatalog.RuleDigest(guid, localSettings), out string profileProblem);
                if (_clientSimulationProblem == null && profileProblem != null)
                {
                    _clientSimulationProblem = profileProblem;
                    foreach (var diff in _settingDiffs)
                        if (diff.Rule.Guid == ModCatalog.EncounterGuid || diff.Rule.Guid == ModCatalog.HooksGuid)
                            _clientSimulationProblem += "\n" + ModCatalog.DescribeSetting(diff);
                }
                RemoteCatalogOverridesPin = ModCatalog.SettingValue(
                    _remoteSettings,
                    DedicatedManifestMeta.MetaGuid,
                    DedicatedManifestMeta.Section,
                    DedicatedManifestMeta.CatalogOverridesPinKey) ?? "";
                if (RemoteCatalogOverridesPin.Length > 0)
                    Plugin.Logger.LogInfo("[Mods] role=DedicatedClient server catalog overrides pin: " +
                        RemoteCatalogOverridesPin.Substring(0, Math.Min(12, RemoteCatalogOverridesPin.Length)));
                bool enforceSettings = string.Equals(
                    ModCatalog.SettingValue(
                        _remoteSettings,
                        DedicatedManifestMeta.MetaGuid,
                        DedicatedManifestMeta.Section,
                        DedicatedManifestMeta.EnforceSettingsKey),
                    "true",
                    StringComparison.OrdinalIgnoreCase);
                if (enforceSettings && _settingDiffs.Count > 0 && string.IsNullOrEmpty(_clientSimulationProblem))
                {
                    var cfgErr = new StringBuilder("Simulation mod settings differ from server: ");
                    for (int i = 0; i < _settingDiffs.Count; i++)
                    {
                        if (i > 0) cfgErr.Append("; ");
                        cfgErr.Append(ModCatalog.DescribeSetting(_settingDiffs[i]));
                    }
                    cfgErr.Append(". Match the server config and reconnect.");
                    _clientSimulationProblem = cfgErr.ToString();
                }
                _simulationChecked = true;

                Count(out int missing, out int different);
                Plugin.Logger.LogInfo("[Mods] role=DedicatedClient server lists " + mods.Count + " mods: " +
                                      missing + " missing, " + different + " different, " + _localOnly.Count + " only here, " + _unknownMods.Count + " unknown to the server");

                bool ask = _unknownMods.Count > 0 && DedicatedManifestMeta.AsksAboutUnknownMods(msg.Settings) &&
                    _unknownConsent.IsNeeded(_dedicatedHostLabel, unknownGuids);
                bool same = missing == 0 && different == 0 && _coopTarget.Length == 0;
                if (_clientSimulationProblem == null && !ask &&
                    (same || (IsAutomaticJoin?.Invoke() == true && _acceptedDifferences == DescribeDifferences())))
                {
                    _phase = Phase.Idle;
                    var text = new StringBuilder();
                    AppendSettings(text);
                    _message = text.ToString();
#if EMBEDDED_OWNER_UNITY_QA
                    bool cleanQaManifest = mods.Count > 0 && _localOnly.Count == 0 && _settingDiffs.Count == 0;
#endif
                    bool proceeded = SendResult(ModSyncDecision.Proceed);
                    if (!proceeded && _clientSimulationProblem != null)
                    {
                        _phase = Phase.Deciding;
                        NeedsAttention?.Invoke();
                        return;
                    }
                    _dedicatedLocalMods.Record(_otherLocalOnly, _unknownMods);
                    ClearDedicatedContext();
#if EMBEDDED_OWNER_UNITY_QA
                    _cleanDedicatedQaManifest = cleanQaManifest && proceeded;
#endif
                    return;
                }

                _phase = Phase.Deciding;
                _message = "";
                NeedsAttention?.Invoke();
            }
            catch (Exception e)
            {
                _simulationChecked = false;
                Plugin.Logger.LogError("[Mods] role=DedicatedClient mod check failed: " + e);
                if (_clientSimulationProblem != null)
                {
                    _phase = Phase.Deciding;
                    NeedsAttention?.Invoke();
                    return;
                }
                _phase = Phase.Idle;
                _diffs = new List<ModDiff>();
                _localOnly = new List<string>();
                _unknownMods = new List<string>();
                _otherLocalOnly = new List<string>();
                _settingDiffs = new List<ModSettingDiff>();
                SendResult(ModSyncDecision.Proceed);
                ClearDedicatedContext();
            }
        }

        internal string WorldSettingsProblem(bool scrambled, bool shuffled)
        {
            if (_clientSimulationProblem != null) return _clientSimulationProblem;
            if (!_simulationChecked && HasRequiredSimulation())
                return "could not verify the required simulation mods on the host";
            if (scrambled)
            {
                string host = ModCatalog.SettingValue(_remoteSettings, ModCatalog.ScrambledSeasGuid, ModCatalog.RegionsSection, ModCatalog.RegionsKey);
                if (string.IsNullOrEmpty(host)) return "the host could not verify its Scrambled Seas region definitions. Update Sailwind Co-op on the host or check regions.json.";
                if (!string.Equals(host, ScrambledSeasCompat.ReadRegionFingerprint(), StringComparison.OrdinalIgnoreCase))
                    return "Scrambled Seas region definitions differ. Use the host's regions.json and rejoin.";
            }
            if (shuffled)
            {
                string host = ModCatalog.SettingValue(_remoteSettings, ModCatalog.ShipShuffleGuid, ShipShuffleCompat.Section, ShipShuffleCompat.Key);
                if (!bool.TryParse(host, out bool enabled)) return "the host could not verify its Ship Shuffle layout setting. Update Sailwind Co-op on the host.";
                if (ShipShuffleCompat.Enabled != enabled)
                    return "this world's Ship Shuffle layout requires General / Enabled = " + enabled.ToString().ToLowerInvariant() + " on the guest. Match the setting and rejoin.";
            }
            return null;
        }

        /// <summary>Menu: join with the mods this machine already has.</summary>
        public void JoinAnyway()
        {
            if (!CanAnswer || _clientSimulationProblem != null) return;
#if !THUNDERSTORE
            DropDownload();
            ClearPendingFilterArm();
#endif
            Count(out int missing, out int different);
            if (!SendResult(ModSyncDecision.Proceed)) return;
            _unknownConsent.Give(_dedicatedHostLabel, _unknownGuids);
            _acceptedDifferences = DescribeDifferences();
            _phase = Phase.Idle;
            var text = new StringBuilder();
            if (missing > 0 || different > 0)
                text.Append("Joined with a different mod set (").Append(missing).Append(" missing, ").Append(different)
                    .Append(" different). Some things may not match the host.");
            AppendSettings(text);
            _message = text.ToString();
            _dedicatedLocalMods.Record(_otherLocalOnly, _unknownMods);
            ClearDedicatedContext();
        }

        private string DescribeDifferences()
        {
            var text = new StringBuilder(_dedicatedHostLabel).Append('\n').Append(_coopTarget);
            foreach (ModDiff diff in _diffs)
                if (diff.Kind != ModDiffKind.Same)
                    text.Append('\n').Append(diff.Kind).Append(' ').Append(diff.Entry?.DisplayName).Append(' ').Append(diff.Detail);
            return text.ToString();
        }

        /// <summary>Menu: do not join.</summary>
        public void Cancel()
        {
            if (!CanAnswer) return;
#if !THUNDERSTORE
            DropDownload();
            ClearPendingFilterArm();
#endif
            _phase = Phase.Idle;
            _message = "";
            SendResult(ModSyncDecision.Abort);
            ClearDedicatedContext();
            ClientLeave?.Invoke("mods-cancelled");
        }

        private bool SendResult(ModSyncDecision decision)
        {
            if (!_dedicatedClientActive) return false;
            if (decision == ModSyncDecision.Proceed && _pendingReleaseSeaLifeFromRE)
            {
                _pendingReleaseSeaLifeFromRE = false;
                if (!SeaLifeCompat.TryReleaseFromRandomEncounters())
                {
                    _clientSimulationProblem = "Could not release Sea Life from RandomEncounters automatically. Set Control SeaLifeMod spawns = false and restart.";
                    Plugin.Logger.LogWarning("[Mods] role=Client failed to release SeaLifeMod from RandomEncounters; refusing proceed.");
                    return false;
                }
            }
            Count(out int missing, out int different);
            try
            {
                var resultMsg = new ModSyncResultMsg
                {
                    Decision = decision,
                    Missing = checked((ushort)missing),
                    Different = checked((ushort)different),
                    // This reply goes out before HelloExtAck publishes the effective features.
                    Features = DedicatedAdmissionFeatures(LocalFeatures),
                    ClientModApis = _ruleProof ?? ModApiRuntime.BuildHandshakeRecords(),
                };
                _dedicatedSendResult?.Invoke(resultMsg);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Mods] role=Client answer not sent: " + e.Message);
                return false;
            }
        }

        private static ModFeatures DedicatedAdmissionFeatures(ModFeatures localFeatures) =>
            localFeatures & ~ModFeatures.PostalExpansion;

        private void Count(out int missing, out int different)
        {
            missing = 0; different = 0;
            foreach (ModDiff diff in _diffs)
            {
                if (diff.Kind == ModDiffKind.Missing) missing++;
                else if (diff.Kind == ModDiffKind.Different) different++;
            }
        }

        // Menu

        public ModSyncView BuildView()
        {
#if !THUNDERSTORE
            var view = new ModSyncView { Text = _message ?? "", DownloadLabel = "Download" };
#else
            var view = new ModSyncView { Text = _message ?? "" };
#endif
#if !THUNDERSTORE
            if (_phase == Phase.Downloading && DownloadProgress(out string progress))
            {
                view.Text = progress;
                return view;
            }
            if (_phase == Phase.RestartRequired)
            {
                // The restart notice at the top of the menu carries the instructions.
                view.Text = _restartPartialNote.Length > 0 ? _restartPartialNote
                    : !string.IsNullOrEmpty(_installedNames) && _restartSuppressedCount > 0
                    ? "Ready to apply on restart: " + _installedNames + " + temporarily disable " + _restartSuppressedCount + " extra mod(s)."
                    : _restartSuppressedCount > 0
                        ? "Server mod filter ready for " + _restartSuppressedServer + " (" + _restartSuppressedCount + " extra mod(s)). Restart to apply."
                        : "Installed, waiting for a game restart: " + _installedNames;
                return view;
            }
#endif
            if (!CanAnswer)
            {
                string details = _dedicatedLocalMods.Details;
                if (details.Length > 0)
                {
                    view.HasDedicatedLocalMods = true;
                    view.Text = string.IsNullOrWhiteSpace(view.Text) ? details : details + "\n\n" + view.Text.Trim();
                }
                return view;
            }

            var text = new StringBuilder();
#if !THUNDERSTORE
            if (_phase == Phase.Failed) text.Append(_message).Append('\n');
#endif
            text.Append("Mod compatibility with ").Append(ActiveHostLabel).Append(':');
            view.CoopTarget = _coopTarget;
            if (_coopTarget.Length > 0)
                text.Append("\nSailwindCoop: you ").Append(Plugin.Version).Append(", server ").Append(_coopTarget)
                    .Append(ModVersions.IsNewer(Plugin.Version, _coopTarget) ? " (downgrade)" : " (update)");
            if (_clientSimulationProblem != null) text.Append('\n').Append(_clientSimulationProblem);
#if !THUNDERSTORE
            EnsureDownloadPlanCache();
#endif
            for (int i = 0; i < _diffs.Count; i++)
            {
                ModDiff diff = _diffs[i];
                if (diff.Kind == ModDiffKind.Same) continue;
                ModEntry entry = diff.Entry;
                text.Append('\n');
                if (diff.Kind == ModDiffKind.Missing)
                {
                    text.Append("  + ").Append(entry.DisplayName).Append(' ')
                        .Append(entry.Plugins.Length > 0 ? entry.Plugins[0].Version : "");
#if !THUNDERSTORE
                    if (GetCachedDiffAction(i, out bool canInstall, out string installProblem))
                    {
                        if (canInstall)
                            text.Append(" (").Append(Megabytes(entry.TotalBytes)).Append(" MB, ").Append(entry.Files.Length)
                                .Append(" files, sha256 ").Append(MainHash(entry)).Append(')');
                        else if (!string.IsNullOrEmpty(installProblem))
                            text.Append(" (install it yourself: ").Append(installProblem).Append(')');
                        else
                            text.Append(" (install it yourself)");
                    }
                    else
#endif
                    text.Append(" (install it yourself)");
                }
                else
                {
                    text.Append("  ~ ").Append(entry.DisplayName).Append(": ").Append(diff.Detail);
#if !THUNDERSTORE
                    if (GetCachedDiffAction(i, out bool canUpdate, out string updateProblem))
                    {
                        if (canUpdate)
                            text.Append(" (update: ").Append(Megabytes(entry.TotalBytes)).Append(" MB, ").Append(entry.Files.Length)
                                .Append(" files, sha256 ").Append(MainHash(entry)).Append(')');
                        else if (!string.IsNullOrEmpty(updateProblem))
                            text.Append(" (update it yourself: ").Append(updateProblem).Append(')');
                        else
                            text.Append(" (update it yourself)");
                    }
                    else
#endif
                    text.Append(" (update it yourself)");
                }
            }
            if (_unknownMods.Count > 0)
                text.Append('\n').Append(DedicatedLocalModNotice.DescribeUnknown(_unknownMods));
            if (_otherLocalOnly.Count > 0)
                text.Append("\nOnly you have: ").Append(string.Join(", ", _otherLocalOnly.ToArray()));
            AppendSettings(text);

            view.Deciding = true;
            view.CanJoinAnyway = _clientSimulationProblem == null;
#if THUNDERSTORE
            Count(out int missingHere, out int differentHere);
            if (missingHere > 0 || differentHere > 0)
                text.Append("\nMatch the server versions in your mod manager, restart and join again.");
            if (view.CanJoinAnyway) text.Append(" \"Join anyway\" joins with the mods you have now.");
#else
            view.CanDownload = CanDownload(out int missingMods, out int updateMods, out long bytes);
            int mods = missingMods + updateMods;
            if (mods > 0)
            {
                string verb = updateMods > 0 ? "Sync " : "Download ";
                view.DownloadLabel = verb + mods + " (" + Megabytes(bytes) + " MB)";
                text.Append(view.CanDownload
                    ? "\nMods run code on your PC with your rights. Download only from a host you trust.\nAfter the download you must RESTART THE GAME and join again."
                    : !_downloadAllowed ? "\nThe host does not offer downloads (ShareMods is off on the host)."
                    : "\nDownloads are disabled in your config (AllowModDownload).");
            }
            PopulateSessionFilterView(ref view, text, mods);
#endif
            view.Text = text.ToString();
            view.ScrollText = BuildScrollPromptText(
                view.CanJoinAnyway
#if !THUNDERSTORE
                , view.CanDownload, mods, view.CanMatchServerMods
#endif
            );
            return view;
        }

        private string BuildScrollPromptText(
            bool canJoinAnyway
#if !THUNDERSTORE
            , bool canDownload, int installableMods, bool canMatchServerMods
#endif
            )
        {
            const int maxWidth = 47;
            var lines = new List<string>(4);
            Count(out int missingMods, out int differentMods);
            // The scroll shows four lines: the version takes a line of its own only where one is free.
            string coop = _coopTarget.Length > 0 ? "Co-op: you " + Plugin.Version + ", server " + _coopTarget : "";
            if (coop.Length > 0)
            {
                if (missingMods == 0 && differentMods == 0 && _unknownMods.Count == 0 && canJoinAnyway)
                {
                    lines.Add(coop);
#if THUNDERSTORE
                    lines.Add("Switch in your mod manager and restart,");
#else
                    lines.Add("Switch via GitHub and restart,");
#endif
                    lines.Add("or join with your current version.");
                    return string.Join("\n", lines.ToArray());
                }
            }
            if (_unknownMods.Count > 0 && missingMods == 0 && differentMods == 0 && (canJoinAnyway || IsUnknownModRefusal(_clientSimulationProblem)))
            {
                lines.Add(FormatCompactList(canJoinAnyway ? "Not verified: " : "Not allowed: ", _unknownMods, maxWidth));
                lines.Add(coop.Length > 0 ? coop : canJoinAnyway ? "This server does not know these mods." : "This server refuses mods it does not know.");
#if !THUNDERSTORE
                if (canMatchServerMods)
                {
                    lines.Add("Disable extra mods for this session below");
                    lines.Add("and restart; your full pack stays intact.");
                    return string.Join("\n", lines.ToArray());
                }
#endif
                lines.Add(canJoinAnyway ? "Others may not see what they change, and what" : "Remove them, restart and join again,");
                lines.Add(canJoinAnyway ? "they add may be lost when you leave." : "or ask the server operator for approval.");
                return string.Join("\n", lines.ToArray());
            }
#if !THUNDERSTORE
            if (_phase == Phase.Failed && !string.IsNullOrEmpty(_message))
            {
                lines.Add(ClipScrollLine(_message, maxWidth));
            }
            else
#endif
            {
                var diffNames = new List<string>();
                int missingCount = 0;
                int diffCount = 0;
                for (int i = 0; i < _diffs.Count; i++)
                {
                    ModDiff d = _diffs[i];
                    if (d.Kind == ModDiffKind.Same) continue;
                    if (d.Kind == ModDiffKind.Missing) missingCount++;
                    else diffCount++;
                    string nm = (d.Entry?.DisplayName ?? "").Trim();
                    if (nm.Length > 0) diffNames.Add(nm);
                }

                string line1;
                if (diffNames.Count > 0)
                {
                    string prefix = missingCount > 0 && diffCount == 0
                        ? "Missing: "
                        : (missingCount == 0 ? "Differs: " : "Mods: ");
                    line1 = FormatCompactList(prefix, diffNames, maxWidth);
                }
                else
                {
                    line1 = ClipScrollLine("Mod check on " + ActiveHostLabel, maxWidth);
                }
                lines.Add(line1);
            }

            if (_clientSimulationProblem != null)
            {
                string problem = FormatRequiredProblemForScroll(_clientSimulationProblem);
                AppendWrappedScrollLines(lines, problem, maxWidth, maxLines: 2);
            }
            else
            {
                lines.Add(_unknownMods.Count > 0
                    ? FormatCompactList("Not verified: ", _unknownMods, maxWidth)
                    : ClipScrollLine(_dedicatedClientActive && _localOnly.Count > 0
                    ? "Only on your client: " + _localOnly.Count + " (F8: list)"
                    : "Optional on " + ActiveHostLabel + " (F8: list)", maxWidth));
            }

            if (coop.Length > 0 && lines.Count <= 2) lines.Insert(0, coop);
            bool twoFooterLines = lines.Count <= 2;
#if THUNDERSTORE
            if (twoFooterLines)
            {
                lines.Add("Match server mods, restart, and rejoin.");
                lines.Add(canJoinAnyway
                    ? "\"Join anyway\" uses your current mods."
                    : "Press F8 for full mod details.");
            }
            else
            {
                lines.Add("Match server mods manually (F8: details).");
            }
#else
            if (canDownload)
            {
                if (twoFooterLines)
                {
                    lines.Add("Mods run code on your PC; trust host only.");
                    lines.Add("Restart Sailwind after install (F8: details).");
                }
                else
                {
                    lines.Add("Trust host only; restart after (F8: details).");
                }
            }
            else if (canMatchServerMods)
            {
                lines.Add("Disable extras for one launch and restart.");
                if (twoFooterLines) lines.Add("Your full pack returns on the next start.");
            }
            else if (installableMods > 0 && !_downloadAllowed)
            {
                if (twoFooterLines)
                {
                    lines.Add("Host does not offer mod downloads.");
                    lines.Add("Install manually or press F8 for full list.");
                }
                else
                {
                    lines.Add("Host offers no downloads (F8: full list).");
                }
            }
            else if (installableMods > 0)
            {
                if (twoFooterLines)
                {
                    lines.Add("Downloads off in config (AllowModDownload).");
                    lines.Add("Enable in config or press F8 for full list.");
                }
                else
                {
                    lines.Add("Enable AllowModDownload or press F8.");
                }
            }
            else
            {
                if (twoFooterLines)
                {
                    lines.Add("Install or update differing mods manually.");
                    lines.Add("Press F8 for full versions and SHA-256 list.");
                }
                else
                {
                    lines.Add("Install manually; press F8 for full list.");
                }
            }
#endif
            return string.Join("\n", lines.ToArray());
        }

        private static bool IsUnknownModRefusal(string problem) =>
            problem != null && problem.StartsWith(DedicatedManifestMeta.UnknownModRefusal, StringComparison.Ordinal);

        private static string FormatRequiredProblemForScroll(string problem)
        {
            string flat = (problem ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (IsUnknownModRefusal(flat))
                return "Not allowed here: " + flat.Substring(DedicatedManifestMeta.UnknownModRefusal.Length);
            if (flat.StartsWith("Missing required mod: ", StringComparison.OrdinalIgnoreCase))
                return "Missing: " + flat.Substring("Missing required mod: ".Length).Trim();
            if (flat.StartsWith("Missing required mods: ", StringComparison.OrdinalIgnoreCase))
                return "Missing: " + flat.Substring("Missing required mods: ".Length).Trim();
            if (flat.StartsWith("Required:", StringComparison.OrdinalIgnoreCase) ||
                flat.StartsWith("Missing", StringComparison.OrdinalIgnoreCase))
                return flat;
            return "Required: " + flat;
        }

        private static void AppendWrappedScrollLines(List<string> into, string text, int maxWidth, int maxLines)
        {
            if (string.IsNullOrEmpty(text) || maxLines <= 0) return;
            string remaining = text.Trim();
            for (int lineIdx = 0; lineIdx < maxLines && remaining.Length > 0; lineIdx++)
            {
                if (remaining.Length <= maxWidth)
                {
                    into.Add(remaining);
                    return;
                }
                if (lineIdx == maxLines - 1)
                {
                    into.Add(ClipScrollLine(remaining, maxWidth));
                    return;
                }
                int split = remaining.LastIndexOf(' ', maxWidth);
                int dotSplit = remaining.LastIndexOf('.', maxWidth - 1);
                if (split <= 0 || (split < maxWidth / 2 && dotSplit > split))
                    split = dotSplit > 0 ? dotSplit + 1 : (split > 0 ? split : maxWidth);
                into.Add(remaining.Substring(0, split).TrimEnd());
                remaining = remaining.Substring(split).TrimStart();
            }
        }

        private static string FormatCompactList(string prefix, List<string> items, int maxWidth)
        {
            if (items == null || items.Count == 0)
                return ClipScrollLine(prefix, maxWidth);

            var sb = new StringBuilder(prefix);
            int included = 0;
            for (int i = 0; i < items.Count; i++)
            {
                string item = items[i];
                int remaining = items.Count - (i + 1);
                string suffix = remaining > 0 ? (" (+" + remaining + " more)") : "";
                string sep = included > 0 ? ", " : "";
                if (included > 0 && sb.Length + sep.Length + item.Length + suffix.Length > maxWidth)
                {
                    int left = items.Count - included;
                    sb.Append(" (+").Append(left).Append(" more)");
                    return ClipScrollLine(sb.ToString(), maxWidth);
                }
                sb.Append(sep).Append(item);
                included++;
            }
            return ClipScrollLine(sb.ToString(), maxWidth);
        }

        private static string ClipScrollLine(string s, int maxWidth)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string flat = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= maxWidth ? flat : (flat.Substring(0, maxWidth - 3) + "...");
        }

        private static bool IsOptionalExcludedEntry(ModEntry entry, HashSet<string> excludedSet, string serverProblem)
        {
            if (entry.Plugins == null || entry.Plugins.Length == 0)
                return false;
            for (int i = 0; i < entry.Plugins.Length; i++)
            {
                string guid = entry.Plugins[i]?.Guid;
                if (string.IsNullOrWhiteSpace(guid))
                    continue;
                if (!excludedSet.Contains(guid.Trim()))
                    return false;
                if (!string.IsNullOrEmpty(serverProblem) &&
                    serverProblem.IndexOf(guid.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool IsEmbeddedHostRequiredSimulationGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return false;
            string g = guid.Trim();
            if (string.Equals(g, ModCatalog.ScrambledSeasGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ShipShuffleGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ShatteredSeasGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ShatteredSeasSmallGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.BetterPortsGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.GaffPackGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ClimateGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.VittlesGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g, ModCatalog.ClotheslineGuid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return (ModCapabilityMap.FeatureFlagsForGuid(g) & RequiredSimulationFeatures) != ModFeatures.None;
        }

#if !THUNDERSTORE
        private static string MainHash(ModEntry entry)
        {
            foreach (ModListFile file in entry.Files)
                if (ModCatalog.IsDll(file.Path)) return ModCatalog.ShortHash(file.Hash);
            return entry.Files.Length > 0 ? ModCatalog.ShortHash(entry.Files[0].Hash) : "";
        }
#endif

        private const ModFeatures RequiredSimulationFeatures = ModFeatures.BetterFishing | ModFeatures.BetterStorm |
            ModFeatures.Climate | ModFeatures.ThrowingHooks | ModFeatures.MissionRework | ModFeatures.EconomicEvents |
            ModFeatures.BetterTradeBook | ModFeatures.CrystalIslesGaff | ModFeatures.BetterPorts | ModFeatures.VittlesSoup |
            ModFeatures.Clothesline | ModFeatures.EconomyOverhaul;

        private static readonly string[] SimulationRequirements =
        {
            EconomyOverhaulCompat.Guid,
            BetterFishingCompat.Guid,
            BetterStormCompat.Guid,
            ModCatalog.ClimateGuid,
            ThrowingHooksCompat.Guid,
            MissionReworkCompat.Guid,
            EconomicEventsCompat.Guid,
            BetterTradeBookCompat.Guid,
            WorldContentCompat.GaffPackGuid,
            WorldContentCompat.BetterPortsGuid,
            BetterStovesCompat.VittlesGuid,
            ClotheslineCompat.Guid,
        };

        private static bool HasRequiredSimulation()
        {
            foreach (string guid in SimulationRequirements)
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(guid, out var info) &&
                    info?.Instance != null && info.Instance.enabled) return true;
            return false;
        }

        private static ModFeatures LocalFeatures =>
            WorldContentCompat.Features |
            (ClotheslineCompat.Ready ? ModFeatures.Clothesline : ModFeatures.None) |
            (MissionReworkCompat.Ready ? ModFeatures.MissionRework : ModFeatures.None) |
            (EconomyOverhaulCompat.TraderVisualsReady ? ModFeatures.EoTraderVisual124 : ModFeatures.None) |
            (EconomyOverhaulCompat.TraderFleetReady ? ModFeatures.EoTraderFleet124 : ModFeatures.None) |
            (EconomyOverhaulCompat.CargoConditionReady ? ModFeatures.EconomyCargoCondition124 : ModFeatures.None) |
            (EconomyOverhaulCompat.OfficeWagesReady ? ModFeatures.EconomyOfficeActions124 : ModFeatures.None) |
            (EconomyOverhaulCompat.Present ? ModFeatures.EconomyOverhaul : ModFeatures.None) |
            (EconomyOverhaulCompat.TradeSalesOn ? ModFeatures.EconomyTradeSales : ModFeatures.None) |
            (EconomyOverhaulCompat.MarketsOn ? ModFeatures.SharedMarkets : ModFeatures.None) |
            (ShipyardExpansionRig.Present ? ModFeatures.ShipyardExpansion : ModFeatures.None) |
            (HooksHangMoreCompat.SyncEnabled ? ModFeatures.HooksHangMore : ModFeatures.None) |
            (SailDamageCompat.SyncEnabled ? ModFeatures.SailDamage : ModFeatures.None) |
            (FurstMateCompat.SyncEnabled ? ModFeatures.FurstMate : ModFeatures.None) |
            (PostalExpansionCompat.SyncEnabled ? ModFeatures.PostalExpansion : ModFeatures.None) |
            BetterStovesCompat.Feature |
            (BoatColorsCompat.SyncEnabled ? ModFeatures.BoatColors : ModFeatures.None) |
            (TentandPlankCompat.SyncEnabled ? ModFeatures.TentandPlank : ModFeatures.None) |
            (SailorsKeepsakesCompat.SyncEnabled ? ModFeatures.SailorsKeepsakes : ModFeatures.None) |
            (PlayerHomeCompat.SyncEnabled ? ModFeatures.PlayerHome : ModFeatures.None) |
            (BetterNpcBoatsCompat.SyncEnabled ? ModFeatures.BetterNpcBoats : ModFeatures.None) |
            (RandomEncountersCompat.SyncEnabled ? ModFeatures.RandomEncounters : ModFeatures.None) |
            (LeopardCompat.SyncEnabled ? ModFeatures.Leopard : ModFeatures.None) |
            (BetterFishingCompat.Ready ? ModFeatures.BetterFishing : ModFeatures.None) |
            (BetterStormCompat.Ready ? ModFeatures.BetterStorm : ModFeatures.None) |
            (AlarmClockCompat.Ready ? ModFeatures.AlarmClock : ModFeatures.None) |
            (ClimateCompat.Ready ? ModFeatures.Climate : ModFeatures.None) |
            (ThrowingHooksCompat.Ready ? ModFeatures.ThrowingHooks : ModFeatures.None) |
            (SailCustomizationCompat.Ready ? ModFeatures.SailCustomization : ModFeatures.None) |
            (RadioCompat.Ready ? ModFeatures.SailwindRadio : ModFeatures.None) |
            (CustomPaintingsCompat.Ready ? ModFeatures.CustomPaintings : ModFeatures.None) |
            (SeaLifeCompat.Enabled ? ModFeatures.SeaLife : ModFeatures.None) |
            (EconomicEventsCompat.Ready ? ModFeatures.EconomicEvents : ModFeatures.None) |
            (BetterTradeBookCompat.Ready ? ModFeatures.BetterTradeBook : ModFeatures.None) |
            ModFeatures.VirtualCrewTrade;

        private void AppendSettings(StringBuilder text)
        {
            if (_settingDiffs.Count == 0) return;
            if (text.Length > 0) text.Append('\n');
            text.Append("Settings that change the shared world differ from the host's (change them in BepInEx/config):");
            foreach (ModSettingDiff diff in _settingDiffs)
                text.Append("\n  ~ ").Append(ModCatalog.DescribeSetting(diff));
        }

        /// <summary>This machine's values of <see cref="ModCatalog.SimulationSettings"/> for the plugins
        /// that are loaded. Read through each plugin's own config by section and key; no reference to
        /// the mods themselves. An entry that cannot be read is left out and logged.</summary>
        internal static List<ModSetting> ReadSettings(string role)
        {
            var list = new List<ModSetting>();
            if (role == "Host")
            {
                if (ScrambledSeasCompat.WorldRegionFingerprint is string regions)
                    list.Add(new ModSetting { Guid = ModCatalog.ScrambledSeasGuid, Section = ModCatalog.RegionsSection, Key = ModCatalog.RegionsKey, Value = regions });
                if ((BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(ModCatalog.ShipShuffleGuid) ||
                     GameState.modData?.ContainsKey(ShipShuffleCompat.SaveKey) == true) && ShipShuffleCompat.HostEnabled is bool enabled)
                    list.Add(new ModSetting { Guid = ModCatalog.ShipShuffleGuid, Section = ShipShuffleCompat.Section, Key = ShipShuffleCompat.Key, Value = enabled.ToString() });
            }
            ReadSettingRules(ModCatalog.SimulationSettings, role, list);
            return list;
        }

        private static void ReadSettingRules(ModSettingRule[] rules, string role, List<ModSetting> list)
        {
            foreach (ModSettingRule rule in rules)
            {
                if (role == "Host" && rule.Guid == ModCatalog.ShipShuffleGuid) continue;
                try
                {
                    if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(rule.Guid, out BepInEx.PluginInfo info) ||
                        ModCatalog.RemovedSetting(rule, info?.Metadata?.Version)) continue;
                    var config = info?.Instance != null ? info.Instance.Config : null;
                    var key = new BepInEx.Configuration.ConfigDefinition(rule.Section, rule.Key);
                    if (config == null || !config.ContainsKey(key))
                    {
                        Plugin.Logger.LogWarning("[Mods] role=" + role + " " + rule.Mod + " is loaded but its setting [" +
                                                 rule.Section + "] " + rule.Key + " was not found; it is not compared");
                        continue;
                    }
                    string value = config[key].GetSerializedValue() ?? "";
                    if (SeaLifeCompat.ReleasedFromRandomEncounters &&
                        rule.Guid == ModCatalog.EncounterGuid &&
                        rule.Section == "Encounter Types" &&
                        rule.Key == "Control SeaLifeMod spawns")
                        value = "false";
                    list.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = value });
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[Mods] role=" + role + " could not read " + rule.Mod + " [" + rule.Section +
                                             "] " + rule.Key + ": " + e.Message);
                }
            }
        }

#if !THUNDERSTORE
        private static string Megabytes(long bytes) =>
            (bytes / (1024f * 1024f)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
#endif

        // Loader

        internal static List<LoadedPlugin> LoadedPlugins()
        {
            var list = new List<LoadedPlugin>();
            foreach (var pair in BepInEx.Bootstrap.Chainloader.PluginInfos)
            {
                BepInEx.PluginInfo info = pair.Value;
                if (info == null || info.Metadata == null || string.IsNullOrEmpty(info.Location)) continue;
                list.Add(new LoadedPlugin
                {
                    Guid = info.Metadata.GUID ?? "",
                    Name = info.Metadata.Name ?? "",
                    Version = info.Metadata.Version != null ? info.Metadata.Version.ToString() : "",
                    Location = info.Location,
                });
            }
            return list;
        }

#if !THUNDERSTORE
        internal static List<ModSessionFilter.DiscoveredPluginMeta> LoadedPluginMetas()
        {
            var list = new List<ModSessionFilter.DiscoveredPluginMeta>();
            foreach (var pair in BepInEx.Bootstrap.Chainloader.PluginInfos)
            {
                BepInEx.PluginInfo info = pair.Value;
                if (info == null || info.Metadata == null || string.IsNullOrEmpty(info.Location)) continue;
                var meta = new ModSessionFilter.DiscoveredPluginMeta
                {
                    Guid = info.Metadata.GUID ?? "",
                    Name = info.Metadata.Name ?? "",
                    Version = info.Metadata.Version != null ? info.Metadata.Version.ToString() : "",
                    AssemblyPath = info.Location,
                };
                if (info.Dependencies != null)
                {
                    foreach (BepInEx.BepInDependency dep in info.Dependencies)
                    {
                        if (dep == null) continue;
                        if ((dep.Flags & BepInEx.BepInDependency.DependencyFlags.HardDependency) == 0) continue;
                        string depGuid = (dep.DependencyGUID ?? "").Trim();
                        if (depGuid.Length > 0) meta.HardDependencies.Add(depGuid);
                    }
                }
                if (info.Incompatibilities != null)
                {
                    foreach (BepInEx.BepInIncompatibility inc in info.Incompatibilities)
                    {
                        string incGuid = (inc?.IncompatibilityGUID ?? "").Trim();
                        if (incGuid.Length > 0) meta.Incompatibilities.Add(incGuid);
                    }
                }
                list.Add(meta);
            }
            return list;
        }
#endif

        /// <summary>GUIDs that are never listed, compared or offered: this mod itself and the
        /// personal ones named in the config (a UI translator is nobody else's business).</summary>
        internal static List<string> Excluded()
        {
            var list = new List<string>(BuiltInExcludes);
            string configured = Plugin.Cfg.ModSyncExclude.Value ?? "";
            foreach (string part in configured.Split(',', ';', ' ', '\t'))
                if (part.Length > 0) list.Add(part);
            return list;
        }
    }
}
