using System;
using System.IO;
using System.Text;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAccessConfigTransaction(string root)
    {
        string dir = Path.Combine(root, "access-transaction");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "server.config.json");
        Guid guest = Guid.NewGuid(), prior = Guid.NewGuid(), anchor = Guid.NewGuid();
        string id = guest.ToString("N"), old = prior.ToString("N"), keep = anchor.ToString("N");
        var disk = new ServerConfig { WorldId = "access-test", Port = 7811, Passcode = "disk" };
        disk.AdminIds.Add(old);
        disk.BlacklistIds.Add(old);
        disk.WhitelistIds.Add(old);
        disk.WhitelistIds.Add(keep);
        disk.Save(path);
        var cfg = ServerConfig.LoadOrCreateFromFile(path);
        cfg.Passcode = "cli-override";
        cfg.Port = 7812;
        var transport = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(dir, "world"), transport, cfg);
        host.OnPeerConnected(1, "127.0.0.1:7777");
        var peer = host.Sessions.ById[1];
        peer.PlayerId = guest;
        peer.Stage = PeerJoinStage.Playing;
        transport.Sent.Clear();

        // A readable backup with a directory occupying the primary path forces the
        // actual atomic commit to fail even under an elevated account on Windows/Linux.
        string blocked = Path.Combine(dir, "blocked.json");
        Directory.CreateDirectory(blocked);
        File.Copy(path, blocked + ".bak");
        string initial = File.ReadAllText(path);
        cfg.ConfigFilePath = blocked;
        foreach (string command in new[] { "op " + id, "deop " + old, "ban " + id, "unban " + old,
            "whitelist add " + id, "whitelist remove " + old })
        {
            string result = host.ExecuteAdminCommand(command);
            Assert(result.StartsWith("Failed to save", StringComparison.Ordinal), command + ": " + result);
            Assert(!host.Identity.IsAdmin(guest) && !host.Identity.IsBanned(guest) && !host.Identity.IsWhitelisted(guest)
                && host.Identity.IsAdmin(prior) && host.Identity.IsBanned(prior) && host.Identity.IsWhitelisted(prior),
                "Identity changed after failed " + command);
            Assert(cfg.AdminIds.Count == 1 && cfg.AdminIds.Contains(old)
                && cfg.BlacklistIds.Count == 1 && cfg.BlacklistIds.Contains(old)
                && cfg.WhitelistIds.Count == 2 && cfg.WhitelistIds.Contains(old) && cfg.WhitelistIds.Contains(keep),
                "Config changed after failed " + command);
        }
        bool failed = false;
        try { host.ModerationService.BanPlayer(guest, "test"); }
        catch (IOException) { failed = true; }
        Assert(failed && !host.Identity.IsBanned(guest) && !cfg.BlacklistIds.Contains(id),
            "Plugin ban did not report failure or changed access");
        Assert(host.PlayingCount == 1 && transport.Sent.Count == 0 && File.ReadAllText(blocked + ".bak") == initial,
            "Failed moderation disconnected a peer, sent a roster or damaged the backup");

        // A file in the parent directory's place cannot be traversed or written.
        cfg.ConfigFilePath = Path.Combine(path, "unwritable", "server.config.json");
        Assert(host.ExecuteAdminCommand("op " + id).StartsWith("Failed to save", StringComparison.Ordinal)
            && !host.Identity.IsAdmin(guest) && File.ReadAllText(path) == initial, "Unavailable path accepted a grant");

        // Retry after an operator edit. Other lists, unrelated entries, extension fields
        // and the on-disk settings must survive; CLI overrides must stay in memory.
        cfg.ConfigFilePath = path;
        disk.AdminIds.Add(keep);
        disk.BlacklistIds.Add(keep);
        File.WriteAllText(path, disk.ToJson().Insert(1, "\"CustomSetting\":42,"), Encoding.UTF8);
        Assert(host.ExecuteAdminCommand("op " + id).StartsWith("Granted admin", StringComparison.Ordinal)
            && host.Identity.IsAdmin(guest), "Grant did not succeed after restoring persistence");
        var saved = ServerConfig.LoadOrCreateFromFile(path);
        Assert(saved.AdminIds.Contains(id) && saved.AdminIds.Contains(old) && saved.AdminIds.Contains(keep)
            && saved.BlacklistIds.Contains(keep) && saved.Port == 7811 && saved.Passcode == "disk"
            && File.ReadAllText(path).Contains("CustomSetting"), "Operator settings overwritten");
    }

    private static void TestDedicatedRetiredConfigAdmin(string root)
    {
        string dir = Path.Combine(root, "dedicated-admin-retired");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "server.config.json");
        var disk = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), WorldDirectory = "current-world",
            Port = 7811, ShareMods = false, Passcode = "current", MissionTimerMode = ServerConfig.CrewOnlineTime };
        disk.RequiredModGuids.Add("example.current");
        var stale = new ServerConfig { WorldId = disk.WorldId, WorldDirectory = "stale-world",
            Port = 7911, ShareMods = true, Passcode = "backup" };
        stale.RequiredModGuids.Add("example.backup");
        File.WriteAllText(path, disk.ToJson().Insert(1, "\"SpawnPolicy\":\"retired\",\"CustomSetting\":{\"nested\":42},"));
        File.WriteAllText(path + ".bak", stale.ToJson());

        var options = new ServerCliOptions { ConfigArg = path, BaseDir = dir };
        var cfg = DedicatedServerApp.ResolveStartupConfig(options, out _, out _, out var world, out _, out var publishConfig);
        Assert(world == Path.Combine(dir, disk.WorldDirectory), "canonical startup selects the primary operator directory");
        cfg.RequiredModGuids.Clear();
        cfg.ShareMods = true;
        cfg.Port = 7999;
        using var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: publishConfig);
        Assert(host.ExecuteAdminCommand("reload-mods").StartsWith("Reloaded client mods", StringComparison.Ordinal) &&
            !cfg.ShareMods && cfg.RequiredModGuids.Count == 1 && cfg.RequiredModGuids.Contains("example.current"),
            "reload uses live Dedicated config grammar, not stale mod settings");

        string granted = Guid.NewGuid().ToString("N");
        Assert(host.ExecuteAdminCommand("op " + granted).StartsWith("Granted admin", StringComparison.Ordinal),
            "real admin command can write through the obsolete setting");
        string savedText = File.ReadAllText(path);
        var saved = ServerConfig.FromJson(savedText);
        Assert(saved.AdminIds.Contains(granted) && saved.Port == disk.Port && saved.WorldDirectory == disk.WorldDirectory &&
            saved.Passcode == disk.Passcode && !saved.ShareMods && saved.RequiredModGuids.Contains("example.current") &&
            saved.MissionTimerMode == ServerConfig.CrewOnlineTime &&
            savedText.Contains("CustomSetting") && savedText.Contains("nested") && !savedText.Contains("SpawnPolicy"),
            "admin command keeps current operator fields/extensions, not backup values or CLI overrides");
    }

    private static void TestDedicatedAccessConfigEditWhileRunning(string root)
    {
        string dir = Path.Combine(root, "dedicated-admin-reroute");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "server.config.json");
        string backupPath = path + ".bak";
        Guid active = Guid.NewGuid(), foreign = Guid.NewGuid();
        Guid ordinary = Guid.NewGuid(), denied = Guid.NewGuid(), legacy = Guid.NewGuid(), recovered = Guid.NewGuid();
        string Settings(string worldDirectory, string worldId, int port = 18777, bool shareMods = false) =>
            new ServerConfig { WorldDirectory = worldDirectory, WorldId = worldId, Port = port, ShareMods = shareMods }.ToJson();
        string current = Settings("world", active.ToString("N"));
        File.WriteAllText(path, current);

        var cfg = DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { ConfigArg = path, BaseDir = dir },
            out _, out _, out var world, out _, out var publishConfig);
        using var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            standardStandaloneWorlds: true, publishStartupConfig: publishConfig);
        string Grant(Guid player) => host.ExecuteAdminCommand("op " + player.ToString("N"));
        Assert(Grant(ordinary).StartsWith("Granted admin", StringComparison.Ordinal) && host.Identity.IsAdmin(ordinary) &&
            ServerConfig.FromJson(File.ReadAllText(path)).AdminIds.Contains(ordinary.ToString("N")),
            "normal same-world grants commit to disk before updating permissions");

        void ExpectRefusal(string primary, string backup)
        {
            File.WriteAllText(path, primary);
            File.WriteAllText(backupPath, backup);
            string reply = Grant(denied);
            string reload = host.ExecuteAdminCommand("reload-mods");
            Assert(reload.StartsWith("Failed to read server configuration", StringComparison.Ordinal) &&
                !host.Config.ShareMods, "a missing or invalid primary cannot reload foreign mod settings from its backup");
            Assert(reply.StartsWith("Failed to save", StringComparison.Ordinal) && !host.Identity.IsAdmin(denied) &&
                !host.Config.AdminIds.Contains(denied.ToString("N")) &&
                File.ReadAllText(path) == primary && File.ReadAllText(backupPath) == backup,
                "a rerouted live config must not affect memory or rewrite primary/backup");
        }

        string otherRoute = Settings("other-world", active.ToString("N"), shareMods: true);
        string otherId = Settings("world", foreign.ToString("N"), shareMods: true);
        ExpectRefusal(otherRoute, current);
        ExpectRefusal(otherId, current);
        ExpectRefusal(Settings("world", active.ToString("N"), shareMods: true)
            .Replace("\"" + active.ToString("N") + "\"", "[]"), current);
        ExpectRefusal(Settings("world", active.ToString("N"), shareMods: true).Replace("\"world\"", "null"), current);
        const string broken = "{broken";
        ExpectRefusal(broken, otherRoute);
        ExpectRefusal(broken, otherId);
        File.Delete(path);
        Assert(Grant(denied).StartsWith("Failed to save", StringComparison.Ordinal) &&
            host.ExecuteAdminCommand("reload-mods").StartsWith("Failed to read server configuration", StringComparison.Ordinal) &&
            !host.Identity.IsAdmin(denied) && !host.Config.ShareMods && !File.Exists(path) &&
            File.ReadAllText(backupPath) == otherId, "an absent primary cannot make a foreign backup authoritative");

        // A missing UUID is not a mismatch when the route still matches and the
        // live checkpoint is already the authority. Don't invent another UUID.
        File.WriteAllText(path, Settings(Path.Combine(".", "world") + Path.DirectorySeparatorChar, ""));
        Assert(Grant(legacy).StartsWith("Granted admin", StringComparison.Ordinal) && host.Identity.IsAdmin(legacy) &&
            host.ExecuteAdminCommand("reload-mods").StartsWith("Reloaded client mods", StringComparison.Ordinal) &&
            ServerConfig.IsPlaceholderOrEmptyWorldId(ServerConfig.FromJson(File.ReadAllText(path)).WorldId),
            "a live config without a UUID can still receive a grant at the same resolved route");

        File.WriteAllText(path, broken);
        File.WriteAllText(backupPath, current);
        Assert(Grant(recovered).StartsWith("Granted admin", StringComparison.Ordinal) && host.Identity.IsAdmin(recovered) &&
            ServerConfig.FromJson(File.ReadAllText(path)).AdminIds.Contains(recovered.ToString("N")) &&
            File.ReadAllText(backupPath) == current, "atomic recovery accepts only a matching-world backup and preserves it");
    }
}
