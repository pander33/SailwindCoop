using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal sealed class ServerCliOptions
    {
        public string BaseDir = "";
        public string ConfigArg;
        public string WorldArg;
        public int? PortOverride;
        public string BindOverride;
        public int? MaxClientsOverride;
        public string NameOverride;
        public string PasscodeOverride;
        public string ImportSaveArg;
        public string InspectSavePath;
        public string InspectSaveJsonPath;
        public string InspectWorldJsonDir;
        public string ResetPlayerArg;
        public string RestoreBackupPath;
        public string ExportTransferPath;
        public bool TransferWorldOnly;
        public Guid TransferOwner;
        public string RpcId;
        public string StatusFileArg;
        public int? RegionOverride;
        public bool SmokeBoot;
        public bool NoPause;
        public bool ShowHelp;
        internal AdminLabProvision LabProvision;

        public static string ResolveModVersion()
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
            return v != null ? (v.Major + "." + v.Minor + "." + Math.Max(0, v.Build)) : "0.20.0";
        }

        public static string ResolveServerBaseDirectory()
        {
            string raw = AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(raw))
                return Environment.CurrentDirectory;
            return Path.GetFullPath(raw);
        }

        public static bool TryParse(string[] args, out ServerCliOptions options, out int exitCode)
        {
            options = new ServerCliOptions { BaseDir = ResolveServerBaseDirectory() };
            exitCode = 0;

            for (int p = 0; p < args.Length; p++)
            {
                if (string.Equals(args[p], "--smoke-boot", StringComparison.OrdinalIgnoreCase))
                    options.SmokeBoot = true;
                else if (string.Equals(args[p], "--no-pause", StringComparison.OrdinalIgnoreCase))
                    options.NoPause = true;
            }

            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --config."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.ConfigArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--world", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --world."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.WorldArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--import-save", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --import-save."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.ImportSaveArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--inspect-save", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --inspect-save."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.InspectSavePath = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--inspect-save-json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --inspect-save-json."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.InspectSaveJsonPath = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--inspect-world-json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --inspect-world-json."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.InspectWorldJsonDir = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--restore-backup", StringComparison.OrdinalIgnoreCase))
                    {
                        if (options.RestoreBackupPath != null || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("Supply one ZIP path for --restore-backup."); exitCode = 2; return false; }
                        options.RestoreBackupPath = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--export-transfer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("Missing value for --export-transfer."); exitCode = 2; return false; }
                        options.ExportTransferPath = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--world-only", StringComparison.OrdinalIgnoreCase))
                        options.TransferWorldOnly = true;
                    else if (string.Equals(arg, "--owner-copy", StringComparison.OrdinalIgnoreCase))
                    {
                        if (options.TransferOwner != Guid.Empty || i + 1 >= args.Length ||
                            !Guid.TryParse(args[++i], out options.TransferOwner) || options.TransferOwner == Guid.Empty)
                        { Console.Error.WriteLine("Supply one verified owner UUID for --owner-copy."); exitCode = 2; return false; }
                    }
                    else if (string.Equals(arg, "--world-rpc-file", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --world-rpc-file."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.RpcId = args[++i];
                    }
                    else if (string.Equals(arg, "--reset-player", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --reset-player."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.ResetPlayerArg = args[++i];
                    }
                    else if (string.Equals(arg, "--status-file", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --status-file."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.StatusFileArg = Path.GetFullPath(args[++i]);
                    }
                    else if (string.Equals(arg, "--name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --name."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.NameOverride = args[++i];
                    }
                    else if (string.Equals(arg, "--passcode", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --passcode."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.PasscodeOverride = args[++i];
                    }
                    else if (string.Equals(arg, "--region", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --region."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        if (!ServerConfig.TryParseRegion(args[++i], out int r))
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] Invalid --region value (use alankh, emerald, or aestrin).");
                            exitCode = ReturnError(2, options.SmokeBoot, options.NoPause);
                            return false;
                        }
                        options.RegionOverride = r;
                    }
                    else if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length ||
                            !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ||
                            p < 0 || p > 65535)
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] Invalid --port value.");
                            exitCode = ReturnError(2, options.SmokeBoot, options.NoPause);
                            return false;
                        }
                        options.PortOverride = p;
                    }
                    else if (string.Equals(arg, "--bind", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        { Console.Error.WriteLine("[SailwindCoop.Server] Missing value for --bind."); exitCode = ReturnError(2, options.SmokeBoot, options.NoPause); return false; }
                        options.BindOverride = args[++i];
                    }
                    else if (string.Equals(arg, "--max-clients", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length ||
                            !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) ||
                            m < 1 || m > 250)
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] Invalid --max-clients value (1..250).");
                            exitCode = ReturnError(2, options.SmokeBoot, options.NoPause);
                            return false;
                        }
                        options.MaxClientsOverride = m;
                    }
                    else if (string.Equals(arg, "--smoke-boot", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--no-pause", StringComparison.OrdinalIgnoreCase))
                    {
                        // Pre-parsed above.
                    }
                    else if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) || arg == "-h")
                    {
                        options.ShowHelp = true;
                        return true;
                    }
                    else
                    {
                        Console.Error.WriteLine("[SailwindCoop.Server] Unknown option: " + arg + " (run with --help for usage).");
                        exitCode = ReturnError(2, options.SmokeBoot, options.NoPause);
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SailwindCoop.Server] Invalid command line argument: " + ex.Message);
                exitCode = ReturnError(2, options.SmokeBoot, options.NoPause);
                return false;
            }

            return true;
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        public static bool ShouldPauseOnExit(bool smokeBoot, bool noPause)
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

        public static int ReturnError(int code, bool smokeBoot, bool noPause)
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

        public static void PrintUsage()
        {
            Console.WriteLine("SailwindCoop.Server (defaults to server.config.json right next to the server executable)");
            Console.WriteLine("Options: (--config <file>) (--world <dir>) (--region alankh|emerald|aestrin)");
            Console.WriteLine("         (--name <worldName>) (--passcode <code>) (--port <udpPort>) (--bind <ip>) (--max-clients <n>)");
            Console.WriteLine("         (--inspect-save <slot.save>) (--inspect-save-json <slot.save>) (--inspect-world-json <worldDir>)");
            Console.WriteLine("         (--reset-player <playerId|pubKeyHex>) (--status-file <file>) (--smoke-boot) (--no-pause)");
            Console.WriteLine("         --world <stopped-world-dir> --export-transfer <new-file.json> (--world-only | --owner-copy <verified UUID>)");
            Console.WriteLine("         --restore-backup <archive.zip> --world <new-directory>");
            Console.WriteLine("         --admin-lab <existing-private-parent> --owner <uuid> --port <udp-port> [--guest <uuid>]... [--allow-body-noclip]");
            Console.WriteLine("         --world-pack --help  (offline local stopped-world transfer, separate from a portable export)");
            Console.WriteLine("Offline authors: --check-port-override <file> [--json] [--require-no-retained-berths]");
            Console.WriteLine("Quick start: Edit WorldName/WorldDirectory/StartRegion in server.config.json and run start-server.bat or ./start-server.sh.");
            Console.WriteLine("Tip: To use an existing sailwind save, use F8 > Settings > Export World Pack in the game and start the server with the resulting world directory.");
            Console.WriteLine("Interactive console commands: help, players (list), status, save, pause [on|off],");
            Console.WriteLine("                              kick <netId|name>, ban <netId|id>, unban <id>, bans, op <netId|id>, deop <id>, ops, whitelist, modapi, plugins, drain, stop");
        }
    }
}
