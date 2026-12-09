using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static (int ExitCode, string StdOut, string StdErr) RunServerCliProcess(string arguments)
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "SailwindCoop.Server.dll");
        Assert(File.Exists(serverDll), "Expected SailwindCoop.Server.dll next to test assembly: " + serverDll);

        var psi = new ProcessStartInfo("dotnet", "\"" + serverDll + "\" " + arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using (var proc = Process.Start(psi))
        {
            Assert(proc != null, "Failed to start SailwindCoop.Server subprocess.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert(proc.WaitForExit(15000), "SailwindCoop.Server CLI timed out: " + arguments);
            return (proc.ExitCode, stdout, stderr);
        }
    }

    private static void TestPanelV2OfflineResetAndWorldInspect(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "panel-v2-wave1-cli");
        string worldDir = Path.Combine(root, "world");
        string cfgPath = Path.Combine(root, "server.config.json");
        Directory.CreateDirectory(root);

        var cfg = new ServerConfig
        {
            WorldId = "panel-v2-offline-world",
            WorldName = "Panel V2 Offline Harbor",
            WorldDirectory = "world",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        cfg.Save(cfgPath);

        string aliceIdHex;
        string alicePubHex;
        string bobIdHex;
        long initialGeneration;

        using (var t = new LiteNetLibWorldTransport(8, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "wave1 smoke bind failed");
            int port = t.BoundPort;

            using (var host = new WorldServerHost(worldDir, t, cfg))
            using (var cAlice = new TestUdpClient())
            using (var cBob = new TestUdpClient())
            {
                JoinInteractiveClient(host, port, cfg, cAlice, "Alice",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                JoinInteractiveClient(host, port, cfg, cBob, "Bob",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, cAlice);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cAlice, cBob);

                aliceIdHex = cAlice.Identity.PlayerId.ToString("N");
                alicePubHex = IdentityCrypto.ToHex(cAlice.Identity.PublicKey);
                bobIdHex = cBob.Identity.PlayerId.ToString("N");

                host.DrainAndSave();
                initialGeneration = host.Checkpoints.CurrentGeneration;
            }
        }

        // 1. Read-only --inspect-world-json must not mutate any files or create logs/lock
        string[] filesBefore = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        var mtimesBefore = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        for (int i = 0; i < filesBefore.Length; i++)
            mtimesBefore[filesBefore[i]] = File.GetLastWriteTimeUtc(filesBefore[i]);

        var inspectRes = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
        Assert(inspectRes.ExitCode == 0,
            "--inspect-world-json failed exit=" + inspectRes.ExitCode + " stderr=" + inspectRes.StdErr);
        using (JsonDocument doc = JsonDocument.Parse(inspectRes.StdOut))
        {
            JsonElement inspectRoot = doc.RootElement;
            Assert(inspectRoot.TryGetProperty("valid", out JsonElement vProp) && vProp.GetBoolean(),
                "Expected valid=true from --inspect-world-json");
            Assert(inspectRoot.TryGetProperty("state", out JsonElement sProp) &&
                   string.Equals(sProp.GetString(), "stopped", StringComparison.Ordinal),
                "Expected state=stopped");
            Assert(inspectRoot.TryGetProperty("onlineCount", out JsonElement oProp) && oProp.GetInt32() == 0,
                "Expected onlineCount=0 in offline inspect");
        }
        Assert(inspectRes.StdOut.IndexOf(aliceIdHex, StringComparison.OrdinalIgnoreCase) >= 0, "Missing Alice in offline inspect");
        Assert(inspectRes.StdOut.IndexOf(bobIdHex, StringComparison.OrdinalIgnoreCase) >= 0, "Missing Bob in offline inspect");

        string[] filesAfter = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert(filesAfter.Length == filesBefore.Length,
            "--inspect-world-json created/removed files: before=" + filesBefore.Length + " after=" + filesAfter.Length);
        for (int i = 0; i < filesAfter.Length; i++)
            Assert(mtimesBefore.TryGetValue(filesAfter[i], out DateTime prevUtc) &&
                   File.GetLastWriteTimeUtc(filesAfter[i]) == prevUtc,
                "--inspect-world-json modified file timestamp: " + filesAfter[i]);

        // 2. Empty folder must return non-zero (2) and leave no files behind
        string emptyDir = Path.Combine(tempRoot, "panel-v2-empty-inspect");
        Directory.CreateDirectory(emptyDir);
        var emptyRes = RunServerCliProcess("--inspect-world-json \"" + emptyDir + "\" --no-pause");
        Assert(emptyRes.ExitCode == 2, "Expected exit code 2 for empty inspect dir, got " + emptyRes.ExitCode);
        Assert(Directory.GetFileSystemEntries(emptyDir).Length == 0, "Empty inspect dir must remain empty");

        // 3. Offline --reset-player via PubKeyHex succeeds and writes a new checkpoint generation
        var resetRes = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --reset-player \"" + alicePubHex + "\" --no-pause");
        Assert(resetRes.ExitCode == 0,
            "Offline --reset-player failed exit=" + resetRes.ExitCode + " stderr=" + resetRes.StdErr + " stdout=" + resetRes.StdOut);
        using (JsonDocument rDoc = JsonDocument.Parse(resetRes.StdOut))
        {
            JsonElement rRoot = rDoc.RootElement;
            Assert(rRoot.TryGetProperty("ok", out JsonElement okProp) && okProp.GetBoolean(),
                "Expected ok=true from --reset-player");
            Assert(rRoot.TryGetProperty("generation", out JsonElement gProp) && gProp.GetInt64() > initialGeneration,
                "Expected generation increment after offline reset-player");
        }

        var inspectAfterReset = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
        Assert(inspectAfterReset.ExitCode == 0, "Post-reset inspect failed");
        Assert(inspectAfterReset.StdOut.IndexOf(aliceIdHex, StringComparison.OrdinalIgnoreCase) < 0,
            "Alice must be removed after offline --reset-player");
        Assert(inspectAfterReset.StdOut.IndexOf(bobIdHex, StringComparison.OrdinalIgnoreCase) >= 0,
            "Bob must remain intact after Alice offline --reset-player");

        // 4. Unknown PlayerId returns exit 2
        var missingRes = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --reset-player \"" + Guid.NewGuid().ToString("N") + "\" --no-pause");
        Assert(missingRes.ExitCode == 2, "Expected exit code 2 for missing player reset, got " + missingRes.ExitCode);

        // 5. While world.lock is held, --reset-player must return exit 3, while --inspect-world-json still succeeds (exit 0)
        using (var lockHolder = new CheckpointWriter(worldDir))
        {
            lockHolder.AcquireWorldLock();
            var lockedReset = RunServerCliProcess(
                "--config \"" + cfgPath + "\" --reset-player \"" + bobIdHex + "\" --no-pause");
            Assert(lockedReset.ExitCode == 3, "Expected exit code 3 while world.lock held, got " + lockedReset.ExitCode);

            var concurrentInspect = RunServerCliProcess(
                "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
            Assert(concurrentInspect.ExitCode == 0,
                "Expected read-only --inspect-world-json to succeed while world.lock is held, got exit " + concurrentInspect.ExitCode);
        }
    }
}
