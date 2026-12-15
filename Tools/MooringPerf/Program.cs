using System.Diagnostics;
using System.Globalization;
using SailwindCoop.Sync;
using UnityEngine;
using Scene = UnityEngine.Object;

static class Program
{
    static int sink;
    static void Check(bool success, string error)
    {
        if (!success) throw new InvalidOperationException(error);
    }

    static GPButtonDockMooring Before(SpringJoint spring)
    {
        // Original CaptureBoatMoorings fallback: fresh scene lookup followed by first match.
        var docks = Scene.FindObjectsOfType<GPButtonDockMooring>();
        for (int i = 0; i < docks.Length; i++)
            if (docks[i] != null && docks[i].spring == spring) return docks[i];
        return null;
    }

    static void ExerciseCorrectness()
    {
        var spring = new SpringJoint();
        var first = new GPButtonDockMooring { spring = spring, Index = 1 };
        var duplicate = new GPButtonDockMooring { spring = spring, Index = 2 };
        Scene.Docks = new[] { null, first, new GPButtonDockMooring(), duplicate };
        Scene.Queries = 0;
        var lookup = new DockSpringLookup();
        Check(lookup.Find(null) == null && Scene.Queries == 0, "Null key must not scan");
        for (int i = 0; i < 12; i++)
        {
            Check(lookup.Find(spring) == first, "First duplicate did not win");
            Check(lookup.Find(new SpringJoint()) == null, "Unknown spring matched");
        }
        Check(Scene.Queries == 1, "Only one scene scan per capture");
        first.gameObject.activeInHierarchy = false;
        Check(lookup.Find(spring) == duplicate, "Disabled cached dock masked live duplicate");
        var rebound = new SpringJoint();
        duplicate.spring = rebound;
        Check(lookup.Find(spring) == null, "Rebound cached dock retained old spring");
        Check(lookup.Find(rebound) == duplicate, "Snapshot failed to find rebound spring");
        Check(Scene.Queries == 1, "Fallback repeated scene scan");
        first.spring = new SpringJoint();
        duplicate.spring = spring;
        Check(new DockSpringLookup().Find(spring) == duplicate, "Next capture has stale spring binding");
        Scene.Docks = Array.Empty<GPButtonDockMooring>();
        Check(new DockSpringLookup().Find(spring) == null, "Next capture includes removed dock");
        Console.WriteLine("OK: first-match, missing keys, no idle scan, one scan per capture and fresh bindings afterward.");
    }

    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        bool before = args.Contains("--baseline");
        int samples = args.Contains("--quick") ? 1 : 9;
        Console.WriteLine($"MooringPerf .NET {Environment.Version} {Environment.OSVersion} baseline={before} trials={samples}");
        ExerciseCorrectness();
        foreach (int d in new[] { 128, 512, 1024 })
        {
            Scene.Docks = Enumerable.Range(0, d).Select(i =>
                new GPButtonDockMooring { spring = new SpringJoint(), Index = i+1 }).ToArray();
            foreach (int fallbacks in new[] { 1, 4, 12, 32 })
            {
                var wanted = Enumerable.Range(0, fallbacks).Select(i =>
                    (i + 1) % 7 == 0 ? new SpringJoint() : Scene.Docks[(i * 73 + d/3) % d].spring).ToArray();
                int expected = wanted.Sum(spring => Before(spring)?.Index ?? 0);
                int iterations = samples == 1 ? 3 : 600;
                void Once()
                {
                    if (before)
                    {
                        for (int i = 0; i < wanted.Length; i++)
                            sink += Before(wanted[i])?.Index ?? 0;
                    }
                    else
                    {
                        var lookup = new DockSpringLookup();
                        for (int i = 0; i < wanted.Length; i++)
                            sink += lookup.Find(wanted[i])?.Index ?? 0;
                    }
                }
                sink = 0;
                Once();
                Check(sink == expected, "Mooring identities changed");
                for (int i = 0; i < iterations; i++) Once();
                var ns = new double[samples];
                var bytes = new double[samples];
                Scene.Queries = 0;
                for (int trial = 0; trial < samples; trial++)
                {
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < iterations; i++) Once();
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    bytes[trial] = (GC.GetAllocatedBytesForCurrentThread() - allocated) / (double)iterations;
                    ns[trial] = elapsed * (1e9 / Stopwatch.Frequency) / iterations;
                }
                Array.Sort(ns); Array.Sort(bytes);
                long scans = Scene.Queries / (iterations * samples);
                Check(scans == (before ? fallbacks : 1), "Unexpected number of scans");
                Console.WriteLine($"docks={d} fallbacks={fallbacks} ns/capture(median)={ns[samples/2]:F2} B/capture(median)={bytes[samples/2]:F2} scans/capture={scans} ns/range={ns[0]:F2}..{ns[^1]:F2}");
            }
        }
    }
}
