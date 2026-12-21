using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void M4OwnedPrimaryConfig(string root)
    {
        string worlds = Path.Combine(root, "primary-config-worlds");
        string key = M4LocalOwner(root, out _);
        Guid id;
        ulong epoch;
        using (var seed = M4SeedOwnedWorld(worlds, key, out id))
        {
            epoch = seed.Database.WorldEpoch;
            Assert(seed.TryFinalizeShutdown(out _), "Managed config fixture stopped.");
        }
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        string directory = selected.WorldDirectory;
        string configPath = Path.Combine(directory, "server.config.json");
        string backupPath = configPath + ".bak";
        byte[] original = File.ReadAllBytes(configPath);
        var alternate = ServerConfig.FromJson(Encoding.UTF8.GetString(original));
        alternate.AdminIds.Add(Guid.NewGuid().ToString("D"));
        alternate.WhitelistIds.Add(Guid.NewGuid().ToString("D"));
        alternate.Passcode = "synthetic-other-access";
        File.WriteAllText(backupPath, alternate.ToJson());

        var missing = M4PrepareOwned(selected);
        Assert(missing.Config.AdminIds.Count == 0 && missing.Config.WhitelistIds.Count == 0 &&
            string.IsNullOrEmpty(missing.Config.Passcode), "A stale backup cannot affect a healthy primary.");
        File.Delete(configPath);
        // Keep the old shell's recovery semantics, but only inspect the prepared plan.
        var legacy = PlayableWorldStartup.PrepareEmbedded(directory, PlayableWorldSelection.Continue(selected.WorldId, epoch, selected.Generation));
        Assert(legacy.Config.AdminIds.Count == 1 && legacy.Config.WhitelistIds.Count == 1 &&
            legacy.Config.WorldId == selected.WorldId, "A genuine same-UUID backup is accepted by the existing unowned recovery path.");
        var before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => M4PrepareOwned(selected), "valid primary server configuration");
        M4OwnedRefuses(() => { using var invalid = missing.Open(new NullTransport()); }, "valid primary server configuration");
        Assert(M4SameFiles(directory, before), "A missing primary can't switch access policy or publish anything.");

        File.WriteAllBytes(configPath, original);
        var broken = M4PrepareOwned(selected);
        File.Copy(configPath, backupPath, overwrite: true); // Even a byte-identical valid backup is not primary.
        File.WriteAllText(configPath, "{ malformed");
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => M4PrepareOwned(selected), "valid primary server configuration");
        M4OwnedRefuses(() => { using var invalid = broken.Open(new NullTransport()); }, "valid primary server configuration");
        Assert(M4SameFiles(directory, before), "A damaged primary leaves the actual primary, backup, lock and WAL untouched.");

        File.WriteAllBytes(configPath, original);
        var equivalent = M4PrepareOwned(selected);
        File.WriteAllText(configPath, Encoding.UTF8.GetString(original), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = equivalent.Open(new NullTransport()); }, "configuration changed");
        Assert(M4SameFiles(directory, before), "A re-encoded but semantically equal config is still a different primary selection.");

        File.WriteAllBytes(configPath, original);
        var changed = M4PrepareOwned(selected);
        // Verify the exact re-read happens under the same world writer lock,
        // not inside only the no-write preparation step.
        var revalidate = changed.Config.RevalidateStartupConfig;
        changed.Config.RevalidateStartupConfig = () =>
        {
            try
            {
                using var second = CheckpointWriter.OpenExistingStoppedWorld(directory);
                throw new Exception("Primary config revalidation ran without the world lock.");
            }
            catch (IOException) { }
            revalidate();
        };
        File.WriteAllText(configPath, alternate.ToJson());
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = changed.Open(new NullTransport()); }, "configuration changed");
        Assert(M4SameFiles(directory, before), "A same-world ACL change requires an explicit new startup selection.");
    }

    private static void M4OwnedWalPaths(string root)
    {
        string worlds = Path.Combine(root, "wal-layout-worlds");
        string key = M4LocalOwner(root, out _);
        Guid id;
        using (var seed = M4SeedOwnedWorld(worlds, key, out id))
        {
            Assert(seed.Wal.LastOperationId == 0 && seed.TryFinalizeShutdown(out _),
                "WAL fixtures only remove empty journals with no uncheckpointed effects.");
        }
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        string directory = selected.WorldDirectory;
        string operations = Path.Combine(directory, "operations");
        string current = WalJournal.SegmentPath(directory, 1);
        Assert(new FileInfo(current).Length == 0 && Directory.GetFileSystemEntries(operations).Length == 1,
            "The synthetic ledger owns exactly one empty segment.");

        string disguised = WalJournal.SegmentPath(directory, 2);
        Directory.CreateDirectory(disguised);
        var before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = M4PrepareOwned(selected).Open(new NullTransport()); }, "segment must be a regular file");
        Assert(Directory.Exists(disguised) && M4SameFiles(directory, before),
            "An unexpected directory named as a segment cannot open or change the journal.");
        Directory.Delete(disguised);

        string detached = Path.Combine(root, "synthetic-detached-wal");
        Directory.CreateDirectory(detached);
        string detachedSegment = Path.Combine(detached, "000001.journal");
        byte[] partial = { (byte)(WalJournal.Magic & 0xff), (byte)((WalJournal.Magic >> 8) & 0xff) };
        File.WriteAllBytes(detachedSegment, partial); // Would be truncated if an unrelated path were followed.
        if (M4TryFixtureLink(() => File.CreateSymbolicLink(disguised, detachedSegment), "file"))
        {
            try
            {
                before = M4FileSnapshot(directory);
                M4OwnedRefuses(() => { using var invalid = M4PrepareOwned(selected).Open(new NullTransport()); }, "segment must be a regular file");
                Assert(M4SameFiles(directory, before) && File.ReadAllBytes(detachedSegment).SequenceEqual(partial),
                    "A linked journal must not be read for replay or truncated.");
            }
            finally { File.Delete(disguised); }
        }

        File.Delete(current);
        Directory.Delete(operations);
        if (M4TryFixtureLink(() => Directory.CreateSymbolicLink(operations, detached), "directory"))
        {
            try
            {
                before = M4FileSnapshot(directory);
                M4OwnedRefuses(() => { using var invalid = M4PrepareOwned(selected).Open(new NullTransport()); }, "directory must be a regular directory");
                Assert(M4SameFiles(directory, before) && File.ReadAllBytes(detachedSegment).SequenceEqual(partial),
                    "A linked operations directory is never a WAL repair target.");
            }
            finally { Directory.Delete(operations); }
        }

        File.WriteAllText(operations, "synthetic file in place of operations directory");
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = M4PrepareOwned(selected).Open(new NullTransport()); }, "directory must be a regular directory");
        Assert(M4SameFiles(directory, before), "A non-directory operations path is rejected before marker or journal writes.");
        File.Delete(operations);

        // Absence is allowed if the committed checkpoint needs no replay.
        using (var clean = M4PrepareOwned(selected).Open(new NullTransport()))
        {
            Assert(File.Exists(current) && clean.Wal.LastOperationId == 0, "A missing journal can be recreated normally.");
            Assert(clean.TryFinalizeShutdown(out _), "Stop after safe recreation.");
        }
        selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        using (var segment = new FileStream(current, FileMode.Append, FileAccess.Write)) segment.Write(partial);
        using var repaired = M4PrepareOwned(selected).Open(new NullTransport());
        Assert(repaired.Wal.TruncatedTailBytes == partial.Length && new FileInfo(current).Length == 0 &&
            repaired.Wal.LastOperationId == 0,
            "A torn tail in an ordinary segment still goes through normal recovery.");
    }

    private static void M4OwnedWalNames(string root)
    {
        string worlds = Path.Combine(root, "wal-names-worlds");
        string key = M4LocalOwner(root, out _);
        Guid id;
        using (var seed = M4SeedOwnedWorld(worlds, key, out id))
            Assert(seed.Wal.LastOperationId == 0 && seed.TryFinalizeShutdown(out _), "Managed WAL fixture stopped.");
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        string directory = selected.WorldDirectory;
        string canonical = WalJournal.SegmentPath(directory, 1);
        string operations = Path.GetDirectoryName(canonical);
        string alias = Path.Combine(operations, "1.journal");
        File.Move(canonical, alias);
        using (var ordinaryScanner = new WalJournal(directory))
        {
            var scan = ordinaryScanner.ScanForStartup(0);
            Assert(scan.LastSegment == 1 && scan.LastPath == alias &&
                !File.Exists(WalJournal.SegmentPath(directory, scan.LastSegment)),
                "The old reader accepts the alias, but the writer would use a second name for the same index.");
        }

        var before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = M4PrepareOwned(selected).Open(new NullTransport()); }, "noncanonical number");
        Assert(M4SameFiles(directory, before) && !File.Exists(canonical),
            "Owned Continue must reject the alias before it creates another segment or writes any marker.");
        File.Move(alias, canonical);
        string note = Path.Combine(operations, "note.journal");
        string unrelated = Path.Combine(operations, "1.notes");
        File.WriteAllText(note, "Not a numeric journal.");
        File.WriteAllText(unrelated, "Not a journal.");
        using var valid = M4PrepareOwned(selected).Open(new NullTransport());
        Assert(valid.Wal.LastOperationId == 0 && File.ReadAllText(note) == "Not a numeric journal." &&
            File.ReadAllText(unrelated) == "Not a journal.", "Unrelated files do not become journals or prevent normal startup.");
    }

    private static bool M4TryFixtureLink(Action create, string kind)
    {
        try { create(); return true; }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)
        {
            Console.WriteLine("INFO M4 " + kind + " symlink fixture unavailable without OS privileges; regular-path and recovery cases still run.");
            return false;
        }
    }
}
