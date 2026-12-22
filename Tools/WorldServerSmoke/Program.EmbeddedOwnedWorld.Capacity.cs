using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void M5OwnedNewCapacityRace(string root)
    {
        string worlds = Path.Combine(root, "first", "owned");
        string key = M4LocalOwner(root, out _);
        string missingKey = Path.Combine(root, "missing-profile.key");
        Assert(EmbeddedOwnedWorld.ListSummaries(worlds, missingKey).Length == 0 &&
            !File.Exists(missingKey) && !Directory.Exists(worlds), "Browsing cannot create a first profile or root.");
        var first = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var genesis = M4PrepareOwned(first);
        Assert(!Directory.Exists(worlds), "Selecting and preparing first New leave the root absent.");
        bool interposed = false;
        first.AfterNewDirectoryPublishedForTest = () =>
        {
            interposed = true;
            void RequireStillPinned(string directory)
            {
                try { Directory.Move(directory, directory + "-other"); }
                catch (IOException) { return; }
                throw new Exception("A published Owned directory could be renamed before world.lock: " + directory);
            }
            RequireStillPinned(worlds);
            RequireStillPinned(first.WorldDirectory);
            // Another delivery or program may still rename its own entries here.
            foreach (string parent in new[] { worlds, Path.GetDirectoryName(worlds) })
            {
                string from = Path.Combine(parent, "sibling-payload"), to = Path.Combine(parent, "sibling-published");
                Directory.CreateDirectory(from);
                Directory.Move(from, to);
                Directory.Delete(to);
            }
            using var independentRoot = new FileStream(Path.Combine(worlds, ".owned-delivery-capacity.lease"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        };
        using (var seeded = genesis.Open(new NullTransport()))
            Assert(interposed && seeded.TryFinalizeShutdown(out _), "First confirmed New retains the exact directories until world.lock.");
        // An open with DELETE access would conflict with either leaked no-delete
        // pin. Probe that capability without moving a genuine saved world twice.
        using (WindowsRegularReadHandle.OpenDirectoryForSiblingPublication(first.WorldDirectory)) { }
        using (WindowsRegularReadHandle.OpenDirectoryForSiblingPublication(worlds)) { }
        for (int i = 1; i < 255; ++i) Directory.CreateDirectory(Path.Combine(worlds, Guid.NewGuid().ToString("N")));
        var choices = new[] { EmbeddedOwnedWorld.SelectNew(worlds, key), EmbeddedOwnedWorld.SelectNew(worlds, key) };
        var starts = choices.Select(M4PrepareOwned).ToArray();
        using var barrier = new Barrier(2);
        Task<bool> Open(int i) => Task.Run(() =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Timed out synchronizing two confirmed New actions.");
            try
            {
                using var server = starts[i].Open(new NullTransport());
                Assert(server.TryFinalizeShutdown(out _), "Winning New must finish normally.");
                return true;
            }
            catch (Exception ex) when ((ex is InvalidDataException || ex is IOException) &&
                (ex.Message.Contains("world list is full") || ex.Message.Contains("reserved"))) { return false; }
        });
        var a = Open(0); var b = Open(1);
        Task.WaitAll(a, b);
        int VisibleWorlds() => Directory.EnumerateDirectories(worlds).Count(path =>
            Guid.TryParseExact(Path.GetFileName(path), "N", out var id) && id != Guid.Empty);
        Assert(a.Result != b.Result && VisibleWorlds() == 256 &&
            !Directory.Exists(choices[a.Result ? 1 : 0].WorldDirectory), "Exactly one New may publish the last Owned UUID: " + a.Result + "/" + b.Result + "; visible=" +
            VisibleWorlds());
        var rejected = EmbeddedOwnedWorld.SelectNew(worlds, key);
        M4OwnedRefuses(() => { using var bad = M4PrepareOwned(rejected).Open(new NullTransport()); }, "world list is full");
        Assert(!Directory.Exists(rejected.WorldDirectory) && !Directory.EnumerateFiles(worlds, "*.lease").Any() &&
            !Directory.EnumerateFiles(worlds, OwnedWorldPublication.ClaimPrefix + "*").Any(),
            "A full root leaves no UUID, root lock or reservation for the loser.");
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, Guid.Parse(first.WorldId), key);
        using var resumed = M4PrepareOwned(selected).Open(new NullTransport());
        Assert(resumed.Database.WorldId == first.WorldId && resumed.TryFinalizeShutdown(out _),
            "Continue reopens the prior world at capacity without requesting another slot.");
    }

    // The second New runs exactly between the first one's count and its directory.
    private static void M5OwnedNewOverlap(string root)
    {
        string worlds = Path.Combine(root, "overlap", "owned");
        string key = M4LocalOwner(root, out _);
        Directory.CreateDirectory(worlds);
        for (int i = 0; i < 255; ++i) Directory.CreateDirectory(Path.Combine(worlds, Guid.NewGuid().ToString("N")));
        var winner = EmbeddedOwnedWorld.SelectNew(worlds, key); var loser = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var winnerStart = M4PrepareOwned(winner); var loserStart = M4PrepareOwned(loser);
        bool refused = false;
        OwnedWorldPublication.BeforeNewIsCreatedForTest = () =>
        {
            OwnedWorldPublication.BeforeNewIsCreatedForTest = null;
            try { using var bad = loserStart.Open(new NullTransport()); }
            catch (IOException ex) when (ex.Message.Contains("reserved")) { refused = true; }
        };
        try
        {
            using var server = winnerStart.Open(new NullTransport());
            Assert(refused && server.TryFinalizeShutdown(out _), "The New that counted first publishes.");
        }
        finally { OwnedWorldPublication.BeforeNewIsCreatedForTest = null; }
        M4OwnedRefuses(() => { using var bad = M4PrepareOwned(loser).Open(new NullTransport()); }, "world list is full");
        Assert(Directory.Exists(winner.WorldDirectory) && !Directory.Exists(loser.WorldDirectory), "One New took the last slot.");
    }

    private static void M5OwnedLeasesSurviveLeftovers(string root)
    {
        string worlds = Path.Combine(root, "leftover", "owned");
        string key = M4LocalOwner(root, out _);
        Directory.CreateDirectory(worlds);
        for (int i = 0; i < 254; ++i) Directory.CreateDirectory(Path.Combine(worlds, Guid.NewGuid().ToString("N")));
        // A power loss or a restored profile leaves the names, never the handles.
        var interrupted = Guid.NewGuid();
        File.WriteAllBytes(Path.Combine(worlds, ".owned-delivery-capacity.lease"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(worlds, OwnedWorldPublication.ClaimPrefix + interrupted.ToString("N")), Array.Empty<byte>());
        using (var held = OwnedWorldPublication.Reserve(worlds, Guid.NewGuid()))
            M4OwnedRefuses(() => { using var extra = StartNew(); extra.TryFinalizeShutdown(out _); using var over = StartNew(); }, "world list is full");
        using (OwnedWorldPublication.Reserve(worlds, interrupted)) { }
        Assert(!Directory.EnumerateFiles(worlds).Any(), "A leftover claim or lock is taken over and removed.");
        string foreign = Path.Combine(worlds, ".owned-delivery-capacity.lease");
        File.WriteAllText(foreign, "not a lease");
        M4OwnedRefuses(() => { using var bad = StartNew(); }, "unrelated file");
        Assert(File.ReadAllText(foreign) == "not a lease", "A file with content is never taken over.");
        File.Delete(foreign);
        File.WriteAllBytes(foreign, Array.Empty<byte>());
        File.SetAttributes(foreign, FileAttributes.ReadOnly);
        try
        {
            using (StoppedWorldPackDeliveryArea.LockOwnedCapacity(worlds)) { }
            throw new Exception("A protected lock file cannot be taken over.");
        }
        catch (IOException ex) { Assert(ex.Message.Contains(foreign) && !ex.Message.Contains("reserved"), "The refusal names the file, not another delivery."); }
        File.SetAttributes(foreign, FileAttributes.Normal);
        File.Delete(foreign);

        // Its previous holder is just releasing the exact destination: Windows answers "access denied" for a moment.
        string sibling = Path.Combine(worlds, "sibling-" + Guid.NewGuid().ToString("N")), exact;
        using (var held = StoppedWorldPackDeliveryArea.ReserveExactSibling(worlds, sibling))
        {
            exact = held.Name;
            try { using (StoppedWorldPackDeliveryArea.ReserveExactSibling(worlds, sibling)) { } throw new Exception("A held destination cannot be reserved twice."); }
            catch (IOException ex) { Assert(ex.Message.Contains("already reserved"), "A held destination is reported as reserved."); }
        }
        File.WriteAllBytes(exact, Array.Empty<byte>());
        File.SetAttributes(exact, FileAttributes.ReadOnly);
        var releasing = System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(20); File.SetAttributes(exact, FileAttributes.Normal); });
        using (StoppedWorldPackDeliveryArea.ReserveExactSibling(worlds, sibling)) { }
        releasing.Wait();
        Assert(!File.Exists(exact), "The destination lease leaves no file behind.");

        // Release and election overlap: a lease in deletion must read as contention.
        int locks = 0;
        var until = System.Diagnostics.Stopwatch.StartNew();
        Task.WaitAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (until.ElapsedMilliseconds < 1500)
                using (StoppedWorldPackDeliveryArea.LockOwnedCapacity(worlds, finishingClaim: true)) Interlocked.Increment(ref locks);
        })).ToArray());
        Assert(locks > 100, "Contending producers keep making progress.");

        WorldServerHost StartNew() => M4PrepareOwned(EmbeddedOwnedWorld.SelectNew(worlds, key)).Open(new NullTransport());
    }

    private static void M5OwnedNewWithBusyParent(string root)
    {
        string worlds = Path.Combine(root, "busy", "owned");
        string key = M4LocalOwner(root, out _);
        Directory.CreateDirectory(worlds);
        using (WindowsRegularReadHandle.OpenDirectoryForSiblingPublication(Path.GetDirectoryName(worlds)))
        using (var server = M4PrepareOwned(EmbeddedOwnedWorld.SelectNew(worlds, key)).Open(new NullTransport()))
            Assert(server.TryFinalizeShutdown(out _), "A parent that cannot be pinned does not refuse an ordinary New.");
    }

    // Durable World Pack activation is only verified on local NTFS. An ordinary New
    // makes no such promise and must keep working on other volumes, with the same
    // capacity election and no adoption of an occupied UUID.
    private static void M5OwnedNewWithoutDirectoryPins(string root)
    {
        string worlds = Path.Combine(root, "other", "owned");
        string key = M4LocalOwner(root, out _);
        EmbeddedOwnedWorld Select()
        {
            var selected = EmbeddedOwnedWorld.SelectNew(worlds, key);
            selected.PinsNewDirectoryForTest = false;
            return selected;
        }
        var first = Select();
        using (var server = M4PrepareOwned(first).Open(new NullTransport()))
            Assert(server.TryFinalizeShutdown(out _), "New works without the NTFS-only directory pins.");
        var occupied = Select();
        var launch = M4PrepareOwned(occupied);
        Directory.CreateDirectory(occupied.WorldDirectory);
        M4OwnedRefuses(() => { using var bad = launch.Open(new NullTransport()); }, "no longer an empty Embedded directory");
        Assert(Directory.GetFileSystemEntries(occupied.WorldDirectory).Length == 0, "A competing UUID stays untouched.");
        for (int i = 2; i < 256; ++i) Directory.CreateDirectory(Path.Combine(worlds, Guid.NewGuid().ToString("N")));
        var rejected = Select();
        M4OwnedRefuses(() => { using var bad = M4PrepareOwned(rejected).Open(new NullTransport()); }, "world list is full");
        var names = Directory.GetFileSystemEntries(worlds).Select(Path.GetFileName).ToArray();
        Assert(!Directory.Exists(rejected.WorldDirectory) && names.Count(x => Guid.TryParseExact(x, "N", out _)) == 256 &&
            !names.Any(x => x.StartsWith(".", StringComparison.Ordinal)), "A full root leaves no scratch, claim or lock.");
        using var resumed = M4PrepareOwned(EmbeddedOwnedWorld.SelectCurrent(worlds, Guid.Parse(first.WorldId), key)).Open(new NullTransport());
        Assert(resumed.TryFinalizeShutdown(out _), "Continue is unchanged.");
    }
}
