using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string worldDir = Path.Combine(Environment.CurrentDirectory, "world");
            int? portOverride = null;
            string bindOverride = null;
            int? maxClientsOverride = null;
            bool smokeBoot = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--world", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    worldDir = Path.GetFullPath(args[++i]);
                }
                else if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) || p < 0 || p > 65535)
                    {
                        Console.Error.WriteLine("Invalid --port value.");
                        return 2;
                    }
                    portOverride = p;
                }
                else if (string.Equals(arg, "--bind", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    bindOverride = args[++i];
                }
                else if (string.Equals(arg, "--max-clients", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) || m < 1 || m > 256)
                    {
                        Console.Error.WriteLine("Invalid --max-clients value.");
                        return 2;
                    }
                    maxClientsOverride = m;
                }
                else if (string.Equals(arg, "--smoke-boot", StringComparison.OrdinalIgnoreCase))
                {
                    smokeBoot = true;
                }
                else if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) || arg == "-h")
                {
                    PrintUsage();
                    return 0;
                }
            }

            ServerConfig cfg = ServerConfig.LoadOrCreate(worldDir);
            if (portOverride.HasValue) cfg.Port = portOverride.Value;
            if (!string.IsNullOrEmpty(bindOverride)) cfg.BindAddress = bindOverride;
            if (maxClientsOverride.HasValue) cfg.MaxClients = maxClientsOverride.Value;

            using (var transport = new LiteNetLibWorldTransport(15, 15000))
            {
                if (!transport.Start(cfg.BindAddress, smokeBoot ? 0 : cfg.Port, cfg.MaxClients))
                {
                    Console.Error.WriteLine("[SailwindCoop.Server] Failed to bind UDP socket on " + cfg.BindAddress + ":" + cfg.Port);
                    return 3;
                }

                using (var host = new WorldServerHost(worldDir, transport, cfg))
                {
                    int actualPort = transport.BoundPort;
                    Console.WriteLine("[SailwindCoop.Server] Started world=" + host.Database.WorldId +
                        " dir=\"" + worldDir + "\" udp=" + cfg.BindAddress + ":" + actualPort +
                        " maxClients=" + cfg.MaxClients +
                        " protocol=" + Protocol.Version +
                        " walReplayed=" + host.ReplayedWalRecords +
                        " gen=" + host.Checkpoints.CurrentGeneration);

                    if (!string.IsNullOrWhiteSpace(cfg.PublicEndpoint) && actualPort > 0)
                        Console.WriteLine("[SailwindCoop.Server] Join link: " + SteamJoinLink.FormatServer(cfg.PublicEndpoint, actualPort));

                    if (smokeBoot)
                    {
                        long baseMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        for (int t = 0; t < 5; t++)
                            host.Tick(baseMs + t * 50L);
                        Console.WriteLine("[SailwindCoop.Server] Smoke status: " + host.ExecuteAdminCommand("status"));
                        host.DrainAndSave();
                        Console.WriteLine("[SailwindCoop.Server] Smoke boot cleanly saved and exited.");
                        return 0;
                    }

                    RunInteractiveLoop(host, cfg.TicksPerSecond);
                    host.DrainAndSave();
                    Console.WriteLine("[SailwindCoop.Server] Shutdown complete.");
                    return 0;
                }
            }
        }

        private static void RunInteractiveLoop(WorldServerHost host, int ticksPerSecond)
        {
            int stepMs = Math.Max(15, 1000 / Math.Max(1, ticksPerSecond));
            var stopSignal = new ManualResetEventSlim(false);
            var commands = new ConcurrentQueue<string>();

            Console.CancelKeyPress += (sender, e) =>
            {
                e.Cancel = true;
                stopSignal.Set();
            };

            if (!Console.IsInputRedirected)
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
            }

            var sw = Stopwatch.StartNew();
            while (!stopSignal.IsSet)
            {
                long startMs = sw.ElapsedMilliseconds;

                while (commands.TryDequeue(out string cmd))
                {
                    string reply = host.ExecuteAdminCommand(cmd);
                    Console.WriteLine("[Admin] " + reply);
                }

                host.Tick(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                int spentMs = (int)(sw.ElapsedMilliseconds - startMs);
                int waitMs = stepMs - spentMs;
                if (waitMs > 0)
                    stopSignal.Wait(waitMs);
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("SailwindCoop.Server (--world <dir>) (--port <udpPort>) (--bind <ip>) (--max-clients <n>) (--smoke-boot)");
            Console.WriteLine("Interactive console commands: status, save, pause [on|off], kick <netId>, ban <id>, drain, stop");
        }
    }
}
