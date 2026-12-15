using System;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Lifecycle controller for an in-process <see cref="WorldServerHost"/> backed by
    /// <see cref="LiteNetLibWorldTransport"/> and an optional Steam <see cref="DatagramTunnel"/>.
    /// </summary>
    public sealed class EmbeddedHostController : IDisposable
    {
        private LiteNetLibWorldTransport _transport;
        private WorldServerHost _host;
        private DatagramTunnel _tunnel;
        private Guid _ownerPlayerId;
        private bool _running;
        private bool _steamRelayActive;
        private bool _steamFriendsOnly;
        private bool _steamHooksOwned;
        private bool _lastSteamAdvertised;
        private bool _syncedOnShutdown;
        private bool _disposed;
        private long _lastRealtimeClockMs;
        private long _realtimeAccumMs;

        public const string StandaloneNewWorldName = "new-world";

        public bool IsRunning => _running && _host != null && _transport != null;
        public int BoundPort => _transport != null ? _transport.BoundPort : 0;
        public bool SteamRelayActive => _tunnel != null && _steamRelayActive;
        public bool SteamFriendsOnly => _steamFriendsOnly;
        public bool AcceptingClients => IsRunning && !(_host?.IsSessionLocked ?? false);
        public string WorldDirectory { get; private set; } = "";
        public string SourceSavePath { get; private set; } = "";
        public bool HasSourceSave => !string.IsNullOrWhiteSpace(SourceSavePath);
        public bool IsStandaloneNewWorld { get; private set; }
        public string AdminToken { get; private set; } = "";
        public string LastError { get; private set; } = "";
        public string SteamRelayNote { get; private set; } = "";
        public int LastSyncClonedVesselCount { get; private set; }
        public int LastSyncStoredVesselCount { get; private set; }
        public WorldServerHost Host => _host;

        public int PlayingCount => _host != null ? _host.PlayingCount : 0;
        public int ConnectedPeerCount => _host != null ? _host.ConnectedPeerCount : 0;

        public string SummaryText
        {
            get
            {
                if (!IsRunning)
                {
                    return string.IsNullOrEmpty(LastError)
                        ? "Embedded host stopped"
                        : "Embedded host stopped: " + LastError;
                }

                ServerConfig cfg = _host.Config;
                string name = !string.IsNullOrEmpty(cfg?.WorldName) ? cfg.WorldName : (cfg?.WorldId ?? "world");
                int max = cfg != null ? Math.Max(1, cfg.MaxClients) : 16;
                string steam = SteamRelayActive ? "Steam:on" : "Steam:off";
                return name + " (port " + BoundPort + ", players " + PlayingCount + "/" + max +
                       ", peers " + ConnectedPeerCount + ", " + steam + ")";
            }
        }

        public static bool HasStandaloneNewWorldCheckpoint()
            => HasValidWorldCheckpoint(ResolveWorldDirectory(null, StandaloneNewWorldName));

        public bool StartNewOrFromCurrentSave(
            int port,
            bool enableSteam,
            string worldName = null,
            ServerConfig overrideConfig = null,
            string worldDirectory = null,
            bool steamFriendsOnly = true,
            bool forceExportFromSave = false,
            bool allowVanillaSaveImport = true,
            bool resetExistingWorld = false)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(EmbeddedHostController));

            Stop();
            LastError = "";
            SteamRelayNote = "";
            SourceSavePath = "";
            IsStandaloneNewWorld = false;
            _steamFriendsOnly = steamFriendsOnly;
            _syncedOnShutdown = false;

            if (port < 0 || port > 65535)
            {
                LastError = "Port must be between 0 and 65535.";
                return false;
            }

            string targetWorldDir = ResolveWorldDirectory(worldDirectory, worldName);
            WorldDirectory = targetWorldDir;

            CheckpointWriter prelocked = null;
            try
            {
                Directory.CreateDirectory(targetWorldDir);

                prelocked = new CheckpointWriter(targetWorldDir);
                prelocked.AcquireWorldLock();

                string savePath = null;
                bool hasSave = allowVanillaSaveImport && TryFindCurrentVanillaSave(out savePath);
                if (hasSave)
                    SourceSavePath = savePath;
                IsStandaloneNewWorld = !hasSave && string.Equals((worldName ?? "").Trim(), StandaloneNewWorldName, StringComparison.OrdinalIgnoreCase);

                ClientIdentity ownerIdentity = LoadOrCreateOwnerIdentity();
                _ownerPlayerId = ownerIdentity.PlayerId;

                // Save and re-export both need the existing config to be readable. Do not
                // discard checkpoints for reset/re-export until that prerequisite is checked,
                // even when an override supplies the in-memory settings.
                string configPath = Path.Combine(targetWorldDir, "server.config.json");
                ServerConfig.PreflightSave(configPath);
                bool hasCheckpoint = !resetExistingWorld && HasValidWorldCheckpoint(targetWorldDir);
                bool standaloneFreshSeed = resetExistingWorld || (!hasSave && !hasCheckpoint);
                ServerConfig cfg = PrepareServerConfig(targetWorldDir, port, enableSteam, worldName, overrideConfig, ownerIdentity, standaloneFreshSeed, resetExistingWorld);
                AdminToken = cfg.AdminToken ?? "";

                _transport = new LiteNetLibWorldTransport(updateTimeMs: 15, disconnectTimeoutMs: 45000, mtuOverride: enableSteam ? 1150 : 0)
                {
                    LanHostProvider = () => BuildLanHostInfo(Plugin.Version),
                };
                if (!_transport.Start(cfg.BindAddress, port, Math.Max(1, cfg.MaxClients)))
                {
                    LastError = "Could not bind embedded WorldServer UDP socket on " + cfg.BindAddress + ":" + port + ".";
                    CleanupPartiallyStarted();
                    return false;
                }

                cfg.Port = BoundPort > 0 ? BoundPort : port;

                if (resetExistingWorld)
                    WipeWorldArtifactsLocked(targetWorldDir, includeTemplate: true);

                bool shouldReexport = hasSave && (!hasCheckpoint || forceExportFromSave);
                if (shouldReexport)
                {
                    if (hasCheckpoint)
                        WipeWorldArtifactsLocked(targetWorldDir, includeTemplate: false);
                    byte[] saveBytes = File.ReadAllBytes(savePath);
                    WorldPackExporter.ExportSaveToWorldDirectory(saveBytes, targetWorldDir, worldName, ownerIdentity.PlayerId);
                }

                cfg.Save(configPath);

                CheckpointWriter lockTransfer = prelocked;
                prelocked = null;
                _host = new WorldServerHost(targetWorldDir, _transport, cfg, lockTransfer, deferModSharingScan: true);
#if !THUNDERSTORE
                string bepinPluginsPath = TryGetBepInPluginPathSafe();
                if (!string.IsNullOrEmpty(bepinPluginsPath))
                {
                    _host.ModSharing?.ConfigureExplicitHostPlugins(
                        bepinPluginsPath,
                        () =>
                        {
                            try { return ModSync.LoadedPlugins(); }
                            catch { return new System.Collections.Generic.List<LoadedPlugin>(); }
                        },
                        () =>
                        {
                            try { return ModSync.Excluded(); }
                            catch { return null; }
                        },
                        () => Plugin.Cfg != null && Plugin.Cfg.ShareMods != null && Plugin.Cfg.ShareMods.Value,
                        () => ModSync.ReadSettings("Host"));
                }
#endif
                if (_ownerPlayerId != Guid.Empty)
                    _host.Identity?.GrantAdmin(_ownerPlayerId.ToString("N"));

                if (enableSteam)
                    TryStartSteamHostRelay(cfg, steamFriendsOnly);

                _lastRealtimeClockMs = _host.ClockMs;
                _realtimeAccumMs = 0L;
                _running = true;
                Plugin.Logger?.LogInfo("[EmbeddedHost] Started in '" + targetWorldDir + "' on port " + BoundPort +
                                       (SteamRelayActive ? " with Steam relay active" : ""));
                return true;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Plugin.Logger?.LogError("[EmbeddedHost] Failed to start: " + e);
                CleanupPartiallyStarted();
                return false;
            }
            finally
            {
                if (prelocked != null)
                {
                    try { prelocked.Dispose(); } catch { }
                }
            }
        }

        public void Tick(long clockMs)
        {
            if (!IsRunning)
                return;

            if (_steamRelayActive)
                TickSteamBookkeeping();

            _host.Tick(clockMs);
        }

        public void TickRealtime()
        {
            if (!IsRunning)
                return;

            long nowClockMs = _host.ClockMs;
            long stepMs = Math.Max(16L, 1000L / Math.Max(1, _host.Config?.TicksPerSecond ?? 20));
            if (_lastRealtimeClockMs < 0L || nowClockMs < _lastRealtimeClockMs)
            {
                _lastRealtimeClockMs = nowClockMs;
                _realtimeAccumMs = stepMs;
            }
            else
            {
                _realtimeAccumMs += nowClockMs - _lastRealtimeClockMs;
                _lastRealtimeClockMs = nowClockMs;
            }

            if (_realtimeAccumMs < stepMs)
            {
                _host.PollNetwork();
                return;
            }

            int steps = 0;
            while (_realtimeAccumMs >= stepMs && steps < 5)
            {
                _realtimeAccumMs -= stepMs;
                Tick(nowClockMs);
                steps++;
            }
            if (_realtimeAccumMs >= stepMs)
                _realtimeAccumMs %= stepMs;
        }

        public void FlushNetworkAndWriteCheckpoint(DedicatedClientSession localClient = null)
        {
            if (!IsRunning || _host == null)
                return;

            _host.GetEmbeddedClientFlushCounters(_ownerPlayerId, out long cpBefore, out long csBefore);
            BubbleCheckpointMsg cp = null;
            PlayerCharacterStateMsg cs = null;
            if (localClient != null)
                localClient.FlushToServerNow(out cp, out cs, forceCharacter: true);

            if (cp != null || cs != null)
            {
                for (int i = 0; i < 12; i++)
                {
                    localClient?.PollNetworkOnce();
                    _host.PollNetwork();
                    _host.GetEmbeddedClientFlushCounters(_ownerPlayerId, out long cpNow, out long csNow);
                    bool cpDone = cp == null || cpNow > cpBefore;
                    bool csDone = cs == null || csNow > csBefore;
                    if (cpDone && csDone)
                        break;
                    if (i < 11)
                        System.Threading.Thread.Sleep(3);
                }

                _host.GetEmbeddedClientFlushCounters(_ownerPlayerId, out long cpFinal, out _);
                BubbleCheckpointMsg fallbackCp = (cp != null && cpFinal == cpBefore) ? cp : null;
                if (fallbackCp != null || cs != null)
                    _host.ApplyDirectEmbeddedClientFlush(_ownerPlayerId, fallbackCp, cs);
            }
            else
            {
                _host.PollNetwork();
            }

            Tick(_host.ClockMs);
            if (_host.Database != null)
                _host.Checkpoints?.WriteCheckpoint(_host.Database.CloneSnapshot(), _host.Receipts.Snapshot());
        }

        public string SyncWorldToSave(string targetSavePath = null, DedicatedClientSession localClient = null)
        {
            if (!IsRunning || _host?.Database == null)
                throw new InvalidOperationException("Embedded host is not running.");

            FlushNetworkAndWriteCheckpoint(localClient);

            string resolvedTarget = !string.IsNullOrWhiteSpace(targetSavePath)
                ? targetSavePath
                : (!string.IsNullOrWhiteSpace(SourceSavePath) ? SourceSavePath : null);

            LiveSceneExportOverlay liveOverlay = localClient != null
                ? LiveSceneSaveMerger.TryCaptureFromLiveScene()
                : null;
            WorldDatabase dbSnapshot;
            lock (_host.WalTx.SyncRoot)
                dbSnapshot = _host.Database.CloneSnapshot();
            LiveSceneSaveMerger.CountNonVanillaVessels(dbSnapshot, out int clonedVessels, out int storedVessels);
            LastSyncClonedVesselCount = clonedVessels;
            LastSyncStoredVesselCount = storedVessels;

            string writtenPath = WorldPackExporter.ExportDatabaseToSave(
                dbSnapshot,
                resolvedTarget,
                _host.Checkpoints?.TemplateBytes,
                _ownerPlayerId,
                preserveBackup: false, // Apply the exporter's slot policy at the resolved path.
                liveOverlay: liveOverlay);

            string extraNote = (clonedVessels > 0 || storedVessels > 0)
                ? " (cloned=" + clonedVessels + ", stored=" + storedVessels + " remain in hosted world)"
                : "";
            Plugin.Logger?.LogInfo("[EmbeddedHost] Synced embedded world state to save: " + writtenPath + extraNote);
            return writtenPath;
        }

        public void SetAcceptingClients(bool accepting)
        {
            if (!IsRunning || _host == null) return;
            _host.SetSessionLocked(!accepting);
            UpdateSteamAdvertisement(force: true);
        }

        public void SetSteamFriendsOnly(bool friendsOnly)
        {
            _steamFriendsOnly = friendsOnly;
            if (_steamRelayActive)
            {
                try { SteamLink.SetFriendsOnly(friendsOnly); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] SetFriendsOnly error: " + e.Message); }
            }
        }

        /// <summary>
        /// Best-effort automatic sync back to the owner's vanilla slot*.save before stopping the
        /// embedded host. Protected against double execution; never overwrites an existing save on error.
        /// </summary>
        public bool TryAutoSyncWorldToSaveOnShutdown(DedicatedClientSession localClient, out string error)
        {
            error = "";
            if (_syncedOnShutdown || !IsRunning || !HasSourceSave || IsStandaloneNewWorld)
                return false;
            _syncedOnShutdown = true;
            try
            {
                SyncWorldToSave(localClient: localClient);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Plugin.Logger?.LogWarning("[EmbeddedHost] Auto-sync on shutdown failed (vanilla save preserved; checkpoint kept in " +
                    WorldDirectory + "): " + e.Message);
                return false;
            }
        }

        public LanHost BuildLanHostInfo(string modVersion = "")
        {
            if (!IsRunning)
                return null;

            ServerConfig cfg = _host.Config;
            int maxPlayers = cfg != null ? Math.Max(1, cfg.MaxClients) : 16;
            int players = PlayingCount;
            int connected = _host.ConnectedPeerCount;
            return new LanHost
            {
                SessionId = LanBeacon.StableSessionId(cfg?.WorldId),
                ProtocolVersion = Protocol.Version,
                ModVersion = modVersion ?? "",
                HostName = !string.IsNullOrEmpty(cfg?.WorldName) ? cfg.WorldName : "Sailwind Co-op",
                Players = players,
                MaxPlayers = maxPlayers,
                Accepting = !_host.IsDraining && !_host.IsSessionLocked && connected < maxPlayers,
                Address = cfg != null ? (cfg.BindAddress ?? "") : "",
                Port = BoundPort,
                IsDedicated = true,
            };
        }

        public void Stop()
        {
            bool wasActive = _running || _host != null || _transport != null || _tunnel != null || _steamHooksOwned;
            _running = false;
            _lastRealtimeClockMs = 0L;
            _realtimeAccumMs = 0L;

            if (_host != null)
            {
                try { _host.DrainAndSave(); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] DrainAndSave error during stop: " + e.Message); }

                try { _host.Dispose(); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] Host dispose error during stop: " + e.Message); }

                _host = null;
            }

            if (_transport != null)
            {
                try { _transport.Dispose(); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] Transport dispose error during stop: " + e.Message); }

                _transport = null;
            }

            CleanupSteamRelay();

            if (wasActive)
                Plugin.Logger?.LogInfo("[EmbeddedHost] Stopped.");
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Stop();
        }

        private void CleanupPartiallyStarted()
        {
            _running = false;
            _lastRealtimeClockMs = 0L;
            _realtimeAccumMs = 0L;

            if (_host != null)
            {
                try { _host.Dispose(); } catch { }
                _host = null;
            }

            if (_transport != null)
            {
                try { _transport.Dispose(); } catch { }
                _transport = null;
            }

            CleanupSteamRelay();
        }

        private void TryStartSteamHostRelay(ServerConfig cfg, bool steamFriendsOnly)
        {
            IDatagramRelay relay = SteamLink.OpenHost(steamFriendsOnly, publishPresence: false);
            if (relay == null)
            {
                string err = SteamLink.Error;
                SteamRelayNote = string.IsNullOrWhiteSpace(err)
                    ? "Steam relay unavailable; hosting on UDP port only."
                    : err + " Hosting on UDP port only.";
                Plugin.Logger?.LogWarning("[EmbeddedHost] " + SteamRelayNote);
                return;
            }

            IPAddress local = IPAddress.Loopback;
            if (!string.IsNullOrWhiteSpace(cfg.BindAddress) &&
                IPAddress.TryParse(cfg.BindAddress.Trim(), out IPAddress parsed) &&
                parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !parsed.Equals(IPAddress.Any))
            {
                local = parsed;
            }

            _tunnel = new DatagramTunnel(relay);
            _steamHooksOwned = true;
            SteamLink.PeerClosed = id => _tunnel?.DropPeer(id);
            SteamLink.PeerAdmitted = _tunnel.NotifyPeerAdmitted;
            _tunnel.StartHost(new IPEndPoint(local, _transport.BoundPort));

            _steamRelayActive = true;
            _lastSteamAdvertised = false;
            UpdateSteamAdvertisement();
        }

        private void TickSteamBookkeeping()
        {
            try { SteamLink.Tick(); } catch { }
            UpdateSteamAdvertisement();
        }

        private void UpdateSteamAdvertisement(bool force = false)
        {
            if (!_steamRelayActive || _host == null)
                return;

            ServerConfig cfg = _host.Config;
            int max = cfg != null ? Math.Max(1, cfg.MaxClients) : 16;
            bool shouldAdvertise = !_host.IsDraining && !_host.IsSessionLocked && _host.PlayingCount < max;
            if (!force && shouldAdvertise == _lastSteamAdvertised)
                return;

            ulong steamId = SteamLink.MyId;
            if (shouldAdvertise && steamId == 0UL)
                return;

            _lastSteamAdvertised = shouldAdvertise;
            int port = _transport != null ? _transport.BoundPort : (cfg != null ? cfg.Port : 7777);
            try { SteamLink.PublishDedicatedServer(shouldAdvertise ? "steam:" + steamId : "", port, shouldAdvertise); } catch { }
        }

        private void CleanupSteamRelay()
        {
            _steamRelayActive = false;
            _lastSteamAdvertised = false;

            if (_steamHooksOwned)
            {
                SteamLink.PeerClosed = null;
                SteamLink.PeerAdmitted = null;
                try { SteamLink.PublishDedicatedServer("", 0, false); } catch { }
            }

            if (_tunnel != null)
            {
                try { _tunnel.Stop(); } catch { }
                _tunnel = null;
            }

            if (_steamHooksOwned)
            {
                try { SteamLink.CloseRelay(); } catch { }
                _steamHooksOwned = false;
            }
        }

        private static void WipeWorldArtifactsLocked(string targetWorldDir, bool includeTemplate)
        {
            string genDir = Path.Combine(targetWorldDir, "generations");
            string opDir = Path.Combine(targetWorldDir, "operations");
            string curMan = Path.Combine(targetWorldDir, "current.manifest");
            string prevMan = Path.Combine(targetWorldDir, "previous.manifest");
            if (Directory.Exists(genDir)) Directory.Delete(genDir, recursive: true);
            if (Directory.Exists(opDir)) Directory.Delete(opDir, recursive: true);
            if (File.Exists(curMan)) File.Delete(curMan);
            if (File.Exists(curMan + ".bak")) File.Delete(curMan + ".bak");
            if (File.Exists(prevMan)) File.Delete(prevMan);
            if (File.Exists(prevMan + ".bak")) File.Delete(prevMan + ".bak");
            if (includeTemplate)
            {
                string tpl = Path.Combine(targetWorldDir, "template.save");
                if (File.Exists(tpl)) File.Delete(tpl);
                if (File.Exists(tpl + ".bak")) File.Delete(tpl + ".bak");
            }
        }

        private static ServerConfig PrepareServerConfig(
            string worldDir,
            int port,
            bool enableSteam,
            string worldName,
            ServerConfig overrideConfig,
            ClientIdentity ownerIdentity,
            bool standaloneFreshSeed,
            bool resetExistingWorld)
        {
            string cfgPath = Path.Combine(worldDir, "server.config.json");
            ServerConfig cfg;
            if (overrideConfig != null)
            {
                cfg = overrideConfig;
            }
            else if (resetExistingWorld)
            {
                cfg = new ServerConfig
                {
                    WorldDirectory = ".",
                    WorldId = Guid.NewGuid().ToString("N"),
                    CrewMode = ServerConfig.CrewModeSoloTeams,
                    SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
                    SharedCrewWalletDefault = false,
                    UseRealStarterWorld = true,
                    ConfigFilePath = cfgPath,
                };
            }
            else if (File.Exists(cfgPath) || File.Exists(cfgPath + ".bak"))
            {
                cfg = ServerConfig.LoadOrCreate(worldDir);
            }
            else
            {
                cfg = new ServerConfig
                {
                    WorldDirectory = ".",
                    UseRealStarterWorld = true,
                    ConfigFilePath = cfgPath,
                };
            }

            if (resetExistingWorld)
            {
                cfg.ImportSave = "";
                cfg.ImportSavePath = "";
                cfg.UseRealStarterWorld = true;
                cfg.WorldId = Guid.NewGuid().ToString("N");
            }
            else if (standaloneFreshSeed)
            {
                cfg.UseRealStarterWorld = true;
            }
            if (!string.IsNullOrWhiteSpace(worldName))
                cfg.WorldName = worldName.Trim();
            if (string.IsNullOrWhiteSpace(cfg.WorldId))
                cfg.WorldId = Guid.NewGuid().ToString("N");
            if (overrideConfig == null || string.IsNullOrWhiteSpace(overrideConfig.BindAddress))
                cfg.BindAddress = "0.0.0.0";

            cfg.Port = port;
            cfg.AllowSteamFriendJoin = enableSteam;

            if (string.IsNullOrWhiteSpace(cfg.AdminToken))
                cfg.AdminToken = Guid.NewGuid().ToString("N");

            if (cfg.AdminIds == null)
                cfg.AdminIds = new System.Collections.Generic.List<string>();

            if (ownerIdentity != null && ownerIdentity.PlayerId != Guid.Empty)
            {
                string adminId = ownerIdentity.PlayerId.ToString("N");
                bool exists = false;
                for (int i = 0; i < cfg.AdminIds.Count; i++)
                {
                    if (string.Equals(cfg.AdminIds[i], adminId, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                    cfg.AdminIds.Add(adminId);
            }

            if (overrideConfig == null)
            {
                var requiredGuids = new System.Collections.Generic.List<string>();
                ModCapabilityEntry[] localCaps = DedicatedModCapabilities.CollectLocalCapabilities(null);
                for (int i = 0; i < localCaps.Length; i++)
                {
                    ModCapabilityEntry cap = localCaps[i];
                    if (cap == null || string.IsNullOrWhiteSpace(cap.Guid))
                        continue;
                    if (ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(cap.Guid) ||
                        !ModSync.IsEmbeddedHostRequiredSimulationGuid(cap.Guid))
                    {
                        continue;
                    }
                    string spec = !string.IsNullOrWhiteSpace(cap.Version)
                        ? (cap.Guid.Trim() + "@" + cap.Version.Trim())
                        : cap.Guid.Trim();
                    requiredGuids.Add(spec);
                }
                cfg.RequiredModGuids = requiredGuids;
            }

            return cfg;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string TryGetBepInPluginPathSafe()
        {
            try { return Paths.PluginPath ?? ""; }
            catch { return ""; }
        }

        private static ClientIdentity LoadOrCreateOwnerIdentity()
        {
            string fileName = LocalInstanceSlot.FormatSlotFileName("coop_identity.key", LocalInstanceSlot.CurrentSlot);
            string keyPath = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(Paths.ConfigPath))
                    keyPath = Path.Combine(Paths.ConfigPath, "SailwindCoop", fileName);
            }
            catch
            {
                keyPath = null;
            }

            if (string.IsNullOrWhiteSpace(keyPath))
                keyPath = Path.Combine(Path.GetTempPath(), "SailwindCoop", fileName);

            return IdentityCrypto.LoadOrCreateKeyFile(keyPath);
        }

        private static string ResolveWorldDirectory(string explicitWorldDir, string worldName)
        {
            if (!string.IsNullOrWhiteSpace(explicitWorldDir))
                return Path.GetFullPath(explicitWorldDir.Trim());

            string root = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(Paths.ConfigPath))
                    root = Path.Combine(Paths.ConfigPath, "SailwindCoop", "embedded-worlds");
            }
            catch
            {
                root = null;
            }

            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Path.GetTempPath(), "SailwindCoop", "embedded-worlds");

            string folder = SanitizeFolderName(worldName);
            return Path.Combine(root, folder);
        }

        private static string SanitizeFolderName(string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
                return "default";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(worldName.Length);
            string trimmed = worldName.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (ch == invalid[j])
                    {
                        bad = true;
                        break;
                    }
                }
                sb.Append(bad ? '_' : ch);
            }

            string result = sb.ToString().Trim('.', ' ');
            return result.Length == 0 ? "default" : result;
        }

        private static bool HasValidWorldCheckpoint(string worldDir)
        {
            return File.Exists(Path.Combine(worldDir, "template.save")) &&
                   (File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                    File.Exists(Path.Combine(worldDir, "previous.manifest")));
        }

        private static bool TryFindCurrentVanillaSave(out string savePath)
        {
            savePath = null;
            try
            {
                return TryFindCurrentVanillaSaveCore(out savePath);
            }
            catch
            {
                savePath = null;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryFindCurrentVanillaSaveCore(out string savePath)
        {
            savePath = null;
            if (string.IsNullOrEmpty(UnityEngine.Application.persistentDataPath))
                return false;

            int slot = SaveSlots.currentSlot;
            if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot)
                return false;

            string candidate = SaveSlots.GetSlotSavePath(slot);
            if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
                return false;
            if (!AtomicSaveFile.LooksLikeValidSaveFile(candidate))
                return false;

            savePath = candidate;
            return true;
        }
    }
}
