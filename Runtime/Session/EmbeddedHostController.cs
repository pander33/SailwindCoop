using System;
using System.Diagnostics;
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
        private FixedTickCadence _realtimeCadence;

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
            => StartNewOrFromCurrentSaveCore(port, enableSteam, worldName, overrideConfig, worldDirectory,
                steamFriendsOnly, forceExportFromSave, allowVanillaSaveImport, resetExistingWorld);

        internal bool StartNewOrFromCurrentSaveCore(
            int port,
            bool enableSteam,
            string worldName = null,
            ServerConfig overrideConfig = null,
            string worldDirectory = null,
            bool steamFriendsOnly = true,
            bool forceExportFromSave = false,
            bool allowVanillaSaveImport = true,
            bool resetExistingWorld = false,
            Action beforeStart = null,
            string expectedCheckpoint = null)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(EmbeddedHostController));

            if (port < 0 || port > 65535)
            {
                LastError = "Port must be between 0 and 65535.";
                return false;
            }

            string savePath = null;
            bool hasSave = allowVanillaSaveImport && TryFindCurrentVanillaSave(out savePath);
            byte[] forcedSaveBytes = null;
            SaveContainer forcedSource = null;
            if (forceExportFromSave)
            {
                if (!hasSave)
                {
                    LastError = "No valid current single-player save was found; the host was not started.";
                    return false;
                }

                // Pin the bytes before session teardown. A missing/unreadable source
                // must not quietly start a different world or alter the active scene.
                try { forcedSaveBytes = File.ReadAllBytes(savePath); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    LastError = "The current single-player save could not be read; the host was not started.";
                    return false;
                }
                if (!TryParseForcedExportSnapshot(forcedSaveBytes, out forcedSource))
                {
                    LastError = "The current single-player save is incomplete or unreadable; the host was not started.";
                    return false;
                }
            }

            beforeStart?.Invoke();
            Stop();
            LastError = "";
            SteamRelayNote = "";
            SourceSavePath = hasSave ? savePath : "";
            IsStandaloneNewWorld = !hasSave && string.Equals((worldName ?? "").Trim(), StandaloneNewWorldName, StringComparison.OrdinalIgnoreCase);
            _steamFriendsOnly = steamFriendsOnly;
            _syncedOnShutdown = false;

            string targetWorldDir = ResolveWorldDirectory(worldDirectory, worldName);
            WorldDirectory = targetWorldDir;

            CheckpointWriter prelocked = null;
            EmbeddedWorldReplacement replacement = null;
            try
            {
                Directory.CreateDirectory(targetWorldDir);

                prelocked = new CheckpointWriter(targetWorldDir);
                prelocked.AcquireWorldLock();

                ClientIdentity ownerIdentity = LoadOrCreateOwnerIdentity();
                _ownerPlayerId = ownerIdentity.PlayerId;

                // Save and re-export both need the existing config to be readable. Do not
                // discard checkpoints for reset/re-export until that prerequisite is checked,
                // even when an override supplies the in-memory settings.
                string configPath = Path.Combine(targetWorldDir, "server.config.json");
                ServerConfig.PreflightSave(configPath);
                bool hasCheckpoint = !resetExistingWorld && WorldServerHost.HasExistingCheckpointArtifacts(targetWorldDir);
                bool shouldReexport = hasSave && (!hasCheckpoint || forceExportFromSave);
                if ((resetExistingWorld || shouldReexport) && CheckpointWriter.HasDurableCommandLayoutIn(targetWorldDir))
                    throw new InvalidDataException("An existing durable command world cannot be reset or replaced in place.");
                // Recheck under world.lock. Neither a newly appeared checkpoint nor a
                // disappeared resume target is permission to start a different world.
                if (forceExportFromSave || expectedCheckpoint != null)
                    VerifySlotChoice(targetWorldDir, expectedCheckpoint);
                bool standaloneFreshSeed = resetExistingWorld || (!hasSave && !hasCheckpoint);
                ServerConfig cfg = PrepareServerConfig(targetWorldDir, port, enableSteam, worldName, overrideConfig, ownerIdentity, standaloneFreshSeed, resetExistingWorld);
                cfg.ValidateDurableCommandSource(targetWorldDir);
                if ((resetExistingWorld || shouldReexport) && cfg.DurableCommandWorld == true)
                    throw new InvalidDataException("Create durable command worlds as fresh worlds, not by replacing a save.");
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

                if (resetExistingWorld || shouldReexport)
                {
                    // Read the previous epoch while holding the live lock. Prepare the
                    // entire replacement in its own directory before switching artifacts.
                    ulong epoch = EmbeddedWorldReplacement.NextEpoch(targetWorldDir, prelocked);
                    replacement = new EmbeddedWorldReplacement(targetWorldDir);
                    replacement.PrepareConfig(cfg);
                    if (shouldReexport)
                    {
                        if (forcedSource != null)
                            WorldPackExporter.ExportSaveContainerToWorldDirectoryAtEpoch(forcedSource, forcedSaveBytes,
                                replacement.Candidate, worldName, ownerIdentity.PlayerId, epoch);
                        else
                            WorldPackExporter.ExportSaveToWorldDirectoryAtEpoch(File.ReadAllBytes(savePath),
                                replacement.Candidate, worldName, ownerIdentity.PlayerId, epoch);
                    }
                    else
                    {
                        using (var candidate = new CheckpointWriter(replacement.Candidate))
                        {
                            candidate.AcquireWorldLock();
                            candidate.EnsureTemplate();
                            WorldDatabase next = WorldDatabase.CreateStarterWorld(cfg.WorldId, cfg.StartRegion);
                            next.WorldEpoch = epoch;
                            candidate.WriteCheckpoint(next, Array.Empty<OperationReceiptRecord>());
                        }
                    }
                    replacement.Install(epoch);
                }
                else
                {
                    cfg.Save(configPath);
                }

                CheckpointWriter lockTransfer = prelocked;
                prelocked = null;
                _host = new WorldServerHost(targetWorldDir, _transport, cfg, lockTransfer, deferModSharingScan: true)
                {
                    EmbeddedOwnerPlayerId = _ownerPlayerId,
                };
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
                        () => ModSync.Excluded(),
#if !THUNDERSTORE
                        () => Plugin.Cfg != null && Plugin.Cfg.ShareMods != null && Plugin.Cfg.ShareMods.Value,
#endif
                        () => ModSync.ReadSettings("Host"));
                }
                if (_ownerPlayerId != Guid.Empty)
                    _host.Identity?.GrantAdmin(_ownerPlayerId.ToString("N"));

                if (enableSteam)
                    TryStartSteamHostRelay(cfg, steamFriendsOnly);

                _realtimeCadence = new FixedTickCadence(Stopwatch.Frequency, cfg.TicksPerSecond,
                    Stopwatch.GetTimestamp(), immediate: false);
                _running = true;
                replacement?.Complete(_host.Database.WorldEpoch);
                Plugin.Logger?.LogInfo("[EmbeddedHost] Started in '" + targetWorldDir + "' on port " + BoundPort +
                                       (SteamRelayActive ? " with Steam relay active" : ""));
                return true;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Plugin.Logger?.LogError("[EmbeddedHost] Failed to start: " + e);
                CleanupPartiallyStarted();
                if (replacement != null)
                {
                    try { replacement.RollBack(prelocked); }
                    catch (Exception rollbackError)
                    {
                        LastError += " Prior world retained in " + replacement.RecoveryDirectory + ".";
                        Plugin.Logger?.LogError("[EmbeddedHost] Restore incomplete: " + rollbackError);
                    }
                }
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
            int steps = _realtimeCadence.TakeEmbeddedTicks(Stopwatch.GetTimestamp());
            try
            {
                if (steps == 0) _host.PollNetwork();
                else
                    for (int i = 0; i < steps && _host != null && !_host.RequiresStorageRecovery; i++)
                        Tick(nowClockMs);
            }
            catch (WalRecoveryRequiredException) { } // Stop reports and preserves the recovery point.
            if (_host != null && _host.RequiresStorageRecovery) Stop();
        }

        internal bool ConnectLocalOwner(DedicatedClientSession localClient, string playerName,
            string avatar, int coopSlot, bool preserveOwnScene)
        {
            WorldServerHost host = _host;
            int port = BoundPort;
            if (!IsRunning || localClient == null || port <= 0 ||
                !host.HasEmbeddedOwner(_ownerPlayerId))
            {
                LastError = "The local embedded host is not ready.";
                return false;
            }

            localClient.SkipDiskStageForLocalHost = preserveOwnScene;
            localClient.IsLocalEmbeddedOwner = true;
            // Keep the host credential on this one in-process path. Do not copy it
            // to join targets, preferences, retry state or Steam/LAN advertisements.
            return localClient.Connect(IPAddress.Loopback.ToString(), port, playerName, avatar, coopSlot,
                host.Config.Passcode ?? "");
        }

        public void FlushNetworkAndWriteCheckpoint(DedicatedClientSession localClient = null)
        {
            if (!IsRunning || _host == null) return;
            FlushNetworkForCheckpoint(localClient);
            _host.WriteEmbeddedCheckpoint();
        }

        private void FlushNetworkForCheckpoint(DedicatedClientSession localClient)
        {
            _host.Wal?.EnsureCheckpointable();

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

                _host.Wal?.EnsureCheckpointable();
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
        }

        public string SyncWorldToSave(string targetSavePath = null, DedicatedClientSession localClient = null)
            => SyncWorldToSaveCore(targetSavePath, localClient, shuttingDown: false);

        private string SyncWorldToSaveCore(string targetSavePath, DedicatedClientSession localClient, bool shuttingDown)
        {
            if (!IsRunning || _host?.Database == null)
                throw new InvalidOperationException("Embedded host is not running.");

            if (shuttingDown) FlushNetworkForCheckpoint(localClient);
            else FlushNetworkAndWriteCheckpoint(localClient);

            return ExportWorldToSave(targetSavePath, localClient, shuttingDown);
        }

        private string ExportWorldToSave(string targetSavePath, DedicatedClientSession localClient, bool shuttingDown)
        {
            using (var staged = StageWorldToSave(targetSavePath, localClient, shuttingDown))
            {
                staged.Publish();
                Plugin.Logger?.LogInfo("[EmbeddedHost] Synced embedded world state to save: " + staged.TargetPath +
                    " (cloned=" + LastSyncClonedVesselCount + ", stored=" + LastSyncStoredVesselCount + " remain in hosted world)");
                return staged.TargetPath;
            }
        }

        private AtomicSaveFile.PreparedSlot StageWorldToSave(string targetSavePath, DedicatedClientSession localClient, bool shuttingDown)
        {
            string resolvedTarget = !string.IsNullOrWhiteSpace(targetSavePath)
                ? targetSavePath
                : (!string.IsNullOrWhiteSpace(SourceSavePath) ? SourceSavePath : null);

            LiveSceneExportOverlay liveOverlay = localClient != null
                ? LiveSceneSaveMerger.TryCaptureFromLiveScene()
                : null;
            WorldDatabase dbSnapshot = _host.CaptureVanillaExportSnapshot(shuttingDown);
            LiveSceneSaveMerger.CountNonVanillaVessels(dbSnapshot, out int clonedVessels, out int storedVessels);
            LastSyncClonedVesselCount = clonedVessels;
            LastSyncStoredVesselCount = storedVessels;

            return WorldPackExporter.StageDatabaseToSave(
                dbSnapshot,
                resolvedTarget,
                _host.Checkpoints?.TemplateBytes,
                _ownerPlayerId,
                preserveBackup: false, // Apply the exporter's slot policy at the resolved path.
                liveOverlay: liveOverlay);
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
                SyncWorldToSaveCore(null, localClient, shuttingDown: true);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                Plugin.Logger?.LogWarning("[EmbeddedHost] Auto-sync to the vanilla save failed: " + e.Message);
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

        internal bool TrySaveAndStopForMainMenu(DedicatedClientSession localClient, bool syncVanilla,
            bool useLiveVanillaScene, out string error)
        {
            if (!IsRunning)
            {
                error = "The embedded server is not running.";
                return false;
            }

            var host = _host;
            try
            {
                FlushNetworkForCheckpoint(localClient);
                if (!ReferenceEquals(host, _host))
                {
                    error = "The embedded server stopped while preparing the checkpoint.";
                    return false;
                }

                Func<AtomicSaveFile.PreparedSlot> stageVanilla = null;
                if (syncVanilla && HasSourceSave && !IsStandaloneNewWorld)
                {
                    stageVanilla = () => StageWorldToSave(null, useLiveVanillaScene ? localClient : null,
                        shuttingDown: false);
                }

                if (!host.TrySaveAndDrainEmbeddedForMenu(stageVanilla, out error))
                    return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }

            // Finalization was already confirmed by the save-first drain. Release the
            // local server and its transports without another disk write.
            Stop();
            return true;
        }

        public void Stop()
        {
            bool wasActive = _running || _host != null || _transport != null || _tunnel != null || _steamHooksOwned;
            _running = false;
            _realtimeCadence = default;

            bool saved = true;
            if (_host != null)
            {
                saved = _host.TryFinalizeShutdown(out string saveError);
                if (!saved)
                {
                    Plugin.Logger?.LogError("[EmbeddedHost] Stopped without confirming a final checkpoint: " + saveError);
                    CoopBehaviour.Notice("Hosted server stopped without saving the final checkpoint. Check the game log.");
                }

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

            if (wasActive && saved)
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
            _realtimeCadence = default;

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
            IDatagramRelay relay = SteamLink.OpenHost(steamFriendsOnly, publishPresence: false,
                rejectVerifiedAccount: _host.Identity.IsVerifiedSteamAccountBanned);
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
                cfg = ServerConfig.LoadOrCreateGuarded(cfgPath, out _, defaultWorldDirectory: ".",
                    beforeWrite: candidate => candidate.ValidateCargoTradeModes());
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

            // The caller can install a replacement checkpoint before it creates
            // WorldServerHost, so reject mixed cargo modes here as well.
            cfg.ValidateCargoTradeModes();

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

        internal static string PreviewSlotCheckpoint(string worldName)
            => ReadSlotCheckpoint(ResolveWorldDirectory(null, worldName));

        internal static string ReadSlotCheckpoint(string worldDir)
        {
            CheckpointWriter.RequireNoPendingReplacement(worldDir);
            if (!WorldServerHost.HasExistingCheckpointArtifacts(worldDir)) return null;
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(worldDir, out _, out _, out var manifest))
                throw new InvalidDataException("The hosted checkpoint could not be verified. Restore its backup before hosting.");
            CheckpointWriter.ReadCheckpointTemplate(worldDir, manifest, out string hash);
            return CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(manifest.ToJson() + hash));
        }

        internal static void VerifySlotChoice(string worldDir, string expectedCheckpoint)
        {
            if (!string.Equals(ReadSlotCheckpoint(worldDir), expectedCheckpoint, StringComparison.Ordinal))
                throw new InvalidDataException("The hosted checkpoint changed. Choose the world again.");
        }

        private static bool HasValidWorldCheckpoint(string worldDir)
        {
            return File.Exists(CheckpointWriter.TemplatePath(worldDir)) &&
                   (File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                    File.Exists(Path.Combine(worldDir, "previous.manifest")));
        }

        internal static bool TryParseForcedExportSnapshot(byte[] bytes, out SaveContainer source)
        {
            try
            {
                source = WorldPackExporter.ReadTrustedLocalSave(bytes);
                return true;
            }
            catch (Exception)
            {
                source = null;
                return false;
            }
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
