using System;
using System.IO;
using SailwindCoop.Server;
using SailwindCoop.Sync;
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

        const string retiredFields = "\"SpawnPolicy\":\"retired-custom-rule\"," +
            "\"DurableCommandWorld\":\"experimental\",\"DurableHandTransfersV1\":[],\"DurableNativeConsumptionV1\":{},\"DurableRescueV1\":true,";
        const string ordinary = "{" + retiredFields + "\"WorldDirectory\":\"real-current\",\"WorldId\":\"\",\"Port\":18777}";
        const string fallback = "{\"WorldDirectory\":\"stale-backup\",\"WorldId\":\"\",\"Port\":17777}";
        string retiredConfig = Path.Combine(root, "retired.json");
        File.WriteAllText(retiredConfig, ordinary);
        File.WriteAllText(retiredConfig + ".bak", fallback);
        var config = DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { BaseDir = root, ConfigArg = retiredConfig },
            out _, out _, out var selected, out _);
        Assert(selected == Path.Combine(root, "real-current") && config.Port == 18777 &&
            config.SpawnPolicy == ServerConfig.SpawnPolicyPlayerChoice &&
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
        Assert(File.ReadAllText(retiredConfig) == ordinary && File.ReadAllText(retiredConfig + ".bak") == fallback,
            "first boot preserves the existing operator config, including a missing world's UUID");
        string currentWithOldFields = ordinary;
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
        void RefuseRaw(ServerCliOptions opts, string reason = "Export World Pack")
        {
            bool refused = false;
            try { DedicatedServerApp.ResolveStartupConfig(opts, out _, out _, out _, out _); }
            catch (InvalidDataException e) { refused = e.Message.Contains(reason); }
            Assert(refused, "reject a raw vanilla save explicitly before writing any startup artifact");
        }
        RefuseRaw(new ServerCliOptions { BaseDir = rawRoot, WorldArg = rawRoot, ImportSaveArg = raw }, "cannot be imported");
        RefuseRaw(new ServerCliOptions { BaseDir = rawRoot, WorldArg = rawRoot });
        RefuseRaw(new ServerCliOptions { BaseDir = rawRoot });
        Assert(Directory.GetFileSystemEntries(rawRoot).Length == 1, "raw saves leave no generated config, logs or world storage");

        string split = Path.Combine(root, "split");
        Directory.CreateDirectory(split);
        // A directory cannot be mistaken for an absent config file, even
        // on an elevated runner that could write to its parent.
        string blockedPath = Path.Combine(split, "blocked.json");
        Directory.CreateDirectory(blockedPath);
        var blockedOpts = new ServerCliOptions { BaseDir = split, ConfigArg = blockedPath,
            BindOverride = "127.0.0.1", SmokeBoot = true, NoPause = true };
        Assert(DedicatedServerApp.Run(blockedOpts, "0.20.0") == 2, "a directory in place of the config is invalid before opening the world");
        var blockedWorld = Path.Combine(split, "world");
        Assert(!Directory.Exists(blockedWorld) && !Directory.Exists(Path.Combine(split, "logs")),
            "invalid config path must not open either world storage or the server log");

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
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(explicitTarget, out var selectedWorld, out _, out _),
            "read the established UUID to prepare a matching config");
        var matchingDefaults = new ServerConfig { WorldDirectory = explicitTarget, WorldId = selectedWorld.WorldId };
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

        CheckDedicatedStartupPublicationRaces(root);
        CheckOfflineRelativeConfig(root);
    }

    private static void CheckOfflineRelativeConfig(string tempRoot)
    {
        string baseDir = Path.Combine(tempRoot, "offline-config-base");
        Directory.CreateDirectory(baseDir);
        const string relativeConfig = "fixture-server.config.json";
        const string relativeWorld = "fixture-world";
        string fullConfig = Path.Combine(baseDir, relativeConfig);
        string world = Path.Combine(baseDir, relativeWorld);
        Assert(!string.Equals(Path.GetFullPath(relativeConfig), fullConfig, StringComparison.OrdinalIgnoreCase),
            "the fixture must run outside the server configuration directory");
        Guid player = Guid.NewGuid();
        var config = new ServerConfig { WorldDirectory = relativeWorld, WorldId = Guid.NewGuid().ToString("N"), ShareMods = false };
        string original = config.ToJson();
        File.WriteAllText(fullConfig, original);
        var options = new ServerCliOptions { ConfigArg = fullConfig, BaseDir = baseDir, NoPause = true };
        var startup = DedicatedServerApp.ResolveStartupConfig(options, out _, out _, out var selected, out _, out var publish);
        Assert(string.Equals(Path.GetFullPath(selected), Path.GetFullPath(world), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            $"prepare the intended new world beside the configuration file: expected {world}, got {selected}");
        using (var host = new WorldServerHost(world, new NullTransport(), startup, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: publish))
        {
            host.Database.GetOrCreatePlayer(player, "Offline Fixture", "");
            host.WriteEmbeddedCheckpoint();
        }
        Assert(OfflineMaintenanceCli.InspectWorldDirectoryJson(null, relativeConfig, null, baseDir, "0.20.0") == 0,
            "offline inspection resolves a bare config filename against the supplied server base");
        Assert(OfflineMaintenanceCli.ResetPlayerOffline(player.ToString("N"), relativeConfig, null, baseDir) == 0,
            "offline reset uses the same base and updates the intended world");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var updated, out _, out _) &&
            updated.WorldId == config.WorldId && !updated.Players.ContainsKey(player) &&
            File.ReadAllText(fullConfig) == original,
            "offline reset must touch the correct world's profile but not rewrite the operator configuration");
    }

    private static void CheckDedicatedStartupPublicationRaces(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "config-publication");
        Directory.CreateDirectory(root);
        ServerCliOptions Opt(string file) => new ServerCliOptions { BaseDir = root, ConfigArg = file,
            BindOverride = "127.0.0.1", SmokeBoot = true, NoPause = true };
        string Settings(string route, string id, int port) => new ServerConfig { WorldDirectory = route, WorldId = id,
            Port = port, ShareMods = false }.ToJson();
        var tx = new NullTransport();

        void MustRestart(Action startup)
        {
            bool refused = false;
            try { startup(); }
            catch (InvalidDataException ex) { refused = ex.Message.Contains("changed during startup") && ex.Message.Contains("Restart"); }
            Assert(refused, "startup must ask for a retry rather than regress to an older config");
        }
        void NoNewWorld(string world)
        {
            Assert(!CheckpointWriter.HasDurableCommandLayoutIn(world) &&
                !File.Exists(Path.Combine(world, "template.save")) && !File.Exists(Path.Combine(world, "current.manifest")) &&
                !File.Exists(Path.Combine(world, "previous.manifest")) && !Directory.Exists(Path.Combine(world, "operations")),
                "stale startup must not leave a marker, template, manifest or WAL");
        }

        string editedPath = Path.Combine(root, "edited.json");
        string old = Settings("before", "", 18780);
        string backup = Settings("other-backup", Guid.NewGuid().ToString("N"), 18781);
        string authorId = Guid.NewGuid().ToString("N");
        string edited = Settings("after", authorId, 18782).Insert(1, "\"RecentOperatorEdit\":{\"limit\":5},");
        File.WriteAllText(editedPath, old);
        File.WriteAllText(editedPath + ".bak", backup);
        var opts = Opt(editedPath);
        var prepared = DedicatedServerApp.ResolveStartupConfig(opts, out _, out _, out var staleWorld, out _, out var publish);
        File.WriteAllText(editedPath, edited); // Deterministic edit between selection and locked world open.
        MustRestart(() => { using var host = new WorldServerHost(staleWorld, tx, prepared, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: publish); });
        NoNewWorld(staleWorld);
        Assert(File.ReadAllText(editedPath) == edited && File.ReadAllText(editedPath + ".bak") == backup &&
            !Directory.Exists(Path.Combine(root, "after")), "startup did not overwrite a newer route, UUID, port or extension");
        Assert(DedicatedServerApp.Run(opts, "0.20.0") == 0 &&
            CheckpointWriter.TryLoadLatestValidReadOnly(Path.Combine(root, "after"), out var active, out _, out _) &&
            active.WorldId == authorId && File.ReadAllText(editedPath) == edited && File.ReadAllText(editedPath + ".bak") == backup,
            "a retry uses the updated route and keeps the operator config byte for byte");

        foreach (bool newBackup in new[] { false, true })
        {
            string dir = Path.Combine(root, newBackup ? "blank-backup-arrived" : "blank-primary-arrived");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "server.config.json");
            var blankOpts = Opt(path);
            var first = DedicatedServerApp.ResolveStartupConfig(blankOpts, out _, out _, out var newWorld,
                out var willCreate, out var create);
            Assert(willCreate, "initially neither world state nor config is present");
            string winner = newBackup ? path + ".bak" : path;
            string winnerId = Guid.NewGuid().ToString("N");
            string operatorFields = Settings("world", winnerId, 18789);
            bool competing = false;
            void CompeteAtFirstPublish(string id)
            {
                competing = true; // Runs after the host's read-only check under world.lock.
                File.WriteAllText(winner, operatorFields);
                create(id);
            }
            MustRestart(() => { using var host = new WorldServerHost(newWorld, new NullTransport(), first,
                prelockedCheckpoints: null, standardStandaloneWorlds: true, publishStartupConfig: CompeteAtFirstPublish); });
            Assert(competing && File.ReadAllText(winner) == operatorFields && !File.Exists(newBackup ? path : path + ".bak"),
                "first publication cannot replace a primary or shadow a backup created during startup");
            NoNewWorld(newWorld);
            Assert(DedicatedServerApp.Run(blankOpts, "0.20.0") == 0 &&
                CheckpointWriter.TryLoadLatestValidReadOnly(newWorld, out var created, out _, out _) &&
                created.WorldId == winnerId && created.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures &&
                File.ReadAllText(winner) == operatorFields && !File.Exists(newBackup ? path : path + ".bak"),
                "a blank world starts normally on retry with the winning operator config untouched");
        }

        // Even a writer that appears immediately after the final check wins:
        // the actual publication is the no-replace OS move, not the probe.
        string contestedPath = Path.Combine(root, "atomic-winner.json");
        bool lost = false;
        try { AtomicSaveFile.WriteNew(contestedPath, s => s.WriteByte(0), () => File.WriteAllText(contestedPath, edited)); }
        catch (IOException) { lost = true; }
        Assert(lost && File.ReadAllText(contestedPath) == edited && !File.Exists(contestedPath + ".bak"),
            "an editor winning at publication cannot be overwritten by the staged config");

        string copiedPath = Path.Combine(root, "copied.json");
        string copied = Settings("after", Guid.NewGuid().ToString("N"), 18783);
        File.WriteAllText(copiedPath + ".bak", copied);
        var backupCfg = DedicatedServerApp.ResolveStartupConfig(Opt(copiedPath), out _, out _, out var after, out _, out var keepBackup);
        using (var host = new WorldServerHost(after, new NullTransport(), backupCfg, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: keepBackup))
            Assert(host.Database.WorldId == authorId && host.Config.WorldId == authorId,
                "a verified checkpoint supplies runtime identity even when the copied config's UUID differs");
        Assert(!File.Exists(copiedPath) && File.ReadAllText(copiedPath + ".bak") == copied,
            "backup-only startup never creates a primary or rewrites the backup");

        var fromBackup = DedicatedServerApp.ResolveStartupConfig(Opt(copiedPath), out _, out _, out after, out _, out keepBackup);
        string manifest = File.ReadAllText(Path.Combine(after, "current.manifest"));
        File.WriteAllText(copiedPath, copied); // Same bytes, but a different selected source.
        MustRestart(() => { using var host = new WorldServerHost(after, new NullTransport(), fromBackup, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: keepBackup); });
        Assert(File.ReadAllText(Path.Combine(after, "current.manifest")) == manifest && File.ReadAllText(copiedPath) == copied &&
            File.ReadAllText(copiedPath + ".bak") == copied, "a changed config source cannot mutate an existing checkpoint or either config");

        foreach (bool withTornJournal in new[] { false, true })
        foreach (bool competitorIsBackup in new[] { false, true })
        {
            string name = (competitorIsBackup ? "archive-backup-race" : "archive-primary-race") +
                (withTornJournal ? "-with-tail" : "-without-wal");
            string archiveWorld = Path.Combine(root, name);
            string archiveConfig = Path.Combine(archiveWorld, "server.config.json");
            var snapshot = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
            snapshot.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            using (var cp = new CheckpointWriter(archiveWorld))
            {
                cp.AcquireWorldLock();
                cp.CreateFreshDurableCommandLayout(DedicatedWorldProfile.RequiredFeatures);
                cp.EnsureTemplate();
                cp.WriteCheckpoint(snapshot, Array.Empty<OperationReceiptRecord>());
            }
            string journal = WalJournal.SegmentPath(archiveWorld, 1);
            string operationsDir = Path.GetDirectoryName(journal);
            byte[] torn = { (byte)(WalJournal.Magic & 0xff), (byte)((WalJournal.Magic >> 8) & 0xff) };
            if (withTornJournal)
            {
                Directory.CreateDirectory(operationsDir);
                File.WriteAllBytes(journal, torn);
            }
            string pointer = Path.Combine(archiveWorld, "current.manifest");
            string generation = File.ReadAllText(pointer);
            var restoreOpts = new ServerCliOptions { BaseDir = root, WorldArg = archiveWorld,
                SmokeBoot = true, NoPause = true, BindOverride = "127.0.0.1" };
            var restoreCfg = DedicatedServerApp.ResolveStartupConfig(restoreOpts, out _, out _, out var restoreWorld,
                out var willCreate, out var create);
            Assert(willCreate, "restored current checkpoint initially has no config");
            string arrived = competitorIsBackup ? archiveConfig + ".bak" : archiveConfig;
            string operatorFields = Settings(".", snapshot.WorldId, 18791);
            bool competing = false;
            void CompeteAtPublication(string worldId)
            {
                Assert(worldId == snapshot.WorldId, "publication uses the verified archive identity");
                File.WriteAllText(arrived, operatorFields);
                competing = true;
                create(worldId);
            }
            MustRestart(() => { using var host = new WorldServerHost(restoreWorld, new NullTransport(), restoreCfg,
                prelockedCheckpoints: null, standardStandaloneWorlds: true, publishStartupConfig: CompeteAtPublication); });
            Assert(competing && File.ReadAllText(arrived) == operatorFields &&
                !File.Exists(competitorIsBackup ? archiveConfig : archiveConfig + ".bak") &&
                (withTornJournal
                    ? Convert.ToBase64String(File.ReadAllBytes(journal)) == Convert.ToBase64String(torn)
                    : !Directory.Exists(operationsDir)) &&
                Directory.GetDirectories(root, name + ".before-pro6-*").Length == 0 &&
                File.Exists(Path.Combine(archiveWorld, "template.save")) && File.ReadAllText(pointer) == generation,
                "a lost startup publication cannot replace settings, create or truncate WAL, stage a private backup or move the template");
            Assert(DedicatedServerApp.Run(restoreOpts, "0.20.0") == 0 && File.ReadAllText(arrived) == operatorFields &&
                Directory.Exists(operationsDir) && (!File.Exists(journal) || new FileInfo(journal).Length == 0),
                "a retry may create a new WAL or recover the torn tail with the winning config untouched");
        }
    }
}
