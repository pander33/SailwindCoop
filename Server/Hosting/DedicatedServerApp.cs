using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static class DedicatedServerApp
    {
        internal static ServerConfig ResolveStartupConfig(ServerCliOptions opt, out string configPath,
            out string configDir, out string worldDir, out bool createdNewConfig)
        {
            string explicitWorld = opt.WorldArg;
            bool explicitConfig = !string.IsNullOrWhiteSpace(opt.ConfigArg);
            bool worldOnly = !explicitConfig && !string.IsNullOrWhiteSpace(explicitWorld);
            if (!string.IsNullOrWhiteSpace(explicitWorld))
                CheckpointWriter.RequireNoPendingReplacement(explicitWorld);

            configDir = worldOnly ? explicitWorld
                : explicitConfig ? Path.GetDirectoryName(opt.ConfigArg) : opt.BaseDir;
            if (string.IsNullOrWhiteSpace(configDir)) configDir = opt.BaseDir;
            configPath = explicitConfig ? opt.ConfigArg : Path.Combine(configDir, "server.config.json");
            CheckpointWriter.RequireNoPendingReplacement(configDir);

            // Use the exact same candidate that will be loaded (including config
            // backup recovery or new defaults) to resolve the world before writing.
            string baseDir = configDir;
            string resolvedWorld = explicitWorld;
            ServerConfig config = ServerConfig.LoadOrCreateGuarded(configPath, out createdNewConfig,
                defaultWorldDirectory: worldOnly ? "." : "world",
                beforeWrite: candidate =>
                {
                    if (string.IsNullOrWhiteSpace(explicitWorld)) resolvedWorld = candidate.ResolveWorldDirectory(baseDir);
                    CheckpointWriter.RequireNoPendingReplacement(resolvedWorld);
                    DedicatedWorldProfile.Preflight(resolvedWorld, candidate);
                    DedicatedGameplayPolicy.Apply(candidate);
                    candidate.ValidateCargoTradeModes();
                    candidate.ValidateDurableCommandSource(resolvedWorld, !string.IsNullOrWhiteSpace(opt.ImportSaveArg),
                        standardStandaloneWorlds: true);
                    WorldServerHost.RequireUnstagedRecoveryLayout(resolvedWorld, candidate);
                });
            config.SecondarySaveSearchDir = worldOnly ? "" : configDir;
            worldDir = resolvedWorld;
            return config;
        }

        public static int Run(ServerCliOptions opt, string serverModVersion)
        {
            string configPath;
            string configDir;
            string worldDir;
            ServerConfig cfg;
            bool createdNewConfig;
            try
            {
                cfg = ResolveStartupConfig(opt, out configPath, out configDir, out worldDir, out createdNewConfig);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SailwindCoop.Server] Failed to read configuration: " + ex.Message);
                return ServerCliOptions.ReturnError(2, opt.SmokeBoot, opt.NoPause);
            }

            string statusFilePath = !string.IsNullOrWhiteSpace(opt.StatusFileArg)
                ? opt.StatusFileArg
                : Path.Combine(configDir, "logs", "server.status.json");

            using (var logger = new ServerLogger(Path.Combine(configDir, "logs")))
            {
                if (createdNewConfig)
                    logger.Info("Created default server.config.json at \"" + configPath + "\"");

                if (opt.PortOverride.HasValue) cfg.Port = opt.PortOverride.Value;
                if (!string.IsNullOrEmpty(opt.BindOverride)) cfg.BindAddress = opt.BindOverride;
                if (opt.MaxClientsOverride.HasValue) cfg.MaxClients = opt.MaxClientsOverride.Value;
                if (!string.IsNullOrWhiteSpace(opt.NameOverride)) cfg.WorldName = opt.NameOverride.Trim();
                if (opt.PasscodeOverride != null) cfg.Passcode = opt.PasscodeOverride;
                if (opt.RegionOverride.HasValue) cfg.StartRegion = opt.RegionOverride.Value;

                bool hasExistingWorld = File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                                        File.Exists(Path.Combine(worldDir, "previous.manifest")) ||
                                        WorldServerHost.HasExistingCheckpointArtifacts(worldDir);
                if (!string.IsNullOrWhiteSpace(opt.ImportSaveArg))
                {
                    if (!hasExistingWorld && !VanillaSaveImporter.LooksLikeNrbfSaveFile(opt.ImportSaveArg))
                    {
                        logger.Error("Save file not found or not a valid Sailwind save: " + opt.ImportSaveArg);
                        return ServerCliOptions.ReturnError(2, opt.SmokeBoot, opt.NoPause);
                    }
                    cfg.ImportSavePath = opt.ImportSaveArg;
                }
                else if (!string.IsNullOrWhiteSpace(cfg.ImportSave))
                {
                    string rawImport = cfg.ImportSave.Trim();
                    string resolvedImport;
                    try
                    {
                        resolvedImport = Path.IsPathRooted(rawImport)
                            ? Path.GetFullPath(rawImport)
                            : Path.GetFullPath(Path.Combine(configDir, rawImport));
                        if (!Path.IsPathRooted(rawImport) && !File.Exists(resolvedImport))
                        {
                            string worldRelative = Path.GetFullPath(Path.Combine(worldDir, rawImport));
                            if (File.Exists(worldRelative))
                                resolvedImport = worldRelative;
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Error("Invalid ImportSave path in server.config.json: " + ex.Message);
                        return ServerCliOptions.ReturnError(2, opt.SmokeBoot, opt.NoPause);
                    }
                    if (!hasExistingWorld && !VanillaSaveImporter.LooksLikeNrbfSaveFile(resolvedImport))
                    {
                        logger.Error("ImportSave in server.config.json was not found or is not a valid Sailwind save: " + resolvedImport);
                        return ServerCliOptions.ReturnError(2, opt.SmokeBoot, opt.NoPause);
                    }
                    cfg.ImportSavePath = resolvedImport;
                }

                using (var transport = new LiteNetLibWorldTransport(2, 45000))
                {
                    bool transportStarted;
                    try
                    {
                        transportStarted = transport.Start(cfg.BindAddress, opt.SmokeBoot ? 0 : cfg.Port, cfg.MaxClients);
                    }
                    catch (Exception ex)
                    {
                        logger.Error("Failed to bind UDP socket on " + cfg.BindAddress + ":" + cfg.Port + ": " + ex.Message);
                        return ServerCliOptions.ReturnError(3, opt.SmokeBoot, opt.NoPause);
                    }

                    if (!transportStarted)
                    {
                        logger.Error("Failed to bind UDP socket on " + cfg.BindAddress + ":" + cfg.Port +
                            ". Verify BindAddress and check if another program already uses port " + cfg.Port + ".");
                        return ServerCliOptions.ReturnError(3, opt.SmokeBoot, opt.NoPause);
                    }

                    if (OperatingSystem.IsWindows() && !opt.SmokeBoot)
                    {
                        try
                        {
                            string displayName = string.IsNullOrWhiteSpace(cfg.WorldName) ? "Sailwind Server" : cfg.WorldName.Trim();
                            Console.Title = "SailwindCoop.Server - " + displayName + " (UDP " + transport.BoundPort + ")";
                        }
                        catch { }
                    }

                    try
                    {
                        var serverUptime = Stopwatch.StartNew();
                        using (var pluginLoader = new ServerPluginLoader())
                        using (var host = new WorldServerHost(worldDir, transport, cfg, prelockedCheckpoints: null,
                            standardStandaloneWorlds: true))
                        {
                            host.LogSink = logger.Info;
                            if (host.Checkpoints.StoppedProfileBackup != null)
                                logger.Info("[Save] Verified stopped-world PRO6 rollback image: " + host.Checkpoints.StoppedProfileBackup +
                                    " (see COMPLETE.txt for its date and checkpoint; later progress is not included).");
                            if (cfg.EnableServerPlugins)
                            {
                                BundledPluginSeeder.SeedOrUpdate(opt.BaseDir, configDir, cfg.ServerPluginsDirectory, logger.Info);
                                pluginLoader.LoadFromConfig(host, configDir, logger.Info);
                            }
                            int actualPort = transport.BoundPort;
                            try
                            {
                                ulong lanSessionId = LanBeacon.StableSessionId(host.Database.WorldId);
                                transport.LanHostProvider = () =>
                                {
                                    int maxPlayers = Math.Max(1, cfg.MaxClients);
                                    int players = host.PlayingCount;
                                    int connected = host.ConnectedPeerCount;
                                    return new LanHost
                                    {
                                        SessionId = lanSessionId,
                                        ProtocolVersion = Protocol.Version,
                                        ModVersion = serverModVersion,
                                        HostName = string.IsNullOrWhiteSpace(cfg.WorldName) ? "Sailwind Server" : cfg.WorldName.Trim(),
                                        Players = players,
                                        MaxPlayers = maxPlayers,
                                        Accepting = !host.IsDraining && connected < maxPlayers,
                                        Address = cfg.BindAddress ?? "",
                                        Port = transport.BoundPort,
                                        IsDedicated = true,
                                    };
                                };
                                logger.Info("Started world=" + host.Database.WorldId +
                                    " name=\"" + cfg.WorldName + "\"" +
                                    " region=" + ServerConfig.FormatRegionName(cfg.StartRegion) +
                                    " origin=" + host.WorldBootstrapOrigin +
                                    " config=\"" + cfg.ResolveSavePath(worldDir) + "\"" +
                                    " dir=\"" + worldDir + "\"" +
                                    " log=\"" + logger.LogFilePath + "\"" +
                                    " udp=" + cfg.BindAddress + ":" + actualPort +
                                    " maxClients=" + cfg.MaxClients +
                                    " vessels=" + host.Database.Vessels.Count +
                                    " items=" + host.Database.Items.Count +
                                    " protocol=" + Protocol.Version +
                                    " walReplayed=" + host.ReplayedWalRecords +
                                    " gen=" + host.Checkpoints.CurrentGeneration);

                                if (!string.IsNullOrWhiteSpace(cfg.PublicEndpoint) && actualPort > 0)
                                {
                                    if (SteamJoinLink.TryFormatServer(cfg.PublicEndpoint, actualPort, out string link, out _))
                                        logger.Info("Join link: " + link);
                                    else
                                        logger.Warn("Invalid PublicEndpoint. Set a hostname, IPv4 or [IPv6] with an optional UDP port.");
                                }
                                else if (cfg.AllowSteamFriendJoin && string.IsNullOrWhiteSpace(cfg.PublicEndpoint))
                                    logger.Warn("AllowSteamFriendJoin=true but PublicEndpoint is empty. Internet Steam Friend Join cannot advertise this server. Set PublicEndpoint and check UDP forwarding/firewall, or disable AllowSteamFriendJoin for LAN only.");

                                StatusSnapshotWriter.WriteSafe(statusFilePath, host, "running", actualPort, serverUptime.ElapsedMilliseconds / 1000L, serverModVersion);

                                if (!opt.SmokeBoot && !Console.IsInputRedirected)
                                    logger.Info("Commands: help, players, status, save, backup, pause [on|off], kick, ban, unban, op, whitelist, modapi, plugins, reload-mods, stop (or Ctrl+C)");

                                if (opt.SmokeBoot)
                                {
                                    long baseMs = host.ClockMs;
                                    try
                                    {
                                        for (int t = 0; t < 5 && !host.RequiresStorageRecovery; t++)
                                            host.Tick(baseMs + t * 50L);
                                    }
                                    catch (WalRecoveryRequiredException) { } // FinishShutdown reports the fault.
                                    logger.Info("Smoke status: " + host.ExecuteAdminCommand("status"));
                                    StatusSnapshotWriter.WriteSafe(statusFilePath, host, "running", actualPort, serverUptime.ElapsedMilliseconds / 1000L, serverModVersion);
                                    return FinishShutdown(host, opt, logger, statusFilePath, actualPort, serverUptime, serverModVersion);
                                }

                                try
                                {
                                    using (var backups = new WorldBackupService(host, logger.Info, logger.Error))
                                    {
                                        RunInteractiveLoop(host, cfg.TicksPerSecond, logger, backups, () =>
                                            StatusSnapshotWriter.WriteSafe(statusFilePath, host, host.IsDraining ? "draining" : "running", actualPort, serverUptime.ElapsedMilliseconds / 1000L, serverModVersion));
                                    }
                                }
                                catch (WalRecoveryRequiredException) { } // FinishShutdown reports the fault.
                                return FinishShutdown(host, opt, logger, statusFilePath, actualPort, serverUptime, serverModVersion);
                            }
                            finally
                            {
                                host.LogSink = null;
                                transport.LanHostProvider = null;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Error("Failed to start world \"" + worldDir + "\": " + ex.Message);
                        return ServerCliOptions.ReturnError(4, opt.SmokeBoot, opt.NoPause);
                    }
                }
            }
        }

        private static int FinishShutdown(WorldServerHost host, ServerCliOptions opt, ServerLogger logger,
            string statusFilePath, int port, Stopwatch uptime, string modVersion)
        {
            bool saved = host.TryFinalizeShutdown(out string error);
            StatusSnapshotWriter.WriteSafe(statusFilePath, host, saved ? "stopped" : "save_failed",
                port, uptime.ElapsedMilliseconds / 1000L, modVersion);
            if (!saved)
            {
                logger.Error("Shutdown did not confirm a final checkpoint: " + error);
                return ServerCliOptions.ReturnError(4, opt.SmokeBoot, opt.NoPause);
            }

            logger.Info(opt.SmokeBoot ? "Smoke boot cleanly saved and exited." : "Shutdown complete.");
            return 0;
        }

        private static void RunInteractiveLoop(WorldServerHost host, int ticksPerSecond, ServerLogger logger, WorldBackupService backups, Action onStatusTick)
        {
            var stopSignal = new ManualResetEventSlim(false);
            var commands = new ConcurrentQueue<string>();
            var rpc = new ConcurrentQueue<PanelRequest>();

            ConsoleCancelEventHandler cancelHandler = (sender, e) =>
            {
                e.Cancel = true;
                stopSignal.Set();
            };
            Console.CancelKeyPress += cancelHandler;

            IDisposable sigTermReg = null;
            IDisposable sigHupReg = null;
            try { sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stopSignal.Set(); }); } catch { }
            try { sigHupReg = PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; stopSignal.Set(); }); } catch { }

            try
            {
                var inputThread = new Thread(() =>
                {
                    try
                    {
                        while (!stopSignal.IsSet)
                        {
                            string line = Console.ReadLine();
                            if (line == null) break;
                            string trimmed = line.Trim();
                            if (trimmed.Length == 0) continue;
                            if (string.Equals(trimmed, "quit", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(trimmed, "exit", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(trimmed, "stop", StringComparison.OrdinalIgnoreCase))
                            {
                                stopSignal.Set();
                                break;
                            }
                            if (trimmed.StartsWith("__panel_rpc ", StringComparison.Ordinal))
                            {
                                try
                                {
                                    var panelReq = PanelFileRpcHost.ReadRequest(host.Config.ConfigFilePath, trimmed.Substring(12));
                                    if (rpc.Count < 8) rpc.Enqueue(panelReq);
                                    else ThreadPool.QueueUserWorkItem(_ => PanelFileRpcHost.PublishResponse(panelReq, WorldServerHost.AdminError("busy")));
                                }
                                catch (Exception ex) { logger.Info("Panel request unavailable: " + ex.GetType().Name); }
                                continue;
                            }
                            commands.Enqueue(trimmed);
                        }
                    }
                    catch { }
                })
                {
                    IsBackground = true,
                    Name = "ServerConsoleInput",
                };
                inputThread.Start();

                var sw = Stopwatch.StartNew();
                long lastStatusWriteMs = 0;
                var cadence = new FixedTickCadence(Stopwatch.Frequency, ticksPerSecond, sw.ElapsedTicks, immediate: true);
                long lastPollAt = 0;
                var performance = host.Storage.Performance;
                while (!stopSignal.IsSet && !host.RequiresStorageRecovery)
                {
                    bool ranCommand = false;
                    if (rpc.TryDequeue(out var pending))
                    {
                        Dictionary<string, object> response;
                        try { response = host.RunPanelRpc(pending.Body); }
                        catch (Exception ex)
                        {
                            logger.Info("Panel request failed: " + ex.GetType().Name);
                            response = WorldServerHost.AdminError("failed");
                        }
                        ThreadPool.QueueUserWorkItem(_ => PanelFileRpcHost.PublishResponse(pending, response));
                    }
                    while (commands.TryDequeue(out string cmd))
                    {
                        ranCommand = true;
                        if (cmd.Equals("backup", StringComparison.OrdinalIgnoreCase))
                        {
                            backups.Request();
                            continue;
                        }
                        string reply = host.ExecuteAdminCommand(cmd);
                        if (cmd.Equals("help", StringComparison.OrdinalIgnoreCase) || cmd == "?")
                            reply += " | Local console: backup";
                        logger.Info("[Admin] " + reply);
                    }

                    if (!host.IsDraining) backups.Tick(sw.ElapsedMilliseconds);
                    long pollAt = Stopwatch.GetTimestamp();
                    if (lastPollAt != 0) performance.RecordPollGap(pollAt - lastPollAt);
                    lastPollAt = pollAt;
                    host.PollNetwork();

                    long now = sw.ElapsedTicks;
                    if (cadence.IsDue(now))
                    {
                        double delayMs = cadence.LatenessMs(now);
                        long start = Stopwatch.GetTimestamp();
                        host.Tick(host.ClockMs);
                        long elapsed = Stopwatch.GetTimestamp() - start;
                        bool resetDeadline = cadence.CompleteDedicatedTick(sw.ElapsedTicks);
                        performance.RecordTick(elapsed, cadence.PeriodMs, delayMs, resetDeadline);
                    }

                    if (host.IsDraining && host.ConnectedPeerCount == 0)
                    {
                        onStatusTick?.Invoke();
                        logger.Info("Drain complete (0 connected peers); shutting down cleanly.");
                        stopSignal.Set();
                        break;
                    }

                    if (ranCommand || sw.ElapsedMilliseconds - lastStatusWriteMs >= 1500)
                    {
                        lastStatusWriteMs = sw.ElapsedMilliseconds;
                        onStatusTick?.Invoke();
                    }

                    stopSignal.Wait(cadence.WaitMilliseconds(sw.ElapsedTicks));
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                try { sigTermReg?.Dispose(); } catch { }
                try { sigHupReg?.Dispose(); } catch { }
            }
        }
    }
}
