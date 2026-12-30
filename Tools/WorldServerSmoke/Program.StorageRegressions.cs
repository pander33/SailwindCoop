using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunStorageRegressionTests(string root)
    {
        Test("Clone rollback reopens a vanilla world", () => TestCloneRollbackCatalog(root, null));
        Test("Clone rollback reopens Herald and rejects missing, stale or corrupted pins",
            () => TestCloneRollbackCatalog(root, WorldContentCatalog.FileName));
        Test("Clone rollback reopens the pinned cargo trade catalog", () => TestCloneRollbackCatalog(root, CargoTradeCatalog.FileName));
        Test("Clone rollback reopens the pinned carrier fee catalog", () => TestCloneRollbackCatalog(root, CargoCarrierFeeCatalog.FileName));
        Test("Clone rollback preserves all reachable atomic packs but no other staged pack", () => TestRollbackAtomicFallback(root));
        Test("Cached rollback must retain each independently readable fallback pointer", () => TestRollbackCacheFallback(root, false));
        Test("Cached rollback must retain each independently readable fallback generation", () => TestRollbackCacheFallback(root, true));
        Test("Large fleet and house ownership survive checkpoint and chunked join", TestLargeWorldJoin);
        Test("House snapshots preserve the full scene range and reject damaged rows", TestHouseSnapshotBounds);
        Test("House purchase broadcasts beyond the ordinary UDP envelope", () => TestLargeHousePurchaseUdp(root));
        Test("Dedicated creates, saves and reopens a durable world reached through a linked folder",
            () => TestDurableWorldThroughLinkedParent(root));
        Test("Dedicated creates and reopens a durable world whose own folder is a link",
            () => TestDurableWorldThroughLinkedRoot(root));
        Test("Upgrade backups of a world on its own volume stay on that volume",
            () => TestUpgradeBackupsOnOwnVolume(root));
        Test("Durable world refuses a checkpoint folder replaced by a link",
            () => TestDurableWorldRefusesLinkedGeneration(root));
        Test("Directory publication waits out a brief file lock and never replaces a target",
            () => TestDirectoryPublicationRetry(root));
        Test("Embedded final save repairs a primary pointer that was already damaged at open",
            () => TestEmbeddedStopAfterBackupOpen(root));
        Test("Embedded stop waits out a briefly open pointer and never overwrites a changed one",
            () => TestEmbeddedStopBrieflyLockedPointer(root));
        Test("Embedded pointer compare and replace cannot race an already open writer", () => TestEmbeddedPointerCompareAndReplace(root));
        Test("Embedded final save still fences a damaged pointer that changed after open",
            () => TestEmbeddedStopAfterBackupOpenChanged(root));
    }

    private static ServerConfig DurableLinkFixtureConfig(string id) => new ServerConfig
    {
        WorldId = id, Port = 0, RequireScopedAuthorityV1 = true, DurableCommandWorld = true,
        ShareMods = false, PauseWhenEmpty = false, CheckpointIntervalSeconds = 600,
    };

    // A junction needs no administrator rights on Windows.
    private static void CreateFixtureDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string arg in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert(process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "the fixture junction must exist");
    }

    private static void TestDurableWorldThroughLinkedParent(string root)
    {
        string real = Path.Combine(root, "linked-parent-real");
        string link = Path.Combine(root, "linked-parent");
        Directory.CreateDirectory(real);
        CreateFixtureDirectoryLink(link, real);
        try
        {
            string world = Path.Combine(link, "world");
            var cfg = DurableLinkFixtureConfig("durable-through-link");
            long generation;
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                host.WriteEmbeddedCheckpoint();
                generation = host.WriteEmbeddedCheckpoint().Generation;
                Assert(host.TryFinalizeShutdown(out string error), "stop through the link: " + error);
            }
            using (var reopened = new WorldServerHost(world, new NullTransport(), cfg))
                Assert(reopened.Checkpoints.CurrentGeneration >= generation, "the same world reopens through the link");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out _),
                "a read-only check accepts the same path");
        }
        finally { Directory.Delete(link); }
    }

    // A Docker volume: whatever is written beside it disappears with the container.
    private static void TestUpgradeBackupsOnOwnVolume(string root)
    {
        string parent = Path.Combine(root, "own-volume");
        string world = Path.Combine(parent, "world"), kept = Path.Combine(parent, "earlier");
        string[] Beside(string name) => Directory.GetDirectories(parent, name + ".before-*");
        string[] Inside(string name, string pattern) => Directory.Exists(Path.Combine(parent, name, "backups"))
            ? Directory.GetDirectories(Path.Combine(parent, name, "backups"), name + pattern) : new string[0];
        var cfg = DurableLinkFixtureConfig("own-volume");
        void Run(string directory)
        {
            using var host = new WorldServerHost(directory, new NullTransport(), cfg);
            host.WriteEmbeddedCheckpoint();
            Assert(host.TryFinalizeShutdown(out string error), "stop: " + error);
        }

        Run(kept); // made before the folder became a volume of its own
        string earlier = Beside("earlier").Single();
        CheckpointWriter.IsMountPoint = path => path == Path.GetFullPath(world) || path == Path.GetFullPath(kept);
        try
        {
            Run(world);
            Run(world);
            string image = Inside("world", ".before-pro6-*").Single();
            Assert(File.Exists(Path.Combine(image, "COMPLETE.txt")) && Beside("world").Length == 0, "the image left the volume");
            Assert(!Directory.Exists(Path.Combine(image, "world", "backups")), "the image contains itself");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(Path.Combine(image, "world"), out _, out _, out _), "the image opens");

            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var current), "the world opens");
            WorldStorageService.BackupBeforeUpgrade(world, current);
            string copy = Inside("world", ".before-v*").Single();
            Assert(Beside("world").Length == 0 && !Directory.Exists(Path.Combine(copy, "backups")), "the format copy left the volume");

            Run(kept);
            Assert(Beside("earlier").Single() == earlier && Inside("earlier", ".before-pro6-*").Length == 0,
                "an image that already lies beside the world stays in use");
        }
        finally { CheckpointWriter.IsMountPoint = CheckpointWriter.IsSystemMountPoint; }
    }

    private static void TestDurableWorldThroughLinkedRoot(string root)
    {
        string real = Path.Combine(root, "linked-root-real");
        string world = Path.Combine(root, "linked-root");
        Directory.CreateDirectory(real);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(real, (UnixFileMode)0x1c0); // 0700
        CreateFixtureDirectoryLink(world, real);
        try
        {
            var cfg = DurableLinkFixtureConfig("durable-linked-root");
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                host.WriteEmbeddedCheckpoint();
                Assert(host.TryFinalizeShutdown(out string error), "stop the linked world: " + error);
            }
            using (new WorldServerHost(world, new NullTransport(), cfg)) { }

            string[] Images(string pattern) => Directory.GetDirectories(root, "linked-root" + pattern);
            string image = Images(".before-pro6-*").Single();
            if (OperatingSystem.IsLinux())
                Assert(File.GetUnixFileMode(Path.Combine(image, "world")) == (UnixFileMode)0x1c0,
                    "the backup keeps the private mode of the real folder, not the mode of the link");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var current), "the linked world loads");
            WorldStorageService.BackupBeforeUpgrade(world, current);
            Assert(Images(".before-v*").Length == 1, "the copy before a format upgrade accepts the same folder");

            // Only the world folder itself may be a link.
            Directory.Delete(image, recursive: true);
            string inner = Path.Combine(real, "inner-link");
            string outside = Path.Combine(root, "linked-root-outside");
            Directory.CreateDirectory(outside);
            CreateFixtureDirectoryLink(inner, outside);
            try
            {
                bool refused = false;
                try { using var invalid = new WorldServerHost(world, new NullTransport(), cfg); }
                catch (IOException) { refused = true; }
                Assert(refused && Images(".before-pro6-*").Length == 0, "a link inside the world still stops the backup");
            }
            finally { Directory.Delete(inner); }
        }
        finally { Directory.Delete(world); }
    }

    private static void TestDurableWorldRefusesLinkedGeneration(string root)
    {
        string world = Path.Combine(root, "linked-generation");
        var cfg = DurableLinkFixtureConfig("linked-generation");
        long generation;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            generation = host.WriteEmbeddedCheckpoint().Generation;
            Assert(host.TryFinalizeShutdown(out string error), "stop the fixture: " + error);
            generation = host.Checkpoints.CurrentGeneration;
        }
        void RefusesWhenLinked(string entry)
        {
            string moved = Path.Combine(root, "linked-generation-moved-" + Path.GetFileName(entry));
            Directory.Move(entry, moved);
            CreateFixtureDirectoryLink(entry, moved);
            try { M4OwnedRefuses(() => { using var invalid = new WorldServerHost(world, new NullTransport(), cfg); }, "not links"); }
            finally { Directory.Delete(entry); Directory.Move(moved, entry); }
        }
        RefusesWhenLinked(Path.Combine(world, "generations", generation.ToString("D6")));
        RefusesWhenLinked(Path.Combine(world, "generations"));
        using var healthy = new WorldServerHost(world, new NullTransport(), cfg);
    }

    private static void TestDirectoryPublicationRetry(string root)
    {
        string source = Path.Combine(root, "publish-source"), target = Path.Combine(root, "publish-target");
        Directory.CreateDirectory(source);
        string file = Path.Combine(source, "image.bin");
        File.WriteAllText(file, "verified");
        if (OperatingSystem.IsWindows())
        {
            var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(() => { Thread.Sleep(200); held.Dispose(); });
            AtomicSaveFile.MoveDirectory(source, target);
            release.Wait();
        }
        else AtomicSaveFile.MoveDirectory(source, target);
        Assert(!Directory.Exists(source) && File.ReadAllText(Path.Combine(target, "image.bin")) == "verified",
            "a briefly locked image is published once the lock ends");

        Directory.CreateDirectory(source);
        File.WriteAllText(file, "second");
        bool refused = false;
        var elapsed = Stopwatch.StartNew();
        try { AtomicSaveFile.MoveDirectory(source, target); } catch (IOException) { refused = true; }
        Assert(refused && elapsed.ElapsedMilliseconds < 200 && File.ReadAllText(file) == "second" &&
            File.ReadAllText(Path.Combine(target, "image.bin")) == "verified",
            "an existing target is refused at once and stays unchanged");
    }

    private static string BackupOpenFixture(string root, string id, out ServerConfig cfg, out long generation)
    {
        string world = Path.Combine(root, id);
        cfg = new ServerConfig { WorldId = id, UseRealStarterWorld = false, PauseWhenEmpty = false };
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.WriteEmbeddedCheckpoint();
            host.WriteEmbeddedCheckpoint();
            Assert(host.TryFinalizeShutdown(out string error), "stop the fixture: " + error);
            generation = host.Checkpoints.CurrentGeneration;
        }
        string pointer = Path.Combine(world, "current.manifest");
        File.Copy(pointer, pointer + ".bak", overwrite: true);
        File.WriteAllText(pointer, "damaged");
        return world;
    }

    private static void TestEmbeddedStopAfterBackupOpen(string root)
    {
        string world = BackupOpenFixture(root, "stop-after-backup-open", out var cfg, out long opened);
        string pointer = Path.Combine(world, "current.manifest");
        long saved;
        using (var host = new WorldServerHost(world, new MainMenuExitTransport(), cfg))
        {
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            host.OnPeerConnected(1, "backup pointer fixture");
            Assert(host.Checkpoints.CurrentGeneration == opened && File.ReadAllText(pointer) == "damaged",
                "opening from the backup leaves the damaged primary for this test");
            Assert(host.TryPrepareMenuStop() && host.TrySaveAndDrainEmbeddedForMenu(null, out string error) &&
                !host.RequiresStorageRecovery, "a normal stop must save, not require recovery");
            saved = host.Checkpoints.CurrentGeneration;
            Assert(saved > opened && host.TryFinalizeShutdown(out _), "the final generation is published once");
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var current) &&
            current.Generation == saved, "the primary pointer is repaired by the final save");
        var backup = GenerationManifest.FromJson(File.ReadAllText(pointer + ".bak"));
        Assert(backup.Generation == opened, "the damaged bytes never replace the good backup");
    }

    private static void TestEmbeddedStopBrieflyLockedPointer(string root)
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows refuses to replace an open file.
        foreach (bool replaced in new[] { false, true })
        {
            string world = Path.Combine(root, "stop-brief-lock-" + replaced);
            string pointer = Path.Combine(world, "current.manifest");
            var cfg = new ServerConfig { WorldId = "stop-brief-lock-" + replaced, UseRealStarterWorld = false, PauseWhenEmpty = false };
            using var host = new WorldServerHost(world, new MainMenuExitTransport(), cfg);
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            host.WriteEmbeddedCheckpoint();
            long opened = host.WriteEmbeddedCheckpoint().Generation;
            byte[] foreign = File.ReadAllBytes(pointer).Append((byte)' ').ToArray();
            System.Threading.Tasks.Task release = null;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                // Like a scanner: others may read the file, nobody may replace it. In the second case the
                // file is also different once it is free, so the stop must not publish over it.
                var scanner = new FileStream(pointer, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                release = System.Threading.Tasks.Task.Run(() =>
                {
                    System.Threading.Thread.Sleep(90);
                    if (replaced) { scanner.Write(foreign, 0, foreign.Length); scanner.Flush(); }
                    scanner.Dispose();
                });
            };
            bool stopped = host.TryPrepareMenuStop() && host.TrySaveAndDrainEmbeddedForMenu(null, out _);
            release.Wait();
            host.Checkpoints.BeforeCurrentManifestPublishForTest = null;
            if (replaced)
                Assert(!stopped && host.RequiresStorageRecovery && File.ReadAllBytes(pointer).SequenceEqual(foreign),
                    "a pointer changed between two attempts is never overwritten");
            else
                Assert(stopped && !host.RequiresStorageRecovery && host.Checkpoints.CurrentGeneration > opened &&
                    CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var current) &&
                    current.Generation == host.Checkpoints.CurrentGeneration, "a briefly open pointer does not fail the stop");
        }
    }

    private static void TestEmbeddedPointerCompareAndReplace(string root)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir=Path.Combine(root,"pointer-compare-and-replace"); Directory.CreateDirectory(dir);
        string current=Path.Combine(dir,"current.manifest"), staged=Path.Combine(dir,"staged.manifest"), backup=current+".bak";
        byte[] old={1}, foreign={2}, proposed={3}, oldBackup={4};
        File.WriteAllBytes(current,old); File.WriteAllBytes(staged,proposed); File.WriteAllBytes(backup,oldBackup);
        byte[] ReadShared()
        {
            using var stream=new FileStream(current,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var buffer=new MemoryStream(); stream.CopyTo(buffer); return buffer.ToArray();
        }
        using var writer=new FileStream(current,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);
        int checks=0;
        bool Unchanged()
        {
            bool same=ReadShared().SequenceEqual(old);
            if(++checks==2)
            {
                // The second comparison has already read the old bytes: serialize the race
                // instead of hoping a Thread.Sleep lands between the comparison and rename.
                writer.Write(foreign,0,foreign.Length); writer.Flush(true); writer.Dispose();
            }
            return same;
        }
        bool denied=false;
        try { AtomicSaveFile.CommitUnchanged(staged,current,false,true,Unchanged); }
        catch(IOException) { denied=true; }
        Assert(checks>=2 && denied && File.ReadAllBytes(current).SequenceEqual(foreign) &&
            File.ReadAllBytes(staged).SequenceEqual(proposed) && File.ReadAllBytes(backup).SequenceEqual(oldBackup),
            "a writer that completes between the previous comparison and the next replace cannot be overwritten");

        // The real Windows Replace API must work while the read lease denies new writable
        // opens. Verify the usual current+backup result too, not only the refusal path.
        bool deniedWriter=false;
        AtomicSaveFile.CommitUnchanged(staged,current,false,true,()=>
        {
            bool same=ReadShared().SequenceEqual(foreign);
            try
            {
                using var competing=new FileStream(current,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);
            }
            catch(IOException) { deniedWriter=true; }
            return same;
        });
        Assert(deniedWriter && File.ReadAllBytes(current).SequenceEqual(proposed) &&
            File.ReadAllBytes(backup).SequenceEqual(foreign) && !File.Exists(staged),
            "comparison denies write access until the actual replacement and retains the former primary");
    }

    private static void TestEmbeddedStopAfterBackupOpenChanged(string root)
    {
        string world = BackupOpenFixture(root, "stop-after-backup-changed", out var cfg, out _);
        using var host = new WorldServerHost(world, new MainMenuExitTransport(), cfg);
        host.EmbeddedOwnerPlayerId = Guid.NewGuid();
        host.OnPeerConnected(1, "changed pointer fixture");
        File.WriteAllText(Path.Combine(world, "current.manifest"), "changed by something else");
        Assert(host.TryPrepareMenuStop() && !host.TrySaveAndDrainEmbeddedForMenu(null, out _) &&
            host.RequiresStorageRecovery, "a pointer that changed after open is still an uncertain cut");
    }
}
