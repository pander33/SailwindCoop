using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunHostedSlotBackupTests(string root)
    {
        Test("HostThisGame T04 copies the exact slot and names it by UTC time and digest", () =>
        {
            string cfg = NewBackupFixture(root), source = Path.Combine(cfg, "slot2.save");
            byte[] data = Enumerable.Range(0, 157013).Select(i => (byte)(i * 13)).ToArray();
            File.WriteAllBytes(source, data);
            File.WriteAllText(source + ".bak", "older backup");
            var before = DateTime.UtcNow.AddMilliseconds(-1);
            string backup = HostedSlotBackup.Create(cfg, 2, source);
            var after = DateTime.UtcNow;
            string name = Path.GetFileName(backup);
            Assert(Path.GetDirectoryName(backup) == Path.Combine(cfg, "SailwindCoop", "slot-backups"), "wrong directory");
            Assert(name.StartsWith("slot2-", StringComparison.Ordinal) &&
                name.EndsWith("-" + BackupDigest(data) + ".save", StringComparison.OrdinalIgnoreCase), "wrong backup name: " + name);
            DateTime stamp = DateTime.ParseExact(name.Substring(6, 19), "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            Assert(stamp >= before && stamp <= after && File.ReadAllBytes(backup).SequenceEqual(data), "wrong timestamp/bytes");
            Assert(File.ReadAllBytes(source).SequenceEqual(data) && File.ReadAllText(source + ".bak") == "older backup", "source or .bak changed");
        });
        Test("HostThisGame T04 concurrent backups never overwrite an occupied name", () =>
        {
            string cfg = NewBackupFixture(root), source = Path.Combine(cfg, "slot1.save");
            byte[] bytes = { 2, 0, 255, 17 };
            File.WriteAllBytes(source, bytes);
            var stamp = new DateTime(2026, 12, 24, 2, 3, 4, 567, DateTimeKind.Utc);
            string folder = Path.Combine(cfg, "SailwindCoop", "slot-backups");
            Directory.CreateDirectory(folder);
            string stem = Path.Combine(folder, "slot1-20261224-020304-567-" + BackupDigest(bytes));
            File.WriteAllText(stem + ".save", "do not replace");
            string[] results = new string[2];
            using (var start = new ManualResetEventSlim())
            {
                var tasks = Enumerable.Range(0, 2).Select(i => Task.Run(() =>
                {
                    start.Wait();
                    results[i] = HostedSlotBackup.CreateAt(cfg, 1, source, stamp);
                })).ToArray();
                start.Set();
                Task.WaitAll(tasks);
            }
            Assert(results.Distinct().Count() == 2 && results.Contains(stem + "-1.save") && results.Contains(stem + "-2.save"),
                "both publications need unique numeric suffixes");
            Assert(results.All(path => File.ReadAllBytes(path).SequenceEqual(bytes)) &&
                File.ReadAllText(stem + ".save") == "do not replace" && Directory.GetFiles(folder).Length == 3, "overwritten or partial backup");
        });
        Test("HostThisGame T04 prune keeps the newest five exact regular files of this slot", () =>
        {
            string cfg = NewBackupFixture(root), folder = Path.Combine(cfg, "SailwindCoop", "slot-backups");
            Directory.CreateDirectory(folder);
            string[] owned = { "slot1-20261223-000000-000-1234abcd.save", "slot1-20261224-000000-000-1234abcd.save",
                "slot1-20261224-000000-000-1234abcd-1.save", "slot1-20261224-000000-000-1234abcd-2.save",
                "slot1-20261224-000000-000-1234abcd-3.save", "slot1-20261224-000000-000-1234abcd-10.save" };
            string[] foreign = { "notes.txt", "slot2-20200101-000000-000-1234abcd.save", "slot1-20261301-000000-000-1234abcd.save",
                "slot1-20200101-000000-000-1234abcd.save.tmp", "slot1-20200101-000000-000-1234abcd-01.save" };
            foreach (string file in owned.Concat(foreign)) File.WriteAllText(Path.Combine(folder, file), file);
            string subdir = Path.Combine(folder, "slot1-20200101-000000-000-1234abcd.save");
            Directory.CreateDirectory(subdir);
            File.WriteAllText(Path.Combine(subdir, "keep"), "keep");
            HostedSlotBackup.Prune(cfg, 1, Path.Combine(folder, owned[5]));
            Assert(HostedSlotBackup.Keep == 5 && !File.Exists(Path.Combine(folder, owned[0])) &&
                owned.Skip(1).Concat(foreign).All(n => File.ReadAllText(Path.Combine(folder, n)) == n) &&
                File.Exists(Path.Combine(subdir, "keep")), "prune touched the wrong entries");
        });
        Test("HostThisGame T04 keeps the actual backup when different saves share one timestamp", () =>
        {
            string cfg = NewBackupFixture(root), source = Path.Combine(cfg, "slot1.save");
            var stamp = new DateTime(2026, 12, 24, 2, 3, 4, 567, DateTimeKind.Utc);
            var contents = Enumerable.Range(0, HostedSlotBackup.Keep + 1).Select(i => new byte[] { (byte)i })
                .OrderBy(b => BackupDigest(b), StringComparer.OrdinalIgnoreCase).ToArray();
            var paths = contents.Select(b =>
            {
                File.WriteAllBytes(source, b);
                return HostedSlotBackup.CreateAt(cfg, 1, source, stamp);
            }).ToArray();
            // The final publication sorts last by digest and would otherwise be evicted in a tie.
            HostedSlotBackup.Prune(cfg, 1, paths.Last());
            Assert(Directory.GetFiles(Path.GetDirectoryName(paths[0])).Length == HostedSlotBackup.Keep &&
                !File.Exists(paths[paths.Length - 2]) && File.ReadAllBytes(paths.Last()).SequenceEqual(contents.Last()) &&
                paths.Take(4).Select((p, i) => File.ReadAllBytes(p).SequenceEqual(contents[i])).All(b => b),
                "equal timestamps must not replace the exact current recovery point");
        });
        Test("HostThisGame T04 prune tolerates a locked old backup and can retry later", () =>
        {
            string cfg = NewBackupFixture(root), source = Path.Combine(cfg, "source.save");
            File.WriteAllBytes(source, new byte[] { 1, 2 });
            var first = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var files = Enumerable.Range(0, 7).Select(i => HostedSlotBackup.CreateAt(cfg, 1, source, first.AddDays(i))).ToArray();
            HostedSlotBackup.Prune(cfg, 1, Path.Combine(cfg, "missing.save"));
            Assert(files.All(File.Exists), "a missing current backup must not rotate earlier recovery points");
            using (File.OpenRead(files[0]))
            {
                HostedSlotBackup.Prune(cfg, 1, files[6]);
                Assert(File.Exists(files[0]) && !File.Exists(files[1]) && files.Skip(2).All(File.Exists),
                    "prune failure should not stop other eligible removals or replace the newest five");
            }
            HostedSlotBackup.Prune(cfg, 1, files[6]);
            Assert(!File.Exists(files[0]) && files.Skip(2).All(File.Exists), "prune did not recover");
        });
        Test("HostThisGame T04 missing and locked sources leave no partial file", () =>
        {
            string cfg = NewBackupFixture(root), src = Path.Combine(cfg, "missing.save");
            ExpectBackupIoFailure(() => HostedSlotBackup.Create(cfg, 3, src));
            File.WriteAllBytes(src, new byte[] { 17 });
            using (File.Open(src, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                ExpectBackupIoFailure(() => HostedSlotBackup.Create(cfg, 3, src));
            string folder = Path.Combine(cfg, "SailwindCoop", "slot-backups");
            Assert(!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any(), "partial backup left behind");
        });
        Test("HostThisGame T04 unwritable destination leaves slot unchanged", () =>
        {
            string cfg = NewBackupFixture(root), src = Path.Combine(cfg, "source.save");
            File.WriteAllText(src, "untouched");
            string folder = Path.Combine(cfg, "SailwindCoop", "slot-backups");
            Directory.CreateDirectory(folder);
            var security = Directory.GetAccessControl(folder, AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
            var deny = new DirectorySecurity();
            deny.SetSecurityDescriptorBinaryForm(security, AccessControlSections.Access);
            using (var identity = WindowsIdentity.GetCurrent())
                deny.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.CreateFiles, AccessControlType.Deny));
            try
            {
                Directory.SetAccessControl(folder, deny);
                ExpectBackupIoFailure(() => HostedSlotBackup.Create(cfg, 4, src));
                Assert(!Directory.EnumerateFileSystemEntries(folder).Any() && File.ReadAllText(src) == "untouched",
                    "unexpected change after write failure");
            }
            finally
            {
                var restore = new DirectorySecurity();
                restore.SetSecurityDescriptorBinaryForm(security, AccessControlSections.Access);
                Directory.SetAccessControl(folder, restore);
            }
        });
        Test("HostThisGame T04 rejects slot numbers outside 1 to 6 before filesystem mutation", () =>
        {
            string cfg = NewBackupFixture(root);
            foreach (int slot in new[] { -1, 0, 7 })
            {
                try { HostedSlotBackup.Create(cfg, slot, Path.Combine(cfg, "missing")); throw new Exception("Create accepted invalid slot"); }
                catch (ArgumentOutOfRangeException) { }
                try { HostedSlotBackup.Prune(cfg, slot, null); throw new Exception("Prune accepted invalid slot"); }
                catch (ArgumentOutOfRangeException) { }
            }
            Assert(!Directory.EnumerateFileSystemEntries(cfg).Any(), "invalid slot left files");
        });
    }

    private static string NewBackupFixture(string root) =>
        Directory.CreateDirectory(Path.Combine(root, "backup-" + Guid.NewGuid().ToString("N"))).FullName;

    private static string BackupDigest(byte[] bytes)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(bytes), 0, 4).Replace("-", "").ToLowerInvariant();
    }

    private static void ExpectBackupIoFailure(Action work)
    {
        try { work(); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        throw new Exception("Expected a filesystem error");
    }
}