using System;
using System.Text;

namespace SailwindCoop.Server
{
    internal static class Program
    {
        private static readonly string ServerModVersion = ServerCliOptions.ResolveModVersion();

        private static int Main(string[] args)
        {
            try
            {
                var utf8NoBom = new UTF8Encoding(false);
                Console.OutputEncoding = utf8NoBom;
                Console.InputEncoding = utf8NoBom;
            }
            catch { }

            // An offline subcommand owns its entire grammar. Invalid or mixed
            // arguments must never fall through into a live server startup.
            if (args.Length != 0 && string.Equals(args[0], "--admin-lab", StringComparison.OrdinalIgnoreCase))
                return AdminLabCli.Run(args, ServerModVersion);

            if (args.Length != 0 && string.Equals(args[0], "--world-pack", StringComparison.OrdinalIgnoreCase))
                return StoppedWorldPackCli.Run(args, Console.Out, Console.Error);

            if (args.Length != 0 && string.Equals(args[0], "--check-port-override", StringComparison.OrdinalIgnoreCase))
                return PortOverrideCheckCli.Run(args, Console.Out, Console.Error);

            if (!ServerCliOptions.TryParse(args, out ServerCliOptions options, out int parseExit))
                return parseExit;

            if (options.ShowHelp)
            {
                ServerCliOptions.PrintUsage();
                return 0;
            }

            if (options.RestoreBackupPath != null)
                return WorldBackupRestoreCli.Run(options);

            if (options.ExportTransferPath != null || options.TransferWorldOnly || options.TransferOwner != Guid.Empty)
            {
                if (options.ExportTransferPath == null)
                {
                    Console.Error.WriteLine("Transfer modes require --export-transfer.");
                    return 2;
                }
                return PortableWorldTransferCli.Run(options);
            }

            if (!string.IsNullOrEmpty(options.InspectSavePath))
                return ServerCliOptions.ReturnError(OfflineMaintenanceCli.InspectSaveFile(options.InspectSavePath), options.SmokeBoot, options.NoPause);
            if (!string.IsNullOrEmpty(options.InspectSaveJsonPath))
                return ServerCliOptions.ReturnError(OfflineMaintenanceCli.InspectSaveFileJson(options.InspectSaveJsonPath), options.SmokeBoot, options.NoPause);
            if (options.RpcId != null)
                return PanelFileRpcHost.RunOfflineRpc(options.ConfigArg, options.WorldArg, options.RpcId);
            if (!string.IsNullOrEmpty(options.InspectWorldJsonDir))
                return ServerCliOptions.ReturnError(OfflineMaintenanceCli.InspectWorldDirectoryJson(options.InspectWorldJsonDir, options.ConfigArg, options.WorldArg, options.BaseDir, ServerModVersion), options.SmokeBoot, options.NoPause);
            if (!string.IsNullOrEmpty(options.ResetPlayerArg))
                return ServerCliOptions.ReturnError(OfflineMaintenanceCli.ResetPlayerOffline(options.ResetPlayerArg, options.ConfigArg, options.WorldArg, options.BaseDir), options.SmokeBoot, options.NoPause);

            return DedicatedServerApp.Run(options, ServerModVersion);
        }
    }
}
