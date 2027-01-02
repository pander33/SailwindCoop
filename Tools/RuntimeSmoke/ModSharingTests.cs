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
        test("Dedicated extra mods notify once after join and stay listed until reset", () => {
            var notice = new DedicatedLocalModNotice();
            notice.Record(new[] { "Inventory UI", "Extra\n<b>Log</b>", "" });
            Assert(notice.TakeToast(false, "Press F8") == "", "do not show during loading");
            Assert(notice.TakeToast(true, "Press F9") == "2 mods are only on your client. Press F9 for the list.", "one prompt with current binding");
            Assert(notice.TakeToast(true, "Press F9") == "", "do not repeat each frame");
            Assert(notice.Details.Contains("- Inventory UI") && notice.Details.Contains("- Extra [b]Log[/b]"), "stable safe full list");
            notice.Clear();
            Assert(notice.Details == "" && notice.TakeToast(true, "Press F8") == "", "no stale details after leaving");
            notice.Record(new[] { "Just One" });
            Assert(notice.TakeToast(true, "Open Co-op").StartsWith("1 mod is "), "singular and new join");
            notice.Record(Array.Empty<string>());
            Assert(notice.Details == "", "matching manifests produce no notice");
        });
        test("Mods the server does not know are warned about by name", () => {
            var local = new List<LoadedPlugin> {
                new LoadedPlugin { Guid = "com.a.weather", Name = "Odd Weather", Version = "1.2" },
                new LoadedPlugin { Guid = "com.b.hud", Name = "Small HUD", Version = "2.0" },
                new LoadedPlugin { Guid = "com.c.translator", Name = "Translator", Version = "3" } };
            var names = ModCatalog.UnknownNames(new[] { "COM.A.weather", "com.c.translator", "com.gone" }, local, new[] { "com.c.translator" });
            Assert(names.SequenceEqual(new[] { "com.gone", "Odd Weather 1.2" }), "names: " + string.Join("|", names));
            var notice = new DedicatedLocalModNotice();
            notice.Record(new[] { "Small HUD" }, new[] { "Odd Weather 1.2" });
            Assert(notice.Details.IndexOf("Not verified for co-op") == 0 && notice.Details.Contains("- Odd Weather 1.2\n") &&
                notice.Details.IndexOf("- Small HUD") > notice.Details.IndexOf("Only on your client"), "both lists: " + notice.Details);
            Assert(notice.TakeToast(true, "Press F8") == "1 of your mods is not verified for co-op. Press F8 for the list.", "the warning replaces the plain count");
            notice.Record(new[] { "Small HUD" });
            Assert(!notice.Details.Contains("Not verified") && notice.TakeToast(true, "Press F8").StartsWith("1 mod is only"), "no stale warning");
        });
        test("A player agrees to the same unknown mods on a server once", () => {
            var consent = new UnknownModConsent();
            Assert(consent.IsNeeded("Harbour", new[] { "com.a", "com.b" }), "first join asks");
            consent.Give("Harbour", new[] { "com.a", "com.b" });
            Assert(!consent.IsNeeded("harbour", new[] { "COM.B", "com.a" }), "a reconnect does not ask again");
            Assert(!consent.IsNeeded("Harbour", new[] { "com.a" }), "fewer mods need no new answer");
            Assert(consent.IsNeeded("Harbour", new[] { "com.a", "com.c" }), "a new mod asks");
            Assert(consent.IsNeeded("Other bay", new[] { "com.a" }), "another server asks");
            Assert(!consent.IsNeeded("Other bay", new string[0]), "nothing to ask about");
        });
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

        test("mod comparison reports missing mods and version differences but accepts rebuilds", () => WithDirs((host, client, staging) => {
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

            local.First(p => p.Guid == "lone").Version = "2.0";
            Assert(ModCatalog.Compare(mods, client, local).Single(d => d.Entry.DisplayName == "Lone.dll").Detail.Contains("downgrade: host 1.0, you 2.0"),
                "newer local mod must show the exact downgrade");
            local.First(p => p.Guid == "lone").Version = "1.0";
            Assert(Kind(ModCatalog.Compare(mods, client, local), "Lone.dll") == ModDiffKind.Same, "renamed lone DLL with same bytes");
            File.WriteAllBytes(Path.Combine(client, "Author-SeaLife", "SeaLife.dll"), new byte[] { 9, 9, 9 });
            Assert(Kind(ModCatalog.Compare(mods, client, local), "SeaLife") == ModDiffKind.Same, "rebuilt DLL with the same version");
        }));

        test("Compat rules: demoted leader receives producer loss cleanup", () => {
            var dll = System.Reflection.Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
            var game = ItemReliabilityTests.GameDirPath();
            ResolveEventHandler resolver = (_, args) =>
            {
                string name = new System.Reflection.AssemblyName(args.Name).Name + ".dll";
                foreach (string dir in new[] { Path.Combine(game, "Sailwind_Data", "Managed"), Path.Combine(game, "BepInEx", "core") })
                {
                    string path = Path.Combine(dir, name);
                    if (File.Exists(path)) return System.Reflection.Assembly.LoadFrom(path);
                }
                return null;
            };
            AppDomain.CurrentDomain.AssemblyResolve += resolver;
            try
            {
                var contextType = dll.GetType("SailwindCoop.Sync.CoopSessionContext", true);
                var controllerType = dll.GetType("SailwindCoop.Sync.BubbleClientController", true);
                var assignType = dll.GetType("SailwindCoop.Net.BubbleAssignMsg", true);
                var featureType = dll.GetType("SailwindCoop.Net.ModFeatures", true);
                var callback = controllerType.GetField("OnFollowerProducersLost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var controller = Activator.CreateInstance(controllerType, Activator.CreateInstance(contextType), null);
                int resets = 0;
                Action increment = () => resets++;
                var arg = System.Linq.Expressions.Expression.Parameter(featureType, "features");
                var lambda = System.Linq.Expressions.Expression.Lambda(callback.FieldType,
                    System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(increment)), arg).Compile();
                callback.SetValue(controller, lambda);
                void Assign(uint epoch, uint leader, string features)
                {
                    object p = Activator.CreateInstance(assignType);
                    assignType.GetField("BubbleId").SetValue(p, 1u);
                    assignType.GetField("BubbleEpoch").SetValue(p, epoch);
                    assignType.GetField("LeaderNetId").SetValue(p, leader);
                    assignType.GetField("ProducerFeatures").SetValue(p, Enum.Parse(featureType, features));
                    Assert((bool)controllerType.GetMethod("OnBubbleAssign").Invoke(controller, new object[] { p, 2u, true }),
                        "valid assignment");
                }
                Assign(1, 2, "RandomEncounters");
                Assign(2, 3, "None");
                Assert(resets == 1, "former leader still owns native wrecks; its producer loss needs cleanup");
                Assign(3, 4, "RandomEncounters");
                Assign(4, 3, "None");
                Assert(resets == 2, "same-role follower loss cleans too");
            }
            finally { AppDomain.CurrentDomain.AssemblyResolve -= resolver; }
        });
        test("Compat rules: playable owner metadata round-trips with legacy peers", () => WithDirs((host, client, staging) => {
            var dll = System.Reflection.Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
            var type = dll.GetType("SailwindCoop.Sync.LoadedPlugin", true);
            var cat = dll.GetType("SailwindCoop.Sync.ModCatalog", true);
            var manifestType = dll.GetType("SailwindCoop.Net.ModManifestMsg", true);
            var settingType = dll.GetType("SailwindCoop.Net.ModSetting", true);
            const string guid = "com.raddude.climate", bundle = "Assets/meteorology_tools";
            string newDll = Path.Combine(host, "Package", "new", "New.dll");
            string oldDll = Path.Combine(host, "Package", "old", "Old.dll");
            foreach (string file in new[] { newDll, oldDll })
            {
                string asset = Path.Combine(Path.GetDirectoryName(file), bundle);
                Directory.CreateDirectory(Path.GetDirectoryName(asset));
                File.WriteAllText(file, Path.GetFileName(file));
                File.WriteAllText(asset, Path.GetFileName(file) + " asset");
            }
            File.WriteAllText(Path.Combine(host, "Package", "new", "Dependency.dll"), "same dependency");
            CopyDir(Path.Combine(host, "Package"), Path.Combine(client, "Package"));
            Array Loaded(string path)
            {
                object p = Activator.CreateInstance(type);
                type.GetField("Guid").SetValue(p, guid);
                type.GetField("Version").SetValue(p, "1");
                type.GetField("Location").SetValue(p, path);
                var a = Array.CreateInstance(type, 1); a.SetValue(p, 0); return a;
            }
            object manifest = Activator.CreateInstance(manifestType);
            object list = cat.GetMethod("Build").Invoke(null, new object[] { host, Loaded(newDll), null, null });
            var modsField = manifestType.GetField("Mods");
            var listAsArray = Array.CreateInstance(modsField.FieldType.GetElementType(), 1);
            listAsArray.SetValue(((System.Collections.IList)list)[0], 0);
            modsField.SetValue(manifest, listAsArray);
            var settingsField = manifestType.GetField("Settings");
            object settings = cat.GetMethod("BuildPlayableOwnerSettings", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static).Invoke(null, new object[] { list });
            Assert(((Array)settings).Length == 1, "one bounded witness for the actually loaded plugin");
            settingsField.SetValue(manifest, settings);
            byte[] Bytes(Type messageType, object msg)
            {
                var writer = new LiteNetLib.Utils.NetDataWriter();
                messageType.GetMethod("Serialize").Invoke(msg, new object[] { writer });
                return writer.CopyData();
            }
            object Decode(Type messageType, byte[] bytes)
            {
                var result = Activator.CreateInstance(messageType);
                messageType.GetMethod("Deserialize").Invoke(result, new object[] { new LiteNetLib.Utils.NetDataReader(bytes) });
                return result;
            }
            string Kind(object msg, string actualDll)
            {
                var diffs = (System.Collections.IList)cat.GetMethod("Compare").Invoke(null,
                    new object[] { modsField.GetValue(msg), client, Loaded(actualDll.Replace(host, client)) });
                return diffs[0].GetType().GetField("Kind").GetValue(diffs[0]).ToString();
            }
            byte[] modernBytes = Bytes(manifestType, manifest);
            object modern = Decode(manifestType, modernBytes);
            Assert(Kind(modern, oldDll) == "Same" && Kind(modern, newDll) == "Same",
                "owner metadata locates the required assets independently of build hashes");
            string baseline = Environment.GetEnvironmentVariable("SAILWIND_OWNER_BASELINE_DLL");
            if (!string.IsNullOrEmpty(baseline))
            {
                // Optional evidence run against the actual earlier p149 binary, not a mock decoder.
                var old = System.Reflection.Assembly.LoadFile(Path.GetFullPath(baseline));
                var oldManifest = old.GetType(manifestType.FullName, true);
                var oldCatalog = old.GetType(cat.FullName, true);
                object previous = Decode(oldManifest, modernBytes);
                var oldSettings = (Array)oldManifest.GetField("Settings").GetValue(previous);
                Assert(oldSettings.Length == 1, "older decoder accepts the same 107 wire and preserves the unknown metadata");
                var local = Array.CreateInstance(oldSettings.GetType().GetElementType(), 1);
                var row = oldSettings.GetValue(0);
                object different = Activator.CreateInstance(row.GetType());
                foreach (string field in new[] { "Guid", "Section", "Key" })
                    row.GetType().GetField(field).SetValue(different, row.GetType().GetField(field).GetValue(row));
                row.GetType().GetField("Value").SetValue(different, "unknown");
                local.SetValue(different, 0);
                var diffs = (System.Collections.IList)oldCatalog.GetMethod("CompareSettings").Invoke(null, new object[] { oldSettings, local });
                Assert(diffs.Count == 0, "actual older comparator disregards the unknown row rather than demanding a config");
                oldManifest.GetField("Settings").SetValue(previous, Array.CreateInstance(row.GetType(), 0));
                var legacy = Decode(manifestType, Bytes(oldManifest, previous));
                Assert(Kind(legacy, oldDll) == "Different" && Kind(legacy, newDll) == "Different",
                    "new client refuses ambiguous package from actual older sender");
            }
            settingsField.SetValue(manifest, Array.CreateInstance(settingType, 0));
            object noProof = Decode(manifestType, Bytes(manifestType, manifest));
            Assert(Kind(noProof, newDll) == "Different", "legacy ambiguity cannot be guessed from the guest DLL name");
            var claimed = (Array)settings; var witness = claimed.GetValue(0);
            witness.GetType().GetField("Value").SetValue(witness, new string('A', 64));
            settingsField.SetValue(manifest, claimed);
            Assert(Kind(Decode(manifestType, Bytes(manifestType, manifest)), newDll) == "Different",
                "invalid owner proof must not silently fall back");
            var duplicate = Array.CreateInstance(settingType, 2);
            duplicate.SetValue(witness, 0); duplicate.SetValue(witness, 1);
            settingsField.SetValue(manifest, duplicate);
            Assert(Kind(Decode(manifestType, Bytes(manifestType, manifest)), newDll) == "Different",
                "duplicate proof cannot select a fallback owner");

            // A legacy offer with exactly one possible DLL+bundle owner can still be compared.
            string soleDll = Path.Combine(host, "Unambiguous", "sub", "Owner.dll");
            string soleAsset = Path.Combine(Path.GetDirectoryName(soleDll), bundle);
            Directory.CreateDirectory(Path.GetDirectoryName(soleAsset));
            File.WriteAllText(soleDll, "dll"); File.WriteAllText(soleAsset, "bundle");
            File.WriteAllText(Path.Combine(host, "Unambiguous", "SeparateDependency.dll"), "same dependency");
            CopyDir(Path.Combine(host, "Unambiguous"), Path.Combine(client, "Unambiguous"));
            object unique = cat.GetMethod("Build").Invoke(null, new object[] { host, Loaded(soleDll), null, null });
            listAsArray.SetValue(((System.Collections.IList)unique)[0], 0);
            settingsField.SetValue(manifest, Array.CreateInstance(settingType, 0));
            Assert(Kind(Decode(manifestType, Bytes(manifestType, manifest)), soleDll) == "Same",
                "unambiguous old inventory with unrelated dependency remains compatible");
        }));
        test("Compat rules: actual host owner cannot be confused with a stale package", () => WithDirs((host, client, staging) => {
            foreach (var spec in new[] {
                Tuple.Create("com.larsonlogistics.sailwind.navsuite", "navigation_suite_assets"),
                Tuple.Create("com.raddude.climate", "Assets/meteorology_tools"),
                Tuple.Create("com.raddude.randomencounters", "Assets/wreckage_bundle"),
                Tuple.Create("com.raddude.betterfishing", "Assets/tools_bundle"),
                Tuple.Create("com.winter.leopard", "leopard") })
            {
                string pkg = spec.Item1;
                string oldDll = Path.Combine(host, pkg, "old", "Old.dll");
                string newDll = Path.Combine(host, pkg, "new", "New.dll");
                string oldBundle = Path.Combine(Path.GetDirectoryName(oldDll), spec.Item2);
                string newBundle = Path.Combine(Path.GetDirectoryName(newDll), spec.Item2);
                Directory.CreateDirectory(Path.GetDirectoryName(oldBundle));
                Directory.CreateDirectory(Path.GetDirectoryName(newBundle));
                File.WriteAllText(oldDll, "old"); File.WriteAllText(newDll, "new");
                File.WriteAllText(oldBundle, "old bundle"); File.WriteAllText(newBundle, "new bundle");
                File.WriteAllText(Path.Combine(host, pkg, "new", "Dependency.dll"), "same dependency");
                CopyDir(Path.Combine(host, pkg), Path.Combine(client, pkg));
                var hp = new LoadedPlugin { Guid = spec.Item1, Version = "1", Location = newDll };
                var cp = new LoadedPlugin { Guid = hp.Guid, Version = "1", Location = oldDll.Replace(host, client) };
                var mods = ModCatalog.Build(host, new[] { hp }, null, null);
                Assert(ModCatalog.Compare(mods, client, new[] { cp }).Single().Kind == ModDiffKind.Same,
                    "same-version loaded plugin and bundle can differ: " + spec.Item1);
                cp.Location = newDll.Replace(host, client);
                Assert(ModCatalog.Compare(mods, client, new[] { cp }).Single().Kind == ModDiffKind.Same, "valid matching loaded owner with stale copies and same-directory dependency");
                File.Delete(newBundle);
                mods = ModCatalog.Build(host, new[] { hp }, null, null);
                cp.Location = oldDll.Replace(host, client);
                Assert(ModCatalog.Compare(mods, client, new[] { cp }).Single().Kind == ModDiffKind.Different,
                    "an existing stale bundle cannot replace a missing actual host asset");
            }
        }));
        test("Compat rules: built edition checks playable bundle presence independently of bytes", () => WithDirs((host, client, staging) => {
            var dll = System.Reflection.Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
            var type = dll.GetType("SailwindCoop.Sync.LoadedPlugin", true);
            var cat = dll.GetType("SailwindCoop.Sync.ModCatalog", true);
            foreach (var spec in new[] {
                Tuple.Create("com.larsonlogistics.sailwind.navsuite", "navigation_suite_assets"),
                Tuple.Create("com.raddude.climate", "Assets/meteorology_tools"),
                Tuple.Create("com.raddude.randomencounters", "Assets/wreckage_bundle"),
                Tuple.Create("com.raddude.betterfishing", "Assets/tools_bundle"),
                Tuple.Create("com.winter.leopard", "leopard") })
            {
                Array Load(string dir, string package)
                {
                    string location = Path.Combine(dir, package, "Nested", "Mod.dll");
                    string bundle = Path.Combine(Path.GetDirectoryName(location), spec.Item2);
                    Directory.CreateDirectory(Path.GetDirectoryName(bundle)); File.WriteAllText(location, "dll");
                    File.WriteAllText(bundle, "main");
                    var item = Activator.CreateInstance(type);
                    type.GetField("Guid").SetValue(item, spec.Item1); type.GetField("Version").SetValue(item, "1");
                    type.GetField("Location").SetValue(item, location);
                    var arr = Array.CreateInstance(type, 1); arr.SetValue(item, 0); return arr;
                }
                var hp = Load(host, "Package"); var cp = Load(client, "Renamed");
                File.WriteAllText(Path.Combine(host, "Package", "Dependency.dll"), "same dependency");
                File.WriteAllText(Path.Combine(client, "Renamed", "Dependency.dll"), "same dependency");
                var listing = cat.GetMethod("Build").Invoke(null, new object[] { host, hp, null, null });
                string KindFromDll()
                {
                    var diffs = (System.Collections.IList)cat.GetMethod("Compare").Invoke(null, new object[] { listing, client, cp });
                    return diffs[0].GetType().GetField("Kind").GetValue(diffs[0]).ToString();
                }
                Assert(KindFromDll() == "Same", "nested matching package from built edition");
                string root = Path.Combine(client, "Renamed");
                string decoy = Path.Combine(root, spec.Item2); Directory.CreateDirectory(Path.GetDirectoryName(decoy)); File.WriteAllText(decoy, "main");
                File.WriteAllText(Path.Combine(root, "Nested", spec.Item2), "diff");
                Assert(KindFromDll() == "Same", "modified DLL-relative asset is present");
                File.WriteAllText(Path.Combine(root, "Nested", spec.Item2), "main");
                string actual = Path.Combine(root, "Active", "Mod.dll");
                Directory.CreateDirectory(Path.GetDirectoryName(actual)); File.WriteAllText(actual, "bad");
                string actualAsset = Path.Combine(Path.GetDirectoryName(actual), spec.Item2);
                Directory.CreateDirectory(Path.GetDirectoryName(actualAsset)); File.WriteAllText(actualAsset, "main");
                type.GetField("Location").SetValue(cp.GetValue(0), actual);
                Assert(KindFromDll() == "Same", "loaded DLL can differ in content");
                File.WriteAllText(actual, "dll");
                File.WriteAllText(Path.Combine(root, "Nested", "Mod.dll"), "old");
                Assert(KindFromDll() == "Same", "matching loaded owner may reside at another location despite a stale nominal DLL");
                File.WriteAllText(Path.Combine(root, "Dependency.dll"), "bad");
                Assert(KindFromDll() == "Same", "dependency bytes are ignored");
                File.Delete(Path.Combine(root, "Dependency.dll"));
                Assert(KindFromDll() == "Different", "missing dependency still blocks");
            }
        }));
        foreach (var spec in new[]
        {
            Tuple.Create("com.larsonlogistics.sailwind.navsuite", "navigation_suite_assets"),
            Tuple.Create("com.raddude.climate", "Assets/meteorology_tools"),
            Tuple.Create("com.raddude.randomencounters", "Assets/wreckage_bundle"),
            Tuple.Create("com.raddude.betterfishing", "Assets/tools_bundle"),
            Tuple.Create("com.winter.leopard", "leopard"),
        })
        test("Compat rules: required playable bundle " + spec.Item1, () => WithDirs((host, client, staging) => {
            var hp = new LoadedPlugin { Guid = spec.Item1, Version = "1.0", Location = Path.Combine(host, "Package", "Mod.dll") };
            var cp = new LoadedPlugin { Guid = spec.Item1, Version = "1.0", Location = Path.Combine(client, "Renamed", "Mod.dll") };
            string hb = Path.Combine(Path.GetDirectoryName(hp.Location), spec.Item2);
            string cb = Path.Combine(Path.GetDirectoryName(cp.Location), spec.Item2);
            Directory.CreateDirectory(Path.GetDirectoryName(hb));
            File.WriteAllText(hp.Location, "dll");
            File.WriteAllText(hb, "asset-a");
            File.WriteAllText(Path.Combine(host, "Package", "cosmetic.txt"), "optional");
            CopyDir(Path.Combine(host, "Package"), Path.Combine(client, "Renamed"));
            var mods = ModCatalog.Build(host, new[] { hp }, null, null);
            bool Identical() => ModCatalog.AreModListsIdentical(true, null,
                ModCatalog.Compare(mods, client, new[] { cp }), null);
            File.WriteAllText(Path.Combine(client, "Renamed", "cosmetic.txt"), "local-only");
            Assert(Identical(), "matching playable content in renamed package; decorations do not gate");
            if (spec.Item1 == ModCatalog.BetterFishingGuid)
                Assert(BetterFishingLureContract.IsQualifiedToolsBundle(cb), "nonempty lure bundle is present");
            File.WriteAllText(cb, "different-length");
            Assert(Identical(), "bundle length does not gate admission");
            File.WriteAllText(cb, "asset-b");
            Assert(Identical(), "bundle bytes do not gate admission: " + spec.Item2);
            File.Delete(cb);
            Assert(!Identical(), "missing client bundle");
            File.WriteAllText(cb, "asset-a");
            // A harmless file the transfer cannot offer must not hide the required playable witness.
            File.WriteAllText(Path.Combine(host, "Package", " optional-decoration"), "x");
            mods = ModCatalog.Build(host, new[] { hp }, null, null);
            Assert(!mods.Single().Complete && Identical(), "comparison-only entry retains the playable bundle");
            File.Delete(hb);
            mods = ModCatalog.Build(host, new[] { hp }, null, null);
            Assert(!Identical(), "missing host bundle");
            File.Delete(cb);
            Assert(!Identical(), "missing on both does not make a playable package");
            // A loose DLL may still load its assets in plugins/. Never share that common folder.
            hp.Location = Path.Combine(host, "Loose.dll");
            File.WriteAllText(hp.Location, "dll");
            string loose = Path.Combine(host, spec.Item2);
            Directory.CreateDirectory(Path.GetDirectoryName(loose)); File.WriteAllText(loose, "asset-a");
            File.WriteAllText(cb, "asset-a"); mods = ModCatalog.Build(host, new[] { hp }, null, null);
            Assert(!mods.Single().Complete && ModPathRules.Validate(mods.Single()) == null && Identical(), "loose package compares but cannot be distributed");
        }));

        foreach (var spec in new[] {
            Tuple.Create("com.raddude.randomencounters", "Encounter Generation Settings", "Chance an encounter occurs"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Generation Settings", "Minimum encounter chance time"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Generation Settings", "Variation in encounter chance time"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Settings", "Fog encounter duration"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Settings", "Fishing bonanza duration"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Settings", "Intense storm duration"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Types", "Enable flotsam encounters"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Types", "Control SeaLifeMod spawns"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Types", "Enable dense fog encounters"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Types", "Enable fishing bonanza encounters"),
            Tuple.Create("com.raddude.randomencounters", "Encounter Types", "Enable intense storm encounters"),
            Tuple.Create("com.raddude.hookshangmore", "Settings", "Knife hangs down"),
            Tuple.Create("DogEggz.TentandPlank", "Wood plank", "Plank weight"),
            Tuple.Create("DogEggz.TentandPlank", "Wood pole", "Pole weight"),
            Tuple.Create("DogEggz.TentandPlank", "Wood pallet", "Pallet must be nailed to snap cargo"),
            Tuple.Create("DogEggz.TentandPlank", "Wood pallet", "Cargo must be nailed to move with pallet"),
            Tuple.Create("fluffyjesus.sailwind.hanginghammock", "3 General", "PrefabIndex"),
        })
        test("Compat rules: shared config " + spec.Item3, () => {
            ModSetting Row(string value) => new ModSetting { Guid = spec.Item1, Section = spec.Item2, Key = spec.Item3, Value = value };
            Assert(ModCatalog.CompareSettings(new[] { Row("1") }, new[] { Row("2") }).Count == 1, "opposite settings missed");
            Assert(ModCatalog.CompareSettings(new[] { Row("true") }, new[] { Row("True") }).Count == 0, "equal settings");
        });

        test("Compat rules: Sea Life mismatch must not auto-release or forge rule digest", () => {
            List<ModSetting> BuildReSettings(string controlSeaLife) => new List<ModSetting>
            {
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Generation Settings", Key = "Chance an encounter occurs", Value = "60" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Generation Settings", Key = "Minimum encounter chance time", Value = "900" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Generation Settings", Key = "Variation in encounter chance time", Value = "300" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Settings", Key = "Fog encounter duration", Value = "300" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Settings", Key = "Fishing bonanza duration", Value = "300" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Settings", Key = "Intense storm duration", Value = "300" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = "Enable flotsam encounters", Value = "true" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = "Control SeaLifeMod spawns", Value = controlSeaLife },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = "Enable dense fog encounters", Value = "true" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = "Enable fishing bonanza encounters", Value = "true" },
                new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = "Enable intense storm encounters", Value = "true" },
            };

            var serverFalse = BuildReSettings("false");
            string serverDigest = ModCatalog.RuleDigest(ModCatalog.EncounterGuid, serverFalse);
            Assert(DedicatedManifestMeta.IsRuleDigest(serverDigest), "expected valid server RE digest");
            var offerList = new List<ModSetting>(serverFalse)
            {
                new ModSetting { Guid = DedicatedManifestMeta.MetaGuid, Section = DedicatedManifestMeta.Section,
                    Key = DedicatedManifestMeta.RuleProfileKey + ModCatalog.EncounterGuid, Value = serverDigest }
            };
            var offer = offerList.ToArray();

            // 1) Installed vendor with opposite ownership cannot be changed during admission.
            var local1 = BuildReSettings("true");
            string problem1 = ModCatalog.PreviewRuntimeServerSettings(offer, local1, seaLifeInstalled: true);
            Assert(problem1 != null && problem1.Contains("Control SeaLifeMod spawns = false") && problem1.Contains("restart"),
                "must request explicit config/restart, not schedule live Sea Life release during admission");
            Assert(ModCatalog.CompareSettings(offer, local1).Count == 1, "mismatch remains visible");
            Assert(ModCatalog.RuleDigest(ModCatalog.EncounterGuid, local1) != serverDigest, "digest must not claim ownership has been switched");
            Assert(ModCatalog.SettingValue(local1.ToArray(), ModCatalog.EncounterGuid, "Encounter Types", "Control SeaLifeMod spawns") == "true",
                "the installed mod's actual setting remains true");

            // 2) Stock client (true) without optional Sea Life installed -> harmless preview matches false.
            var local2 = BuildReSettings("true");
            Assert(ModCatalog.PreviewRuntimeServerSettings(offer, local2, seaLifeInstalled: false) == null,
                "no configuration change needed when Sea Life is absent");
            Assert(ModCatalog.CompareSettings(offer, local2).Count == 0, "expected zero diffs when Sea Life is absent");
            Assert(ModCatalog.RuleDigest(ModCatalog.EncounterGuid, local2) == serverDigest, "expected matching rule digest when Sea Life is absent");

            // 3) Matching false remains transparent on subsequent joins.
            var local3 = BuildReSettings("false");
            Assert(ModCatalog.PreviewRuntimeServerSettings(offer, local3, seaLifeInstalled: true) == null &&
                ModCatalog.CompareSettings(offer, local3).Count == 0 && ModCatalog.RuleDigest(ModCatalog.EncounterGuid, local3) == serverDigest,
                "matching ownership needs no action");

            // 4) The opposite mismatch requires restart too; matching true is unaffected.
            var serverTrue = BuildReSettings("true").ToArray();
            var local4 = BuildReSettings("false");
            string problem4 = ModCatalog.PreviewRuntimeServerSettings(serverTrue, local4, seaLifeInstalled: true);
            Assert(problem4 != null && problem4.Contains("Control SeaLifeMod spawns = true") && problem4.Contains("restart") &&
                ModCatalog.CompareSettings(serverTrue, local4).Count == 1, "opposite mismatch remains visible with explicit restart");
            var absent4 = BuildReSettings("false");
            Assert(ModCatalog.PreviewRuntimeServerSettings(serverTrue, absent4, seaLifeInstalled: false) == null &&
                ModCatalog.CompareSettings(serverTrue, absent4).Count == 0 &&
                ModCatalog.RuleDigest(ModCatalog.EncounterGuid, absent4) == ModCatalog.RuleDigest(ModCatalog.EncounterGuid, serverTrue),
                "the control setting is also a no-op when Sea Life is absent and server wants true");
            var local5 = BuildReSettings("true");
            Assert(ModCatalog.PreviewRuntimeServerSettings(serverTrue, local5, seaLifeInstalled: true) == null &&
                ModCatalog.CompareSettings(serverTrue, local5).Count == 0, "server=true and matching client are unaffected");

            // 5) An older/no-config offer must not invent an ownership change.
            var local6 = BuildReSettings("true");
            Assert(ModCatalog.PreviewRuntimeServerSettings(Array.Empty<ModSetting>(), local6, seaLifeInstalled: true) == null &&
                ModCatalog.SettingValue(local6.ToArray(), ModCatalog.EncounterGuid, "Encounter Types", "Control SeaLifeMod spawns") == "true",
                "missing remote setting leaves local ownership alone");
        });

        test("Sea Life prompt fits the actual two-line mod check scroll", () => Program.WithRuntimeAssembly(dll => {
            var sync = dll.GetType("SailwindCoop.Sync.ModSync", true);
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var format = sync.GetMethod("FormatRequiredProblemForScroll", Hidden);
            var wrap = sync.GetMethod("AppendWrappedScrollLines", Hidden);
            foreach (bool wanted in new[] { false, true })
            {
                string goal = wanted ? "true" : "false";
                string setting = "Control SeaLifeMod spawns";
                var remote = new[] { new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = setting, Value = goal } };
                var local = new List<ModSetting> { new ModSetting { Guid = ModCatalog.EncounterGuid, Section = "Encounter Types", Key = setting, Value = wanted ? "false" : "true" } };
                string message = ModCatalog.PreviewRuntimeServerSettings(remote, local, seaLifeInstalled: true);
                var lines = new List<string>();
                string formatted = (string)format.Invoke(null, new object[] { message });
                wrap.Invoke(null, new object[] { lines, formatted, 47, 2 });
                string visible = string.Join(" ", lines);
                Assert(lines.Count == 2 && lines.All(line => line.Length <= 47 && !line.EndsWith("...")) &&
                    visible.Contains(setting + " = " + goal) && visible.Contains("restart game"),
                    "the complete setting and restart instruction must be visible: " + visible);
            }
        }));

        test("Sea Life requires fixed SeaLifeMod/assets bundle path", () => WithDirs((host, client, staging) => {
            const string guid = "com.yourname.sailwind.sealifeplugin", folder = "SeaLifeMod", asset = "assets";
            string hostFolder = Directory.CreateDirectory(Path.Combine(host, folder)).FullName;
            File.WriteAllText(Path.Combine(hostFolder, "SeaLifeMod.dll"), "same DLL");
            File.WriteAllText(Path.Combine(hostFolder, asset), "bundle");
            CopyDir(hostFolder, Path.Combine(client, "WrongFolder"));
            var hostPlugin = new LoadedPlugin { Guid = guid, Version = "0.1.20", Location = Path.Combine(hostFolder, "SeaLifeMod.dll") };
            var guestPlugin = new LoadedPlugin { Guid = guid, Version = "0.1.20", Location = Path.Combine(client, "WrongFolder", "SeaLifeMod.dll") };
            var hostMods = ModCatalog.Build(host, new[] { hostPlugin }, new string[0], null);
            ModDiff Compare() => ModCatalog.Compare(hostMods, client, new[] { guestPlugin }).Single();
            Assert(Compare().Kind == ModDiffKind.Different && Compare().Detail.Contains("missing asset bundle here: SeaLifeMod/assets"), "misplaced SeaLifeMod assets rejected");

            string guestBundle = Path.Combine(Directory.CreateDirectory(Path.Combine(client, folder)).FullName, asset);
            File.WriteAllText(guestBundle, "bundle");
            Assert(Compare().Kind == ModDiffKind.Same, "SeaLifeMod/assets accepted when present");

            // The mod reads plugins/SeaLifeMod/assets wherever its DLL is, so a loose DLL is fine.
            File.Delete(Path.Combine(client, "WrongFolder", asset));
            Assert(Compare().Kind == ModDiffKind.Same, "a DLL without its own copy of the bundle is accepted");
            guestPlugin.Location = Path.Combine("WrongFolder", "SeaLifeMod.dll");
            Assert(Compare().Kind == ModDiffKind.Same, "relative guest DLL path resolves against plugins");
            File.Copy(hostPlugin.Location, Path.Combine(host, "loose.dll"));
            hostPlugin.Location = "loose.dll";
            hostMods = ModCatalog.Build(host, new[] { hostPlugin }, new string[0], null);
            Assert(!hostMods.Single().Complete && ModPathRules.Validate(hostMods.Single()) == null &&
                Compare().Kind == ModDiffKind.Same, "a split host install compares without offering a partial install");
            File.Delete(Path.Combine(hostFolder, asset));
            File.WriteAllText(Path.Combine(host, asset), "wrong sibling");
            hostMods = ModCatalog.Build(host, new[] { hostPlugin }, new string[0], null);
            Assert(Compare().Kind == ModDiffKind.Different && Compare().Detail.Contains("on host"),
                "a DLL sibling must not stand in for the missing fixed host bundle");
        }));

        test("BoatColors coalesces by key, flushes early and discards stale updates on reset", () => Program.WithRuntimeAssembly(dll => {
            var type = dll.GetType("SailwindCoop.Sync.BoatColorsCompat", true);
            var packet = dll.GetType("SailwindCoop.Net.BoatColorStateMsg", true);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            object Call(string method, params object[] args) => type.GetMethod(method, flags).Invoke(null, args);
            object Queue(string key, float now)
            {
                object msg = Activator.CreateInstance(packet);
                packet.GetField("Key").SetValue(msg, key);
                Call("QueueColor", msg, now);
                return msg;
            }
            Queue("hull", 1f);
            var trim = Queue("trim", 1f);
            var newest = Queue("hull", 1.125f);
            Assert(Call("TakeDue", "hull", 1.25f) == null && Call("TakeDue", "trim", 1.25f) == trim, "per-key delay");
            Assert(Call("TakeDue", "hull", 1.375f) == newest && Call("TakeDue", "hull", 2f) == null, "last value once");
            var early = Queue("hull", 3f);
            Assert(Call("TakeDue", "hull", float.PositiveInfinity) == early, "flush bypasses the delay");
            Queue("hull", 4f);
            Call("Reset");
            Assert(Call("TakeDue", "hull", float.PositiveInfinity) == null && !(bool)Call("FlushPendingOutgoing"),
                "reset cannot emit or retain paint");
        }));

        test("Sail paint: a remote refit protects only that hull until its deadline", () => Program.WithRuntimeAssembly(dll => {
            var type = dll.GetType("SailwindCoop.Sync.SailCustomizationCompat", true);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var deadlines = (Dictionary<int, float>)type.GetField("RemoteRebuildUntil", flags).GetValue(null);
            bool Rebuilding(string key, float now) =>
                (bool)type.GetMethod("Rebuilding", flags).Invoke(null, new object[] { key, now });
            deadlines[10] = 12.5f;
            deadlines[100] = 13f;
            Assert(Rebuilding("10:1:2:0", 11f) && !Rebuilding("20:1:2:0", 11f), "unrelated local removal must go out");
            Assert(!Rebuilding("10:1:2:0", 12.5f) && Rebuilding("100:1:2:0", 12.5f), "independent deadlines");
            type.GetMethod("Reset", flags).Invoke(null, null);
            Assert(!Rebuilding("100:1:2:0", 12.5f), "session reset retires the remote refit");
        }));

        test("Sold sail keys match the complete hull slot in either native format", () => Program.WithRuntimeAssembly(dll => {
            var type = dll.GetType("SailwindCoop.Sync.SailCustomizationCompat", true);
            var method = type.GetMethod("IsVesselSailKey", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            bool Match(string key) => (bool)method.Invoke(null, new object[] { key, (ushort)10030 });
            Assert(Match("10030:1:233:0") && Match("10030/1/233/0"), "both vendor formats");
            Assert(!Match("10031:10030:233:0") && !Match("1003/1/10030/0") && !Match("10:1:233:10030"), "unrelated hulls stay intact");
            using var module = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var behaviour = module.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var calls = behaviour.Methods.Single(m => m.Name == "HandleVesselLifecycleState").Body.Instructions
                .Select(i => i.Operand as Mono.Cecil.MethodReference).Where(m => m != null && m.Name == "OnVesselSold")
                .Select(m => m.DeclaringType.Name).ToArray();
            Assert(calls.Contains("SailCustomizationCompat") && calls.Contains("SailDamageCompat"), "sale retires both client adapters");
        }));
        test("Paint delivery: empty adapter queues still wait for a recent send", () => Program.WithRuntimeAssembly(dll => {
            var type = dll.GetType("SailwindCoop.Sync.PaintDelivery", true);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            object Call(string method, params object[] args) => type.GetMethod(method, flags).Invoke(null, args);
            Assert(!(bool)Call("FlushPendingOutgoing"), "idle session");
            Call("NoteQueued", System.Diagnostics.Stopwatch.GetTimestamp());
            Assert((bool)Call("FlushPendingOutgoing"), "Tick already dequeued the paint before disconnect");
            Assert(!(bool)Call("FlushPendingOutgoing"), "only one wait on the menu-to-teardown path");
            long start = System.Diagnostics.Stopwatch.Frequency;
            Call("NoteQueued", start);
            Assert(!(bool)Call("TakeRecent", start * 2), "old paint must not delay exit");
            Call("NoteQueued", start);
            Call("Reset");
            Assert(!(bool)Call("TakeRecent", start), "next session starts clean");
        }));

        test("The last queued message is on the wire before the client socket closes", () => {
            string game = System.Reflection.Assembly.GetExecutingAssembly()
                .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(a => a.Key == "GameDir").Value;
            ResolveEventHandler resolver = (sender, request) => {
                string file = Path.Combine(game, "Sailwind_Data", "Managed", new System.Reflection.AssemblyName(request.Name).Name + ".dll");
                return File.Exists(file) ? System.Reflection.Assembly.LoadFrom(file) : null;
            };
            System.Reflection.MethodInfo wait;
            AppDomain.CurrentDomain.AssemblyResolve += resolver;
            try
            {
                wait = System.Reflection.Assembly.LoadFrom(ItemReliabilityTests.PluginPath())
                    .GetType("SailwindCoop.Runtime.DedicatedClientSession", true).GetMethods(
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                    .Single(m => m.Name == "WaitForQueuedSends");
            }
            finally { AppDomain.CurrentDomain.AssemblyResolve -= resolver; }
            for (int round = 0; round < 5; round++)
            {
                int received = 0;
                var hostEvents = new LiteNetLib.EventBasedNetListener();
                hostEvents.ConnectionRequestEvent += request => request.Accept();
                hostEvents.NetworkReceiveEvent += (from, reader, channel, method) => received += reader.GetByte();
                var host = new LiteNetLib.NetManager(hostEvents) { IPv6Enabled = false };
                var client = new LiteNetLib.NetManager(new LiteNetLib.EventBasedNetListener()) { IPv6Enabled = false };
                try
                {
                    Assert(host.Start(System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback, 0) && client.Start(), "sockets");
                    var peer = client.Connect("127.0.0.1", host.LocalPort, "");
                    bool Until(Func<bool> done)
                    {
                        for (int i = 0; i < 300 && !done(); i++)
                        {
                            host.PollEvents();
                            client.PollEvents();
                            System.Threading.Thread.Sleep(5);
                        }
                        return done();
                    }
                    Assert(Until(() => peer.ConnectionState == LiteNetLib.ConnectionState.Connected && host.ConnectedPeersCount == 1), "connected");
                    peer.Send(new byte[] { 7 }, LiteNetLib.DeliveryMethod.ReliableOrdered);
                    wait.Invoke(null, new object[] { client, peer });
                    client.Stop();
                    Assert(Until(() => received != 0) && received == 7, "round " + round + ": message lost by Stop");
                }
                finally { client.Stop(); host.Stop(); }
            }
        });

        test("Scene reload restores only surviving empty third-party prefab slots", () => {
            var dll = System.Reflection.Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
            var type = dll.GetType("SailwindCoop.Sync.PrefabsDirectoryPatches", true);
            var plan = type.GetMethod("PlanThirdPartyRestore", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert(plan != null, "PlanThirdPartyRestore method exists");
            var result = (int[])plan.Invoke(null, new object[] {
                new[] { 640, 641, 900, 900, 20390, 24560, 450, 999 },
                (Func<int, bool>)(id => id != 999),           // 999 destroyed on reload
                (Func<int, bool>)(id => id == 24560),         // 24560 managed by SharedPrefabRegistry
                (Func<int, bool>)(id => id != 450),           // 450 re-registered by its own mod
            });
            Assert(result.SequenceEqual(new[] { 640, 641, 900, 20390 }),
                "expected surviving empty slots 640,641,900,20390; got " + string.Join(",", result));
            var again = (int[])plan.Invoke(null, new object[] {
                result.Concat(new[] { -1, 0, 900 }).ToArray(),
                (Func<int, bool>)(id => id != 641),
                (Func<int, bool>)(id => id == 900),
                (Func<int, bool>)(id => id != 20390),
            });
            Assert(again.SequenceEqual(new[] { 640 }), "second reload must revalidate liveness, ownership and conflicts");
        });

        test("Towable Boats: a cloned tug lets go of the hull its template tows, on both clone paths", () => {
            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                string[] Calls(string type, string method) => plugin.MainModule.Types.Single(t => t.Name == type)
                    .Methods.Single(m => m.Name == method).Body.Instructions
                    .Select(i => (i.Operand as Mono.Cecil.MethodReference)?.Name).Where(n => n != null).ToArray();
                var strip = Calls("NpcBoatPatches", "StripInheritedTowableSets");
                // MoorTo sets these on the tug's cleat; Unity keeps the outside hull reference in the copy.
                foreach (string setter in new[] { "set_connectedBody", "set_anchor", "set_spring", "set_enabled" })
                    Assert(strip.Contains(setter), "a copied towing spring keeps its " + setter.Substring(4));
                foreach (string path in new[] { "CloneFromPrototype", "CloneTemplateCore" })
                {
                    var calls = Calls("DynamicBoatCloneManager", path);
                    int cleaned = Array.IndexOf(calls, "StripInheritedTowableSets");
                    Assert(cleaned >= 0 && cleaned < Array.LastIndexOf(calls, "SetActive"), path + " must clean the copy before waking it");
                }
            }
        });
        test("Shattered Seas requires the fixed bundle path and accepts changed bytes", () => WithDirs((host, client, staging) => {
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
            Assert(Compare().Kind == ModDiffKind.Same, "modified boat bundle is present");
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
                "islandCoords.json", "islandCoords_prev.json", "scrambled-seas-12345.xml", "scrambled-seas-12345.json" }))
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

        test("mod download protects hidden DLLs at commit even if the missing mod uses a different folder", () => WithDirs((host, client, staging) => {
            var mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            var wanted = mods.Select((m, i) => new KeyValuePair<int, ModEntry>(i, m));
            using var download = new ModDownload(staging, client, wanted);
            Transfer(download, host, mods, null);
            string path = Path.Combine(client, "Hidden.dll");
            File.WriteAllText(path, "hidden");
            var hidden = new ModSessionFilter.SuppressedPluginLocation { Guid = mods[1].Plugins[0].Guid, FullPath = path };
            ModSessionFilter.PublishActivation(true, "Test", new[] { hidden.Guid }, new[] { hidden }, null);
            try
            {
                Assert(ModCatalog.UnloadedDiskCollisionProblem(mods[1], client) != null, "must reject hidden GUID during planning");
                ExpectFailure(() => download.Commit("host"));
                Assert(!download.AnyCommitted && File.ReadAllText(path) == "hidden", "validate all targets before moving any DLL");
            }
            finally { ModSessionFilter.PublishActivation(false, "", null, null, null); }
        }));

        test("mod download rejects corrupt or tampered transfers and leaves plugins untouched", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            var wanted = mods.Select((m, i) => new KeyValuePair<int, ModEntry>(i, m)).ToList();

            foreach (string fault in new[] { "flip", "dup", "short", "refused", "wrong-file", "extra" })
            {
                using (var download = new ModDownload(staging, client, wanted))
                {
                    ExpectFailure(() => Transfer(download, host, mods, fault));
                    ExpectFailure(() => download.Commit("host"));
                }
                Assert(!Directory.Exists(staging), fault + ": staging left behind");
                Assert(Directory.GetFileSystemEntries(client).Length == 0, fault + ": something was installed");
            }

            // A manifest whose hash differs from the host file contents must be rejected.
            mods[0].Files[0].Hash = new byte[32];
            using (var download = new ModDownload(staging, client, wanted))
            {
                ExpectFailure(() => Transfer(download, host, mods, null));
                ExpectFailure(() => download.Commit("host"));
            }
            Assert(!Directory.Exists(staging), "manifest-hash: staging left behind");
            Assert(Directory.GetFileSystemEntries(client).Length == 0, "different manifest hash must block installation");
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

        test("mod download detects single-file target collisions and isolates stale retries by TransferId", () => WithDirs((host, client, staging) => {
            List<ModEntry> mods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);
            ModEntry lone = mods[0];
            var duplicateSingle = new ModEntry { Folder = "", Complete = true, Plugins = lone.Plugins,
                Files = new[] { new ModListFile { Path = lone.Files[0].Path.ToUpperInvariant(), Size = lone.Files[0].Size, Hash = lone.Files[0].Hash } } };
            using (var download = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, lone), new KeyValuePair<int, ModEntry>(1, duplicateSingle) }))
            {
                byte[] bytes = File.ReadAllBytes(Path.Combine(host, "Lone.dll"));
                Assert(download.TryNext(out ushort m0, out ushort f0, out ushort t0) && m0 == 0 && f0 == 0, "first single file");
                Assert(download.TryNext(out ushort m1, out ushort f1, out ushort t1) && m1 == 1 && f1 == 0 && t1 != t0, "second pipelined single file");
                Assert(!download.TryNext(out _, out _, out _), "pipeline exhausted");
                Assert(!download.OnChunk(m0, f0, t0, ModFileEncoding.Raw, 0, bytes), "file 0 chunk");
                Assert(download.OnEnd(m0, f0, t0, true, ModFileEncoding.Raw, 1), "file 0 end");
                Assert(!download.OnChunk(m1, f1, t1, ModFileEncoding.Raw, 0, bytes), "file 1 chunk");
                Assert(download.OnEnd(m1, f1, t1, true, ModFileEncoding.Raw, 1), "file 1 end");
                Assert(download.IsComplete, "finished");
                ExpectFailure(() => download.Commit("host"));
            }
            Assert(Directory.GetFileSystemEntries(client).Length == 0, "colliding single-file mods installed something");

            // Retry resilience: retired TransferIds from a cancelled attempt are ignored cleanly,
            // while unrequested TransferIds fail immediately; out-of-order chunks + early End succeed.
            ModEntry sea = mods[1];
            var retired = new HashSet<ushort>();
            ushort nextTid;
            using (var first = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(1, sea) }, startTransferId: 10))
            {
                while (first.TryNext(out _, out _, out _)) { }
                first.CollectRequestedTransferIds(retired);
                nextTid = first.NextTransferId;
            }
            Assert(retired.Count == 3 && retired.Contains(10) && nextTid == 13, "retired transfer ids");

            using (var download = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(1, sea) }, startTransferId: nextTid))
            {
                var reqs = new List<Tuple<ushort, ushort, ushort>>();
                while (download.TryNext(out ushort m, out ushort f, out ushort t))
                    reqs.Add(Tuple.Create(m, f, t));
                Assert(reqs.Count == 3, "all 3 SeaLife files pipelined");

                // Retired packets from the cancelled attempt (TransferId 10..12) are silently ignored.
                Assert(!download.TryOnChunk(1, 0, 10, ModFileEncoding.Raw, 0, new byte[] { 1 }, retired, out _), "stale retired chunk");
                Assert(!download.TryOnEnd(1, 0, 10, false, ModFileEncoding.Raw, 0, retired, out _), "stale retired refused end");
                Assert(!download.TryOnEnd(1, 1, 11, true, ModFileEncoding.Raw, 3, retired, out _), "stale retired ok end");

                // Foreign unrequested TransferId must fail immediately.
                ExpectFailure(() => download.TryOnChunk(1, 0, 999, ModFileEncoding.Raw, 0, new byte[] { 1 }, retired, out _));
                ExpectFailure(() => download.TryOnEnd(1, 0, 999, false, ModFileEncoding.Raw, 0, retired, out _));

                // Deliver file 1 chunks out-of-order with End arriving BEFORE chunk 0!
                var r1 = reqs[1];
                using (var upload = new ModUpload(Path.Combine(host, "SeaLife", "data", "assets"), sea.Files[1], r1.Item1, r1.Item2, r1.Item3))
                {
                    var chunks = new List<byte[]>();
                    while (!upload.Done) chunks.Add(upload.NextChunk(out _));
                    Assert(chunks.Count >= 3, "multi-chunk asset");
                    Assert(download.TryOnChunk(r1.Item1, r1.Item2, r1.Item3, upload.Encoding, 2, chunks[2], retired, out bool done2) && !done2, "chunk 2 buffered");
                    Assert(download.TryOnEnd(r1.Item1, r1.Item2, r1.Item3, true, upload.Encoding, chunks.Count, retired, out bool doneEnd) && !doneEnd, "early end waits for missing chunks");
                    Assert(download.TryOnChunk(r1.Item1, r1.Item2, r1.Item3, upload.Encoding, 1, chunks[1], retired, out bool done1) && !done1, "chunk 1 buffered");
                    Assert(download.TryOnChunk(r1.Item1, r1.Item2, r1.Item3, upload.Encoding, 0, chunks[0], retired, out bool done0) && done0, "chunk 0 completes out-of-order file");
                }

                // Deliver file 0 and empty file 2.
                var r0 = reqs[0];
                using (var upload0 = new ModUpload(Path.Combine(host, "SeaLife", "SeaLife.dll"), sea.Files[0], r0.Item1, r0.Item2, r0.Item3))
                {
                    while (!upload0.Done)
                    {
                        byte[] d = upload0.NextChunk(out int idx);
                        download.TryOnChunk(r0.Item1, r0.Item2, r0.Item3, upload0.Encoding, idx, d, retired, out _);
                    }
                    Assert(download.TryOnEnd(r0.Item1, r0.Item2, r0.Item3, true, upload0.Encoding, upload0.ChunksSent, retired, out bool done0) && done0, "file 0 end");
                }
                var r2 = reqs[2];
                Assert(download.TryOnEnd(r2.Item1, r2.Item2, r2.Item3, true, ModFileEncoding.Raw, 0, retired, out bool doneEmpty) && doneEmpty, "empty file end");

                Assert(download.IsComplete, "all sea files done");
                Assert(download.ReceivedBytes == download.TotalBytes, "byte count after out-of-order completion");
                List<string> installed = download.Commit("host");
                Assert(installed.SequenceEqual(new[] { "SeaLife" }), "commit after stale isolation");
            }
        }));

        test("mod transfer compresses compressible files, falls back to raw, rejects corrupt frames, and reuses unchanged local files on update", () => WithDirs((host, client, staging) => {
            string hostDir = Directory.CreateDirectory(Path.Combine(host, "BigMod")).FullName;
            // 1) Multi-block mixed file (> 256 KB): compressible first block + incompressible second block + compressible tail.
            byte[] mixed = new byte[ModLimits.FrameBlockBytes * 2 + 12345];
            for (int i = 0; i < ModLimits.FrameBlockBytes; i++) mixed[i] = (byte)((i / 17) & 0x0F);
            byte[] randBlock = Bytes(ModLimits.FrameBlockBytes, 777);
            Buffer.BlockCopy(randBlock, 0, mixed, ModLimits.FrameBlockBytes, randBlock.Length);
            for (int i = ModLimits.FrameBlockBytes * 2; i < mixed.Length; i++) mixed[i] = (byte)'A';
            File.WriteAllBytes(Path.Combine(hostDir, "BigMod.dll"), mixed);

            // 2) Incompressible PNG (skipped by extension -> Raw) and >256 KB random binary (probe fallback -> Raw + direct stream tail).
            byte[] png = Bytes(40000, 123);
            byte[] randomBin = Bytes(ModLimits.FrameBlockBytes + 40000, 456);
            File.WriteAllBytes(Path.Combine(hostDir, "icon.png"), png);
            File.WriteAllBytes(Path.Combine(hostDir, "packed.bundle"), randomBin);

            var hostPlugins = new[]
            {
                new LoadedPlugin { Guid = "com.test.bigmod", Name = "BigMod", Version = "2.0", Location = Path.Combine(hostDir, "BigMod.dll") },
            };
            List<ModEntry> hostMods = ModCatalog.Build(host, hostPlugins, Array.Empty<string>(), null);
            Assert(hostMods.Count == 1 && hostMods[0].Files.Length == 3, "expected 3 files");

            // Check per-file encoding decisions directly.
            ModEntry entry = hostMods[0];
            using (var uDll = new ModUpload(Path.Combine(hostDir, "BigMod.dll"), entry.Files.Single(f => f.Path == "BigMod.dll"), 0, 0, 1))
                Assert(uDll.Encoding == ModFileEncoding.FramedDeflate, "mixed compressible DLL must use FramedDeflate");
            using (var uPng = new ModUpload(Path.Combine(hostDir, "icon.png"), entry.Files.Single(f => f.Path == "icon.png"), 0, 1, 2))
                Assert(uPng.Encoding == ModFileEncoding.Raw, "PNG must stay Raw");
            using (var uBin = new ModUpload(Path.Combine(hostDir, "packed.bundle"), entry.Files.Single(f => f.Path == "packed.bundle"), 0, 2, 3))
                Assert(uBin.Encoding == ModFileEncoding.Raw, "incompressible >256 KB bundle must auto-fallback to Raw");

            // Fresh download verifies wire savings and exact byte fidelity (including >256 KB Raw fallback).
            using (var dl = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, entry) }))
            {
                Transfer(dl, host, hostMods, null);
                Assert(dl.WireBytesReceived < dl.TotalBytes * 80 / 100,
                    "expected significant compression savings, got wire=" + dl.WireBytesReceived + " raw=" + dl.TotalBytes);
                Assert(dl.ReceivedBytes == dl.TotalBytes && dl.ReusedBytes == 0, "fresh download totals");
                dl.Commit("host");
            }
            Assert(File.ReadAllBytes(Path.Combine(client, "BigMod", "BigMod.dll")).SequenceEqual(mixed), "mixed DLL round-trip mismatch");
            Assert(File.ReadAllBytes(Path.Combine(client, "BigMod", "icon.png")).SequenceEqual(png), "PNG round-trip mismatch");
            Assert(File.ReadAllBytes(Path.Combine(client, "BigMod", "packed.bundle")).SequenceEqual(randomBin), "bundle round-trip mismatch");

            // Update where only BigMod.dll changed while icon.png and packed.bundle are unchanged -> reuse them locally!
            byte[] dllV2 = new byte[mixed.Length];
            Buffer.BlockCopy(mixed, 0, dllV2, 0, mixed.Length);
            dllV2[0] ^= 0x55;
            File.WriteAllBytes(Path.Combine(hostDir, "BigMod.dll"), dllV2);
            hostPlugins[0].Version = "2.1";
            List<ModEntry> hostModsV2 = ModCatalog.Build(host, hostPlugins, Array.Empty<string>(), null);
            var localPlugins = new List<LoadedPlugin>
            {
                new LoadedPlugin { Guid = "com.test.bigmod", Name = "BigMod", Version = "2.0", Location = Path.Combine(client, "BigMod", "BigMod.dll") },
            };
            ModDiff diff = ModCatalog.Compare(hostModsV2, client, localPlugins).Single();
            Assert(diff.Kind == ModDiffKind.Different, "expected Different");
            Assert(ModUpdateResolver.TryResolveUpdateTarget(diff, client, localPlugins, Array.Empty<string>(), out ModDownloadPlan updatePlan, out string err), "resolve update: " + err);

            using (var dl = new ModDownload(staging, client, new[] { updatePlan }))
            {
                Assert(dl.ReusedFileCount == 2 && dl.ReusedBytes == png.Length + randomBin.Length,
                    "expected 2 unchanged assets reused locally, got count=" + dl.ReusedFileCount + " bytes=" + dl.ReusedBytes);
                Assert(dl.TotalBytes == dllV2.Length, "only updated DLL should remain to download");
                Transfer(dl, host, hostModsV2, null);
                Assert(dl.ReceivedBytes == dllV2.Length, "only updated DLL downloaded over wire");
                dl.Commit("host");
            }
            Assert(File.ReadAllBytes(Path.Combine(client, "BigMod", "BigMod.dll")).SequenceEqual(dllV2), "updated DLL bytes");
            Assert(File.ReadAllBytes(Path.Combine(client, "BigMod", "icon.png")).SequenceEqual(png), "reused PNG bytes");
            Assert(File.ReadAllBytes(Path.Combine(client, "BigMod", "packed.bundle")).SequenceEqual(randomBin), "reused bundle bytes");

            // 100% locally reused update (every file already matches on disk) needs 0 network requests.
            using (var dl = new ModDownload(staging, client, new[] { updatePlan }))
            {
                Assert(dl.ReusedFileCount == 3 && dl.TotalBytes == 0 && dl.IsComplete, "100% local reuse must complete immediately");
                Assert(!dl.TryNext(out _, out _, out _), "no network requests needed when fully reused");
            }

            // Deflate over-expansion (real DeflateStream hitting _eofProbe), under-expansion, and truncated frame checks.
            byte[] BuildFramed(byte[] rawPayload, int claimedRawLen)
            {
                using var ms = new MemoryStream();
                using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    ds.Write(rawPayload, 0, rawPayload.Length);
                byte[] comp = ms.ToArray();
                byte[] frame = new byte[8 + comp.Length];
                BitConverter.GetBytes(comp.Length).CopyTo(frame, 0);
                BitConverter.GetBytes(claimedRawLen).CopyTo(frame, 4);
                Buffer.BlockCopy(comp, 0, frame, 8, comp.Length);
                return frame;
            }
            using (var dl = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, hostModsV2[0]) }))
            {
                Assert(dl.TryNext(out ushort mod, out ushort file, out ushort tid), "over-expand target");
                // Valid Deflate stream producing 600 bytes while frame claims 500 -> rejected by _eofProbe!
                byte[] overExpand = BuildFramed(new byte[600], 500);
                ExpectFailure(() => dl.OnChunk(mod, file, tid, ModFileEncoding.FramedDeflate, 0, overExpand));
            }
            using (var dl = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, hostModsV2[0]) }))
            {
                Assert(dl.TryNext(out ushort mod, out ushort file, out ushort tid), "under-expand target");
                // Valid Deflate stream producing 400 bytes while frame claims 500 -> rejected!
                byte[] underExpand = BuildFramed(new byte[400], 500);
                ExpectFailure(() => dl.OnChunk(mod, file, tid, ModFileEncoding.FramedDeflate, 0, underExpand));
            }
            using (var dl = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, hostModsV2[0]) }))
            {
                Assert(dl.TryNext(out ushort mod, out ushort file, out ushort tid), "header limit target");
                byte[] badFrame = new byte[12];
                badFrame[0] = 4; badFrame[4] = 0xFF; badFrame[5] = 0xFF; badFrame[6] = 0xFF; badFrame[7] = 0x01;
                ExpectFailure(() => dl.OnChunk(mod, file, tid, ModFileEncoding.FramedDeflate, 0, badFrame));
            }

            // Empty file with TotalChunks > 0 fails fast, and TransferId wraparound (65535 -> 1) skips 0 and retired IDs.
            var emptyEntry = new ModEntry
            {
                Folder = "EmptyOnly",
                Complete = true,
                Plugins = new[] { new ModPlugin { Guid = "com.test.empty", Name = "Empty", Version = "1.0" } },
                Files = new[]
                {
                    new ModListFile { Path = "Empty.dll", Size = 0, Hash = System.Security.Cryptography.SHA256.Create().ComputeHash(Array.Empty<byte>()) },
                    new ModListFile { Path = "Second.bin", Size = 0, Hash = System.Security.Cryptography.SHA256.Create().ComputeHash(Array.Empty<byte>()) },
                    new ModListFile { Path = "Third.bin", Size = 0, Hash = System.Security.Cryptography.SHA256.Create().ComputeHash(Array.Empty<byte>()) },
                },
            };
            var wrapRetired = new HashSet<ushort> { 1 };
            using (var dl = new ModDownload(staging, client, new[] { new KeyValuePair<int, ModEntry>(0, emptyEntry) },
                startTransferId: ushort.MaxValue, retiredTransferIds: wrapRetired))
            {
                Assert(dl.TryNext(out ushort m0, out ushort f0, out ushort t0) && t0 == ushort.MaxValue, "first wrap tid=65535");
                Assert(dl.TryNext(out ushort m1, out ushort f1, out ushort t1) && t1 == 2, "wrapped tid must skip 0 and retired 1 -> 2, got " + t1);
                Assert(dl.TryNext(out ushort m2, out ushort f2, out ushort t2) && t2 == 3, "next tid=3");
                ExpectFailure(() => dl.OnEnd(m0, f0, t0, true, ModFileEncoding.Raw, 1));
                Assert(dl.OnEnd(m0, f0, t0, true, ModFileEncoding.Raw, 0), "empty file 0 ok");
                Assert(dl.OnEnd(m1, f1, t1, true, ModFileEncoding.Raw, 0), "empty file 1 ok");
                Assert(dl.OnEnd(m2, f2, t2, true, ModFileEncoding.Raw, 0), "empty file 2 ok");
                Assert(dl.IsComplete, "wrapped download completed");
            }
        }));

        test("mod update replaces differing folder and lone DLL mods in place, and defers locked DLLs safely", () => WithDirs((host, client, staging) => {
            List<ModEntry> hostMods = ModCatalog.Build(host, HostFixture(host), new[] { "personal.translator" }, null);

            // Seed client with older builds of both Lone.dll and SeaLife/SeaLife.dll
            string clientSea = Path.Combine(client, "SeaLife");
            Directory.CreateDirectory(clientSea);
            File.WriteAllBytes(Path.Combine(clientSea, "SeaLife.dll"), Bytes(5000, 99));
            File.WriteAllText(Path.Combine(clientSea, "stale.txt"), "old");
            File.WriteAllBytes(Path.Combine(client, "Lone.dll"), Bytes(ModLimits.ChunkSize, 88));

            var localPlugins = new List<LoadedPlugin>
            {
                new LoadedPlugin { Guid = "sea.a", Name = "Sea A", Version = "0.9", Location = Path.Combine(clientSea, "SeaLife.dll") },
                new LoadedPlugin { Guid = "sea.b", Name = "Sea B", Version = "0.9", Location = Path.Combine(clientSea, "SeaLife.dll") },
                new LoadedPlugin { Guid = "lone", Name = "Lone", Version = "0.9", Location = Path.Combine(client, "Lone.dll") },
            };
            List<ModDiff> diffs = ModCatalog.Compare(hostMods, client, localPlugins);
            Assert(diffs.Count == 2 && diffs.All(d => d.Kind == ModDiffKind.Different), "expected both mods Different");

            // Safety: folder shared with an unrelated loaded plugin must be refused.
            var sharedWithOther = new List<LoadedPlugin>(localPlugins)
            {
                new LoadedPlugin { Guid = "unrelated.mod", Name = "Other", Version = "1.0", Location = Path.Combine(clientSea, "Other.dll") },
            };
            Assert(!ModUpdateResolver.TryResolveUpdateTarget(diffs[1], client, sharedWithOther, new[] { "personal.translator" }, out _, out string sharedProblem) &&
                   sharedProblem.Contains("another plugin"),
                "shared folder with unrelated plugin must be refused");

            // Safety: excluded GUID must be refused.
            Assert(!ModUpdateResolver.TryResolveUpdateTarget(diffs[0], client, localPlugins, new[] { "lone" }, out _, out string exclProblem) &&
                   exclProblem.Contains("excluded"),
                "excluded plugin must be refused");

            // Safety: multi-plugin lone DLL containing an unrelated plugin must be refused.
            var multiPluginLone = new List<LoadedPlugin>(localPlugins)
            {
                new LoadedPlugin { Guid = "extra.in.lone", Name = "Extra", Version = "1.0", Location = Path.Combine(client, "Lone.dll") },
            };
            Assert(!ModUpdateResolver.TryResolveUpdateTarget(diffs[0], client, multiPluginLone, new string[0], out _, out string multiLoneProblem) &&
                   multiLoneProblem.Contains("another plugin"),
                "multi-plugin lone DLL with unrelated plugin must be refused");

            // Safety: ShatteredSeas update must be refused when ClipperSaveCleaner.dll is present.
            string cleanerPath = Path.Combine(client, "ClipperSaveCleaner.dll");
            File.WriteAllText(cleanerPath, "cleaner");
            try
            {
                string ssDir = Directory.CreateDirectory(Path.Combine(client, "ShatteredSeasExpansion")).FullName;
                File.WriteAllText(Path.Combine(ssDir, "ShatteredSeas.dll"), "ss");
                File.WriteAllText(Path.Combine(ssDir, "Veil Piercer"), "bundle");
                var ssEntry = new ModEntry
                {
                    Folder = "ShatteredSeasExpansion",
                    Complete = true,
                    Plugins = new[] { new ModPlugin { Guid = ModCatalog.ShatteredSeasGuid, Name = "ShatteredSeas", Version = "1.0" } },
                    Files = new[]
                    {
                        new ModListFile { Path = "ShatteredSeas.dll", Size = 2, Hash = new byte[32] },
                        new ModListFile { Path = "Veil Piercer", Size = 6, Hash = new byte[32] },
                    },
                };
                var ssDiff = new ModDiff { Index = 0, Entry = ssEntry, Kind = ModDiffKind.Different, Detail = "ClipperSaveCleaner.dll" };
                var ssLocal = new List<LoadedPlugin>
                {
                    new LoadedPlugin { Guid = ModCatalog.ShatteredSeasGuid, Name = "ShatteredSeas", Version = "1.0", Location = Path.Combine(ssDir, "ShatteredSeas.dll") },
                };
                Assert(!ModUpdateResolver.TryResolveUpdateTarget(ssDiff, client, ssLocal, new string[0], out _, out string cleanerProblem) &&
                       cleanerProblem.Contains("ClipperSaveCleaner.dll"),
                    "ShatteredSeas with ClipperSaveCleaner.dll must be refused");
                Directory.Delete(ssDir, true);
            }
            finally
            {
                if (File.Exists(cleanerPath)) File.Delete(cleanerPath);
            }

            // Resolve both valid update targets.
            var plans = new List<ModDownloadPlan>();
            foreach (ModDiff d in diffs)
            {
                Assert(ModUpdateResolver.TryResolveUpdateTarget(d, client, localPlugins, new[] { "personal.translator" }, out ModDownloadPlan p, out string err),
                    "expected valid update plan for " + d.Entry.DisplayName + ": " + err);
                plans.Add(p);
            }

            // Immediate update when files are unlocked.
            string pendingRoot = Path.Combine(Path.GetDirectoryName(staging), "pending-immediate");
            using (var dl = new ModDownload(staging, client, plans))
            {
                Transfer(dl, host, hostMods, null);
                List<string> immediate = dl.Commit("host", pendingRoot, out List<string> deferred);
                Assert(immediate.Count == 2 && deferred.Count == 0, "expected 2 immediate updates, 0 deferred");
                Assert(!ModPendingUpdates.HasPending(pendingRoot), "no pending ops should exist after immediate swap");
            }
            Assert(!File.Exists(Path.Combine(clientSea, "stale.txt")), "stale file should be removed by folder swap");
            Assert(ModCatalog.Equal(ModCatalog.HashFile(Path.Combine(clientSea, "SeaLife.dll")), hostMods[1].Files[0].Hash), "SeaLife.dll hash mismatch after update");
            Assert(ModCatalog.Equal(ModCatalog.HashFile(Path.Combine(client, "Lone.dll")), hostMods[0].Files[0].Hash), "Lone.dll hash mismatch after update");

            // Deferred update when loaded DLL is exclusively locked (simulates Windows Mono Assembly.LoadFile lock).
            File.WriteAllBytes(Path.Combine(clientSea, "SeaLife.dll"), Bytes(5000, 77));
            string pendingLocked = Path.Combine(Path.GetDirectoryName(staging), "pending-locked");
            try
            {
                using (var locked = new FileStream(Path.Combine(clientSea, "SeaLife.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var dl = new ModDownload(staging, client, new[] { plans[1] }))
                {
                    Transfer(dl, host, hostMods, null);
                    List<string> immediate = dl.Commit("host", pendingLocked, out List<string> deferred);
                    Assert(immediate.Count == 0 && deferred.SequenceEqual(new[] { "SeaLife" }),
                        "locked DLL update must be deferred, got imm=" + immediate.Count + " def=" + deferred.Count);
                    Assert(ModPendingUpdates.HasPending(pendingLocked), "ops.tsv must exist for deferred update");
                    Assert(File.Exists(Path.Combine(pendingLocked, ModPendingUpdates.ScriptFileName)), "apply.ps1 must exist");
                }

                // Lock is released now (simulating Sailwind.exe exit): applying pending ops completes the swap.
                Assert(ModPendingUpdates.TryApplyPendingNow(pendingLocked, client), "TryApplyPendingNow should apply deferred update");
                Assert(!ModPendingUpdates.HasPending(pendingLocked), "pending ops must be cleaned up after apply");
                Assert(ModCatalog.Equal(ModCatalog.HashFile(Path.Combine(clientSea, "SeaLife.dll")), hostMods[1].Files[0].Hash),
                    "SeaLife.dll hash mismatch after deferred apply");
            }
            finally
            {
                try { if (Directory.Exists(pendingLocked)) Directory.Delete(pendingLocked, true); } catch { }
            }
        }));

        test("mod update preserves ScrambledSeas exports, deduplicates pending ops, and applies via PowerShell script", () => WithDirs((host, client, staging) => {
            // 1. ScrambledSeas folder update must preserve local exported maps/backups.
            string hostSs = Directory.CreateDirectory(Path.Combine(host, "ScrambledSeas")).FullName;
            File.WriteAllBytes(Path.Combine(hostSs, "ScrambledSeas.dll"), Bytes(1200, 11));
            File.WriteAllText(Path.Combine(hostSs, "regions.json"), "{\"v\":2}");
            var hostSsMods = ModCatalog.Build(host, new[]
            {
                new LoadedPlugin { Guid = ModCatalog.ScrambledSeasGuid, Name = "ScrambledSeas", Version = "2.0", Location = Path.Combine(hostSs, "ScrambledSeas.dll") },
            }, new string[0], null);

            string clientSs = Directory.CreateDirectory(Path.Combine(client, "ScrambledSeas")).FullName;
            File.WriteAllBytes(Path.Combine(clientSs, "ScrambledSeas.dll"), Bytes(1200, 22));
            File.WriteAllText(Path.Combine(clientSs, "scramble_4.xml"), "<user-map/>");
            File.WriteAllText(Path.Combine(clientSs, "islandCoords.json"), "{\"saved\":true}");
            File.WriteAllText(Path.Combine(clientSs, "stale.txt"), "remove-me");
            var localSs = new List<LoadedPlugin>
            {
                new LoadedPlugin { Guid = ModCatalog.ScrambledSeasGuid, Name = "ScrambledSeas", Version = "1.0", Location = Path.Combine(clientSs, "ScrambledSeas.dll") },
            };
            ModDiff ssDiff = ModCatalog.Compare(hostSsMods, client, localSs).Single();
            Assert(ModUpdateResolver.TryResolveUpdateTarget(ssDiff, client, localSs, new string[0], out ModDownloadPlan ssPlan, out string ssErr),
                "expected ScrambledSeas update plan: " + ssErr);
            string pendingDir = Path.Combine(Path.GetDirectoryName(staging), "pending-ps");
            try
            {
                using (var dl = new ModDownload(staging, client, new[] { ssPlan }))
                {
                    Transfer(dl, host, hostSsMods, null);
                    List<string> imm = dl.Commit("host", pendingDir, out List<string> def);
                    Assert(imm.Count == 1 && def.Count == 0, "expected immediate ScrambledSeas swap");
                }
                Assert(File.ReadAllText(Path.Combine(clientSs, "scramble_4.xml")) == "<user-map/>", "scramble_4.xml must be preserved");
                Assert(File.ReadAllText(Path.Combine(clientSs, "islandCoords.json")) == "{\"saved\":true}", "islandCoords.json must be preserved");
                Assert(!File.Exists(Path.Combine(clientSs, "stale.txt")), "non-export stale file should be removed");
                Assert(ModCatalog.Equal(ModCatalog.HashFile(Path.Combine(clientSs, "ScrambledSeas.dll")), hostSsMods[0].Files[0].Hash), "ScrambledSeas.dll updated");

                // 2. WritePending deduplication: newer op for the same target supersedes the older one and removes its stale staged dir.
                string stagedA = Directory.CreateDirectory(Path.Combine(pendingDir, "staged", "old_op")).FullName;
                File.WriteAllText(Path.Combine(stagedA, "Mod.dll"), "v1");
                string stagedB = Directory.CreateDirectory(Path.Combine(pendingDir, "staged", "new_op")).FullName;
                File.WriteAllText(Path.Combine(stagedB, "Mod.dll"), "v2");
                string bracketFolder = Path.Combine(client, "BracketMod [v2]");
                Directory.CreateDirectory(bracketFolder);
                File.WriteAllText(Path.Combine(bracketFolder, "Mod.dll"), "v0");

                ModPendingUpdates.WritePending(pendingDir, new[]
                {
                    new ModPendingOp { IsFolder = true, StagedPath = stagedA, TargetPath = bracketFolder, ReplacePath = bracketFolder },
                });
                ModPendingUpdates.WritePending(pendingDir, new[]
                {
                    new ModPendingOp { IsFolder = true, StagedPath = stagedB, TargetPath = bracketFolder, ReplacePath = bracketFolder },
                });
                string[] opsLines = File.ReadAllLines(Path.Combine(pendingDir, ModPendingUpdates.OpsFileName));
                Assert(opsLines.Length == 1 && opsLines[0].Contains("new_op"), "WritePending must deduplicate superseded ops");
                Assert(!Directory.Exists(stagedA), "superseded staged folder must be cleaned up");

                // 3. Real PowerShell apply.ps1 execution (Windows): handles [brackets] and partial-failure pruning without infinite loop.
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    string stagedC = Directory.CreateDirectory(Path.Combine(pendingDir, "staged", "op_c")).FullName;
                    File.WriteAllText(Path.Combine(stagedC, "Locked.dll"), "c-new");
                    string lockedFolder = Path.Combine(client, "LockedMod");
                    Directory.CreateDirectory(lockedFolder);
                    File.WriteAllText(Path.Combine(lockedFolder, "Locked.dll"), "c-old");

                    ModPendingUpdates.WritePending(pendingDir, new[]
                    {
                        new ModPendingOp { IsFolder = true, StagedPath = stagedC, TargetPath = lockedFolder, ReplacePath = lockedFolder },
                    });

                    string scriptPath = Path.Combine(pendingDir, ModPendingUpdates.ScriptFileName);
                    string opsPath = Path.Combine(pendingDir, ModPendingUpdates.OpsFileName);
                    string psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                    if (!File.Exists(psExe)) psExe = "powershell.exe";

                    // Capture the real PS 5.1 splat at the launch boundary without starting a game.
                    string token = ModSessionFilter.NewToken();
                    string stageDir = Directory.CreateDirectory(Path.Combine(pendingDir, "session-filter-staged")).FullName;
                    string other = Path.Combine(stageDir, "other.tsv");
                    File.WriteAllText(other, "another process");
                    string filter = Path.Combine(stageDir, "staged filter [1].tsv");
                    string targetFilter = ModSessionFilter.TokenFilePath(Path.Combine(pendingDir, "filters [1]"), token);
                    ModSessionFilter.WriteStagedFilter(filter, token, "Server", new[] { "local" }, null,
                        ModSessionFilter.UtcNowUnixSeconds(), false);
                    string report = Path.Combine(pendingDir, "args.txt");
                    string script = File.ReadAllText(scriptPath);
                    File.WriteAllText(scriptPath, script.Replace("Start-Process @start",
                        "[IO.File]::WriteAllLines((Join-Path $PendingDir 'args.txt'), [string[]]@($env:SAILWINDCOOP_MOD_SESSION, $start.ArgumentList))"));
                    string preserved = ModPendingUpdates.CollectPreservedRelaunchArgs(
                        new[] { "game", "-coop-profile", "3", "-coop-name", "Captain Jack", "-coop-fresh" });
                    string filterArgs = " -RelaunchExe \"" + psExe + "\" -SessionToken \"" + token +
                        "\" -StagedSessionFilter \"" + filter + "\" -SessionFilterTarget \"" + targetFilter + "\"" +
                        ModPendingUpdates.EncodeRelaunchArgs(preserved);

                    // First run: LockedMod is held open -> BracketMod [v2] applies, LockedMod stays in ops.tsv (pruned to 1 line).
                    using (var hold = new FileStream(Path.Combine(lockedFolder, "Locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        var p1 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = psExe,
                            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptPath +
                                        "\" -TargetPid 0 -OpsFile \"" + opsPath + "\" -PluginsRoot \"" +
                                        Path.GetFullPath(client).TrimEnd('\\', '/') + "\" -PendingDir \"" +
                                        Path.GetFullPath(pendingDir).TrimEnd('\\', '/') + "\"" + filterArgs,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        });
                        Assert(p1 != null && p1.WaitForExit(30000) && p1.ExitCode == 0, "apply.ps1 run 1 failed");
                    }
                    Assert(File.ReadAllText(Path.Combine(bracketFolder, "Mod.dll")) == "v2", "BracketMod [v2] should be applied by apply.ps1");
                    Assert(ModPendingUpdates.HasPending(pendingDir), "ops.tsv must remain with the locked mod");
                    Assert(File.Exists(filter) && !File.Exists(targetFilter) && !File.Exists(report),
                        "remaining ops must not activate a filter or launch the game");
                    string[] remainingAfterRun1 = File.ReadAllLines(opsPath);
                    Assert(remainingAfterRun1.Length == 1 && remainingAfterRun1[0].Contains("op_c"),
                        "ops.tsv must be pruned to only the failed op, got: " + string.Join("|", remainingAfterRun1));

                    // Second run after lock release: finishes LockedMod and cleans up ops.tsv + staged/ + apply.log.
                    var p2 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = psExe,
                        Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptPath +
                                    "\" -TargetPid 0 -OpsFile \"" + opsPath + "\" -PluginsRoot \"" +
                                    Path.GetFullPath(client).TrimEnd('\\', '/') + "\" -PendingDir \"" +
                                    Path.GetFullPath(pendingDir).TrimEnd('\\', '/') + "\"" + filterArgs,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    Assert(p2 != null && p2.WaitForExit(30000) && p2.ExitCode == 0, "apply.ps1 run 2 failed");
                    Assert(File.ReadAllText(Path.Combine(lockedFolder, "Locked.dll")) == "c-new", "LockedMod should be applied on run 2");
                    Assert(!ModPendingUpdates.HasPending(pendingDir), "ops.tsv must be deleted after all ops succeed");
                    Assert(!Directory.Exists(Path.Combine(pendingDir, "staged")), "staged dir must be cleaned up");
                    Assert(File.Exists(targetFilter) && !File.Exists(filter) && File.Exists(other),
                        "only the current copy's filter may be promoted");
                    Assert(File.ReadAllLines(report).SequenceEqual(new[] { token, "-coop-profile 3 -coop-name \"Captain Jack\"" }),
                        "PS 5.1 must preserve the token, profile and quoted name");
                    File.Delete(report);
                    using var retry = System.Diagnostics.Process.Start(p2.StartInfo);
                    Assert(retry.WaitForExit(30000) && retry.ExitCode == 0 && !File.Exists(report) && File.Exists(other),
                        "an absent staged filter must never launch a stale token or touch another copy's staged filter");
                }
            }
            finally
            {
                try { if (Directory.Exists(pendingDir)) Directory.Delete(pendingDir, true); } catch { }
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
        while (!download.IsComplete)
        {
            var batch = new List<Tuple<ushort, ushort, ushort>>();
            while (download.TryNext(out ushort mod, out ushort file, out ushort tid))
                batch.Add(Tuple.Create(mod, file, tid));
            if (batch.Count == 0) break;

            foreach (var req in batch)
            {
                ushort mod = req.Item1, file = req.Item2, tid = req.Item3;
                ModEntry entry = mods[mod];
                string root = entry.Folder.Length > 0 ? Path.Combine(host, entry.Folder) : host;
                if (!injected && fault == "refused") { download.OnEnd(mod, file, tid, false, ModFileEncoding.Raw, 0); return; }
                if (!injected && fault == "wrong-file") { download.OnChunk(mod, (ushort)(file + 1), tid, ModFileEncoding.Raw, 0, new byte[1]); return; }
                using (var upload = new ModUpload(ModPathRules.Resolve(root, entry.Files[file].Path), entry.Files[file], mod, file, tid))
                {
                    var chunks = new List<byte[]>();
                    while (!upload.Done) chunks.Add(upload.NextChunk(out _));
                    int announcedTotal = chunks.Count;
                    if (!injected && chunks.Count > 0)
                    {
                        injected = true;
                        if (fault == "flip") chunks[0][0] ^= 0xFF;
                        else if (fault == "short") { chunks.RemoveAt(chunks.Count - 1); announcedTotal = chunks.Count; }
                        else if (fault == "extra") chunks.Add(new byte[1]);
                        else if (fault == "dup")
                        {
                            download.OnChunk(mod, file, tid, upload.Encoding, 0, chunks[0]);
                            download.OnChunk(mod, file, tid, upload.Encoding, 0, chunks[0]);
                            return;
                        }
                    }
                    for (int i = 0; i < chunks.Count; i++) download.OnChunk(mod, file, tid, upload.Encoding, i, chunks[i]);
                    download.OnEnd(mod, file, tid, true, upload.Encoding, announcedTotal);
                }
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
