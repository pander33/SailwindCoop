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
        using (var seeded = genesis.Open(new NullTransport()))
            Assert(seeded.TryFinalizeShutdown(out _), "First confirmed New produces an ordinary stopped world.");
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
}
