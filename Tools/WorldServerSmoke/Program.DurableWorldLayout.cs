using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDurableWorldLayout(string tempRoot)
    {
        string legacy = Path.Combine(tempRoot, "command-layout-legacy");
        var priorConfig = new ServerConfig { WorldId = "command-layout-legacy", UseRealStarterWorld = false };
        GenerationManifest legacyManifest;
        using (var prepared = new WorldServerHost(legacy, new NullTransport(), priorConfig))
        {
            legacyManifest = prepared.WriteEmbeddedCheckpoint();
            Assert(!prepared.Database.IsDurableCommandWorld && legacyManifest.SchemaVersion == 7,
                "legacy default must keep publishing the old format");
        }
        byte[] legacyPointer = File.ReadAllBytes(Path.Combine(legacy, "current.manifest"));
        priorConfig.DurableCommandWorld = true;
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(legacy, new NullTransport(), priorConfig); });
        Assert(legacyPointer.SequenceEqual(File.ReadAllBytes(Path.Combine(legacy, "current.manifest"))) &&
               !CheckpointWriter.HasDurableCommandLayoutIn(legacy), "opt-in must not change an existing legacy directory");
        string failedInit = Path.Combine(tempRoot, "command-layout-interrupted");
        var markedConfig = new ServerConfig { WorldId = "command-layout-interrupted", UseRealStarterWorld = false, DurableCommandWorld = true };
        using (var writer = new CheckpointWriter(failedInit))
        {
            writer.AcquireWorldLock();
            writer.AfterDurableLayoutFenceForTest = () => throw new IOException("injected restart before first WST8 pointer");
            bool fault = false;
            try { using var fail = new WorldServerHost(failedInit, new NullTransport(), markedConfig, prelockedCheckpoints: writer); }
            catch (IOException e) when (e.Message.Contains("injected restart")) { fault = true; }
            Assert(fault, "fault must be injected after the layout fence");
        }
        Assert(CheckpointWriter.HasDurableCommandLayoutIn(failedInit) &&
               !File.Exists(Path.Combine(failedInit, "current.manifest")) &&
               !File.Exists(Path.Combine(failedInit, "template.save")), "old-reader fence must precede all world files");
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(failedInit, new NullTransport(), markedConfig); });

        string import = Path.Combine(tempRoot, "command-layout-import-refused");
        var importConfig = new ServerConfig { WorldId = "command-layout-import-refused", UseRealStarterWorld = false, DurableCommandWorld = true, ImportSavePath = "legacy.save" };
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(import, new NullTransport(), importConfig); });
        Assert(!CheckpointWriter.HasDurableCommandLayoutIn(import), "invalid import must not claim a new layout");

        string world = Path.Combine(tempRoot, "command-layout-fresh");
        var cfg = new ServerConfig { WorldId = "command-layout-fresh", UseRealStarterWorld = false, DurableCommandWorld = true, CrewMode = ServerConfig.CrewModeSoloTeams };
        Guid actor = Guid.NewGuid(), partner = Guid.NewGuid();
        ulong committed;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.Database.IsDurableCommandWorld && CheckpointWriter.HasDurableCommandLayoutIn(world),
                "fresh durable mode has a persisted storage layout");
            host.Database.GetOrCreatePlayer(actor, "Payer", "").Currencies[0] = 100;
            var receiver = host.Database.GetOrCreatePlayer(partner, "Recipient", "");
            receiver.Currencies[0] = 0;
            receiver.IsOnline = true;
            host.WriteEmbeddedCheckpoint();
            committed = host.Economy.TransferWallet(actor, partner, Guid.NewGuid(), 0, 10, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).OperationId;
            host.SimulateCrashDispose();
        }
        cfg.DurableCommandWorld = false;
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(world, new NullTransport(), cfg); });
        cfg.DurableCommandWorld = null;
        string restoredArchive = Path.Combine(tempRoot, "command-layout-official-backup");
        using (var reopened = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(reopened.Database.IsDurableCommandWorld && reopened.Database.LastOperationId == committed &&
                   reopened.Database.Players[actor].Currencies[0] == 90 && reopened.Database.Players[partner].Currencies[0] == 10,
                "omitted flag must reopen persisted WST8 and replay without downgrading");
            string backupError = null;
            using (var backups = new SailwindCoop.Server.WorldBackupService(reopened, _ => { }, err => backupError = err))
                backups.Request();
            Assert(backupError == null, "official durable world backup failed: " + backupError);
            string zip = Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Single();
            using (var archive = ZipFile.OpenRead(zip))
                Assert(archive.GetEntry("generations/requires-wst8") != null && archive.GetEntry("previous.manifest") == null,
                    "archive must include the layout marker and only its single verified pointer");
            SailwindCoop.Server.WorldBackupRestoreCli.Restore(zip, restoredArchive);
        }
        using (var restored = new WorldServerHost(restoredArchive, new NullTransport(), cfg))
            Assert(restored.Database.IsDurableCommandWorld && restored.Database.LastOperationId == committed &&
                   restored.Database.Players[actor].Currencies[0] == 90 && restored.ReplayedWalRecords == 0,
                "extracted official backup must reopen as WST8 with the exact archived cut");

        string oldDll = Environment.GetEnvironmentVariable("SAILWIND_V7_BASELINE_DLL");
        if (!string.IsNullOrWhiteSpace(oldDll))
        {
            AssertOldServerRefuses(oldDll, failedInit);
            AssertOldServerRefuses(oldDll, restoredArchive);
            string[] pointers = { "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak" };
            for (int i = 0; i < pointers.Length; i++)
            {
                string sample = Path.Combine(tempRoot, "wst8-only-pointer-" + i);
                CopyDurableFixture(world, sample, pointers[i]);
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(sample, out var loaded, out _, out _) && loaded.IsDurableCommandWorld,
                    "new reader must find the only pointer through " + pointers[i]);
                AssertOldServerRefuses(oldDll, sample);
            }
            Console.WriteLine("Verified 7f4b868 rejects the pre-publication fence, the actual backup ZIP restore and every WST8 pointer.");
        }

        // Even a well-formed legacy backup is not safe in an active durable layout: it would let the old reader boot.
        // Locate the actual latest legacy manifest (Dispose may have added a checkpoint).
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(legacy, out _, out _, out legacyManifest), "legacy fixture still valid");
        const long copiedGeneration = 900001L;
        CopyLayoutDirectory(Path.Combine(legacy, "generations", legacyManifest.Generation.ToString("D6")),
            Path.Combine(world, "generations", copiedGeneration.ToString("D6")));
        legacyManifest.Generation = copiedGeneration;
        File.WriteAllText(Path.Combine(world, "previous.manifest.bak"), legacyManifest.ToJson());
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(world, new NullTransport(), cfg); });
        Assert(!CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out _) &&
               !CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out _),
            "offline inspection and portable transfer must also refuse a mixed layout");
    }

    private static void AssertLayoutRefused(Action open)
    {
        try { open(); }
        catch (InvalidDataException) { return; }
        throw new Exception("incompatible world layout must refuse to start");
    }

    private static void CopyDurableFixture(string source, string destination, string pointer)
    {
        Directory.CreateDirectory(destination);
        CopyLayoutDirectory(Path.Combine(source, "generations"), Path.Combine(destination, "generations"));
        File.Copy(Path.Combine(source, "template.save"), Path.Combine(destination, "template.save"));
        File.Copy(Path.Combine(source, "current.manifest"), Path.Combine(destination, pointer));
    }

    private static void CopyLayoutDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (string child in Directory.GetDirectories(source))
            CopyLayoutDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    private static void AssertOldServerRefuses(string oldDll, string world, string expectedError = "refusing to overwrite")
    {
        string[] FileFingerprints()
        {
            var files = new List<string>();
            foreach (string path in Directory.GetFiles(world))
            {
                string name = Path.GetFileName(path);
                if (name.EndsWith(".manifest", StringComparison.Ordinal) || name.EndsWith(".manifest.bak", StringComparison.Ordinal) ||
                    name == "template.save") files.Add(path);
            }
            foreach (string folder in new[] { "generations", "operations" })
            {
                string path = Path.Combine(world, folder);
                if (Directory.Exists(path)) files.AddRange(Directory.GetFiles(path, "*", SearchOption.AllDirectories));
            }
            return files.OrderBy(p => p, StringComparer.Ordinal).Select(p => p + ":" +
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
        }

        string[] before = FileFingerprints();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string arg in new[] { oldDll, "--world", world, "--bind", "127.0.0.1", "--port", "0", "--smoke-boot", "--no-pause" })
            startInfo.ArgumentList.Add(arg);
        using var child = Process.Start(startInfo);
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(20000))
        {
            child.Kill(entireProcessTree: true);
            throw new TimeoutException("old server did not finish its local CLI smoke run");
        }
        string output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        Assert(child.ExitCode != 0 && output.Contains(expectedError, StringComparison.Ordinal) &&
               before.SequenceEqual(FileFingerprints()), "old server must reject without changing data: " + output);
    }
}
