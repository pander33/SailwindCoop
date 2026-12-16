using System;
using System.IO;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedStartupReplacementGuard(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "pending-world-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Mark(string dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, CheckpointWriter.PendingReplacementMarker), "fixture");
        }

        void Blocked(ServerCliOptions opts)
        {
            bool refused = false;
            try { DedicatedServerApp.ResolveStartupConfig(opts, out _, out _, out _, out _); }
            catch (InvalidDataException e)
            {
                refused = e.Message.IndexOf("previous world replacement", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            Assert(refused, "Dedicated must stop before updating config when a world replacement is pending");
        }

        string explicitWorld = Path.Combine(root, "explicit");
        string absentConfig = Path.Combine(root, "otherwise-created", "server.config.json");
        Mark(explicitWorld);
        Blocked(new ServerCliOptions { BaseDir = root, WorldArg = explicitWorld, ConfigArg = absentConfig });
        Assert(!Directory.Exists(Path.GetDirectoryName(absentConfig)), "explicit --world check must precede all config-directory writes");
        Blocked(new ServerCliOptions { BaseDir = root, WorldArg = explicitWorld });
        Assert(!File.Exists(Path.Combine(explicitWorld, "server.config.json")), "world-only startup must not recreate its missing config");

        string interruptedConfigDir = Path.Combine(root, "interrupted-config-dir");
        Mark(interruptedConfigDir);
        string interruptedConfig = Path.Combine(interruptedConfigDir, "server.config.json");
        Blocked(new ServerCliOptions { BaseDir = root, WorldArg = Path.Combine(root, "clear"), ConfigArg = interruptedConfig });
        Assert(!File.Exists(interruptedConfig), "a marker beside the selected config must block its creation");

        Mark(Path.Combine(root, "world"));
        Blocked(new ServerCliOptions { BaseDir = root });
        Assert(!File.Exists(Path.Combine(root, "server.config.json")), "default root must be checked before writing first-launch defaults");

        string existingConfig = Path.Combine(root, "specific.json");
        string configBackup = existingConfig + ".bak";
        string missingWorldIdJson = "{\"WorldDirectory\":\"custom\",\"WorldId\":\"\"}";
        Mark(Path.Combine(root, "custom"));
        File.WriteAllText(existingConfig, missingWorldIdJson);
        Blocked(new ServerCliOptions { BaseDir = root, ConfigArg = existingConfig });
        Assert(File.ReadAllText(existingConfig) == missingWorldIdJson && !File.Exists(configBackup),
            "resolved WorldDirectory must be checked before filling a missing world ID");

        const string brokenJson = "not a config";
        File.WriteAllText(existingConfig, brokenJson);
        File.WriteAllText(configBackup, missingWorldIdJson);
        Blocked(new ServerCliOptions { BaseDir = root, ConfigArg = existingConfig });
        Assert(File.ReadAllText(existingConfig) == brokenJson && File.ReadAllText(configBackup) == missingWorldIdJson,
            "a resolved world from startup config recovery must be checked before repairing any files");

        const string mixedModes = "{\"WorldDirectory\":\"mixed\",\"WorldId\":\"\",\"AuthoritativeCargoTrade\":true,\"OwnerBoundFinancedCargo\":true}";
        string mixedConfig = Path.Combine(root, "mixed.json");
        File.WriteAllText(mixedConfig, mixedModes);
        bool refusedModes = false;
        try { DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { BaseDir = root, ConfigArg = mixedConfig }, out _, out _, out _, out _); }
        catch (InvalidDataException e) { refusedModes = e.Message == ServerConfig.IncompatibleCargoModes; }
        Assert(refusedModes && File.ReadAllText(mixedConfig) == mixedModes && !File.Exists(mixedConfig + ".bak") &&
            !Directory.Exists(Path.Combine(root, "mixed")),
            "mixed cargo modes fail during startup reading, before rewriting config or creating a world");
    }
}
