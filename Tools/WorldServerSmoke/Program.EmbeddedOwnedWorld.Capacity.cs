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
