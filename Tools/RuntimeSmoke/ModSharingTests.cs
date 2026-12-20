using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class ModSharingTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("mod file names cannot leave their folder", () => {
            foreach (string bad in new[] { "", "..", "../x.dll", "a/../../x.dll", "/x.dll", "C:/x.dll", "a\\b.dll", "a//b.dll",
                                           "x.dll.", "x.dll ", " x.dll", "CON", "nul.dll", "com1.txt", "a/LPT9", "a:b", "a\0b", "a|b" })
                Assert(!ModPathRules.IsSafeRelativePath(bad), "accepted '" + bad + "'");
            foreach (string good in new[] { "x.dll", "data/assets", "a/b/c.bundle", "My Mod (v2).dll", "console.dll", "com10.txt" })
                Assert(ModPathRules.IsSafeRelativePath(good), "refused '" + good + "'");
            Assert(!ModPathRules.IsSafeName("a/b") && ModPathRules.IsSafeName("SeaLifeMod"), "folder name rule");
            string root = Path.Combine(Path.GetTempPath(), "coop-mods-root");
            Assert(ModPathRules.Resolve(root, "a/b.dll") == Path.Combine(root, "a", "b.dll"), "resolve");
            ExpectFailure(() => ModPathRules.Resolve(root, "../b.dll"));
        });

        test("mod manifest entries are validated before use", () => {
            Func<ModEntry> valid = () => new ModEntry { Folder = "Mod", Complete = true,
                Plugins = new[] { new ModPlugin { Guid = "g" } },
                Files = new[] { new ModListFile { Path = "Mod.dll", Size = 3, Hash = new byte[32] } } };
            Assert(ModPathRules.Validate(valid()) == null, "valid entry refused");
            var e = valid(); e.Folder = "../Mod"; Assert(ModPathRules.Validate(e) != null, "folder traversal");
            e = valid(); e.Files[0].Path = "../../core/BepInEx.dll"; Assert(ModPathRules.Validate(e) != null, "file traversal");
            e = valid(); e.Files[0].Size = -1; Assert(ModPathRules.Validate(e) != null, "negative size");
            e = valid(); e.Files[0].Size = ModLimits.MaxFileBytes + 1; Assert(ModPathRules.Validate(e) != null, "oversized file");
            e = valid(); e.Files[0].Hash = new byte[4]; Assert(ModPathRules.Validate(e) != null, "short hash");
            e = valid(); e.Plugins = new ModPlugin[0]; Assert(ModPathRules.Validate(e) != null, "no plugins");
            e = valid(); e.Files = new[] { e.Files[0], new ModListFile { Path = "MOD.DLL", Size = 1, Hash = new byte[32] } };
            Assert(ModPathRules.Validate(e) != null, "duplicate path differing only by case");
            e = valid(); e.Folder = ""; e.Files[0].Path = "sub/Mod.dll"; Assert(ModPathRules.Validate(e) != null, "single-file mod in a subfolder");
        });

        test("host mod catalog lists folders and lone DLLs, skips excluded and symbol files", () => WithDirs((host, client, staging) => {
            var plugins = HostFixture(host);
            var log = new List<string>();
            List<ModEntry> mods = ModCatalog.Build(host, plugins, new[] { "personal.translator" }, log.Add);
            Assert(mods.Select(m => m.DisplayName).SequenceEqual(new[] { "Lone.dll", "SeaLife" }), "units: " + string.Join("|", mods.Select(m => m.DisplayName)));
            ModEntry sea = mods[1];
            Assert(sea.Complete && sea.Plugins.Length == 2 && sea.Plugins[0].Guid == "sea.a" && sea.Plugins[1].Guid == "sea.b", "plugins of one folder");
            Assert(sea.Files.Select(f => f.Path).SequenceEqual(new[] { "SeaLife.dll", "data/assets", "data/empty" }), "files: " + string.Join("|", sea.Files.Select(f => f.Path)));
            Assert(sea.Files[1].Size == 40000 && ModCatalog.Equal(sea.Files[1].Hash, ModCatalog.HashFile(Path.Combine(host, "SeaLife", "data", "assets"))), "size/hash");
            Assert(mods[0].Folder == "" && mods[0].Files.Length == 1 && mods.All(m => ModPathRules.Validate(m) == null), "lone DLL entry");
        }));

        test("simulation settings of other mods are compared only where both sides have them", () => {
            Func<string, string, string, string, ModSetting> s = (guid, section, key, value) =>
                new ModSetting { Guid = guid, Section = section, Key = key, Value = value };
            const string tb = "com.nandbrew.towableboats", se = "com.nandbrew.shipyardexpansion";
            var host = new[] {
                s(tb, "Settings", "Small boats can tow", "true"),
                s(se, "Settings", "Add lug sails", "true"),
                s(se, "Settings", "Link topmasts", "false"),
                s("com.example.newer", "X", "Y", "1") };                       // a row this build does not know
            var local = new List<ModSetting> {
                s(tb, "settings", "small boats can tow", "True"),             // same value, other case
                s(se, "Settings", "Add lug sails", "false") };                // differs; Link topmasts unreadable here
            List<ModSettingDiff> diffs = ModCatalog.CompareSettings(host, local);
            Assert(diffs.Count == 1 && diffs[0].Rule.Key == "Add lug sails" && diffs[0].Host == "true" && diffs[0].Local == "false",
                   "diffs: " + string.Join("|", diffs.Select(ModCatalog.DescribeSetting)));
            Assert(ModCatalog.DescribeSetting(diffs[0]).Contains("Shipyard Expansion") && ModCatalog.DescribeSetting(diffs[0]).Contains("restart"), "description");
            Assert(ModCatalog.CompareSettings(host, new ModSetting[0]).Count == 0, "mod absent here: nothing to compare");
            Assert(ModCatalog.CompareSettings(null, local).Count == 0 && ModCatalog.CompareSettings(host, null).Count == 0, "null lists");
            foreach (ModSettingRule rule in ModCatalog.SimulationSettings)
                Assert(ModCatalog.FindRule(rule.Guid.ToUpperInvariant(), rule.Section, rule.Key) == rule, "rule lookup " + rule.Key);
        });

        test("mod comparison reports missing, different version and different build", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new string[0], null);
            Assert(mods.Count == 3, "host units");

            var local = new List<LoadedPlugin>();
            Assert(ModCatalog.Compare(mods, client, local).All(d => d.Kind == ModDiffKind.Missing), "empty client must miss everything");

            // Same files under another folder name: the same mod.
            CopyDir(Path.Combine(host, "SeaLife"), Path.Combine(client, "Author-SeaLife"));
            local.Add(new LoadedPlugin { Guid = "sea.a", Version = "1.0", Location = Path.Combine(client, "Author-SeaLife", "SeaLife.dll") });
            local.Add(new LoadedPlugin { Guid = "sea.b", Version = "1.0", Location = Path.Combine(client, "Author-SeaLife", "SeaLife.dll") });
            // The lone DLL renamed and with another version.
            File.Copy(Path.Combine(host, "Lone.dll"), Path.Combine(client, "Renamed.dll"));
            local.Add(new LoadedPlugin { Guid = "lone", Version = "0.9", Location = Path.Combine(client, "Renamed.dll") });
            local.Add(new LoadedPlugin { Guid = "only.here", Name = "Only Here", Version = "1", Location = Path.Combine(client, "Only.dll") });

            var diffs = ModCatalog.Compare(mods, client, local);
            Assert(Kind(diffs, "SeaLife") == ModDiffKind.Same, "renamed folder must match");
            Assert(Kind(diffs, "Lone.dll") == ModDiffKind.Different && diffs.First(d => d.Entry.DisplayName == "Lone.dll").Detail.Contains("0.9"), "version difference");
            Assert(Kind(diffs, "Translator") == ModDiffKind.Missing, "missing mod");
            Assert(ModCatalog.LocalOnly(mods, local, new[] { "nothing" }).SequenceEqual(new[] { "Only Here" }), "local-only list");

            local.First(p => p.Guid == "lone").Version = "1.0";
            Assert(Kind(ModCatalog.Compare(mods, client, local), "Lone.dll") == ModDiffKind.Same, "renamed lone DLL with same bytes");
            File.WriteAllBytes(Path.Combine(client, "Author-SeaLife", "SeaLife.dll"), new byte[] { 9, 9, 9 });
            Assert(Kind(ModCatalog.Compare(mods, client, local), "SeaLife") == ModDiffKind.Different, "rebuilt DLL with the same version");
        }));


        test("Kemy bundle evidence follows the loaded DLL across layouts without widening downloads", () => WithDirs((host, client, staging) => {
            var a = new LoadedPlugin { Guid = ModCatalog.KemyFurnitureGuid, Version = "1.8.0",
                Location = Path.Combine(host, "KemyFurniture.dll") };
            string vendorDir = Directory.CreateDirectory(Path.Combine(client, "Different folder", "nested")).FullName;
            var b = new LoadedPlugin { Guid = a.Guid, Version = a.Version,
                Location = Path.Combine(vendorDir, "KemyFurniture.dll") };
            File.WriteAllText(a.Location, "test DLL");
            File.WriteAllText(b.Location, "test DLL");
            string hostBundle = Path.Combine(host, ModCatalog.KemyBundleName);
            string localBundle = Path.Combine(vendorDir, ModCatalog.KemyBundleName);
            File.WriteAllText(hostBundle, "bundle A");
            File.Copy(hostBundle, localBundle);
            File.WriteAllText(Path.Combine(client, ModCatalog.KemyBundleName), "wrong root bundle");
            File.WriteAllText(Path.Combine(host, "Unrelated.dll"), "other plugin isn't part of this package");
            var list = ModCatalog.Build(host, new[] { a }, new string[0], null);
            Assert(list.Single().Files.Select(row => row.Path).SequenceEqual(new[] { "KemyFurniture.dll" }),
                "comparison evidence must not widen a flat DLL's transfer unit");
            Assert(ModCatalog.KemyBundleEvidence(ModCatalog.Build(host, new[] { a }, new[] { a.Guid }, null), a) == null,
                "excluded host package must not emit evidence");
            var row = ModCatalog.KemyBundleEvidence(list, a);
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { row }, b, out _) == null, "same bytes across different layouts");
            File.WriteAllText(localBundle, "bundle B"); // same length, changed contents
            string mismatch = ModCatalog.KemyPackageAdvisory(list, new[] { row }, b, out bool mismatchWaits);
            Assert(mismatchWaits && mismatch.Contains("differs") && !mismatch.Contains(vendorDir) && !mismatch.Contains(row.Value),
                "mismatch gives repair guidance, not private file paths/metadata");
            File.Delete(localBundle);
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { row }, b, out bool newHostWaits).Contains("your furniture asset file is missing") && newHostWaits,
                "unrelated root copy must not look like the loaded DLL's own asset file");
            Assert(ModCatalog.KemyPackageAdvisory(list, new ModSetting[0], b, out bool legacyHostWaits)
                .Contains("Your furniture asset file is missing") && !legacyHostWaits,
                "legacy omission cannot create a new wait even if the local disk changed after launch");
            File.Copy(hostBundle, localBundle);
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { row }, b, out _) == null, "corrected bundle matches after retry");
            File.Delete(hostBundle);
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { ModCatalog.KemyBundleEvidence(list, a) }, b, out _)
                .Contains("the host is missing"), "host missing is separate from local missing and legacy");
        }));

        test("Kemy unverified legacy evidence remains advisory and does not change version or other mod checks", () => WithDirs((host, client, staging) => {
            var a = new LoadedPlugin { Guid = ModCatalog.KemyFurnitureGuid, Version = "1.8.0",
                Location = Path.Combine(host, "KemyFurniture.dll") };
            var b = new LoadedPlugin { Guid = a.Guid, Version = "1.7.0", Location = Path.Combine(client, "KemyFurniture.dll") };
            File.WriteAllText(a.Location, "test DLL"); File.WriteAllText(b.Location, "test DLL");
            File.WriteAllText(Path.Combine(host, ModCatalog.KemyBundleName), "bundle A");
            File.WriteAllText(Path.Combine(client, ModCatalog.KemyBundleName), "bundle A");
            var list = ModCatalog.Build(host, new[] { a }, new string[0], null);
            Assert(ModCatalog.KemyPackageAdvisory(list, new ModSetting[0], b, out bool oldHostWaits).Contains("did not provide") && !oldHostWaits,
                "legacy omission is unknown, not same or different");
            var row = ModCatalog.KemyBundleEvidence(list, a);
            Assert(ModCatalog.CompareSettings(new[] { row }, new[] { row }).Count == 0,
                "package proof is not a simulation setting");
            Assert(ModCatalog.Compare(list, client, new[] { b }).Single().Kind == ModDiffKind.Different,
                "matching assets cannot suppress a DLL version mismatch");
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { row }, b, out bool oldKemyWaits)
                .Contains("could not be verified") && !oldKemyWaits,
                "a different unqualified Kemy release is not compared by assuming where it loads assets");
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { row, row }, b, out _).Contains("did not provide"),
                "duplicate proof is unverified");
            row.Value = "bad";
            Assert(ModCatalog.KemyPackageAdvisory(list, new[] { row }, b, out _).Contains("did not provide"),
                "invalid proof is unverified");
            Assert(ModCatalog.KemyPackageAdvisory(new ModEntry[0], new[] { row }, b, out _) == null,
                "never show package guidance for an unlisted or unrelated mod");
        }));

        test("Shattered Seas checks the fixed bundle path and content even with matching DLLs", () => WithDirs((host, client, staging) => {
            const string folder = "Shattered Seas Small", asset = "shroud small";
            string hostFolder = Directory.CreateDirectory(Path.Combine(host, folder)).FullName;
            string hostBundle = Path.Combine(hostFolder, asset);
            File.WriteAllText(Path.Combine(hostFolder, "BoatModTester.dll"), "same DLL");
            File.WriteAllText(hostBundle, "boat a");
            CopyDir(hostFolder, Path.Combine(client, "renamed"));
            var hostPlugin = new LoadedPlugin { Guid = ModCatalog.ShatteredSeasSmallGuid, Version = "0.1.0", Location = Path.Combine(hostFolder, "BoatModTester.dll") };
            var guestPlugin = new LoadedPlugin { Guid = hostPlugin.Guid, Version = "0.1.0", Location = Path.Combine(client, "renamed", "BoatModTester.dll") };
            var hostMods = ModCatalog.Build(host, new[] { hostPlugin }, new string[0], null);
            ModDiff Compare() => ModCatalog.Compare(hostMods, client, new[] { guestPlugin }).Single();
            Assert(Compare().Kind == ModDiffKind.Different && Compare().Detail.Contains("missing boat bundle here"), "assets in a renamed folder do not load");

            string guestBundle = Path.Combine(Directory.CreateDirectory(Path.Combine(client, folder)).FullName, asset);
            File.WriteAllText(guestBundle, "boat b");
            Assert(Compare().Kind == ModDiffKind.Different && Compare().Detail.Contains("different boat bundle"), "modified bundle must be reported even at the same size");
            File.WriteAllText(guestBundle, "boat a");
            Assert(Compare().Kind == ModDiffKind.Same, "matching bundle in the fixed folder");

            guestPlugin.Version = "1.2.0";
            Assert(Compare().Kind == ModDiffKind.Different && Compare().Detail.Contains("1.2.0"), "Sloop and Sh'ba share a GUID but must not match");
            guestPlugin.Version = "0.1.0";
            File.Delete(hostBundle);
            hostMods = ModCatalog.Build(host, new[] { hostPlugin }, new string[0], null);
            Assert(Compare().Kind == ModDiffKind.Different && Compare().Detail.Contains("missing boat bundle on host"), "an incomplete boat installation on host must be reported");
        }));

        test("Scrambled Seas shares regions and assets but omits exported maps and backups", () => WithDirs((host, client, staging) => {
            var folder = Directory.CreateDirectory(Path.Combine(host, "ScrambledSeas")).FullName;
            var keep = new[] { "ScrambledSeas.dll", "scrambledseas.assets", "regions.json" };
            foreach (string name in keep.Concat(new[] { "scramble_4.xml", "SCRAMBLE_4_prev.XML", "scramble_4.json", "scramble_4_prev.json",
                "islandCoords.json", "islandCoords_prev.json" }))
                File.WriteAllText(Path.Combine(folder, name), name);
            var plugin = new LoadedPlugin { Guid = ModCatalog.ScrambledSeasGuid, Version = "7.3.2", Location = Path.Combine(folder, keep[0]) };
            var entry = ModCatalog.Build(host, new[] { plugin }, new string[0], null).Single();
            Assert(entry.Complete && new HashSet<string>(entry.Files.Select(f => f.Path)).SetEquals(keep), "exported maps were shared or required files were omitted");
        }));

        test("Shattered Seas installs into the exact folder and refuses a collision", () => WithDirs((host, client, staging) => {
            const string folder = "Shattered Seas Small";
            string root = Directory.CreateDirectory(Path.Combine(host, folder)).FullName;
            string dll = Path.Combine(root, "BoatModTester.dll");
            File.WriteAllText(dll, "loader");
            File.WriteAllText(Path.Combine(root, "shroud small"), "boat");
            var plugin = new LoadedPlugin { Guid = ModCatalog.ShatteredSeasSmallGuid, Version = "0.1.0", Location = dll };
            var entries = ModCatalog.Build(host, new[] { plugin }, new string[0], null);
            var wanted = entries.Select((entry, index) => new KeyValuePair<int, ModEntry>(index, entry)).ToArray();
            string target = Path.Combine(client, folder);
            using (var install = new ModDownload(staging, client, wanted))
            {
                Transfer(install, host, entries, null);
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "keep.txt"), "local");
                ExpectFailure(() => install.Commit("host"));
            }
            ExpectFailure(() => new ModDownload(staging, client, wanted));
            Assert(!Directory.Exists(target + " (coop)") && File.ReadAllText(Path.Combine(target, "keep.txt")) == "local", "fixed folder collision wrote files");

            string free = Directory.CreateDirectory(Path.Combine(client, "clean-plugins")).FullName;
            using (var install = new ModDownload(staging, free, wanted))
            {
                Transfer(install, host, entries, null);
                Assert(install.Commit("host").Single() == folder && File.Exists(Path.Combine(free, folder, "shroud small")), "bundle did not reach the fixed folder");
            }
        }));

        test("mod download stages outside plugins, verifies and installs without overwriting", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            Directory.CreateDirectory(Path.Combine(client, "SeaLife"));   // an unrelated folder already uses the name
            File.WriteAllText(Path.Combine(client, "SeaLife", "keep.txt"), "mine");

            using (var download = new ModDownload(staging, client, mods.Select((m, i) => new KeyValuePair<int, ModEntry>(i, m))))
            {
                Transfer(download, host, mods, null);
                Assert(!Directory.Exists(Path.Combine(client, "SeaLife (coop)")) && !File.Exists(Path.Combine(client, "Lone.dll")), "installed before commit");
                Assert(download.ReceivedBytes == download.TotalBytes && download.TotalBytes == mods.Sum(m => m.TotalBytes), "byte counters");
                List<string> installed = download.Commit("192.168.1.5");
                Assert(installed.SequenceEqual(new[] { "Lone.dll", "SeaLife (coop)" }), "installed: " + string.Join("|", installed));
            }
            Assert(File.ReadAllText(Path.Combine(client, "SeaLife", "keep.txt")) == "mine", "existing folder was touched");
            string target = Path.Combine(client, "SeaLife (coop)");
            foreach (ModListFile file in mods[1].Files)
                Assert(ModCatalog.Equal(ModCatalog.HashFile(Path.Combine(target, file.Path.Replace('/', Path.DirectorySeparatorChar))), file.Hash), "content of " + file.Path);
            Assert(File.ReadAllText(Path.Combine(target, ModCatalog.MarkerFile)).Contains("192.168.1.5"), "install marker");
            Assert(ModCatalog.Equal(ModCatalog.HashFile(Path.Combine(client, "Lone.dll")), mods[0].Files[0].Hash), "lone DLL content");
            Assert(!Directory.Exists(staging), "staging left behind");
            // The marker must not travel if this machine later hosts the mod.
            var again = ModCatalog.Build(client, new[] { new LoadedPlugin { Guid = "sea.a", Location = Path.Combine(target, "SeaLife.dll") } }, new string[0], null);
            Assert(again[0].Files.All(f => !f.Path.EndsWith(ModCatalog.MarkerFile)), "marker shared onward");
        }));

        test("mod download rejects corrupt, reordered, foreign and refused data and installs nothing", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            var wanted = mods.Select((m, i) => new KeyValuePair<int, ModEntry>(i, m)).ToList();

            foreach (string fault in new[] { "flip", "swap", "short", "refused", "wrong-file", "extra" })
            {
                using (var download = new ModDownload(staging, client, wanted))
                {
                    ExpectFailure(() => Transfer(download, host, mods, fault));
                    ExpectFailure(() => download.Commit("host"));
                }
                Assert(!Directory.Exists(staging), fault + ": staging left behind");
                Assert(Directory.GetFileSystemEntries(client).Length == 0, fault + ": something was installed");
            }

            // A manifest whose hash does not match the bytes the host actually has.
            mods[0].Files[0].Hash = new byte[32];
            using (var download = new ModDownload(staging, client, wanted))
                ExpectFailure(() => Transfer(download, host, mods, null));
            Assert(Directory.GetFileSystemEntries(client).Length == 0, "wrong manifest hash installed");
        }));

        test("mod download refuses unsafe or comparison-only entries and existing targets", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            var escape = new ModEntry { Folder = "X", Complete = true, Plugins = new[] { new ModPlugin { Guid = "x" } },
                Files = new[] { new ModListFile { Path = "../../core/evil.dll", Size = 1, Hash = new byte[32] } } };
            ExpectFailure(() => new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, escape) }));
            mods[1].Complete = false;
            ExpectFailure(() => new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(1, mods[1]) }));

            File.WriteAllText(Path.Combine(client, "Lone.dll"), "already here");
            using (var download = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, mods[0]) }))
            {
                Transfer(download, host, mods, null);
                ExpectFailure(() => download.Commit("host"));
            }
            Assert(File.ReadAllText(Path.Combine(client, "Lone.dll")) == "already here", "existing DLL overwritten");
        }));

        test("mod upload refuses a file that changed after the manifest", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            File.WriteAllBytes(Path.Combine(host, "Lone.dll"), new byte[5]);
            ExpectFailure(() => new ModUpload(Path.Combine(host, "Lone.dll"), mods[0].Files[0], 0, 0));
        }));

        test("oversized mod is listed for comparison only", () => WithDirs((host, client, staging) => {
            string big = Path.Combine(host, "Big");
            Directory.CreateDirectory(big);
            File.WriteAllBytes(Path.Combine(big, "Big.dll"), new byte[] { 1, 2 });
            for (int i = 0; i <= ModLimits.MaxFilesPerMod; i++) File.WriteAllBytes(Path.Combine(big, "f" + i + ".txt"), new byte[0]);
            var log = new List<string>();
            var mods = ModCatalog.Build(host, new[] { new LoadedPlugin { Guid = "big", Location = Path.Combine(big, "Big.dll") } }, new string[0], log.Add);
            Assert(mods.Count == 1 && !mods[0].Complete && mods[0].Files.Length == 1 && mods[0].Files[0].Path == "Big.dll" && log.Count == 1, "comparison-only entry");
            Assert(ModPathRules.Validate(mods[0]) == null, "comparison-only entry must still validate");
        }));

        test("mod download detects single-file target collisions and drains stale chunks on retry", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            ModEntry lone = mods[0];
            var duplicateSingle = new ModEntry { Folder = "", Complete = true, Plugins = lone.Plugins,
                Files = new[] { new ModListFile { Path = lone.Files[0].Path.ToUpperInvariant(), Size = lone.Files[0].Size, Hash = lone.Files[0].Hash } } };
            using (var download = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, lone), new KeyValuePair<int, ModEntry>(1, duplicateSingle) }))
            {
                byte[] bytes = File.ReadAllBytes(Path.Combine(host, "Lone.dll"));
                Assert(download.TryNext(out ushort m0, out ushort f0) && m0 == 0 && f0 == 0, "first single file");
                download.OnChunk(m0, f0, 0, bytes);
                download.OnEnd(m0, f0, true);
                Assert(download.TryNext(out ushort m1, out ushort f1) && m1 == 1 && f1 == 0, "second single file");
                download.OnChunk(m1, f1, 0, bytes);
                download.OnEnd(m1, f1, true);
                Assert(!download.TryNext(out _, out _), "finished");
                ExpectFailure(() => download.Commit("host"));
            }
            Assert(Directory.GetFileSystemEntries(client).Length == 0, "colliding single-file mods installed something");

            // Retry resilience: stale chunks/ends from a cancelled download are ignored cleanly.
            ModEntry sea = mods[1];
            using (var download = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(1, sea) }))
            {
                Assert(download.TryNext(out ushort mod, out ushort file) && mod == 1 && file == 0, "sea file 0");
                Assert(!download.TryOnChunk(99, 0, 0, new byte[] { 1 }, ignoreStale: true), "wrong mod chunk not ignored");
                Assert(!download.TryOnChunk(mod, 2, 0, new byte[] { 1 }, ignoreStale: true), "wrong file chunk not ignored");
                Assert(!download.TryOnChunk(mod, file, 2, new byte[] { 1 }, ignoreStale: true), "stale tail chunk not ignored");
                Assert(!download.TryOnEnd(mod, file, true, ignoreStale: true), "stale end before any bytes not ignored");
                Assert(!download.TryOnEnd(mod, file, false, ignoreStale: true), "first stale Ok=false before any bytes not ignored");
                Assert(!download.TryOnEnd(99, 0, false, ignoreStale: true), "wrong mod end not ignored");
                // A second Ok=false on the same file with zero bytes received fails immediately (genuine refusal).
                ExpectFailure(() => download.TryOnEnd(mod, file, false, ignoreStale: true));

                // Simulate stale chunk 0 followed by fresh retry chunk 0 on multi-chunk file 1.
                byte[] f0Bytes = File.ReadAllBytes(Path.Combine(host, "SeaLife", "SeaLife.dll"));
                Assert(download.TryOnChunk(mod, file, 0, f0Bytes, ignoreStale: true), "fresh file 0 chunk 0");
                Assert(download.TryOnEnd(mod, file, true, ignoreStale: true), "fresh file 0 end");

                // Once the first file finishes and ignoreStale is cleared, foreign or unexpected markers fail strictly.
                Assert(download.TryNext(out mod, out file) && mod == 1 && file == 1, "sea file 1");
                ExpectFailure(() => download.TryOnChunk(99, 0, 0, new byte[] { 1 }, ignoreStale: false));
                ExpectFailure(() => download.TryOnEnd(mod, file, false, ignoreStale: false));
                using (var upload = new ModUpload(Path.Combine(host, "SeaLife", "data", "assets"), sea.Files[1], mod, file))
                {
                    var chunks = new List<byte[]>();
                    while (!upload.Done) chunks.Add(upload.NextChunk(out _));
                    Assert(download.TryOnChunk(mod, file, 0, chunks[0], ignoreStale: true), "stale chunk 0 accepted");
                    Assert(download.TryOnChunk(mod, file, 0, chunks[0], ignoreStale: true), "fresh retry chunk 0 restarted file");
                    for (int i = 1; i < chunks.Count; i++)
                        Assert(download.TryOnChunk(mod, file, i, chunks[i], ignoreStale: true), "fresh chunk " + i);
                    Assert(download.TryOnEnd(mod, file, true, ignoreStale: true), "fresh file 1 end");
                }
                Assert(download.TryNext(out mod, out file) && mod == 1 && file == 2, "sea file 2 (empty)");
                Assert(download.TryOnEnd(mod, file, true, ignoreStale: true), "empty file end");
                Assert(!download.TryNext(out _, out _), "all sea files done");
                Assert(download.ReceivedBytes == download.TotalBytes, "byte count after restart");
                List<string> installed = download.Commit("host");
                Assert(installed.SequenceEqual(new[] { "SeaLife" }), "commit after stale drain");
            }
        }));
    }

    // Host fixture: a folder mod with two plugins and nested data, a lone DLL, and a personal mod.
    private static List<LoadedPlugin> HostFixture(string host)
    {
        string sea = Path.Combine(host, "SeaLife");
        Directory.CreateDirectory(Path.Combine(sea, "data"));
        File.WriteAllBytes(Path.Combine(sea, "SeaLife.dll"), Bytes(5000, 1));
        File.WriteAllBytes(Path.Combine(sea, "SeaLife.pdb"), Bytes(100, 2));
        File.WriteAllBytes(Path.Combine(sea, "data", "assets"), Bytes(40000, 3));   // more than two chunks
        File.WriteAllBytes(Path.Combine(sea, "data", "empty"), new byte[0]);
        File.WriteAllBytes(Path.Combine(host, "Lone.dll"), Bytes(ModLimits.ChunkSize, 4));   // exactly one chunk
        Directory.CreateDirectory(Path.Combine(host, "Translator"));
        File.WriteAllBytes(Path.Combine(host, "Translator", "T.dll"), Bytes(10, 5));
        return new List<LoadedPlugin>
        {
            new LoadedPlugin { Guid = "sea.b", Name = "Sea B", Version = "1.0", Location = Path.Combine(sea, "SeaLife.dll") },
            new LoadedPlugin { Guid = "sea.a", Name = "Sea A", Version = "1.0", Location = Path.Combine(sea, "SeaLife.dll") },
            new LoadedPlugin { Guid = "lone", Name = "Lone", Version = "1.0", Location = Path.Combine(host, "Lone.dll") },
            new LoadedPlugin { Guid = "personal.translator", Name = "Translator", Version = "5", Location = Path.Combine(host, "Translator", "T.dll") },
            new LoadedPlugin { Guid = "elsewhere", Name = "Elsewhere", Version = "1", Location = Path.Combine(Path.GetTempPath(), "not-in-plugins.dll") },
        };
    }

    /// <summary>Plays the host for a download, optionally injecting one fault.</summary>
    private static void Transfer(ModDownload download, string host, List<ModEntry> mods, string fault)
    {
        bool injected = fault == null;
        while (download.TryNext(out ushort mod, out ushort file))
        {
            ModEntry entry = mods[mod];
            string root = entry.Folder.Length > 0 ? Path.Combine(host, entry.Folder) : host;
            if (!injected && fault == "refused") { download.OnEnd(mod, file, false); return; }
            if (!injected && fault == "wrong-file") { download.OnChunk(mod, (ushort)(file + 1), 0, new byte[1]); return; }
            using (var upload = new ModUpload(ModPathRules.Resolve(root, entry.Files[file].Path), entry.Files[file], mod, file))
            {
                var chunks = new List<byte[]>();
                while (!upload.Done) chunks.Add(upload.NextChunk(out _));
                if (!injected && chunks.Count > 0)
                {
                    injected = true;
                    if (fault == "flip") chunks[0][0] ^= 0xFF;
                    else if (fault == "short") chunks.RemoveAt(chunks.Count - 1);
                    else if (fault == "extra") chunks.Add(new byte[1]);
                    else if (fault == "swap")
                    {
                        if (chunks.Count < 2) { injected = false; }
                        else { download.OnChunk(mod, file, 1, chunks[1]); return; }
                    }
                }
                for (int i = 0; i < chunks.Count; i++) download.OnChunk(mod, file, i, chunks[i]);
                download.OnEnd(mod, file, true);
            }
        }
        if (!injected) throw new Exception("fault '" + fault + "' was never injected");
    }

    private static ModDiffKind Kind(List<ModDiff> diffs, string name) => diffs.First(d => d.Entry.DisplayName == name).Kind;

    private static byte[] Bytes(int count, int seed)
    {
        var data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to));
    }

    private static void WithDirs(Action<string, string, string> body)
    {
        string root = Path.Combine(Path.GetTempPath(), "sailwind-mod-smoke-" + Guid.NewGuid().ToString("N"));
        string host = Path.Combine(root, "host-plugins"), client = Path.Combine(root, "client-plugins");
        Directory.CreateDirectory(host); Directory.CreateDirectory(client);
        try { body(host, client, Path.Combine(root, "cache", "modsync")); }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void ExpectFailure(Action action)
    {
        bool failed = false;
        try { action(); } catch { failed = true; }
        Assert(failed, "expected failure");
    }

    private static void Assert(bool condition, string reason) { if (!condition) throw new Exception(reason); }
}
