using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // SAILWIND_DICE_BASELINE_DLL names a SailwindCoop.Server.dll built from the commit before linked dice storage.
    // Nothing here uses a real world: the old binary only ever gets copies of worlds made by this test.
    private static void RunDiceOldReaderTests(string root)
    {
        string old = Environment.GetEnvironmentVariable("SAILWIND_DICE_BASELINE_DLL");
        if (string.IsNullOrWhiteSpace(old))
        {
            Console.WriteLine("SKIP old server binary against dice storage: SAILWIND_DICE_BASELINE_DLL is not set");
            return;
        }
        Test("Old and new servers open each other's worlds until the dice writer is used", () => TestOldServerRollback(old, root));
        Test("Every old server path refuses promoted dice worlds without changing a file", () => TestOldServerFence(old, root));
        Test("The old shared Embedded startup refuses a promoted dice world", () => TestOldEmbeddedFence(old, root));
    }

    private static int RunOldServer(string dll, out string output, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        info.ArgumentList.Add(dll);
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var child = Process.Start(info);
        child.StandardInput.Close();
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(30000))
        {
            child.Kill(entireProcessTree: true);
            throw new TimeoutException("the old server did not finish: " + string.Join(" ", args));
        }
        output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        return child.ExitCode;
    }

    private static string[] SmokeBoot(string world) =>
        new[] { "--world", world, "--bind", "127.0.0.1", "--port", "0", "--smoke-boot", "--no-pause" };

    private static string ChangedFiles(string world, Dictionary<string, string> before)
    {
        var after = M4FileSnapshot(world);
        return string.Join(", ", before.Keys.Union(after.Keys).Where(k => k != "world.lock" &&
            before.GetValueOrDefault(k) != after.GetValueOrDefault(k)));
    }

    private static void TestOldServerRollback(string old, string root)
    {
        // Created by the old binary, played by the new one with the writer off, opened by the old one again.
        string world = Path.Combine(root, "dice-rollback");
        Assert(RunOldServer(old, out string output, SmokeBoot(world)) == 0, "the old server creates its world: " + output);
        Guid[] players;
        using (var host = OpenDiceWorld(world, writer: false))
        {
            players = SeedDicePlayers(host);
            var dice = new ServerDiceEngine(host.Economy, seed: 4);
            PlayDice(dice, StartDice(dice, players, 1, 10), players);
            StartDice(new ServerDiceEngine(host.Economy, seed: 4), players, 0, 20);
            host.SimulateCrashDispose();
        }
        Assert(RunOldServer(old, out output, SmokeBoot(world)) == 0, "with the writer off the old server still opens the world: " + output);
        // The commands used against promoted worlds below are valid ones: here each of them succeeds.
        string copy = Path.Combine(root, "dice-rollback.json"), rolled = Path.Combine(root, "dice-rollback-reset");
        CopyLayoutDirectory(world, rolled);
        Assert(RunOldServer(old, out output, "--export-transfer", copy, "--world-only", "--world", world, "--no-pause") == 0 && File.Exists(copy), "control export: " + output);
        Assert(RunOldServer(old, out output, "--reset-player", players[0].ToString("D"), "--world", rolled, "--no-pause") == 0, "control reset: " + output);
        Assert(RunOldServer(old, out output, "--inspect-world-json", world, "--no-pause") == 0, "control inspect: " + output);
        using (var host = OpenDiceWorld(world, writer: false))
        {
            Assert(players.Sum(p => DiceCoins(host, p)) == 200 && DiceCoins(host, players[0]) != 100 && !host.Economy.HasUnsettledDiceEscrow(),
                "the old server replayed the payout once and refunded the open stakes");
            host.SimulateCrashDispose();
        }
    }

    private static string PromotedDiceWorld(string root, string name, string state, out Guid[] players)
    {
        string world = NewPlayableWorld(root, name);
        using (var host = OpenDiceWorld(world))
        {
            players = SeedDicePlayers(host);
            if (state == "marker only") host.Checkpoints.FenceDiceMatches(host.Database);
            else
            {
                var dice = new ServerDiceEngine(host.Economy, seed: 8);
                PlayDice(dice, StartDice(dice, players, 1, 10), players);
                StartDice(new ServerDiceEngine(host.Economy, seed: 8), players, 0, 20);
                if (state == "checkpoint") host.ExecuteAdminCommand("save");
            }
            host.SimulateCrashDispose();
        }
        return world;
    }

    private static void TestOldServerFence(string old, string root)
    {
        foreach (string state in new[] { "marker only", "journal only", "checkpoint", "damaged marker", "current pointer lost" })
        {
            string name = "dice-old-" + state.Replace(' ', '-');
            string world = PromotedDiceWorld(root, name, state == "damaged marker" || state == "current pointer lost" ? "checkpoint" : state, out var players);
            if (state == "damaged marker")
            {
                string marker = Path.Combine(world, CheckpointWriter.DurableCommandArchiveMarker);
                File.WriteAllBytes(marker, File.ReadAllBytes(marker).SkipLast(3).ToArray());
            }
            // An older readable generation is right there: the fence, not luck, must stop a fallback to it.
            if (state == "current pointer lost") File.WriteAllText(Path.Combine(world, "current.manifest"), "{");
            var before = M4FileSnapshot(world);
            string copy = Path.Combine(root, name + ".json");
            string outside = Path.Combine(root, name + "-config", "server.config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(outside));
            File.Copy(Path.Combine(world, "server.config.json"), outside);
            foreach (var args in new[]
            {
                SmokeBoot(world),
                new[] { "--reset-player", players[0].ToString("D"), "--world", world, "--no-pause" },
                new[] { "--export-transfer", copy, "--world-only", "--world", world, "--no-pause" },
                // A configuration kept outside the world directory must not bypass the fence.
                new[] { "--config", outside }.Concat(SmokeBoot(world)).ToArray(),
                new[] { "--reset-player", players[0].ToString("D"), "--config", outside, "--world", world, "--no-pause" },
                new[] { "--export-transfer", copy, "--world-only", "--config", outside, "--world", world, "--no-pause" },
            })
            {
                int exit = RunOldServer(old, out string output, args);
                string changed = ChangedFiles(world, before);
                if (Environment.GetEnvironmentVariable("SAILWIND_DICE_SHOW_REFUSALS") != null)
                    Console.WriteLine("REFUSAL " + state + " " + args[0] + " exit=" + exit + ": " + output.Trim().Replace("\r", "").Replace("\n", " | "));
                Assert(exit != 0 && changed == "" && !File.Exists(copy),
                    state + " / " + args[0] + ": exit " + exit + ", changed [" + changed + "]: " + output);
            }
            // Reading a summary may succeed or fail, but it is never allowed to write.
            RunOldServer(old, out _, "--inspect-world-json", world, "--no-pause");
            Assert(ChangedFiles(world, before) == "", state + ": inspection writes nothing: " + ChangedFiles(world, before));
            if (state == "damaged marker")
                AssertLayoutRefused(() => { using var h = M5OrdinaryStartup(world).Open(new NullTransport()); });
            else
                using (var host = OpenDiceWorld(world, writer: false))
                {
                    Assert(players.Sum(p => DiceCoins(host, p)) == 200, state + ": the new server recovers the same world after the refusals");
                    host.SimulateCrashDispose();
                }
        }

        string source = PromotedDiceWorld(root, "dice-old-backup", "checkpoint", out _), backup;
        using (var host = OpenDiceWorld(source))
        {
            using (var backups = new SailwindCoop.Server.WorldBackupService(host, _ => { }, e => throw new Exception(e))) backups.Request();
            backup = Directory.GetFiles(Path.Combine(source, "backups"), "*.zip").Single();
            host.SimulateCrashDispose();
        }
        string restored = Path.Combine(root, "dice-old-restored");
        string plainWorld = NewPlayableWorld(root, "dice-plain-backup"), plainBackup;
        using (var host = OpenDiceWorld(plainWorld, writer: false))
        {
            using (var backups = new SailwindCoop.Server.WorldBackupService(host, _ => { }, e => throw new Exception(e))) backups.Request();
            plainBackup = Directory.GetFiles(Path.Combine(plainWorld, "backups"), "*.zip").Single();
            host.SimulateCrashDispose();
        }
        Assert(RunOldServer(old, out string control, "--restore-backup", plainBackup, "--world", Path.Combine(root, "dice-plain-restored"), "--no-pause") == 0, "control restore: " + control);
        var sourceFiles = M4FileSnapshot(source);
        Assert(RunOldServer(old, out string restoreOutput, "--restore-backup", backup, "--world", restored, "--no-pause") != 0 &&
            !Directory.Exists(restored) && M4SameFiles(source, sourceFiles),
            "the old server must neither publish a destination nor modify the source of a newer backup: " + restoreOutput);
    }

    private sealed class OldServerContext : AssemblyLoadContext
    {
        private readonly string _folder;
        internal OldServerContext(string dll) : base("old-server", isCollectible: true) { _folder = Path.GetDirectoryName(dll); }
        protected override Assembly Load(AssemblyName name)
        {
            string path = Path.Combine(_folder, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    // The in-process host and the Dedicated server share this startup code; only the old assembly's own copy of it runs here.
    private static void TestOldEmbeddedFence(string old, string root)
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var context = new OldServerContext(old);
        try
        {
            var assembly = context.LoadFromAssemblyPath(old);
            Type owned = assembly.GetType("SailwindCoop.WorldServer.EmbeddedOwnedWorld", true),
                selection = assembly.GetType("SailwindCoop.WorldServer.PlayableWorldSelection", true),
                startup = assembly.GetType("SailwindCoop.WorldServer.PlayableWorldStartup", true);
            string keys = Path.Combine(root, "old-keys"), under = Path.Combine(root, "old-out");
            Directory.CreateDirectory(keys);
            Directory.CreateDirectory(under);
            string key = M4LocalOwner(keys, out _);
            var choice = EmbeddedOwnedWorld.SelectNew(Path.Combine(root, "old-emb"), key);
            string world = choice.WorldDirectory, parent = Path.GetDirectoryName(world);
            using (var host = PlayableWorldStartup.PrepareEmbedded(world, PlayableWorldSelection.ForOwnedWorld(choice)).Open(new NullTransport()))
                Assert(host.TryFinalizeShutdown(out var error), "stop: " + error);
            object OldSelect() => owned.GetMethod("SelectCurrent", all).Invoke(null, new object[] { parent, Guid.Parse(choice.WorldId), key });
            object stale = OldSelect(); // the menu row an old game copy still shows
            Assert(RunOldServer(old, out string control, "--world-pack", "plan-dedicated", "--source", world, "--under", under, "--owner-key", key) == 0, "control plan: " + control);

            using (var host = PlayableWorldStartup.PrepareEmbedded(world, PlayableWorldSelection.ForOwnedWorld(
                EmbeddedOwnedWorld.SelectCurrent(parent, Guid.Parse(choice.WorldId), key))).Open(new NullTransport()))
            {
                host.Economy.DiceMatchWriterEnabled = true;
                var players = SeedDicePlayers(host);
                var dice = new ServerDiceEngine(host.Economy, seed: 8);
                PlayDice(dice, StartDice(dice, players, 1, 10), players);
                Assert(host.TryFinalizeShutdown(out var error), "stop promoted: " + error);
            }
            var before = M4FileSnapshot(world);
            void Refused(string what, Action attempt)
            {
                string reason = null;
                try { attempt(); }
                catch (TargetInvocationException ex) { reason = ex.InnerException?.GetType().Name + ": " + ex.InnerException?.Message; }
                if (Environment.GetEnvironmentVariable("SAILWIND_DICE_SHOW_REFUSALS") != null) Console.WriteLine("REFUSAL embedded " + what + ": " + reason);
                Assert(reason != null && reason.StartsWith("InvalidDataException") && ChangedFiles(world, before) == "",
                    what + ": " + (reason ?? "accepted") + " changed [" + ChangedFiles(world, before) + "]");
            }
            Refused("a fresh Continue", () => OldSelect());
            Refused("a stale Continue", () => startup.GetMethod("PrepareEmbedded", all).Invoke(null, new[] { world,
                selection.GetMethod("ForOwnedWorld", all).Invoke(null, new[] { stale }) }));
            int exit = RunOldServer(old, out string plan, "--world-pack", "plan-dedicated", "--source", world, "--under", under, "--owner-key", key);
            if (Environment.GetEnvironmentVariable("SAILWIND_DICE_SHOW_REFUSALS") != null) Console.WriteLine("REFUSAL plan: " + plan.Trim());
            Assert(exit != 0 && ChangedFiles(world, before) == "", "the old World Pack planner refuses: " + exit + " " + plan);
        }
        finally { context.Unload(); }
    }
}
