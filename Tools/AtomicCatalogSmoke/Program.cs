using System;
using System.IO;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;

internal static class Program
{
    private static int Main()
    {
        int ok = 0, failed = 0;
        string root = Path.Combine(Path.GetTempPath(), "sailwind-atomic-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AtomicCatalogCases.Run((name, body) =>
            {
                try { body(); ++ok; Console.WriteLine("PASS " + name); }
                catch (Exception ex) { ++failed; Console.Error.WriteLine("FAIL " + name + ": " + ex); }
            }, root);
            var baseline = new AtomicCatalogRegistryV1("1.0.4", 1, new AtomicProviderDependency("vanilla", 1));
            baseline.ForProvider("vanilla", AtomicCatalogCases.FixturePin).Submit(new AtomicProviderPack("vanilla", 1, "1.0.4"));
            Console.WriteLine("ACM1 empty vanilla selection: " + baseline.Freeze().Pin);
            Console.WriteLine("Passed: " + ok + ", Failed: " + failed + ", Skipped: 0");
            return failed == 0 ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }
}
