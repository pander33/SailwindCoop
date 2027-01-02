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
            => ResolveStartupConfig(opt, out configPath, out configDir, out worldDir, out createdNewConfig, out _);

        internal static ServerConfig ResolveStartupConfig(ServerCliOptions opt, out string configPath,
            out string configDir, out string worldDir, out bool createdNewConfig, out Action<string> publishStartupConfig)
        {
            var startup = PrepareStartup(opt, out configPath, out configDir);
            worldDir = startup.WorldDirectory;
            createdNewConfig = startup.CreatedNewConfig;
            publishStartupConfig = startup.PublishForTest;
            return startup.Config;
        }

        private static PlayableWorldStartup PrepareStartup(ServerCliOptions opt, out string configPath, out string configDir)
        {
            bool explicitConfig = !string.IsNullOrWhiteSpace(opt.ConfigArg);
            bool worldOnly = !explicitConfig && !string.IsNullOrWhiteSpace(opt.WorldArg);
            configDir = worldOnly ? opt.WorldArg : explicitConfig ? Path.GetDirectoryName(opt.ConfigArg) : opt.BaseDir;
            if (string.IsNullOrWhiteSpace(configDir)) configDir = opt.BaseDir;
            configPath = explicitConfig ? opt.ConfigArg : Path.Combine(configDir, "server.config.json");
            var startup = PlayableWorldStartup.PrepareDedicated(configPath, configDir, opt.WorldArg, worldOnly, opt.ImportSaveArg);
            if (opt.LabProvision != null)
            {
                if (!opt.LabProvision.Matches(startup.WorldDirectory, startup.Config.WorldId, opt.LabProvision.Owner) ||
                    !opt.LabProvision.MatchesConfig(startup.Config))
                    throw new InvalidDataException("LAB destination or private configuration changed.");
            }
            else if (AdminLabProvision.HasMarker(startup.WorldDirectory))
                throw new InvalidDataException("A previous disposable LAB cannot be reopened as an ordinary server. Create a fresh LAB.");
            return startup;
        }

        public static int Run(ServerCliOptions opt, string serverModVersion)
        {
            string configPath;
            string configDir;
            string worldDir;
            ServerConfig cfg;
            bool createdNewConfig;
            PlayableWorldStartup startup;
            try
            {
                startup = PrepareStartup(opt, out configPath, out configDir);
                cfg = startup.Config;
                worldDir = startup.WorldDirectory;
                createdNewConfig = startup.CreatedNewConfig;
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
                cfg.ServerModVersion = serverModVersion ?? "";
                if (opt.PortOverride.HasValue) cfg.Port = opt.PortOverride.Value;
                if (!string.IsNullOrEmpty(opt.BindOverride)) cfg.BindAddress = opt.BindOverride;
                if (opt.MaxClientsOverride.HasValue) cfg.MaxClients = opt.MaxClientsOverride.Value;
                if (!string.IsNullOrWhiteSpace(opt.NameOverride)) cfg.WorldName = opt.NameOverride.Trim();
                if (opt.PasscodeOverride != null) cfg.Passcode = opt.PasscodeOverride;
                if (opt.RegionOverride.HasValue) cfg.StartRegion = opt.RegionOverride.Value;

                ServerIdentity identity;
                try { identity = ServerIdentity.LoadOrCreate(Path.Combine(configDir, ServerIdentity.FileName)); }
                catch (Exception ex)
                {
                    logger.Error(ex.Message);
                    return ServerCliOptions.ReturnError(2, opt.SmokeBoot, opt.NoPause);
                }
                logger.Info("Server key: " + IdentityCrypto.ToHex(identity.PublicKey));

                using (var transport = new LiteNetLibWorldTransport(2, 45000) { Identity = identity })
                {
                    bool transportStarted;
                    try
                    {
                        transportStarted = opt.LabProvision != null
                            ? transport.StartAdminLabLoopback(cfg.Port, cfg.MaxClients)
                            : transport.Start(cfg.BindAddress, opt.SmokeBoot ? 0 : cfg.Port, cfg.MaxClients);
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
                        using (var host = startup.Open(transport, opt.LabProvision))
                        {
                            if (createdNewConfig)
                                logger.Info("Created default server.config.json at \"" + configPath + "\"");

                            host.LogSink = logger.Info;
                            foreach (string message in host.PrefabStartupLog) logger.Info(message);
                            if (opt.LabProvision == null && !opt.SmokeBoot)
                            {
                                host.History = new WorldEventHistory(Path.Combine(configDir, "logs", "world-history",
                                    WorldEventHistory.FileNameFor(host.Database.WorldId) + ".jsonl"), logger.Warn);
                                host.Diagnostics = new WorldEventHistory(Path.Combine(configDir, "logs", "world-diagnostics",
                                    WorldEventHistory.FileNameFor(host.Database.WorldId) + ".jsonl"), logger.Warn);
                                host.SupportTickets = new SupportTicketStore(Path.Combine(configDir, "logs", "support-tickets"), logger.Warn);
                            }
                            if (host.Config.UnknownModPolicyProblem.Length > 0)
                                logger.Warn("[Mods] " + host.Config.UnknownModPolicyProblem);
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
                                if (opt.LabProvision == null) transport.LanHostProvider = () =>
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
                                    using (WindowsTimerPeriod.Request())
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
                        if (SimpleJson.GetBool(response, "applied", false) ||
                            (SimpleJson.GetBool(response, "ok", false) &&
                             string.Equals(SimpleJson.GetString(pending.Body, "mode", ""), "checkpoint", StringComparison.OrdinalIgnoreCase)))
                        {
                            try
                            {
                                onStatusTick?.Invoke();
                                lastStatusWriteMs = sw.ElapsedMilliseconds;
                            }
                            catch (Exception ex) { logger.Info("Panel status refresh failed: " + ex.GetType().Name); }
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

                    if (host.AdminLabDrainFailed)
                    {
                        logger.Error("LAB final checkpoint failed; shutting down without claiming a saved world.");
                        stopSignal.Set();
                        break;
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
