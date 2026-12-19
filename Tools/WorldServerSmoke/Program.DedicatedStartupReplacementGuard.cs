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

        const string retiredFields = "\"MissionTimerMode\":\"retired-custom-rule\"," +
            "\"DurableCommandWorld\":\"experimental\",\"DurableHandTransfersV1\":[],\"DurableNativeConsumptionV1\":{},\"DurableRescueV1\":true,";
        const string ordinary = "{" + retiredFields + "\"WorldDirectory\":\"real-current\",\"WorldId\":\"\",\"Port\":18777}";
        const string fallback = "{\"WorldDirectory\":\"stale-backup\",\"WorldId\":\"\",\"Port\":17777}";
        string retiredConfig = Path.Combine(root, "retired.json");
        File.WriteAllText(retiredConfig, ordinary);
        File.WriteAllText(retiredConfig + ".bak", fallback);
        var config = DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { BaseDir = root, ConfigArg = retiredConfig },
            out _, out _, out var selected, out _);
        Assert(selected == Path.Combine(root, "real-current") && config.Port == 18777 &&
            config.MissionTimerMode == ServerConfig.WorldTime &&
            File.ReadAllText(retiredConfig) == ordinary && File.ReadAllText(retiredConfig + ".bak") == fallback,
            "a retired setting must not discard the current operator config or rewrite it during preflight");
        bool offlineStillStrict = false;
        try { ServerConfig.FromJson(ordinary); }
        catch (InvalidDataException) { offlineStillStrict = true; }
        Assert(offlineStillStrict, "offline config parsing keeps the historical validated rules");

        var retiredOpts = new ServerCliOptions { BaseDir = root, ConfigArg = retiredConfig,
            BindOverride = "127.0.0.1", SmokeBoot = true, NoPause = true };
        Assert(DedicatedServerApp.Run(retiredOpts, "0.20.0") == 0, "fresh Dedicated CLI launch");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(selected, out var current, out _, out _) &&
            current.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures &&
            !Directory.Exists(Path.Combine(root, "stale-backup")), "malformed retired fields cannot reroute the first launch or activate Rescue");
        string normalized = File.ReadAllText(retiredConfig);
        string currentWithOldFields = normalized.Insert(1, retiredFields);
        File.WriteAllText(retiredConfig, currentWithOldFields);
        Assert(OfflineMaintenanceCli.InspectWorldDirectoryJson(null, retiredConfig, null, root, "0.20.0") == 0 &&
            OfflineMaintenanceCli.InspectWorldDirectoryJson(selected, retiredConfig, null, root, "0.20.0") == 0,
            "offline inspection selects the current Dedicated grammar, with and without an explicit world path");
        string export = Path.Combine(root, "retired-settings-transfer.json");
        Assert(PortableWorldTransferCli.Run(new ServerCliOptions { BaseDir = root, WorldArg = selected,
            ConfigArg = retiredConfig, ExportTransferPath = export, TransferWorldOnly = true }) == 0 &&
            File.Exists(export) && File.ReadAllText(retiredConfig) == currentWithOldFields,
            "offline export uses the current grammar without touching the old config");
        Assert(DedicatedServerApp.Run(retiredOpts, "0.20.0") == 0 &&
            CheckpointWriter.TryLoadLatestValidReadOnly(selected, out var reopened, out _, out _) &&
            reopened.WorldId == current.WorldId && reopened.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures,
            "current world reopens on the same UUID and layout despite the retired fields");

        string rawRoot = Path.Combine(root, "raw-save");
        Directory.CreateDirectory(rawRoot);
        string raw = Path.Combine(rawRoot, "slot0.save");
        var bytes = new byte[24];
        bytes[5] = bytes[6] = bytes[7] = bytes[8] = 0xff;
        bytes[9] = 1;
        File.WriteAllBytes(raw, bytes);
        void RefuseRaw(ServerCliOptions opts)
        {
            bool refused = false;
            try { DedicatedServerApp.ResolveStartupConfig(opts, out _, out _, out _, out _); }
            catch (InvalidDataException e) { refused = e.Message.Contains("Export World Pack"); }
            Assert(refused, "reject a raw vanilla save explicitly before writing any startup artifact");
        }
        RefuseRaw(new ServerCliOptions { BaseDir = rawRoot, WorldArg = rawRoot, ImportSaveArg = raw });
        RefuseRaw(new ServerCliOptions { BaseDir = rawRoot, WorldArg = rawRoot });
        RefuseRaw(new ServerCliOptions { BaseDir = rawRoot });
        Assert(Directory.GetFileSystemEntries(rawRoot).Length == 1, "raw saves leave no generated config, logs or world storage");

        string split = Path.Combine(root, "split");
        Directory.CreateDirectory(split);
        // A directory occupying the config file path causes the same atomic
        // write failure as an unwritable mount, even on an elevated runner.
        string blockedPath = Path.Combine(split, "blocked.json");
        Directory.CreateDirectory(blockedPath);
        var blockedOpts = new ServerCliOptions { BaseDir = split, ConfigArg = blockedPath,
            BindOverride = "127.0.0.1", SmokeBoot = true, NoPause = true };
        Assert(DedicatedServerApp.Run(blockedOpts, "0.20.0") == 4, "unwritable config refuses a fresh launch");
        var blockedWorld = Path.Combine(split, "world");
        Assert(!CheckpointWriter.HasDurableCommandLayoutIn(blockedWorld) &&
            !Directory.Exists(Path.Combine(blockedWorld, "operations")) &&
            !File.Exists(Path.Combine(blockedWorld, "template.save")), "a failed config write cannot strand a new world");

        string otherConfig = Path.Combine(split, "other-world.json");
        string original = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), WorldDirectory = "other-world" }.ToJson();
        File.WriteAllText(otherConfig, original);
        string explicitTarget = Path.Combine(split, "only-for-this-run");
        var explicitOpts = new ServerCliOptions { BaseDir = split, ConfigArg = otherConfig, WorldArg = explicitTarget,
            BindOverride = "127.0.0.1", SmokeBoot = true, NoPause = true };
        Assert(DedicatedServerApp.Run(explicitOpts, "0.20.0") == 0 &&
            DedicatedServerApp.Run(explicitOpts, "0.20.0") == 0 &&
            CheckpointWriter.TryLoadLatestValidReadOnly(explicitTarget, out var overridden, out _, out _) &&
            overridden.WorldId != ServerConfig.FromJson(original).WorldId &&
            File.ReadAllText(otherConfig) == original && !File.Exists(otherConfig + ".bak"),
            "a temporary --world override must not rewrite a config whose default target is another world");

        Guid sessionAdmin = Guid.NewGuid(), sessionBanned = Guid.NewGuid(), sessionAllowed = Guid.NewGuid();
        var foreignCfg = DedicatedServerApp.ResolveStartupConfig(explicitOpts, out _, out _, out var foreignWorld,
            out _, out var foreignPublish);
        using (var host = new WorldServerHost(foreignWorld, new NullTransport(), foreignCfg, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: foreignPublish))
        {
            string op = host.ExecuteAdminCommand("op " + sessionAdmin.ToString("N"));
            string ban = host.ExecuteAdminCommand("ban " + sessionBanned.ToString("N"));
            string whitelist = host.ExecuteAdminCommand("whitelist add " + sessionAllowed.ToString("N"));
            foreignCfg.RequiredModGuids.Add("example.session-only");
            string reload = host.ExecuteAdminCommand("reload-mods");
            Assert(reload.Contains("using live settings") && foreignCfg.RequiredModGuids.Contains("example.session-only"),
                "borrowed config does not replace the live mod rules when rescanning the mod catalog");
            Assert(op.Contains("session only") && ban.Contains("session only") && whitelist.Contains("session only") &&
                host.Identity.IsAdmin(sessionAdmin) && host.Identity.IsBanned(sessionBanned) &&
                host.Identity.IsWhitelisted(sessionAllowed), "override admin changes change only this live session");
        }
        Assert(File.ReadAllText(otherConfig) == original && !File.Exists(otherConfig + ".bak"),
            "session-only access changes cannot write another world's persistent rules or rotate its backup");

        // Explicit --config and --world can still name the same world.
        var matchingDefaults = new ServerConfig { WorldDirectory = explicitTarget };
        string correctConfig = Path.Combine(split, "same-world.json");
        File.WriteAllText(correctConfig, matchingDefaults.ToJson());
        var sameOpts = new ServerCliOptions { BaseDir = split, ConfigArg = correctConfig, WorldArg = explicitTarget };
        var sameCfg = DedicatedServerApp.ResolveStartupConfig(sameOpts, out _, out _, out var sameWorld, out _, out var samePublish);
        using (var host = new WorldServerHost(sameWorld, new NullTransport(), sameCfg, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: samePublish))
        {
            Assert(!host.Identity.IsAdmin(sessionAdmin), "session-only grant does not survive reopening");
            string op = host.ExecuteAdminCommand("op " + sessionAdmin.ToString("N"));
            Assert(op.StartsWith("Granted admin", StringComparison.Ordinal) && !op.Contains("session only"),
                "matching world can still publish access changes");
        }
        Assert(ServerConfig.FromJson(File.ReadAllText(correctConfig)).AdminIds.Contains(sessionAdmin.ToString("N")),
            "the matching config contains the persistent grant");

        // Even a config implicitly picked from --world can point elsewhere.
        string localConfig = Path.Combine(explicitTarget, "server.config.json");
        File.WriteAllText(localConfig, original);
        var implicitOpts = new ServerCliOptions { BaseDir = split, WorldArg = explicitTarget };
        var implicitCfg = DedicatedServerApp.ResolveStartupConfig(implicitOpts, out _, out _, out _, out _, out _);
        Assert(implicitCfg.AccessChangesSessionOnly && File.ReadAllText(localConfig) == original,
            "--world does not bind writes to an unrelated world-local config either");
    }
}
