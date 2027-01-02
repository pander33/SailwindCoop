using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The file transfer half of <see cref="ModSync"/>: the WorldServer streams the files of a mod the
    /// client lacks, the client stages, checks and installs them. Full edition only; the Thunderstore edition
    /// does not compile this file and <c>ModSync.cs</c> calls into it only under <c>#if !THUNDERSTORE</c>.
    /// </summary>
    public sealed partial class ModSync
    {
        private const float StallSeconds = 20f;
        private const ushort CancelIndex = ushort.MaxValue;

        private ModDownload _download;
        private string _activeStagingDir;
        private float _lastDataTime;
        private float _downloadStartedAt;
        private bool _leaveAfterInstall;
        private ushort _nextTransferId = 1;
        private readonly HashSet<ushort> _retiredTransferIds = new HashSet<ushort>();

        // One-shot session filter state (Full edition only).
        private ModSessionFilter.FilterPlan _cachedSessionFilterPlan;
        private bool _sessionFilterPlanValid;
        private string _sessionFilterExcludeValue = "";
        private bool _armSessionFilterOnCommit;
        private string _armedServerLabel = "";
        private int _restartSuppressedCount;
        private string _restartSuppressedServer = "";
        private string _restartPartialNote = "";

        public int RestartSuppressedCount => _restartSuppressedCount;
        public string RestartSuppressedServer => _restartSuppressedServer;
        public string RestartPartialNote => _restartPartialNote;
        public static bool CanAutoRelaunch => ModPendingUpdates.CanRelaunchHelper();

        private static string SessionFiltersRoot => ModSessionFilter.SessionFiltersRoot(BepInEx.Paths.CachePath);
        private static string StagedSessionFilterRoot => Path.Combine(PendingRoot, "session-filter-staged");

        private static string _relaunchSessionToken;
        private static string _relaunchStagedFilterPath;
        private static string _relaunchTargetFilterPath;
        private static List<string> _relaunchSuppressGuids;
        private static List<string> _relaunchKeepGuids;
        private static string _relaunchServerLabel;

        private struct DiffActionInfo
        {
            public bool Actionable;
            public string Problem;
        }

        private bool _planCacheValid;
        private string _planCacheExcludeValue = "";
        private List<ModDownloadPlan> _cachedPlans = new List<ModDownloadPlan>();
        private DiffActionInfo[] _cachedDiffActions = new DiffActionInfo[0];
        private int _cachedMissingCount;
        private int _cachedUpdateCount;
        private long _cachedDownloadBytes;

        private static string StagingRoot => Path.Combine(Path.Combine(BepInEx.Paths.CachePath, "SailwindCoop"), "modsync");
        private static string PendingRoot => Path.Combine(Path.Combine(BepInEx.Paths.CachePath, "SailwindCoop"), "modsync-pending");
        internal static string PendingUpdatesRoot => PendingRoot;

        // Resolve from this running game at both staging and exit. A copied queue
        // cannot authorize patcher replacement in an external manager profile.
        internal static string ManualPatcherPath =>
            !Runtime.CoopPaths.OutsideGameFolder &&
            ModPendingUpdates.TryResolveManualPatcherPath(BepInEx.Paths.GameRootPath, BepInEx.Paths.BepInExRootPath,
                PluginsRoot, out string path) ? path : null;

        /// <summary>Null when nothing restores the plugins folder at launch.</summary>
        internal static string OverridesRoot => ManagedModOverrides.IsRestoringProfile(BepInEx.Paths.BepInExRootPath)
            ? ManagedModOverrides.RootUnder(BepInEx.Paths.CachePath) : null;

        private static bool _relaunchOnExit;
        private static bool _manualFilterOnExit;

        public static void RequestRelaunchOnExit()
        {
            _relaunchOnExit = true;
            _manualFilterOnExit = false;
        }

        /// <summary>
        /// Called when the player explicitly clicks "Quit game" instead of "Restart game now" while a
        /// token-bound session filter was armed, converting it to a manual one-shot filter so starting
        /// the game via Steam or Dizzy Mod Synchronizer still applies it once.
        /// </summary>
        public static void SwitchArmedFilterToManualForQuit()
        {
            _relaunchOnExit = false;
            _manualFilterOnExit = true;
        }

        public static void PrepareRestoreAllMods(bool relaunch)
        {
            // Other copies own their token files. Only a manual filter could be
            // picked up by our untagged launch.
            ClearStaticRelaunchFilter();
            Environment.SetEnvironmentVariable(ModSessionFilter.EnvSessionToken, null);
            if (Directory.Exists(SessionFiltersRoot))
            {
                using var lease = ManagedModOverrides.LockProfile(SessionFiltersRoot);
                File.Delete(ModSessionFilter.ManualFilePath(SessionFiltersRoot));
            }
            _relaunchOnExit = relaunch;
        }

        private static void ClearStaticRelaunchFilter()
        {
            try
            {
                if (!string.IsNullOrEmpty(_relaunchStagedFilterPath) && File.Exists(_relaunchStagedFilterPath))
                    File.Delete(_relaunchStagedFilterPath);
            }
            catch { }
            _relaunchSessionToken = null;
            _relaunchStagedFilterPath = null;
            _relaunchTargetFilterPath = null;
            _relaunchSuppressGuids = null;
            _relaunchKeepGuids = null;
            _relaunchServerLabel = null;
        }

        public static void FlushPendingUpdatesOnExit()
        {
            if (System.Threading.Interlocked.Exchange(ref _exitFlushed, 1) != 0) return;
            string relaunchExe = null;
            if (_relaunchOnExit)
            {
                try { relaunchExe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName; }
                catch { relaunchExe = null; }
            }
            if (!_relaunchOnExit && !_manualFilterOnExit && CanAutoRelaunch)
                ClearStaticRelaunchFilter();
            if (_relaunchStagedFilterPath != null)
            {
                try
                {
                    // Start the TTL when leaving the game. A player can spend longer than
                    // the TTL saving a world or waiting for the self-updater.
                    bool manual = string.IsNullOrEmpty(relaunchExe) || !CanAutoRelaunch;
                    ModSessionFilter.WriteStagedFilter(_relaunchStagedFilterPath, _relaunchSessionToken,
                        _relaunchServerLabel, _relaunchSuppressGuids, _relaunchKeepGuids,
                        ModSessionFilter.UtcNowUnixSeconds(), manual);
                    _relaunchTargetFilterPath = manual
                        ? ModSessionFilter.ManualFilePath(SessionFiltersRoot)
                        : ModSessionFilter.TokenFilePath(SessionFiltersRoot, _relaunchSessionToken);
                    if (manual) _relaunchSessionToken = null;
                }
                catch (Exception e)
                {
                    ClearStaticRelaunchFilter();
                    Plugin.Logger?.LogWarning("[Mods] Could not stage session filter on exit: " + e.Message);
                }
            }
            string preloader = Runtime.CoopPaths.OutsideGameFolder
                ? Path.Combine(Path.Combine(BepInEx.Paths.BepInExRootPath, "core"), "BepInEx.Preloader.dll") : null;
            string extraArgs = _relaunchOnExit
                ? ModPendingUpdates.CollectPreservedRelaunchArgs(Environment.GetCommandLineArgs())
                : null;
            ModPendingUpdates.LaunchOnExit(
                PendingRoot,
                PluginsRoot,
                msg => Plugin.Logger?.LogInfo("[Mods] " + msg),
                relaunchExe,
                preloader,
                _relaunchOnExit ? _relaunchSessionToken : null,
                _relaunchStagedFilterPath,
                _relaunchTargetFilterPath,
                extraArgs,
                ManualPatcherPath);
        }

        private static int _exitFlushed;

        /// <summary>Menu: download every missing or updatable differing mod the host offers.</summary>
        public void Download()
        {
            ClearPendingFilterArm();
            StartDownloadInternal(armSessionFilter: false);
        }

        /// <summary>Menu: suppress server-prohibited extra mods (and sync server mods first if needed).</summary>
        public void MatchServerMods()
        {
            if (_phase != Phase.Deciding && _phase != Phase.Failed) return;
            EnsureDownloadPlanCache();
            ModSessionFilter.FilterPlan plan = EnsureSessionFilterPlan();
            if (plan == null || !plan.CanSuppress || !ModSessionFilter.IsCapabilityReady ||
                ModSessionFilter.LastError.Length > 0) return;

            bool needsDownload = _cachedPlans.Count > 0 && _downloadAllowed && Plugin.Cfg.AllowModDownload.Value;
            if (needsDownload)
            {
                _armSessionFilterOnCommit = true;
                _armedServerLabel = ActiveHostLabel;
                StartDownloadInternal(armSessionFilter: true);
                return;
            }

            try
            {
                ArmSessionFilterStaged(ActiveHostLabel, plan.SuppressGuids, plan.KeepGuids);
                _installedNames = "";
                _restartSuppressedCount = plan.SuppressGuids.Count;
                _restartSuppressedServer = ActiveHostLabel;
                _restartPartialNote = "";
                _phase = Phase.RestartRequired;
                _message = "Server mod filter ready for " + ActiveHostLabel + " (" + _restartSuppressedCount +
                           " extra mod(s) will be temporarily disabled on next launch). Restart Sailwind and join again.";
                Plugin.Logger.LogInfo("[Mods] role=Client " + _message);
                SendResult(ModSyncDecision.Abort);
                _dedicatedClientActive = false;
                _leaveAfterInstall = true;
            }
            catch (Exception e)
            {
                ClearPendingFilterArm();
                Fail("Could not prepare server mod filter: " + e.Message);
            }
        }

        private void StartDownloadInternal(bool armSessionFilter)
        {
            if (_phase != Phase.Deciding && _phase != Phase.Failed) return;
            InvalidateDownloadPlanCache();
            EnsureDownloadPlanCache();
            if (_cachedPlans.Count == 0 || !_downloadAllowed || !Plugin.Cfg.AllowModDownload.Value)
            {
                ClearPendingFilterArm();
                return;
            }
            if (!armSessionFilter) ClearPendingFilterArm();
            try
            {
                _activeStagingDir = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
                _download = new ModDownload(_activeStagingDir, PluginsRoot, _cachedPlans, _nextTransferId,
                    ModLimits.MaxPipelineFiles, _retiredTransferIds);
                _downloadStartedAt = Time.realtimeSinceStartup;
                _phase = Phase.Downloading;
                _message = "";
                PumpPipelineOrFinish();
            }
            catch (Exception e)
            {
                ClearPendingFilterArm();
                Fail(e.Message);
            }
        }

        public void OnFileChunk(ModFileChunkMsg msg)
        {
            if (_phase != Phase.Downloading || _download == null || msg == null) return;
            try
            {
                if (_download.TryOnChunk(msg.Mod, msg.File, msg.TransferId, msg.Encoding, msg.Index, msg.Data, _retiredTransferIds, out bool completed))
                {
                    _lastDataTime = Time.realtimeSinceStartup;
                    if (completed) PumpPipelineOrFinish();
                }
            }
            catch (Exception e) { Fail(e.Message); }
        }

        public void OnFileEnd(ModFileEndMsg msg)
        {
            if (_phase != Phase.Downloading || _download == null || msg == null) return;
            try
            {
                if (_download.TryOnEnd(msg.Mod, msg.File, msg.TransferId, msg.Ok, msg.Encoding, msg.TotalChunks, _retiredTransferIds, out bool completed))
                {
                    _lastDataTime = Time.realtimeSinceStartup;
                    if (completed) PumpPipelineOrFinish();
                }
            }
            catch (Exception e) { Fail(e.Message); }
        }

        private void PumpPipelineOrFinish()
        {
            _lastDataTime = Time.realtimeSinceStartup;
            while (_download.TryNext(out ushort mod, out ushort file, out ushort transferId))
            {
                _nextTransferId = _download.NextTransferId;
                SendFileRequest(new ModFileRequestMsg { Mod = mod, File = file, TransferId = transferId });
            }
            if (!_download.IsComplete)
                return;

            float elapsedSec = Math.Max(0.01f, Time.realtimeSinceStartup - _downloadStartedAt);
            long totalBytes = _download.TotalBytes;
            long wireBytes = _download.WireBytesReceived;
            long reusedBytes = _download.ReusedBytes;
            int reusedFiles = _download.ReusedFileCount;

            // In combo mode, inspect staged incoming DLLs before Commit() so any incoming hard dependency
            // on a suppressed extra mod is caught before arming the session filter.
            bool armFilter = _armSessionFilterOnCommit;
            ModSessionFilter.FilterPlan comboPlan = null;
            string comboRejectReason = null;
            if (armFilter)
            {
                try
                {
                    var incomingMetas = CollectStagedIncomingPluginMetas(_download.StagingDirectory);
                    comboPlan = BuildSessionFilterPlan(incomingMetas);
                    if (comboPlan == null || !comboPlan.CanSuppress)
                        comboRejectReason = comboPlan?.Problem ?? "prospective dependency check failed";
                }
                catch (Exception e) { comboRejectReason = "could not verify dependencies: " + e.Message; }
            }

            bool overrideWarning = false;
            List<string> installed = _download.Commit(ActiveHostLabel, PendingRoot, out List<string> deferred,
                OverridesRoot, msg =>
                {
                    overrideWarning = true;
                    Plugin.Logger.LogWarning("[Mods] " + msg);
                });
            DropDownload();
            Plugin.Logger.LogInfo("[Mods] role=Client transfer complete in " + elapsedSec.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                "s: downloaded=" + Megabytes(totalBytes) + " MB (wire=" + Megabytes(wireBytes) + " MB), reused=" +
                Megabytes(reusedBytes) + " MB (" + reusedFiles + " file(s))");
            _phase = Phase.RestartRequired;
            var allNames = new List<string>(installed.Count + deferred.Count);
            allNames.AddRange(installed);
            allNames.AddRange(deferred);
            _installedNames = string.Join(", ", allNames.ToArray());
            _restartSuppressedCount = 0;
            _restartSuppressedServer = "";
            _restartPartialNote = "";

            if (armFilter)
            {
                if (comboPlan != null && comboPlan.CanSuppress)
                {
                    try
                    {
                        ArmSessionFilterStaged(_armedServerLabel, comboPlan.SuppressGuids, comboPlan.KeepGuids);
                        _restartSuppressedCount = comboPlan.SuppressGuids.Count;
                        _restartSuppressedServer = _armedServerLabel;
                    }
                    catch (Exception e)
                    {
                        _restartPartialNote = "Server mods were installed, but the extra-mod filter could not be armed: " + e.Message;
                        Plugin.Logger.LogWarning("[Mods] " + _restartPartialNote);
                    }
                }
                else
                {
                    _restartPartialNote = "Server mods were installed, but extra mods were not filtered: " + comboRejectReason;
                    Plugin.Logger.LogWarning("[Mods] " + _restartPartialNote);
                }
            }
            if (overrideWarning)
                _restartPartialNote += " Updated versions may be lost on the next launch from the mod manager.";
            ClearPendingFilterArm();

            if (deferred.Count > 0)
            {
                _message = "Mods ready to apply on exit: " + _installedNames +
                           (_restartSuppressedCount > 0 ? " (+ temporarily disable " + _restartSuppressedCount + " extra mod(s))" : "") +
                           ". You are not connected yet: quit Sailwind so the update finishes, then start it again and rejoin.";
            }
            else
            {
                _message = "Mods installed from the host: " + _installedNames +
                           (_restartSuppressedCount > 0 ? " (+ temporarily disable " + _restartSuppressedCount + " extra mod(s))" : "") +
                           ". You are not connected yet: quit the game, start it again, then join the host again.";
            }
            Plugin.Logger.LogInfo("[Mods] role=Client " + _message);
            SendResult(ModSyncDecision.Abort);
            _dedicatedClientActive = false;
            // This runs inside the receive callback; the session is torn down from Tick instead.
            _leaveAfterInstall = true;
        }

        private void SendFileRequest(ModFileRequestMsg msg)
        {
            if (_dedicatedClientActive) _dedicatedSendFileRequest?.Invoke(msg);
        }

        private void Fail(string reason)
        {
            bool wasDownloading = _download != null;
            bool partialCommit = _download != null && _download.AnyCommitted;
            if (_download != null)
            {
                _nextTransferId = _download.NextTransferId;
                _download.CollectRequestedTransferIds(_retiredTransferIds);
            }
            string prefix = partialCommit
                ? "Mod download failed after partial install (restart Sailwind before rejoining): "
                : "Mod download failed, nothing was installed: ";
            Plugin.Logger.LogError("[Mods] role=Client " + prefix + reason);
            DropDownload(clearStale: false);
            ClearPendingFilterArm();
            InvalidateDownloadPlanCache();
            _phase = Phase.Failed;
            _message = prefix + reason;
            if (partialCommit)
            {
                _phase = Phase.RestartRequired;
                _restartPartialNote = _message;
                SendResult(ModSyncDecision.Abort);
                _dedicatedClientActive = false;
                _leaveAfterInstall = true;
                return;
            }
            // Stop the host's stream so a retry does not meet chunks of the abandoned transfer.
            if (wasDownloading)
            {
                try { SendFileRequest(new ModFileRequestMsg { Mod = CancelIndex, File = CancelIndex, TransferId = 0 }); }
                catch { }
            }
        }

        private void DropDownload(bool clearStale = true)
        {
            if (clearStale) _retiredTransferIds.Clear();
            if (_download != null)
            {
                _nextTransferId = _download.NextTransferId;
                _download.Dispose();
                _download = null;
            }
            if (!string.IsNullOrEmpty(_activeStagingDir))
            {
                try { if (Directory.Exists(_activeStagingDir)) Directory.Delete(_activeStagingDir, true); } catch { }
                _activeStagingDir = null;
            }
        }

        private void ClearPendingFilterArm()
        {
            _armSessionFilterOnCommit = false;
            _armedServerLabel = "";
        }

        private void InvalidateSessionFilterPlanCache()
        {
            _sessionFilterPlanValid = false;
            _cachedSessionFilterPlan = null;
        }

        private ModSessionFilter.FilterPlan EnsureSessionFilterPlan()
        {
            string excludeCfg = Plugin.Cfg?.ModSyncExclude?.Value ?? "";
            if (_sessionFilterPlanValid && string.Equals(_sessionFilterExcludeValue, excludeCfg, StringComparison.Ordinal))
                return _cachedSessionFilterPlan;

            _cachedSessionFilterPlan = BuildSessionFilterPlan(stagedIncomingPlugins: null);
            _sessionFilterExcludeValue = excludeCfg;
            _sessionFilterPlanValid = true;
            return _cachedSessionFilterPlan;
        }

        private ModSessionFilter.FilterPlan BuildSessionFilterPlan(
            IEnumerable<ModSessionFilter.DiscoveredPluginMeta> stagedIncomingPlugins)
        {
            if (_prohibitedMods == null || !_prohibitedMods.HasMetadata) return null;
            if (ModSessionFilter.IsActive)
                return new ModSessionFilter.FilterPlan
                {
                    Problem = "Restore all mods before matching another server. The current list omits temporarily disabled mods."
                };
            return ModSessionFilter.BuildPlan(
                LoadedPluginMetas(),
                _prohibitedMods.Guids,
                _prohibitedMods.IsAuthoritativeComplete,
                _prohibitedMods.Total,
                _serverCatalogGuids,
                Excluded(),
                stagedIncomingPlugins);
        }

        private void PopulateSessionFilterView(ref ModSyncView view, System.Text.StringBuilder text, int installableMods)
        {
            if (_prohibitedMods == null || !_prohibitedMods.HasMetadata)
            {
                if (_unknownMods.Count > 0 || (_clientSimulationProblem != null && _localOnly.Count > 0))
                {
                    view.SessionFilterProblem = "The server did not send a list of extra mods to disable. Match mods manually.";
                    text.Append('\n').Append(view.SessionFilterProblem);
                }
                return;
            }
            ModSessionFilter.FilterPlan plan = EnsureSessionFilterPlan();
            if (plan == null) return;

            if (plan.CanSuppress && (!ModSessionFilter.IsCapabilityReady || ModSessionFilter.LastError.Length > 0))
            {
                view.SessionFilterProblem = ModSessionFilter.LastError.Length > 0
                    ? "The last session filter failed. " + ModSessionFilter.LastError
                    : "One-click extra-mod matching requires the updated SailwindCoop patcher. Update SailwindCoop in your mod manager or reinstall the full ZIP.";
                text.Append('\n').Append(view.SessionFilterProblem);
                return;
            }

            if (plan.CanSuppress)
            {
                view.CanMatchServerMods = true;
                int count = plan.SuppressGuids.Count;
                view.MatchServerModsLabel = view.CanDownload && installableMods > 0
                    ? "Sync " + installableMods + " + disable " + count
                    : "Disable " + count + (count == 1 ? " extra mod" : " extra mods");
                text.Append("\nTemporary server mod mode can disable ").Append(count)
                    .Append(count == 1 ? " extra mod" : " extra mods")
                    .Append(" for the next launch without modifying your mod manager pack.");
                if (plan.CascadedGuids.Count > 0)
                    text.Append(" (Includes ").Append(plan.CascadedGuids.Count).Append(" dependent local mod(s).)");
                foreach (string w in plan.Warnings)
                    text.Append("\nNote: ").Append(w);
            }
            else if (!string.IsNullOrEmpty(plan.Problem))
            {
                view.SessionFilterProblem = plan.Problem;
                text.Append('\n').Append(plan.Problem);
            }
        }

        private static List<ModSessionFilter.DiscoveredPluginMeta> CollectStagedIncomingPluginMetas(string stagingDir)
        {
            var metas = new List<ModSessionFilter.DiscoveredPluginMeta>();
            foreach (string dll in Directory.GetFiles(stagingDir, "*.dll", SearchOption.AllDirectories))
                metas.AddRange(ModSessionFilter.InspectAssemblyPlugins(dll));
            return metas;
        }

        private static void ArmSessionFilterStaged(string serverLabel, List<string> suppressGuids, List<string> keepGuids)
        {
            ClearStaticRelaunchFilter();
            string token = ModSessionFilter.NewToken();
            string staged = Path.Combine(StagedSessionFilterRoot, "staged-" + token + ".tsv");
            ModSessionFilter.WriteStagedFilter(staged, token, serverLabel, suppressGuids, keepGuids,
                ModSessionFilter.UtcNowUnixSeconds(), manual: false);
            // Publish state only after the atomic write. Until exit nothing can claim this file.
            _relaunchSuppressGuids = new List<string>(suppressGuids);
            _relaunchKeepGuids = new List<string>(keepGuids);
            _relaunchServerLabel = serverLabel ?? "";
            _relaunchSessionToken = token;
            _relaunchStagedFilterPath = staged;
        }

        private void InvalidateDownloadPlanCache()
        {
            _planCacheValid = false;
            _cachedPlans.Clear();
            _cachedDiffActions = new DiffActionInfo[0];
            _cachedMissingCount = 0;
            _cachedUpdateCount = 0;
            _cachedDownloadBytes = 0;
        }

        private void EnsureDownloadPlanCache()
        {
            string excludeCfg = Plugin.Cfg?.ModSyncExclude?.Value ?? "";
            if (_planCacheValid && string.Equals(_planCacheExcludeValue, excludeCfg, StringComparison.Ordinal))
                return;

            _cachedPlans = new List<ModDownloadPlan>();
            _cachedDiffActions = new DiffActionInfo[_diffs.Count];
            _cachedMissingCount = 0;
            _cachedUpdateCount = 0;
            _cachedDownloadBytes = 0;

            List<LoadedPlugin> localPlugins = null;
            List<string> excluded = null;
            var usedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < _diffs.Count; i++)
            {
                ModDiff diff = _diffs[i];
                if (diff == null || diff.Entry == null || diff.Kind == ModDiffKind.Same)
                    continue;

                ModEntry entry = diff.Entry;
                if (diff.Kind == ModDiffKind.Missing)
                {
                    string fixedProblem = ModCatalog.FixedFolderProblem(entry, PluginsRoot);
                    string diskProblem = fixedProblem == null
                        ? ModCatalog.UnloadedDiskCollisionProblem(entry, PluginsRoot)
                        : null;
                    if (fixedProblem != null)
                    {
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = fixedProblem };
                        continue;
                    }
                    if (diskProblem != null)
                    {
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = diskProblem };
                        continue;
                    }
                    if (!entry.Complete || entry.Files == null || entry.Files.Length == 0)
                    {
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = null };
                        continue;
                    }

                    string target = ResolveProspectiveMissingTarget(entry, PluginsRoot);
                    if (target == null)
                    {
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = "target path could not be verified" };
                        continue;
                    }
                    if (!usedTargets.Add(target))
                    {
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = "conflicts with another mod's target" };
                        continue;
                    }

                    _cachedPlans.Add(new ModDownloadPlan { Index = diff.Index, Entry = entry, IsUpdate = false });
                    _cachedDiffActions[i] = new DiffActionInfo { Actionable = true, Problem = null };
                    _cachedMissingCount++;
                    _cachedDownloadBytes += entry.TotalBytes;
                }
                else if (diff.Kind == ModDiffKind.Different)
                {
                    if (localPlugins == null) localPlugins = LoadedPlugins();
                    if (excluded == null) excluded = Excluded();
                    if (ModUpdateResolver.TryResolveUpdateTarget(diff, PluginsRoot, localPlugins, excluded, out ModDownloadPlan updatePlan, out string problem))
                    {
                        string target = Path.GetFullPath(updatePlan.TargetPath);
                        if (!usedTargets.Add(target))
                        {
                            _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = "conflicts with another mod's target" };
                            continue;
                        }
                        _cachedPlans.Add(updatePlan);
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = true, Problem = null };
                        _cachedUpdateCount++;
                        _cachedDownloadBytes += entry.TotalBytes;
                    }
                    else
                    {
                        _cachedDiffActions[i] = new DiffActionInfo { Actionable = false, Problem = problem };
                    }
                }
            }

            _planCacheExcludeValue = excludeCfg;
            _planCacheValid = true;
        }

        private bool GetCachedDiffAction(int index, out bool actionable, out string problem)
        {
            if (index >= 0 && index < _cachedDiffActions.Length)
            {
                actionable = _cachedDiffActions[index].Actionable;
                problem = _cachedDiffActions[index].Problem;
                return true;
            }
            actionable = false;
            problem = null;
            return false;
        }

        private bool CanDownload(out int missingCount, out int updateCount, out long bytes)
        {
            EnsureDownloadPlanCache();
            missingCount = _cachedMissingCount;
            updateCount = _cachedUpdateCount;
            bytes = _cachedDownloadBytes;
            return (missingCount + updateCount) > 0 && _downloadAllowed && Plugin.Cfg.AllowModDownload.Value;
        }

        private static string ResolveProspectiveMissingTarget(ModEntry entry, string pluginsRoot)
        {
            try
            {
                if (string.IsNullOrEmpty(entry.Folder))
                    return ModPathRules.Resolve(pluginsRoot, entry.Files[0].Path);

                string primary = ModPathRules.Resolve(pluginsRoot, entry.Folder);
                if (!Directory.Exists(primary) && !File.Exists(primary))
                    return primary;
                return ModPathRules.Resolve(pluginsRoot, entry.Folder + " (coop)");
            }
            catch
            {
                return null;
            }
        }

        private void TickTransfers()
        {
            if (_leaveAfterInstall)
            {
                _leaveAfterInstall = false;
                ClientLeave?.Invoke("mods-installed");
                CoopBehaviour.Notice(_message);
            }
        }

        private void CheckStall()
        {
            if (_phase == Phase.Downloading && Time.realtimeSinceStartup - _lastDataTime > StallSeconds)
                Fail("the host stopped sending data");
        }

        private bool DownloadProgress(out string text)
        {
            if (_download == null)
            {
                text = null;
                return false;
            }

            string speed = "";
            float elapsed = Time.realtimeSinceStartup - _downloadStartedAt;
            if (elapsed >= 0.25f && _download.ReceivedBytes > 0)
            {
                double mbPerSec = (_download.ReceivedBytes / (1024.0 * 1024.0)) / elapsed;
                speed = " (" + mbPerSec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB/s)";
            }

            string reused = _download.ReusedBytes > 0
                ? ", " + Megabytes(_download.ReusedBytes) + " MB reused locally"
                : "";

            text = "Downloading mods from the host: " + Megabytes(_download.ReceivedBytes) + " of " +
                   Megabytes(_download.TotalBytes) + " MB" + speed + reused;
            return true;
        }
    }
}
