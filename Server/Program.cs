using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static partial class Program
    {
        private static readonly string ServerModVersion = ResolveModVersion();

        private static string ResolveModVersion()
        {
            string info = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                if (plus > 0) info = info.Substring(0, plus);
                string cleaned = ModVersions.Clean(info);
                if (cleaned.Length > 0) return cleaned;
            }
            Version v = typeof(Program).Assembly.GetName().Version;
            return v != null ? (v.Major + "." + v.Minor + "." + Math.Max(0, v.Build)) : "0.13.0";
        }

        private static int Main(string[] args)
        {
            try
            {
                var utf8NoBom = new UTF8Encoding(false);
                Console.OutputEncoding = utf8NoBom;
                Console.InputEncoding = utf8NoBom;
            }
            catch { }

            string baseDir = ResolveServerBaseDirectory();
            string configArg = null;
            string worldArg = null;
            int? portOverride = null;
            string bindOverride = null;
            int? maxClientsOverride = null;
            string nameOverride = null;
            string passcodeOverride = null;
            string importSaveArg = null;
            string inspectSavePath = null;
            string inspectSaveJsonPath = null;
            string inspectWorldJsonDir = null;
            string resetPlayerArg = null, rpcId = null;
            string statusFileArg = null;
            int? regionOverride = null;
            bool smokeBoot = false;
            bool noPause = false;

            for (int p = 0; p < args.Length; p++)
            {
                if (string.Equals(args[p], "--smoke-boot", StringComparison.OrdinalIgnoreCase))
                    smokeBoot = true;
                else if (string.Equals(args[p], "--no-pause", StringComparison.OrdinalIgnoreCase))
                    noPause = true;
            }

            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --config."); return ReturnError(2, smokeBoot, noPause); }
                        configArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--world", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --world."); return ReturnError(2, smokeBoot, noPause); }
                        worldArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--import-save", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --import-save."); return ReturnError(2, smokeBoot, noPause); }
                        importSaveArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--inspect-save", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --inspect-save."); return ReturnError(2, smokeBoot, noPause); }
                        inspectSavePath = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--inspect-save-json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --inspect-save-json."); return ReturnError(2, smokeBoot, noPause); }
                        inspectSaveJsonPath = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--inspect-world-json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --inspect-world-json."); return ReturnError(2, smokeBoot, noPause); }
                        inspectWorldJsonDir = Path.GetFullPath(args[++i]);
                    }
                    else if (arg == "--world-rpc-file" && i + 1 < args.Length)
                        rpcId = args[++i];
                    else if (string.Equals(arg, "--reset-player", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --reset-player."); return ReturnError(2, smokeBoot, noPause); }
                        resetPlayerArg = args[++i];
                    }
                    else if (string.Equals(arg, "--status-file", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --status-file."); return ReturnError(2, smokeBoot, noPause); }
                        statusFileArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --name."); return ReturnError(2, smokeBoot, noPause); }
                        nameOverride = args[++i];
                    }
                    else if (string.Equals(arg, "--passcode", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --passcode."); return ReturnError(2, smokeBoot, noPause); }
                        passcodeOverride = args[++i];
                    }
                    else if (string.Equals(arg, "--region", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --region."); return ReturnError(2, smokeBoot, noPause); }
                        if (!ServerConfig.TryParseRegion(args[++i], out int r))
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] Invalid --region value (use alankh, emerald, or aestrin).");
                            return ReturnError(2, smokeBoot, noPause);
                        }
                        regionOverride = r;
                    }
                    else if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length ||
                            !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ||
                            p < 0 || p > 65535)
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] Invalid --port value.");
                            return ReturnError(2, smokeBoot, noPause);
                        }
                        portOverride = p;
                    }
                    else if (string.Equals(arg, "--bind", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --bind."); return ReturnError(2, smokeBoot, noPause); }
                        bindOverride = args[++i];
                    }
                    else if (string.Equals(arg, "--max-clients", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length ||
                            !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) ||
                            m < 1 || m > 250)
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] Invalid --max-clients value (1..250).");
                            return ReturnError(2, smokeBoot, noPause);
                        }
                        maxClientsOverride = m;
                    }
                    else if (string.Equals(arg, "--smoke-boot", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--no-pause", StringComparison.OrdinalIgnoreCase))
                    {
                        // Startup reads these flags before argument validation so they also apply to early failures.
                    }
                    else if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) || arg == "-h")
                    {
                        PrintUsage();
                        return 0;
                    }
                    else
                    {
                        Console.Error.WriteLine("[SailwindCoop.Server] Unknown option: " + arg + " (run with --help for usage).");
                        return ReturnError(2, smokeBoot, noPause);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SailwindCoop.Server] Invalid command line argument: " + ex.Message);
                return ReturnError(2, smokeBoot, noPause);
            }

            if (!string.IsNullOrEmpty(inspectSavePath))
                return ReturnError(InspectSaveFile(inspectSavePath), smokeBoot, noPause);
            if (!string.IsNullOrEmpty(inspectSaveJsonPath))
                return ReturnError(InspectSaveFileJson(inspectSaveJsonPath), smokeBoot, noPause);
            if (rpcId != null) return OfflineRpc(configArg, worldArg, rpcId);
            if (!string.IsNullOrEmpty(inspectWorldJsonDir))
                return ReturnError(InspectWorldDirectoryJson(inspectWorldJsonDir, configArg, worldArg, baseDir), smokeBoot, noPause);
            if (!string.IsNullOrEmpty(resetPlayerArg))
                return ReturnError(ResetPlayerOfflineCli(resetPlayerArg, configArg, worldArg, baseDir), smokeBoot, noPause);

            string configPath;
            string configDir;
            string worldDir;
            ServerConfig cfg;
            bool createdNewConfig;
            try
            {
                if (!string.IsNullOrWhiteSpace(configArg))
                {
                    configPath = configArg;
                    configDir = Path.GetDirectoryName(configPath);
                    if (string.IsNullOrWhiteSpace(configDir)) configDir = baseDir;
                    cfg = ServerConfig.LoadOrCreateFromFile(configPath, out createdNewConfig, defaultWorldDirectory: "world");
                    worldDir = !string.IsNullOrWhiteSpace(worldArg)
                        ? worldArg
                        : cfg.ResolveWorldDirectory(configDir);
                    cfg.SecondarySaveSearchDir = configDir;
                }
                else if (!string.IsNullOrWhiteSpace(worldArg))
                {
                    worldDir = worldArg;
                    configDir = worldDir;
                    configPath = Path.Combine(worldDir, "server.config.json");
                    cfg = ServerConfig.LoadOrCreateFromFile(configPath, out createdNewConfig, defaultWorldDirectory: ".");
                    cfg.SecondarySaveSearchDir = "";
                }
                else
                {
                    configDir = baseDir;
                    configPath = Path.Combine(baseDir, "server.config.json");
                    cfg = ServerConfig.LoadOrCreateFromFile(configPath, out createdNewConfig, defaultWorldDirectory: "world");
                    worldDir = cfg.ResolveWorldDirectory(baseDir);
                    cfg.SecondarySaveSearchDir = baseDir;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SailwindCoop.Server] Failed to read configuration: " + ex.Message);
                return ReturnError(2, smokeBoot, noPause);
            }

            string statusFilePath = !string.IsNullOrWhiteSpace(statusFileArg)
                ? statusFileArg
                : Path.Combine(configDir, "logs", "server.status.json");

            using (var logger = new ServerLogger(Path.Combine(configDir, "logs")))
            {
                if (createdNewConfig)
                    logger.Info("Created default server.config.json at \"" + configPath + "\"");

                // Apply CLI overrides in memory for this run without mutating server.config.json on disk.
                if (portOverride.HasValue) cfg.Port = portOverride.Value;
                if (!string.IsNullOrEmpty(bindOverride)) cfg.BindAddress = bindOverride;
                if (maxClientsOverride.HasValue) cfg.MaxClients = maxClientsOverride.Value;
                if (!string.IsNullOrWhiteSpace(nameOverride)) cfg.WorldName = nameOverride.Trim();
                if (passcodeOverride != null) cfg.Passcode = passcodeOverride;
                if (regionOverride.HasValue) cfg.StartRegion = regionOverride.Value;

                bool hasExistingWorld = File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                                        File.Exists(Path.Combine(worldDir, "previous.manifest")) ||
                                        WorldServerHost.HasExistingCheckpointArtifacts(worldDir);
                if (!string.IsNullOrWhiteSpace(importSaveArg))
                {
                    if (!hasExistingWorld && !VanillaSaveImporter.LooksLikeNrbfSaveFile(importSaveArg))
                    {
                        logger.Error("Save file not found or not a valid Sailwind save: " + importSaveArg);
                        return ReturnError(2, smokeBoot, noPause);
                    }
                    cfg.ImportSavePath = importSaveArg;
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
                        return ReturnError(2, smokeBoot, noPause);
                    }
                    if (!hasExistingWorld && !VanillaSaveImporter.LooksLikeNrbfSaveFile(resolvedImport))
                    {
                        logger.Error("ImportSave in server.config.json was not found or is not a valid Sailwind save: " + resolvedImport);
                        return ReturnError(2, smokeBoot, noPause);
                    }
                    cfg.ImportSavePath = resolvedImport;
                }

                using (var transport = new LiteNetLibWorldTransport(2, 45000))
                {
                    bool transportStarted;
                    try
                    {
                        transportStarted = transport.Start(cfg.BindAddress, smokeBoot ? 0 : cfg.Port, cfg.MaxClients);
                    }
                    catch (Exception ex)
                    {
                        logger.Error("Failed to bind UDP socket on " + cfg.BindAddress + ":" + cfg.Port + ": " + ex.Message);
                        return ReturnError(3, smokeBoot, noPause);
                    }

                    if (!transportStarted)
                    {
                        logger.Error("Failed to bind UDP socket on " + cfg.BindAddress + ":" + cfg.Port +
                            ". Verify BindAddress and check if another program already uses port " + cfg.Port + ".");
                        return ReturnError(3, smokeBoot, noPause);
                    }

                    if (OperatingSystem.IsWindows() && !smokeBoot)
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
                        using (var host = new WorldServerHost(worldDir, transport, cfg))
                        {
                            host.LogSink = logger.Info;
                            if (cfg.EnableServerPlugins)
                            {
                                SeedOrUpdateBundledServerPlugins(baseDir, configDir, cfg.ServerPluginsDirectory, logger.Info);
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
                                        ModVersion = ServerModVersion,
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
                                    logger.Info("Join link: " + SteamJoinLink.FormatServer(cfg.PublicEndpoint, actualPort));
                                else if (cfg.AllowSteamFriendJoin && !smokeBoot && actualPort > 0)
                                    logger.Info("Tip: Set PublicEndpoint in server.config.json to advertise 1-click internet Steam Friend Join (srv:<PublicEndpoint>:" + actualPort + ").");

                                WriteStatusSnapshotSafe(statusFilePath, host, "running", actualPort, serverUptime.ElapsedMilliseconds / 1000L);

                                if (!smokeBoot && !Console.IsInputRedirected)
                                    logger.Info("Commands: help, players, status, save, pause [on|off], kick, ban, unban, op, whitelist, modapi, plugins, reload-mods, stop (or Ctrl+C)");

                                if (smokeBoot)
                                {
                                    long baseMs = host.ClockMs;
                                    for (int t = 0; t < 5; t++)
                                        host.Tick(baseMs + t * 50L);
                                    logger.Info("Smoke status: " + host.ExecuteAdminCommand("status"));
                                    WriteStatusSnapshotSafe(statusFilePath, host, "running", actualPort, serverUptime.ElapsedMilliseconds / 1000L);
                                    host.DrainAndSave();
                                    WriteStatusSnapshotSafe(statusFilePath, host, "stopped", actualPort, serverUptime.ElapsedMilliseconds / 1000L);
                                    logger.Info("Smoke boot cleanly saved and exited.");
                                    return 0;
                                }

                                RunInteractiveLoop(host, cfg.TicksPerSecond, logger, () =>
                                    WriteStatusSnapshotSafe(statusFilePath, host, host.IsDraining ? "draining" : "running", actualPort, serverUptime.ElapsedMilliseconds / 1000L));
                                host.DrainAndSave();
                                WriteStatusSnapshotSafe(statusFilePath, host, "stopped", actualPort, serverUptime.ElapsedMilliseconds / 1000L);
                                logger.Info("Shutdown complete.");
                                return 0;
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
                        return ReturnError(4, smokeBoot, noPause);
                    }
                }
            }
        }

        private static void SeedOrUpdateBundledServerPlugins(string baseDir, string configDir, string configuredPluginsDir, Action<string> log)
        {
            try
            {
                string srcDir = Path.Combine(baseDir, "server_plugins");
                if (!Directory.Exists(srcDir) ||
                    new DirectoryInfo(srcDir).LinkTarget != null ||
                    (File.GetAttributes(srcDir) & FileAttributes.ReparsePoint) != 0)
                    return;

                string targetDir = ServerPluginLoader.ResolveConfinedDirectory(configDir, configuredPluginsDir, null);
                if (string.IsNullOrEmpty(targetDir))
                    return;

                StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string srcFull = TrimNonRootSep(Path.GetFullPath(srcDir));
                string targetFull = TrimNonRootSep(Path.GetFullPath(targetDir));
                if (string.Equals(srcFull, targetFull, pathCmp))
                    return;

                Directory.CreateDirectory(targetDir);
                string[] srcDlls = Directory.GetFiles(srcDir, "*.dll", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < srcDlls.Length; i++)
                {
                    string srcPath = Path.GetFullPath(srcDlls[i]);
                    string fileName = Path.GetFileName(srcPath);
                    if (string.IsNullOrEmpty(fileName) ||
                        fileName.StartsWith("SailwindCoop.", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fileName, "LiteNetLib.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (new FileInfo(srcPath).LinkTarget != null ||
                        (File.GetAttributes(srcPath) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    string dstPath = Path.Combine(targetDir, fileName);
                    if (new FileInfo(dstPath).LinkTarget != null)
                        continue;
                    try
                    {
                        if ((File.GetAttributes(dstPath) & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }

                    if (File.Exists(dstPath + ".removed"))
                        continue;

                    string disabledPath = dstPath + ".disabled";
                    if (File.Exists(disabledPath))
                    {
                        if (new FileInfo(disabledPath).LinkTarget != null ||
                            (File.GetAttributes(disabledPath) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        UpdateFileIfHashDiffers(srcPath, disabledPath, log, fileName + ".disabled");
                        continue;
                    }

                    if (File.Exists(dstPath))
                    {
                        UpdateFileIfHashDiffers(srcPath, dstPath, log, fileName);
                        continue;
                    }

                    File.Copy(srcPath, dstPath, overwrite: false);
                    log?.Invoke("[ServerPluginLoader] Seeded bundled server plugin: " + fileName);
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("[ServerPluginLoader] Failed to seed bundled server plugins: " + ex.Message);
            }
        }

        private static string TrimNonRootSep(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            return fullPath.Length > root.Length
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;
        }

        private static void UpdateFileIfHashDiffers(string srcPath, string dstPath, Action<string> log, string label)
        {
            byte[] srcBytes = File.ReadAllBytes(srcPath);
            byte[] dstBytes = File.ReadAllBytes(dstPath);
            byte[] srcHash = System.Security.Cryptography.SHA256.HashData(srcBytes);
            byte[] dstHash = System.Security.Cryptography.SHA256.HashData(dstBytes);
            if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(srcHash, dstHash))
                return;

            string tmp = dstPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllBytes(tmp, srcBytes);
            File.Move(tmp, dstPath, overwrite: true);
            log?.Invoke("[ServerPluginLoader] Updated bundled server plugin: " + label);
        }

        private static string ResolveServerBaseDirectory()
        {
            string raw = AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(raw))
                return Environment.CurrentDirectory;
            return Path.GetFullPath(raw);
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        private static bool ShouldPauseOnExit(bool smokeBoot, bool noPause)
        {
            if (smokeBoot || noPause || !OperatingSystem.IsWindows())
                return false;
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
                return false;
            bool isWrapper = string.Equals(Environment.GetEnvironmentVariable("SAILWIND_SERVER_WRAPPER"), "1", StringComparison.Ordinal);
            try
            {
                var pids = new uint[4];
                uint maxExplorerPids = isWrapper ? 2u : 1u;
                return GetConsoleProcessList(pids, 4) <= maxExplorerPids;
            }
            catch
            {
                return false;
            }
        }

        private static int ReturnError(int code, bool smokeBoot, bool noPause)
        {
            if (code != 0 && ShouldPauseOnExit(smokeBoot, noPause))
            {
                try
                {
                    Console.Error.WriteLine();
                    Console.Error.Write("Press Enter to close...");
                    Console.ReadLine();
                }
                catch { }
            }
            return code;
        }

        private sealed class ServerLogger : IDisposable
        {
            private readonly object _gate = new object();
            private StreamWriter _writer;
            public string LogFilePath { get; }

            public ServerLogger(string logDirectory)
            {
                LogFilePath = Path.Combine(logDirectory, "server.log");
                FileStream fs = null;
                try
                {
                    Directory.CreateDirectory(logDirectory);
                    fs = new FileStream(LogFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                    if (fs.Length > 0)
                    {
                        string prevPath = Path.Combine(logDirectory, "server.prev.log");
                        try
                        {
                            using (var prevFs = new FileStream(prevPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                            {
                                fs.Position = 0;
                                fs.CopyTo(prevFs);
                            }
                        }
                        catch { }
                        fs.SetLength(0);
                        fs.Position = 0;
                    }
                    _writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: false)
                    {
                        AutoFlush = true,
                    };
                    fs = null;
                }
                catch
                {
                    try { fs?.Dispose(); } catch { }
                    _writer = null;
                }
            }

            public void Info(string message) => Write("INFO", Console.Out, message);
            public void Error(string message) => Write("ERROR", Console.Error, message);

            private void Write(string level, TextWriter console, string message)
            {
                DateTime now = DateTime.Now;
                string timeShort = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                string timeFull = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                lock (_gate)
                {
                    console.WriteLine("[" + timeShort + "] [" + level + "] " + message);
                    if (_writer != null)
                    {
                        try { _writer.WriteLine("[" + timeFull + "] [" + level + "] " + message); } catch { }
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_writer != null)
                    {
                        try { _writer.Dispose(); } catch { }
                        _writer = null;
                    }
                }
            }
        }

        private static void WriteStatusSnapshotSafe(string statusFilePath, WorldServerHost host, string state, int boundPort, long uptimeSeconds)
        {
            if (string.IsNullOrWhiteSpace(statusFilePath) || host == null) return;
            string tmpPath = statusFilePath + "." + Environment.ProcessId + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(statusFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var payload = host.BuildPanelStatusObject(state, boundPort, uptimeSeconds, ServerModVersion);
                string json = SimpleJson.SerializeObject(payload, pretty: true);
                File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmpPath, statusFilePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        private static void RunInteractiveLoop(WorldServerHost host, int ticksPerSecond, ServerLogger logger, Action onStatusTick)
        {
            int stepMs = Math.Max(15, 1000 / Math.Max(1, Math.Min(60, ticksPerSecond)));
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
                                    var panelReq = ReadPanelRequest(host.Config.ConfigFilePath, trimmed.Substring(12));
                                    if (rpc.Count < 8) rpc.Enqueue(panelReq);
                                    else ThreadPool.QueueUserWorkItem(_ => PublishPanelResponse(panelReq, WorldServerHost.AdminError("busy")));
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
                long nextWorldTickMs = sw.ElapsedMilliseconds;
                while (!stopSignal.IsSet)
                {
                    bool ranCommand = false;
                    if (rpc.TryDequeue(out var pending))
                    {
                        Dictionary<string, object> response;
                        try { response = host.RunVesselAdmin(pending.Body); }
                        catch (Exception ex)
                        {
                            logger.Info("Panel request failed: " + ex.GetType().Name);
                            response = WorldServerHost.AdminError("failed");
                        }
                        ThreadPool.QueueUserWorkItem(_ => PublishPanelResponse(pending, response));
                    }
                    while (commands.TryDequeue(out string cmd))
                    {
                        ranCommand = true;
                        string reply = host.ExecuteAdminCommand(cmd);
                        logger.Info("[Admin] " + reply);
                    }

                    host.PollNetwork();

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs >= nextWorldTickMs)
                    {
                        host.Tick(host.ClockMs);
                        nextWorldTickMs += stepMs;
                        long afterTickMs = sw.ElapsedMilliseconds;
                        if (nextWorldTickMs <= afterTickMs)
                            nextWorldTickMs = afterTickMs + stepMs;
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

                    int waitMs = (int)Math.Max(1L, Math.Min(2L, nextWorldTickMs - sw.ElapsedMilliseconds));
                    stopSignal.Wait(waitMs);
                }
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                try { sigTermReg?.Dispose(); } catch { }
                try { sigHupReg?.Dispose(); } catch { }
            }
        }

        private static int InspectSaveFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Console.Error.WriteLine("Save file not found: " + path);
                    return 2;
                }
                byte[] bytes = File.ReadAllBytes(path);
                if (!VanillaSaveImporter.TryParse(bytes, out ParsedVanillaSave parsed, out string err))
                {
                    Console.Error.WriteLine("Failed to parse save: " + err);
                    return 3;
                }
                Console.WriteLine("Save=\"" + path + "\" day=" + parsed.GameDay + " time=" + parsed.TimeOfDay.ToString("F2", CultureInfo.InvariantCulture) +
                    " lastPort=" + parsed.LastVisitedPort + " objects=" + parsed.Objects.Count + " prefabs=" + parsed.Prefabs.Count);
                if (parsed.HasPlayerPose)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  player pos=({0:F1},{1:F1},{2:F1}) rot=({3:F3},{4:F3},{5:F3},{6:F3})",
                        parsed.PlayerPosition.x, parsed.PlayerPosition.y, parsed.PlayerPosition.z,
                        parsed.PlayerRotation.x, parsed.PlayerRotation.y, parsed.PlayerRotation.z, parsed.PlayerRotation.w));
                for (int i = 0; i < parsed.Objects.Count; i++)
                {
                    ParsedSaveObject o = parsed.Objects[i];
                    if (o.HasCustomization || o.ExtraSetting)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "  obj idx={0} boat={1} extra={2} pos=({3:F1},{4:F1},{5:F1}) rot=({6:F3},{7:F3},{8:F3},{9:F3})",
                            o.SceneIndex, o.HasCustomization, o.ExtraSetting,
                            o.Position.x, o.Position.y, o.Position.z,
                            o.Rotation.x, o.Rotation.y, o.Rotation.z, o.Rotation.w));
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Failed to inspect save: " + ex.Message);
                return 3;
            }
        }

        private static int InspectSaveFileJson(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "valid", false },
                        { "error", "Save file not found: " + path },
                    }, pretty: false));
                    return 2;
                }
                byte[] bytes = File.ReadAllBytes(path);
                if (!VanillaSaveImporter.TryParse(bytes, out ParsedVanillaSave parsed, out string err))
                {
                    Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "valid", false },
                        { "error", string.IsNullOrWhiteSpace(err) ? "Failed to parse save." : err },
                    }, pretty: false));
                    return 3;
                }

                bool anyCustomizationSeen = false;
                for (int i = 0; i < parsed.Objects.Count; i++)
                {
                    if (parsed.Objects[i].HasCustomization)
                    {
                        anyCustomizationSeen = true;
                        break;
                    }
                }
                var ownedBoats = new List<object>();
                for (int i = 0; i < parsed.Objects.Count; i++)
                {
                    ParsedSaveObject o = parsed.Objects[i];
                    if (o.SceneIndex <= 0 || o.SceneIndex >= ushort.MaxValue ||
                        WorldPortCatalog.IsHouseSceneIndex((ushort)o.SceneIndex)) continue;
                    bool isOwnedBoat = anyCustomizationSeen
                        ? (o.HasCustomization && o.ExtraSetting)
                        : o.ExtraSetting;
                    if (!isOwnedBoat) continue;
                    ownedBoats.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "sceneIndex", o.SceneIndex },
                        { "hullName", WorldServerHost.DescribeBoatSceneIndex(o.SceneIndex) },
                        { "x", o.Position.x },
                        { "y", o.Position.y },
                        { "z", o.Position.z },
                    });
                }

                int worldItemCount = 0;
                for (int i = 0; i < parsed.Prefabs.Count; i++)
                {
                    ParsedSavePrefab sp = parsed.Prefabs[i];
                    if (sp == null) continue;
                    if (sp.InventorySlot >= 0 && sp.InventorySlot < 100) continue;
                    worldItemCount++;
                }

                object playerPosObj = parsed.HasPlayerPose
                    ? new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "x", parsed.PlayerPosition.x },
                        { "y", parsed.PlayerPosition.y },
                        { "z", parsed.PlayerPosition.z },
                    }
                    : null;

                Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", true },
                    { "error", "" },
                    { "gameDay", Math.Max(1, parsed.GameDay) },
                    { "timeOfDay", parsed.TimeOfDay },
                    { "lastVisitedPort", parsed.LastVisitedPort },
                    { "hasPlayerPose", parsed.HasPlayerPose },
                    { "playerPos", playerPosObj },
                    { "objectCount", parsed.Objects.Count },
                    { "itemCount", worldItemCount },
                    { "ownedBoats", ownedBoats },
                }, pretty: false));
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", ex.Message ?? "Failed to inspect save." },
                }, pretty: false));
                return 3;
            }
        }

        private static int InspectWorldDirectoryJson(string explicitInspectDir, string configArg, string worldArg, string baseDir)
        {
            try
            {
                ServerConfig cfg = null;
                string resolvedWorldDir = !string.IsNullOrWhiteSpace(explicitInspectDir)
                    ? explicitInspectDir
                    : (!string.IsNullOrWhiteSpace(worldArg) ? worldArg : null);

                if (!string.IsNullOrWhiteSpace(configArg))
                {
                    if (!ServerConfig.TryLoadReadOnlyFromFile(configArg, out cfg, out string cfgErr))
                    {
                        string msg = string.IsNullOrEmpty(cfgErr) ? ("Configuration file not found: " + configArg) : cfgErr;
                        Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "valid", false },
                            { "error", msg },
                        }, pretty: false));
                        return 2;
                    }
                    if (string.IsNullOrWhiteSpace(resolvedWorldDir))
                        resolvedWorldDir = cfg.ResolveWorldDirectory(Path.GetDirectoryName(configArg) ?? baseDir);
                }
                else if (!string.IsNullOrWhiteSpace(resolvedWorldDir))
                {
                    string[] searchPaths = new[]
                    {
                        Path.Combine(resolvedWorldDir, "server.config.json"),
                        Path.Combine(Directory.GetParent(Path.GetFullPath(resolvedWorldDir))?.FullName ?? baseDir, "server.config.json"),
                        Path.Combine(baseDir, "server.config.json"),
                    };
                    for (int i = 0; i < searchPaths.Length && cfg == null; i++)
                    {
                        if (!ServerConfig.TryLoadReadOnlyFromFile(searchPaths[i], out cfg, out string candidateErr) &&
                            !string.IsNullOrEmpty(candidateErr))
                        {
                            Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "valid", false },
                                { "error", candidateErr },
                            }, pretty: false));
                            return 2;
                        }
                    }
                }
                else
                {
                    string effectiveConfigPath = Path.Combine(baseDir, "server.config.json");
                    if (!ServerConfig.TryLoadReadOnlyFromFile(effectiveConfigPath, out cfg, out string baseCfgErr) &&
                        !string.IsNullOrEmpty(baseCfgErr))
                    {
                        Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "valid", false },
                            { "error", baseCfgErr },
                        }, pretty: false));
                        return 2;
                    }
                    resolvedWorldDir = cfg != null ? cfg.ResolveWorldDirectory(baseDir) : Path.Combine(baseDir, "world");
                }

                Dictionary<string, object> payload = WorldServerHost.InspectWorldOfflineObject(resolvedWorldDir, cfg ?? new ServerConfig(), ServerModVersion);
                Console.WriteLine(SimpleJson.SerializeObject(payload, pretty: false));
                bool valid = payload.TryGetValue("valid", out object vObj) && vObj is bool b && b;
                return valid ? 0 : 2;
            }
            catch (Exception ex)
            {
                Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", ex.Message ?? "Failed to inspect world." },
                }, pretty: false));
                return 3;
            }
        }

        private static int ResetPlayerOfflineCli(string targetIdentifier, string configArg, string worldArg, string baseDir)
        {
            try
            {
                ServerConfig cfg = null;
                string configDir;
                string worldDir;
                if (!string.IsNullOrWhiteSpace(configArg))
                {
                    if (!ServerConfig.TryLoadReadOnlyFromFile(configArg, out cfg, out string cfgErr))
                    {
                        Console.Error.WriteLine("[SailwindCoop.Server] " + (string.IsNullOrEmpty(cfgErr) ? ("Configuration file not found: " + configArg) : cfgErr));
                        return 2;
                    }
                    configDir = Path.GetDirectoryName(configArg) ?? baseDir;
                    worldDir = !string.IsNullOrWhiteSpace(worldArg) ? worldArg : cfg.ResolveWorldDirectory(configDir);
                }
                else if (!string.IsNullOrWhiteSpace(worldArg))
                {
                    worldDir = worldArg;
                    string[] searchPaths = new[]
                    {
                        Path.Combine(worldDir, "server.config.json"),
                        Path.Combine(Directory.GetParent(Path.GetFullPath(worldDir))?.FullName ?? baseDir, "server.config.json"),
                        Path.Combine(baseDir, "server.config.json"),
                    };
                    for (int i = 0; i < searchPaths.Length && cfg == null; i++)
                    {
                        if (!ServerConfig.TryLoadReadOnlyFromFile(searchPaths[i], out cfg, out string candidateErr) &&
                            !string.IsNullOrEmpty(candidateErr))
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] " + candidateErr);
                            return 2;
                        }
                    }
                }
                else
                {
                    configDir = baseDir;
                    string defaultCfg = Path.Combine(baseDir, "server.config.json");
                    if (!ServerConfig.TryLoadReadOnlyFromFile(defaultCfg, out cfg, out string cfgErr) &&
                        !string.IsNullOrEmpty(cfgErr))
                    {
                        Console.Error.WriteLine("[SailwindCoop.Server] " + cfgErr);
                        return 2;
                    }
                    cfg = cfg ?? new ServerConfig();
                    worldDir = cfg.ResolveWorldDirectory(configDir);
                }

                if (cfg == null)
                    cfg = new ServerConfig();

                int code = WorldServerHost.RunOfflineResetPlayer(worldDir, cfg, targetIdentifier, out string jsonResult, out string errMsg);
                if (code == 0)
                {
                    Console.WriteLine(jsonResult);
                    return 0;
                }

                if (!string.IsNullOrWhiteSpace(errMsg))
                    Console.Error.WriteLine("[SailwindCoop.Server] " + errMsg);
                return code;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SailwindCoop.Server] " + ex.Message);
                return 2;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("SailwindCoop.Server (defaults to server.config.json right next to the server executable)");
            Console.WriteLine("Options: (--config <file>) (--world <dir>) (--import-save <slot.save>) (--region alankh|emerald|aestrin)");
            Console.WriteLine("         (--name <worldName>) (--passcode <code>) (--port <udpPort>) (--bind <ip>) (--max-clients <n>)");
            Console.WriteLine("         (--inspect-save <slot.save>) (--inspect-save-json <slot.save>) (--inspect-world-json <worldDir>)");
            Console.WriteLine("         (--reset-player <playerId|pubKeyHex>) (--status-file <file>) (--smoke-boot) (--no-pause)");
            Console.WriteLine("Quick start: Edit WorldName/WorldDirectory/StartRegion/ImportSave in server.config.json and run start-server.bat or ./start-server.sh.");
            Console.WriteLine("Tip: Drop any Sailwind slot*.save next to server.config.json (or into WorldDirectory) on first boot to import an existing save.");
            Console.WriteLine("Interactive console commands: help, players (list), status, save, pause [on|off],");
            Console.WriteLine("                              kick <netId|name>, ban <netId|id>, unban <id>, bans, op <netId|id>, deop <id>, ops, whitelist, modapi, plugins, drain, stop");
        }
    }
}
