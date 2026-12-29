using System;
using System.IO;
using SailwindCoop.Sync;

internal static class VirtualCrewProfileFileTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    internal static void Run(Action<string, Action> test)
    {
        VirtualCrew043NativeTests.Run(test);
        test("Virtual Crew profile starts empty only when no file exists", () => InFolder(path =>
            Assert(Read(path, out string value, out bool recovered) == VirtualCrewProfileFile.ReadResult.Missing &&
                value == null && !recovered, "a new player has no profile yet")));

        test("Virtual Crew profile that is briefly locked is retried and not reported as empty", () => InFolder(path =>
        {
            VirtualCrewProfileFile.Write(path, "crew-1", preserveBackup: false);
            VirtualCrewProfileFile.Write(path, "crew-2", preserveBackup: false);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(Read(path, out string value, out _) == VirtualCrewProfileFile.ReadResult.Retry && value == null,
                    "a locked file must ask for a retry, not fall back to an older day");
            Assert(Read(path, out string current, out _) == VirtualCrewProfileFile.ReadResult.Loaded && current == "crew-2",
                "the retry reads the untouched profile");
        }));

        test("Virtual Crew profile with damaged content falls back to its backup and keeps it", () => InFolder(path =>
        {
            VirtualCrewProfileFile.Write(path, "crew-1", preserveBackup: false);
            VirtualCrewProfileFile.Write(path, "crew-2", preserveBackup: false);
            File.WriteAllText(path, "");
            Assert(Read(path, out string value, out bool recovered) == VirtualCrewProfileFile.ReadResult.Loaded &&
                value == "crew-1" && recovered, "an empty file is damage, so the backup is used");
            VirtualCrewProfileFile.Write(path, "crew-3", preserveBackup: recovered);
            Assert(File.ReadAllText(path) == "crew-3" && File.ReadAllText(path + ".bak") == "crew-1",
                "the damaged bytes must not replace the good backup");
        }));

        test("Virtual Crew profile damaged in both copies is set aside, not erased", () => InFolder(path =>
        {
            File.WriteAllText(path, "broken-a");
            File.WriteAllText(path + ".bak", "broken-b");
            Assert(Read(path, out _, out _) == VirtualCrewProfileFile.ReadResult.Damaged, "neither copy parses");
            VirtualCrewProfileFile.SetAside(path);
            Assert(!File.Exists(path) && !File.Exists(path + ".bak") &&
                Directory.GetFiles(Path.GetDirectoryName(path), "*.damaged-*").Length == 2,
                "both copies stay on disk under another name");
        }));
    }

    private static VirtualCrewProfileFile.ReadResult Read(string path, out string value, out bool recovered) =>
        VirtualCrewProfileFile.Read(path, text => text.StartsWith("crew-", StringComparison.Ordinal)
            ? text : throw new InvalidDataException("not a profile"), out value, out recovered, out _);

    private static void InFolder(Action<string> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "sw-vcrew-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try { check(Path.Combine(folder, "coop-vcrew.json")); }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
