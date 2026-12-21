using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The file transfer half of <see cref="ModSync"/>: the host streams the files of a mod a client
    /// lacks, the client stages, checks and installs them. Full edition only; the Thunderstore edition
    /// does not compile this file and <c>ModSync.cs</c> calls into it only under <c>#if !THUNDERSTORE</c>.
    /// </summary>
    public sealed partial class ModSync
    {
        private static bool HostOffersDownloads => Plugin.Cfg.ShareMods.Value;

        private const int ChunksPerFrame = 8;
        private const int MaxReliableQueue = 32;
        private const float StallSeconds = 20f;
        private const ushort CancelIndex = ushort.MaxValue;

        private readonly Dictionary<uint, Upload> _uploads = new Dictionary<uint, Upload>();
        private readonly List<uint> _finished = new List<uint>();

        private ModDownload _download;
        private float _lastDataTime;
        private bool _leaveAfterInstall;
        private bool _drainingStale;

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

        private sealed class Upload
        {
            public NetPeer Peer;
            public ModUpload File;
        }

        private static string StagingRoot => Path.Combine(Path.Combine(BepInEx.Paths.CachePath, "SailwindCoop"), "modsync");
        private static string PendingRoot => Path.Combine(Path.Combine(BepInEx.Paths.CachePath, "SailwindCoop"), "modsync-pending");

        public static void FlushPendingUpdatesOnExit()
        {
            ModPendingUpdates.LaunchOnExit(PendingRoot, PluginsRoot, msg => Plugin.Logger?.LogInfo("[Mods] " + msg));
        }

        public void OnFileRequest(ModFileRequestMsg msg, NetPeer peer)
        {
            if (_classicNet?.Role != Role.Host) return;
            uint netId = _classicNet.PlayerNetIdForPeer(peer);
            if (netId == 0) return;
            if (_uploads.TryGetValue(netId, out Upload previous))
            {
                previous.File.Dispose();
                _uploads.Remove(netId);
            }
            if (msg.Mod == CancelIndex && msg.File == CancelIndex) return;
            if (!_awaiting.Contains(netId)) return;
            try
            {
                if (!Plugin.Cfg.ShareMods.Value) throw new InvalidOperationException("mod sharing is off");
                if (msg.Mod >= _hostMods.Length) throw new IndexOutOfRangeException("mod index " + msg.Mod);
                ModEntry entry = _hostMods[msg.Mod];
                if (!entry.Complete || msg.File >= entry.Files.Length)
                    throw new IndexOutOfRangeException("file index " + msg.File + " of mod " + msg.Mod);
                string root = string.IsNullOrEmpty(entry.Folder) ? PluginsRoot : Path.Combine(PluginsRoot, entry.Folder);
                string path = ModPathRules.Resolve(root, entry.Files[msg.File].Path);
                _uploads[netId] = new Upload { Peer = peer, File = new ModUpload(path, entry.Files[msg.File], msg.Mod, msg.File) };
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Mods] role=Host file request mod=" + msg.Mod + " file=" + msg.File +
                                         " from NetId=" + netId + " refused: " + e.Message);
                peer.Send(new ModFileEndMsg { Mod = msg.Mod, File = msg.File, Ok = false }, DeliveryMethod.ReliableOrdered);
            }
        }

        private void TickUploads()
        {
            _finished.Clear();
            foreach (var pair in _uploads)
            {
                Upload upload = pair.Value;
                ModUpload file = upload.File;
                try
                {
                    if (upload.Peer == null || upload.Peer.ConnectionState != ConnectionState.Connected)
                    {
                        _finished.Add(pair.Key);
                        continue;
                    }
                    for (int i = 0; i < ChunksPerFrame && !file.Done; i++)
                    {
                        if (upload.Peer.GetPacketsCountInReliableQueue(PeerExt.FileTransferChannel, true) >= MaxReliableQueue) break;
                        byte[] data = file.NextChunk(out int index);
                        upload.Peer.Send(new ModFileChunkMsg { Mod = file.Mod, File = file.File, Index = index, Data = data },
                                         DeliveryMethod.ReliableOrdered);
                    }
                    if (!file.Done) continue;
                    upload.Peer.Send(new ModFileEndMsg { Mod = file.Mod, File = file.File, Ok = true }, DeliveryMethod.ReliableOrdered);
                    _finished.Add(pair.Key);
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[Mods] role=Host sending mod=" + file.Mod + " file=" + file.File +
                                             " to NetId=" + pair.Key + " failed: " + e.Message);
                    try { upload.Peer.Send(new ModFileEndMsg { Mod = file.Mod, File = file.File, Ok = false }, DeliveryMethod.ReliableOrdered); }
                    catch { }
                    _finished.Add(pair.Key);
                }
            }
            foreach (uint netId in _finished)
            {
                _uploads[netId].File.Dispose();
                _uploads.Remove(netId);
            }
        }

        /// <summary>Menu: download every missing or updatable differing mod the host offers.</summary>
        public void Download()
        {
            if (_phase != Phase.Deciding && _phase != Phase.Failed) return;
            InvalidateDownloadPlanCache();
            EnsureDownloadPlanCache();
            if (_cachedPlans.Count == 0 || !_downloadAllowed || !Plugin.Cfg.AllowModDownload.Value)
                return;
            try
            {
                _download = new ModDownload(StagingRoot, PluginsRoot, _cachedPlans);
                _phase = Phase.Downloading;
                _message = "";
                RequestNext();
            }
            catch (Exception e) { Fail(e.Message); }
        }

        public void OnFileChunk(ModFileChunkMsg msg)
        {
            if (_phase != Phase.Downloading || _download == null) return;
            try
            {
                if (_download.TryOnChunk(msg.Mod, msg.File, msg.Index, msg.Data, _drainingStale))
                    _lastDataTime = Time.realtimeSinceStartup;
            }
            catch (Exception e) { Fail(e.Message); }
        }

        public void OnFileEnd(ModFileEndMsg msg)
        {
            if (_phase != Phase.Downloading || _download == null) return;
            try
            {
                if (_download.TryOnEnd(msg.Mod, msg.File, msg.Ok, _drainingStale))
                {
                    _drainingStale = false;
                    RequestNext();
                }
            }
            catch (Exception e) { Fail(e.Message); }
        }

        private void RequestNext()
        {
            _lastDataTime = Time.realtimeSinceStartup;
            if (_download.TryNext(out ushort mod, out ushort file))
            {
                SendFileRequest(new ModFileRequestMsg { Mod = mod, File = file });
                return;
            }

            List<string> installed = _download.Commit(ActiveHostLabel, PendingRoot, out List<string> deferred);
            DropDownload();
            _phase = Phase.RestartRequired;
            var allNames = new List<string>(installed.Count + deferred.Count);
            allNames.AddRange(installed);
            allNames.AddRange(deferred);
            _installedNames = string.Join(", ", allNames.ToArray());
            if (deferred.Count > 0)
            {
                _message = "Mods ready to apply on exit: " + _installedNames +
                           ". You are not connected yet: quit Sailwind so the update finishes, then start it again and rejoin.";
            }
            else
            {
                _message = "Mods installed from the host: " + _installedNames +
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
            if (_dedicatedClientActive)
            {
                _dedicatedSendFileRequest?.Invoke(msg);
                return;
            }
            _classicNet?.Broadcast(msg, DeliveryMethod.ReliableOrdered);
        }

        private void Fail(string reason)
        {
            bool wasDownloading = _download != null;
            bool partialCommit = _download != null && _download.AnyCommitted;
            string prefix = partialCommit
                ? "Mod download failed after partial install (restart Sailwind before rejoining): "
                : "Mod download failed, nothing was installed: ";
            Plugin.Logger.LogError("[Mods] role=Client " + prefix + reason);
            DropDownload(clearStale: false);
            InvalidateDownloadPlanCache();
            _phase = Phase.Failed;
            _message = prefix + reason;
            // Stop the host's stream so a retry does not meet chunks of the abandoned file.
            if (wasDownloading)
            {
                _drainingStale = true;
                try { SendFileRequest(new ModFileRequestMsg { Mod = CancelIndex, File = CancelIndex }); }
                catch { }
            }
        }

        private void DropDownload(bool clearStale = true)
        {
            if (clearStale) _drainingStale = false;
            if (_download == null) return;
            _download.Dispose();
            _download = null;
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

        private void DropUploads()
        {
            foreach (Upload upload in _uploads.Values) upload.File.Dispose();
            _uploads.Clear();
        }

        private void DropUpload(uint netId)
        {
            if (!_uploads.TryGetValue(netId, out Upload upload)) return;
            upload.File.Dispose();
            _uploads.Remove(netId);
        }

        private void TickTransfers()
        {
            if (_uploads.Count > 0) TickUploads();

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
            text = _download == null ? null
                : "Downloading mods from the host: " + Megabytes(_download.ReceivedBytes) + " of " +
                  Megabytes(_download.TotalBytes) + " MB";
            return text != null;
        }
    }
}
