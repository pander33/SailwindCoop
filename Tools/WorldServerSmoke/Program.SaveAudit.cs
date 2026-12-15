using System;
using System.IO;
using System.Reflection;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void VerifySaveAudit(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "save-audit");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "server.config.json");
        string backup = path + ".bak";
        const string backupJson = "{\"WorldId\":\"replace-with-unique-world-id\",\"Port\":7789," +
            "\"AdminIds\":[\"initial\"],\"Extra\":{\"Label\":\"kept\"}}";
        File.WriteAllText(backup, backupJson);
        File.WriteAllText(path, "");
        Assert(!ServerConfig.TryLoadReadOnlyFromFile(path, out _, out string err) && !string.IsNullOrEmpty(err) &&
            new FileInfo(path).Length == 0, "offline reader must not repair or silently redirect an explicit config");
        ServerConfig cfg = ServerConfig.LoadOrCreateFromFile(path, out bool created);
        Assert(!created && Guid.TryParseExact(cfg.WorldId, "N", out _) && cfg.Port == 7789 &&
            cfg.AdminIds.Contains("initial") && File.ReadAllText(backup) == backupJson,
            "world ID recovery must leave the good backup intact");
        Assert(ServerConfig.LoadReadOnlyFromFile(path).WorldId == cfg.WorldId &&
            File.ReadAllText(path).Contains("kept"), "generated ID and extension fields must persist");
        string valid = File.ReadAllText(path);
        File.WriteAllText(backup, valid);
        File.WriteAllText(path, "");
        cfg.Save(path);
        Assert(File.ReadAllText(backup) == valid && File.ReadAllText(path).Contains("kept"),
            "embedded full save damaged backup or extensions");

        cfg.Port = 7790; // ephemeral command-line override
        using (var host = new WorldServerHost(Path.Combine(root, "world"), new NullTransport(), cfg))
        {
            File.WriteAllText(backup, valid);
            File.WriteAllText(path, "");
            host.Config.WhitelistIds.Add("new-member");
            typeof(WorldServerHost).GetMethod("SaveConfigSafe", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(host, null);
            var recovered = ServerConfig.LoadReadOnlyFromFile(path);
            Assert(recovered != null && recovered.Port == 7789 && recovered.WhitelistIds.Contains("new-member") &&
                File.ReadAllText(path).Contains("kept") && File.ReadAllText(backup) == valid,
                "running server must patch the recovered map without persisting CLI overrides");
        }

        File.WriteAllText(path, "");
        File.WriteAllText(backup, "");
        bool preflightFailed = false;
        try { ServerConfig.PreflightSave(path); }
        catch (AggregateException) { preflightFailed = true; }
        Assert(preflightFailed && new FileInfo(path).Length == 0 && new FileInfo(backup).Length == 0,
            "embedded preflight must detect unreadable config without changing either file");

        bool failed = false;
        try { ServerConfig.LoadOrCreateFromFile(path); }
        catch (AggregateException) { failed = true; }
        Assert(failed && new FileInfo(path).Length == 0 && new FileInfo(backup).Length == 0,
            "two unreadable files must not be silently replaced");
    }
}
