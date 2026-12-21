using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

internal static class Program
{
    static bool baseline;
    static bool quick;
    static int samples;
    static NetEntry sink;
    static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        baseline = args.Contains("--baseline");
        quick = args.Contains("--quick");
        samples = quick ? 1 : 9;
        Console.WriteLine($"ClientPerf .NET {Environment.Version} {Environment.OSVersion} baseline={baseline} trials={samples}");
        ValidateRegistration();
        // Simulate installed Awake hook without loading Unity. Real activeInHierarchy reads
        // are replaced with a counting property, not a Unity engine microbenchmark.
        typeof(ShipItemRegistry).GetProperty("Ready", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, true);
        int loaded = 0;
        var lights = new LightSync(new NetClock());
        foreach (int n in new[] { 100, 500, 1000 })
        {
            MeasureRegistration(n, false);
            MeasureRegistration(n, true);
            while (loaded < n) { ShipItemRegistry.Add(new ShipItem()); loaded++; }
            MeasureEmptyScene(lights, n);
        }
        var lamp = new ShipItemLight();
        ShipItemRegistry.Add(lamp);
        lights.Tick(0.01f);
        Check(lights.LightCount == 1, "New lamp should invalidate an empty count");
        lamp.gameObject.Active = false;
        lights.Tick(4f);
        Check(lights.LightCount == 0, "Inactive lamp should leave count");
        lamp.gameObject.Active = true;
        lights.Clear();
        lights.Tick(0f);
        Check(lights.LightCount == 1, "Clear should force the next count");
        Console.WriteLine("OK: registry identity, replacement, allocator, eviction and light lifecycle.");
    }

    static void ValidateRegistration()
    {
        var registry = new NetRegistry();
        object one = new string('x', 2), equalNotSame = new string('x', 2);
        var first = registry.RegisterFixed(72, NetObjKind.Item, 3, one);
        var same = registry.RegisterFixed(72, NetObjKind.Item, 3, one);
        Check(ReferenceEquals(same, first) != baseline, "Wrong fixed registration behavior");
        var replaced = registry.RegisterFixed(72, NetObjKind.Item, 3, equalNotSame);
        Check(!ReferenceEquals(replaced, same) && ReferenceEquals(replaced.Target, equalNotSame), "Different target");
        var moved = registry.RegisterFixed(72, NetObjKind.Item, 4, equalNotSame);
        Check(!ReferenceEquals(moved, replaced) && moved.OwnerNetId == 4 && replaced.OwnerNetId == 3, "Changed owner");
        Check(registry.AllocateId() == 2, "Fixed binding advanced allocator");
        registry.Register(72, NetObjKind.Item, 4, equalNotSame);
        Check(registry.AllocateId() == 73, "Dynamic registration skipped allocator");
        var boat = registry.RegisterFixed(72, NetObjKind.Boat, 4, equalNotSame);
        Check(boat.Kind == NetObjKind.Boat && registry.TryGet(72, out var actual) && actual == boat, "Changed kind");
        registry.Remove(72);
        Check(!registry.TryGet(72, out _), "Removed binding still visible");
        registry.RegisterFixed(77, NetObjKind.Player, 77);
        registry.Clear();
        Check(registry.PlayerCount == 0 && !registry.All.Any() && registry.AllocateId() == 2, "Clear/reset");
    }

    static void MeasureRegistration(int n, bool churn)
    {
        var registry = new NetRegistry();
        var a = new object[n];
        var b = new object[n];
        for (int i = 0; i < n; i++)
        {
            a[i] = new object();
            b[i] = churn && i % 10 == 0 ? new object() : a[i];
        }
        int passes = quick ? 20 : 1000000 / n;
        bool odd = false;
        void Run()
        {
            for (int pass = 0; pass < passes; pass++)
            {
                odd = !odd;
                var source = odd ? a : b;
                for (int i = 0; i < n; i++)
                    sink = registry.RegisterFixed((uint)(i + 2), NetObjKind.Item, 0, source[i]);
            }
        }
        Run();
        Check(sink.NetId == n + 1, "Bound the wrong item");
        Measure(churn ? "registry-10pct" : "registry-stable", n, passes, Run);
        for (int i = 0; i < n; i++)
            Check(registry.TryGet((uint)(i + 2), out var entry) && ReferenceEquals(entry.Target, (odd ? a : b)[i]), "Stale target");
    }

    static void MeasureEmptyScene(LightSync lights, int n)
    {
        const int frames = 3600;
        void Run()
        {
            lights.Clear();
            for (int i = 0; i < frames; i++) lights.Tick(1f / 60f);
        }
        Run();
        GameObject.ActiveQueries = 0;
        Measure("light-no-lamps", n, frames, Run);
        long scans = GameObject.ActiveQueries / (n * samples);
        Check(baseline ? scans == frames : scans == 15, "Result count expected at first tick + once per 4 seconds");
        Console.WriteLine($"light-no-lamps N={n} scans/3600-frames={scans}");
    }

    static void Measure(string name, int n, int units, Action run)
    {
        var ns = new double[samples];
        var bytes = new double[samples];
        var g0 = new int[samples];
        for (int i = 0; i < samples; i++)
        {
            int beforeGc = GC.CollectionCount(0);
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            run();
            long delta = Stopwatch.GetTimestamp() - start;
            bytes[i] = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)units;
            ns[i] = delta * (1e9 / Stopwatch.Frequency) / units;
            g0[i] = GC.CollectionCount(0) - beforeGc;
        }
        Array.Sort(ns); Array.Sort(bytes); Array.Sort(g0);
        Console.WriteLine($"{name} N={n} batch={units} ns/unit(median)={ns[samples / 2]:F2} B/unit(median)={bytes[samples / 2]:F2} gen0/batch(median)={g0[samples / 2]} ns/unit(range)={ns[0]:F2}..{ns[^1]:F2}");
    }
}
