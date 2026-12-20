using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestPlayableWorldStartup(string root)
    {
        string source = Path.Combine(root, "playable-source");
        string cli = Path.Combine(root, "playable-cli");
        string local = Path.Combine(root, "playable-local");
        using (var seed = new WorldServerHost(source, new NullTransport(), null, null, standardStandaloneWorlds: true))
            Assert(seed.TryFinalizeShutdown(out var error), "seed checkpoint: " + error);

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(source, out var original, out _, out var initial) &&
            original.SchemaVersion == 8 && original.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures &&
            (original.RequiredDurableFeatures & DurableWorldFeatures.DeckCharts) != 0, "standard WST8 with public charts");
        foreach (string dir in new[] { cli, local })
        {
            foreach (string path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(path) == "world.lock") continue;
                string copy = Path.Combine(dir, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.Copy(path, copy);
            }
        }

        string configPath = Path.Combine(local, "server.config.json");
        byte[] before = File.ReadAllBytes(configPath);
        var boot = RunServerCliProcess($"--world \"{cli}\" --bind 127.0.0.1 --smoke-boot --no-pause");
        Assert(boot.ExitCode == 0 && CheckpointWriter.TryLoadLatestValidReadOnly(cli, out var saved, out _, out var after)
            && saved.WorldId == original.WorldId && saved.WorldEpoch == original.WorldEpoch &&
            saved.RequiredDurableFeatures == original.RequiredDurableFeatures && after.Generation > initial.Generation,
            "CLI reopens the selected world and saves it: " + boot.StdErr);

        // Historical non-standard constructor, deliberately without the playable profile.
        var writer = new CheckpointWriter(local);
        writer.AcquireWorldLock();
        try
        {
            using var invalid = new WorldServerHost(local, new NullTransport(),
                new ServerConfig { WorldId = original.WorldId }, writer, deferModSharingScan: true);
            throw new Exception("Unexpectedly opened a chart world without the playable profile");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("public deck chart")) { }
        Assert(File.ReadAllBytes(configPath).SequenceEqual(before) &&
            CheckpointWriter.TryLoadLatestValidReadOnly(local, out _, out _, out var untouched) &&
            untouched.Generation == initial.Generation, "refusal must not publish a config or generation");

        var choice = PlayableWorldSelection.Continue(original.WorldId, original.WorldEpoch, initial.Generation);
        PlayableWorldStartup Resume() => PlayableWorldStartup.PrepareEmbedded(local, choice);
        AssertLayoutRefused(() => PlayableWorldStartup.PrepareEmbedded(local, PlayableWorldSelection.New));
        AssertLayoutRefused(() => PlayableWorldStartup.PrepareEmbedded(local,
            PlayableWorldSelection.Continue(Guid.NewGuid().ToString("N"), original.WorldEpoch, initial.Generation)));
        AssertLayoutRefused(() => PlayableWorldStartup.PrepareEmbedded(local,
            PlayableWorldSelection.Continue(original.WorldId, original.WorldEpoch + 1, initial.Generation)));

        var stale = Resume();
        var selected = Resume();
        using (var reopened = selected.Open(new NullTransport()))
        {
            Assert(reopened.Database.WorldId == original.WorldId && reopened.Database.WorldEpoch == original.WorldEpoch &&
                reopened.Database.RequiredDurableFeatures == original.RequiredDurableFeatures &&
                reopened.Config.CanonicalDedicatedGameplay && reopened.Config.AdminIds.Count == 0,
                "resume uses the same profile and adds no permanent operator");
            try
            {
                using var second = Resume().Open(new NullTransport());
                throw new Exception("Competing world writer was accepted");
            }
            catch (IOException) { }
            Assert(reopened.TryFinalizeShutdown(out var error), "resume shutdown: " + error);
        }
        byte[] current = File.ReadAllBytes(Path.Combine(local, "current.manifest"));
        AssertLayoutRefused(() => { using var other = stale.Open(new NullTransport()); });
        Assert(File.ReadAllBytes(configPath).SequenceEqual(before) &&
            File.ReadAllBytes(Path.Combine(local, "current.manifest")).SequenceEqual(current),
            "generation changed after selection: never publish config or overwrite checkpoint");
        using (var lockCheck = new CheckpointWriter(local)) lockCheck.AcquireWorldLock();

        string fresh = Path.Combine(root, "new-local");
        AssertLayoutRefused(() => PlayableWorldStartup.PrepareEmbedded(fresh, choice));
        var launch = PlayableWorldStartup.PrepareEmbedded(fresh, PlayableWorldSelection.New);
        Assert(!Directory.Exists(fresh), "preflight must not create directories or publish defaults");
        using (var host = launch.Open(new NullTransport()))
            Assert(host.Database.RequiredDurableFeatures == original.RequiredDurableFeatures &&
                host.Database.WorldId != original.WorldId, "fresh local world must use the playable profile");
        try
        {
            using var duplicate = launch.Open(new NullTransport());
            throw new Exception("The same prepared launch opened twice");
        }
        catch (InvalidOperationException) { }

        string broken = Path.Combine(root, "incomplete-local");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "current.manifest"), "{}");
        AssertLayoutRefused(() => PlayableWorldStartup.PrepareEmbedded(broken, PlayableWorldSelection.New));
        Assert(!File.Exists(Path.Combine(broken, "server.config.json")), "incomplete world is never initialized");

        string conflict = Path.Combine(root, "startup-conflict");
        var pending = PlayableWorldStartup.PrepareEmbedded(conflict, PlayableWorldSelection.New);
        pending.Config.ImportSavePath = "unexpected.save";
        AssertLayoutRefused(() => { using var host = pending.Open(new NullTransport()); });
        Assert(!Directory.Exists(conflict), "deferred publication cannot bypass raw import validation");

        foreach (string change in new[] { "plugins", "route", "config-path" })
        {
            string dir = Path.Combine(root, "embedded-invalid-" + change);
            var prepared = PlayableWorldStartup.PrepareEmbedded(dir, PlayableWorldSelection.New);
            if (change == "plugins") prepared.Config.EnableServerPlugins = true;
            if (change == "route") prepared.Config.WorldDirectory = cli;
            if (change == "config-path") prepared.Config.ConfigFilePath = Path.Combine(dir, "other.json");
            AssertLayoutRefused(() => { using var host = prepared.Open(new NullTransport()); });
            Assert(!Directory.Exists(dir), "embedded changes before open must not publish files: " + change);
        }

        string competing = Path.Combine(root, "new-world-race");
        var losing = PlayableWorldStartup.PrepareEmbedded(competing, PlayableWorldSelection.New);
        using (var winner = PlayableWorldStartup.PrepareEmbedded(competing, PlayableWorldSelection.New).Open(new NullTransport()))
            Assert(winner.TryFinalizeShutdown(out _), "second creator saved");
        AssertLayoutRefused(() => { using var other = losing.Open(new NullTransport()); });

        // Use the latest generation so a stale selection cannot mask a config error.
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(local, out _, out _, out var latest), "still readable");
        choice = PlayableWorldSelection.Continue(original.WorldId, original.WorldEpoch, latest.Generation);
        string redirected = "{\"WorldDirectory\":\"../playable-cli\"}";
        File.WriteAllText(configPath, redirected);
        AssertLayoutRefused(() => Resume());
        Assert(File.ReadAllText(configPath) == redirected, "embedded must not follow or rewrite a foreign route");
        File.WriteAllText(configPath, "{\"WorldDirectory\":\".\",\"EnableServerPlugins\":true}");
        AssertLayoutRefused(() => Resume());
        File.WriteAllBytes(configPath, before);
        var edited = Resume();
        File.AppendAllText(configPath, " ");
        AssertLayoutRefused(() => { using var host = edited.Open(new NullTransport()); });
        Assert(File.ReadAllBytes(configPath).Length == before.Length + 1, "preserve a competing operator edit");
    }
}
